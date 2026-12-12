using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace RimTransAI.Services;

/// <summary>
/// 运行时 oracle 对照（流水线文档 §5 的可选收敛项）：游戏内导出的 DefInjected 键集合
/// 与静态扫描键集合比较，产出「扫描缺失」与「扫描独有」清单。
/// 游戏不可用时可作为离线工具运行；导出步骤见实施计划文档「运行时 oracle」小节。
/// </summary>
public sealed record OracleComparisonResult(
    int ScanCount,
    int RuntimeCount,
    int Matched,
    IReadOnlyList<string> MissingFromScan,
    IReadOnlyList<string> ExtraInScan,
    bool IsVerified,
    IReadOnlyList<string> Problems);

/// <summary>
/// 运行时导出证据标记：早期快照（翻译注入完成前导出）或含占位符的导出不能计为成功对照。
/// </summary>
public sealed record OracleEvidence(bool IsEarlySnapshot, bool HasPlaceholders);

public static class RuntimeOracleComparison
{
    /// <summary>对比两套键集合（先做官方两代格式归一化，问题口径与验收一致）。</summary>
    public static OracleComparisonResult Compare(
        IEnumerable<string> scanKeys,
        IEnumerable<string> runtimeKeys,
        OracleEvidence? evidence = null)
    {
        ArgumentNullException.ThrowIfNull(scanKeys);
        ArgumentNullException.ThrowIfNull(runtimeKeys);

        var scan = scanKeys.Select(ScanAcceptanceService.NormalizeKey).ToHashSet(StringComparer.Ordinal);
        var runtime = runtimeKeys.Select(ScanAcceptanceService.NormalizeKey).ToHashSet(StringComparer.Ordinal);
        var missing = runtime
            .Where(key => !scan.Contains(key))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
        var extra = scan
            .Where(key => !runtime.Contains(key))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
        var problems = new List<string>();
        if (evidence is { IsEarlySnapshot: true })
            problems.Add("运行时快照早于翻译注入完成，不能作为验收对照");
        if (evidence is { HasPlaceholders: true })
            problems.Add("运行时导出含未替换占位符，不能作为验收对照");

        return new OracleComparisonResult(
            scan.Count,
            runtime.Count,
            runtime.Count - missing.Length,
            missing,
            extra,
            problems.Count == 0,
            problems);
    }

    /// <summary>
    /// 读取游戏内导出的键文件：JSON 数组 `["A.label", ...]`、`{"keys":[...]}`，
    /// 或每行一个键的纯文本。输出未去重排序，归一化在 Compare 内完成。
    /// </summary>
    public static IReadOnlyList<string> LoadKeys(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("oracle 键文件不存在。", path);
        }

        var text = File.ReadAllText(path).Trim();
        if (text.Length == 0)
        {
            return [];
        }

        if (text[0] == '[')
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement
                .EnumerateArray()
                .Select(element => element.GetString())
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Select(key => key!)
                .ToArray();
        }

        if (text[0] == '{')
        {
            using var document = JsonDocument.Parse(text);
            if (!document.RootElement.TryGetProperty("keys", out var keys) ||
                keys.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("oracle 键文件缺少 \"keys\" 数组。");
            }

            return keys
                .EnumerateArray()
                .Select(element => element.GetString())
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Select(key => key!)
                .ToArray();
        }

        return text.Split(
            ['\n', '\r'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
