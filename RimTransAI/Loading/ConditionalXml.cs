using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace RimTransAI.Loading;

/// <summary>MayRequire 条件判定结果。</summary>
public enum ConditionState
{
    /// <summary>没有条件，或条件已满足：节点保留。</summary>
    Satisfied,

    /// <summary>条件不满足：官方严格模式会跳过该节点。</summary>
    Unsatisfied,

    /// <summary>活动 Mod 列表未知，无法静态判定：fail-open 保留并给出诊断。</summary>
    Unknown,
}

/// <summary>
/// 官方 1.7 的 `MayRequire` / `MayRequireAnyOf` / `MayRequireAll` 条件：
/// 三者同时出现时都必须满足；MayRequire/MayRequireAll 要求列表内**全部** Mod 激活，
/// MayRequireAnyOf 要求**任一** Mod 激活（DirectXmlToObjectNew / TKeySystem 同语义）。
/// </summary>
public static class ConditionalXml
{
    public const string MayRequire = "MayRequire";
    public const string MayRequireAnyOf = "MayRequireAnyOf";
    public const string MayRequireAll = "MayRequireAll";

    public static bool HasConditions(XElement element) =>
        element.Attribute(MayRequire) is not null ||
        element.Attribute(MayRequireAnyOf) is not null ||
        element.Attribute(MayRequireAll) is not null;

    public static ConditionState Evaluate(XElement element, IReadOnlySet<string>? activeMods)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (!HasConditions(element)) return ConditionState.Satisfied;
        if (activeMods is null) return ConditionState.Unknown;

        if (!AllActive(element.Attribute(MayRequire)?.Value, activeMods)) return ConditionState.Unsatisfied;
        if (!AllActive(element.Attribute(MayRequireAll)?.Value, activeMods)) return ConditionState.Unsatisfied;
        if (!AnyActive(element.Attribute(MayRequireAnyOf)?.Value, activeMods)) return ConditionState.Unsatisfied;
        return ConditionState.Satisfied;
    }

    /// <summary>按条件过滤元素（严格模式下丢弃不满足条件的节点；未知时 fail-open 保留）。</summary>
    public static IEnumerable<XElement> WhereSatisfied(this IEnumerable<XElement> elements, IReadOnlySet<string>? activeMods) =>
        elements.Where(e => Evaluate(e, activeMods) != ConditionState.Unsatisfied);

    private static bool AllActive(string? value, IReadOnlySet<string> activeMods)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .All(activeMods.Contains);
    }

    private static bool AnyActive(string? value, IReadOnlySet<string> activeMods)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(activeMods.Contains);
    }
}
