using System;
using System.Collections.Generic;
using System.Linq;
using RimTransAI.Models;

namespace RimTransAI.Services;

/// <summary>
/// B12 §7.2：冻结的验收基线。基线必须来自独立封存构建，不能是被测代码本次输出；
/// 记录提交、包与程序集摘要、顺序、语言、源文件、机器与基线版本。
/// </summary>
public sealed record FrozenBaseline(
    string Commit,
    string PackageId,
    string Language,
    string BaselineVersion,
    string Machine,
    IReadOnlyDictionary<string, string> AssemblyHashes,
    IReadOnlyList<string> SourceFiles,
    IReadOnlyList<string> ExpectedKeys);

/// <summary>被测实现本次的只读快照：键、来源文件与哈希、确定性签名，以及经 XML 证据认可的代码生成 def。</summary>
public sealed record EffectiveSnapshot(
    IReadOnlyList<TranslationItem> Items,
    IReadOnlyList<string> LoadedSourceFiles,
    IReadOnlyDictionary<string, string> SourceHashes,
    IReadOnlyList<string> Signatures,
    IReadOnlyCollection<string> JustifiedCodeDefs);

/// <summary>隔离发布证据：只有真实回读且零不一致才可计为成功写回。</summary>
public sealed record PublicationEvidence(
    string TargetDirectory,
    bool VerifiedReadBack,
    int WrittenFiles,
    int WrittenElements,
    int ReadBackMismatches);

/// <summary>
/// 验收报告：原键 Ordinal、解析后同目标、模糊建议三栏分别统计；同一栏两侧使用同一相等规则。
/// 分母为空记 N/A 且不通过；代码生成只对经 XML 证据认可的 def 豁免。
/// </summary>
public sealed record AcceptanceReport(
    int RawExpected,
    int RawUnique,
    int RawMatchedOrdinal,
    int ResolvedMatched,
    int FuzzySuggestions,
    int Collisions,
    IReadOnlyList<string> MissingOrdinal,
    IReadOnlyList<string> MissingResolved,
    IReadOnlyList<string> CodeGenJustified,
    int Errors,
    int Unknown,
    string Signature,
    bool Deterministic,
    PublicationEvidence? Evidence,
    bool Passed,
    IReadOnlyList<string> Reasons);

/// <summary>§7.2 验收对比：冻结基线 vs 有效快照；不把运行时游戏对照纳入此处，避免相互折抵。</summary>
public static class AcceptanceReportService
{
    public static AcceptanceReport Compare(
        FrozenBaseline baseline,
        EffectiveSnapshot snapshot,
        PublicationEvidence? evidence = null)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(snapshot);

        var reasons = new List<string>();
        var expectedRaw = baseline.ExpectedKeys.ToList();
        var actualItems = snapshot.Items.ToList();
        var actualRaw = actualItems.Select(item => item.Key ?? string.Empty).ToList();

        var expectedUnique = expectedRaw
            .Where(key => !string.IsNullOrEmpty(key))
            .ToHashSet(StringComparer.Ordinal);
        var actualUnique = actualRaw
            .Where(key => !string.IsNullOrEmpty(key))
            .ToHashSet(StringComparer.Ordinal);
        var collisions = expectedRaw.Count - expectedUnique.Count;
        var matchedOrdinal = expectedUnique.Count(actualUnique.Contains);

        var expectedResolved = expectedUnique
            .Select(ScanAcceptanceService.NormalizeKey)
            .ToHashSet(StringComparer.Ordinal);
        var actualResolved = actualUnique
            .Select(ScanAcceptanceService.NormalizeKey)
            .ToHashSet(StringComparer.Ordinal);
        var matchedResolved = expectedResolved.Count(actualResolved.Contains);

        var missingOrdinal = expectedUnique
            .Where(key => !actualUnique.Contains(key))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
        var missingResolved = expectedResolved
            .Except(actualResolved, StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();

        // 模糊建议：目标完全未命中，但存在“末段同目标”的候选（仅提示，不计入命中）。
        var actualLeaves = actualResolved.Select(Leaf).ToHashSet(StringComparer.Ordinal);
        var fuzzy = missingResolved.Count(key => actualLeaves.Contains(Leaf(key)));

        var codeGenJustified = new List<string>();
        var missingXml = new List<string>();
        foreach (var key in missingResolved)
        {
            var defName = key.Split('.') is { Length: >= 2 } parts ? parts[1] : string.Empty;
            if (!string.IsNullOrEmpty(defName) &&
                snapshot.JustifiedCodeDefs.Contains(defName, StringComparer.OrdinalIgnoreCase))
            {
                codeGenJustified.Add(key);
            }
            else
            {
                missingXml.Add(key);
            }
        }

        var errors = actualItems.Count(item => string.IsNullOrWhiteSpace(item.Key));
        var unknown = actualItems.Count(item => string.IsNullOrWhiteSpace(item.ExtractionReasonCode));

        var signature = string.Join("\n", actualRaw);
        var deterministic = snapshot.Signatures.Count > 0 &&
                            snapshot.Signatures.All(value => string.Equals(value, signature, StringComparison.Ordinal));

        if (expectedUnique.Count == 0) reasons.Add("基线分母为空（N/A，不通过）");
        if (actualUnique.Count == 0) reasons.Add("实际分母为空（N/A，不通过）");
        if (errors > 0) reasons.Add($"{errors} 条候选缺少键或 DefName");
        if (!deterministic) reasons.Add("确定性签名不一致或缺少签名");
        if (missingXml.Count > 0) reasons.Add($"XML 口径缺口 {missingXml.Count} 条（无 XML 证据的代码生成 def 不予豁免）");
        if (evidence is not null && (!evidence.VerifiedReadBack || evidence.ReadBackMismatches != 0))
            reasons.Add("隔离发布回读未验证或存在不一致");

        return new AcceptanceReport(
            expectedRaw.Count,
            expectedUnique.Count,
            matchedOrdinal,
            matchedResolved,
            fuzzy,
            collisions,
            missingOrdinal,
            missingResolved,
            codeGenJustified,
            errors,
            unknown,
            signature,
            deterministic,
            evidence,
            reasons.Count == 0,
            reasons);
    }

    private static string Leaf(string key)
    {
        var index = key.LastIndexOf('.');
        return index < 0 ? key : key[(index + 1)..];
    }
}
