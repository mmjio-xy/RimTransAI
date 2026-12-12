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
            var languageDir = Path.GetFullPath(directory);
            var defInjected = Path.Combine(languageDir, DefInjectedDirectory);
            if (!Directory.Exists(defInjected))
            {
                diagnostics.Add($"语言目录缺少 DefInjected：`{languageDir}`。");
                continue;
            }

            var files = Directory.EnumerateFiles(defInjected, "*.xml", SearchOption.AllDirectories)
                .Where(f => !Path.GetFileName(f).StartsWith("._", StringComparison.Ordinal)
                            && !Path.GetFileName(f).StartsWith(".", StringComparison.Ordinal))
                .OrderBy(f => Path.GetRelativePath(defInjected, f), StringComparer.Ordinal)
                .ToArray();
            foreach (var file in files)
            {
                var relative = Path.GetRelativePath(defInjected, file);
                var firstSegment = relative.Split(Path.DirectorySeparatorChar, 2)[0];
                var defType = relative.Contains(Path.DirectorySeparatorChar) ? firstSegment : null;

                XDocument document;
                try { document = XDocument.Load(file); }
                catch (Exception ex)
                {
                    diagnostics.Add($"无法解析 `{relative}`：{ex.Message}");
                    continue;
                }

                foreach (var element in document.Root?.Elements() ?? Enumerable.Empty<XElement>())
                {
                    var name = element.Name.LocalName;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var text = element.Value.Trim();
                    if (text.Length == 0) continue;

                    var key = defType is null ? name : $"{defType}.{name}";
                    var source = new SourceLocation(Path.GetFileName(languageDir), relative);
                    if (seen.TryGetValue(key, out var earlier) && !string.Equals(earlier.Text, text, StringComparison.Ordinal))
                        diagnostics.Add($"键冲突 {key}: `{earlier.Source.RelativePath}` 被 `{relative}` 覆盖。");
                    seen[key] = new TranslSource(text, source);
                    entries.Add(new TranslatedEntry(key, defType, defType is null && !name.Contains('.'), text, source));
                }
            }
        }

        return new DefInjectionTranslationSet(language, entries, diagnostics);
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
