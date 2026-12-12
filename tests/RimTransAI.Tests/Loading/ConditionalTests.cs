using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

/// <summary>严格模式（MayRequire / IfModActive）与单 Mod 载入：满足时过滤、未知时 fail-open 并诊断。</summary>
public sealed class ConditionalTests
{
    private sealed class FakeProvider : ITypeMetadataProvider
    {
        private readonly Dictionary<string, TypeMetadata> types = new(StringComparer.Ordinal);

        public FakeProvider Add(string fullName, params TypeFieldMetadata[] fields)
        {
            types[fullName] = new TypeMetadata(fullName, false, fields);
            return this;
        }

        public TypeMetadata? Find(string typeName)
        {
            if (types.TryGetValue(typeName, out var type)) return type;
            var suffix = "." + typeName;
            foreach (var pair in types)
            {
                if (pair.Key.EndsWith(suffix, StringComparison.Ordinal)) return pair.Value;
            }
            return null;
        }
    }

    private static TypeFieldMetadata Field(string name, FieldKind kind = FieldKind.String, string? elementType = null) => new()
    {
        Name = name,
        Kind = kind,
        FieldTypeName = kind == FieldKind.String ? "System.String" : (elementType ?? name),
        ElementTypeName = elementType,
    };

    private static XElement Parse(string xml) => XElement.Parse(xml);

    private static HashSet<string> Mods(params string[] ids) => new(ids, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void EvaluatesMayRequireSemantics()
    {
        var noCondition = Parse("<ThingDef />");
        Assert.Equal(ConditionState.Satisfied, ConditionalXml.Evaluate(noCondition, Mods("X")));
        // 无条件的节点无论活动列表是否已知都是可用的。
        Assert.Equal(ConditionState.Satisfied, ConditionalXml.Evaluate(noCondition, null));

        var require = Parse("<ThingDef MayRequire=\"A,B\" />");
        Assert.Equal(ConditionState.Satisfied, ConditionalXml.Evaluate(require, Mods("a", "b")));
        Assert.Equal(ConditionState.Unsatisfied, ConditionalXml.Evaluate(require, Mods("A")));
        Assert.Equal(ConditionState.Unknown, ConditionalXml.Evaluate(require, null));

        var anyOf = Parse("<ThingDef MayRequireAnyOf=\"A,B\" />");
        Assert.Equal(ConditionState.Satisfied, ConditionalXml.Evaluate(anyOf, Mods("B")));
        Assert.Equal(ConditionState.Unsatisfied, ConditionalXml.Evaluate(anyOf, Mods("C")));
    }

    [Fact]
    public void StrictModeFiltersConditionalDefsAndUnknownKeepsThem()
    {
        var extractor = new FieldPathExtractor(new FakeProvider().Add("RimWorld.ThingDef", Field("label")));
        var def = Parse("<ThingDef MayRequire=\"Ludeon.RimWorld.Biotech\"><defName>X</defName><label>A</label></ThingDef>");

        Assert.Empty(extractor.Extract("ThingDef", def, Mods("Ludeon.RimWorld")));
        Assert.Single(extractor.Extract("ThingDef", def, Mods("Ludeon.RimWorld.Biotech")));
        // 活动列表未知：fail-open 保留。
        Assert.Single(extractor.Extract("ThingDef", def, null));
    }

    [Fact]
    public void StrictModeFiltersConditionalListItemsAndKeepsIndexesCompact()
    {
        var extractor = new FieldPathExtractor(
            new FakeProvider().Add("RimWorld.ItemsDef", Field("lines", FieldKind.StringCollection)));
        var def = Parse(
            "<ItemsDef><defName>X</defName><lines>" +
            "<li MayRequire=\"Ludeon.RimWorld.Biotech\">biotech</li>" +
            "<li>core</li></lines></ItemsDef>");

        var strict = extractor.Extract("ItemsDef", def, Mods("Ludeon.RimWorld"));
        Assert.Single(strict);
        Assert.Equal("X.lines.0", strict[0].NormalizedKey);
        Assert.Equal("core", strict[0].Text);

        var unknown = extractor.Extract("ItemsDef", def, null);
        Assert.Equal(2, unknown.Count);
        Assert.Equal("X.lines.1", unknown[1].NormalizedKey);
    }

    [Fact]
    public void LoadFoldersFailOpenWhenActiveModsUnknown()
    {
        var document = XDocument.Parse(
            "<LoadFolders><v1.7><li IfModActive=\"Some.Dlc\">DlcDir</li><li>Plain</li></v1.7></LoadFolders>");
        var diagnostics = new List<string>();

        var failOpen = LoadFolders.SelectVersionList(document, "1.7.4990", null, null, diagnostics);
        Assert.NotNull(failOpen);
        Assert.Contains("DlcDir", failOpen!);
        Assert.Contains("Plain", failOpen!);
        Assert.Contains(diagnostics, d => d.Contains("fail-open", StringComparison.Ordinal));

        var withMods = LoadFolders.SelectVersionList(document, "1.7.4990", Mods("Some.Dlc"));
        Assert.Contains("DlcDir", withMods!);

        var withoutMods = LoadFolders.SelectVersionList(document, "1.7.4990", Mods("Other"));
        Assert.DoesNotContain("DlcDir", withoutMods!);
        Assert.Contains("Plain", withoutMods!);
    }

    [Fact]
    public void TargetModModeEvaluatesConditionalsAgainstProvidedActiveMods()
    {
        var root = CreateTempDirectory();
        try
        {
            var gameRoot = Path.Combine(root, "game");
            WriteAbout(Path.Combine(gameRoot, "Data", "Core"), "Ludeon.RimWorld");
            WriteDefs(Path.Combine(gameRoot, "Data", "Core"), "<ThingDef><defName>Core</defName><label>CoreLabel</label></ThingDef>");
            var target = Path.Combine(root, "target");
            WriteAbout(target, "Test.Target");
            Directory.CreateDirectory(Path.Combine(target, "Defs"));
            File.WriteAllText(Path.Combine(target, "Defs", "Conditional.xml"),
                "<Defs><ThingDef MayRequire=\"Test.Dlc\"><defName>DlcThing</defName><label>DlcLabel</label></ThingDef></Defs>");
            File.WriteAllText(Path.Combine(gameRoot, "Version.txt"), "1.7.4990 rev1069");

            // 活动列表未知时单 Mod 模式只承认 Core 与目标 Mod：条件 def 被严格模式跳过。
            var strict = StaticLoader.Load(new StaticLoadOptions(gameRoot, TargetModRoot: target));
            Assert.DoesNotContain("ThingDef.DlcThing.label", strict.Candidates.Select(c => c.Key));

            // 调用方提供活动列表后，条件 def 按该列表判断。
            var withDlc = StaticLoader.Load(new StaticLoadOptions(
                gameRoot, ActiveMods: Mods("Test.Dlc"), TargetModRoot: target));
            Assert.Contains("ThingDef.DlcThing.label", withDlc.Candidates.Select(c => c.Key));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void TargetModModeLoadsCoreAndTargetOnly()
    {
        var root = CreateTempDirectory();
        try
        {
            var gameRoot = Path.Combine(root, "game");
            WriteAbout(Path.Combine(gameRoot, "Data", "Core"), "Ludeon.RimWorld");
            WriteDefs(Path.Combine(gameRoot, "Data", "Core"), "<ThingDef><defName>Core</defName><label>CoreLabel</label></ThingDef>");
            WriteAbout(Path.Combine(gameRoot, "Mods", "Other"), "Other.Mod");
            WriteDefs(Path.Combine(gameRoot, "Mods", "Other"), "<ThingDef><defName>Other</defName><label>OtherLabel</label></ThingDef>");
            var target = Path.Combine(root, "target");
            WriteAbout(target, "Test.Target");
            WriteDefs(target, "<ThingDef><defName>T</defName><label>TargetLabel</label></ThingDef>");
            File.WriteAllText(Path.Combine(gameRoot, "Version.txt"), "1.7.4990 rev1069");

            var result = StaticLoader.Load(new StaticLoadOptions(gameRoot, TargetModRoot: target));
            var keys = result.Candidates.Select(c => c.Key).ToList();

            Assert.Contains("ThingDef.T.label", keys);
            Assert.Contains("ThingDef.Core.label", keys);
            Assert.DoesNotContain("ThingDef.Other.label", keys);
            Assert.DoesNotContain(result.Diagnostics, d => d.StartsWith("目标 Mod 缺少", StringComparison.Ordinal));
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static void WriteAbout(string modRoot, string packageId)
    {
        Directory.CreateDirectory(Path.Combine(modRoot, "About"));
        File.WriteAllText(Path.Combine(modRoot, "About", "About.xml"),
            $"<ModMetaData><packageId>{packageId}</packageId><name>{packageId}</name></ModMetaData>");
    }

    private static void WriteDefs(string modRoot, string defXml)
    {
        Directory.CreateDirectory(Path.Combine(modRoot, "Defs"));
        File.WriteAllText(Path.Combine(modRoot, "Defs", "Things.xml"),
            $"<Defs><ThingDef>{defXml.Replace("<ThingDef>", string.Empty).Replace("</ThingDef>", string.Empty)}</ThingDef></Defs>");
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "rimtransai-cond-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception)
        {
            // 测试临时目录清理失败不影响断言。
        }
    }
}
