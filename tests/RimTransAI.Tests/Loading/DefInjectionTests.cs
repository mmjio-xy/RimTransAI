using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class DefInjectionTests
{
    [Fact]
    public void Inject_AppliesNamedFieldAndListElementByIndexOrHandle()
    {
        var doc = XDocument.Parse("""
            <Defs>
              <HediffDef>
                <defName>A</defName>
                <label>old</label>
                <stages>
                  <li><label>First</label></li>
                  <li><label>Second</label></li>
                </stages>
              </HediffDef>
            </Defs>
            """);

        var result = DefInjection.Inject(doc,
        [
            ("HediffDef.A.label", "标签"),
            ("HediffDef.A.stages.Second.label", "第二（句柄）"),
            ("HediffDef.A.stages.1.label", "第二（索引）"),
        ], FakeMetadata());

        Assert.Equal(3, result.Applied);
        Assert.Equal(0, result.Unmatched);
        var def = doc.Root!.Element("HediffDef")!;
        Assert.Equal("标签", def.Element("label")!.Value);
        var items = def.Element("stages")!.Elements().ToArray();
        // 句柄注入先执行、索引注入后执行，最终值来自索引条目。
        Assert.Equal("第二（索引）", items[1].Element("label")!.Value);
    }

    [Fact]
    public void Inject_BlocksNoTranslateFields()
    {
        var doc = XDocument.Parse("""
            <Defs>
              <ThingDef>
                <defName>T</defName>
                <description>secret</description>
              </ThingDef>
            </Defs>
            """);
        var metadata = new FakeProvider(new TypeMetadata("ThingDef", false,
        [
            new TypeFieldMetadata { Name = "description", Kind = FieldKind.String, NoTranslate = true },
        ]));

        var result = DefInjection.Inject(doc, [("ThingDef.T.description", "译文")], metadata);

        Assert.Equal(0, result.Applied);
        Assert.Equal(1, result.Blocked);
        Assert.Contains(result.Diagnostics, d => d.Contains("NoTranslate"));
        Assert.Equal("secret", doc.Descendants("description").Single().Value);
    }

    [Fact]
    public void Inject_CountsUnmatchedForMissingDefOrBadPath()
    {
        var doc = XDocument.Parse("<Defs><ThingDef><defName>T</defName><label>x</label></ThingDef></Defs>");

        var result = DefInjection.Inject(doc,
        [
            ("ThingDef.Missing.label", "a"),
            ("ThingDef.T.stages.9.label", "b"),
            ("not-a-key", "c"),
        ], FakeMetadata());

        Assert.Equal(0, result.Applied);
        Assert.Equal(3, result.Unmatched);
        Assert.Contains(result.Diagnostics, d => d.Contains("不足三段"));
    }

    [Fact]
    public void InjectTwoChannels_SynthesizesCodeGeneratedDefsInSecondChannel()
    {
        var doc = XDocument.Parse("""
            <Defs>
              <ThingDef><defName>T</defName><label>x</label></ThingDef>
            </Defs>
            """);

        var result = DefInjection.InjectTwoChannels(
            doc,
            [("ThingDef.T.label", "第一通道")],
            [("RecipeDef.Administer_Ambrosia.label", "第二通道")],
            defType => defType == "RecipeDef"
                ? new XElement("RecipeDef", new XElement("defName", "Administer_Ambrosia"), new XElement("label", "old"))
                : null,
            FakeMetadata());

        Assert.Equal(2, result.Applied);
        Assert.Equal(0, result.Unmatched);
        Assert.Equal("第一通道", doc.Descendants("ThingDef").Single().Element("label")!.Value);
        Assert.Equal("第二通道", doc.Descendants("RecipeDef").Single().Element("label")!.Value);
    }

    private static ITypeMetadataProvider FakeMetadata() => new FakeProvider(
        new TypeMetadata("HediffDef", false,
        [
            new TypeFieldMetadata { Name = "label", Kind = FieldKind.String },
            new TypeFieldMetadata { Name = "stages", Kind = FieldKind.CustomTypeCollection, ElementTypeName = "HediffStage" },
        ]),
        new TypeMetadata("HediffStage", false,
        [
            new TypeFieldMetadata { Name = "label", Kind = FieldKind.String, HasTranslationHandle = true },
        ]),
        new TypeMetadata("ThingDef", false,
        [
            new TypeFieldMetadata { Name = "label", Kind = FieldKind.String },
        ]),
        new TypeMetadata("RecipeDef", false,
        [
            new TypeFieldMetadata { Name = "label", Kind = FieldKind.String },
        ]));

    private sealed class FakeProvider(params TypeMetadata[] types) : ITypeMetadataProvider
    {
        private readonly Dictionary<string, TypeMetadata> byName =
            types.ToDictionary(t => t.ShortName, t => t, System.StringComparer.OrdinalIgnoreCase);

        public TypeMetadata? Find(string typeName) =>
            byName.TryGetValue(typeName, out var type) ? type : null;
    }
}
