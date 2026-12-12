using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace RimTransAI.Loading;

/// <summary>Keyed 语言条目：键来自文件相对路径 + 元素名（§8.3 Keyed 键空间）。</summary>
public sealed record KeyedEntry(string Key, string Text, SourceLocation Source);

public sealed record KeyedTranslationSet(
    string Language,
    IReadOnlyList<KeyedEntry> Entries,
    IReadOnlyList<string> Diagnostics)
{
    public IReadOnlyDictionary<string, KeyedEntry> ByKey { get; } =
        Entries.GroupBy(e => e.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
}

/// <summary>
/// Keyed 语言加载（官方 LanguageDatabase 的静态复刻）：遍历每个语言目录的 `Keyed/**/*.xml`，
/// 键 = 相对 `Keyed/` 的路径（去扩展名、目录分隔符替换为 `.`）+ 元素名，如 `Misc/Names.xml` 的
/// `&lt;FactionName&gt;` 得到 `Misc.Names.FactionName`；后载入 Mod 覆盖先载入。
/// </summary>
public static class KeyedLanguageLoader
{
    public static KeyedTranslationSet Load(IEnumerable<string> languageDirectories, string language)
    {
        ArgumentNullException.ThrowIfNull(languageDirectories);
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        var diagnostics = new List<string>();
        var entries = new List<KeyedEntry>();
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var directory in languageDirectories.Where(d => !string.IsNullOrWhiteSpace(d)))
        {
            var languageDir = Path.GetFullPath(directory);
            var keyed = Path.Combine(languageDir, "Keyed");
            if (!Directory.Exists(keyed))
            {
                diagnostics.Add($"语言目录缺少 Keyed：`{languageDir}`。");
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(keyed, "*.xml", SearchOption.AllDirectories)
                         .Where(f => !Path.GetFileName(f).StartsWith(".", StringComparison.Ordinal))
                         .OrderBy(f => Path.GetRelativePath(keyed, f), StringComparer.Ordinal))
            {
                var relative = Path.GetRelativePath(keyed, file);
                var prefix = Path.ChangeExtension(relative, null)!
                    .Replace(Path.DirectorySeparatorChar, '.').Replace(Path.AltDirectorySeparatorChar, '.');
                XDocument document;
                try { document = XDocument.Load(file); }
                catch (Exception ex)
                {
                    diagnostics.Add($"无法解析 `{relative}`：{ex.Message}");
                    continue;
                }

                foreach (var element in document.Root?.Elements() ?? Enumerable.Empty<XElement>())
                {
                    var text = element.Value.Trim();
                    if (text.Length == 0) continue;
                    var key = $"{prefix}.{element.Name.LocalName}";
                    var source = new SourceLocation(Path.GetFileName(languageDir), relative);
                    if (texts.TryGetValue(key, out var earlier) && !string.Equals(earlier, text, StringComparison.Ordinal))
                        diagnostics.Add($"键冲突 {key}: `{relative}` 覆盖了先前条目。");
                    texts[key] = text;
                    entries.Add(new KeyedEntry(key, text, source));
                }
            }
        }

        return new KeyedTranslationSet(language, entries, diagnostics);
    }
}
