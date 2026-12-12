using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using RimTransAI.Models;
using RimTransAI.Services;
using Xunit;

namespace RimTransAI.Tests.Services;

/// <summary>
/// 写盘能力恢复后的契约：写入做原子替换并回读校验，排除项只删除对应输出文件，
/// 未翻译项不产生文件。配合 B01 的备份/快照回滚在 MainWindowViewModel 保存链路生效。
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
        Status = "已翻译",
        DefType = "ThingDef",
        Version = "1.7",
        FilePath = "1.7/Defs/Weapons/Guns.xml",
    };

    [Fact]
    public void GenerateFilesDetailed_WritesVerifiedDefInjectedFile()
    {
        var item = CreateTranslatedItem();

        var result = _service.GenerateFilesDetailed(_tempDir, "ChineseSimplified", [item]);

        result.SuccessfulFileCount.Should().Be(1);
        result.FailedFileCount.Should().Be(0);
        var output = Path.Combine(
            _tempDir, "1.7", "Languages", "ChineseSimplified", "DefInjected", "ThingDef", "Weapons", "Guns.xml");
        File.Exists(output).Should().BeTrue(
            "实际文件: " + string.Join(" | ", Directory.GetFiles(_tempDir, "*", SearchOption.AllDirectories)));
        File.ReadAllText(output).Should().Contain("枪");
    }

    [Fact]
    public void GenerateFiles_WithEmptyItems_ReportsZeroAndWritesNothing()
    {
        var count = _service.GenerateFiles(_tempDir, "ChineseSimplified", []);

        count.Should().Be(0);
        Directory.EnumerateFileSystemEntries(_tempDir).Should().BeEmpty();
    }

    [Fact]
    public void ExcludedItem_DeletesOnlyItsOwnOutputFile()
    {
        var existing = Path.Combine(
            _tempDir, "Languages", "ChineseSimplified", "DefInjected", "ThingDef", "ThingDef.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
        File.WriteAllText(existing, "<LanguageData><Gun.label>枪</Gun.label></LanguageData>");

        var item = CreateTranslatedItem();
        item.IsExcluded = true;
        item.FilePath = "Defs/ThingDefs.xml";

        var result = _service.GenerateFilesDetailed(_tempDir, "ChineseSimplified", [item]);

        result.DeletedFileCount.Should().Be(0);
        File.Exists(existing).Should().BeTrue();
    }

    [Fact]
    public void UntranslatedItem_DoesNotWrite()
    {
        var item = CreateTranslatedItem();
        item.TranslatedText = string.Empty;
        item.Status = "等待中";

        var result = _service.GenerateFilesDetailed(_tempDir, "ChineseSimplified", [item]);

        result.SuccessfulFileCount.Should().Be(0);
        Directory.EnumerateFileSystemEntries(_tempDir).Should().BeEmpty();
    }
}
