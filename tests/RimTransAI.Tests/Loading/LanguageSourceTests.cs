using System.Formats.Tar;
using System.Text;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class LanguageSourceDiscoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rtai-langsrc-" + Guid.NewGuid().ToString("N"));

    public LanguageSourceDiscoveryTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void DiscoverSources_TarShadowsSameLayerDirectory()
    {
        WriteFile("Mod/Languages/ChineseSimplified/Keyed/FromDir.xml", "<LanguageData />");
        WriteTar("Mod/Languages/ChineseSimplified.tar", ("Keyed/FromTar.xml", "<LanguageData />"));

        var sources = LanguageResolver.DiscoverSources(Path.Combine(_root, "Mod"), ".", "ChineseSimplified", "test.mod");

        var source = Assert.Single(sources);
        Assert.True(source.FromArchive);
        Assert.Equal(new[] { "Keyed/FromTar.xml" }, source.FileSystem.EnumerateFiles());
    }

    [Fact]
    public void DiscoverSources_BadTarIsIsolatedAndDoesNotFallBackToDirectory()
    {
        WriteFile("Mod/Languages/ChineseSimplified/Keyed/FromDir.xml", "<LanguageData />");
        WriteFile("Mod/Languages/ChineseSimplified.tar", "not a tar");

        var diagnostics = new List<string>();
        var sources = LanguageResolver.DiscoverSources(Path.Combine(_root, "Mod"), ".", "ChineseSimplified", "test.mod", diagnostics);

        Assert.Empty(sources);
        Assert.Contains(diagnostics, d => d.Contains("语言包损坏", StringComparison.Ordinal));
    }

    [Fact]
    public void DiscoverSources_DoesNotMatchArbitraryPrefixOrZip()
    {
        WriteFile("Mod/Languages/ChineseSimplifiedExtra/Keyed/A.xml", "<LanguageData />");
        WriteFile("Mod/Languages/ChineseSimplified.zip", "not a zip");

        Assert.Empty(LanguageResolver.DiscoverSources(Path.Combine(_root, "Mod"), ".", "ChineseSimplified"));
    }

    [Fact]
    public void DiscoverSources_MatchesOfficialDisplayNameSuffix()
    {
        WriteTar("Mod/Languages/ChineseSimplified (简体中文).tar", ("Keyed/A.xml", "<LanguageData />"));

        var source = Assert.Single(LanguageResolver.DiscoverSources(Path.Combine(_root, "Mod"), ".", "ChineseSimplified"));

        Assert.Equal("ChineseSimplified (简体中文)", source.ActualName);
        Assert.True(source.FromArchive);
    }

    [Fact]
    public void CompositeMountDirectory_IsNotFile_ContinuesLowerMount()
    {
        WriteFile("low/Mod/Sub", "lower");
        using var low = new DiskFileSystem(Path.Combine(_root, "low"));
        WriteTar("layer.tar", ("Other/x.xml", "upper"));
        using var top = new TarFileSystem(Path.Combine(_root, "layer.tar"));

        using var composite = new CompositeFileSystem(new[] { ("Mod/Sub", (IResourceFileSystem)top), ("", low) });

        using var stream = composite.Open("Mod/Sub");
        using var reader = new StreamReader(stream);
        Assert.Equal("lower", reader.ReadToEnd());
    }

    [Fact]
    public void TarReader_RejectsDuplicateEntry()
    {
        WriteTar("dup.tar", ("Keyed/A.xml", "1"), ("Keyed/A.xml", "2"));
        Assert.Throws<InvalidDataException>(() => new TarFileSystem(Path.Combine(_root, "dup.tar")));
    }

    [Fact]
    public void TarReader_EnforcesEntryBudget()
    {
        WriteTar("many.tar", ("A.xml", "1"), ("B.xml", "2"));
        Assert.Throws<InvalidDataException>(() =>
            new TarFileSystem(Path.Combine(_root, "many.tar"), new ArchiveBudget(MaxEntries: 1)));
    }

    private void WriteFile(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private void WriteTar(string relative, params (string Name, string Content)[] entries)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        using var writer = new TarWriter(stream);
        foreach (var (name, content) in entries)
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            var entry = new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(bytes) };
            writer.WriteEntry(entry);
        }
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }
}
