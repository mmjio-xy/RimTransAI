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

    /// <summary>
    /// §6 口径：把归一化后仍缺失的键分成「代码生成 def（XML 里不可见，程序集提到）」与
    /// 「XML 中应存在但未提取」，用于验收门禁排除前者。
    /// </summary>
    public static MissingClassification ClassifyMissing(
        IEnumerable<string> legacyKeys,
        IEnumerable<string> newKeys,
        IReadOnlyCollection<string>? codeDefNames = null)
    {
        ArgumentNullException.ThrowIfNull(legacyKeys);
        ArgumentNullException.ThrowIfNull(newKeys);

        var legacyNormalized = legacyKeys.Select(NormalizeKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var freshNormalized = newKeys.Select(NormalizeKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var codeDefs = new HashSet<string>(codeDefNames ?? [], StringComparer.OrdinalIgnoreCase);

        var missing = legacyNormalized
            .Where(key => !freshNormalized.Contains(key))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
        var missingCodeDef = new List<string>();
        var missingXml = new List<string>();
        foreach (var key in missing)
        {
            if (IsCodeDefKey(key, codeDefs)) missingCodeDef.Add(key);
            else missingXml.Add(key);
        }

        return new MissingClassification(
            legacyNormalized.Count,
            freshNormalized.Count,
            legacyNormalized.Count - missing.Length,
            missingCodeDef,
            missingXml);
    }

    /// <summary>键形如 `DefType.DefName.子路径`；DefName 出现在程序集 IL 常量里 → 代码生成 def。</summary>
    private static bool IsCodeDefKey(string normalizedKey, HashSet<string> codeDefNames)
    {
        var parts = normalizedKey.Split('.');
        return parts.Length >= 2 && codeDefNames.Contains(parts[1]);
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

/// <summary>
/// 归一化后缺失键的分类：代码生成 def（XML 不可见，程序集 IL 常量中出现）与 XML 应存在但未提取。
/// XmlOnlyCoverage 是剔除代码生成 def 后的 XML 口径覆盖率，验收门禁用。
/// </summary>
public sealed record MissingClassification(
    int LegacyNormalizedCount,
    int NewNormalizedCount,
    int MatchedNormalized,
    IReadOnlyList<string> MissingCodeDef,
    IReadOnlyList<string> MissingXml)
{
    /// <summary>XML 口径覆盖率：1 - XML 缺口 / 旧键总数。</summary>
    public double XmlOnlyCoverage =>
        LegacyNormalizedCount == 0 ? 0 : 1 - (double)MissingXml.Count / LegacyNormalizedCount;
}
