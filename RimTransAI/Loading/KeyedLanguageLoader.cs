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
/// 键 = 顶层元素名（官方 `DirectXmlLoaderSimple.ValuesFromXmlFile`：`item.Name.ToString()`，文件名不参与键），
/// 文本中的字面 `\n` 反转义为换行；同文件重复键保留先者并诊断，后载入 Mod 覆盖先载入（SetOrAdd 语义）。
/// </summary>
public static class KeyedLanguageLoader
{
    private const string KeyedDirectory = "Keyed";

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
            var keyed = Path.Combine(languageDir, KeyedDirectory);
            if (!Directory.Exists(keyed))
            {
                diagnostics.Add($"语言目录缺少 Keyed：`{languageDir}`。");
                continue;
            }

            var set = LoadFromFileSystem(new DiskFileSystem(languageDir), language);
            diagnostics.AddRange(set.Diagnostics);
            foreach (var entry in set.Entries)
            {
                if (texts.TryGetValue(entry.Key, out var earlier) &&
                    !string.Equals(earlier, entry.Text, StringComparison.Ordinal))
                {
                    diagnostics.Add($"键冲突 {entry.Key}: `{entry.Source.RelativePath}` 覆盖了先前条目。");
                }
                texts[entry.Key] = entry.Text;
                entries.Add(entry);
            }
        }

        return new KeyedTranslationSet(language, entries, diagnostics);
    }

    /// <summary>从任意资源文件系统（磁盘 / zip / tar 的语言目录根）载入 `Keyed/` 树。</summary>
    public static KeyedTranslationSet LoadFromFileSystem(
        IResourceFileSystem fileSystem, string language, string? packageId = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        var diagnostics = new List<string>();
        var entries = new List<KeyedEntry>();
        var prefix = KeyedDirectory + "/";

        foreach (var path in fileSystem.EnumerateFiles()
                     .Where(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                                 && p.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)))
        {
            var relative = path[prefix.Length..];
            XDocument document;
            try
            {
                using var stream = fileSystem.Open(path);
                document = XDocument.Load(stream);
            }
            catch (Exception ex)
            {
                diagnostics.Add($"无法解析 `{relative}`：{ex.Message}");
                continue;
            }

            var seenInFile = new HashSet<string>(StringComparer.Ordinal);
            foreach (var element in document.Root?.Elements() ?? Enumerable.Empty<XElement>())
            {
                var text = element.Value.Replace("\\n", "\n").Trim();
                if (text.Length == 0) continue;
                var key = element.Name.LocalName;
                if (!seenInFile.Add(key))
                {
                    diagnostics.Add($"重复 Keyed 键 `{key}`：`{relative.Replace('\\', '/')}`（保留先出现者）。");
                    continue;
                }
                entries.Add(new KeyedEntry(
                    key,
                    text,
                    new SourceLocation(packageId ?? language, relative.Replace('\\', '/'))));
            }
        }

        return new KeyedTranslationSet(language, entries, diagnostics);
    }
}
