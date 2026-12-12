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

public static class LanguageResolver
{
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
