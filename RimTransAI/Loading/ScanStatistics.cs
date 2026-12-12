using System;
using System.Collections.Generic;
using System.Linq;

namespace RimTransAI.Loading;

/// <summary>扫描事件类别（B03–B09 生产，B10 汇总）。</summary>
public enum ScanEventKind
{
    AssetRegistered,
    DefSkippedConditional,
    CandidateEmitted,
    ConflictLost,
    PatchApplied,
    PatchRejected,
    Diagnostic,
}

/// <summary>单条可追溯扫描事件。</summary>
public sealed record ScanEvent(
    string EventId,
    ScanEventKind Kind,
    string Stage,
    string AssetRef,
    string? TargetId,
    string Decision,
    string? Winner = null,
    string? Reason = null);

/// <summary>扫描统计：把事件流按维度聚合，供报告与界面计数。</summary>
public sealed class ScanStatistics
{
    public int DefsVisited { get; init; }

    public int FilesRegistered { get; init; }

    public int Candidates { get; init; }

    public int ConditionalSkipped { get; init; }

    public int Conflicts { get; init; }

    public int PatchApplied { get; init; }

    public int PatchRejected { get; init; }

    /// <summary>同一 Def 的候选数与 XML 文件数按“定义单元”统计，一个文件 100 条键仍算 1 个文件。</summary>
    public static ScanStatistics Summarize(IEnumerable<ScanEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var list = events.ToList();
        return new ScanStatistics
        {
            // 定义单元：注册事件携带 TargetId 去重；没有 TargetId 时退化按 AssetRef 去重。
            DefsVisited = list
                .Where(e => e.Kind == ScanEventKind.AssetRegistered)
                .Select(e => e.TargetId ?? e.AssetRef)
                .Distinct(StringComparer.Ordinal)
                .Count(),
            FilesRegistered = list
                .Where(e => e.Kind == ScanEventKind.AssetRegistered)
                .Select(e => e.AssetRef)
                .Distinct(StringComparer.Ordinal)
                .Count(),
            Candidates = list.Count(e => e.Kind == ScanEventKind.CandidateEmitted),
            ConditionalSkipped = list.Count(e => e.Kind == ScanEventKind.DefSkippedConditional),
            Conflicts = list.Count(e => e.Kind == ScanEventKind.ConflictLost),
            PatchApplied = list.Count(e => e.Kind == ScanEventKind.PatchApplied),
            PatchRejected = list.Count(e => e.Kind == ScanEventKind.PatchRejected),
        };
    }
}
