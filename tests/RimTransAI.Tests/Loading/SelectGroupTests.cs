using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RimTransAI.Loading;
using Xunit;

namespace RimTransAI.Tests.Loading;

/// <summary>§3.1 单组目录（InitLoadFolders）语义：精确版本、字符串降序、default、磁盘回退、条件与路径安全。</summary>
public sealed class SelectGroupTests : IDisposable
{
    private readonly List<string> _roots = new();

    private string CreateMod(string? loadFoldersXml, params string[] directories)
    {
        var root = Path.Combine(Path.GetTempPath(), "rtai-selectgroup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        _roots.Add(root);
        if (loadFoldersXml is not null)
            File.WriteAllText(Path.Combine(root, "LoadFolders.xml"), loadFoldersXml);
        foreach (var dir in directories)
            Directory.CreateDirectory(Path.Combine(root, dir));
        return root;
    }

    private static ActiveProfile Profile(params string[] ids) =>
        new(ActiveState.KnownOrdered,
            ids.Select((id, index) => new ActiveMod(id, ActiveProfile.NoSuffixOf(id), Order: index)).ToList(),
            "test");

    public void Dispose()
    {
        foreach (var root in _roots)
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void ExactFullVersionWithBuild_Wins()
    {
        var root = CreateMod(
            "<loadFolders><v1.7><li>a</li></v1.7><v1.7.4990><li>b</li></v1.7.4990></loadFolders>",
            "1.7", "1.7.4990");

        var decision = LoadFolders.SelectGroup(root, "1.7.4990 rev1069", Profile("x"));

        Assert.Equal("v1.7.4990", decision.SelectedKey);
        Assert.Equal(new[] { "b" }, decision.Layers);
    }

    [Fact]
    public void CompatibleKeys_UseStringDescending_NotNumeric()
    {
        // 字符串序 "v1.9" > "v1.10"；数值序会选 1.10。
        var root = CreateMod(
            "<loadFolders><v1.10><li>ten</li></v1.10><v1.9><li>nine</li></v1.9></loadFolders>",
            "1.10", "1.9");

        var decision = LoadFolders.SelectGroup(root, "2.0.0", Profile("x"));

        Assert.Equal("v1.9", decision.SelectedKey);
        Assert.Equal(new[] { "nine" }, decision.Layers);
    }

    [Fact]
    public void DefaultKey_SelectedWhenNoVersionMatches()
    {
        var root = CreateMod("<loadFolders><default><li>def</li></default></loadFolders>", "default");

        var decision = LoadFolders.SelectGroup(root, "1.7.4990", Profile("x"));

        Assert.Equal("default", decision.SelectedKey);
        Assert.Equal(new[] { "def" }, decision.Layers);
    }

    [Fact]
    public void NoLoadFolders_FallsBackToDiskVersionThenCommonThenRoot()
    {
        var root = CreateMod(null, "1.6", "1.7", "Common");

        var decision = LoadFolders.SelectGroup(root, "1.7.4990", Profile("x"));

        Assert.Null(decision.SelectedKey);
        Assert.Equal("disk", decision.Reason);
        Assert.Equal(new[] { "1.7", "Common", "." }, decision.Layers);
    }

    [Fact]
    public void FutureOnly_TakesSmallestFutureVersion()
    {
        var root = CreateMod(null, "1.8", "1.9", "Common");

        var decision = LoadFolders.SelectGroup(root, "1.7.4990", Profile("x"));

        Assert.Equal(new[] { "1.8", "Common", "." }, decision.Layers);
    }

    [Fact]
    public void Conditions_AnyAllNone_AppliedOnLayers()
    {
        var root = CreateMod(
            "<loadFolders><v1.7><li>base</li>" +
            "<li IfModActive=\"a,b\">any</li>" +
            "<li IfModActiveAll=\"a,c\">all</li>" +
            "<li IfModNotActive=\"x\">not</li></v1.7></loadFolders>",
            "1.7");

        var decision = LoadFolders.SelectGroup(root, "1.7.4990", Profile("a", "c"));

        Assert.Equal(new[] { "not", "all", "any", "base" }, decision.Layers);
    }

    [Fact]
    public void AllFilteredEmpty_DoesNotFallBackToAnotherGroup()
    {
        var root = CreateMod(
            "<loadFolders><v1.7.4990><li IfModActive=\"nope\">hidden</li></v1.7.4990><v1.6><li>old</li></v1.6></loadFolders>",
            "1.7", "1.6");

        var decision = LoadFolders.SelectGroup(root, "1.7.4990", Profile("a"));

        Assert.Equal("exact", decision.Reason);
        Assert.Empty(decision.Layers);
    }

    [Fact]
    public void SlashMeansModRoot()
    {
        var root = CreateMod("<loadFolders><v1.7><li>/</li></v1.7></loadFolders>", "1.7");

        var decision = LoadFolders.SelectGroup(root, "1.7.4990", Profile("x"));

        Assert.Equal(new[] { "." }, decision.Layers);
    }

    [Fact]
    public void PathOutsideRoot_IsRejected()
    {
        var root = CreateMod("<loadFolders><v1.7><li>../evil</li></v1.7></loadFolders>", "1.7");

        var decision = LoadFolders.SelectGroup(root, "1.7.4990", Profile("x"));

        Assert.Empty(decision.Layers);
        Assert.Contains(decision.Warnings, w => w.Contains("越出"));
    }

    [Fact]
    public void UnknownProfile_KeepsConditionalLayers_WithWarning()
    {
        var root = CreateMod(
            "<loadFolders><v1.7><li>base</li><li IfModActive=\"a\">cond</li></v1.7></loadFolders>",
            "1.7");

        var decision = LoadFolders.SelectGroup(root, "1.7.4990", ActiveProfile.Unknown);

        Assert.Equal(new[] { "cond", "base" }, decision.Layers);
        Assert.Contains(decision.Warnings, w => w.Contains("未知"));
    }

    [Fact]
    public void KnownEmpty_RemovesConditionalLayers()
    {
        var root = CreateMod(
            "<loadFolders><v1.7><li>base</li><li IfModActive=\"a\">cond</li></v1.7></loadFolders>",
            "1.7");

        var decision = LoadFolders.SelectGroup(root, "1.7.4990", ActiveProfile.Empty("empty"));

        Assert.Equal(new[] { "base" }, decision.Layers);
    }
}
