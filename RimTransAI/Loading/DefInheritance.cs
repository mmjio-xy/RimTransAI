using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace RimTransAI.Loading;

/// <summary>继承解析后的 def：合并后的 XML、来源与报告标记。</summary>
public sealed record InheritedDef(XElement Element, XmlSource Source, IReadOnlyList<OverReport> Marks);

public sealed record InheritanceInput(CollectedXml Document, int ModOrder);

/// <summary>
/// §2.5 官方 <c>XmlInheritance</c> 的静态移植：两阶段（注册 → 解析）合并 ParentName 节点。
/// 纯静态、不执行游戏；用于让 DefInjected 键生成看到与游戏一致的 def 形状
/// （父 def 的字段、列表合并、Inherit="false" 替换、跨 Mod 父节点选择）。
/// </summary>
public sealed class DefInheritance
{
    private const string NameAttributeName = "Name";
    private const string ParentNameAttributeName = "ParentName";
    private const string InheritAttributeName = "Inherit";

    private sealed class Node
    {
        public required XElement Element { get; init; }
        public required int ModOrder { get; init; }
        public required XmlSource Source { get; init; }
        public required IReadOnlyList<OverReport> Marks { get; init; }
        public Node? Parent { get; set; }
        public XElement? Resolved { get; set; }
        public bool Resolving { get; set; }
    }

    public static IReadOnlyList<InheritedDef> Apply(IReadOnlyList<InheritanceInput> inputs, List<string> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(diagnostics);

        // 阶段 1：按顶层元素顺序注册继承节点（带 Name 或 ParentName 属性的节点）。
        var nodes = new List<Node>();
        var byName = new Dictionary<string, List<Node>>(StringComparer.Ordinal);
        foreach (var input in inputs)
        {
            foreach (var element in input.Document.Document.Root?.Elements() ?? [])
            {
                var name = (string?)element.Attribute(NameAttributeName);
                var parentName = (string?)element.Attribute(ParentNameAttributeName);
                if (name is null && parentName is null) continue;

                var node = new Node
                {
                    Element = element,
                    ModOrder = input.ModOrder,
                    Source = input.Document.Source,
                    Marks = input.Document.Marks,
                };
                if (name is not null)
                {
                    if (byName.TryGetValue(name, out var existing))
                    {
                        if (existing.Any(n => n.ModOrder == input.ModOrder))
                        {
                            diagnostics.Add($"继承节点 `{name}` 在 `{input.Document.Source.RelativePath}` 重复注册（同 Mod 内名称已占用），已跳过。");
                            continue;
                        }
                    }
                    else
                    {
                        existing = [];
                        byName.Add(name, existing);
                    }
                    existing.Add(node);
                }
                nodes.Add(node);
            }
        }

        // 阶段 2：解析父节点并递归合并（父先于子）。
        foreach (var node in nodes)
        {
            var parentName = (string?)node.Element.Attribute(ParentNameAttributeName);
            if (parentName is not null) node.Parent = GetBestParent(node, parentName, byName, diagnostics);
        }
        foreach (var node in nodes) Resolve(node, diagnostics);

        // 输出：按输入顺序保留所有顶层元素；普通 def 直接使用原元素，继承节点使用合并结果。
        var inherited = new Dictionary<XElement, Node>(ReferenceEqualityComparer.Instance);
        foreach (var node in nodes) inherited[node.Element] = node;
        var result = new List<InheritedDef>();
        foreach (var input in inputs)
        {
            foreach (var element in input.Document.Document.Root?.Elements() ?? [])
            {
                if (inherited.TryGetValue(element, out var node))
                    result.Add(new InheritedDef(node.Resolved ?? new XElement(element), node.Source, node.Marks));
                else
                    result.Add(new InheritedDef(element, input.Document.Source, input.Document.Marks));
            }
        }
        return result;
    }

    private static Node? GetBestParent(Node node, string parentName, Dictionary<string, List<Node>> byName, List<string> diagnostics)
    {
        if (!byName.TryGetValue(parentName, out var candidates))
        {
            diagnostics.Add($"找不到 ParentName `{parentName}`（节点 `{node.Element.Name.LocalName}`，来源 `{node.Source.RelativePath}`），按无父节点处理。");
            return null;
        }

        if (node.ModOrder == 0)
        {
            // 官方 GetBestParentFor（node.mod == null）：优先 Core 的父，否则取注册顺序中的第一个候选。
            return candidates.FirstOrDefault(c => c.ModOrder == 0) ?? candidates[0];
        }

        // 官方：只接受非 Core（mod != null）且加载顺序 ≤ 本 Mod 的最大者；找不到时仅回退 Core，不再回退更晚 Mod。
        var best = candidates
            .Where(c => c.ModOrder != 0 && c.ModOrder <= node.ModOrder)
            .OrderByDescending(c => c.ModOrder)
            .FirstOrDefault();
        if (best is not null) return best;
        var core = candidates.FirstOrDefault(c => c.ModOrder == 0);
        if (core is null)
        {
            diagnostics.Add($"ParentName `{parentName}` 没有可用于节点 `{node.Element.Name.LocalName}`（来源 `{node.Source.RelativePath}`）的父节点（只允许更早加载的 Mod 或 Core），按无父节点处理。");
        }
        return core;
    }

    private static void Resolve(Node node, List<string> diagnostics)
    {
        if (node.Resolved is not null) return;
        if (node.Resolving)
        {
            diagnostics.Add($"继承出现循环：`{node.Element.Name.LocalName}`（`{node.Source.RelativePath}`），按无父节点处理。");
            node.Resolved = new XElement(node.Element);
            return;
        }
        node.Resolving = true;
        try
        {
            if (node.Parent is null)
            {
                node.Resolved = new XElement(node.Element);
                return;
            }
            CheckDuplicateNodes(node.Element, diagnostics, node.Source.RelativePath);
            if (node.Parent.Resolved is null) Resolve(node.Parent, diagnostics);
            if (node.Parent.Resolved is null)
            {
                node.Resolved = new XElement(node.Element);
                return;
            }
            var current = new XElement(node.Parent.Resolved!);
            MergeInto(current, node.Element);
            node.Resolved = current;
        }
        finally
        {
            node.Resolving = false;
        }
    }

    /// <summary>官方 CheckForDuplicateNodes：同一 XML 块内非列表字段出现同名子元素只记录错误，不中止合并。</summary>
    private static void CheckDuplicateNodes(XElement element, List<string> diagnostics, string sourcePath)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var child in element.Elements())
        {
            if (!IsListElement(child) && !seen.Add(child.Name.LocalName))
            {
                var host = (string?)element.Attribute(NameAttributeName) ?? element.Name.LocalName;
                diagnostics.Add($"继承节点 `{host}` 存在重复 XML 子节点 `{child.Name.LocalName}`（来源 `{sourcePath}`）；官方同样只记录错误，合并按最后出现者处理。");
            }
            CheckDuplicateNodes(child, diagnostics, sourcePath);
        }
    }

    /// <summary>
    /// 官方 <c>XmlInheritance.RecursiveNodeCopyOverwriteElements</c> 的移植：
    /// 属性整体替换；子文本覆盖时丢弃父元素；li 或允许重复字段元素追加；其余按名称递归合并。
    /// </summary>
    private static void MergeInto(XElement current, XElement child)
    {
        var inherit = (string?)child.Attribute(InheritAttributeName);
        if (string.Equals(inherit, "false", StringComparison.OrdinalIgnoreCase))
        {
            // 官方 Inherit="false"：清空当前子节点、追加子节点；父属性保留，子属性覆盖（Inherit 除外）。
            current.ReplaceNodes(child.Nodes().Select(CloneNode));
            foreach (var attribute in child.Attributes()
                         .Where(a => !string.Equals(a.Name.LocalName, InheritAttributeName, StringComparison.Ordinal)))
            {
                current.SetAttributeValue(attribute.Name, attribute.Value);
            }
            return;
        }

        current.ReplaceAttributes(child.Attributes().Select(a => new XAttribute(a.Name, a.Value)).ToArray());

        // 官方取最后一个文本节点（不 Trim；XmlDocument 已丢弃纯空白文本）。
        var childText = child.Nodes().OfType<XText>().LastOrDefault(t => !string.IsNullOrWhiteSpace(t.Value));
        if (childText is not null)
        {
            current.ReplaceNodes(new XText(childText.Value));
            return;
        }

        var childElements = child.Elements().ToArray();
        if (childElements.Length == 0)
        {
            // 子节点无元素：父有元素时保留父形状；否则清空。
            if (!current.Elements().Any()) current.ReplaceNodes([]);
            return;
        }

        foreach (var item in childElements)
        {
            if (IsListElement(item))
            {
                current.Add(new XElement(item));
                continue;
            }
            var existing = current.Elements().FirstOrDefault(e => e.Name == item.Name);
            if (existing is not null) MergeInto(existing, item);
            else current.Add(new XElement(item));
        }
    }

    private static XNode CloneNode(XNode node) => node switch
    {
        XElement element => new XElement(element),
        XCData cdata => new XCData(cdata.Value),
        XText text => new XText(text.Value),
        XComment comment => new XComment(comment.Value),
        _ => new XText(node.ToString()),
    };

    private static bool IsListElement(XElement node)
    {
        if (node.Name.LocalName == "li") return true;
        var parentName = node.Parent?.Name.LocalName;
        return parentName is not null && XmlInheritanceAllowDuplicateFields.Contains(parentName);
    }

    /// <summary>
    /// 官方 <c>[XmlInheritanceAllowDuplicateNodes]</c> 标注的字段名（1.7 反编译全集）：这些字段的
    /// 元素（非 li）在继承合并时按追加处理，而不是按名称合并。
    /// </summary>
    private static readonly HashSet<string> XmlInheritanceAllowDuplicateFields = new(StringComparer.Ordinal)
    {
        "descriptionHyperlinks",
        "forcedTraits",
        "disallowedTraitsWithDegree",
        "agreeableTraits",
        "disagreeableTraits",
        "nullifyingTraitDegrees",
    };
}
