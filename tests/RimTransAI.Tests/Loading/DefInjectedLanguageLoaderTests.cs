using System;
using System.IO;
using System.Linq;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class DefInjectedLanguageLoaderTests
{
    [Fact]
    public void LoadsTypedKeysAndTKey()
    {
        using var temp = new TempDirectory();
        WriteXml(Path.Combine(temp.Path, "DefInjected", "BackstoryDef", "sample.xml"),
            "<LanguageData><Architect28.description>建筑师</Architect28.description></LanguageData>");
        WriteXml(Path.Combine(temp.Path, "DefInjected", "TKeyRoot.xml"),
            "<LanguageData><FactionName>派系名</FactionName></LanguageData>");

        var set = DefInjectedLanguageLoader.Load([temp.Path], "TestLang");

        Assert.Contains(set.Entries, e => e.Key == "BackstoryDef.Architect28.description" && e.DefType == "BackstoryDef" && !e.IsTKey);
        Assert.Contains(set.Entries, e => e.Key == "FactionName" && e.IsTKey);
    }

    [Fact]
    public void LaterDirectoryOverridesEarlier()
    {
        using var temp = new TempDirectory();
        var core = Path.Combine(temp.Path, "core");
        var mod = Path.Combine(temp.Path, "mod");
        WriteXml(Path.Combine(core, "DefInjected", "ThingDef", "a.xml"),
            "<LanguageData><Gun.label>枪</Gun.label></LanguageData>");
        WriteXml(Path.Combine(mod, "DefInjected", "ThingDef", "b.xml"),
            "<LanguageData><Gun.label>步枪</Gun.label></LanguageData>");

        var set = DefInjectedLanguageLoader.Load([core, mod], "TestLang");

        Assert.Equal("步枪", set.ByKey["ThingDef.Gun.label"].Text);
        Assert.Contains(set.Diagnostics, d => d.Contains("键冲突"));
    }

    [Fact]
    public void MissingDefInjectedIsDiagnosed()
    {
        using var temp = new TempDirectory();
        var set = DefInjectedLanguageLoader.Load([temp.Path], "TestLang");
        Assert.Empty(set.Entries);
        Assert.Contains(set.Diagnostics, d => d.Contains("缺少 DefInjected"));
    }

    [Fact]
    public void EmptyTranslationsAreSkipped()
    {
        using var temp = new TempDirectory();
        WriteXml(Path.Combine(temp.Path, "DefInjected", "ThingDef", "a.xml"),
            "<LanguageData><Gun.label>  </Gun.label><Gun.description>枪的描述</Gun.description></LanguageData>");

        var set = DefInjectedLanguageLoader.Load([temp.Path], "TestLang");

        Assert.Single(set.Entries);
        Assert.Equal("ThingDef.Gun.description", set.Entries[0].Key);
    }

    private static void WriteXml(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rtai-dinj-" + Guid.NewGuid().ToString("N"));
        public TempDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
