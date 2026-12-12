using System;
using System.Collections.Generic;
using System.Linq;
using RimTransAI.Models;

namespace RimTransAI.Loading;

/// <summary>
/// §3.3 新旧通道合流：主通道（静态字段模型）为基准，旧通道只为“未实现或明确缺口的来源”补位。
/// 成功但为空不补；失败（坏 XML/缺 About/未知字段）不得伪装成成功空；回退候选带来源标记，且不复活
/// 条件排除/遮蔽项——后者由调用方在清单里排除。本类只做纯函数合并，便于单测。
/// </summary>
public static class ChannelMerger
{
    public const string LegacyFallbackMarker = "legacy_fallback";

    public static (IReadOnlyList<TranslationItem> Items, IReadOnlyList<string> Diagnostics) MergeChannels(
        IReadOnlyList<TranslationItem> primary,
        IReadOnlyList<ChannelResult<TranslationItem>> fallbackChannels)
    {
        ArgumentNullException.ThrowIfNull(primary);
        ArgumentNullException.ThrowIfNull(fallbackChannels);
        var items = new List<TranslationItem>(primary);
        var known = new HashSet<string>(primary.Select(KeyOf), StringComparer.Ordinal);
        var diagnostics = new List<string>();
        foreach (var channel in fallbackChannels)
        {
            switch (channel.State)
            {
                case ChannelState.Failed:
                    // 失败不静默：暴露诊断，且不补任何条目（不允许用旧通道的“成功空”掩盖失败）。
                    diagnostics.AddRange(channel.Diagnostics.Select(d => "回退通道失败（未补位）：" + d));
                    continue;
                case ChannelState.EmptySuccess:
                    // 成功空不补；即便生产方误带条目也忽略，避免把“没有”当成翻译键来源。
                    continue;
            }

            var added = 0;
            foreach (var entry in channel.Entries)
            {
                if (!known.Add(KeyOf(entry))) continue;
                var markers = (entry.Markers ?? new List<string>()).ToList();
                if (!markers.Contains(LegacyFallbackMarker, StringComparer.Ordinal))
                {
                    markers.Add(LegacyFallbackMarker);
                }
                items.Add(WithMarkers(entry, markers));
                added++;
            }
            if (added > 0)
            {
                diagnostics.Add($"回退通道补位 {added} 条（PARTIAL）：{channel.State}");
            }
        }
        return (items, diagnostics);
    }

    private static string KeyOf(TranslationItem item) => $"{item.DefType}\u0001{item.Key}";

    private static TranslationItem WithMarkers(TranslationItem entry, List<string> markers) => new()
    {
        Key = entry.Key,
        OriginalText = entry.OriginalText,
        Status = entry.Status,
        IsExcluded = entry.IsExcluded,
        TranslatedText = entry.TranslatedText,
        DefType = entry.DefType,
        Version = entry.Version,
        FilePath = entry.FilePath,
        ExtractionReasonCode = entry.ExtractionReasonCode,
        ExtractionSourceContext = entry.ExtractionSourceContext,
        IsListReplacement = entry.IsListReplacement,
        Markers = markers,
        Binding = entry.Binding,
        Value = entry.Value,
    };
}
