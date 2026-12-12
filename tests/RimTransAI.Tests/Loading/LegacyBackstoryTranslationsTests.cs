using System.Xml.Linq;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class LegacyBackstoryTranslationsTests
{
    [Fact]
    public void Parse_ReadsKnownFieldsAndSkipsUnknownAndEmpty()
    {
        var document = XDocument.Parse("""
            <Backstories>
              <Backstory>
                <defName>SewerKid57</defName>
                <title>下水道孩子</title>
                <titleFemale>下水道女孩</titleFemale>
                <description>描述</description>
                <unknown>忽略</unknown>
              </Backstory>
              <Backstory>
                <defName>Empty</defName>
                <title> </title>
              </Backstory>
            </Backstories>
            """);

        var parsed = LegacyBackstoryTranslations.Parse(document);

        Assert.Single(parsed);
        Assert.Equal("下水道孩子", parsed["SewerKid57"]["title"]);
        Assert.Equal("下水道女孩", parsed["SewerKid57"]["titleFemale"]);
        Assert.False(parsed["SewerKid57"].ContainsKey("unknown"));
    }

    [Fact]
    public void CleanBackstories_RewritesToDefInjected_AndKeepsUnknownDefsAsUnused()
    {
        var merged = XDocument.Parse("""
            <Defs>
              <BackstoryDef>
                <defName>SewerKid57</defName>
                <title>EN title</title>
                <description>EN desc</description>
              </BackstoryDef>
            </Defs>
            """);
        var legacy = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal)
        {
            ["SewerKid57"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["title"] = "下水道孩子",
                ["description"] = "描述",
            },
            ["Ghost"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["title"] = "幽灵" },
        };

        var files = TranslationFilesCleaner.CleanBackstories(merged, legacy);

        var file = Assert.Single(files);
        Assert.Equal("DefInjected/BackstoryDef/BackstoryDef.xml", file.RelativePath);
        Assert.Contains("<SewerKid57.title>下水道孩子</SewerKid57.title>", file.Content);
        Assert.Contains("<!-- UNUSED -->", file.Content);
        Assert.Contains("<Ghost.title>幽灵</Ghost.title>", file.Content);
        Assert.Contains("<!-- EN: EN desc -->", file.Content);
    }
}
