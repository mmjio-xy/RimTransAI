using System.Xml.Linq;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class InheritanceTests
{
    [Fact]
    public void Expand_InheritsMissingParentFields()
    {
        var result = new Inheritance().Expand([
            XElement.Parse("<ThingDef Name='Parent'><label>Base label</label></ThingDef>"),
            XElement.Parse("<ThingDef Name='Child' ParentName='Parent'><description>Child text</description></ThingDef>")]);
        var child = result.Expanded.Single(x => (string?)x.Attribute("Name") == "Child");
        Assert.Equal("Base label", (string?)child.Element("label"));
        Assert.Equal("Child text", (string?)child.Element("description"));
    }

    [Fact]
    public void Expand_ChildFieldWinsOverParent()
    {
        var result = new Inheritance().Expand([
            XElement.Parse("<ThingDef Name='Parent'><label>Parent</label></ThingDef>"),
            XElement.Parse("<ThingDef Name='Child' ParentName='Parent'><label>Child</label></ThingDef>")]);
        Assert.Equal("Child", (string?)result.Expanded.Single(x => (string?)x.Attribute("Name") == "Child").Element("label"));
    }

    [Fact]
    public void Expand_ReportsMissingParentWithoutDroppingDefinition()
    {
        var result = new Inheritance().Expand([XElement.Parse("<ThingDef Name='Child' ParentName='Missing'/>")]);
        Assert.Single(result.Expanded);
        Assert.Empty(result.Cycles);
    }

    [Fact]
    public void Expand_ReportsCycleAndRetainsCandidates()
    {
        var result = new Inheritance().Expand([
            XElement.Parse("<ThingDef Name='A' ParentName='B'/>") ,
            XElement.Parse("<ThingDef Name='B' ParentName='A'/>")]);
        Assert.Equal(2, result.Expanded.Count);
        Assert.NotEmpty(result.Cycles);
    }

    [Fact]
    public void Expand_MarksMayRequireWithoutFiltering()
    {
        var result = new Inheritance().Expand([XElement.Parse("<ThingDef Name='Conditional' MayRequire='optional.mod'><label>Text</label></ThingDef>")]);
        Assert.Single(result.Expanded);
        Assert.Contains(result.Marks[result.Expanded[0]], x => x.Kind == OverReportKind.Conditional);
    }
}
