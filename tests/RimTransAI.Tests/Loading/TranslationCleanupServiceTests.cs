using System;
using System.Collections.Generic;
using System.IO;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

public sealed class TranslationCleanupServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "cleanup-" + Guid.NewGuid().ToString("N"));

    public TranslationCleanupServiceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Apply_WritesPlannedFilesAndReplacesExistingDirectories()
    {
        var languageRoot = Path.Combine(_root, "ChineseSimplified");
        Directory.CreateDirectory(Path.Combine(languageRoot, "DefInjected", "OldType"));
        File.WriteAllText(Path.Combine(languageRoot, "DefInjected", "OldType", "OldType.xml"), "<stale/>");
        File.WriteAllText(Path.Combine(languageRoot, "README.txt"), "保留");

        var plan = new TranslationCleanupOutcome(
            true,
            null,
            [
                new CleanedTranslationFile("DefInjected/ThingDef/ThingDef.xml", "<LanguageData/>"),
                new CleanedTranslationFile("Keyed/Misc.xml", "<LanguageData/>"),
            ],
            []);

        var written = TranslationCleanupService.Apply(plan, languageRoot);

        Assert.Equal(2, written.Count);
        Assert.True(File.Exists(Path.Combine(languageRoot, "DefInjected", "ThingDef", "ThingDef.xml")));
        Assert.True(File.Exists(Path.Combine(languageRoot, "Keyed", "Misc.xml")));
        Assert.False(Directory.Exists(Path.Combine(languageRoot, "DefInjected", "OldType")));
        Assert.True(File.Exists(Path.Combine(languageRoot, "README.txt")));
    }

    [Fact]
    public void Apply_ThrowsForUnsuccessfulPlan()
    {
        var plan = new TranslationCleanupOutcome(false, "缺少译文", [], []);

        Assert.Throws<InvalidOperationException>(() =>
            TranslationCleanupService.Apply(plan, _root));
    }
}
