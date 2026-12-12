using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace RimTransAI.Loading;

/// <summary>语言目录中载入的一条 DefInjected/TKey 译文（§8.3 的加载侧）。</summary>
public sealed record TranslatedEntry(
    string Key,
    string? DefType,
    bool IsTKey,
    string Text,
    SourceLocation Source);

/// <summary>把某个语言目录（`DefInjected/` 树）解析为"键 → 译文"，供覆盖率与键空间校验使用。</summary>
public sealed record DefInjectionTranslationSet(
    string Language,
    IReadOnlyList<TranslatedEntry> Entries,
    IReadOnlyList<string> Diagnostics)
{
    /// <summary>后载入覆盖先载入（与官方 DefInjectionPackage 一致）。</summary>
    public IReadOnlyDictionary<string, TranslatedEntry> ByKey { get; } =
        Entries.GroupBy(e => e.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
}

/// <summary>
/// DefInjected 语言加载（官方 DefInjectionPackage 的静态复刻）：
/// 遍历每个语言目录的 `DefInjected/`（递归），目录第一段为 DefType，元素名为键余段；
/// 文件根下的无类型键视为 TKey；后载入 Mod 覆盖先载入。
/// </summary>
public static class DefInjectedLanguageLoader
{
    private const string DefInjectedDirectory = "DefInjected";

    /// <summary>按 Mod 加载顺序载入：Core → DLC → Mods，`&lt;modRoot&gt;/Languages/&lt;language&gt;`。</summary>
    public static DefInjectionTranslationSet LoadForMods(StaticLoadOptions options, string language)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        var root = Path.GetFullPath(options.GameRoot);
        var languageDirs = DiscoverModRoots(root, options.LocalModRoots ?? [])
            .Select(mod => Path.Combine(mod, "Languages", language))
            .Where(Directory.Exists)
            .ToArray();
        return Load(languageDirs, language);
    }

    /// <summary>按给定语言目录顺序载入（后者覆盖前者）。每个目录即 `Languages/&lt;language&gt;` 自身，或直接是含 `DefInjected/` 的目录。</summary>
    public static DefInjectionTranslationSet Load(IEnumerable<string> languageDirectories, string language)
    {
        ArgumentNullException.ThrowIfNull(languageDirectories);
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        var diagnostics = new List<string>();
        var entries = new List<TranslatedEntry>();
        var seen = new Dictionary<string, TranslSource>(StringComparer.Ordinal);

        foreach (var directory in languageDirectories.Where(d => !string.IsNullOrWhiteSpace(d)))
        {
            var set = LoadFromFileSystem(new DiskFileSystem(directory), language);
            diagnostics.AddRange(set.Diagnostics);
            foreach (var entry in set.Entries)
            {
                if (seen.TryGetValue(entry.Key, out var earlier) && !string.Equals(earlier.Text, entry.Text, StringComparison.Ordinal))
                    diagnostics.Add($"键冲突 {entry.Key}: `{earlier.Source.RelativePath}` 被 `{entry.Source.RelativePath}` 覆盖。");
                seen[entry.Key] = new TranslSource(entry.Text, entry.Source);
                entries.Add(entry);
            }
        }

        return new DefInjectionTranslationSet(language, entries, diagnostics);
    }

    /// <summary>从任意资源文件系统（磁盘 / zip / tar）载入语言目录的 `DefInjected/` 树。</summary>
    public static DefInjectionTranslationSet LoadFromFileSystem(IResourceFileSystem fileSystem, string language)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        var diagnostics = new List<string>();
        var entries = new List<TranslatedEntry>();
        var seen = new Dictionary<string, TranslSource>(StringComparer.Ordinal);
        var prefix = DefInjectedDirectory + "/";
        var languageName = language;

        var files = fileSystem.EnumerateFiles()
            .Where(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                           && path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .Select(path => path[prefix.Length..])
            .Where(path => path.Length > 0
                           && !Path.GetFileName(path).StartsWith(".", StringComparison.Ordinal))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        if (files.Length == 0)
        {
            diagnostics.Add($"语言 `{languageName}` 缺少 DefInjected XML。");
            return new DefInjectionTranslationSet(language, entries, diagnostics);
        }

        foreach (var relative in files)
        {
            var separator = relative.IndexOf('/');
            var defType = separator > 0 ? relative[..separator] : null;
            XDocument document;
            try
            {
                using var stream = fileSystem.Open(prefix + relative);
                document = XDocument.Load(stream);
            }
            catch (Exception ex)
            {
                diagnostics.Add($"无法解析 `{relative}`：{ex.Message}");
                continue;
            }

            foreach (var element in document.Root?.Elements() ?? Enumerable.Empty<XElement>())
            {
                EmitElement(element, string.Empty, defType, relative, languageName, entries, seen, diagnostics);
            }
        }

        return new DefInjectionTranslationSet(language, entries, diagnostics);
    }

    /// <summary>
    /// 两种官方结构都支持：扁平键名（`&lt;Gun.label&gt;`，元素名即键余段）与嵌套字段路径
    /// （`&lt;Gun&gt;&lt;label&gt;`，`li` 按 0 基编号）；带 `TKey` 属性的元素按短键 `defName.TKey` 记录。
    /// </summary>
    private static void EmitElement(
        XElement element,
        string path,
        string? defType,
        string relative,
        string language,
        List<TranslatedEntry> entries,
        Dictionary<string, TranslSource> seen,
        List<string> diagnostics)
    {
        var name = element.Name.LocalName;
        var tKey = (string?)element.Attribute("TKey");
        var children = element.Elements()
            .Where(child => !string.Equals(child.Name.LocalName, "TKey", StringComparison.Ordinal))
            .ToArray();

        if (children.Length == 0)
        {
            var text = element.Value.Trim();
            if (text.Length == 0) return;

            string key;
            if (tKey is not null)
            {
                var defName = path.Length == 0 ? name : path.Split('.')[0];
                key = defType is null ? $"{defName}.{tKey}" : $"{defType}.{defName}.{tKey}";
            }
            else
            {
                var composed = path.Length == 0 ? name : $"{path}.{name}";
                key = defType is null ? composed : $"{defType}.{composed}";
            }

            var source = new SourceLocation(language, relative);
            if (seen.TryGetValue(key, out var earlier) && !string.Equals(earlier.Text, text, StringComparison.Ordinal))
                diagnostics.Add($"键冲突 {key}: `{earlier.Source.RelativePath}` 被 `{relative}` 覆盖。");
            seen[key] = new TranslSource(text, source);
            entries.Add(new TranslatedEntry(key, defType, defType is null && !name.Contains('.'), text, source));
            return;
        }

        var next = path.Length == 0 ? name : $"{path}.{name}";
        var liIndex = 0;
        foreach (var child in children)
        {
            if (string.Equals(child.Name.LocalName, "li", StringComparison.Ordinal))
                EmitElement(child, $"{next}.{liIndex++}", defType, relative, language, entries, seen, diagnostics);
            else
                EmitElement(child, next, defType, relative, language, entries, seen, diagnostics);
        }
    }

    private static IReadOnlyList<string> DiscoverModRoots(string gameRoot, IReadOnlyList<string> extraRoots)
    {
        var roots = new List<string> { gameRoot };
        foreach (var parent in new[] { "Data", "Mods" })
        {
            var directory = Path.Combine(gameRoot, parent);
            if (Directory.Exists(directory)) roots.AddRange(Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly));
        }
        roots.AddRange(extraRoots);
        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private sealed record TranslSource(string Text, SourceLocation Source);
}
