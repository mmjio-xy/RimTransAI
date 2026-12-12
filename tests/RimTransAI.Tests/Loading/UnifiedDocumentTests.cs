using System.Xml.Linq;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class UnifiedDocumentTests
{
    [Fact] public void Merge_EmptyInputReturnsEmpty() => Assert.Empty(UnifiedDocument.Merge([]).Nodes);
    [Fact] public void Merge_DeepCopiesElements()
    {
        var source = XElement.Parse("<Defs><A/></Defs>");
        var result = UnifiedDocument.Merge([Collected(source, "a.xml")]);
        Assert.NotSame(source.Element("A"), Assert.Single(result.Nodes).Element);
    }
    [Fact] public void Merge_MapsSourceForEachNode()
    {
        var result = UnifiedDocument.Merge([Collected(XElement.Parse("<Defs><A/><B/></Defs>"), "f.xml")]);
        Assert.All(result.Nodes, x => Assert.Equal("m", result.Sources[x.Element].PackageId));
    }
    [Fact] public void Merge_PreservesSameNamedNodesAcrossFiles()
    {
        var result = UnifiedDocument.Merge([Collected(XElement.Parse("<Defs><ThingDef/></Defs>"), "a.xml"), Collected(XElement.Parse("<Defs><ThingDef/></Defs>"), "b.xml")]);
        Assert.Equal(2, result.Nodes.Count);
    }
    private static CollectedXml Collected(XElement root, string path) => new(new XmlSource("m", path, ""), new XDocument(root), []);
}
