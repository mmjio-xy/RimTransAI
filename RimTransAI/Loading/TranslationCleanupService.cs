using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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

    /// <summary>
    /// 旧式 `Backstories/Backstories.xml` 翻译的清理规划：读取旧文件，按当前 BackstoryDef 字段
    /// 重写为 `DefInjected/BackstoryDef/BackstoryDef.xml`；找不到 def 的条目进 UNUSED。
    /// </summary>
    public static TranslationCleanupOutcome PlanBackstories(AppConfig config, string language)
    {
        if (!TryResolve(config, out var gameRoot, out _, out var failure))
            return new TranslationCleanupOutcome(false, failure, [], []);

        var options = new StaticLoadOptions(gameRoot);
        var load = StaticLoader.Load(options);
        if (load.MergedDefs is null)
            return new TranslationCleanupOutcome(false, "加载结果缺少合并后的 Defs 文档。", [], load.Diagnostics);

        var diagnostics = load.Diagnostics.ToList();
        var legacy = StaticLoader.LoadLegacyBackstoryTranslations(options, language, diagnostics);
        if (legacy.Count == 0)
            return new TranslationCleanupOutcome(false, $"语言 `{language}` 下没有旧式 Backstories 翻译。", [], diagnostics);

        var files = TranslationFilesCleaner.CleanBackstories(load.MergedDefs, legacy);
        return new TranslationCleanupOutcome(true, null, files, diagnostics);
    }

    /// <summary>
    /// 旧入口：原位落盘（删除重建）。B01 起永久拒绝——该实现会递归删除语言目录，且无法证明文件归属，
    /// 已由修复方案 S1/P0-1 判定为不可接受的数据损失风险。保留签名仅为过渡期编译兼容。
    /// 后续的安全入口是 B11 的 <c>CleanupPreview</c> / <c>ExportNew</c>（仅隔离另存 + 独立回读）。
    /// </summary>
    [Obsolete("原位清理写入已禁用（B01 安全封口）；请等待 B11 的 CleanupPreview/ExportNew 隔离发布接口。", error: false)]
    public static IReadOnlyList<string> Apply(TranslationCleanupOutcome plan, string languageRoot)
    {
        _ = plan;
        _ = languageRoot;
        ThrowInPlaceCleanupDisabled();
        return [];
    }

    private static void ThrowInPlaceCleanupDisabled() =>
        throw new NotSupportedException(
            "原位清理写入已禁用：旧 Apply 会递归删除语言目录，可能造成不可恢复的数据损失。" +
            "当前仅提供只读计划；请等待 B11 的已验证计划与隔离发布流程。");

    /// <summary>
    /// B11 §6.1：把只读清理计划隔离另存到全新目录——同卷暂存 → 写入 → 无覆盖发布。
    /// 不改动原语言目录，不使用任何原位删除/覆盖；目的已存在直接拒绝。
    /// </summary>
    public static string ExportToNewDirectory(TranslationCleanupOutcome plan, string destination)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        if (!plan.Success)
        {
            throw new InvalidOperationException(plan.FailureReason ?? "清理计划失败，拒绝发布。");
        }

        if (plan.Files.Count == 0)
        {
            throw new InvalidOperationException("清理计划没有可发布文件。");
        }

        var destinationFull = Path.GetFullPath(destination);
        if (Directory.Exists(destinationFull) || File.Exists(destinationFull))
        {
            throw new IOException($"目的已存在，拒绝覆盖：{destinationFull}");
        }

        var stage = OutputPublisher.CreateStage(destinationFull);
        try
        {
            foreach (var file in plan.Files)
            {
                if (!OutputPublisher.TryValidateRelative(stage, file.RelativePath, out var reason))
                {
                    throw new InvalidOperationException(reason);
                }

                var path = Path.Combine(stage, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, file.Content, new UTF8Encoding(false));
            }

            OutputPublisher.PublishNew(stage, destinationFull);
            return destinationFull;
        }
        catch
        {
            OutputPublisher.TryCleanupStage(stage);
            throw;
        }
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
