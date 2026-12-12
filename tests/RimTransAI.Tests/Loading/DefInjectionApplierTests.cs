using System;
using System.Collections.Generic;
using System.Xml.Linq;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class DefInjectionApplierTests
{
    private static ITypeMetadataProvider Metadata() => new FakeProvider(
        new TypeMetadata("ThingDef", false, new[]
        {
            new TypeFieldMetadata { Name = "label", Kind = FieldKind.String },
            new TypeFieldMetadata { Name = "description", Kind = FieldKind.String },
        }));

    private static XDocument Defs(string xml) => XDocument.Parse(xml);

    [Fact]
    public void Apply_ReplacesSimpleTextFieldsAndReturnsCopy()
    {
        var original = Defs("<Defs><ThingDef><defName>Bed</defName><label>bed</label><description>sleep here</description></ThingDef></Defs>");
        var translations = new Dictionary<string, string>
        {
            ["ThingDef.Bed.label"] = "床",
            ["ThingDef.Bed.description"] = "睡在这里",
        };

        var applied = DefInjectionApplier.Apply(original, translations, Metadata());

        Assert.Equal("床", (string?)applied.Root!.Element("ThingDef")!.Element("label")!);
        Assert.Equal("睡在这里", (string?)applied.Root!.Element("ThingDef")!.Element("description")!);
        // 输入不被修改。
        Assert.Equal("bed", (string?)original.Root!.Element("ThingDef")!.Element("label")!);
    }

    [Fact]
    public void Apply_LeavesUnmatchedFieldsUntouched()
    {
        var defs = Defs("<Defs><ThingDef><defName>Bed</defName><label>bed</label><description>sleep here</description></ThingDef></Defs>");

        var applied = DefInjectionApplier.Apply(
            defs,
            new Dictionary<string, string> { ["ThingDef.Bed.label"] = "床" },
            Metadata());

        Assert.Equal("床", (string?)applied.Root!.Element("ThingDef")!.Element("label")!);
        Assert.Equal("sleep here", (string?)applied.Root!.Element("ThingDef")!.Element("description")!);
    }

    [Fact]
    public void Apply_KeepsMarkupFieldsAndAttributes()
    {
        var defs = Defs(
            "<Defs><ThingDef><defName>Bed</defName><label TKey=\"BedLabel\">bed</label><description>hi <b>x</b></description></ThingDef></Defs>");

        var applied = DefInjectionApplier.Apply(
            defs,
            new Dictionary<string, string>
            {
                ["ThingDef.Bed.BedLabel"] = "床",
                ["ThingDef.Bed.description"] = "你好",
            },
            Metadata());

        var label = applied.Root!.Element("ThingDef")!.Element("label")!;
        Assert.Equal("床", label.Value);
        Assert.Equal("BedLabel", (string?)label.Attribute("TKey"));
        // 内含子元素的字段不参与简单文本替换。
        Assert.Equal("hi x", applied.Root!.Element("ThingDef")!.Element("description")!.Value);
    }

    private sealed class FakeProvider(params TypeMetadata[] types) : ITypeMetadataProvider
    {
        private readonly Dictionary<string, TypeMetadata> byName =
            types.ToDictionary(t => t.ShortName, t => t, StringComparer.OrdinalIgnoreCase);

        public TypeMetadata? Find(string typeName) =>
            byName.TryGetValue(typeName, out var type) ? type : null;
    }
}
