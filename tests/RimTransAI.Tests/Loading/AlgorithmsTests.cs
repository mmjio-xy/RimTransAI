using System.Xml.Linq;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class LoadFoldersTests
{
    private static XDocument Doc(string xml) => XDocument.Parse(xml);

    [Fact]
    public void SelectVersionList_ExactMajorMinorWins()
    {
        var doc = Doc("<loadFolders><v1.6><li>1.6</li></v1.6><v1.7><li>1.7</li></v1.7></loadFolders>");
        Assert.Equal(new[] { "1.7" }, LoadFolders.SelectVersionList(doc, "1.7.4990"));
    }

    [Fact]
    public void SelectVersionList_IgnoresVersionsBelowAssetPackFloor()
    {
        // 官方 1.7 的 FirstAssetPackVersion = 1.7：v1.5/v1.6 在 1.7 下不再加载。
        var doc = Doc("<loadFolders><v1.5><li>1.5</li></v1.5><v1.6><li>1.6</li></v1.6><v1.9><li>1.9</li></v1.9></loadFolders>");
        var belowFloor = LoadFolders.SelectVersionList(doc, "1.7.4990");
        Assert.NotNull(belowFloor);
        Assert.Empty(belowFloor);
    }

    [Fact]
    public void SelectVersionList_MergesAllCompatibleVersionsInDeclaredOrder()
    {
        var doc = Doc("<loadFolders><v1.7.1><li>b</li></v1.7.1><v1.7><li>a</li></v1.7></loadFolders>");
        Assert.Equal(new[] { "b", "a" }, LoadFolders.SelectVersionList(doc, "1.7.4990"));
    }

    [Fact]
    public void SelectVersionList_FiltersConditionalEntriesByActiveMods()
    {
        var doc = Doc("<loadFolders><v1.7><li>1.7</li><li IfModActive=\"mod.a\">1.7extra</li><li IfModNotActive=\"mod.off\">1.7off</li></v1.7></loadFolders>");
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "mod.a" };
        Assert.Equal(new[] { "1.7", "1.7extra", "1.7off" }, LoadFolders.SelectVersionList(doc, "1.7.4990", active));
    }

    [Fact]
    public void SelectVersionList_ReturnsNullWhenNoVersionListOrEmpty()
    {
        Assert.Null(LoadFolders.SelectVersionList(Doc("<loadFolders/>"), "1.7.4990"));
        // 严格模式：给出明确的活动 Mod 集合（空）时，未满足 IfModActive 的版本组被跳过。
        var none = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = LoadFolders.SelectVersionList(
            Doc("<loadFolders><v1.7 IfModActive=\"never\"><li>1.7</li></v1.7></loadFolders>"), "1.7.4990", none);
        Assert.NotNull(skipped);
        Assert.Empty(skipped);
    }

    [Fact]
    public void ResolveFallbackDirectories_VersionAscendingThenOthersThenRoot()
    {
        var dirs = new[] { "1.6", "1.4", "Common", "Data", "1.8" };
        Assert.Equal(new[] { "1.4", "1.6", "Common", "Data", "." }, LoadFolders.ResolveFallbackDirectories(dirs, "1.7.4990"));
    }

    [Fact]
    public void SelectVersionList_ThrowsOnInvalidGameVersion() =>
        Assert.Throws<ArgumentException>(() => LoadFolders.SelectVersionList(Doc("<loadFolders/>"), "next"));
}

public sealed class LanguageResolverTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rtai-lang-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Resolve_ReturnsRequestedLanguageWhenFolderExists()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Languages", "ChineseSimplified", "Keyed"));
        var result = LanguageResolver.Resolve(_root, "Keyed", ["ChineseSimplified", "English"]);
        Assert.Equal("ChineseSimplified", result.EffectiveLanguage);
        Assert.True(result.TranslationFolderFound);
    }

    [Fact]
    public void Resolve_FallsThroughToLaterLanguage()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Languages", "ChineseTraditional", "Keyed"));
        var result = LanguageResolver.Resolve(_root, "Keyed", ["ChineseSimplified", "ChineseTraditional", "English"]);
        Assert.Equal("ChineseTraditional", result.EffectiveLanguage);
    }

    [Fact]
    public void Resolve_ReportsNoFolderWhenNothingMatches()
    {
        var result = LanguageResolver.Resolve(_root, "Keyed", ["ChineseSimplified", "English"]);
        Assert.False(result.TranslationFolderFound);
        Assert.Null(result.EffectiveLanguage);
        Assert.Equal("ChineseSimplified", result.RequestedLanguage);
    }

    [Fact]
    public void IsEnglish_MatchesCaseInsensitively() => Assert.True(LanguageResolver.IsEnglish("english"));

    [Fact]
    public void OrderCandidates_PutsRequestedFirstAndEnglishLast()
    {
        var ordered = LanguageResolver.OrderCandidates(
            "ChineseSimplified",
            ["Spanish", "English", "ChineseTraditional", "ChineseSimplified"]);
        Assert.Equal(["ChineseSimplified", "ChineseTraditional", "Spanish", "English"], ordered);
    }

    [Fact]
    public void OrderCandidates_DeduplicatesCaseInsensitively()
    {
        var ordered = LanguageResolver.OrderCandidates("ChineseSimplified", ["chinesesimplified", "English"]);
        Assert.Equal(["ChineseSimplified", "English"], ordered);
    }

    [Fact]
    public void OrderCandidates_KeepsRequestedWhenNotInstalled()
    {
        var ordered = LanguageResolver.OrderCandidates("Korean", ["English", "Spanish"]);
        Assert.Equal(["Korean", "Spanish", "English"], ordered);
    }

    public LanguageResolverTests() { }
    ~LanguageResolverTests() { try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { } }
}

public sealed class AstPathTests
{
    private static XElement Root()
    {
        var doc = XDocument.Parse("<Def><categories><li><label>a</label></li><li><label>b</label></li></categories><label>top</label></Def>");
        return doc.Root!;
    }

    [Fact]
    public void Segments_UsesIndexForRepeatedSiblings()
    {
        var root = Root();
        var second = root.Element("categories")!.Elements("li").ElementAt(1).Element("label")!;
        Assert.Equal(new[] { "categories", "li.1", "label" }, AstPath.Segments(root, second));
    }

    [Fact]
    public void Build_ComposesTypeDefNameAndPath()
    {
        var root = Root();
        var label = root.Element("label")!;
        Assert.Equal("ThingDef.Medicine.label", AstPath.Build("ThingDef", "Medicine", root, label));
    }

    [Fact]
    public void Build_UsesHandleWhenProvided()
    {
        var root = Root();
        Assert.Equal("ThingDef.Medicine.stages.1", AstPath.Build("ThingDef", "Medicine", root, root, "stages.1"));
    }

    [Fact]
    public void Segments_ThrowsForNonDescendant()
    {
        var root = Root();
        Assert.Throws<ArgumentException>(() => AstPath.Segments(root, new XElement("other")));
    }
}

public sealed class CoverageReportTests
{
    [Fact]
    public void Summarize_CountsByReason()
    {
        var entries = new[]
        {
            new CoverageEntry("a", "1.7/A.xml", CoverageReason.MissingKey),
            new CoverageEntry("b", "1.7/B.xml", CoverageReason.MissingKey),
            new CoverageEntry("c", "1.7/C.xml", CoverageReason.Unused)
        };
        var summary = CoverageReport.Summarize(10, 8, 7, entries);
        Assert.Equal(3, summary.Missing);
        Assert.Equal(2, summary.Counts[CoverageReason.MissingKey]);
        Assert.Equal(0.7, summary.Coverage, 3);
    }

    [Fact]
    public void ToMarkdown_ContainsCoreSectionsAndRows()
    {
        var entries = new[]
        {
            new CoverageEntry("ThingDef.Med.defName", "1.7/Defs/Med.xml", CoverageReason.MissingKey, "对象不存在"),
            new CoverageEntry("Keyed.Root.Thing", "1.7/Languages/zh/Keyed/Things.xml", CoverageReason.Unused)
        };
        var summary = CoverageReport.Summarize(2, 1, 1, entries);
        var md = CoverageReport.ToMarkdown("1.7.4990", "官方中文", summary, entries);
        Assert.Contains("## 结果摘要", md);
        Assert.Contains("## Why 区块", md);
        Assert.Contains("## 对象不存在明细", md);
        Assert.Contains("## 未被使用明细", md);
        Assert.Contains("`ThingDef.Med.defName`", md);
    }
}
