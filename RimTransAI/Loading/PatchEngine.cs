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

    public sealed record ApplyReport(int Applied, int Failed, IReadOnlyList<UnknownOperation> UnknownOperations);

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
        foreach (var root in patchRoots)
        foreach (var operation in root.Elements())
        {
            var context = new PatchContext(document, activeModNames, diagnostics, sourceName, unknown);
            var unknownBefore = unknown.Count;
            if (ApplyOperation(operation, context))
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
        return new ApplyReport(applied, failures, unknown);
    }

    private sealed record PatchContext(XDocument Document, IReadOnlyList<string> ActiveModNames, List<string> Diagnostics,
        string? SourceName, List<UnknownOperation> UnknownOperations)
    {
        public int FailureCount;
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
        var result = ApplyWorker(className, operation, xpath, context);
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
                "PatchOperationTest" => SelectNodes(context.Document, xpath).Any(),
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
        context.RecordUnknown(className, xpath, detail);
        return false;
    }

    private static IEnumerable<XElement> SelectNodes(XDocument document, string? xpath)
    {
        if (string.IsNullOrWhiteSpace(xpath)) return [];
        return document.XPathSelectElements(xpath);
    }

    private static bool ApplyAdd(XElement operation, string? xpath, PatchContext context)
    {
        var value = operation.Element("value");
        if (value is null) return false;
        var prepend = string.Equals((string?)operation.Element("Order"), "Prepend", StringComparison.OrdinalIgnoreCase)
                      || string.Equals((string?)operation.Attribute("Order"), "Prepend", StringComparison.OrdinalIgnoreCase);
        var any = false;
        foreach (var target in SelectNodes(context.Document, xpath))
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
        foreach (var target in SelectNodes(context.Document, xpath).ToList())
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
        }
        return any;
    }

    private static bool ApplyRemove(string? xpath, PatchContext context)
    {
        var targets = SelectNodes(context.Document, xpath).ToList();
        foreach (var target in targets) target.Remove();
        return targets.Count > 0;
    }

    private static bool ApplyReplace(XElement operation, string? xpath, PatchContext context)
    {
        var value = operation.Element("value");
        if (value is null) return false;
        var any = false;
        foreach (var target in SelectNodes(context.Document, xpath).ToList())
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
        foreach (var target in SelectNodes(context.Document, xpath).ToList())
        {
            any = true;
            var replacement = new XElement(name, target.Nodes().Select(n => Copy(n)));
            foreach (var attribute in target.Attributes()) replacement.SetAttributeValue(attribute.Name, attribute.Value);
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
        foreach (var target in SelectNodes(context.Document, xpath))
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
        foreach (var target in SelectNodes(context.Document, xpath))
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
        foreach (var target in SelectNodes(context.Document, xpath))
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
        foreach (var target in SelectNodes(context.Document, xpath))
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
        var exists = SelectNodes(context.Document, xpath).Any();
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
        var active = mods.Any(m => context.ActiveModNames.Any(n =>
            string.Equals(n, m, StringComparison.OrdinalIgnoreCase) ||
            n.EndsWith("." + m, StringComparison.OrdinalIgnoreCase) ||
            m.EndsWith("." + n, StringComparison.OrdinalIgnoreCase)));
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
