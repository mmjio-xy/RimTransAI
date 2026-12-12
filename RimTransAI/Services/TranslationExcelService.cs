using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using MiniExcelLibs;
using RimTransAI.Models;

namespace RimTransAI.Services;

public sealed record TranslationExcelRow(
    string InternalId,
    string Version,
    string Key,
    string OriginalText,
    string TranslatedText);

public sealed record TranslationExcelUpdate(
    TranslationItem Item,
    string TranslatedText);

/// <summary>
/// 导出的范围快照（B10）：行 ID 集合 + 是否全量 + 摘要。导入时以范围回读校验，
/// 缺行默认保留——“缺行=删除”只在全量导出且清单证明一致时才允许。
/// </summary>
public sealed class ExportScope
{
    private readonly Dictionary<string, TranslationItem> _snapshot = new(StringComparer.Ordinal);

    private ExportScope(IReadOnlyList<string> rowIds, bool isFullScope, string digest)
    {
        RowIds = rowIds;
        IsFullScope = isFullScope;
        Digest = digest;
    }

    public IReadOnlyList<string> RowIds { get; }

    public bool IsFullScope { get; }

    public string Digest { get; }

    public static ExportScope ForItems(IEnumerable<TranslationItem> items, bool isFullScope)
    {
        ArgumentNullException.ThrowIfNull(items);
        var snapshot = new Dictionary<string, TranslationItem>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            snapshot[TranslationExcelService.CreateRowId(item)] = item;
        }

        var ids = snapshot.Keys.OrderBy(id => id, StringComparer.Ordinal).ToArray();
        var digest = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', ids))));
        var scope = new ExportScope(ids, isFullScope, digest);
        foreach (var pair in snapshot)
        {
            scope._snapshot[pair.Key] = pair.Value;
        }

        return scope;
    }

    public TranslationItem? Find(string rowId) => _snapshot.GetValueOrDefault(rowId);

    public bool Contains(string rowId) => _snapshot.ContainsKey(rowId);
}

/// <summary>导入校验结果（B10）：严格拒绝未知/重复/约束列变化；缺行只报告不默认删除。</summary>
public sealed record TranslationExcelValidation(
    IReadOnlyList<TranslationExcelRow> Rows,
    IReadOnlyList<string> UnknownRowIds,
    IReadOnlyList<string> DuplicateRowIds,
    IReadOnlyList<string> ChangedRowIds,
    IReadOnlyList<string> MissingRowIds,
    bool HasFullScopeProof,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Notes)
{
    public bool CanApply => Errors.Count == 0;
}

public sealed class TranslationExcelImportPreview
{
    public IReadOnlyList<TranslationExcelRow> Rows { get; init; } = [];
    public IReadOnlyList<TranslationExcelUpdate> MatchedItems { get; init; } = [];
    public IReadOnlyList<TranslationExcelUpdate> Updates { get; init; } = [];
    public IReadOnlyList<TranslationItem> DeletedItems { get; init; } = [];
    public IReadOnlyList<string> Errors { get; init; } = [];
    public IReadOnlyList<string> Notes { get; init; } = [];
    public int UnchangedCount { get; init; }
    public bool CanApply => Errors.Count == 0;
}

public sealed class TranslationExcelService
{
    public const string SheetName = "Translations";
    public const string InternalIdColumn = "_RowId";
    public const string VersionColumn = "版本";
    public const string KeyColumn = "Key";
    public const string OriginalTextColumn = "原文";
    public const string TranslatedTextColumn = "译文";
    public const string MarkersColumn = "标记";

    private static readonly string[] RequiredColumns =
        [InternalIdColumn, VersionColumn, KeyColumn, OriginalTextColumn, TranslatedTextColumn];

    public async Task ExportAsync(
        string filePath,
        IEnumerable<TranslationItem> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(items);

        await SaveExportAsync(filePath, items.Where(item => !item.IsExcluded), cancellationToken);
    }

    /// <summary>按范围快照导出，并写配套清单（摘要/全量标记），供导入时做范围证明。</summary>
    public async Task ExportAsync(
        string filePath,
        ExportScope scope,
        IEnumerable<TranslationItem> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(items);

        var selected = items
            .Where(item => !item.IsExcluded)
            .Where(item => scope.Contains(CreateRowId(item)))
            .ToList();
        await SaveExportAsync(filePath, selected, cancellationToken);
        await File.WriteAllTextAsync(
            ManifestPath(filePath),
            $"RimTransAIExportScope v1\n{scope.Digest}\n{(scope.IsFullScope ? "full" : "subset")}\n{scope.RowIds.Count}\n",
            cancellationToken);
    }

    private static async Task SaveExportAsync(
        string filePath,
        IEnumerable<TranslationItem> items,
        CancellationToken cancellationToken)
    {
        var table = CreateExportTable(items.Where(item => !item.IsExcluded));
        var isEmpty = table.Rows.Count == 0;
        if (isEmpty)
        {
            table.Rows.Add(
                string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
        }
        await MiniExcel.SaveAsAsync(
            filePath,
            table,
            printHeader: true,
            sheetName: SheetName,
            excelType: ExcelType.XLSX,
            configuration: null,
            overwriteFile: true,
            cancellationToken: cancellationToken);
        if (isEmpty)
        {
            RemoveDataRows(filePath, table.Columns.Count);
        }
        HideInternalIdColumn(filePath);
    }

    public async Task<TranslationExcelImportPreview> CreateImportPreviewAsync(
        string filePath,
        IReadOnlyList<TranslationItem> currentScopeItems,
        CancellationToken cancellationToken = default)
        => await CreateImportPreviewAsync(
            filePath,
            ExportScope.ForItems(currentScopeItems, isFullScope: false),
            cancellationToken);

    public async Task<TranslationExcelImportPreview> CreateImportPreviewAsync(
        string filePath,
        ExportScope scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(scope);

        var validation = await ValidateImportAsync(filePath, scope, cancellationToken);
        if (!validation.CanApply)
        {
            return new TranslationExcelImportPreview
            {
                Rows = validation.Rows,
                Errors = validation.Errors,
                Notes = validation.Notes
            };
        }

        return BuildPreview(validation, scope);
    }

    /// <summary>严格导入校验：缺列、未知/重复行、约束列被改都拒绝；缺行只报告，是否删除由范围证明决定。</summary>
    public async Task<TranslationExcelValidation> ValidateImportAsync(
        string filePath,
        ExportScope scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(scope);

        if (!File.Exists(filePath))
        {
            return ValidationError("Excel 文件不存在。");
        }

        try
        {
            List<string> columns;
            try
            {
                columns = MiniExcel.GetColumns(
                    filePath,
                    useHeaderRow: true,
                    sheetName: SheetName,
                    excelType: ExcelType.XLSX,
                    startCell: "A1",
                    configuration: null).ToList();
            }
            catch (ArgumentNullException)
            {
                // 仅保留表头的工作表在部分 MiniExcel 版本里会以 ArgumentNullException("source")
                // 表示空数据源；按空工作簿处理（删除全部行的有效输入）。
                columns = RequiredColumns.ToList();
            }
            var missingColumns = RequiredColumns
                .Where(required => !columns.Contains(required, StringComparer.Ordinal))
                .ToArray();
            if (missingColumns.Length > 0)
            {
                return ValidationError($"表格缺少必要列：{string.Join("、", missingColumns)}。");
            }

            var rows = await ReadRowsAsync(filePath, cancellationToken);
            return BuildValidation(rows, scope, TryReadManifest(filePath));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            return ValidationError($"Excel 文件读取失败：{ex.Message}");
        }
    }

    private static async Task<IReadOnlyList<TranslationExcelRow>> ReadRowsAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        try
        {
            var query = await MiniExcel.QueryAsync(
                filePath,
                useHeaderRow: true,
                sheetName: SheetName,
                excelType: ExcelType.XLSX,
                startCell: "A1",
                configuration: null,
                cancellationToken: cancellationToken);
            return (query?.Select(ReadRow) ?? []).ToList();
        }
        catch (ArgumentNullException)
        {
            // MiniExcel 对仅保留表头的工作表返回空源（ParamName 随版本可能为空或 source）；
            // 这是“删除全部行”的有效输入，而不是读取失败。
            return [];
        }
    }

    public void ApplyImport(TranslationExcelImportPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (!preview.CanApply)
        {
            throw new InvalidOperationException("导入预览包含错误，不能应用。");
        }

        foreach (var update in preview.MatchedItems)
        {
            update.Item.IsExcluded = false;
            update.Item.TranslatedText = update.TranslatedText;
            update.Item.Status = string.IsNullOrWhiteSpace(update.TranslatedText)
                ? "未翻译"
                : "已翻译";
        }

        foreach (var item in preview.DeletedItems)
        {
            item.IsExcluded = true;
        }
    }

    private static DataTable CreateExportTable(IEnumerable<TranslationItem> items)
    {
        var table = new DataTable(SheetName);
        foreach (var column in RequiredColumns)
        {
            table.Columns.Add(column, typeof(string));
        }
        table.Columns.Add(MarkersColumn, typeof(string));

        foreach (var item in items)
        {
            table.Rows.Add(
                CreateRowId(item),
                item.Version ?? string.Empty,
                item.Key ?? string.Empty,
                item.OriginalText ?? string.Empty,
                item.TranslatedText ?? string.Empty,
                string.Join(", ", item.Markers));
        }

        return table;
    }

    private static TranslationExcelValidation BuildValidation(
        IReadOnlyList<TranslationExcelRow> rows,
        ExportScope scope,
        ExportScopeManifest? manifest)
    {
        var errors = new List<string>();
        var notes = new List<string>();
        var importedGroups = rows.GroupBy(row => row.InternalId, StringComparer.Ordinal).ToList();

        var duplicateRowIds = importedGroups
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();
        if (duplicateRowIds.Count > 0)
        {
            errors.Add($"导入表格中存在 {duplicateRowIds.Count} 组重复的内部行标识。");
        }

        var unknownRowIds = importedGroups
            .Where(group => !scope.Contains(group.Key))
            .Select(group => group.Key)
            .ToList();
        if (unknownRowIds.Count > 0)
        {
            errors.Add($"有 {unknownRowIds.Count} 行不属于本次导出的范围（行与当前 Mod 或版本过滤结果不一致）。");
        }

        var changedRowIds = importedGroups
            .Where(group => group.Count() == 1 && scope.Contains(group.Key))
            .Select(group => new { Row = group.First(), Item = scope.Find(group.Key) })
            .Where(entry => entry.Item is not null && (
                !string.Equals(entry.Row.Version, entry.Item.Version, StringComparison.Ordinal) ||
                !string.Equals(entry.Row.Key, entry.Item.Key, StringComparison.Ordinal) ||
                !string.Equals(entry.Row.OriginalText, entry.Item.OriginalText, StringComparison.Ordinal)))
            .Select(entry => entry.Row.InternalId)
            .ToList();
        if (changedRowIds.Count > 0)
        {
            errors.Add($"有 {changedRowIds.Count} 行修改了版本、Key 或原文，无法导入。");
        }

        var importedIds = importedGroups.Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var missingRowIds = scope.RowIds.Where(id => !importedIds.Contains(id)).ToList();
        var hasFullScopeProof =
            manifest is not null &&
            manifest.IsFullScope &&
            string.Equals(manifest.Digest, scope.Digest, StringComparison.Ordinal) &&
            scope.IsFullScope;
        if (missingRowIds.Count > 0 && !hasFullScopeProof)
        {
            notes.Add($"有 {missingRowIds.Count} 行不在工作簿中；未启用全量范围证明，按“缺行保留”处理。");
        }

        return new TranslationExcelValidation(
            rows,
            unknownRowIds,
            duplicateRowIds,
            changedRowIds,
            missingRowIds,
            hasFullScopeProof,
            errors,
            notes);
    }

    private static TranslationExcelImportPreview BuildPreview(
        TranslationExcelValidation validation,
        ExportScope scope)
    {
        var rows = validation.Rows;
        var importedGroups = rows.GroupBy(row => row.InternalId, StringComparer.Ordinal).ToList();
        var updates = new List<TranslationExcelUpdate>();
        var matchedItems = new List<TranslationExcelUpdate>();
        var importedIds = new HashSet<string>(StringComparer.Ordinal);
        var unchangedCount = 0;
        foreach (var group in importedGroups)
        {
            var row = group.Single();
            var item = scope.Find(group.Key)!;
            importedIds.Add(group.Key);
            var matchedItem = new TranslationExcelUpdate(item, row.TranslatedText);
            matchedItems.Add(matchedItem);
            if (string.Equals(item.TranslatedText, row.TranslatedText, StringComparison.Ordinal))
            {
                unchangedCount++;
            }
            else
            {
                updates.Add(matchedItem);
            }
        }

        // B10：缺行默认保留；“缺行=删除”只在全量导出且清单摘要一致时成立。
        var deletedItems = validation.HasFullScopeProof
            ? validation.MissingRowIds
                .Select(scope.Find)
                .Where(item => item is not null && !item.IsExcluded)
                .Select(item => item!)
                .ToList()
            : [];

        return new TranslationExcelImportPreview
        {
            Rows = rows,
            MatchedItems = matchedItems,
            Updates = updates,
            DeletedItems = deletedItems,
            UnchangedCount = unchangedCount,
            Notes = validation.Notes
        };
    }

    private static TranslationExcelRow ReadRow(object row)
    {
        if (row is not IDictionary<string, object> values)
        {
            throw new InvalidDataException("Excel 行格式无法识别。");
        }

        return new TranslationExcelRow(
            CellText(values, InternalIdColumn),
            CellText(values, VersionColumn),
            CellText(values, KeyColumn),
            CellText(values, OriginalTextColumn),
            CellText(values, TranslatedTextColumn));
    }

    private static string CellText(IDictionary<string, object> row, string columnName) =>
        !row.TryGetValue(columnName, out var value) || value == null
            ? string.Empty
            : Convert.ToString(value) ?? string.Empty;

    public static string CreateRowId(TranslationItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var value = string.Join(
            '\n',
            item.Version ?? string.Empty,
            item.Key ?? string.Empty,
            item.OriginalText ?? string.Empty,
            NormalizePath(item.FilePath),
            item.DefType ?? string.Empty,
            item.ExtractionReasonCode ?? string.Empty,
            item.ExtractionSourceContext ?? string.Empty,
            item.IsListReplacement.ToString());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private static TranslationExcelValidation ValidationError(string error) =>
        new([], [], [], [], [], false, [error], []);

    private sealed record ExportScopeManifest(string Digest, bool IsFullScope);

    private static string ManifestPath(string filePath) => filePath + ".scope";

    private static ExportScopeManifest? TryReadManifest(string filePath)
    {
        var manifestPath = ManifestPath(filePath);
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        try
        {
            var lines = File.ReadAllLines(manifestPath);
            if (lines.Length < 3 || !string.Equals(lines[0], "RimTransAIExportScope v1", StringComparison.Ordinal))
            {
                return null;
            }

            return new ExportScopeManifest(lines[1], string.Equals(lines[2], "full", StringComparison.Ordinal));
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static bool IsHeaderOnlyWorksheet(string filePath)
    {
        var sheetNames = MiniExcel.GetSheetNames(filePath);
        var sheetIndex = sheetNames.FindIndex(name =>
            string.Equals(name, SheetName, StringComparison.Ordinal));
        if (sheetIndex < 0)
            return false;

        var dimensions = MiniExcel.GetSheetDimensions(filePath);
        if (sheetIndex >= dimensions.Count)
            return false;

        var columnCount = dimensions[sheetIndex].Columns.Count;
        return dimensions[sheetIndex].Rows.Count == 1 &&
            // 兼容旧工作簿（5 列）与新版本（5 列 + 标记列）。
            (columnCount == RequiredColumns.Length || columnCount == RequiredColumns.Length + 1);
    }

    private static string NormalizePath(string? path) =>
        (path ?? string.Empty)
        .Replace('\\', '/')
        .Trim()
        .ToUpperInvariant();

    private static void HideInternalIdColumn(string filePath)
    {
        using var archive = ZipFile.Open(filePath, ZipArchiveMode.Update);
        var entry = archive.GetEntry("xl/worksheets/sheet1.xml")
                    ?? throw new InvalidDataException("Excel 工作表结构无效。");
        XDocument document;
        using (var input = entry.Open())
        {
            document = XDocument.Load(input);
        }

        XNamespace spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var worksheet = document.Root ?? throw new InvalidDataException("Excel 工作表为空。");
        var columns = new XElement(
            spreadsheet + "cols",
            new XElement(
                spreadsheet + "col",
                new XAttribute("min", 1),
                new XAttribute("max", 1),
                new XAttribute("width", 2),
                new XAttribute("hidden", 1),
                new XAttribute("customWidth", 1)));
        var sheetData = worksheet.Element(spreadsheet + "sheetData")
                        ?? throw new InvalidDataException("Excel 工作表缺少数据区域。");
        sheetData.AddBeforeSelf(columns);

        entry.Delete();
        var replacement = archive.CreateEntry("xl/worksheets/sheet1.xml");
        using var output = replacement.Open();
        document.Save(output);
    }

    private static string ColumnLetter(int columnCount)
    {
        // Excel 列号转字母（1→A、26→Z、27→AA），用于仅表头工作表的 dimension。
        var letter = string.Empty;
        var number = columnCount;
        while (number > 0)
        {
            var modulo = (number - 1) % 26;
            letter = (char)('A' + modulo) + letter;
            number = (number - 1) / 26;
        }

        return letter;
    }

    private static void RemoveDataRows(string filePath, int columnCount)
    {
        using var archive = ZipFile.Open(filePath, ZipArchiveMode.Update);
        var entry = archive.GetEntry("xl/worksheets/sheet1.xml")
                    ?? throw new InvalidDataException("Excel 工作表结构无效。");
        XDocument document;
        using (var input = entry.Open())
        {
            document = XDocument.Load(input);
        }

        XNamespace spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        document.Descendants(spreadsheet + "row")
            .Where(row => (int?)row.Attribute("r") > 1)
            .Remove();
        document.Descendants(spreadsheet + "dimension")
            .Single()
            .SetAttributeValue("ref", $"A1:{ColumnLetter(columnCount)}1");

        entry.Delete();
        var replacement = archive.CreateEntry("xl/worksheets/sheet1.xml");
        using var output = replacement.Open();
        document.Save(output);
    }
}
