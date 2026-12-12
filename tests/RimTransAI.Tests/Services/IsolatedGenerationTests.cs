using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using RimTransAI.Loading;
using RimTransAI.Models;
using RimTransAI.Services;
using Xunit;

namespace RimTransAI.Tests.Services;

/// <summary>B11 §6.2：隔离生成只发布到全新目录，不覆盖、不改原语言树，暂存失败不留半套结果。</summary>
public sealed class IsolatedGenerationTests
{
    private const string Language = "ChineseSimplified";

    private static TranslationItem BoundItem(string key, string text, string defType, string defName, FieldPath path)
    {
        var binding = new TranslationBinding(
            TargetId.ForDef(TranslationChannel.DefInjected, defType, defName, path),
            new KeyForms(key, key, key, key),
            new AssetRef("Phonicmas.Test", string.Empty, "Defs/Things.xml", "Defs/Things.xml"),
            new OutputRef(string.Empty, string.Empty, string.Empty, string.Empty),
            ValueKind.Scalar);
        return new TranslationItem
        {
            Key = key,
            DefType = defType,
            TranslatedText = text,
            Binding = binding,
            Value = TranslationValue.Scalar(text),
        };
    }

    [Fact]
    public void Plan_UnboundItemIsRejected()
    {
        var item = new TranslationItem { Key = "ThingDef.Wall.label", TranslatedText = "墙" };

        var plan = IsolatedFileGenerator.Plan([item], Language);

        Assert.False(plan.CanPublish);
        Assert.Contains(plan.Problems, problem => problem.Contains("重新扫描"));
    }

    [Fact]
    public void Generate_WritesProjectedFileIntoNewDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), $"rimtrans-isolated-{Guid.NewGuid():N}");
        var destination = Path.Combine(root, "out");
        Directory.CreateDirectory(root);
        try
        {
            var item = BoundItem("ThingDef.Wall.label", "墙壁", "ThingDef", "Wall", FieldPath.Parse("Wall.label"));

            var plan = IsolatedFileGenerator.GenerateToNewDirectory([item], destination, Language);

            Assert.True(plan.CanPublish);
            var file = Path.Combine(destination, "Languages", Language, "DefInjected", "ThingDef", "Things.xml");
            Assert.True(File.Exists(file));
            var document = XDocument.Load(file);
            Assert.Equal("LanguageData", document.Root!.Name.LocalName);
            Assert.Equal("墙壁", document.Root.Element("Wall.label")!.Value);
            Assert.Empty(Directory.GetDirectories(root, OutputPublisher.StagePrefix + "*"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Generate_ExistingDestinationIsRejectedWithoutStageResidue()
    {
        var root = Path.Combine(Path.GetTempPath(), $"rimtrans-isolated-{Guid.NewGuid():N}");
        var destination = Path.Combine(root, "out");
        Directory.CreateDirectory(destination);
        try
        {
            var item = BoundItem("ThingDef.Wall.label", "墙壁", "ThingDef", "Wall", FieldPath.Parse("Wall.label"));

            Assert.Throws<IOException>(() =>
                IsolatedFileGenerator.GenerateToNewDirectory([item], destination, Language));
            Assert.Empty(Directory.GetDirectories(root, OutputPublisher.StagePrefix + "*"));
            Assert.Empty(Directory.GetFiles(destination));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Generate_KeyedItemProjectsKeyedFile()
    {
        var root = Path.Combine(Path.GetTempPath(), $"rimtrans-isolated-{Guid.NewGuid():N}");
        var destination = Path.Combine(root, "out");
        Directory.CreateDirectory(root);
        try
        {
            var binding = new TranslationBinding(
                TargetId.ForKeyed("Hello"),
                new KeyForms("Hello", "Hello", "Hello", "Hello"),
                new AssetRef("Phonicmas.Test", string.Empty, "Languages/English/Keyed/Common.xml", "Languages/English/Keyed/Common.xml"),
                new OutputRef(string.Empty, string.Empty, string.Empty, string.Empty),
                ValueKind.Scalar);
            var item = new TranslationItem
            {
                Key = "Hello",
                DefType = "Keyed",
                Binding = binding,
                Value = TranslationValue.Scalar("你好"),
            };

            IsolatedFileGenerator.GenerateToNewDirectory([item], destination, Language);

            var file = Path.Combine(destination, "Languages", Language, "Keyed", "Common.xml");
            Assert.True(File.Exists(file));
            Assert.Equal("你好", XDocument.Load(file).Root!.Element("Hello")!.Value);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
