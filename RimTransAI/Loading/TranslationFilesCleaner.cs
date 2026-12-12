using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace RimTransAI.Loading;

/// <summary>清理前置条件的结果；官方三条门槛全部满足才允许执行（§10.1）。</summary>
public sealed record CleanGateResult(bool Allowed, string? Message);

/// <summary>清理后要写回磁盘的一个文件（相对 Language 目录的路径 + XML 文本）。</summary>
public sealed record CleanedTranslationFile(string RelativePath, string Content);

/// <summary>
/// §10 翻译文件清理工具（TranslationFilesCleaner）的静态移植。
/// 官方实现依赖运行期 Def 对象与 DefInjectionUtility walker；这里以静态字段模型
/// （<see cref="FieldPathExtractor"/>）重建"可注入项 → 翻译"的对应关系，输出与官方
/// 清理工具相同结构的 DefInjected 文件（每个 Def 类型一个文件；官方按来源文件分组，
/// 这里做规范化归并，属于已声明的差异）。
/// 破坏性语义与官方一致：只保留"当前字段仍存在"的翻译，其余进 UNUSED 注释区。
/// </summary>
public static class TranslationFilesCleaner
{
    /// <summary>官方前置门槛：只启用官方 Mod、语言目录不是 .tar 归档、当前语言无 XML 解析错误。</summary>
    public static CleanGateResult CheckPrerequisites(
        bool onlyOfficialMods,
        bool languageIsTarArchive,
        bool hasXmlParseErrors,
        string? lastErrorFile = null)
    {
        if (!onlyOfficialMods)
            return new CleanGateResult(false, "清理前请禁用 Mod（只允许官方 Mod）。");
        if (languageIsTarArchive)
            return new CleanGateResult(false, "清理前请先解包：当前语言目录是 .tar 归档。");
        if (hasXmlParseErrors)
            return new CleanGateResult(
                false,
                $"当前语言存在 XML 解析错误，无法清理：{lastErrorFile ?? "未知文件"}。");
        return new CleanGateResult(true, null);
    }

    /// <summary>
    /// 生成清理后的 DefInjected 文件集合。
    /// <paramref name="translations"/> 的键是语言包原始键（`DefType.DefName.字段路径`，句柄或数字索引均可），
    /// 值是可空译文（空串按未翻译处理）。
    /// </summary>
    public static IReadOnlyList<CleanedTranslationFile> CleanDefInjected(
        XDocument mergedDefs,
        IReadOnlyList<(string Key, string Text)> translations,
        ITypeMetadataProvider metadata)
    {
        ArgumentNullException.ThrowIfNull(mergedDefs);
        ArgumentNullException.ThrowIfNull(translations);
        ArgumentNullException.ThrowIfNull(metadata);

        // 原始键 → 译文（同键保留先出现者，对齐官方 SetOrAdd 前的重复处理）。
        var translationByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, text) in translations)
        {
            if (!string.IsNullOrWhiteSpace(key)) translationByKey.TryAdd(key, text ?? string.Empty);
        }

        // 按 Def 类型分组：类型名 → DefName → 字段键（官方每层用 ordinal 排序）。
        var defsByType = new Dictionary<string, List<XElement>>(StringComparer.Ordinal);
        if (mergedDefs.Root is not null)
        {
            foreach (var element in mergedDefs.Root.Elements())
            {
                var typeName = element.Name.LocalName;
                if ((string?)element.Element("defName") is not { Length: > 0 }) continue;
                if (!defsByType.TryGetValue(typeName, out var list))
                    defsByType[typeName] = list = new List<XElement>();
                list.Add(element);
            }
        }

        var translationTypes = translationByKey.Keys
            .Select(k => k.Split('.'))
            .Where(parts => parts.Length >= 3)
            .Select(parts => parts[0])
            .ToHashSet(StringComparer.Ordinal);

        var allTypes = defsByType.Keys.Concat(translationTypes)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToList();

        var files = new List<CleanedTranslationFile>();
        foreach (var defType in allTypes)
        {
            var extractor = new FieldPathExtractor(metadata);
            var matchedKeys = new HashSet<string>(StringComparer.Ordinal);
            var matched = new List<(string DefName, string ElementName, string English, string? Translation)>();
            var candidates = new List<(string DefName, string ElementName)>();
            var seenElements = new HashSet<string>(StringComparer.Ordinal);

            if (defsByType.TryGetValue(defType, out var defElements))
            {
                foreach (var def in defElements
                             .Select(e => (Name: (string)e.Element("defName")!, Element: e))
                             .OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    foreach (var field in extractor.Extract(defType, def.Element))
                    {
                        var fullKey = defType + "." + field.Key;
                        var normalizedKey = defType + "." + field.NormalizedKey;
                        // 官方按"建议路径"输出元素名；句柄形式与数字形式都可能出现在语言包里。
                        if (!seenElements.Add(field.Key)) continue;
                        candidates.Add((def.Name, field.Key));
                        var text = MatchTranslation(translationByKey, matchedKeys, fullKey, normalizedKey);
                        if (text is not null)
                            matched.Add((def.Name, field.Key, field.Text, text));
                        else if (!field.IsOptional)
                            matched.Add((def.Name, field.Key, field.Text, null));
                    }
                }
            }

            // 没匹配到任何现字段的翻译 → UNUSED（官方把指向不存在字段的项删除或标 UNUSED）。
            var unused = translationByKey
                .Where(kv => !matchedKeys.Contains(kv.Key)
                             && kv.Key.Split('.')[0] == defType
                             && kv.Key.Split('.').Length >= 3)
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .ToList();

            // 无任何译文也没有残留译文时不产出文件（避免清空空目录）。
            if (!matched.Any(m => m.Translation is not null) && unused.Count == 0) continue;

            var document = BuildDefInjectedDocument(matched, unused, seenElements);
            files.Add(new CleanedTranslationFile(
                $"DefInjected/{defType}/{defType}.xml",
                document));
        }

        return files;
    }

    /// <summary>
    /// 官方 `CleanupKeyedTranslations` 的静态移植（只规划、不写盘）：以 English `Keyed` 模板为骨架，
    /// 重新生成「`<!-- EN: 原文 -->` 注释 + 译文元素」结构；模板里没有的键归入 `Keyed/Unused.xml`。
    /// 官方按 Mod 目录删除重建 `Keyed/` 并逐个模板文件写回，这里输出相对路径与文件内容，由调用方落盘。
    /// </summary>
    public static IReadOnlyList<CleanedTranslationFile> CleanKeyed(
        IReadOnlyList<(string RelativePath, string TemplateXml)> templates,
        IReadOnlyDictionary<string, string> translations)
    {
        var files = new List<CleanedTranslationFile>();
        var used = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (relativePath, templateXml) in templates)
        {
            XDocument original;
            try
            {
                original = XDocument.Parse(templateXml, LoadOptions.PreserveWhitespace);
            }
            catch (XmlException)
            {
                continue;
            }

            if (original.Root is null) continue;
            var elements = original.Root.Elements().ToList();
            var root = new XElement(original.Root.Name);

            foreach (var element in elements)
            {
                var key = element.Name.LocalName;
                var english = element.Value.Trim();
                used.Add(key);
                if (english.Length > 0)
                    root.Add(new XComment(" EN: " + SanitizeComment(english.Replace("\n", "\\n")) + " "));

                var translated = translations.TryGetValue(key, out var value) ? EscapeNewlines(value) : "TODO";
                root.Add(new XElement(element.Name, translated));
                root.Add(new XComment("NEWLINE"));
            }

            files.Add(new CleanedTranslationFile(relativePath, FormatDocument(root)));
        }

        var unused = translations
            .Where(pair => !used.Contains(pair.Key) && IsValidElementName(pair.Key))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToArray();
        if (unused.Length > 0)
        {
            var root = new XElement("LanguageData");
            root.Add(new XComment(" UNUSED "));
            foreach (var (key, text) in unused)
            {
                root.Add(new XElement(key, EscapeNewlines(text)));
            }

            files.Add(new CleanedTranslationFile("Keyed/Unused.xml", FormatDocument(root)));
        }

        return files;
    }

    private static string FormatDocument(XElement root)
    {
        var document = new XDocument(new XDeclaration("1.0", "utf-8", null), root);
        return RemoveNewlineComments(document.ToString());
    }

    /// <summary>
    /// 旧式 `Backstories/Backstories.xml` 翻译的重写（官方 `CleanupDefInjectionsForDefType` 对
    /// BackstoryDef 的追加步骤）：把旧文件里的 title/description 等字段并入
    /// `DefInjected/BackstoryDef/BackstoryDef.xml`；找不到 def 的条目进 UNUSED 注释区。
    /// </summary>
    public static IReadOnlyList<CleanedTranslationFile> CleanBackstories(
        XDocument mergedDefs,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> legacyTranslations)
    {
        ArgumentNullException.ThrowIfNull(mergedDefs);
        ArgumentNullException.ThrowIfNull(legacyTranslations);

        var templates = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var element in mergedDefs.Root?.Elements() ?? [])
        {
            if (!string.Equals(element.Name.LocalName, "BackstoryDef", StringComparison.Ordinal)) continue;
            if ((string?)element.Element("defName") is { Length: > 0 } name) templates[name] = element;
        }

        var entries = new List<(string Key, string? English, string Text)>();
        var unused = new List<(string Key, string Text)>();
        foreach (var (defName, fields) in legacyTranslations.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            foreach (var field in LegacyBackstoryTranslations.Fields)
            {
                if (!fields.TryGetValue(field, out var text) || string.IsNullOrWhiteSpace(text)) continue;
                var key = defName + "." + field;
                if (!templates.TryGetValue(defName, out var template))
                {
                    unused.Add((key, text));
                    continue;
                }
                entries.Add((key, (string?)template.Element(field), text));
            }
        }

        if (entries.Count == 0 && unused.Count == 0) return [];

        var root = new XElement("LanguageData");
        foreach (var (key, english, text) in entries)
        {
            if (!IsValidElementName(key)) continue;
            if (!string.IsNullOrEmpty(english))
                root.Add(new XComment(" EN: " + SanitizeComment(english.Replace("\n", "\\n")) + " "));
            root.Add(new XElement(key, text));
        }

        if (unused.Count > 0)
        {
            root.Add(new XComment(" UNUSED "));
            foreach (var (key, text) in unused)
            {
                if (!IsValidElementName(key)) continue;
                root.Add(new XElement(key, text));
            }
        }

        return [new CleanedTranslationFile("DefInjected/BackstoryDef/BackstoryDef.xml", FormatDocument(root))];
    }

    private static string? MatchTranslation(
        IReadOnlyDictionary<string, string> translations,
        HashSet<string> matchedKeys,
        params string[] candidateKeys)
    {
        foreach (var key in candidateKeys)
        {
            if (translations.TryGetValue(key, out var text))
            {
                matchedKeys.Add(key);
                return text;
            }
        }

        return null;
    }

    private static string BuildDefInjectedDocument(
        IReadOnlyList<(string DefName, string ElementName, string English, string? Translation)> entries,
        IReadOnlyList<KeyValuePair<string, string>> unused,
        HashSet<string> emittedElements)
    {
        var root = new XElement("LanguageData");
        foreach (var group in entries.GroupBy(e => e.DefName))
        {
            foreach (var (defName, elementName, english, translation) in group)
            {
                if (!IsValidElementName(elementName)) continue;
                if (!emittedElements.Contains(elementName)) continue;
                if (!string.IsNullOrWhiteSpace(english))
                    root.Add(new XComment(" EN: " + SanitizeComment(english.Replace("\n", "\\n")) + " "));
                root.Add(new XElement(elementName, translation is null ? string.Empty : EscapeNewlines(translation)));
            }

            root.Add(new XComment("NEWLINE"));
        }

        if (unused.Count > 0)
        {
            root.Add(new XComment(" UNUSED "));
            foreach (var (key, text) in unused)
            {
                var elementName = key[(key.IndexOf('.') + 1)..];
                if (!IsValidElementName(elementName)) continue;
                root.Add(new XElement(elementName, EscapeNewlines(text)));
            }

            root.Add(new XComment("NEWLINE"));
        }

        var document = new XDocument(new XDeclaration("1.0", "utf-8", null), root);
        return RemoveNewlineComments(document.ToString());
    }

    private static string RemoveNewlineComments(string xml)
    {
        var builder = new StringBuilder();
        foreach (var line in xml.Split('\n'))
        {
            if (line.Trim() == "<!--NEWLINE-->") builder.Append('\n');
            else builder.Append(line).Append('\n');
        }

        return builder.ToString().TrimEnd('\n') + "\n";
    }

    private static string EscapeNewlines(string text) => text.Replace("\r\n", "\n").Replace("\n", "\\n");

    private static string SanitizeComment(string comment)
    {
        // XML 注释不能包含 "--"，也不能以 "-" 结尾。
        var sanitized = comment.Replace("--", "- -");
        return sanitized.TrimEnd('-');
    }

    private static readonly Regex ValidElementName = new(
        @"^[A-Za-z_][A-Za-z0-9_.\-]*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static bool IsValidElementName(string name) =>
        !string.IsNullOrWhiteSpace(name) && ValidElementName.IsMatch(name);
}
