using System.Linq;
using RimTransAI.Models;
using RimTransAI.Services;
using Xunit;

namespace RimTransAI.Tests.Services;

/// <summary>§10 验收工具：键归一化、新旧对比、确定性签名与溯源统计。</summary>
public sealed class ScanAcceptanceServiceTests
{
    [Theory]
    [InlineData("RulesStrings.0.li", "RulesStrings.0")]
    [InlineData("Quest.LetterLabel.slateRef", "Quest.LetterLabel")]
    [InlineData("Color.value", "Color")]
    [InlineData("Thing.CompProperties_Explosive.explodeRadius", "Thing.CompExplosive.explodeRadius")]
    [InlineData("Thing.comps.CompProperties_Explosive.explodeRadius", "Thing.comps.<comp>.explodeRadius")]
    [InlineData("Thing.comps.3.description", "Thing.comps.<comp>.description")]
    public void NormalizeKey_AlignsOfficialLegacyFormats(string input, string expected)
    {
        Assert.Equal(expected, ScanAcceptanceService.NormalizeKey(input));
    }

    [Fact]
    public void Compare_ReportsExactAndNormalizedMatches()
    {
        var comparison = ScanAcceptanceService.Compare(
            ["A.label", "B.description.li", "C.comps.CompProperties_X.n"],
            ["A.label", "B.description", "C.comps.CompX.n", "D.new"]);

        Assert.Equal(3, comparison.LegacyCount);
        Assert.Equal(4, comparison.NewCount);
        Assert.Equal(1, comparison.ExactMatches);
        Assert.Equal(3, comparison.MatchedAfterNormalization);
        Assert.Equal(1.0, comparison.Coverage, 3);
        Assert.Equal(["D.new"], comparison.NewOnlySamples);
    }

    [Fact]
    public void Signature_IsStableForSameOrderAndSensitiveToOrder()
    {
        var first = new[]
        {
            new TranslationItem { Key = "A.label" },
            new TranslationItem { Key = "B.description" },
        };
        var second = new[]
        {
            new TranslationItem { Key = "A.label" },
            new TranslationItem { Key = "B.description" },
        };
        var reordered = new[]
        {
            new TranslationItem { Key = "B.description" },
            new TranslationItem { Key = "A.label" },
        };

        Assert.Equal(
            ScanAcceptanceService.ComputeSignature(first),
            ScanAcceptanceService.ComputeSignature(second));
        Assert.NotEqual(
            ScanAcceptanceService.ComputeSignature(first),
            ScanAcceptanceService.ComputeSignature(reordered));
    }

    [Fact]
    public void CountTraceable_RequiresReasonAndSourceContext()
    {
        var traceable = new TranslationItem
        {
            Key = "A.label",
            ExtractionReasonCode = "DefInjected.FieldModel",
            ExtractionSourceContext = "ludeon.rimworld/Defs/ThingDefs.xml",
        };
        var missingContext = new TranslationItem
        {
            Key = "B.label",
            ExtractionReasonCode = "DefInjected.FieldModel",
        };

        Assert.Equal(1, ScanAcceptanceService.CountTraceable([traceable, missingContext]));
    }

    [Fact]
    public void ClassifyMissing_SeparatesCodeGeneratedDefsFromXmlGaps()
    {
        var result = ScanAcceptanceService.ClassifyMissing(
            ["ThingDef.Wall.label", "ThingDef.Granite_Rough.label", "PawnKindDef.X.title", "BackstoryDef.B.baseDesc"],
            ["ThingDef.Wall.label"],
            ["Granite_Rough"]);

        Assert.Equal(4, result.LegacyNormalizedCount);
        Assert.Equal(1, result.MatchedNormalized);
        Assert.Equal(["ThingDef.Granite_Rough.label"], result.MissingCodeDef);
        Assert.Equal(["BackstoryDef.B.baseDesc", "PawnKindDef.X.title"], result.MissingXml);
        Assert.Equal(0.5, result.XmlOnlyCoverage, 3);
    }
}
