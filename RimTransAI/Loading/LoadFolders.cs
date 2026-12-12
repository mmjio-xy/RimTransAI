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
    /// 选择 `<v>` 列表：先精确匹配 major.minor（1.7 → 1.7.x），否则取不高于当前版本的最大版本键。
    /// 未找到任何适用列表时返回 null。
    /// </summary>
    public static IReadOnlyList<string>? SelectVersionList(XDocument loadFolders, string gameVersion, IReadOnlySet<string>? activeMods = null)
    {
        ArgumentNullException.ThrowIfNull(loadFolders);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameVersion);
        var current = ParseVersion(gameVersion) ?? throw new ArgumentException($"无法解析版本号: {gameVersion}", nameof(gameVersion));

        var lists = (loadFolders.Root?.Elements() ?? Enumerable.Empty<XElement>())
            .Where(e => IsVersionKey(e.Name.LocalName))
            .Select(e => (Key: e.Name.LocalName.TrimStart('v', 'V'), Element: e, Version: ParseVersion(e.Name.LocalName)))
            .Where(x => x.Version is not null)
            .ToArray();

        var exact = lists.FirstOrDefault(x => x.Version!.Major == current.Major && x.Version.Minor == current.Minor);
        var chosen = exact.Element ?? lists
            .Where(x => x.Version! < current && x.Version!.Major == current.Major && x.Version.Minor <= current.Minor)
            .OrderByDescending(x => x.Version)
            .FirstOrDefault().Element;
        if (chosen is null) return null;

        var mods = activeMods ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 版本元素自身也可能带 IfModActive/IfModNotActive：条件不满足时整组不可用（§3.2）。
        if (!IsActive(chosen, mods) || HasInactiveConditional(chosen, mods)) return Array.Empty<string>();

        var entries = chosen.Elements().Where(e => e.Name.LocalName == "li")
            .Where(e => IsActive(e, mods) && !HasInactiveConditional(e, mods))
            .Select(e => (e.Value ?? string.Empty).Trim())
            .Where(s => s.Length > 0)
            .ToArray();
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
