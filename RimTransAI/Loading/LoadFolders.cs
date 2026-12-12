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
    /// <summary>
    /// §3.1 单组目录决定：Layers 为最终加载顺序（已逆序、已过滤条件），SelectedKey 为命中的版本键
    /// （磁盘回退/无选中时为 null），Reason 说明来源，Warnings 收集规范化与条件诊断。
    /// </summary>
    public sealed record FolderDecision(
        IReadOnlyList<string> Layers,
        string? SelectedKey,
        string Reason,
        IReadOnlyList<string> Warnings);

    /// <summary>mod 根目录下的 LoadFolders.xml 路径（不存在返回 null）。</summary>
    public static string? PathFor(string modRoot)
    {
        var path = Path.Combine(modRoot, "LoadFolders.xml");
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// §3.1 只选一组的目录语义（对应官方 InitLoadFolders，而非打包用的 AllLoadFolders）：
    /// 优先含 build 的完整版本串精确匹配；其次可解析且 ≤ 当前版本的键按字符串降序取首组；
    /// 再 `default`；均未命中才回退磁盘目录。选中组内 li 逆序、条件并存取交、全滤空不二选。
    /// 仅 `/` 或 `\` 表示 Mod 根；其余相对路径必须落在 Mod 根内。
    /// </summary>
    public static FolderDecision SelectGroup(
        string modRoot,
        string gameVersion,
        ActiveProfile? profile = null,
        List<string>? diagnostics = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameVersion);
        var warnings = new List<string>();
        var root = Path.GetFullPath(modRoot);
        var current = ParseVersion(gameVersion);
        var fullVersion = NormalizeVersionText(gameVersion);
        var loadFoldersPath = PathFor(root);
        if (loadFoldersPath is null)
        {
            var fallback = DiskFallback(root, current, warnings);
            diagnostics?.AddRange(warnings);
            return fallback;
        }

        XDocument document;
        try
        {
            document = XDocument.Load(loadFoldersPath);
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException)
        {
            warnings.Add($"LoadFolders.xml 解析失败，按磁盘目录回退：{ex.Message}");
            var fallback = DiskFallback(root, current, warnings);
            diagnostics?.AddRange(warnings);
            return fallback;
        }

        // 同键按声明序合并（大小写不敏感）。
        var groups = new List<(string Key, List<XElement> Items)>();
        var indexByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in document.Root?.Elements() ?? Enumerable.Empty<XElement>())
        {
            var key = element.Name.LocalName.Trim();
            if (key.Length == 0) continue;
            if (!indexByKey.TryGetValue(key, out var index))
            {
                index = groups.Count;
                indexByKey[key] = index;
                groups.Add((key, new List<XElement>()));
            }
            groups[index].Items.Add(element);
        }

        if (groups.Count == 0)
        {
            warnings.Add("LoadFolders.xml 无任何组，按磁盘目录回退。");
            var fallback = DiskFallback(root, current, warnings);
            diagnostics?.AddRange(warnings);
            return fallback;
        }

        var effectiveProfile = profile ?? ActiveProfile.Unknown;
        var allowedGroups = groups
            .Where(g => ConditionsMatch(g.Items[0], effectiveProfile, warnings, $"组 `{g.Key}`"))
            .ToList();
        if (allowedGroups.Count == 0)
        {
            warnings.Add("LoadFolders.xml 所有组都被版本/条件过滤。");
            diagnostics?.AddRange(warnings);
            return new FolderDecision(Array.Empty<string>(), null, "none", warnings);
        }

        (string Key, List<XElement> Items)? selected = null;
        string reason = "";
        // 1) 含 build 的完整版本串精确匹配。
        var exact = allowedGroups.FirstOrDefault(g =>
            NormalizeVersionText(g.Key).Equals(fullVersion, StringComparison.OrdinalIgnoreCase));
        if (exact.Items is not null)
        {
            selected = exact;
            reason = "exact";
        }
        else
        {
            // 2) 可解析且 ≤ 当前版本的键：字符串降序取首组（不是数值序）。
            var compatible = allowedGroups
                .Select(g => (Group: g, Version: ParseVersion(g.Key)))
                .Where(x => x.Version is not null && current is not null && x.Version <= current)
                .OrderByDescending(x => x.Group.Key, StringComparer.Ordinal)
                .ToList();
            if (compatible.Count > 0)
            {
                selected = compatible[0].Group;
                reason = "version-string-desc";
            }
            else
            {
                var @default = allowedGroups.FirstOrDefault(g => g.Key.Equals("default", StringComparison.OrdinalIgnoreCase));
                if (@default.Items is not null)
                {
                    selected = @default;
                    reason = "default";
                }
            }
        }

        if (selected is null)
        {
            warnings.Add($"LoadFolders.xml 无兼容当前版本 {gameVersion} 的组，按磁盘目录回退。");
            var fallback = DiskFallback(root, current, warnings);
            diagnostics?.AddRange(warnings);
            return fallback;
        }

        var entries = new List<string>();
        foreach (var element in selected.Value.Items)
        {
            foreach (var li in element.Elements().Where(e => e.Name.LocalName == "li"))
            {
                if (!ConditionsMatch(li, effectiveProfile, warnings, "li")) continue;
                var value = (li.Value ?? string.Empty).Trim();
                if (value.Length > 0) entries.Add(value);
            }
        }
        entries.Reverse();

        var layers = new List<string>();
        foreach (var rel in entries)
        {
            var normalized = NormalizeRelativeFolder(rel);
            var combined = Path.GetFullPath(Path.Combine(
                root,
                normalized == "." ? string.Empty : normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsWithin(root, combined))
            {
                warnings.Add($"LoadFolders 条目越出 Mod 根，已跳过：`{rel}`。");
                continue;
            }
            if (layers.Contains(normalized, StringComparer.OrdinalIgnoreCase)) continue;
            layers.Add(normalized);
        }

        diagnostics?.AddRange(warnings);
        return new FolderDecision(layers, selected.Value.Key, reason, warnings);
    }

    private static FolderDecision DiskFallback(string root, Version? current, List<string> warnings)
    {
        var directories = Directory.Exists(root)
            ? Directory.EnumerateDirectories(root)
                .Select(d => Path.GetFileName(d) ?? d)
                .ToList()
            : new List<string>();
        var versioned = directories
            .Where(IsVersionKey)
            .Select(d => (Dir: d, Version: ParseVersion(d)))
            .Where(x => x.Version is not null)
            .ToList();
        var layers = new List<string>();
        if (current is not null)
        {
            var compatible = versioned.Where(x => x.Version! <= current).OrderByDescending(x => x.Version).ToList();
            if (compatible.Count > 0) layers.Add(compatible[0].Dir);
            else
            {
                var future = versioned.Where(x => x.Version! > current).OrderBy(x => x.Version).ToList();
                if (future.Count > 0) layers.Add(future[0].Dir);
            }
        }
        else
        {
            var any = versioned.OrderByDescending(x => x.Version).ToList();
            if (any.Count > 0) layers.Add(any[0].Dir);
        }
        var common = directories.FirstOrDefault(d => d.Equals("Common", StringComparison.OrdinalIgnoreCase));
        if (common is not null) layers.Add(common);
        layers.Add(".");
        return new FolderDecision(layers, null, "disk", warnings);
    }

    private static bool ConditionsMatch(XElement element, ActiveProfile profile, List<string> warnings, string label)
    {
        var ifModActive = Split(element.Attribute("IfModActive")?.Value);
        var ifModActiveAll = Split(element.Attribute("IfModActiveAll")?.Value);
        var ifModNotActive = Split(element.Attribute("IfModNotActive")?.Value);
        if (ifModActive.Count == 0 && ifModActiveAll.Count == 0 && ifModNotActive.Count == 0) return true;

        if (profile.State == ActiveState.Unknown)
        {
            warnings.Add($"活动 Mod 未知：{label} 的条件按 fail-open 保留，结果标记为不确定。");
            return true;
        }
        if (profile.State == ActiveState.KnownEmpty)
            return false;

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in profile.Mods)
        {
            if (mod.Id.Length > 0) ids.Add(mod.Id);
            if (mod.NoSuffixId.Length > 0) ids.Add(mod.NoSuffixId);
        }
        if (ifModActive.Count > 0 && !ifModActive.Any(ids.Contains)) return false;
        if (ifModActiveAll.Count > 0 && !ifModActiveAll.All(ids.Contains)) return false;
        if (ifModNotActive.Count > 0 && ifModNotActive.Any(ids.Contains)) return false;
        return true;
    }

    private static List<string> Split(string? value)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(value)) return result;
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (part.Length > 0) result.Add(part);
        return result;
    }

    private static string NormalizeVersionText(string raw)
    {
        var text = raw.Trim();
        if (text.StartsWith('v') || text.StartsWith('V')) text = text[1..];
        var token = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? text;
        return token.TrimEnd('.');
    }

    private static string NormalizeRelativeFolder(string rel)
    {
        var normalized = rel.Trim().Replace('\\', '/');
        normalized = normalized.TrimStart('/');
        normalized = normalized.TrimEnd('/');
        return normalized.Length == 0 ? "." : normalized;
    }

    private static bool IsWithin(string root, string candidate)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(root);
        if (candidate.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase)) return true;
        return candidate.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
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
