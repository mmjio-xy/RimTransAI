using System;
using System.IO;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

/// <summary>
/// B01 安全封口：旧原位清理入口必须拒绝且零写入。
/// 只读计划（BuildPlan）仍可用，写入能力由 B11 以隔离发布接口恢复。
/// </summary>
public sealed class TranslationCleanupServiceTests : IDisposable
{
#pragma warning disable CS0618 // 旧 API 仅用于验证已封口
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"RimTransAI_Cleanup_{Guid.NewGuid():N}");

    public TranslationCleanupServiceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public void Apply_LegacyApi_IsDisabled_AndWritesNothing()
    {
        var languageRoot = Path.Combine(_root, "ChineseSimplified");
        var stale = Path.Combine(languageRoot, "DefInjected", "OldType", "OldType.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
        File.WriteAllText(stale, "<stale/>");
        var readme = Path.Combine(languageRoot, "README.txt");
        File.WriteAllText(readme, "保留");

        var plan = new TranslationCleanupOutcome(
            true,
            null,
            [
                new CleanedTranslationFile("DefInjected/ThingDef/ThingDef.xml", "<LanguageData/>"),
                new CleanedTranslationFile("Keyed/Misc.xml", "<LanguageData/>"),
            ],
            []);

        Assert.Throws<NotSupportedException>(() => TranslationCleanupService.Apply(plan, languageRoot));

        Assert.True(File.Exists(stale));
        Assert.True(File.Exists(readme));
        Assert.False(Directory.Exists(Path.Combine(languageRoot, "DefInjected", "ThingDef")));
        Assert.False(Directory.Exists(Path.Combine(languageRoot, "Keyed")));
    }

    [Fact]
    public void Apply_ThrowsNotSupported_ForUnsuccessfulPlan()
    {
        var plan = new TranslationCleanupOutcome(false, "缺少译文", [], []);

        Assert.Throws<NotSupportedException>(() => TranslationCleanupService.Apply(plan, _root));
    }
#pragma warning restore CS0618

    [Fact]
    public void ExportToNewDirectory_WritesPlanWithoutTouchingOriginalTree()
    {
        var original = Path.Combine(_root, "original");
        Directory.CreateDirectory(Path.Combine(original, "DefInjected"));
        var stale = Path.Combine(original, "DefInjected", "Keep.xml");
        File.WriteAllText(stale, "<stale/>");
        var plan = new TranslationCleanupOutcome(
            true,
            null,
            [new CleanedTranslationFile("DefInjected/ThingDef/ThingDef.xml", "<LanguageData/>")],
            []);
        var destination = Path.Combine(_root, "exported");

        var result = TranslationCleanupService.ExportToNewDirectory(plan, destination);

        Assert.Equal(Path.GetFullPath(destination), result);
        Assert.True(File.Exists(Path.Combine(destination, "DefInjected", "ThingDef", "ThingDef.xml")));
        Assert.Equal("<stale/>", File.ReadAllText(stale));
        Assert.Throws<IOException>(() => TranslationCleanupService.ExportToNewDirectory(plan, destination));
    }

    [Fact]
    public void ExportToNewDirectory_RefusesFailedPlan()
    {
        var plan = new TranslationCleanupOutcome(false, "缺少译文", [], []);

        Assert.Throws<InvalidOperationException>(
            () => TranslationCleanupService.ExportToNewDirectory(plan, Path.Combine(_root, "out")));
    }
}
