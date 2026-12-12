using System.Linq;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

/// <summary>B10：扫描统计按定义单元与文件聚合，不按候选数放大。</summary>
public sealed class ScanStatisticsTests
{
    [Fact]
    public void OneXmlHundredKeys_CountsOneFile()
    {
        var events = Enumerable.Range(0, 100)
            .Select(i => new ScanEvent(
                $"evt-{i}",
                ScanEventKind.CandidateEmitted,
                "extract",
                "Defs/Things.xml",
                "ThingDef/Sample",
                "candidate"))
            .Prepend(new ScanEvent(
                "evt-register",
                ScanEventKind.AssetRegistered,
                "register",
                "Defs/Things.xml",
                "ThingDef/Sample",
                "registered"))
            .ToList();

        var stats = ScanStatistics.Summarize(events);

        Assert.Equal(1, stats.FilesRegistered);
        Assert.Equal(1, stats.DefsVisited);
        Assert.Equal(100, stats.Candidates);
    }

    [Fact]
    public void ConditionalSkipAndPatchCounters_AreSeparated()
    {
        var events = new[]
        {
            new ScanEvent("a", ScanEventKind.DefSkippedConditional, "condition", "Defs/A.xml", "ThingDef/A", "skipped", Reason: "MayRequire"),
            new ScanEvent("b", ScanEventKind.PatchApplied, "patch", "Patches/P.xml", "ThingDef/A", "applied"),
            new ScanEvent("c", ScanEventKind.PatchRejected, "patch", "Patches/P.xml", "ThingDef/A", "rejected"),
        };

        var stats = ScanStatistics.Summarize(events);

        Assert.Equal(1, stats.ConditionalSkipped);
        Assert.Equal(1, stats.PatchApplied);
        Assert.Equal(1, stats.PatchRejected);
        Assert.Equal(0, stats.Candidates);
    }
}
