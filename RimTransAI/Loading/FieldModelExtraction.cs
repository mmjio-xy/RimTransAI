using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RimTransAI.Loading;

/// <summary>字段模型提取出的一个候选：建议路径（句柄化）与规范化路径（数字索引）。</summary>
public sealed record ExtractedField(string Key, string NormalizedKey, string Text, bool IsOptional);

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

    public IReadOnlyList<ExtractedField> Extract(string defType, XElement defElement)
    {
        ArgumentNullException.ThrowIfNull(defElement);
        var type = metadata.Find(defType);
        if (type is null) return Array.Empty<ExtractedField>();
        var defName = (string?)defElement.Element("defName") ?? (string?)defElement.Attribute("Name");
        if (string.IsNullOrWhiteSpace(defName)) return Array.Empty<ExtractedField>();
        var results = new List<ExtractedField>();
        Walk(defElement, type, defName!, defName!, results);
        return results;
    }

    private void Walk(XElement node, TypeMetadata type, string normalizedPath, string suggestedPath, List<ExtractedField> results)
    {
        foreach (var child in node.Elements())
        {
            if (NonFieldElements.Contains(child.Name.LocalName)) continue;
            var field = type.FindField(child.Name.LocalName);
            if (field is null) continue;
            switch (field.Kind)
            {
                case FieldKind.String:
                    EmitString(child, field, normalizedPath, suggestedPath, results);
                    break;
                case FieldKind.StringCollection:
                    EmitStringCollection(child, field, normalizedPath, suggestedPath, results);
                    break;
                case FieldKind.CustomType:
                {
                    var nested = metadata.Find(field.FieldTypeName);
                    if (nested is null) break;
                    Walk(child, nested, normalizedPath + "." + field.Name, suggestedPath + "." + field.Name, results);
                    break;
                }
                case FieldKind.CustomTypeCollection:
                {
                    var elementType = metadata.Find(field.ElementTypeName!);
                    if (elementType is null) break;
                    var items = child.Elements("li").ToList();
                    var handles = ComputeHandles(items, elementType);
                    for (var i = 0; i < items.Count; i++)
                    {
                        var segment = handles[i] ?? i.ToString();
                        Walk(items[i], elementType,
                            normalizedPath + "." + field.Name + "." + i,
                            suggestedPath + "." + field.Name + "." + segment,
                            results);
                    }
                    break;
                }
            }
        }
    }

    private void EmitString(XElement element, TypeFieldMetadata field, string normalizedPath, string suggestedPath, List<ExtractedField> results)
    {
        if (field.NoTranslate || field.Unsaved || field.IsDefReference) return;
        var text = textReader.Read(element).Value;
        if (string.IsNullOrWhiteSpace(text)) return;
        // 1.7 TKey：节点带 TKey 属性时键为 defName + "." + TKey（TKeySystem.Parse 的 tKeyPath）。
        var tKey = (string?)element.Attribute(TKeyAttributeName);
        results.Add(new ExtractedField(
            tKey is not null ? DefNameOf(normalizedPath) + "." + tKey : suggestedPath + "." + field.Name,
            normalizedPath + "." + field.Name,
            text,
            field.MayTranslate));
    }

    /// <summary>
    /// 官方 walker 对 IEnumerable&lt;string&gt; 是“集合整体”注册（isCollection），注入时按元素索引或
    /// TKey 短路径生效；导出键因此是逐元素形态：带 TKey 的节点 → defName + "." + TKey，
    /// 否则 normalized 数字索引（官方 1.7 语言包即如此，如 AnestheticHigh.stages.0 与 GameplayTips.DismissLetters）。
    /// </summary>
    private void EmitStringCollection(XElement element, TypeFieldMetadata field, string normalizedPath, string suggestedPath, List<ExtractedField> results)
    {
        if (field.NoTranslate || field.Unsaved) return;
        var defName = DefNameOf(normalizedPath);
        var items = element.Elements("li").ToList();
        for (var i = 0; i < items.Count; i++)
        {
            var text = textReader.Read(items[i]).Value;
            if (string.IsNullOrWhiteSpace(text)) continue;
            var tKey = (string?)items[i].Attribute(TKeyAttributeName);
            results.Add(new ExtractedField(
                tKey is not null ? defName + "." + tKey : suggestedPath + "." + field.Name + "." + i,
                normalizedPath + "." + field.Name + "." + i,
                text,
                field.MayTranslate));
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
    public static IEnumerable<TranslationCandidate> Extract(CollectedXml collected, ITypeMetadataProvider metadata)
    {
        ArgumentNullException.ThrowIfNull(collected);
        var root = collected.Document.Root;
        if (root is null) yield break;
        var extractor = new FieldPathExtractor(metadata);
        foreach (var def in root.Elements())
        {
            var defType = def.Name.LocalName;
            if (string.Equals(defType, "Defs", StringComparison.Ordinal)) continue;
            var defName = (string?)def.Element("defName") ?? (string?)def.Attribute("Name");
            if (string.IsNullOrWhiteSpace(defName)) continue;
            foreach (var field in extractor.Extract(defType, def))
            {
                yield return new TranslationCandidate(
                    $"{defType}.{field.Key}",
                    field.Text,
                    defName!,
                    new SourceLocation(collected.Source.PackageId, collected.Source.RelativePath),
                    collected.Marks);
            }
        }
    }
}
