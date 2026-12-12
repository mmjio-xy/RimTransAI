using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RimTransAI.Loading;

/// <summary>
/// 复现语言选择顺序（流水线文档 §7.2）：目标语言优先，其次其它已安装语言，最后英语；
/// 若没有任何文件夹包含对应 languageFolder 数据，则对应 Mod 的翻译整体失效。
/// </summary>
public sealed record LanguageResolution(
    string RequestedLanguage,
    string? EffectiveLanguage,
    bool TranslationFolderFound,
    string? FolderPath);

/// <summary>§3.2 语言来源：包内某一加载层里的 `Languages/&lt;name&gt;/` 目录或 `&lt;name&gt;.tar` 精确语言包。</summary>
public sealed record LanguageSource(string ActualName, IResourceFileSystem FileSystem, bool FromArchive);

public static class LanguageResolver
{
    /// <summary>
    /// §3.2 在指定加载层内发现某语言来源：同层 `Languages/&lt;name&gt;.tar` 遮蔽 `Languages/&lt;name&gt;/`；
    /// 名称只接受精确名或官方打包形式的“精确名 (显示名)”后缀（官方语言包即此命名），
    /// 不自动匹配任意前缀、zip 或 `Languages.tar`。坏包隔离并继续其他包。
    /// </summary>
    public static IReadOnlyList<LanguageSource> DiscoverSources(
        string modRoot,
        string layerRelative,
        string language,
        string packageId = "",
        List<string>? diagnostics = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(language);
        var layerDir = layerRelative is "" or "." ? modRoot : Path.Combine(modRoot, layerRelative.Replace('/', Path.DirectorySeparatorChar));
        var languagesDir = Path.Combine(layerDir, "Languages");
        if (!Directory.Exists(languagesDir)) return [];

        var (actualName, archive, directory) = FindCandidate(languagesDir, language);
        if (actualName is null) return [];
        if (archive is not null)
        {
            try
            {
                return [new LanguageSource(actualName, new TarFileSystem(archive), FromArchive: true)];
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                diagnostics?.Add($"{packageId}: 语言包损坏，已隔离 `{archive}`：{ex.Message}");
                // 遮蔽规则：坏 tar 不回落到被它遮蔽的目录。
                return [];
            }
        }

        return directory is not null
            ? [new LanguageSource(actualName, new DiskFileSystem(directory), FromArchive: false)]
            : [];
    }

    private static (string? ActualName, string? Archive, string? Directory) FindCandidate(string languagesDir, string language)
    {
        var directArchive = Path.Combine(languagesDir, language + ".tar");
        var directDirectory = Path.Combine(languagesDir, language);
        if (File.Exists(directArchive)) return (language, directArchive, null);
        if (Directory.Exists(directDirectory)) return (language, null, directDirectory);

        // 官方语言包可带“ (显示名)”后缀，例如 `ChineseSimplified (简体中文).tar`。
        string? dirName = null;
        var names = Directory.EnumerateFileSystemEntries(languagesDir, "*", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .Where(name => name is not null)
            .Select(name => name!)
            .Where(name =>
            {
                var isArchive = name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase);
                var stem = isArchive ? name[..^4] : name;
                return StripDisplaySuffix(stem).Equals(language, StringComparison.OrdinalIgnoreCase);
            })
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (names.Count == 0) return (null, null, null);

        // 同名目录与 tar 并存时 tar 遮蔽目录（同一实际名优先取 tar）。
        var archiveName = names.FirstOrDefault(n => n.EndsWith(".tar", StringComparison.OrdinalIgnoreCase));
        if (archiveName is not null)
        {
            var stem = archiveName[..^4];
            return (stem, Path.Combine(languagesDir, archiveName), null);
        }
        dirName = names[0];
        return (dirName, null, Path.Combine(languagesDir, dirName));
    }

    private static string StripDisplaySuffix(string name)
    {
        var index = name.IndexOf(" (", StringComparison.Ordinal);
        return index > 0 && name.EndsWith(")", StringComparison.Ordinal) ? name[..index] : name;
    }

    /// <summary>
    /// 在候选语言目录中按顺序查找第一个存在 `Languages/&lt;language&gt;/&lt;languageFolder&gt;` 的 Mod 语言目录。
    /// <paramref name="candidateLanguages"/> 由调用方按"目标语言、其它安装语言、English"顺序准备。
    /// </summary>
    public static LanguageResolution Resolve(string modRoot, string languageFolder, IEnumerable<string> candidateLanguages)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(languageFolder);
        ArgumentNullException.ThrowIfNull(candidateLanguages);

        foreach (var language in candidateLanguages.Where(x => !string.IsNullOrWhiteSpace(x)))
        {
            var folder = Path.Combine(modRoot, "Languages", language, languageFolder);
            if (Directory.Exists(folder))
                return new LanguageResolution(language, language, true, folder);
        }

        // 目标语言不是英语且没有任何候选目录含该 languageFolder：翻译不会生效，但 LoadedLanguage
        // 仍会指向请求语言，这正是“游戏里还是英文、报告却显示已加载语言”的来源（§7.2）。
        var requested = candidateLanguages.FirstOrDefault() ?? "English";
        return new LanguageResolution(requested, null, false, null);
    }

    /// <summary>目标语言是英语时没有 Languages 文件夹，即“英语永远完整”。</summary>
    public static bool IsEnglish(string language) => string.Equals(language, "English", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 复现官方已安装语言的顺序（§7.2 的近似实现）：目标语言优先，其余按文件夹名排序
    /// （官方 `languages.SortBy(l => l.folderName)`），English 作为兜底排在最后。
    /// </summary>
    public static IReadOnlyList<string> OrderCandidates(string requested, IEnumerable<string> installed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requested);
        ArgumentNullException.ThrowIfNull(installed);

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string language)
        {
            if (!string.IsNullOrWhiteSpace(language) && seen.Add(language))
                result.Add(language);
        }

        Add(requested);
        foreach (var language in installed.Where(x => !IsEnglish(x)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            Add(language);
        if (installed.Any(IsEnglish))
            Add("English");

        return result;
    }
}
