using RimTransAI.Loading;
using RimTransAI.Models;
using Xunit;

namespace RimTransAI.Tests.Services;

/// <summary>
/// §3.3 新旧通道合流：只为缺口补位、成功空不补、失败不静默、回退条目带来源标记。
/// </summary>
public sealed class ChannelMergerTests
{
    [Fact]
    public void MixedChannels_FallbackOnlyMissing()
    {
        var primary = new List<TranslationItem>
        {
            new() { Key = "A.label", DefType = "ApparelLayerDef", FilePath = "Defs/A.xml" },
        };
        var fallback = new List<ChannelResult<TranslationItem>>
        {
            // 成功但为空的通道：即使生产方误带条目，也不得被当成补位来源。
            new(ChannelState.EmptySuccess, new List<TranslationItem>
            {
                new() { Key = "C.label", DefType = "ApparelLayerDef" },
            }, Array.Empty<string>(), Array.Empty<AssetRef>()),
            // 真正的缺口通道：只补 A 没有的 B。
            new(ChannelState.Partial, new List<TranslationItem>
            {
                new() { Key = "A.label", DefType = "ApparelLayerDef" },
                new() { Key = "B.label", DefType = "ApparelLayerDef" },
            }, new[] { "部分字段缺元数据" }, Array.Empty<AssetRef>()),
        };

        var (items, diagnostics) = ChannelMerger.MergeChannels(primary, fallback);

        Assert.Equal(new[] { "A.label", "B.label" }, items.Select(i => i.Key).ToArray());
        Assert.DoesNotContain(items, i => i.Key == "C.label");
        Assert.Contains(items, i => i.Key == "B.label" && i.Markers.Contains(ChannelMerger.LegacyFallbackMarker));
        Assert.DoesNotContain(items, i => i.Key == "A.label" && i.Markers.Contains(ChannelMerger.LegacyFallbackMarker));
        Assert.Contains(diagnostics, d => d.Contains("补位 1 条"));
    }

    [Fact]
    public void MissingAboutOrBrokenXml_NotEmptySuccess()
    {
        var primary = new List<TranslationItem>
        {
            new() { Key = "A.label", DefType = "ApparelLayerDef" },
        };
        var fallback = new List<ChannelResult<TranslationItem>>
        {
            ChannelResult<TranslationItem>.Failed("About.xml 缺失或不可读", "坏 XML 文件 Defs/B.xml"),
        };

        var (items, diagnostics) = ChannelMerger.MergeChannels(primary, fallback);

        // 失败不得被当成“成功空”：条目不增，诊断必须显式可见（由调用方记录/展示）。
        Assert.Single(items);
        Assert.Equal("A.label", items[0].Key);
        Assert.Contains(diagnostics, d => d.Contains("About.xml 缺失或不可读"));
        Assert.Contains(diagnostics, d => d.Contains("回退通道失败"));
        Assert.DoesNotContain(items, i => i.Markers.Contains(ChannelMerger.LegacyFallbackMarker));
    }
}
