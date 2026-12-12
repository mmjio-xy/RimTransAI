using System;
using System.Collections.Generic;
using System.Xml.Linq;

namespace RimTransAI.Loading;

/// <summary>
/// 静态模拟官方 `DefInjectionPackage.InjectIntoDefs` 的注入结果：把 DefInjected 译文写回合并后的 Defs 文档，
/// 输出“注入后视图”，便于导入/对比/预览。
/// <para>
/// 与官方的两点差异（已声明）：
/// 1. 官方只注入**当前语言**且在运行时对 def 对象反射赋值；这里只处理 XML 中存在的简单文本字段
///    （内含子元素的富文本不做改写，交由 UI 提示）。
/// 2. 官方有「`ImpliedDefs` 前后两条注入通道」以覆盖代码生成的 def；静态引擎没有代码 def，故只有一条通道。
/// </para>
/// </summary>
public static class DefInjectionApplier
{
    /// <summary>
    /// 返回应用译文后的 Defs 文档副本（不修改输入）。键匹配同时尝试官方建议路径
    /// （含句柄形态）与数字索引形态。
    /// </summary>
    public static XDocument Apply(
        XDocument defs,
        IReadOnlyDictionary<string, string> translations,
        ITypeMetadataProvider metadata,
        IReadOnlySet<string>? activeMods = null)
    {
        ArgumentNullException.ThrowIfNull(defs);
        ArgumentNullException.ThrowIfNull(translations);
        ArgumentNullException.ThrowIfNull(metadata);
        if (defs.Root is null) return new XDocument(defs);

        var clone = new XDocument(defs);
        if (clone.Root is null) return clone;
        var extractor = new FieldPathExtractor(metadata);
        foreach (var def in clone.Root.Elements())
        {
            if (ConditionalXml.Evaluate(def, activeMods) == ConditionState.Unsatisfied) continue;
            var defType = def.Name.LocalName;
            foreach (var field in extractor.Extract(defType, def, activeMods))
            {
                if (field.Element is null || field.Element.HasElements) continue;
                if (!TryFindTranslation(translations, defType, field, out var translation)) continue;
                field.Element.Value = UnescapeNewlines(translation);
            }
        }

        return clone;
    }

    private static bool TryFindTranslation(
        IReadOnlyDictionary<string, string> translations,
        string defType,
        ExtractedField field,
        out string translation)
    {
        var prefix = defType + ".";
        if (translations.TryGetValue(prefix + field.Key, out translation!)) return true;
        if (translations.TryGetValue(prefix + field.NormalizedKey, out translation!)) return true;
        // 兼容去掉 defName 相对路径的简写（部分旧语料直接以路径结尾存储）。
        if (translations.TryGetValue(field.Key, out translation!)) return true;
        if (translations.TryGetValue(field.NormalizedKey, out translation!)) return true;
        translation = string.Empty;
        return false;
    }

    private static string UnescapeNewlines(string text) =>
        text.Replace("\\n", "\n", StringComparison.Ordinal);
}
