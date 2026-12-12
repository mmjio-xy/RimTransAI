using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class XmlCollectorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    public XmlCollectorTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Collect_ParsesWellFormedXmlAndPreservesRelativeKey()
    {
        var path = Write("a.xml", "<Defs><A/></Defs>");
        var result = new XmlCollector().Collect([new XmlSource("m", "1.7/Defs/a.xml", path)]);
        Assert.Equal("1.7/Defs/a.xml", Assert.Single(result).Source.RelativePath);
    }

    [Theory]
    [InlineData(".hidden.xml")]
    [InlineData("._mac.xml")]
    public void Collect_SkipsHiddenAndTemporaryFiles(string name)
    {
        var path = Write(name, "<Defs/>");
        Assert.Empty(new XmlCollector().Collect([new XmlSource("m", name, path)]));
    }

    [Fact]
    public void Collect_IsolatesMalformedXml()
    {
        var bad = Write("bad.xml", "<Defs>"); var good = Write("good.xml", "<Defs/>");
        Assert.Equal("good.xml", Assert.Single(new XmlCollector().Collect([
            new XmlSource("m", "bad.xml", bad), new XmlSource("m", "good.xml", good)])).Source.RelativePath);
    }

    [Fact]
    public void Collect_MarksUnusedVersionSource()
    {
        var path = Write("old.xml", "<Defs/>");
        Assert.Contains(Assert.Single(new XmlCollector().Collect([new XmlSource("m", "1.5/Defs/old.xml", path, true)])).Marks,
            x => x.Kind == OverReportKind.FromUnusedVersionFolder);
    }

    [Fact]
    public void Collect_OrdersByPackageAndRelativePath()
    {
        var paths = new[] { Write("z.xml", "<Defs/>") , Write("a.xml", "<Defs/>") };
        var result = new XmlCollector().Collect([new XmlSource("z", "z.xml", paths[0]), new XmlSource("a", "a.xml", paths[1])]);
        Assert.Equal(new[] { "a", "z" }, result.Select(x => x.Source.PackageId));
    }

    [Fact]
    public void Collect_NormalizesBackslashKeyToForwardSlash()
    {
        var path = Write("a.xml", "<Defs/>");
        var result = new XmlCollector().Collect([new XmlSource("m", @"1.7\Defs\a.xml", path)]);
        Assert.Equal("1.7/Defs/a.xml", Assert.Single(result).Source.RelativePath);
    }

    [Fact]
    public void Collect_IsolatesEmptyFile()
    {
        var empty = Write("empty.xml", ""); var good = Write("good.xml", "<Defs/>");
        Assert.Equal("good.xml", Assert.Single(new XmlCollector().Collect([
            new XmlSource("m", "empty.xml", empty), new XmlSource("m", "good.xml", good)])).Source.RelativePath);
    }

    [Fact]
    public void Collect_IsolatesMultipleRoots()
    {
        var bad = Write("multi.xml", "<Defs/><Other/>"); var good = Write("good.xml", "<Defs/>");
        Assert.Equal("good.xml", Assert.Single(new XmlCollector().Collect([
            new XmlSource("m", "multi.xml", bad), new XmlSource("m", "good.xml", good)])).Source.RelativePath);
    }

    [Fact]
    public void Collect_OrderIsDeterministicAcrossTenRuns()
    {
        var paths = new[] { Write("b.xml", "<Defs/>"), Write("a.xml", "<Defs/>"), Write("c.xml", "<Defs/>") };
        var sources = new[]
        {
            new XmlSource("m", "b.xml", paths[0]), new XmlSource("m", "a.xml", paths[1]), new XmlSource("m", "c.xml", paths[2])
        };
        var signatures = Enumerable.Range(0, 10)
            .Select(_ => string.Join('|', new XmlCollector().Collect(sources).Select(x => x.Source.RelativePath)))
            .Distinct().ToArray();
        Assert.Single(signatures);
    }

    [Fact]
    public void Collect_PreservesWhitespaceAndLineInfo()
    {
        var path = Write("indent.xml", "<Defs>\n  <A/>\n</Defs>");
        var document = Assert.Single(new XmlCollector().Collect([new XmlSource("m", "indent.xml", path)])).Document;
        Assert.Contains(document.Root!.Elements(), e => e.Name.LocalName == "A" && e is System.Xml.IXmlLineInfo { LineNumber: 2 });
    }

    private string Write(string name, string value) { var path = Path.Combine(_root, name); File.WriteAllText(path, value); return path; }
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
