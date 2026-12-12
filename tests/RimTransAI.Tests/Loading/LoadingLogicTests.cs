using System.Xml.Linq;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class LoadingLogicTests
{
    [Fact]
    public void ModCatalog_SortsOrdinalAndIsDeterministic()
    {
        var input = new[] { Mod("z.mod"), Mod("A.mod"), Mod("a.mod") };
        for (var i = 0; i < 10; i++)
            Assert.Equal(new[] { "A.mod", "a.mod", "z.mod" }, new ModCatalog().Sort(input).Select(x => x.PackageId));
    }

    [Fact]
    public void FolderPlanner_IncludesRootAndUnusedVersionDirectory()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(temp.Path, "1.6"));
        Directory.CreateDirectory(Path.Combine(temp.Path, "1.7"));
        var folders = new FolderPlanner().Plan(new ScanProfile("1.7", [new ModDescriptor("x.mod", temp.Path, [])]));
        Assert.Contains(folders, f => f.RelativePath == ".");
        Assert.Contains(folders, f => f.RelativePath == "1.6" && f.UnusedVersionFolder);
    }

    [Fact]
    public void XmlCollector_SkipsHiddenAndMalformedAndMarksUnusedFolder()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(Path.Combine(temp.Path, "ok.xml"), "<Defs/>");
        File.WriteAllText(Path.Combine(temp.Path, ".hidden.xml"), "<Defs/>");
        File.WriteAllText(Path.Combine(temp.Path, "bad.xml"), "<Defs>");
        var results = new XmlCollector().Collect([
            new XmlSource("x.mod", "Defs/ok.xml", Path.Combine(temp.Path, "ok.xml"), true),
            new XmlSource("x.mod", "Defs/.hidden.xml", Path.Combine(temp.Path, ".hidden.xml")),
            new XmlSource("x.mod", "Defs/bad.xml", Path.Combine(temp.Path, "bad.xml"))]);
        Assert.Single(results);
        Assert.Contains(results[0].Marks, m => m.Kind == OverReportKind.FromUnusedVersionFolder);
    }

    [Fact]
    public void UnifiedDocument_DeepCopiesAndPreservesSource()
    {
        using var temp = new TempDirectory();
        var doc = XDocument.Parse("<Defs><ThingDef><label>Text</label></ThingDef></Defs>");
        var merged = UnifiedDocument.Merge([new CollectedXml(new XmlSource("x.mod", "Defs/a.xml", temp.Path), doc, [])]);
        Assert.NotSame(doc.Root!.Elements().Single(), merged.Nodes.Single().Element);
        Assert.Equal("x.mod", merged.Sources[merged.Nodes.Single().Element].PackageId);
    }

    [Fact]
    public void PatchEngine_UnknownOperationProducesDiagnostic()
    {
        var doc = XDocument.Parse("<Defs><ThingDef><label>Text</label></ThingDef></Defs>");
        var diagnostics = new List<string>();
        var patch = XElement.Parse("<Patch><MyCustomOp><xpath>Defs/ThingDef</xpath></MyCustomOp></Patch>");
        var report = PatchEngine.ApplyWithReport(doc, [patch], ["x.mod"], diagnostics);
        Assert.Equal(0, report.Applied);
        Assert.Equal(0, report.Failed);
        Assert.Single(report.UnknownOperations);
        Assert.Contains(diagnostics, d => d.Contains("未知补丁操作"));
    }

    [Fact]
    public void Inheritance_ExpandsParentAndDetectsCyclesAndConditional()
    {
        var defs = new[]
        {
            XElement.Parse("<ThingDef Name='Base'><label>Base label</label></ThingDef>"),
            XElement.Parse("<ThingDef Name='Child' ParentName='Base' MayRequire='x.mod'><description>Child</description></ThingDef>"),
            XElement.Parse("<ThingDef Name='LoopA' ParentName='LoopB'/ >".Replace("/ >", "/>")),
            XElement.Parse("<ThingDef Name='LoopB' ParentName='LoopA'/ >".Replace("/ >", "/>"))
        };
        var result = new Inheritance().Expand(defs);
        var child = result.Expanded.Single(x => (string?)x.Attribute("Name") == "Child");
        Assert.Equal("Base label", (string?)child.Element("label"));
        Assert.Contains(result.Marks[child], m => m.Kind == OverReportKind.Conditional);
        Assert.NotEmpty(result.Cycles);
    }

    [Fact]
    public void TextValueReader_UsesPlainTextOrInlineMarkup()
    {
        var reader = new TextValueReader();
        Assert.Equal("hello", reader.Read(XElement.Parse("<label>hello</label>")).Value);
        var inline = reader.Read(XElement.Parse("<label>Hello <b>world</b></label>"));
        Assert.True(inline.HasInlineMarkup);
        Assert.Contains("<b>world</b>", inline.Value);
    }

    [Fact]
    public void DefPathBuilder_PrefersHandleAndUsesZeroBasedIndex()
    {
        var builder = new DefPathBuilder();
        Assert.Equal("Gun.parts.core", builder.TKey("ThingDef", "Gun", ["parts", "0"], "parts.core"));
        Assert.Equal("Gun.rulesStrings.0", builder.Build("Gun", ["rulesStrings", "0"]));
    }

    [Fact]
    public void ConflictTracker_KeepsFirstAndMarksLosers()
    {
        var a = Candidate("hello", "first"); var b = Candidate("hello", "second");
        var result = new ConflictTracker().Merge([a, b]);
        Assert.Equal("first", Assert.Single(result.Items).Text);
        Assert.Contains(Assert.Single(result.Conflicts).Loser.Marks, m => m.Kind == OverReportKind.ConflictLoser);
    }

    [Fact]
    public void CompatLayer_ResolvesLegacyKeyWithoutChangingIt()
    {
        var mapping = new LegacyKeyMapping("old.key", "new.path", "TKey.short");
        var compat = new CompatLayer();
        Assert.Equal("new.path", compat.Resolve("old.key", [mapping]));
        Assert.Null(compat.Resolve("unknown", [mapping]));
        Assert.Equal("old.key", mapping.LegacyKey);
    }

    [Fact]
    public void DefShape_MarksUnknownFieldAndKeepsKnownFieldClean()
    {
        var shape = new DefShape();
        Assert.Empty(shape.ClassifyField("label", ["label", "description"]));
        Assert.Contains(shape.ClassifyField("modText", ["label"]), m => m.Kind == OverReportKind.UnknownField && m.Detail == "modText");
    }

    [Fact]
    public void DirectXmlDeserializer_ExposesExplicitRuntimeBoundary()
    {
        Assert.Throws<NotImplementedException>(() => new DirectXmlDeserializer().Deserialize(XElement.Parse("<label/>"), typeof(string)));
    }

    [Fact(Skip = "DirectXmlToObjectNew 全字段映射依赖游戏程序集的 Cecil 契约，计划 M4 验证后实现。")]
    public void DirectXmlDeserializer_MapsGameFieldMetadata()
    {
    }

    private static ModDescriptor Mod(string id) => new(id, ".", []);
    private static TranslationCandidate Candidate(string key, string text) => new(key, text, "", new SourceLocation("m", "f.xml"), []);

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        public TempDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
