using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace RimTransAI.Loading;

/// <summary>
/// 旧式 `Backstories/Backstories.xml` 翻译的解析（官方 `BackstoryTranslationUtility` 的静态移植输入）。
/// 结构：`&lt;Backstories&gt;&lt;Backstory&gt;&lt;defName&gt;X&lt;/defName&gt;&lt;title&gt;…&lt;/title&gt;…`。
/// 输出：defName → (字段名 → 译文)；只保留官方会注入的字段，空值丢弃。
/// </summary>
public static class LegacyBackstoryTranslations
{
    /// <summary>官方 BackstoryDef 注入的字段（`BackstoryTranslationUtility` 使用的五种）。</summary>
    public static readonly IReadOnlyList<string> Fields =
        ["title", "titleFemale", "titleShort", "titleShortFemale", "description"];

    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Parse(XDocument? document)
    {
        var result = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        if (document?.Root is null) return result;

        var backstories = string.Equals(document.Root.Name.LocalName, "Backstories", StringComparison.Ordinal)
            ? document.Root.Elements()
            : document.Root.Elements().SelectMany(element => element.Name.LocalName == "Backstories" ? element.Elements() : [element]);

        foreach (var backstory in backstories)
        {
            var defName = (string?)backstory.Element("defName");
            if (string.IsNullOrWhiteSpace(defName)) continue;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in Fields)
            {
                var text = (string?)backstory.Element(field);
                if (!string.IsNullOrWhiteSpace(text)) fields[field] = text.Trim();
            }
            if (fields.Count > 0) result[defName.Trim()] = fields;
        }

        return result;
    }
}
