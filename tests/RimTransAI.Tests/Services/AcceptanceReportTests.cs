using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using RimTransAI.Models;
using RimTransAI.Services;
using Xunit;

namespace RimTransAI.Tests.Services;

/// <summary>B12 §7.2：冻结基线 vs 有效快照的三栏验收对比。</summary>
public sealed class AcceptanceReportTests
{
    [Fact]
    public void IdenticalKeysWithCollisions_Exact100()
    {
        var baseline = Baseline(
            "ThingDef.Wall.label",
            "ThingDef.Wall.label",
            "RecipeDef.Meal.label");
        var snapshot = Snapshot(["ThingDef.Wall.label", "RecipeDef.Meal.label"]);

        var report = AcceptanceReportService.Compare(baseline, snapshot);

        report.Collisions.Should().Be(1);
        report.RawExpected.Should().Be(3);
        report.RawUnique.Should().Be(2);
        report.RawMatchedOrdinal.Should().Be(2);
        report.MissingOrdinal.Should().BeEmpty();
        report.Passed.Should().BeTrue();
    }

    [Fact]
    public void WrongIndexAndLdstr_NoCredit()
    {
        // 该 def 只在程序集 IL 常量里出现、XML 无证据：不得豁免。
        var baseline = Baseline("RecipeDef.Administer_Ambrosia.label");
        var withoutEvidence = Snapshot(["RecipeDef.Administer_Ambrosia.description"]);
        var rejected = AcceptanceReportService.Compare(baseline, withoutEvidence);

        rejected.Passed.Should().BeFalse();
        rejected.CodeGenJustified.Should().BeEmpty();
        rejected.MissingResolved.Should().Contain("RecipeDef.Administer_Ambrosia.label");

        // 只有经 XML 证据认可的代码生成 def 才可豁免。
        var withEvidence = Snapshot(
            ["RecipeDef.Administer_Ambrosia.description"],
            justifiedCodeDefs: ["Administer_Ambrosia"]);
        var accepted = AcceptanceReportService.Compare(baseline, withEvidence);

        accepted.CodeGenJustified.Should().Contain("RecipeDef.Administer_Ambrosia.label");
        accepted.Passed.Should().BeTrue();
    }

    [Fact]
    public void ValueOrSourceChanges_SignatureChanges()
    {
        var baseline = Baseline("ThingDef.Wall.label");
        var snapshot = Snapshot(["ThingDef.Wall.label"], signatures: ["old-signature"]);

        var report = AcceptanceReportService.Compare(baseline, snapshot);

        report.Deterministic.Should().BeFalse();
        report.Passed.Should().BeFalse();
        report.Reasons.Should().Contain(reason => reason.Contains("确定性"));
    }

    private static FrozenBaseline Baseline(params string[] keys) => new(
        "f8bbed5",
        "Test.Package",
        "ChineseSimplified",
        "1.7",
        "test-machine",
        new Dictionary<string, string> { ["Assembly-CSharp.dll"] = "hash" },
        ["Mods/Test/1.7/Defs/Things.xml"],
        keys);

    private static EffectiveSnapshot Snapshot(
        IReadOnlyList<string> keys,
        IReadOnlyList<string>? signatures = null,
        IReadOnlyCollection<string>? justifiedCodeDefs = null)
    {
        var items = keys.Select(key => new TranslationItem
        {
            Key = key,
            OriginalText = "text",
            Version = "1.7",
            ExtractionReasonCode = "DefInjected.FieldModel",
            ExtractionSourceContext = "Mods/Test/1.7/Defs/Things.xml",
        }).ToList();
        var rendered = string.Join("\n", items.Select(item => item.Key));
        return new EffectiveSnapshot(
            items,
            ["Mods/Test/1.7/Defs/Things.xml"],
            new Dictionary<string, string>(),
            signatures ?? [rendered],
            justifiedCodeDefs ?? []);
    }
}
