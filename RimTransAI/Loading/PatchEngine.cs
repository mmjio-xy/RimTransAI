using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using System.Xml.XPath;

namespace RimTransAI.Loading;

/// <summary>
/// 官方 PatchOperation 的静态复刻（§2.4）：Mod 的 `Patches/*.xml` 在继承注册与反序列化之前
/// 作用于合并后的统一 Defs 文档。支持 Add/AddModExtension/Insert/Remove/Replace/SetName、
/// AttributeAdd/AttributeRemove/AttributeSet、Sequence/Test/Conditional/FindMod 与 success 覆写。
/// 补丁操作只修改 XML 文本，不执行游戏代码；失败操作记录诊断并继续（官方语义）。
/// </summary>
public static class PatchEngine
{
    /// <summary>未知补丁操作（官方自定义 PatchOperation）：静态引擎不执行，只记录并在结果上标记 patch_may_add。</summary>
    public sealed record UnknownOperation(string Name, string? XPath);

    /// <summary>逐操作结果状态：未知≠失败（官方记录错误后继续载入）。</summary>
    public enum PatchOperationState { Applied, Failed, Unknown }

    /// <summary>§5.1 逐操作报告：原始布尔、命中 XPath、结构变化量（元素+属性+文本长度近似）与诊断。</summary>
    public sealed record PatchOperationReport(
        int Index,
        string Class,
        string? XPath,
        PatchOperationState State,
        bool? RawResult,
        IReadOnlyList<string> Targets,
        long StructuralChange,
        IReadOnlyList<string> Diagnostics);

    public sealed record ApplyReport(
        int Applied,
        int Failed,
        IReadOnlyList<UnknownOperation> UnknownOperations,
        IReadOnlyList<PatchOperationReport> Operations);

    private static readonly HashSet<string> KnownOperations = new(StringComparer.Ordinal)
    {
        "PatchOperationSequence",
        "PatchOperationConditional",
        "PatchOperationFindMod",
        "PatchOperationTest",
        "PatchOperationAdd",
        "PatchOperationInsert",
        "PatchOperationRemove",
        "PatchOperationReplace",
        "PatchOperationSetName",
        "PatchOperationAttributeAdd",
        "PatchOperationAttributeRemove",
        "PatchOperationAttributeSet",
        "PatchOperationAddModExtension",
    };

    public static int Apply(XDocument document, IEnumerable<XElement> patchRoots, IReadOnlyList<string> activeModNames, List<string> diagnostics)
        => ApplyWithReport(document, patchRoots, activeModNames, diagnostics).Applied;

    /// <summary>
    /// 与 <see cref="Apply"/> 相同，但返回未知操作清单：调用方据此给受影响 def 标注 patch_may_add
    /// （这些操作可能新增本引擎看不到的键）。未知操作不算失败，官方只记录错误后继续载入。
    /// </summary>
    public static ApplyReport ApplyWithReport(XDocument document, IEnumerable<XElement> patchRoots,
        IReadOnlyList<string> activeModNames, List<string> diagnostics, string? sourceName = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(patchRoots);
        ArgumentNullException.ThrowIfNull(diagnostics);
        var applied = 0;
        var failures = 0;
        var unknown = new List<UnknownOperation>();
        var operations = new List<PatchOperationReport>();
        var index = 0;
        foreach (var root in patchRoots)
        foreach (var operation in root.Elements())
        {
            var opIndex = index++;
            var context = new PatchContext(document, activeModNames, diagnostics, sourceName, unknown);
            var unknownBefore = unknown.Count;
            var diagnosticsBefore = diagnostics.Count;
            var fingerprintBefore = Fingerprint(document);
            bool result;
            try
            {
                result = ApplyOperation(operation, context);
            }
            catch (Exception ex)
            {
                // §5.1：顶层逐操作隔离，单个坏操作不终止整批；异常记为失败并保留诊断。
                diagnostics.Add($"补丁操作异常（已隔离）：{ResolveClass(operation)}: {ex.Message}");
                result = false;
            }
            var structuralChange = Math.Max(0, Fingerprint(document) - fingerprintBefore);
            var opDiagnostics = diagnostics.Skip(diagnosticsBefore).ToArray();
            var state = unknown.Count > unknownBefore
                ? PatchOperationState.Unknown
                : result ? PatchOperationState.Applied : PatchOperationState.Failed;
            operations.Add(new PatchOperationReport(
                opIndex,
                ResolveClass(operation),
                (string?)operation.Element("xpath"),
                state,
                context.LastRawResult,
                context.Selected.Take(5).Select(DescribeNode).ToArray(),
                structuralChange,
                opDiagnostics));
            if (result)
            {
                applied++;
            }
            else if (unknown.Count > unknownBefore)
            {
                // 未知操作（或含未知子操作的容器）已在 ApplyWorker 中记录，不计入失败。
            }
            else
            {
                failures++;
                if (failures <= 50)
                {
                    diagnostics.Add($"补丁操作失败：`{operation.Name.LocalName}` xpath=`{(string?)operation.Element("xpath")}`（官方记录错误后继续载入）。");
                }
            }
        }

        if (failures > 0)
        {
            diagnostics.Add($"补丁操作共失败 {failures} 个（上限 50 条已记录）。");
        }
        return new ApplyReport(applied, failures, unknown, operations);
    }

    /// <summary>结构指纹：元素数 + 属性数 + 文本总长；用于“是否发生替换/增删”的近似判定（不保留逐节点身份）。</summary>
    private static long Fingerprint(XDocument document)
    {
        long elements = 0, attributes = 0, textLength = 0;
        foreach (var node in document.DescendantNodes())
        {
            switch (node)
            {
                case XElement element:
                    elements++;
                    attributes += element.Attributes().Count();
                    break;
                case XText text:
                    textLength += text.Value.Length;
                    break;
            }
        }
        return elements * 1_000_000 + attributes * 1_000 + textLength;
    }

    private sealed record PatchContext(XDocument Document, IReadOnlyList<string> ActiveModNames, List<string> Diagnostics,
        string? SourceName, List<UnknownOperation> UnknownOperations)
    {
        public int FailureCount;
        /// <summary>当前操作执行前的 worker 原始布尔（success 覆写前）；容器操作取分支结果。</summary>
        public bool? LastRawResult;
        /// <summary>当前操作命中的节点（用于 traceability；最多保留 5 个描述）。</summary>
        public List<XElement> Selected = new();
        public void RecordUnknown(string name, string? xpath, string? detail)
        {
            UnknownOperations.Add(new UnknownOperation(name, xpath));
            if (UnknownOperations.Count <= 50)
            {
                Diagnostics.Add($"未知补丁操作（未静态求值）：`{name}` xpath=`{xpath}` 来源=`{SourceName ?? "?"}`{detail}");
            }
        }
    }

    private static string ResolveClass(XElement operation)
    {
        var className = (string?)operation.Attribute("Class") ?? (string?)operation.Attribute("class");
        if (!string.IsNullOrWhiteSpace(className))
        {
            var dot = className.LastIndexOf('.');
            return dot >= 0 ? className[(dot + 1)..] : className;
        }
        return operation.Name.LocalName;
    }

    private static bool ApplyOperation(XElement operation, PatchContext context)
    {
        var className = ResolveClass(operation);
        var xpath = (string?)operation.Element("xpath");
        var success = (string?)operation.Element("success");
        var isContainer = className is "PatchOperationSequence" or "PatchOperationConditional" or "PatchOperationFindMod";
        var result = ApplyWorker(className, operation, xpath, context);
        if (!isContainer) context.LastRawResult = result;
        if (success is not null)
        {
            result = success.Trim().ToLowerInvariant() switch
            {
                "always" => true,
                "never" => false,
                "invert" => !result,
                _ => result,
            };
        }
        return result;
    }

    private static bool ApplyWorker(string className, XElement operation, string? xpath, PatchContext context)
    {
        try
        {
            return className switch
            {
                "PatchOperationSequence" => ApplySequence(operation, context),
                "PatchOperationConditional" => ApplyConditional(operation, xpath, context),
                "PatchOperationFindMod" => ApplyFindMod(operation, context),
                "PatchOperationTest" => SelectNodes(context, xpath).Any(),
                "PatchOperationAdd" => ApplyAdd(operation, xpath, context),
                "PatchOperationInsert" => ApplyInsert(operation, xpath, context),
                "PatchOperationRemove" => ApplyRemove(xpath, context),
                "PatchOperationReplace" => ApplyReplace(operation, xpath, context),
                "PatchOperationSetName" => ApplySetName(operation, xpath, context),
                "PatchOperationAttributeAdd" => ApplyAttributeAdd(operation, xpath, context),
                "PatchOperationAttributeRemove" => ApplyAttributeRemove(operation, xpath, context),
                "PatchOperationAttributeSet" => ApplyAttributeSet(operation, xpath, context),
                "PatchOperationAddModExtension" => ApplyAddModExtension(operation, xpath, context),
                _ => RecordUnknown(className, xpath, operation, context),
            };
        }
        catch (Exception ex) when (ex is XPathException or InvalidOperationException or ArgumentException)
        {
            if (context.FailureCount++ < 50)
            {
                context.Diagnostics.Add($"补丁 `{className}` 执行异常：{ex.Message}");
            }
            return false;
        }
    }

    private static bool RecordUnknown(string className, string? xpath, XElement operation, PatchContext context)
    {
        var detail = operation.Attribute("Class") is { } cls ? $" Class=`{cls.Value}`" : string.Empty;
        // §5.1：记录未知操作“当时”的命中范围（仅静态 XPath 求值，不执行代码），供后续 patch_may_add 溯源。
        try
        {
            SelectNodes(context, xpath);
        }
        catch
        {
            // 未知操作自带 xpath 也可能写错；不影响诊断。
        }
        context.RecordUnknown(className, xpath, detail);
        return false;
    }

    private static IEnumerable<XElement> SelectNodes(PatchContext context, string? xpath)
    {
        if (string.IsNullOrWhiteSpace(xpath)) return [];
        var nodes = context.Document.XPathSelectElements(xpath).ToList();
        foreach (var node in nodes)
        {
            if (!context.Selected.Contains(node)) context.Selected.Add(node);
        }
        return nodes;
    }

    /// <summary>节点身份描述：defName &gt; name &gt; 祖先路径（最多 4 段），供 patch_may_add 溯源使用。</summary>
    private static string DescribeNode(XElement element)
    {
        var defName = (string?)element.Element("defName") ?? (string?)element.Element("name");
        if (!string.IsNullOrWhiteSpace(defName)) return $"{element.Name.LocalName}:{defName}";
        var path = element.AncestorsAndSelf().Take(4).Reverse().Select(e => e.Name.LocalName);
        return string.Join("/", path);
    }

    private static bool ApplyAdd(XElement operation, string? xpath, PatchContext context)
    {
        var value = operation.Element("value");
        if (value is null) return false;
        var prepend = string.Equals((string?)operation.Element("Order"), "Prepend", StringComparison.OrdinalIgnoreCase)
                      || string.Equals((string?)operation.Attribute("Order"), "Prepend", StringComparison.OrdinalIgnoreCase);
        var any = false;
        foreach (var target in SelectNodes(context, xpath))
        {
            any = true;
            var children = value.Nodes().Select(n => Copy(n)).ToList();
            if (prepend) target.AddFirst(children);
            else target.Add(children);
        }
        return any;
    }

    private static bool ApplyInsert(XElement operation, string? xpath, PatchContext context)
    {
        var value = operation.Element("value");
        if (value is null) return false;
        var append = string.Equals((string?)operation.Element("Order"), "Append", StringComparison.OrdinalIgnoreCase)
                     || string.Equals((string?)operation.Attribute("Order"), "Append", StringComparison.OrdinalIgnoreCase);
        var any = false;
        foreach (var target in SelectNodes(context, xpath).ToList())
        {
            any = true;
            var parent = target.Parent;
            if (parent is null) continue;
            var nodes = value.Nodes().Select(n => Copy(n)).ToList();
            if (append)
            {
                foreach (var node in nodes) target.AddAfterSelf(node);
            }
            else
            {
                foreach (var node in nodes) target.AddBeforeSelf(node);
            }
            // 官方对文本节点插入后调用 parent.Normalize()，合并相邻文本。
            if (nodes.Any(n => n is XText)) NormalizeText(parent);
        }
        return any;
    }

    private static void NormalizeText(XElement? parent)
    {
        if (parent is null) return;
        var nodes = parent.Nodes().ToList();
        var merged = new List<XNode>();
        foreach (var node in nodes)
        {
            if (node is XText text && merged.Count > 0 && merged[^1] is XText previous)
            {
                merged[^1] = new XText(previous.Value + text.Value);
            }
            else
            {
                merged.Add(node);
            }
        }
        if (merged.Count == nodes.Count) return;
        parent.RemoveNodes();
        parent.Add(merged);
    }

    private static bool ApplyRemove(string? xpath, PatchContext context)
    {
        var targets = SelectNodes(context, xpath).ToList();
        foreach (var target in targets) target.Remove();
        return targets.Count > 0;
    }

    private static bool ApplyReplace(XElement operation, string? xpath, PatchContext context)
    {
        var value = operation.Element("value");
        if (value is null) return false;
        var any = false;
        foreach (var target in SelectNodes(context, xpath).ToList())
        {
            any = true;
            var parent = target.Parent;
            if (parent is null) continue;
            foreach (var node in value.Nodes().Select(n => Copy(n)).ToList()) target.AddBeforeSelf(node);
            target.Remove();
        }
        return any;
    }

    private static bool ApplySetName(XElement operation, string? xpath, PatchContext context)
    {
        var name = (string?)operation.Element("name");
        if (string.IsNullOrWhiteSpace(name)) return false;
        var any = false;
        foreach (var target in SelectNodes(context, xpath).ToList())
        {
            any = true;
            // 官方 PatchOperationSetName 只保留子节点（InnerXml），不复制属性。
            var replacement = new XElement(name, target.Nodes().Select(n => Copy(n)));
            target.ReplaceWith(replacement);
        }
        return any;
    }

    private static bool ApplyAttributeAdd(XElement operation, string? xpath, PatchContext context)
    {
        var attribute = (string?)operation.Element("attribute");
        var value = (string?)operation.Element("value");
        if (string.IsNullOrWhiteSpace(attribute) || value is null) return false;
        var any = false;
        foreach (var target in SelectNodes(context, xpath))
        {
            if (target.Attribute(attribute) is not null) continue;
            target.SetAttributeValue(attribute, value);
            any = true;
        }
        return any;
    }

    private static bool ApplyAttributeRemove(XElement operation, string? xpath, PatchContext context)
    {
        var attribute = (string?)operation.Element("attribute");
        if (string.IsNullOrWhiteSpace(attribute)) return false;
        var any = false;
        foreach (var target in SelectNodes(context, xpath))
        {
            if (target.Attribute(attribute) is null) continue;
            target.Attribute(attribute)!.Remove();
            any = true;
        }
        return any;
    }

    private static bool ApplyAttributeSet(XElement operation, string? xpath, PatchContext context)
    {
        var attribute = (string?)operation.Element("attribute");
        var value = (string?)operation.Element("value");
        if (string.IsNullOrWhiteSpace(attribute) || value is null) return false;
        var any = false;
        foreach (var target in SelectNodes(context, xpath))
        {
            target.SetAttributeValue(attribute, value);
            any = true;
        }
        return any;
    }

    private static bool ApplyAddModExtension(XElement operation, string? xpath, PatchContext context)
    {
        var value = operation.Element("value");
        if (value is null) return false;
        var any = false;
        foreach (var target in SelectNodes(context, xpath))
        {
            var extensions = target.Element("modExtensions") ?? new XElement("modExtensions");
            if (extensions.Parent is null) target.Add(extensions);
            extensions.Add(value.Nodes().Select(n => Copy(n)));
            any = true;
        }
        return any;
    }

    private static bool ApplySequence(XElement operation, PatchContext context)
    {
        var operations = operation.Element("operations");
        if (operations is null) return false;
        foreach (var child in operations.Elements())
        {
            if (!ApplyOperation(child, context)) return false;
        }
        return true;
    }

    private static bool ApplyConditional(XElement operation, string? xpath, PatchContext context)
    {
        var exists = SelectNodes(context, xpath).Any();
        var match = operation.Element("match");
        var nomatch = operation.Element("nomatch");
        if (exists)
        {
            if (match is not null) return ApplyBranch(match, context);
            return nomatch is not null;
        }
        if (nomatch is not null) return ApplyBranch(nomatch, context);
        return match is not null;
    }

    private static bool ApplyFindMod(XElement operation, PatchContext context)
    {
        var mods = operation.Element("mods")?.Elements("li")
            .Select(li => (li.Value ?? string.Empty).Trim())
            .Where(s => s.Length > 0)
            .ToArray() ?? [];
        // §5.1：FindMod 取活动显示名精确相等（OrdinalIgnoreCase），不接受包 ID 尾段或模糊前缀。
        var active = mods.Any(m => context.ActiveModNames.Any(n =>
            string.Equals(n, m, StringComparison.OrdinalIgnoreCase)));
        var match = operation.Element("match");
        var nomatch = operation.Element("nomatch");
        return active
            ? match is null || ApplyBranch(match, context)
            : nomatch is null || ApplyBranch(nomatch, context);
    }

    /// <summary>match/nomatch 分支是同名容器，内部才是 Operation 元素（官方 ApplyOperations 语义）。</summary>
    private static bool ApplyBranch(XElement branch, PatchContext context)
    {
        var children = branch.Elements().ToList();
        if (children.Count == 0) return true;
        foreach (var child in children)
        {
            if (!ApplyOperation(child, context)) return false;
        }
        return true;
    }

    private static XNode Copy(XNode node) => node switch
    {
        XElement element => new XElement(element),
        XCData cdata => new XCData(cdata.Value),
        XText text => new XText(text.Value),
        XComment comment => new XComment(comment.Value),
        _ => new XText(node.ToString()),
    };
}
