using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using RimTransAI.Models;
using RimTransAI.Services;
using Xunit;

namespace RimTransAI.Tests.Services;

public sealed class TranslationWriteServiceTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Save_WritesKeyedFileAndCreatesPreWriteBackup()
    {
        var modRoot = Path.Combine(_temp.Path, "mod");
        Directory.CreateDirectory(Path.Combine(modRoot, "Languages", "ChineseSimplified"));
        var service = CreateService(enableBackup: true);
        var items = new List<TranslationItem>
        {
            Item("Keyed/Test.xml", "Keyed", "testKey", "hello", "你好")
        };

        var outcome = service.Save(modRoot, "TestMod", "test.mod", "ChineseSimplified", items);

        Assert.False(outcome.Aborted);
        Assert.False(outcome.RolledBack);
        Assert.Equal(1, outcome.GeneratedFiles);
        Assert.Single(outcome.BackupPaths);
        var output = Path.Combine(modRoot, "Languages", "ChineseSimplified", "Keyed", "Test.xml");
        Assert.True(File.Exists(output));
        var doc = XDocument.Load(output);
        Assert.Equal("你好", doc.Root?.Element("testKey")?.Value);
    }

    [Fact]
    public void Save_RollsBackAndKeepsPreExistingFolder_WhenWriteFails()
    {
        var modRoot = Path.Combine(_temp.Path, "mod");
        var languageDir = Path.Combine(modRoot, "Languages", "ChineseSimplified");
        Directory.CreateDirectory(languageDir);
        // 用同名文件占住 Keyed 目录位置，使写入必然失败。
        File.WriteAllText(Path.Combine(languageDir, "Keyed"), "blocked");
        var service = CreateService(enableBackup: false);
        var items = new List<TranslationItem>
        {
            Item("Keyed/Test.xml", "Keyed", "testKey", "hello", "你好")
        };

        var outcome = service.Save(modRoot, "TestMod", "test.mod", "ChineseSimplified", items);

        Assert.False(outcome.Aborted);
        Assert.True(outcome.RolledBack);
        Assert.True(outcome.FailedFiles > 0);
        Assert.True(Directory.Exists(languageDir));
    }

    private TranslationWriteService CreateService(bool enableBackup)
    {
        var config = new ConfigService(filePath: Path.Combine(_temp.Path, "config.json"));
        config.CurrentConfig.EnableAutoBackup = enableBackup;
        var backupDir = Path.Combine(_temp.Path, "backups");
        Directory.CreateDirectory(backupDir);
        config.CurrentConfig.BackupDirectory = backupDir;
        return new TranslationWriteService(
            new FileGeneratorService(),
            new BackupService(config),
            config,
            NullLogger<TranslationWriteService>.Instance);
    }

    private static TranslationItem Item(string filePath, string defType, string key, string original, string translated)
        => new()
        {
            FilePath = filePath,
            DefType = defType,
            Key = key,
            OriginalText = original,
            TranslatedText = translated,
            Status = "已翻译"
        };

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rtai-write-" + Guid.NewGuid().ToString("N"));

        public TempDirectory() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, true);
            }
        }
    }
}
