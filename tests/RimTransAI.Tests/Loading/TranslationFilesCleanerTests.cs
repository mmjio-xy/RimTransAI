using System.Xml.Linq;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class TranslationFilesCleanerTests
{
    private static ITypeMetadataProvider Metadata() => new FakeProvider(
        new TypeMetadata("ThingDef", false, new[]
        {
            new TypeFieldMetadata { Name = "label", Kind = FieldKind.String },
            new TypeFieldMetadata { Name = "description", Kind = FieldKind.String },
            new TypeFieldMetadata { Name = "stuffProps", Kind = FieldKind.CustomType, ElementTypeName = "StuffProperties" },
        }),
        new TypeMetadata("StuffProperties", false, new[]
        {
            new TypeFieldMetadata { Name = "stuffAdjective", Kind = FieldKind.String },
        }),
        new TypeMetadata("HediffDef", false, new[]
        {
            new TypeFieldMetadata { Name = "label", Kind = FieldKind.String },
            new TypeFieldMetadata { Name = "stages", Kind = FieldKind.CustomTypeCollection, ElementTypeName = "HediffStage" },
        }),
        new TypeMetadata("HediffStage", false, new[]
        {
            new TypeFieldMetadata { Name = "label", Kind = FieldKind.String, HasTranslationHandle = true, MustTranslate = true },
        }));

    private static XDocument Defs(string xml) => XDocument.Parse(xml);

    [Fact]
    public void Prerequisites_AllowOnlyWhenAllThreePass()
    {
        Assert.True(TranslationFilesCleaner.CheckPrerequisites(true, false, false).Allowed);
        Assert.Contains("禁用 Mod", TranslationFilesCleaner.CheckPrerequisites(false, false, false).Message);
        Assert.Contains("解包", TranslationFilesCleaner.CheckPrerequisites(true, true, false).Message);
        Assert.Contains("解析错误", TranslationFilesCleaner.CheckPrerequisites(true, false, true, "x.xml").Message);
    }

    [Fact]
    public void CleanDefInjected_PreservesOnlyExistingFields()
    {
        var defs = Defs("<Defs><ThingDef><defName>Bed</defName><label>bed</label></ThingDef></Defs>");
        var files = TranslationFilesCleaner.CleanDefInjected(defs,
        [
            ("ThingDef.Bed.label", "床"),
            ("ThingDef.Gone.label", "不存在"),
        ], Metadata());

        var file = Assert.Single(files);
        Assert.Equal(Path.Combine("DefInjected", "ThingDef", "ThingDef.xml"), file.RelativePath);
        Assert.Contains("<!-- EN: bed -->", file.Content);
        Assert.Contains("<Bed.label>床</Bed.label>", file.Content);
        Assert.Contains("<!-- UNUSED -->", file.Content);
        Assert.Contains("<Gone.label>不存在</Gone.label>", file.Content);
    }

    [Fact]
    public void CleanDefInjected_UsesHandleFormWhenTranslationUsesNumericIndex()
    {
        // 语言包用数字索引，字段模型按句柄给出建议键（stages 列表按 label 生成句柄）。
        var defs = Defs(
            "<Defs><HediffDef><defName>High</defName><stages><li><label>woozy</label></li></stages></HediffDef></Defs>");
        var files = TranslationFilesCleaner.CleanDefInjected(defs,
        [
            ("HediffDef.High.stages.0.label", "头晕"),
        ], Metadata());

        var file = Assert.Single(files);
        Assert.Contains("<High.stages.woozy.label>头晕</High.stages.woozy.label>", file.Content);
        Assert.DoesNotContain("UNUSED", file.Content);
    }

    [Fact]
    public void CleanDefInjected_SkipsMissingOptionalFieldsButKeepsMissingRequiredFields()
    {
        var defs = Defs("<Defs><ThingDef><defName>Bed</defName><label>bed</label><description>desc</description></ThingDef></Defs>");
        var files = TranslationFilesCleaner.CleanDefInjected(defs,
        [
            ("ThingDef.Bed.label", "床"),
        ], Metadata());

        var file = Assert.Single(files);
        Assert.Contains("<Bed.label>床</Bed.label>", file.Content);
        // description 不是 [MayTranslate]（非可选）→ 官方会以空节点保留提示。
        Assert.Contains("<Bed.description></Bed.description>", file.Content);
    }

    [Fact]
    public void CleanDefInjected_NestsCustomTypesAndRecurses()
    {
        var defs = Defs(
            "<Defs><ThingDef><defName>Steel</defName><stuffProps><stuffAdjective>steely</stuffAdjective></stuffProps></ThingDef></Defs>");
        var files = TranslationFilesCleaner.CleanDefInjected(defs,
        [
            ("ThingDef.Steel.stuffProps.stuffAdjective", "钢的"),
        ], Metadata());

        var file = Assert.Single(files);
        Assert.Contains("<Steel.stuffProps.stuffAdjective>钢的</Steel.stuffProps.stuffAdjective>", file.Content);
    }

    [Fact]
    public void CleanDefInjected_SkipsInvalidElementNames()
    {
        var defs = Defs("<Defs><ThingDef><defName>Bed</defName><label>bed</label></ThingDef></Defs>");
        var files = TranslationFilesCleaner.CleanDefInjected(defs,
        [
            ("ThingDef.Bed.label", "床"),
            ("ThingDef.Bed.in valid", "x"),
        ], Metadata());

        var file = Assert.Single(files);
        Assert.DoesNotContain("in valid", file.Content);
    }

    [Fact]
    public void CleanDefInjected_EmptyInputsProduceNoFiles()
    {
        var files = TranslationFilesCleaner.CleanDefInjected(
            Defs("<Defs><ThingDef><defName>Bed</defName><label>bed</label></ThingDef></Defs>"),
            [],
            Metadata());
        Assert.Empty(files);
    }

    [Fact]
    public void CleanKeyed_WritesTranslatedValuesWithEnglishCommentsAndTodo()
    {
        var files = TranslationFilesCleaner.CleanKeyed(
            [("Keyed/Misc.xml", "<LanguageData><KeyA>Hello</KeyA><KeyB>World</KeyB></LanguageData>")],
            new Dictionary<string, string> { ["KeyA"] = "你好" });

        var file = Assert.Single(files);
        Assert.Equal("Keyed/Misc.xml", file.RelativePath);
        Assert.Contains("<!-- EN: Hello -->", file.Content);
        Assert.Contains("<KeyA>你好</KeyA>", file.Content);
        Assert.Contains("<KeyB>TODO</KeyB>", file.Content);
    }

    [Fact]
    public void CleanKeyed_AppendsUnusedKeysToUnusedFile()
    {
        var files = TranslationFilesCleaner.CleanKeyed(
            [("Keyed/Misc.xml", "<LanguageData><KeyA>Hello</KeyA></LanguageData>")],
            new Dictionary<string, string> { ["KeyA"] = "你好", ["ExtraKey"] = "多余" });

        Assert.Equal(2, files.Count);
        var unused = files.Single(f => f.RelativePath == "Keyed/Unused.xml");
        Assert.Contains("<!-- UNUSED -->", unused.Content);
        Assert.Contains("<ExtraKey>多余</ExtraKey>", unused.Content);
    }

    [Fact]
    public void CleanKeyed_InvalidTemplateIsSkipped()
    {
        var files = TranslationFilesCleaner.CleanKeyed(
            [("Keyed/Broken.xml", "<LanguageData><KeyA>Hello</LanguageData>")],
            new Dictionary<string, string> { ["KeyA"] = "你好" });

        // 模板解析失败被跳过，但译文仍作为 UNUSED 保留，避免清理时丢数据。
        var unused = Assert.Single(files);
        Assert.Equal("Keyed/Unused.xml", unused.RelativePath);
        Assert.Contains("<KeyA>你好</KeyA>", unused.Content);
    }

    private sealed class FakeProvider(params TypeMetadata[] types) : ITypeMetadataProvider
    {
        private readonly Dictionary<string, TypeMetadata> byName =
            types.ToDictionary(t => t.ShortName, t => t, StringComparer.OrdinalIgnoreCase);

        public TypeMetadata? Find(string typeName) =>
            byName.TryGetValue(typeName, out var type) ? type : null;
    }
}
