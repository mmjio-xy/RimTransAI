using System;
using System.IO;
using RimTransAI.Services;
using Xunit;

namespace RimTransAI.Tests.Services;

/// <summary>B11 §6.2：发布器只做同卷无覆盖发布，拒绝覆盖已存在目的。</summary>
public sealed class OutputPublisherTests
{
    [Fact]
    public void PublishNew_MovesStageToDestination()
    {
        var root = Path.Combine(Path.GetTempPath(), $"rimtrans-pub-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var stage = OutputPublisher.CreateStage(Path.Combine(root, "out"));
        File.WriteAllText(Path.Combine(stage, "a.xml"), "<LanguageData />");
        try
        {
            OutputPublisher.PublishNew(stage, Path.Combine(root, "out"));

            Assert.True(Directory.Exists(Path.Combine(root, "out")));
            Assert.True(File.Exists(Path.Combine(root, "out", "a.xml")));
            Assert.False(Directory.Exists(stage));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PublishNew_RejectsExistingDestination()
    {
        var root = Path.Combine(Path.GetTempPath(), $"rimtrans-pub-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "out"));
        var stage = OutputPublisher.CreateStage(Path.Combine(root, "out"));
        File.WriteAllText(Path.Combine(stage, "a.xml"), "<LanguageData />");
        try
        {
            Assert.Throws<IOException>(() =>
                OutputPublisher.PublishNew(stage, Path.Combine(root, "out")));

            Assert.Empty(Directory.GetFiles(Path.Combine(root, "out")));
            Assert.True(Directory.Exists(stage));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryCleanupStage_OnlyRecoversOwnStages()
    {
        var root = Path.Combine(Path.GetTempPath(), $"rimtrans-pub-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var foreign = Path.Combine(root, "not-a-stage");
        Directory.CreateDirectory(foreign);
        try
        {
            Assert.False(OutputPublisher.TryCleanupStage(foreign));
            Assert.True(Directory.Exists(foreign));

            var own = OutputPublisher.CreateStage(Path.Combine(root, "out"));
            Assert.True(OutputPublisher.TryCleanupStage(own));
            Assert.False(Directory.Exists(own));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("Languages/ChineseSimplified/DefInjected/ThingDef/A.xml", true)]
    [InlineData("../../escape.xml", false)]
    [InlineData("C:/abs.xml", false)]
    [InlineData("a/../b.xml", false)]
    [InlineData("CON.xml", false)]
    [InlineData("trail. /file.xml", false)]
    public void TryValidateRelative_RejectsUnsafePaths(string relative, bool expected)
    {
        var root = Path.Combine(Path.GetTempPath(), "rimtrans-root");

        var ok = OutputPublisher.TryValidateRelative(root, relative, out _);

        Assert.Equal(expected, ok);
    }
}
