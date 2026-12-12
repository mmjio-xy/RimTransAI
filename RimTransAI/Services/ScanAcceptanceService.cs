using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using RimTransAI.Models;

namespace RimTransAI.Services;

/// <summary>
/// 流水线文档 §10 验收：新旧扫描器结果对比、确定性签名、候选溯源统计。
/// 键比较一律使用官方两代导出器格式归一化（与探针 NormalizeLegacyKey 一致）。
/// </summary>
public static class ScanAcceptanceService
{
    private static readonly Regex CompPropertiesRegex =
        new(@"\.CompProperties_([A-Za-z0-9]+)\.", RegexOptions.CultureInvariant);

    private static readonly Regex CompsRegex =
        new(@"\.comps\.[^.]+\.", RegexOptions.CultureInvariant);

    /// <summary>官方旧导出器后缀（.li / .slateRef / .value）、CompProperties_ 前缀与 comps 段序号归一化。</summary>
    public static string NormalizeKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var text = key.Trim();
        if (text.EndsWith(".li", StringComparison.Ordinal))
        {
            text = text[..^3];
        }
        else if (text.EndsWith(".slateRef", StringComparison.Ordinal))
        {
            text = text[..^9];
        }
        else if (text.EndsWith(".value", StringComparison.Ordinal))
        {
            text = text[..^6];
        }

        text = CompPropertiesRegex.Replace(text, ".Comp$1.");
        text = CompsRegex.Replace(text, ".comps.<comp>.");
        return text;
    }

    /// <summary>新旧扫描器键集合对比；覆盖率与样例用于验收报告。</summary>
    public static AcceptanceComparison Compare(IEnumerable<string> legacyKeys, IEnumerable<string> newKeys)
    {
        ArgumentNullException.ThrowIfNull(legacyKeys);
        ArgumentNullException.ThrowIfNull(newKeys);

        var legacy = legacyKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fresh = newKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var exactMatches = fresh.Count(legacy.Contains);

        var legacyNormalized = legacy.Select(NormalizeKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var freshNormalized = fresh.Select(NormalizeKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matchedAfterNormalization = freshNormalized.Count(legacyNormalized.Contains);

        var newOnlySamples = fresh
            .Where(key => !legacy.Contains(key) && !legacyNormalized.Contains(NormalizeKey(key)))
            .OrderBy(key => key, StringComparer.Ordinal)
            .Take(10)
            .ToArray();

        return new AcceptanceComparison(
            legacy.Count,
            fresh.Count,
            exactMatches,
            matchedAfterNormalization,
            newOnlySamples);
    }

    /// <summary>确定性签名：键序列哈希。同一输入重复扫描必须得到相同签名。</summary>
    public static string ComputeSignature(IEnumerable<TranslationItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var builder = new StringBuilder();
        foreach (var item in items)
        {
            builder.Append(item.Key).Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>可溯源统计：带提取原因与来源上下文的候选数（§10 溯源检查）。</summary>
    public static int CountTraceable(IEnumerable<TranslationItem> items) =>
        items.Count(item =>
            !string.IsNullOrWhiteSpace(item.ExtractionReasonCode) &&
            !string.IsNullOrWhiteSpace(item.ExtractionSourceContext));
}

/// <summary>新旧扫描器对比结果。</summary>
public sealed record AcceptanceComparison(
    int LegacyCount,
    int NewCount,
    int ExactMatches,
    int MatchedAfterNormalization,
    IReadOnlyList<string> NewOnlySamples)
{
    /// <summary>归一化覆盖率（匹配 / 旧键数）。</summary>
    public double Coverage => LegacyCount == 0 ? 0 : (double)MatchedAfterNormalization / LegacyCount;
}
