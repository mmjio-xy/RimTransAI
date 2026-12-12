using System.Xml.Linq;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class DefInheritanceTests
{
    private static InheritanceInput Input(string xml, int modOrder, string path = "Defs/Test.xml") =>
        new(new CollectedXml(new XmlSource("mod", path, "x"), XDocument.Parse(xml), []), modOrder);

    private static IReadOnlyList<InheritedDef> Apply(params InheritanceInput[] inputs)
    {
        var diagnostics = new List<string>();
        var result = DefInheritance.Apply(inputs, diagnostics);
        Assert.Empty(diagnostics);
        return result;
    }

    [Fact]
    public void MergesParentFieldsAndAppendsListElements()
    {
        var result = Apply(Input("""
            <Defs>
              <ThingDef Name="BaseThing">
                <label>base</label>
                <description>base desc</description>
                <comps>
                  <li><Class>CompProps_A</Class></li>
                </comps>
              </ThingDef>
              <ThingDef ParentName="BaseThing">
                <defName>Child</defName>
                <label>child</label>
                <comps>
                  <li><Class>CompProps_B</Class></li>
                </comps>
              </ThingDef>
            </Defs>
            """, 0));
        var child = result.Single(d => (string?)d.Element.Element("defName") == "Child").Element;
        Assert.Equal("child", (string?)child.Element("label"));
        Assert.Equal("base desc", (string?)child.Element("description"));
        Assert.Equal(2, child.Element("comps")!.Elements("li").Count());
    }

    [Fact]
    public void InheritFalseReplacesParentShape()
    {
        var result = Apply(Input("""
            <Defs>
              <ThingDef Name="BaseThing">
                <label>base</label>
                <description>base desc</description>
              </ThingDef>
              <ThingDef ParentName="BaseThing" Inherit="false">
                <defName>Child</defName>
                <label>only</label>
              </ThingDef>
            </Defs>
            """, 0));
        var child = result.Single(d => (string?)d.Element.Element("defName") == "Child").Element;
        Assert.Equal("only", (string?)child.Element("label"));
        Assert.Null(child.Element("description"));
    }

    [Fact]
    public void PicksNearestParentWithinModLoadOrder()
    {
        var result = DefInheritance.Apply([
            Input("<Defs><ThingDef Name='Same'><label>core</label></ThingDef></Defs>", 0, "Core.xml"),
            Input("<Defs><ThingDef Name='Same'><label>mod</label></ThingDef></Defs>", 1, "Mod1.xml"),
            Input("<Defs><ThingDef ParentName='Same'><defName>Child</defName></ThingDef></Defs>", 1, "Mod1Child.xml"),
        ], new List<string>());
        var child = result.Single(d => (string?)d.Element.Element("defName") == "Child").Element;
        Assert.Equal("mod", (string?)child.Element("label"));
    }

    [Fact]
    public void MissingParentKeepsChildAsIsAndReports()
    {
        var diagnostics = new List<string>();
        var result = DefInheritance.Apply(
            [Input("<Defs><ThingDef ParentName='Missing'><defName>Child</defName><label>x</label></ThingDef></Defs>", 0)],
            diagnostics);
        Assert.Equal("x", (string?)result.Single().Element.Element("label"));
        Assert.Contains(diagnostics, d => d.Contains("Missing"));
    }

    [Fact]
    public void CycleIsReportedWithoutDroppingDefinitions()
    {
        var diagnostics = new List<string>();
        var result = DefInheritance.Apply([
            Input("<Defs><ThingDef Name='A' ParentName='B'><label>a</label></ThingDef></Defs>", 0, "a.xml"),
            Input("<Defs><ThingDef Name='B' ParentName='A'><label>b</label></ThingDef></Defs>", 0, "b.xml"),
        ], diagnostics);
        Assert.Equal(2, result.Count);
        Assert.NotEmpty(diagnostics);
    }
}
