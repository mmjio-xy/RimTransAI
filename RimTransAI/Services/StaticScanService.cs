using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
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

    private const int MaxCachedIndexes = 8;
    private static readonly ConcurrentDictionary<string, Lazy<MetadataIndex>> IndexCache = new(StringComparer.Ordinal);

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

        var version = ReadGameVersion(gameRoot);
        MetadataIndex metadata;
        try
        {
            var assets = new List<AssemblyAsset> { AssemblyAsset.FromFile(assemblyPath) };
            assets.AddRange(DiscoverModAssemblies(modPath, version));
            metadata = GetOrCreateIndex(assets);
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

    /// <summary>游戏版本号：取 Version.txt 首个空白前的文本（形如 "1.7.4990"）；文件缺失时回退 1.7。</summary>
    private static string ReadGameVersion(string gameRoot)
    {
        try
        {
            var path = Path.Combine(gameRoot, "Version.txt");
            if (!File.Exists(path)) return "1.7";
            var text = File.ReadAllText(path).Trim();
            var token = text.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return string.IsNullOrWhiteSpace(token) ? "1.7" : token;
        }
        catch (IOException)
        {
            return "1.7";
        }
    }

    /// <summary>目标 Mod 选中层的程序集（按层序、文件名排序），供与游戏程序集合并建立字段模型。</summary>
    private static IReadOnlyList<AssemblyAsset> DiscoverModAssemblies(string modRoot, string version)
    {
        var assets = new List<AssemblyAsset>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var layer in LoadFolders.SelectGroup(modRoot, version).Layers)
        {
            var directory = Path.GetFullPath(Path.Combine(modRoot, layer));
            var assembliesDir = Path.Combine(directory, "Assemblies");
            if (!Directory.Exists(assembliesDir)) continue;
            foreach (var dll in Directory.EnumerateFiles(assembliesDir, "*.dll", SearchOption.TopDirectoryOnly)
                         .OrderBy(Path.GetFileName, StringComparer.Ordinal))
            {
                if (!seen.Add(dll)) continue;
                try
                {
                    assets.Add(AssemblyAsset.FromFile(dll));
                }
                catch (IOException)
                {
                    // 读取失败的 DLL 不阻断整次扫描，由元数据诊断报告。
                }
            }
        }
        return assets;
    }

    /// <summary>
    /// §3.3 有界索引缓存：指纹 = 有序程序集路径 + 内容哈希 + 长度 + 修改时间。
    /// 同字节输入复用同一索引；构建失败移除该条目（Lazy 只执行一次并缓存异常）。
    /// 不暴露内部 Cecil 对象；容量超限时逐出并 Dispose 旧索引。
    /// </summary>
    public static MetadataIndex GetOrCreateIndex(IReadOnlyList<AssemblyAsset> assets)
    {
        ArgumentNullException.ThrowIfNull(assets);
        if (assets.Count == 0) throw new ArgumentException("没有可用于建立字段模型的程序集", nameof(assets));
        var key = string.Join("|", assets.Select(asset =>
            $"{asset.Path}|{asset.Sha256}|{asset.Length}|{asset.LastWriteUtc.Ticks}"));
        var lazy = IndexCache.GetOrAdd(key, _ => new Lazy<MetadataIndex>(
            () => MetadataIndex.Build(assets),
            LazyThreadSafetyMode.ExecutionAndPublication));
        TrimIndexCache();
        try
        {
            return lazy.Value;
        }
        catch
        {
            IndexCache.TryRemove(key, out _);
            throw;
        }
    }

    private static void TrimIndexCache()
    {
        while (IndexCache.Count > MaxCachedIndexes)
        {
            var oldest = IndexCache.Keys.FirstOrDefault();
            if (oldest is null || !IndexCache.TryRemove(oldest, out var removed)) break;
            if (removed.IsValueCreated) removed.Value.Dispose();
        }
    }
}
