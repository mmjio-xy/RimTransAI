using System.Xml.Linq;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class PatchEngineTests
{
    [Fact]
    public void UnknownOperation_IsReportedSeparately_AndNotCountedAsFailure()
    {
        var doc = XDocument.Parse("<Defs><ThingDef><defName>X</defName><label>orig</label></ThingDef></Defs>");
        var patch = XElement.Parse("""
            <Patch>
              <Operation Class="MyMod.PatchOperationCustom">
                <xpath>Defs/ThingDef[defName="X"]</xpath>
              </Operation>
            </Patch>
            """);
        var diagnostics = new List<string>();

        var report = PatchEngine.ApplyWithReport(doc, [patch], [], diagnostics);

        Assert.Equal(0, report.Applied);
        Assert.Equal(0, report.Failed);
        var unknown = Assert.Single(report.UnknownOperations);
        Assert.Equal("PatchOperationCustom", unknown.Name);
        Assert.Equal("Defs/ThingDef[defName=\"X\"]", unknown.XPath);
        Assert.Contains(diagnostics, d => d.Contains("未知补丁操作"));
    }

    [Fact]
    public void PatchOperationReplace_ReplacesMatchedNode()
    {
        var doc = XDocument.Parse("<Defs><ThingDef><defName>X</defName><label>orig</label></ThingDef></Defs>");
        var patch = XElement.Parse("""
            <Patch>
              <Operation Class="PatchOperationReplace">
                <xpath>Defs/ThingDef[defName="X"]/label</xpath>
                <value><label>patched</label></value>
              </Operation>
            </Patch>
            """);
        var diagnostics = new List<string>();
        var applied = PatchEngine.Apply(doc, [patch], [], diagnostics);
        Assert.Equal(1, applied);
        Assert.Equal("patched", (string?)doc.Root!.Element("ThingDef")!.Element("label"));
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void PatchOperationAdd_AppendsDescription()
    {
        var doc = XDocument.Parse("<Defs><ThingDef><defName>X</defName></ThingDef></Defs>");
        var patch = XElement.Parse("""
            <Patch>
              <Operation Class="PatchOperationAdd">
                <xpath>Defs/ThingDef[defName="X"]</xpath>
                <value><description>new desc</description></value>
              </Operation>
            </Patch>
            """);
        PatchEngine.Apply(doc, [patch], [], []);
        Assert.Equal("new desc", (string?)doc.Root!.Element("ThingDef")!.Element("description"));
    }

    [Fact]
    public void Sequence_StopsAfterFailedStep()
    {
        var doc = XDocument.Parse("<Defs><ThingDef><defName>X</defName></ThingDef></Defs>");
        var patch = XElement.Parse("""
            <Patch>
              <Operation Class="PatchOperationSequence">
                <operations>
                  <li Class="PatchOperationTest"><xpath>Defs/ThingDef[defName="Nope"]</xpath></li>
                  <li Class="PatchOperationAdd"><xpath>Defs/ThingDef[defName="X"]</xpath><value><description>d</description></value></li>
                </operations>
              </Operation>
            </Patch>
            """);
        var diagnostics = new List<string>();
        var applied = PatchEngine.Apply(doc, [patch], [], diagnostics);
        Assert.Equal(0, applied);
        Assert.Null(doc.Root!.Element("ThingDef")!.Element("description"));
        Assert.NotEmpty(diagnostics);
    }

    [Fact]
    public void FindMod_AppliesMatchWhenModActive()
    {
        var doc = XDocument.Parse("<Defs><ThingDef><defName>X</defName></ThingDef></Defs>");
        var patch = XElement.Parse("""
            <Patch>
              <Operation Class="PatchOperationFindMod">
                <mods><li>ludeon.rimworld</li></mods>
                <match><Operation Class="PatchOperationAdd"><xpath>Defs/ThingDef[defName="X"]</xpath><value><description>core</description></value></Operation></match>
                <nomatch><Operation Class="PatchOperationAdd"><xpath>Defs/ThingDef[defName="X"]</xpath><value><description>other</description></value></Operation></nomatch>
              </Operation>
            </Patch>
            """);
        PatchEngine.Apply(doc, [patch], ["Ludeon.RimWorld"], []);
        Assert.Equal("core", (string?)doc.Root!.Element("ThingDef")!.Element("description"));
    }

    [Fact]
    public void AttributeSet_UpdatesMatchedNode()
    {
        var doc = XDocument.Parse("<Defs><ThingDef><defName>X</defName></ThingDef></Defs>");
        var patch = XElement.Parse("""
            <Patch>
              <Operation Class="PatchOperationAttributeSet">
                <xpath>Defs/ThingDef[defName="X"]</xpath>
                <attribute>MayRequire</attribute>
                <value>ludeon.rimworld</value>
              </Operation>
            </Patch>
            """);
        PatchEngine.Apply(doc, [patch], [], []);
        Assert.Equal("ludeon.rimworld", (string?)doc.Root!.Element("ThingDef")!.Attribute("MayRequire"));
    }

    [Fact]
    public void FindMod_RequiresExactName_NotTailMatch()
    {
        static XDocument Doc() => XDocument.Parse("<Defs><ThingDef><defName>X</defName><label>orig</label></ThingDef></Defs>");
        var patch = XElement.Parse("""
            <Patch>
              <Operation Class="PatchOperationFindMod">
                <mods><li>Bar</li></mods>
                <match><Operation Class="PatchOperationAdd"><xpath>Defs/ThingDef[defName="X"]</xpath><value><description>bar</description></value></Operation></match>
                <nomatch><Operation Class="PatchOperationAdd"><xpath>Defs/ThingDef[defName="X"]</xpath><value><description>none</description></value></Operation></nomatch>
              </Operation>
            </Patch>
            """);

        var tailOnly = Doc();
        PatchEngine.Apply(tailOnly, [patch], ["Foo.Bar"], []);
        Assert.Equal("none", (string?)tailOnly.Root!.Element("ThingDef")!.Element("description"));

        var exact = Doc();
        PatchEngine.Apply(exact, [patch], ["Bar"], []);
        Assert.Equal("bar", (string?)exact.Root!.Element("ThingDef")!.Element("description"));
    }

    [Fact]
    public void OperationReport_RecordsStateXPathAndStructuralChange()
    {
        var doc = XDocument.Parse("<Defs><ThingDef><defName>X</defName></ThingDef></Defs>");
        var patch = XElement.Parse("""
            <Patch>
              <Operation Class="PatchOperationAdd">
                <xpath>Defs/ThingDef[defName="X"]</xpath>
                <value><description>d</description></value>
              </Operation>
            </Patch>
            """);

        var report = PatchEngine.ApplyWithReport(doc, [patch], [], []);

        var operation = Assert.Single(report.Operations);
        Assert.Equal(PatchEngine.PatchOperationState.Applied, operation.State);
        Assert.Equal("PatchOperationAdd", operation.Class);
        Assert.Equal("Defs/ThingDef[defName=\"X\"]", operation.XPath);
        Assert.True(operation.StructuralChange > 0);
        Assert.Equal(1, report.Applied);
    }

    [Fact]
    public void SetName_DropsAttributes()
    {
        var doc = XDocument.Parse("<Defs><ThingDef><defName>X</defName><label old=\"1\">t</label></ThingDef></Defs>");
        var patch = XElement.Parse("""
            <Patch>
              <Operation Class="PatchOperationSetName">
                <xpath>Defs/ThingDef[defName="X"]/label</xpath>
                <name>renamed</name>
              </Operation>
            </Patch>
            """);

        PatchEngine.Apply(doc, [patch], [], []);

        var renamed = doc.Root!.Element("ThingDef")!.Element("renamed");
        Assert.NotNull(renamed);
        Assert.Null(renamed!.Attribute("old"));
        Assert.Equal("t", renamed.Value);
    }

    [Fact]
    public void Insert_DefaultPrependsBeforeTarget()
    {
        var doc = XDocument.Parse("<Defs><ThingDef><defName>X</defName><label>t</label></ThingDef></Defs>");
        var patch = XElement.Parse("""
            <Patch>
              <Operation Class="PatchOperationInsert">
                <xpath>Defs/ThingDef[defName="X"]/label</xpath>
                <value><description>inserted</description></value>
              </Operation>
            </Patch>
            """);

        PatchEngine.Apply(doc, [patch], [], []);

        var names = doc.Root!.Element("ThingDef")!.Elements().Select(e => e.Name.LocalName).ToArray();
        Assert.Equal("description", names[1]);
        Assert.Equal("label", names[2]);
    }

    [Fact]
    public void AttributeAdd_WhenAlreadyPresent_IsFailure()
    {
        var doc = XDocument.Parse("<Defs><ThingDef><defName>X</defName></ThingDef></Defs>");
        var patch = XElement.Parse("""
            <Patch>
              <Operation Class="PatchOperationAttributeAdd">
                <xpath>Defs/ThingDef[defName="X"]</xpath>
                <attribute>MayRequire</attribute>
                <value>a</value>
              </Operation>
            </Patch>
            """);
        doc.Root!.Element("ThingDef")!.SetAttributeValue("MayRequire", "existing");
        var diagnostics = new List<string>();

        var report = PatchEngine.ApplyWithReport(doc, [patch], [], diagnostics);

        Assert.Equal(0, report.Applied);
        Assert.Equal(1, report.Failed);
        Assert.Equal("existing", (string?)doc.Root!.Element("ThingDef")!.Attribute("MayRequire"));
    }

    [Fact]
    public void Conditional_MatchedWithoutBranches_IsFailure()
    {
        var doc = XDocument.Parse("<Defs><ThingDef><defName>X</defName></ThingDef></Defs>");
        var patch = XElement.Parse("""
            <Patch>
              <Operation Class="PatchOperationConditional">
                <xpath>Defs/ThingDef[defName="X"]</xpath>
              </Operation>
            </Patch>
            """);

        // 官方语义：xpath 命中但 match 为空 → return nomatch != null → false。
        var applied = PatchEngine.Apply(doc, [patch], [], []);
        Assert.Equal(0, applied);
    }

    [Fact]
    public void FindMod_InactiveWithoutNomatch_IsSuccess()
    {
        var doc = XDocument.Parse("<Defs><ThingDef><defName>X</defName></ThingDef></Defs>");
        var patch = XElement.Parse("""
            <Patch>
              <Operation Class="PatchOperationFindMod">
                <mods><li>NotActive</li></mods>
              </Operation>
            </Patch>
            """);

        var applied = PatchEngine.Apply(doc, [patch], [], []);
        Assert.Equal(1, applied);
    }

    [Fact]
    public void ClassBranch_SeesPriorMutation()
    {
        var doc = XDocument.Parse("<Defs><ThingDef><defName>X</defName></ThingDef></Defs>");
        var patch = XElement.Parse("""
            <Patch>
              <Operation Class="PatchOperationSequence">
                <operations>
                  <li Class="PatchOperationAdd"><xpath>Defs/ThingDef[defName="X"]</xpath><value><description>d</description></value></li>
                  <li Class="PatchOperationConditional">
                    <xpath>Defs/ThingDef[defName="X"]/description</xpath>
                    <match><Operation Class="PatchOperationAdd"><xpath>Defs/ThingDef[defName="X"]</xpath><value><tested>yes</tested></value></Operation></match>
                  </li>
                </operations>
              </Operation>
            </Patch>
            """);

        var applied = PatchEngine.Apply(doc, [patch], [], []);

        Assert.Equal(1, applied);
        Assert.NotNull(doc.Root!.Element("ThingDef")!.Element("tested"));
    }

    [Fact]
    public void InvalidXPath_IsFailure_ButLaterOperationsContinue()
    {
        var doc = XDocument.Parse("<Defs><ThingDef><defName>X</defName></ThingDef></Defs>");
        var patch = XElement.Parse("""
            <Patch>
              <Operation Class="PatchOperationAdd">
                <xpath>Defs/ThingDef[defName="</xpath>
                <value><bad>1</bad></value>
              </Operation>
              <Operation Class="PatchOperationAdd">
                <xpath>Defs/ThingDef[defName="X"]</xpath>
                <value><description>ok</description></value>
              </Operation>
            </Patch>
            """);

        var report = PatchEngine.ApplyWithReport(doc, [patch], [], []);

        Assert.Equal(1, report.Failed);
        Assert.Equal(1, report.Applied);
        Assert.Equal("ok", (string?)doc.Root!.Element("ThingDef")!.Element("description"));
    }

    [Fact]
    public void Insert_AppendPlacesTwoNodesInOfficialReverseOrder()
    {
        var doc = XDocument.Parse("<Defs><ThingDef><defName>X</defName><label>t</label></ThingDef></Defs>");
        var patch = XElement.Parse("""
            <Patch>
              <Operation Class="PatchOperationInsert">
                <xpath>Defs/ThingDef[defName="X"]/label</xpath>
                <Order>Append</Order>
                <value><a/><b/></value>
              </Operation>
            </Patch>
            """);

        PatchEngine.Apply(doc, [patch], [], []);

        var names = doc.Root!.Element("ThingDef")!.Elements().Select(e => e.Name.LocalName).ToArray();
        Assert.Equal(new[] { "defName", "label", "b", "a" }, names);
    }

    [Fact]
    public void UnknownPatch_RecordsTargetsBeforeLaterDelete()
    {
        var doc = XDocument.Parse("<Defs><ThingDef><defName>X</defName><label>t</label></ThingDef></Defs>");
        var patch = XElement.Parse("""
            <Patch>
              <Operation Class="MyMod.PatchOperationCustom">
                <xpath>Defs/ThingDef[defName="X"]</xpath>
              </Operation>
              <Operation Class="PatchOperationRemove">
                <xpath>Defs/ThingDef[defName="X"]</xpath>
              </Operation>
            </Patch>
            """);

        var report = PatchEngine.ApplyWithReport(doc, [patch], [], []);

        var unknownOp = report.Operations[0];
        Assert.Equal(PatchEngine.PatchOperationState.Unknown, unknownOp.State);
        Assert.Contains("ThingDef:X", unknownOp.Targets);
        Assert.Equal(0, report.Failed);
        Assert.Equal(1, report.Applied);
    }
}
