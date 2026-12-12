using RimTransAI.Loading;
using RimTransAI.Services;
using Xunit;

namespace RimTransAI.Tests.Services;

public sealed class StaticScanServiceTests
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
