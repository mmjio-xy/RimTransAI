using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RimTransAI.Models;
using RimTransAI.Services;

namespace RimTransAI.Loading;

/// <summary>清理工具的一次规划结果：成功时 <see cref="Files"/> 已含最终相对路径与文件内容，调用方负责落盘。</summary>
public sealed record TranslationCleanupOutcome(
    bool Success,
    string? FailureReason,
    IReadOnlyList<CleanedTranslationFile> Files,
    IReadOnlyList<string> Diagnostics);

/// <summary>
/// 把清理工具接入加载引擎：从 `AppConfig` 组装游戏根目录、元数据与现有译文，
/// 生成 `DefInjected` / `Keyed` 的清理计划（与官方 §10.3 一致，破坏性写回由调用方决定）。
/// </summary>
public static class TranslationCleanupService
{
    public static TranslationCleanupOutcome PlanDefInjected(AppConfig config, string language)
    {
        if (!TryResolve(config, out var gameRoot, out var assemblyPath, out var failure))
            return new TranslationCleanupOutcome(false, failure, [], []);

        var options = new StaticLoadOptions(gameRoot, Metadata: null);
        var load = StaticLoader.Load(options);

        var translations = StaticLoader.LoadLanguages(options, language).DefInjected.Entries
            .Where(entry => !entry.IsTKey)
            .Select(entry => (entry.Key, entry.Text))
            .ToArray();
        if (translations.Length == 0)
            return new TranslationCleanupOutcome(false, $"语言 `{language}` 下没有可清理的 DefInjected 译文。", [], load.Diagnostics);

        CecilTypeMetadataProvider metadata;
        try
        {
            metadata = CecilTypeMetadataProvider.FromAssemblyPath(assemblyPath);
        }
        catch (Exception ex)
        {
            return new TranslationCleanupOutcome(false, $"解析程序集元数据失败：{ex.Message}", [], load.Diagnostics);
        }

        if (load.MergedDefs is null)
            return new TranslationCleanupOutcome(false, "加载结果缺少合并后的 Defs 文档。", [], load.Diagnostics);

        var files = TranslationFilesCleaner.CleanDefInjected(load.MergedDefs, translations, metadata);
        return new TranslationCleanupOutcome(true, null, files, load.Diagnostics);
    }

    public static TranslationCleanupOutcome PlanKeyed(AppConfig config, string language)
    {
        if (!TryResolve(config, out var gameRoot, out _, out var failure))
            return new TranslationCleanupOutcome(false, failure, [], []);

        var options = new StaticLoadOptions(gameRoot);
        var languages = StaticLoader.LoadLanguages(options, language);
        var translations = languages.Keyed.Entries
            .GroupBy(entry => entry.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Text, StringComparer.Ordinal);
        if (translations.Count == 0)
            return new TranslationCleanupOutcome(false, $"语言 `{language}` 下没有可清理的 Keyed 译文。", [], languages.Diagnostics);

        var diagnostics = new List<string>();
        var templates = LoadEnglishKeyedTemplates(gameRoot, diagnostics);
        var files = TranslationFilesCleaner.CleanKeyed(templates, translations);
        return new TranslationCleanupOutcome(true, null, files, languages.Diagnostics.Concat(diagnostics).ToArray());
    }

    private static bool TryResolve(AppConfig config, out string gameRoot, out string assemblyPath, out string? failure)
    {
        gameRoot = assemblyPath = string.Empty;
        failure = null;
        if (string.IsNullOrWhiteSpace(config.AssemblyCSharpPath) || !File.Exists(config.AssemblyCSharpPath))
        {
            failure = "未配置或找不到 Assembly-CSharp.dll 路径。";
            return false;
        }

        assemblyPath = Path.GetFullPath(config.AssemblyCSharpPath);
        var root = StaticScanService.FindGameRoot(assemblyPath);
        if (root is null)
        {
            failure = $"无法从程序集路径推导游戏根目录：{assemblyPath}";
            return false;
        }

        gameRoot = root;
        return true;
    }

    /// <summary>
    /// 收集官方内容（Core 与 DLC 包）`Languages/English/Keyed/**/*.xml` 模板；
    /// 相对路径冲突时以 Mod 目录名归一到子目录（如 `Keyed/Royalty/Gameplay.xml`）。
    /// </summary>
    private static IReadOnlyList<(string RelativePath, string TemplateXml)> LoadEnglishKeyedTemplates(
        string gameRoot,
        List<string> diagnostics)
    {
        var templates = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dataRoot = Path.Combine(gameRoot, "Data");
        if (!Directory.Exists(dataRoot)) return templates;

        foreach (var modRoot in Directory.EnumerateDirectories(dataRoot).OrderBy(path => path, StringComparer.Ordinal))
        {
            var keyedRoot = Path.Combine(modRoot, "Languages", "English", "Keyed");
            if (!Directory.Exists(keyedRoot)) continue;
            foreach (var file in Directory.EnumerateFiles(keyedRoot, "*.xml", SearchOption.AllDirectories)
                         .OrderBy(path => path, StringComparer.Ordinal))
            {
                string relative;
                try
                {
                    relative = Path.GetRelativePath(keyedRoot, file).Replace('\\', '/');
                }
                catch (ArgumentException)
                {
                    continue;
                }

                var candidate = "Keyed/" + relative;
                if (!seen.Add(candidate))
                    candidate = "Keyed/" + Path.GetFileName(modRoot) + "/" + relative;
                seen.Add(candidate);
                try
                {
                    templates.Add((candidate, File.ReadAllText(file)));
                }
                catch (IOException ex)
                {
                    diagnostics.Add($"读取英文 Keyed 模板失败：{file}：{ex.Message}");
                }
            }
        }

        return templates;
    }
}
