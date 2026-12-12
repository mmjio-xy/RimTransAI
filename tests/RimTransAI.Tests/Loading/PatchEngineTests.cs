using System.Xml.Linq;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class PatchEngineTests
{
    private static readonly PatchEngine Engine = new();

    [Theory]
    [InlineData("Add")]
    [InlineData("Insert")]
    [InlineData("Remove")]
    [InlineData("Replace")]
    [InlineData("Set")]
    [InlineData("Attribute")]
    public void Apply_RecognizesBuiltinOperationNames(string operation)
    {
        var result = Engine.Apply(UnifiedDocument.Merge([]), [new XElement(operation)]);
        Assert.Empty(result.UnknownOperations);
    }

    [Fact]
    public void Apply_UnknownOperationProducesPatchMayAdd()
    {
        var result = Engine.Apply(UnifiedDocument.Merge([]), [XElement.Parse("<ModOperation xpath='/Defs/*'/>")]);
        Assert.Contains("ModOperation", result.UnknownOperations);
        Assert.Contains(result.Marks, x => x.Kind == OverReportKind.PatchMayAdd && x.Detail.Contains("ModOperation"));
    }

    [Fact]
    public void Apply_LeavesUnifiedInputUnmodified()
    {
        var input = UnifiedDocument.Merge([new CollectedXml(new XmlSource("m", "a.xml", ""), XDocument.Parse("<Defs><A/></Defs>"), [])]);
        Engine.Apply(input, [XElement.Parse("<Unknown/>")]);
        Assert.Single(input.Nodes);
    }
}
