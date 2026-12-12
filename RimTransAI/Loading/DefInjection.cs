using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RimTransAI.Loading;

/// <summary>一次注入通道的结果（对应官方 DefInjectionPackage 的注入统计与错误）。</summary>
public sealed record DefInjectionResult(
    int Applied,
    int Unmatched,
    int Blocked,
    IReadOnlyList<string> Diagnostics)
{
    public static DefInjectionResult Empty { get; } = new(0, 0, 0, []);
}

/// <summary>
/// §4 DefInjectionPackage 的静态移植：把语言包键（`DefType.DefName.字段路径`）注入 Def 文档，
/// 复现官方两条通道（ImpliedDefs 前 / 后）的应用语义。第一通道作用于 XML 载入的全部 def；
/// 第二通道只覆盖 ImpliedDefs（代码生成）新增的 def —— 静态引擎无法执行 ImpliedDefs，由调用方
/// 提供的工厂为第二通道合成 def，未合成的键按"静态不可见"记诊断。
/// </summary>
public static class DefInjection
{
    /// <summary>单通道注入：键按 DefType.DefName 定位 def，再按字段路径（数字索引 / 句柄 / 字段名）定位文本节点。</summary>
    public static DefInjectionResult Inject(
        XDocument defs,
        IEnumerable<(string Key, string Text)> entries,
        ITypeMetadataProvider? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(defs);
        ArgumentNullException.ThrowIfNull(entries);

        var applied = 0;
        var unmatched = 0;
        var blocked = 0;
        var diagnostics = new List<string>();

        foreach (var (key, text) in entries)
        {
            var segments = key.Split('.');
            if (segments.Length < 3)
            {
                unmatched++;
                diagnostics.Add($"注入失败：键 `{key}` 不足三段（DefType.DefName.字段路径）。");
                continue;
            }

            var defType = segments[0];
            var defName = segments[1];
            var def = FindDef(defs, defType, defName);
            if (def is null)
            {
                unmatched++;
                continue;
            }

            var path = segments.Skip(2).ToArray();
            var target = Walk(def, defType, path, metadata, out var field, out var reason);
            if (target is null || field is null)
            {
                unmatched++;
                if (reason is not null) diagnostics.Add($"注入失败：`{key}`（{reason}）");
                continue;
            }

            if (field.NoTranslate || field.Unsaved)
            {
                blocked++;
                diagnostics.Add($"注入被拒绝：`{key}` 对应字段被标记 {(field.NoTranslate ? "NoTranslate" : "Unsaved")}。");
                continue;
            }

            target.Value = text;
            applied++;
        }

        return new DefInjectionResult(applied, unmatched, blocked, diagnostics);
    }

    /// <summary>
    /// 两条通道注入：第一通道（ImpliedDefs 前）注入 XML 中已存在的 def；第二通道（ImpliedDefs 后）
    /// 用 <paramref name="impliedDefFactory"/> 合成代码生成 def 后再注入，工厂返回 null 时记为静态不可见。
    /// </summary>
    public static DefInjectionResult InjectTwoChannels(
        XDocument defs,
        IEnumerable<(string Key, string Text)> beforeImpliedDefs,
        IEnumerable<(string Key, string Text)> afterImpliedDefs,
        Func<string, XElement?>? impliedDefFactory = null,
        ITypeMetadataProvider? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(defs);
        ArgumentNullException.ThrowIfNull(beforeImpliedDefs);
        ArgumentNullException.ThrowIfNull(afterImpliedDefs);

        var first = Inject(defs, beforeImpliedDefs, metadata);

        var secondEntries = new List<(string, string)>();
        var diagnostics = new List<string>(first.Diagnostics);
        foreach (var (key, text) in afterImpliedDefs)
        {
            var segments = key.Split('.');
            if (segments.Length >= 3 && FindDef(defs, segments[0], segments[1]) is null &&
                impliedDefFactory is not null)
            {
                var synthesized = impliedDefFactory(segments[0]);
                if (synthesized is null)
                {
                    diagnostics.Add($"第二通道跳过：`{key}` 的 def 由 ImpliedDefs 生成，但未提供静态合成。");
                    continue;
                }

                var root = defs.Root;
                if (root is null) throw new ArgumentException("Defs 文档缺少根元素。", nameof(defs));
                root.Add(synthesized);
            }
            secondEntries.Add((key, text));
        }

        var second = Inject(defs, secondEntries, metadata);
        diagnostics.AddRange(second.Diagnostics);
        return new DefInjectionResult(
            first.Applied + second.Applied,
            first.Unmatched + second.Unmatched,
            first.Blocked + second.Blocked,
            diagnostics);
    }

    private static XElement? FindDef(XDocument defs, string defType, string defName)
        => defs.Root?
            .Elements()
            .FirstOrDefault(e =>
                string.Equals(e.Name.LocalName, defType, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.Element("defName")?.Value.Trim(), defName, StringComparison.Ordinal));

    /// <summary>沿字段路径下钻：字段名 → 子元素；数字索引 / 句柄 → 列表元素；`slateRef` 尾段 → 文本节点。</summary>
    private static XElement? Walk(
        XElement def,
        string typeName,
        IReadOnlyList<string> path,
        ITypeMetadataProvider? metadata,
        out TypeFieldMetadata? leafField,
        out string? reason)
    {
        leafField = null;
        reason = null;
        var element = def;
        var currentType = typeName;

        for (var i = 0; i < path.Count; i++)
        {
            var segment = path[i];
            var meta = metadata?.Find(currentType);

            if (segment == "slateRef" && i == path.Count - 1)
            {
                // SlateRef 结构：键以 `.字段.slateRef` 结尾，文本在字段元素上。
                continue;
            }

            var field = meta?.FindField(segment);
            if (field is not null)
            {
                if (field.Kind == FieldKind.String)
                {
                    if (i != path.Count - 1)
                    {
                        reason = $"字段 `{segment}` 是字符串，不能再下钻";
                        return null;
                    }
                    leafField = field;
                    return element.Element(segment);
                }

                if (field.Kind == FieldKind.StringCollection)
                {
                    var container = element.Element(segment);
                    if (container is null) { reason = $"缺少列表元素 `{segment}`"; return null; }
                    if (i == path.Count - 1)
                    {
                        leafField = field;
                        return container;
                    }

                    if (int.TryParse(path[i + 1], out var itemIndex))
                    {
                        leafField = field;
                        i++;
                        return container.Elements().ElementAtOrDefault(itemIndex);
                    }

                    reason = $"字符串列表 `{segment}` 需要数字索引";
                    return null;
                }

                if (field.Kind == FieldKind.CustomType)
                {
                    leafField = field;
                    if (i == path.Count - 1)
                    {
                        reason = $"字段 `{segment}` 是类类型，缺少末级文本字段";
                        return null;
                    }
                    var child = element.Element(segment);
                    if (child is null) { reason = $"缺少元素 `{segment}`"; return null; }
                    element = child;
                    currentType = field.FieldTypeName ?? currentType;
                    continue;
                }

                if (field.Kind == FieldKind.CustomTypeCollection)
                {
                    var container = element.Element(segment);
                    if (container is null) { reason = $"缺少列表元素 `{segment}`"; return null; }
                    var items = container.Elements().ToList();
                    var elementType = items.Select(e => e.Attribute("Class")?.Value)
                        .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? field.ElementTypeName;
                    if (i + 1 >= path.Count)
                    {
                        reason = $"列表 `{segment}` 缺少索引/句柄段";
                        return null;
                    }

                    var next = path[i + 1];
                    XElement? item = int.TryParse(next, out var index)
                        ? (index >= 0 && index < items.Count ? items[index] : null)
                        : ResolveByHandle(items, next, elementType, metadata);
                    if (item is null)
                    {
                        reason = $"列表 `{segment}` 中找不到索引/句柄 `{next}`";
                        return null;
                    }
                    element = item;
                    currentType = item.Attribute("Class")?.Value ?? elementType ?? currentType;
                    leafField = new TypeFieldMetadata { Name = path[i + 1], Kind = FieldKind.CustomType };
                    i++;
                    continue;
                }
            }

            // 无语义元数据时的纯 XML 下钻（§8 AST 路径）。
            if (int.TryParse(segment, out var xmlIndex))
            {
                element = element.Elements().ElementAtOrDefault(xmlIndex);
                leafField = new TypeFieldMetadata { Name = segment, Kind = FieldKind.String };
                if (element is null) { reason = $"索引 `{segment}` 越界"; return null; }
                continue;
            }

            var direct = element.Element(segment);
            if (direct is not null)
            {
                element = direct;
                leafField = new TypeFieldMetadata { Name = segment, Kind = FieldKind.String };
                continue;
            }

            reason = $"无法解析路径段 `{segment}`";
            return null;
        }

        // 末级：最后一个字段名对应的文本元素。
        leafField ??= new TypeFieldMetadata { Name = path[^1], Kind = FieldKind.String };
        return element.Element(path[^1]) ?? element;
    }

    private static XElement? ResolveByHandle(
        IReadOnlyList<XElement> items,
        string handle,
        string? elementTypeName,
        ITypeMetadataProvider? metadata)
    {
        var normalized = NormalizeHandle(handle);
        if (elementTypeName is null || metadata?.Find(elementTypeName) is not { } type) return null;

        var handleFields = type.Fields.Where(f => f.HasTranslationHandle).ToArray();
        foreach (var field in handleFields)
        {
            var name = field.StaticSourceName ?? field.Name;
            foreach (var item in items)
            {
                var text = item.Elements()
                    .FirstOrDefault(e => string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))?.Value;
                if (text is not null && NormalizeHandle(text) == normalized)
                    return item;
            }
        }
        return null;
    }

    internal static string NormalizeHandle(string handle)
        => FieldPathExtractor.NormalizeHandle(handle);
}
