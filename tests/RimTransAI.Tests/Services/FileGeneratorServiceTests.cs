using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using RimTransAI.Models;
using RimTransAI.Services;
using Xunit;

namespace RimTransAI.Tests.Services;

/// <summary>
/// B01 安全封口：旧 <see cref="FileGeneratorService"/> 原位写入入口必须一律拒绝且零写入。
/// 隔离生成 + 独立回读的写能力由 B11 以新接口恢复，旧签名只保留编译兼容。
/// </summary>
public class FileGeneratorServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"RimTransAI_Test_{Guid.NewGuid():N}");
    private readonly FileGeneratorService _service = new();

    public FileGeneratorServiceTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    private static TranslationItem CreateTranslatedItem() => new()
    {
        Key = "ThingDef.Gun.label",
        OriginalText = "gun",
        TranslatedText = "枪",
        DefType = "ThingDef",
        FilePath = "1.7/Defs/Weapons/Guns.xml",
    };

    [Fact]
    public void GenerateFilesDetailed_IsDisabled_AndWritesNothing()
    {
        var item = CreateTranslatedItem();

        Action act = () => _service.GenerateFilesDetailed(_tempDir, "ChineseSimplified", [item]);

        act.Should().Throw<NotSupportedException>();
        Directory.EnumerateFileSystemEntries(_tempDir).Should().BeEmpty();
    }

    [Fact]
    public void GenerateFiles_IsDisabled_Too()
    {
        Action act = () => _ = _service.GenerateFiles(_tempDir, "ChineseSimplified", []);

        act.Should().Throw<NotSupportedException>();
        Directory.EnumerateFileSystemEntries(_tempDir).Should().BeEmpty();
    }

    [Fact]
    public void ExcludedOrInvalid_NeverDeletesOriginal()
    {
        var existing = Path.Combine(
            _tempDir, "Languages", "ChineseSimplified", "DefInjected", "ThingDef", "ThingDef.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
        File.WriteAllText(existing, "<LanguageData><Gun.label>枪</Gun.label></LanguageData>");
        var before = File.ReadAllBytes(existing);

        var item = CreateTranslatedItem();
        item.IsExcluded = true;

        Action act = () => _service.GenerateFilesDetailed(_tempDir, "ChineseSimplified", [item]);

        act.Should().Throw<NotSupportedException>();
        File.Exists(existing).Should().BeTrue();
        File.ReadAllBytes(existing).Should().Equal(before);
    }

    [Fact]
    public void UntranslatedLegacyCall_NeverReportsSuccess()
    {
        var item = CreateTranslatedItem();
        item.TranslatedText = string.Empty;

        Action act = () => _service.GenerateFilesDetailed(_tempDir, "ChineseSimplified", [item]);

        act.Should().Throw<NotSupportedException>();
        Directory.EnumerateFileSystemEntries(_tempDir).Should().BeEmpty();
    }
}
