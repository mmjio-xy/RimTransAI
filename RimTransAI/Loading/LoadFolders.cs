using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RimTransAI.Loading;

/// <summary>
/// 解析 About/Mod 根目录下的 LoadFolders.xml 并执行版本与条件选择（对应流水线文档 §3.2–§3.4）。
/// 本类只处理 XML 结构，不读磁盘目录是否存在；缺失目录由上层按"静默跳过"处理。
/// </summary>
public static class LoadFolders
{
    /// <summary>mod 根目录下的 LoadFolders.xml 路径（不存在返回 null）。</summary>
    public static string? PathFor(string modRoot)
    {
        var path = Path.Combine(modRoot, "LoadFolders.xml");
        return File.Exists(path) ? path : null;
    }

    /// <summary>LoadFolders.xml 的版本键是否形如 1.4 / 1.4.0（大小写不敏感）。</summary>
    public static bool IsVersionKey(string key) => Regex.IsMatch(key.Trim(), @"^v?\d+\.\d+(?:\.\d+)?$", RegexOptions.IgnoreCase);

    /// <summary>
    /// 选择兼容当前版本的 `<v>` 列表（官方 `AllLoadFolders` 语义）：所有版本键 `floor ≤ v ≤ current`
    /// 的列表按声明顺序合并（同一 Mod 可同时加载多个版本目录）；floor 默认取当前主.次版本，
    /// 对应官方 1.7 的 `FirstAssetPackVersion`（1.7）——1.6 及更早的版本键在 1.7 下不再加载。
    /// 无任何版本键时返回 null（调用方回退默认版本目录规则）；有版本键但都不兼容时返回空列表
    /// （官方行为：不加载任何目录，而不是回退默认规则）。
    /// </summary>
    public static IReadOnlyList<string>? SelectVersionList(
        XDocument loadFolders,
        string gameVersion,
        IReadOnlySet<string>? activeMods = null,
        Version? firstAssetPackVersion = null,
        List<string>? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(loadFolders);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameVersion);
        var current = ParseVersion(gameVersion) ?? throw new ArgumentException($"无法解析版本号: {gameVersion}", nameof(gameVersion));

        var versionElements = (loadFolders.Root?.Elements() ?? Enumerable.Empty<XElement>())
            .Where(e => IsVersionKey(e.Name.LocalName))
            .ToArray();
        if (versionElements.Length == 0) return null;

        var floor = firstAssetPackVersion ?? new Version(current.Major, current.Minor);
        // 活动 Mod 未知（null）时官方 if (IsActive(...)) 无法静态判定：严格模式会失败，
        // 这里按用户要求 fail-open 保留目录，并给出诊断，而不是静默丢弃。
        var modsKnown = activeMods is not null;
        var mods = activeMods ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unknownConditional = 0;
        var entries = new List<string>();
        foreach (var element in versionElements)
        {
            var version = ParseVersion(element.Name.LocalName);
            if (version is null || version < floor || version > current) continue;
            // 版本元素自身也可能带 IfModActive/IfModNotActive：条件不满足时整组不可用（§3.2）。
            if (modsKnown && (!IsActive(element, mods) || HasInactiveConditional(element, mods))) continue;
            if (!modsKnown && HasAnyConditional(element)) unknownConditional++;
            foreach (var li in element.Elements().Where(e => e.Name.LocalName == "li"))
            {
                if (modsKnown && (!IsActive(li, mods) || HasInactiveConditional(li, mods))) continue;
                if (!modsKnown && HasAnyConditional(li)) unknownConditional++;
                var value = (li.Value ?? string.Empty).Trim();
                if (value.Length > 0) entries.Add(value);
            }
        }
        if (!modsKnown && unknownConditional > 0)
            diagnostics?.Add($"LoadFolders: 活动 Mod 未知，{unknownConditional} 处 IfModActive/IfModNotActive 条件按 fail-open 保留。");
        return entries;
    }

    /// <summary>
    /// 没有 LoadFolders.xml 时 RimWorld 的默认候选：升序版本目录（≤ 当前版本）、Common、根目录。
    /// 只在调用方确认目录存在后传入。
    /// </summary>
    public static IReadOnlyList<string> ResolveFallbackDirectories(IEnumerable<string> existingDirectories, string gameVersion)
    {
        ArgumentNullException.ThrowIfNull(existingDirectories);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameVersion);
        var current = ParseVersion(gameVersion) ?? throw new ArgumentException($"无法解析版本号: {gameVersion}", nameof(gameVersion));

        var versioned = existingDirectories
            .Where(IsVersionDirectory)
            .Select(d => (Dir: d, Version: ParseVersion(d)))
            .Where(x => x.Version is not null && x.Version <= current)
            .OrderBy(x => x.Version)
            .Select(x => x.Dir);
        var others = existingDirectories.Where(d => !IsVersionDirectory(d)).OrderBy(d => d, StringComparer.Ordinal);
        return versioned.Concat(others).Append(".").ToArray();
    }

    private static bool IsActive(XElement element, IReadOnlySet<string> mods) =>
        !TrySplit(element.Attribute("IfModActive")?.Value, out var required) || required.All(mods.Contains);

    private static bool HasInactiveConditional(XElement element, IReadOnlySet<string> mods) =>
        TrySplit(element.Attribute("IfModNotActive")?.Value, out var notActive) && notActive.Any(mods.Contains);

    private static bool HasAnyConditional(XElement element) =>
        element.Attribute("IfModActive") is not null || element.Attribute("IfModNotActive") is not null;

    private static bool TrySplit(string? value, out HashSet<string> result)
    {
        result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(value)) return false;
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            result.Add(part);
        return result.Count > 0;
    }

    private static bool IsVersionDirectory(string name) => IsVersionKey(name);

    private static Version? ParseVersion(string raw)
    {
        var text = raw.Trim();
        if (text.StartsWith('v') || text.StartsWith('V')) text = text[1..];
        // 游戏 Version.txt 形如 "1.7.4990 rev1069"，只取空白前的数字部分。
        var token = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? text;
        return Version.TryParse(token, out var version) ? version : null;
    }
}
