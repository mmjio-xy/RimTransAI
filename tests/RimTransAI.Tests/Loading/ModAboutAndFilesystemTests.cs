using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class ModAboutTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rtai-about-" + Guid.NewGuid().ToString("N"));

    public ModAboutTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Read_ParsesPackageIdAuthorsDependenciesAndVersions()
    {
        var about = WriteMod("About", """
            <ModMetaData>
              <packageId>Ludeon.RimWorld.Core</packageId>
              <name>Core</name>
              <author>Ludeon</author>
              <supportedVersions><li>1.7</li></supportedVersions>
              <modDependencies><li><packageId>brrainz.harmony</packageId></li></modDependencies>
            </ModMetaData>
            """);
        Assert.Equal("Ludeon.RimWorld.Core", about.PackageId);
        Assert.Equal(new[] { "Ludeon" }, about.Authors);
        Assert.Equal(new[] { "brrainz.harmony" }, about.Dependencies);
        Assert.Equal(new[] { "1.7" }, about.SupportedVersions);
    }

    [Fact]
    public void Read_FallsBackToNameWhenPackageIdMissing()
    {
        var about = WriteMod("NoId", "<ModMetaData><name>NoId</name></ModMetaData>");
        Assert.Null(about.PackageId);
        Assert.Equal("NoId", about.DisplayName);
    }

    [Fact]
    public void Builder_IncludesOnlyValidModsAndSortsByPackageId()
    {
        WriteMod("b", "<ModMetaData><packageId>b.mod</packageId></ModMetaData>");
        WriteMod("a", "<ModMetaData><packageId>a.mod</packageId></ModMetaData>");
        Directory.CreateDirectory(Path.Combine(_root, "notamod"));
        var mods = ModCatalogBuilder.Build(new[] { Path.Combine(_root, "b"), Path.Combine(_root, "a"), Path.Combine(_root, "notamod") });
        Assert.Equal(new[] { "a.mod", "b.mod" }, mods.Select(m => m.PackageId));
    }

    [Fact]
    public void Builder_VersionGateSkipsMismatchedSupportedVersions()
    {
        WriteMod("v", "<ModMetaData><packageId>v.mod</packageId><supportedVersions><li>1.6</li></supportedVersions></ModMetaData>");
        Assert.Empty(ModCatalogBuilder.Build(new[] { Path.Combine(_root, "v") }, "1.7"));
    }

    private ModAbout WriteMod(string dir, string xml)
    {
        var aboutDir = Path.Combine(_root, dir, "About");
        Directory.CreateDirectory(aboutDir);
        File.WriteAllText(Path.Combine(aboutDir, "About.xml"), xml);
        return ModAbout.Read(Path.Combine(aboutDir, "About.xml"));
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }
}

public sealed class ResourceFileSystemTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rtai-fs-" + Guid.NewGuid().ToString("N"));

    public ResourceFileSystemTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Zip_EnumeratesAndOpensXml_AndCollectorSkipsHiddenFiles()
    {
        var zipPath = Path.Combine(_root, "pack.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddEntry(zip, "Defs/a.xml", "<Defs><ThingDef/></Defs>");
            AddEntry(zip, "Languages/ChineseSimplified/Keyed/Things.xml", "<LanguageData><A>甲</A></LanguageData>");
            AddEntry(zip, "._hidden.xml", "<Defs/>");
        }
        using var fs = new ZipFileSystem(zipPath);
        Assert.Equal(3, fs.EnumerateFiles().Count());
        var collected = new XmlCollector().CollectFromFileSystem(fs, "m", "1.7");
        Assert.Equal(2, collected.Count);
        Assert.Contains(collected, c => c.Source.RelativePath == "1.7/Defs/a.xml");
    }

    [Fact]
    public void Tar_EnumeratesAndOpensXml()
    {
        var tarPath = Path.Combine(_root, "pack.tar");
        using (var stream = File.Create(tarPath))
        using (var writer = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: false))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "t/Defs/a.xml")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes("<Defs><ThingDef/></Defs>"))
            });
        }
        using var fs = new TarFileSystem(tarPath);
        Assert.Equal(new[] { "t/Defs/a.xml" }, fs.EnumerateFiles());
        Assert.Equal("Defs", XDocument.Load(fs.Open("t/Defs/a.xml")).Root!.Name.LocalName);
    }

    [Fact]
    public void Composite_LaterMountWinsOnDuplicatePath()
    {
        var first = ZipAt("first.zip", "<A/>");
        var second = ZipAt("second.zip", "<B/>");
        using var fs = new CompositeFileSystem(new[]
        {
            ("mod", (IResourceFileSystem)new ZipFileSystem(first)),
            ("mod", new ZipFileSystem(second))
        });
        Assert.Equal(new[] { "mod/x.xml" }, fs.EnumerateFiles());
        Assert.Equal("B", XDocument.Load(fs.Open("mod/x.xml")).Root!.Name.LocalName);
    }

    [Fact]
    public void DiskFileSystem_RelativeKeysUseForwardSlashes()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Defs"));
        File.WriteAllText(Path.Combine(_root, "Defs", "a.xml"), "<Defs/>");
        using var fs = new DiskFileSystem(_root);
        Assert.Contains("Defs/a.xml", fs.EnumerateFiles());
        Assert.Equal("Defs", XDocument.Load(fs.Open("Defs/a.xml")).Root!.Name.LocalName);
    }

    private string ZipAt(string name, string xml)
    {
        var path = Path.Combine(_root, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        AddEntry(zip, "x.xml", xml);
        return path;
    }

    private static void AddEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name);
        using var stream = entry.Open();
        stream.Write(Encoding.UTF8.GetBytes(content));
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }
}
