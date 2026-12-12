using System;
using System.IO;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class KeyedLanguageLoaderTests
{
    [Fact]
    public void BuildsPathKeyAndOverridesAcrossDirectories()
    {
        using var temp = new TempDirectory();
        var core = Path.Combine(temp.Path, "core");
        var mod = Path.Combine(temp.Path, "mod");
        WriteXml(Path.Combine(core, "Keyed", "Misc", "Names.xml"),
            "<LanguageData><FactionName>派系</FactionName></LanguageData>");
        WriteXml(Path.Combine(mod, "Keyed", "Misc", "Names.xml"),
            "<LanguageData><FactionName>势力</FactionName></LanguageData>");

        var set = KeyedLanguageLoader.Load([core, mod], "TestLang");

        Assert.Equal("势力", set.ByKey["Misc.Names.FactionName"].Text);
        Assert.Contains(set.Diagnostics, d => d.Contains("键冲突"));
    }

    [Fact]
    public void MissingKeyedIsDiagnosed()
    {
        using var temp = new TempDirectory();
        var set = KeyedLanguageLoader.Load([temp.Path], "TestLang");
        Assert.Empty(set.Entries);
        Assert.Contains(set.Diagnostics, d => d.Contains("缺少 Keyed"));
    }

    private static void WriteXml(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rtai-keyed-" + Guid.NewGuid().ToString("N"));
        public TempDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
    }
}
