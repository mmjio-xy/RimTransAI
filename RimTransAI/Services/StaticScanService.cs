using System;
using System.Collections.Generic;
using RimTransAI.Loading;
using RimTransAI.Models;

namespace RimTransAI.Services;

/// <summary>
/// 把静态加载引擎（<see cref="StaticLoader"/>）的结果映射为界面/流水线使用的
/// <see cref="TranslationItem"/> 列表，供后续翻译、Excel 导入导出与文件生成复用。
/// 字段模型（Cecil 元数据）与 AST 提取使用不同 reason code，便于报告区分。
/// </summary>
public static class StaticScanItemMapper
{
    public const string DefInjectedFieldModelReason = "DefInjected.FieldModel";
    public const string DefInjectedAstReason = "DefInjected.AstPath";
    public const string KeyedReason = "Keyed.Leaf";

    public static List<TranslationItem> ToItems(StaticLoadResult result, bool usedFieldModel)
    {
        ArgumentNullException.ThrowIfNull(result);
        var items = new List<TranslationItem>(result.Candidates.Count + result.Keyed.Count);
        foreach (var candidate in result.Candidates)
        {
            var dot = candidate.Key.IndexOf('.');
            items.Add(new TranslationItem
            {
                Key = candidate.Key,
                OriginalText = candidate.Text,
                DefType = dot > 0 ? candidate.Key[..dot] : string.Empty,
                FilePath = candidate.Source.RelativePath,
                ExtractionReasonCode = usedFieldModel ? DefInjectedFieldModelReason : DefInjectedAstReason,
                ExtractionSourceContext = $"{candidate.Source.PackageId}/{candidate.Source.RelativePath}",
            });
        }

        foreach (var entry in result.Keyed)
        {
            items.Add(new TranslationItem
            {
                Key = entry.Key,
                OriginalText = entry.Text,
                DefType = "Keyed",
                FilePath = entry.Source.RelativePath,
                ExtractionReasonCode = KeyedReason,
                ExtractionSourceContext = $"{entry.Source.PackageId}/{entry.Source.RelativePath}",
            });
        }

        return items;
    }
}

public sealed record StaticScanResult(
    IReadOnlyList<TranslationItem> Items,
    IReadOnlyList<string> Diagnostics,
    string GameVersion,
    int FolderCount);

/// <summary>
/// 新静态加载引擎的服务入口：一次完成 ModsConfig → catalog → LoadFolders → 统一文档 →
/// 补丁 → 继承 → 字段模型提取 → TranslationItem 转换。
/// </summary>
public sealed class StaticScanService
{
    private readonly StaticLoadOptions? _defaults;

    public StaticScanService(StaticLoadOptions? defaults = null) => _defaults = defaults;

    public StaticScanResult Scan(StaticLoadOptions? options = null)
    {
        var effective = options ?? _defaults
            ?? throw new ArgumentException("未提供 StaticLoadOptions，且服务未配置默认选项。", nameof(options));
        var result = StaticLoader.Load(effective);
        var items = StaticScanItemMapper.ToItems(result, effective.Metadata is not null);
        return new StaticScanResult(items, result.Diagnostics, result.GameVersion, result.Folders.Count);
    }
}
