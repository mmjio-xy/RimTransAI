using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

    /// <summary>§3 五类多报标记的稳定名称（写入 Excel「标记」列，供筛选与统计）。</summary>
    public static string MarkerName(OverReportKind kind) => kind switch
    {
        OverReportKind.Conditional => "conditional",
        OverReportKind.UnknownField => "unknown_field",
        OverReportKind.FromUnusedVersionFolder => "from_unused_version_folder",
        OverReportKind.ConflictLoser => "conflict_loser",
        OverReportKind.PatchMayAdd => "patch_may_add",
        _ => kind.ToString().ToLowerInvariant(),
    };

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
                Version = LoadingKey.LayerOf(candidate.Source.RelativePath),
                ExtractionReasonCode = usedFieldModel ? DefInjectedFieldModelReason : DefInjectedAstReason,
                ExtractionSourceContext = $"{candidate.Source.PackageId}/{candidate.Source.RelativePath}",
                Markers = candidate.Marks
                    .Select(mark => MarkerName(mark.Kind))
                    .Distinct(StringComparer.Ordinal)
                    .ToList(),
                Binding = candidate.Binding,
                Value = candidate.Value,
            });
        }

        foreach (var entry in result.Keyed)
        {
            var layer = LoadingKey.LayerOf(entry.Source.RelativePath);
            items.Add(new TranslationItem
            {
                Key = entry.Key,
                OriginalText = entry.Text,
                DefType = "Keyed",
                FilePath = entry.Source.RelativePath,
                Version = layer,
                ExtractionReasonCode = KeyedReason,
                ExtractionSourceContext = $"{entry.Source.PackageId}/{entry.Source.RelativePath}",
                Binding = new TranslationBinding(
                    TargetId.ForKeyed(entry.Key),
                    new KeyForms(entry.Key, entry.Key, entry.Key, entry.Key),
                    new AssetRef(entry.Source.PackageId, layer, entry.Source.RelativePath, entry.Source.RelativePath),
                    new OutputRef(entry.Source.PackageId, layer, string.Empty, string.Empty),
                    ValueKind.Scalar),
                Value = TranslationValue.Scalar(entry.Text),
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

    private static readonly ConcurrentDictionary<string, (DateTime LastWriteUtc, long Length, CecilTypeMetadataProvider Provider)>
        MetadataCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 主扫描流程入口：以用户配置的 Assembly-CSharp.dll 构建 Cecil 元数据，按“单 Mod 模式”
    /// （Core + 目标 Mod）执行静态载入。任一前提缺失时返回失败原因，由调用方回退旧流程。
    /// </summary>
    public static (StaticScanResult? Result, string? FailureReason) TryScanModFolder(
        string modPath, AppConfig config, string? assemblyHintDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(modPath) || !Directory.Exists(modPath))
            return (null, $"Mod 目录不存在：{modPath}");

        var assemblyPath = RimWorldAssemblyLocator.Resolve(config.AssemblyCSharpPath, modPath, assemblyHintDirectory);
        if (assemblyPath is null)
            return (null, "未定位到 Assembly-CSharp.dll（请在设置中配置路径）");

        var gameRoot = FindGameRoot(assemblyPath);
        if (gameRoot is null)
            return (null, $"无法从程序集路径推导游戏根目录：{assemblyPath}");

        CecilTypeMetadataProvider metadata;
        try
        {
            metadata = GetOrCreateMetadata(assemblyPath);
        }
        catch (Exception ex)
        {
            return (null, $"解析程序集元数据失败：{ex.Message}");
        }

        try
        {
            var activeMods = StaticLoader.ReadActiveMods(Path.Combine(gameRoot, "ModsConfig.xml"));
            var options = new StaticLoadOptions(
                gameRoot,
                Metadata: metadata,
                ActiveMods: activeMods.Count == 0
                    ? null
                    : new HashSet<string>(activeMods, StringComparer.OrdinalIgnoreCase),
                TargetModRoot: Path.GetFullPath(modPath));
            var result = new StaticScanService(options).Scan();
            var targetPackage = ResolveTargetPackageId(Path.GetFullPath(modPath));
            if (!string.IsNullOrWhiteSpace(targetPackage))
            {
                result = FilterItemsToTargetMod(result, targetPackage);
            }
            return (result, null);
        }
        catch (Exception ex)
        {
            return (null, $"静态载入异常：{ex.Message}");
        }
    }

    /// <summary>
    /// 单 Mod 模式为了解析 ParentName 继承会同时载入 Core，但界面与翻译流水线只应展示
    /// 目标 Mod 自己的条目；按来源上下文（`PackageId/相对路径`）过滤掉 Core（及任何父级内容）的条目。
    /// </summary>
    public static StaticScanResult FilterItemsToTargetMod(StaticScanResult result, string targetPackageId)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPackageId);
        var prefix = targetPackageId.Trim() + "/";
        return result with
        {
            Items = result.Items
                .Where(item => item.ExtractionSourceContext is not null &&
                               item.ExtractionSourceContext.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToList(),
        };
    }

    private static string? ResolveTargetPackageId(string modRoot)
    {
        try
        {
            return ModCatalogBuilder.Build([modRoot])
                .FirstOrDefault(m => string.Equals(Path.GetFullPath(m.RootPath), modRoot, StringComparison.OrdinalIgnoreCase))
                ?.PackageId;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>从 Assembly-CSharp.dll 向上找包含 Data/Core 的游戏根目录（1.6/1.7 均为该布局）。</summary>
    public static string? FindGameRoot(string assemblyPath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(assemblyPath));
        while (!string.IsNullOrEmpty(directory))
        {
            if (Directory.Exists(Path.Combine(directory, "Data", "Core"))) return directory;
            var parent = Path.GetDirectoryName(directory);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, directory, StringComparison.OrdinalIgnoreCase))
                return null;
            directory = parent;
        }
        return null;
    }

    private static CecilTypeMetadataProvider GetOrCreateMetadata(string assemblyPath)
    {
        var info = new FileInfo(assemblyPath);
        if (MetadataCache.TryGetValue(assemblyPath, out var cached) &&
            cached.LastWriteUtc == info.LastWriteTimeUtc && cached.Length == info.Length)
        {
            return cached.Provider;
        }

        var provider = CecilTypeMetadataProvider.FromAssemblyPath(assemblyPath);
        MetadataCache[assemblyPath] = (info.LastWriteTimeUtc, info.Length, provider);
        return provider;
    }
}
