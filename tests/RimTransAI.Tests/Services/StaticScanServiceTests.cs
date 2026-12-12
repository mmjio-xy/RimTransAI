using RimTransAI.Loading;
using RimTransAI.Models;
using RimTransAI.Services;
using Xunit;

namespace RimTransAI.Tests.Services;

public sealed class StaticScanServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rtai-static-scan-" + Guid.NewGuid().ToString("N"));

    public StaticScanServiceTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Scan_ProducesTranslationItemsForDefsAndKeyed()
    {
        WriteFile("Version.txt", "1.7.4990 rev1069\n");
        WriteFile("Data/Core/About/About.xml", "<ModMetaData><packageId>Ludeon.RimWorld</packageId></ModMetaData>");
        WriteFile("Data/Core/Defs/Things.xml", """
            <Defs>
              <ThingDef><defName>A</defName><label>alpha</label></ThingDef>
            </Defs>
            """);
        WriteFile("Data/Core/Languages/English/Keyed/Misc.xml", "<LanguageData><Tip>line</Tip></LanguageData>");
        WriteFile("ModsConfig.xml", "<ModsConfigData><activeMods><li>Ludeon.RimWorld</li></activeMods></ModsConfigData>");

        var service = new StaticScanService();
        var result = service.Scan(new StaticLoadOptions(_root));

        var defItem = result.Items.Single(i => i.Key == "ThingDef.A.label");
        Assert.Equal("alpha", defItem.OriginalText);
        Assert.Equal("ThingDef", defItem.DefType);
        Assert.Equal(StaticScanItemMapper.DefInjectedAstReason, defItem.ExtractionReasonCode);

        var keyedItem = result.Items.Single(i => i.Key == "Tip");
        Assert.Equal("Keyed", keyedItem.DefType);
        Assert.Equal(StaticScanItemMapper.KeyedReason, keyedItem.ExtractionReasonCode);
        Assert.Equal("1.7.4990 rev1069", result.GameVersion);
    }

    [Fact]
    public void Scan_ThrowsWhenNoOptionsProvided()
    {
        var service = new StaticScanService();
        Assert.Throws<ArgumentException>(() => service.Scan());
    }

    [Fact]
    public void FilterItemsToTargetMod_KeepsOnlyTargetPackageItems()
    {
        var result = new StaticScanResult(
            [
                Item("ThingDef.A.label", "Ludeon.RimWorld/Data/Core/Defs/Things.xml"),
                Item("ThingDef.B.label", "Phonicmas.RimDark.FrameworkCore/1.7/Defs/Things.xml"),
                Item("Tip", "Ludeon.RimWorld/Languages/English/Keyed/Misc.xml"),
                Item("BEWH.Key", "Phonicmas.RimDark.FrameworkCore/Languages/ChineseSimplified/Keyed/FromCode.xml"),
            ],
            [],
            "1.7.4990 rev1069",
            3);

        var filtered = StaticScanService.FilterItemsToTargetMod(result, "phonicmas.rimdark.frameworkcore");

        Assert.Equal(2, filtered.Items.Count);
        Assert.All(filtered.Items, item => Assert.StartsWith("Phonicmas.RimDark.FrameworkCore/", item.ExtractionSourceContext));
        Assert.Contains(filtered.Items, item => item.Key == "ThingDef.B.label");
        Assert.Contains(filtered.Items, item => item.Key == "BEWH.Key");
    }

    private static TranslationItem Item(string key, string context) => new()
    {
        Key = key,
        OriginalText = key,
        ExtractionSourceContext = context,
    };

    private void WriteFile(string relative, string content)
    {
        var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }
}
