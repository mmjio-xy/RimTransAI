using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MiniExcelLibs;

namespace RimTransAI.Services;

/// <summary>旧工作簿 Key → 新键空间的迁移匹配类别。</summary>
public enum MigrationMatchKind
{
    /// <summary>恰好匹配一个新键（直接复用译文）。</summary>
    Unique,

    /// <summary>归一化后恰好匹配一个新键（形式等价，需确认后复用译文）。</summary>
    Equivalent,

    /// <summary>归一化后匹配多个新键（需人工选择）。</summary>
    Multiple,

    /// <summary>新旧键空间都无法匹配（保留旧译文待人工处理）。</summary>
    Unmatched,
}

/// <summary>单个旧键的迁移匹配结果。</summary>
public sealed record MigrationEntry(
    string OldKey,
    MigrationMatchKind Kind,
    IReadOnlyList<string> Candidates,
    string? Text = null)
{
    /// <summary>可确认复用的唯一新键；等价与歧义条目为空，必须人工处理。</summary>
    public string? NewKey => Kind switch
    {
        MigrationMatchKind.Unique => Candidates.SingleOrDefault(),
        _ => null,
    };
}

/// <summary>旧工作簿迁移预览（§5：旧 Key 保留，预览 Unique/Multiple/Unmatched）。</summary>
public sealed record MigrationPreview(IReadOnlyList<MigrationEntry> Entries)
{
    public int UniqueCount => Entries.Count(entry => entry.Kind == MigrationMatchKind.Unique);

    public int EquivalentCount => Entries.Count(entry => entry.Kind == MigrationMatchKind.Equivalent);

    public int MultipleCount => Entries.Count(entry => entry.Kind == MigrationMatchKind.Multiple);

    public int UnmatchedCount => Entries.Count(entry => entry.Kind == MigrationMatchKind.Unmatched);
}

/// <summary>
/// 旧工作簿（上一代 RIMTRANS/TM 项目导出的 Excel）到新键空间的迁移预览。
/// 旧译文不丢失：Unmatched 条目保留旧 Key 与原文，由人工处理。
/// </summary>
public static class TranslationKeyMigrationService
{
    /// <summary>
    /// 以旧键集合对照新键集合生成迁移预览：先按原始键精确匹配，再按官方两代格式归一化匹配。
    /// </summary>
    public static MigrationPreview Preview(IEnumerable<string> oldKeys, IEnumerable<string> newKeys)
    {
        ArgumentNullException.ThrowIfNull(oldKeys);
        ArgumentNullException.ThrowIfNull(newKeys);

        var newKeyList = newKeys.Where(key => !string.IsNullOrWhiteSpace(key)).ToList();
        var exactIndex = newKeyList
            .GroupBy(key => key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        var normalizedIndex = newKeyList
            .GroupBy(ScanAcceptanceService.NormalizeKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);

        var entries = new List<MigrationEntry>();
        foreach (var oldKey in oldKeys.Distinct(StringComparer.Ordinal))
        {
            if (exactIndex.TryGetValue(oldKey, out var exact))
            {
                entries.Add(new MigrationEntry(
                    oldKey,
                    exact.Count == 1 ? MigrationMatchKind.Unique : MigrationMatchKind.Multiple,
                    exact.ToArray()));
                continue;
            }

            if (normalizedIndex.TryGetValue(ScanAcceptanceService.NormalizeKey(oldKey), out var normalized))
            {
                entries.Add(new MigrationEntry(
                    oldKey,
                    normalized.Count == 1 ? MigrationMatchKind.Equivalent : MigrationMatchKind.Multiple,
                    normalized.ToArray()));
                continue;
            }

            entries.Add(new MigrationEntry(oldKey, MigrationMatchKind.Unmatched, []));
        }

        return new MigrationPreview(entries);
    }

    /// <summary>
    /// B10：带译文与多对一拦截的迁移预览。两个旧键指向同一新键时一律降级为 Multiple，
    /// 不允许自动合并（§4.4 多对一拦截）。
    /// </summary>
    public static MigrationPreview Preview(
        IEnumerable<(string Key, string Text)> legacyRows,
        IEnumerable<string> newKeys)
    {
        ArgumentNullException.ThrowIfNull(legacyRows);
        var preview = Preview(legacyRows.Select(row => row.Key), newKeys);
        var rowsByKey = legacyRows
            .GroupBy(row => row.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Text, StringComparer.Ordinal);

        var claimedKeys = new Dictionary<string, int>(StringComparer.Ordinal);
        var upgraded = new List<MigrationEntry>();
        foreach (var entry in preview.Entries)
        {
            var text = rowsByKey.GetValueOrDefault(entry.OldKey, string.Empty);
            if (entry.Kind is MigrationMatchKind.Unique or MigrationMatchKind.Equivalent)
            {
                var newKey = entry.Candidates.Single();
                claimedKeys[newKey] = claimedKeys.GetValueOrDefault(newKey) + 1;
                var multiToOne = claimedKeys[newKey] > 1;
                upgraded.Add(new MigrationEntry(
                    entry.OldKey,
                    multiToOne ? MigrationMatchKind.Multiple : entry.Kind,
                    entry.Candidates,
                    text));
            }
            else
            {
                upgraded.Add(new MigrationEntry(entry.OldKey, entry.Kind, entry.Candidates, text));
            }
        }

        return new MigrationPreview(upgraded);
    }

    /// <summary>
    /// 只把人工接受、且能唯一映射的旧译文写入新工作簿：Key、译文两列；歧义/未匹配不写。
    /// </summary>
    public static void SaveConfirmed(
        MigrationPreview preview,
        IEnumerable<string> acceptedOldKeys,
        string outputPath)
    {
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(acceptedOldKeys);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        var accepted = acceptedOldKeys.ToHashSet(StringComparer.Ordinal);
        var table = new System.Data.DataTable(TranslationExcelService.SheetName);
        table.Columns.Add(TranslationExcelService.KeyColumn, typeof(string));
        table.Columns.Add(TranslationExcelService.TranslatedTextColumn, typeof(string));
        foreach (var entry in preview.Entries
                     .Where(entry => accepted.Contains(entry.OldKey))
                     .Where(entry => entry.Kind is MigrationMatchKind.Unique or MigrationMatchKind.Equivalent))
        {
            table.Rows.Add(entry.NewKey, entry.Text ?? string.Empty);
        }

        var directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        MiniExcel.SaveAs(
            outputPath,
            table,
            printHeader: true,
            sheetName: TranslationExcelService.SheetName,
            excelType: ExcelType.XLSX,
            overwriteFile: true);
    }

    /// <summary>
    /// 从旧工作簿（Translations 工作表，至少含 Key 列）读取旧键；文件不存在或格式不符时返回空。
    /// </summary>
    public static async Task<IReadOnlyList<string>> ReadLegacyKeysAsync(
        string workbookPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workbookPath);
        if (!File.Exists(workbookPath))
        {
            return [];
        }

        try
        {
            var columns = MiniExcel.GetColumns(
                workbookPath,
                useHeaderRow: true,
                sheetName: TranslationExcelService.SheetName,
                excelType: ExcelType.XLSX,
                startCell: "A1",
                configuration: null);
            if (columns is null ||
                !columns.Contains(TranslationExcelService.KeyColumn, StringComparer.Ordinal))
            {
                return [];
            }

            var rows = await MiniExcel.QueryAsync(
                workbookPath,
                useHeaderRow: true,
                sheetName: TranslationExcelService.SheetName,
                excelType: ExcelType.XLSX,
                startCell: "A1",
                configuration: null,
                cancellationToken: cancellationToken);

            var keys = new List<string>();
            foreach (var row in rows ?? [])
            {
                if (row is not IDictionary<string, object> values)
                {
                    continue;
                }

                if (values.TryGetValue(TranslationExcelService.KeyColumn, out var value) &&
                    value is not null)
                {
                    var key = Convert.ToString(value);
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        keys.Add(key);
                    }
                }
            }

            return keys;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            return [];
        }
    }
}
