using System.Formats.Tar;
using System.Text;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class StaticLoaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rtai-loader-" + Guid.NewGuid().ToString("N"));

    public StaticLoaderTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Load_ReadsVersionConfigAndExtractsDefInjectedKeys()
    {
        File.WriteAllText(Path.Combine(_root, "Version.txt"), "1.7.4990 rev1069\n");
        WriteFile("Data/Core/About/About.xml",
            "<ModMetaData><packageId>Ludeon.RimWorld</packageId></ModMetaData>");
        WriteFile("Data/Core/Defs/Things.xml", """
            <Defs>
              <ThingDef>
                <defName>Med</defName>
                <label>medicine</label>
                <stages>
                  <li><label>early</label></li>
                  <li><label>late</label></li>
                </stages>
              </ThingDef>
            </Defs>
            """);
        WriteFile("ModsConfig.xml", "<ModsConfigData><activeMods><li>Ludeon.RimWorld</li></activeMods></ModsConfigData>");

        var result = StaticLoader.Load(new StaticLoadOptions(_root));
        Assert.Equal("1.7.4990 rev1069", result.GameVersion);
        Assert.Single(result.Folders);
        Assert.Contains(result.Candidates, c => c.Key == "ThingDef.Med.label" && c.Text == "medicine");
        Assert.Contains(result.Candidates, c => c.Key == "ThingDef.Med.stages.li.0.label" && c.Text == "early");
        Assert.Contains(result.Candidates, c => c.Key == "ThingDef.Med.stages.li.1.label" && c.Text == "late");
    }

    [Fact]
    public void Load_UsesLoadFoldersVersionListAndSkipsMissingFolders()
    {
        File.WriteAllText(Path.Combine(_root, "Version.txt"), "1.7.4990 rev1069\n");
        WriteFile("Mods/m1/About/About.xml", "<ModMetaData><packageId>test.mod</packageId></ModMetaData>");
        WriteFile("Mods/m1/LoadFolders.xml", "<loadFolders><v1.7><li>1.7</li><li>missing</li></v1.7></loadFolders>");
        WriteFile("Mods/m1/1.7/Defs/A.xml",
            "<Defs><ThingDef><defName>A</defName><label>alpha</label></ThingDef></Defs>");
        WriteFile("Mods/m1/1.6/Defs/B.xml",
            "<Defs><ThingDef><defName>B</defName><label>beta</label></ThingDef></Defs>");
        WriteFile("ModsConfig.xml", "<ModsConfigData><activeMods><li>test.mod</li></activeMods></ModsConfigData>");

        var result = StaticLoader.Load(new StaticLoadOptions(_root));
        Assert.Equal(new[] { "1.7" }, result.Folders.Select(f => f.RelativePath));
        Assert.Contains(result.Candidates, c => c.Key == "ThingDef.A.label" && c.Source.RelativePath == "1.7/Defs/A.xml");
        Assert.DoesNotContain(result.Candidates, c => c.Text == "beta");
        Assert.Contains(result.Diagnostics, d => d.Contains("missing"));
    }

    [Fact]
    public void Load_TreatsSlashAsModRootInsteadOfDriveRoot()
    {
        File.WriteAllText(Path.Combine(_root, "Version.txt"), "1.7.4990 rev1069\n");
        WriteFile("Mods/m1/About/About.xml", "<ModMetaData><packageId>test.mod</packageId></ModMetaData>");
        WriteFile("Mods/m1/LoadFolders.xml", "<loadFolders><v1.7><li>/</li><li>1.7</li></v1.7></loadFolders>");
        WriteFile("Mods/m1/Defs/A.xml",
            "<Defs><ThingDef><defName>A</defName><label>alpha</label></ThingDef></Defs>");
        WriteFile("Mods/m1/1.7/Defs/B.xml",
            "<Defs><ThingDef><defName>B</defName><label>beta</label></ThingDef></Defs>");
        WriteFile("ModsConfig.xml", "<ModsConfigData><activeMods><li>test.mod</li></activeMods></ModsConfigData>");

        var result = StaticLoader.Load(new StaticLoadOptions(_root));

        // §3.1：LoadFolders 选中列表逆序后加载（最后声明的层先读取，根在末尾兜底）。
        Assert.Equal(new[] { "1.7", "." }, result.Folders.Select(f => f.RelativePath));
        Assert.Contains(result.Candidates, c => c.Key == "ThingDef.A.label" && c.Source.RelativePath == "Defs/A.xml");
        Assert.Contains(result.Candidates, c => c.Key == "ThingDef.B.label" && c.Source.RelativePath == "1.7/Defs/B.xml");
    }

    [Fact]
    public void Load_LaterModOverwritesConflictingTextAndRecordsDiagnostic()
    {
        File.WriteAllText(Path.Combine(_root, "Version.txt"), "1.7.0\n");
        WriteFile("Mods/a/About/About.xml", "<ModMetaData><packageId>a.mod</packageId></ModMetaData>");
        WriteFile("Mods/b/About/About.xml", "<ModMetaData><packageId>b.mod</packageId></ModMetaData>");
        WriteFile("Mods/a/Defs/X.xml", "<Defs><ThingDef><defName>T</defName><label>first</label></ThingDef></Defs>");
        WriteFile("Mods/b/Defs/X.xml", "<Defs><ThingDef><defName>T</defName><label>second</label></ThingDef></Defs>");
        WriteFile("ModsConfig.xml", "<ModsConfigData><activeMods><li>a.mod</li><li>b.mod</li></activeMods></ModsConfigData>");

        var result = StaticLoader.Load(new StaticLoadOptions(_root));
        var item = Assert.Single(result.Candidates, c => c.Key == "ThingDef.T.label");
        Assert.Equal("second", item.Text);
        Assert.Contains(result.Diagnostics, d => d.Contains("键冲突"));
    }

    [Fact]
    public void LoadLanguages_ReadsKeyedAndDefInjectedFromLanguageDirectory()
    {
        File.WriteAllText(Path.Combine(_root, "Version.txt"), "1.7.4990 rev1069\n");
        WriteFile("Data/Core/About/About.xml",
            "<ModMetaData><packageId>Ludeon.RimWorld</packageId></ModMetaData>");
        WriteFile("Data/Core/Languages/TestLang/Keyed/Misc/Names.xml",
            "<LanguageData><FactionName>派系</FactionName></LanguageData>");
        WriteFile("Data/Core/Languages/TestLang/DefInjected/ThingDef/Med.xml",
            "<LanguageData><Med><label>药</label></Med></LanguageData>");
        File.WriteAllText(Path.Combine(_root, "ModsConfig.xml"),
            "<ModsConfigData><activeMods><li>Ludeon.RimWorld</li></activeMods></ModsConfigData>");

        var result = StaticLoader.LoadLanguages(new StaticLoadOptions(_root), "TestLang");

        Assert.Equal("派系", result.Keyed.ByKey["FactionName"].Text);
        Assert.Equal("药", result.DefInjected.ByKey["ThingDef.Med.label"].Text);
    }

    [Fact]
    public void LoadLanguages_ReadsLanguageTarPackage()
    {
        WriteFile("Data/Core/About/About.xml",
            "<ModMetaData><packageId>Ludeon.RimWorld</packageId></ModMetaData>");
        WriteTar("Data/Core/Languages/TestLang.tar",
            ("DefInjected/ThingDef/Med.xml", "<LanguageData><Med><label>药</label></Med></LanguageData>"),
            ("Keyed/Misc/Names.xml", "<LanguageData><FactionName>派系</FactionName></LanguageData>"));
        File.WriteAllText(Path.Combine(_root, "ModsConfig.xml"),
            "<ModsConfigData><activeMods><li>Ludeon.RimWorld</li></activeMods></ModsConfigData>");

        var result = StaticLoader.LoadLanguages(new StaticLoadOptions(_root), "TestLang");

        Assert.Equal("药", result.DefInjected.ByKey["ThingDef.Med.label"].Text);
        Assert.Equal("派系", result.Keyed.ByKey["FactionName"].Text);
    }

    [Fact]
    public void Load_WithOnlyObsoleteLoadFoldersVersion_SelectedByStringDescending()
    {
        File.WriteAllText(Path.Combine(_root, "Version.txt"), "1.7.4990 rev1069\n");
        WriteFile("Mods/old/About/About.xml", "<ModMetaData><packageId>old.mod</packageId></ModMetaData>");
        WriteFile("Mods/old/LoadFolders.xml", "<loadFolders><v1.6><li>1.6</li></v1.6></loadFolders>");
        WriteFile("Mods/old/1.6/Defs/A.xml",
            "<Defs><ThingDef><defName>A</defName><label>alpha</label></ThingDef></Defs>");
        File.WriteAllText(Path.Combine(_root, "ModsConfig.xml"),
            "<ModsConfigData><activeMods><li>old.mod</li></activeMods></ModsConfigData>");

        var result = StaticLoader.Load(new StaticLoadOptions(_root));

        // §3.1：兼容键按字符串降序取首组（1.6 为唯一 ≤ 当前版本的键，故选中 1.6 组）。
        Assert.Equal(new[] { "1.6" }, result.Folders.Select(f => f.RelativePath));
        Assert.Contains(result.Candidates, c => c.Key == "ThingDef.A.label");
        Assert.Contains(result.Diagnostics, d => d.Contains("v1.6"));
    }

    [Fact]
    public void Load_SelectsSingleGroupByStringDescending()
    {
        File.WriteAllText(Path.Combine(_root, "Version.txt"), "1.7.4990 rev1069\n");
        WriteFile("Mods/m/About/About.xml", "<ModMetaData><packageId>m.mod</packageId></ModMetaData>");
        WriteFile("Mods/m/LoadFolders.xml",
            "<loadFolders><v1.7><li>1.7a</li></v1.7><v1.7.1><li>1.7b</li></v1.7.1></loadFolders>");
        WriteFile("Mods/m/1.7a/Defs/A.xml",
            "<Defs><ThingDef><defName>A</defName><label>alpha</label></ThingDef></Defs>");
        WriteFile("Mods/m/1.7b/Defs/B.xml",
            "<Defs><ThingDef><defName>B</defName><label>beta</label></ThingDef></Defs>");
        File.WriteAllText(Path.Combine(_root, "ModsConfig.xml"),
            "<ModsConfigData><activeMods><li>m.mod</li></activeMods></ModsConfigData>");

        var result = StaticLoader.Load(new StaticLoadOptions(_root));

        // §3.1：兼容键按字符串降序取首组（"v1.7.1" 先于 "v1.7"），不再合并多组。
        Assert.Equal(new[] { "1.7b" }, result.Folders.Select(f => f.RelativePath));
        Assert.DoesNotContain(result.Candidates, c => c.Key == "ThingDef.A.label");
        Assert.Contains(result.Candidates, c => c.Key == "ThingDef.B.label");
    }

    [Fact]
    public void Load_MergesParentNameInheritanceBeforeExtraction()
    {
        File.WriteAllText(Path.Combine(_root, "Version.txt"), "1.7.4990 rev1069\n");
        WriteFile("Data/Core/About/About.xml",
            "<ModMetaData><packageId>Ludeon.RimWorld</packageId></ModMetaData>");
        WriteFile("Data/Core/Defs/Things.xml", """
            <Defs>
              <ThingDef Name="BaseThing">
                <label>base</label>
                <description>base desc</description>
              </ThingDef>
              <ThingDef ParentName="BaseThing">
                <defName>ChildThing</defName>
                <label>child</label>
              </ThingDef>
            </Defs>
            """);
        File.WriteAllText(Path.Combine(_root, "ModsConfig.xml"),
            "<ModsConfigData><activeMods><li>Ludeon.RimWorld</li></activeMods></ModsConfigData>");

        var result = StaticLoader.Load(new StaticLoadOptions(_root));

        Assert.Contains(result.Candidates, c => c.Key == "ThingDef.ChildThing.label" && c.Text == "child");
        Assert.Contains(result.Candidates, c => c.Key == "ThingDef.ChildThing.description" && c.Text == "base desc");
        Assert.DoesNotContain(result.Candidates, c => c.Key.StartsWith("ThingDef.BaseThing", StringComparison.Ordinal));
    }

    [Fact]
    public void Load_CollectsKeyedFromSourceLanguage()
    {
        File.WriteAllText(Path.Combine(_root, "Version.txt"), "1.7.4990 rev1069\n");
        WriteFile("Data/Core/About/About.xml",
            "<ModMetaData><packageId>Ludeon.RimWorld</packageId></ModMetaData>");
        WriteFile("Data/Core/Defs/Things.xml", """
            <Defs>
              <ThingDef><defName>A</defName><label>a</label></ThingDef>
            </Defs>
            """);
        WriteFile("Data/Core/Languages/English/Keyed/Misc.xml",
            "<LanguageData><FactionName>Faction</FactionName><Tip>line1\\nline2</Tip></LanguageData>");
        File.WriteAllText(Path.Combine(_root, "ModsConfig.xml"),
            "<ModsConfigData><activeMods><li>Ludeon.RimWorld</li></activeMods></ModsConfigData>");

        var result = StaticLoader.Load(new StaticLoadOptions(_root));

        Assert.Contains(result.Keyed, k => k.Key == "FactionName" && k.Text == "Faction");
        Assert.Contains(result.Keyed, k => k.Key == "Tip" && k.Text == "line1\nline2");
    }

    [Fact]
    public void Load_AppliesPatchesBeforeInheritance()
    {
        File.WriteAllText(Path.Combine(_root, "Version.txt"), "1.7.4990 rev1069\n");
        WriteFile("Data/Core/About/About.xml",
            "<ModMetaData><packageId>Ludeon.RimWorld</packageId></ModMetaData>");
        WriteFile("Data/Core/Defs/Things.xml", """
            <Defs>
              <ThingDef Name="Base" Abstract="True"><label>base label</label></ThingDef>
              <ThingDef Name="Child" ParentName="Base"><defName>Child</defName><description>child</description></ThingDef>
            </Defs>
            """);
        WriteFile("Data/Core/Patches/Fix.xml", """
            <Patch>
              <Operation Class="PatchOperationReplace">
                <xpath>Defs/ThingDef[defName="Child"]/description</xpath>
                <value><description>patched</description></value>
              </Operation>
            </Patch>
            """);
        File.WriteAllText(Path.Combine(_root, "ModsConfig.xml"),
            "<ModsConfigData><activeMods><li>Ludeon.RimWorld</li></activeMods></ModsConfigData>");

        var result = StaticLoader.Load(new StaticLoadOptions(_root));

        Assert.Contains(result.Candidates, c => c.Key == "ThingDef.Child.description" && c.Text == "patched");
    }

    [Fact]
    public void Load_UnknownPatchOperationMarksTouchedDefs_WithPatchMayAdd()
    {
        File.WriteAllText(Path.Combine(_root, "Version.txt"), "1.7.4990 rev1069\n");
        WriteFile("Mods/p/About/About.xml", "<ModMetaData><packageId>p.mod</packageId></ModMetaData>");
        WriteFile("Mods/p/Defs/Things.xml",
            "<Defs><ThingDef><defName>T</defName><label>orig</label></ThingDef></Defs>");
        WriteFile("Mods/p/Patches/Unknown.xml", """
            <Patch>
              <Operation Class="MyMod.PatchOperationCustom">
                <xpath>Defs/ThingDef[defName="T"]</xpath>
              </Operation>
            </Patch>
            """);
        File.WriteAllText(Path.Combine(_root, "ModsConfig.xml"),
            "<ModsConfigData><activeMods><li>p.mod</li></activeMods></ModsConfigData>");

        var result = StaticLoader.Load(new StaticLoadOptions(_root));

        var candidate = Assert.Single(result.Candidates, c => c.Key == "ThingDef.T.label");
        Assert.Contains(candidate.Marks, m => m.Kind == OverReportKind.PatchMayAdd);
        Assert.Contains(result.Diagnostics, d => d.Contains("patch_may_add"));
    }

    private void WriteTar(string relative, params (string Name, string Content)[] entries)
    {
        var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        using var writer = new TarWriter(stream);
        foreach (var (name, content) in entries)
        {
            var data = new MemoryStream(Encoding.UTF8.GetBytes(content));
            try
            {
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = data });
            }
            finally { data.Dispose(); }
        }
    }

    private void WriteFile(string relative, string content)
    {
        var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }
}
