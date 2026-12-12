using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RimTransAI.Loading;

/// <summary>字段模型提取出的一个候选：建议路径（句柄化）与规范化路径（数字索引）。</summary>
public sealed record ExtractedField(string Key, string NormalizedKey, string Text, bool IsOptional,
    ValueKind Kind = ValueKind.Scalar)
{
    /// <summary>字段对应的 XML 元素（可空）；译文注入时用于把译文写回元素文本。</summary>
    public XElement? Element { get; init; }
}

/// <summary>
/// §8.2/§9 的字段路径模型：以 C# 类型元数据（<see cref="TypeMetadata"/>）逐字段遍历 Def XML，
/// 复现官方 DefInjectionPackage 的键路径规则：
/// 字段名（含 LoadAlias）→ 列表元素用 [TranslationHandle] 句柄（无则数字索引）→ 嵌套类递归。
/// 官方在活对象上反射遍历；本类在 XML 上按同一字段模型遍历，因此只能覆盖“XML 可表达”的部分
/// （代码生成/默认值字段不在候选内）。
/// </summary>
public sealed class FieldPathExtractor
{
    private static readonly HashSet<string> NonFieldElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "defName", "Class", "Name", "ParentName", "Abstract", "Inherit", "MayRequire", "MayRequireAnyOf",
        "MayRequireAll", "First", "IgnoreIfNoTranslation",
    };

    /// <summary>1.7 TKey 属性名（TKeySystem.AttributeName）。</summary>
    private const string TKeyAttributeName = "TKey";

    private static readonly Regex StringFormatSymbolsRegex = new("{.*?}", RegexOptions.Compiled);

    private readonly ITypeMetadataProvider metadata;
    private readonly TextValueReader textReader = new();

    public FieldPathExtractor(ITypeMetadataProvider metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        this.metadata = metadata;
    }

    public IReadOnlyList<ExtractedField> Extract(string defType, XElement defElement, IReadOnlySet<string>? activeMods = null)
    {
        ArgumentNullException.ThrowIfNull(defElement);
        // 严格模式：def 根节点条件不满足时整 def 不可见（活动 Mod 未知时 fail-open 保留）。
        if (ConditionalXml.Evaluate(defElement, activeMods) == ConditionState.Unsatisfied)
            return Array.Empty<ExtractedField>();
        var type = metadata.Find(defType);
        if (type is null) return Array.Empty<ExtractedField>();
        var defName = (string?)defElement.Element("defName") ?? (string?)defElement.Attribute("Name");
        if (string.IsNullOrWhiteSpace(defName)) return Array.Empty<ExtractedField>();
        var results = new List<ExtractedField>();
        Walk(defElement, type, defName!, defName!, null, results, activeMods);
        return results;
    }

    private void Walk(
        XElement node, TypeMetadata type, string normalizedPath, string suggestedPath, string? tKeyBase,
        List<ExtractedField> results, IReadOnlySet<string>? activeMods)
    {
        foreach (var child in node.Elements())
        {
            if (NonFieldElements.Contains(child.Name.LocalName)) continue;
            // 官方严格模式跳过 MayRequire 不满足的节点（活动 Mod 未知时 fail-open）。
            if (ConditionalXml.Evaluate(child, activeMods) == ConditionState.Unsatisfied) continue;
            var field = type.FindField(child.Name.LocalName);
            if (field is null) continue;
            // 1.7 TKey：元素带 TKey 属性时，键路径整体替换为 defName + "." + TKey；
            // 其下 SlateRef 字段再追加 ".slateRef"（官方 1.7 语言包格式，如 OpportunitySite_BanditCamp.LetterLabelQuestExpired.slateRef）。
            var childTKey = (string?)child.Attribute(TKeyAttributeName) is { Length: > 0 } prefix
                ? DefNameOf(normalizedPath) + "." + prefix
                : tKeyBase;
            // SlateRef<T> 在 XML 中的值就是元素自身文本：官方反序列化把 InnerText 赋给内部 slateRef 字段，
            // 字段带 [MustTranslate_SlateRef]，walker 路径为 <字段>.slateRef。
            if (field.Kind == FieldKind.CustomType && field.FieldTypeName.Contains("SlateRef`1", StringComparison.Ordinal))
            {
                var slateText = textReader.Read(child).Value;
                if (!string.IsNullOrWhiteSpace(slateText))
                {
                    var slateKey = childTKey is not null
                        ? childTKey + ".slateRef"
                        : suggestedPath + "." + field.Name + ".slateRef";
                    results.Add(new ExtractedField(
                        slateKey,
                        normalizedPath + "." + field.Name + ".slateRef",
                        slateText,
                        field.MayTranslate,
                        ValueKind.SlateXml)
                    { Element = child });
                }
                continue;
            }
            switch (field.Kind)
            {
                case FieldKind.String:
                    EmitString(child, field, normalizedPath, suggestedPath, childTKey, results);
                    break;
                case FieldKind.StringCollection:
                    EmitStringCollection(child, field, normalizedPath, suggestedPath, results, activeMods);
                    break;
                case FieldKind.CustomType:
                {
                    // 抽象声明类型（如 CompProperties、RulePack）在 XML 上用 Class 属性指定具体子类，
                    // 优先按 Class 解析，回退到声明类型。
                    var className = (string?)child.Attribute("Class");
                    var declaredType = field.ElementTypeName ?? field.FieldTypeName;
                    var nested = !string.IsNullOrWhiteSpace(className)
                        ? metadata.Find(className!) ?? metadata.Find(declaredType)
                        : metadata.Find(declaredType);
                    if (nested is null) break;
                    Walk(child, nested, normalizedPath + "." + field.Name, suggestedPath + "." + field.Name, childTKey, results, activeMods);
                    break;
                }
                case FieldKind.CustomTypeCollection:
                {
                    // 列表元素可带 Class 属性指定具体子类（如 comps 里的 CompApparelReloadable），
                    // 官方 walker 用 li 元素的实际 Class 反序列化，而不是字段声明类型。
                    var defaultType = metadata.Find(field.ElementTypeName!);
                    var items = child.Elements("li").WhereSatisfied(activeMods).ToList();
                    var elementType = items
                        .Select(li => (string?)li.Attribute("Class"))
                        .Where(name => !string.IsNullOrWhiteSpace(name))
                        .Select(name => metadata.Find(name!))
                        .FirstOrDefault(type => type is not null) ?? defaultType;
                    if (elementType is null) break;
                    var handles = ComputeHandles(items, elementType);
                    for (var i = 0; i < items.Count; i++)
                    {
                        var itemType = (string?)items[i].Attribute("Class") is { Length: > 0 } className
                            ? metadata.Find(className) ?? elementType
                            : elementType;
                        var segment = handles[i] ?? i.ToString();
                        Walk(items[i], itemType,
                            normalizedPath + "." + field.Name + "." + i,
                            suggestedPath + "." + field.Name + "." + segment,
                            childTKey,
                            results,
                            activeMods);
                    }
                    break;
                }
            }
        }
    }

    private void EmitString(XElement element, TypeFieldMetadata field, string normalizedPath, string suggestedPath, string? tKeyBase, List<ExtractedField> results)
    {
        if (field.NoTranslate || field.Unsaved || field.IsDefReference) return;
        var text = textReader.Read(element).Value;
        if (string.IsNullOrWhiteSpace(text)) return;
        // SlateRef 字段（[MustTranslate_SlateRef]）在官方 walker 中路径追加 ".slateRef"。
        var suffix = field.MustTranslateSlateRef ? ".slateRef" : string.Empty;
        var key = tKeyBase is not null
            ? tKeyBase + suffix
            : suggestedPath + "." + field.Name + suffix;
        results.Add(new ExtractedField(
            key,
            normalizedPath + "." + field.Name + suffix,
            text,
            field.MayTranslate,
            string.IsNullOrEmpty(suffix) ? ValueKind.Scalar : ValueKind.SlateXml)
        { Element = element });
    }

    /// <summary>
    /// 官方 walker 对 IEnumerable&lt;string&gt; 是“集合整体”注册（isCollection），注入时按元素索引或
    /// TKey 短路径生效；导出键因此是逐元素形态：带 TKey 的节点 → defName + "." + TKey，
    /// 否则 normalized 数字索引（官方 1.7 语言包即如此，如 AnestheticHigh.stages.0 与 GameplayTips.DismissLetters）。
    /// </summary>
    private void EmitStringCollection(
        XElement element, TypeFieldMetadata field, string normalizedPath, string suggestedPath,
        List<ExtractedField> results, IReadOnlySet<string>? activeMods = null)
    {
        if (field.NoTranslate || field.Unsaved) return;
        var defName = DefNameOf(normalizedPath);
        var items = element.Elements("li").WhereSatisfied(activeMods).ToList();
        for (var i = 0; i < items.Count; i++)
        {
            var text = textReader.Read(items[i]).Value;
            if (string.IsNullOrWhiteSpace(text)) continue;
            var tKey = (string?)items[i].Attribute(TKeyAttributeName);
            results.Add(new ExtractedField(
                tKey is not null ? defName + "." + tKey : suggestedPath + "." + field.Name + "." + i,
                normalizedPath + "." + field.Name + "." + i,
                text,
                field.MayTranslate,
                ValueKind.ListItem)
            { Element = items[i] });
        }
    }

    private static string DefNameOf(string normalizedPath)
    {
        var dot = normalizedPath.IndexOf('.');
        return dot < 0 ? normalizedPath : normalizedPath[..dot];
    }

    /// <summary>
    /// 官方 TranslationHandleUtility.GetBestHandleWithIndexForListElement：取元素上 [TranslationHandle]
    /// （Priority 最大且值非空）字段的文本 → NormalizedHandle；同一列表内重复句柄追加 "-序号"。
    /// </summary>
    private string?[] ComputeHandles(List<XElement> items, TypeMetadata elementType)
    {
        var result = new string?[items.Count];
        var handleFields = elementType.Fields
            .Where(f => f.HasTranslationHandle)
            .OrderByDescending(f => f.TranslationHandlePriority)
            .ToArray();
        if (handleFields.Length == 0) return result;

        var raw = new string?[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            foreach (var field in handleFields)
            {
                var value = HandleText(items[i], field);
                if (value is null) continue;
                var normalized = NormalizeHandle(value);
                if (normalized.Length == 0) continue;
                raw[i] = normalized;
                break;
            }
        }

        for (var i = 0; i < items.Count; i++)
        {
            var handle = raw[i];
            if (handle is null) continue;
            var occurrence = 0;
            var duplicates = 0;
            for (var j = 0; j < items.Count; j++)
            {
                if (raw[j] is null || !HandlesMatch(raw[j]!, handle)) continue;
                if (j == i) occurrence = duplicates;
                duplicates++;
            }
            result[i] = duplicates <= 1 ? handle : handle + "-" + occurrence;
        }
        return result;
    }

    private static string? HandleText(XElement element, TypeFieldMetadata field)
    {
        var name = field.StaticSourceName ?? field.Name;
        var child = element.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase));
        if (child is null) return null;
        var text = child.Value.Trim();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static bool HandlesMatch(string left, string right) => NormalizeHandle(left) == right;

    /// <summary>官方 TranslationHandleUtility.NormalizedHandle 的移植。</summary>
    internal static string NormalizeHandle(string handle)
    {
        if (string.IsNullOrWhiteSpace(handle)) return handle;
        handle = handle.Trim();
        handle = handle.Replace(' ', '_');
        handle = handle.Replace('\n', '_');
        handle = handle.Replace("\r", string.Empty);
        handle = handle.Replace('\t', '_');
        handle = handle.Replace(".", string.Empty);
        handle = handle.Replace("-", string.Empty);
        handle = StringFormatSymbolsRegex.Replace(handle, string.Empty);
        var builder = new StringBuilder(handle.Length);
        foreach (var c in handle)
        {
            if ("qwertyuiopasdfghjklzxcvbnmQWERTYUIOPASDFGHJKLZXCVBNM1234567890-_".IndexOf(c) >= 0)
            {
                builder.Append(c);
            }
        }
        handle = builder.ToString();
        builder.Clear();
        for (var i = 0; i < handle.Length; i++)
        {
            if (i == 0 || handle[i] != '_' || handle[i - 1] != '_') builder.Append(handle[i]);
        }
        handle = builder.ToString().Trim('_');
        if (handle.Length > 0 && handle.All(char.IsDigit)) handle = "_" + handle;
        return handle;
    }
}

/// <summary>把字段模型提取结果转成编辑器用的 <see cref="TranslationCandidate"/> 流。</summary>
public static class FieldModelDefInjectedExtractor
{
    public static IEnumerable<TranslationCandidate> Extract(
        CollectedXml collected, ITypeMetadataProvider metadata, IReadOnlySet<string>? activeMods = null)
    {
        ArgumentNullException.ThrowIfNull(collected);
        var root = collected.Document.Root;
        if (root is null) yield break;
        foreach (var def in root.Elements())
        {
            var defType = def.Name.LocalName;
            if (string.Equals(defType, "Defs", StringComparison.Ordinal)) continue;
            var defName = (string?)def.Element("defName") ?? (string?)def.Attribute("Name");
            if (string.IsNullOrWhiteSpace(defName)) continue;
            foreach (var candidate in ExtractElement(defType, def, defName!, collected.Source, collected.Marks, metadata, activeMods))
                yield return candidate;
        }
    }

    /// <summary>对单个（继承合并后的）def 元素按 C# 字段模型生成候选。</summary>
    public static IEnumerable<TranslationCandidate> ExtractElement(
        string defType, XElement def, string defName, XmlSource source, IReadOnlyList<OverReport> marks,
        ITypeMetadataProvider metadata, IReadOnlySet<string>? activeMods = null)
    {
        var extractor = new FieldPathExtractor(metadata);
        foreach (var field in extractor.Extract(defType, def, activeMods))
        {
            var path = FieldPath.Parse(field.Key);
            var key = $"{defType}.{field.Key}";
            var layer = LoadingKey.LayerOf(source.RelativePath);
            var binding = new TranslationBinding(
                TargetId.ForDef(TranslationChannel.DefInjected, defType, defName, path),
                new KeyForms(key, field.Key, field.Key, field.Key),
                new AssetRef(source.PackageId, layer, source.RelativePath, source.RelativePath),
                new OutputRef(source.PackageId, layer, string.Empty, string.Empty),
                field.Kind);
            var value = field.Kind == ValueKind.SlateXml
                ? TranslationValue.SlateXml(field.Text)
                : new TranslationValue(field.Kind, field.Text);
            yield return new TranslationCandidate(
                key,
                field.Text,
                defName,
                new SourceLocation(source.PackageId, source.RelativePath),
                marks,
                Binding: binding,
                Value: value);
        }
    }
}
