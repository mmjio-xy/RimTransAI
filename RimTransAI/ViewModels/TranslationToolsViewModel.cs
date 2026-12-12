using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RimTransAI.Loading;
using RimTransAI.Models;
using RimTransAI.Services;

namespace RimTransAI.ViewModels;

/// <summary>清理计划中的单个待写文件行。</summary>
public sealed record CleanupPlanFileRow(string RelativePath, int Characters);

/// <summary>旧工作簿迁移预览行。</summary>
public sealed record MigrationPreviewRow(string OldKey, string Kind, string Candidates);

/// <summary>
/// 翻译工具窗口（§10 清理计划 + §5 旧工作簿迁移预览）。
/// 清理写入是破坏性重建，必须先「生成计划」再显式「确认写入」；
/// 目标语言目录由用户选择，避免误改游戏安装目录。
/// </summary>
public partial class TranslationToolsViewModel : ViewModelBase
{
    private static readonly FilePickerFileType WorkbookFileType = new("Excel 工作簿")
    {
        Patterns = ["*.xlsx"],
    };

    private readonly AppConfig _config;
    private readonly Func<IReadOnlyList<string>> _getCurrentKeys;
    private readonly Func<IReadOnlyList<TranslationItem>> _getItems;
    private TranslationCleanupOutcome? _plan;
    private string? _legacyWorkbookPath;
    private IReadOnlyList<string> _legacyKeys = [];

    public Window? CurrentWindow { get; set; }

    [ObservableProperty] private string _language = "ChineseSimplified";
    [ObservableProperty] private string _targetLanguagePath = string.Empty;
    [ObservableProperty] private string _status = "先选择语言并生成清理计划；原位写入已禁用（B01），当前只提供只读预览。";
    [ObservableProperty] private string _planSummary = string.Empty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _waitingForApplyConfirm;
    [ObservableProperty] private string _migrationStatus = "选择旧工作簿后可预览迁移匹配（Unique / Multiple / Unmatched）。";
    [ObservableProperty] private string _migrationSummary = string.Empty;
    [ObservableProperty] private string _legacyFileName = string.Empty;
    [ObservableProperty] private string _exportDestination = string.Empty;
    [ObservableProperty] private bool _waitingForExportConfirm;
    [ObservableProperty] private string _generationDestination = string.Empty;
    [ObservableProperty] private bool _waitingForGenerationConfirm;
    [ObservableProperty] private string _generationSummary = string.Empty;
    [ObservableProperty] private string _generationStatus = "已绑定条目可隔离生成到全新目录；旧缓存无绑定条目会被拒绝。";

    public ObservableCollection<CleanupPlanFileRow> PlanFiles { get; } = [];
    public ObservableCollection<MigrationPreviewRow> MigrationRows { get; } = [];
    public ObservableCollection<GenerationFile> GenerationFiles { get; } = [];
    public ObservableCollection<string> GenerationProblems { get; } = [];

    public bool HasPlan => _plan is { Success: true };
    private IsolatedGenerationPlan? _generationPlan;
    public bool HasGenerationPlan => _generationPlan is { CanPublish: true };

    public TranslationToolsViewModel(
        AppConfig config,
        Func<IReadOnlyList<string>> getCurrentKeys,
        Func<IReadOnlyList<TranslationItem>>? getItems = null)
    {
        _config = config;
        _getCurrentKeys = getCurrentKeys;
        _getItems = getItems ?? (() => []);
    }

    [RelayCommand]
    private Task PlanDefInjectedAsync() => BuildPlanAsync(isDefInjected: true);

    [RelayCommand]
    private Task PlanKeyedAsync() => BuildPlanAsync(isDefInjected: false);

    private async Task BuildPlanAsync(bool isDefInjected)
    {
        if (IsBusy) return;
        if (string.IsNullOrWhiteSpace(Language))
        {
            Status = "语言不能为空。";
            return;
        }

        IsBusy = true;
        WaitingForApplyConfirm = false;
        Status = isDefInjected ? "正在生成 DefInjected 清理计划…" : "正在生成 Keyed 清理计划…";
        try
        {
            var language = Language.Trim();
            var outcome = await Task.Run(() => isDefInjected
                ? TranslationCleanupService.PlanDefInjected(_config, language)
                : TranslationCleanupService.PlanKeyed(_config, language));

            _plan = outcome;
            OnPropertyChanged(nameof(HasPlan));
            PlanFiles.Clear();
            if (!outcome.Success)
            {
                Status = $"清理计划失败：{outcome.FailureReason}";
                PlanSummary = string.Empty;
                return;
            }

            foreach (var file in outcome.Files.OrderBy(file => file.RelativePath, StringComparer.Ordinal))
            {
                PlanFiles.Add(new CleanupPlanFileRow(file.RelativePath, file.Content.Length));
            }

            var scope = isDefInjected ? "DefInjected" : "Keyed";
            PlanSummary =
                $"{scope} 计划：写入 {outcome.Files.Count} 个文件；" +
                $"诊断 {outcome.Diagnostics.Count} 条（尾部：{Tail(outcome.Diagnostics)}）。";
            Status = "计划已生成（只读预览）。原位写入已禁用（B01），请等待隔离生成流程（B11）。";
        }
        catch (Exception ex)
        {
            Status = $"生成清理计划失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task BrowseTargetDirectoryAsync()
    {
        if (CurrentWindow is null) return;
        var folders = await CurrentWindow.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择目标语言目录（其下应有 DefInjected / Keyed）",
            AllowMultiple = false,
        });
        var folder = folders.FirstOrDefault();
        if (folder is null) return;
        TargetLanguagePath = folder.Path.LocalPath;
        Status = $"目标语言目录：{TargetLanguagePath}";
    }

    [RelayCommand]
    private void RequestApply()
    {
        // B01 安全封口：旧 Apply 会递归删除语言目录，已不再可达；这里显式拒绝，不进入待确认态。
        WaitingForApplyConfirm = false;
        Status = "原位写入已禁用（B01）：必须等到 B11 的已验证计划与隔离发布流程，当前仅可查看只读计划。";
    }

    [RelayCommand]
    private void CancelApply()
    {
        WaitingForApplyConfirm = false;
        Status = "已取消写入。";
    }

    [RelayCommand]
    private async Task ConfirmApplyAsync()
    {
        WaitingForApplyConfirm = false;
        Status = "原位写入已禁用（B01）：旧清理入口会递归删除语言目录。请等待 B11 的隔离另存与独立回读。";
        await Task.CompletedTask;
    }

    /// <summary>B11 §6.1：选择“空父目录”，另存到其下唯一新子目录（禁止合并/覆盖）。</summary>
    [RelayCommand]
    private async Task BrowseExportDirectoryAsync()
    {
        if (CurrentWindow is null) return;
        var folders = await CurrentWindow.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择空父目录（将新建唯一子目录，不覆盖任何已有内容）",
            AllowMultiple = false,
        });
        var folder = folders.FirstOrDefault();
        if (folder is null) return;
        ExportDestination = Path.Combine(folder.Path.LocalPath, $"RimTransAI-export-{DateTime.Now:yyyyMMdd-HHmmss}");
        Status = $"另存目的（尚不存在）：{ExportDestination}";
    }

    [RelayCommand]
    private void RequestExport()
    {
        if (_plan is not { Success: true })
        {
            WaitingForExportConfirm = false;
            Status = "请先生成一个成功的清理计划，再另存。";
            return;
        }

        if (string.IsNullOrWhiteSpace(ExportDestination))
        {
            WaitingForExportConfirm = false;
            Status = "请先选择另存目的目录。";
            return;
        }

        WaitingForExportConfirm = true;
        Status = $"将在确认后另存到全新目录（不覆盖、不改原语言目录）：{ExportDestination}";
    }

    [RelayCommand]
    private void CancelExport() => WaitingForExportConfirm = false;

    [RelayCommand]
    private async Task ConfirmExportAsync()
    {
        if (!WaitingForExportConfirm) return;
        WaitingForExportConfirm = false;
        if (_plan is not { Success: true })
        {
            Status = "清理计划已失效，请重新生成。";
            return;
        }

        IsBusy = true;
        Status = "正在隔离另存（暂存 → 回读 → 无覆盖发布）…";
        try
        {
            var destination = ExportDestination;
            var exported = await Task.Run(() => TranslationCleanupService.ExportToNewDirectory(_plan, destination));
            Status = $"另存成功：{exported}（原语言目录未改动；未执行原位替换）。";
        }
        catch (Exception ex)
        {
            Status = $"另存失败（未发布任何半套结果）：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>B11 §6.2：按写投影规划隔离生成（确认前列出文件、元素与不可写原因）。</summary>
    [RelayCommand]
    private void PlanGeneration()
    {
        WaitingForGenerationConfirm = false;
        GenerationFiles.Clear();
        GenerationProblems.Clear();
        try
        {
            _generationPlan = IsolatedFileGenerator.Plan(_getItems(), Language.Trim());
            foreach (var file in _generationPlan.Files.OrderBy(file => file.RelativeFile, StringComparer.Ordinal))
            {
                GenerationFiles.Add(file);
            }

            foreach (var problem in _generationPlan.Problems)
            {
                GenerationProblems.Add(problem);
            }

            OnPropertyChanged(nameof(HasGenerationPlan));
            GenerationSummary =
                $"生成计划：{_generationPlan.Files.Count} 个元素；问题 {_generationPlan.Problems.Count} 条。" +
                (_generationPlan.CanPublish ? string.Empty : "存在不可写项，发布被拒绝。");
            GenerationStatus = "计划已生成（只读）。确认后只发布到全新目录。";
        }
        catch (Exception ex)
        {
            GenerationStatus = $"生成计划失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task BrowseGenerationDirectoryAsync()
    {
        if (CurrentWindow is null) return;
        var folders = await CurrentWindow.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择空父目录（将新建唯一子目录，不覆盖任何已有内容）",
            AllowMultiple = false,
        });
        var folder = folders.FirstOrDefault();
        if (folder is null) return;
        GenerationDestination = Path.Combine(folder.Path.LocalPath, $"RimTransAI-generated-{DateTime.Now:yyyyMMdd-HHmmss}");
        GenerationStatus = $"生成目的（尚不存在）：{GenerationDestination}";
    }

    [RelayCommand]
    private void RequestGeneration()
    {
        if (_generationPlan is not { CanPublish: true })
        {
            WaitingForGenerationConfirm = false;
            GenerationStatus = "请先生成可发布的计划（无问题项）再确认。";
            return;
        }

        if (string.IsNullOrWhiteSpace(GenerationDestination))
        {
            WaitingForGenerationConfirm = false;
            GenerationStatus = "请先选择生成目的目录。";
            return;
        }

        WaitingForGenerationConfirm = true;
        GenerationStatus = $"确认后发布到全新目录：{GenerationDestination}";
    }

    [RelayCommand]
    private void CancelGeneration() => WaitingForGenerationConfirm = false;

    [RelayCommand]
    private async Task ConfirmGenerationAsync()
    {
        if (!WaitingForGenerationConfirm) return;
        WaitingForGenerationConfirm = false;
        if (_generationPlan is not { CanPublish: true })
        {
            GenerationStatus = "计划已失效，请重新生成。";
            return;
        }

        IsBusy = true;
        GenerationStatus = "正在隔离生成（暂存 → 回读 → 无覆盖发布）…";
        try
        {
            var destination = GenerationDestination;
            await Task.Run(() =>
                IsolatedFileGenerator.GenerateToNewDirectory(_getItems(), destination, Language.Trim()));
            GenerationStatus = $"生成成功：{destination}（未改动原语言目录）。";
        }
        catch (Exception ex)
        {
            GenerationStatus = $"生成失败（未发布半套结果）：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task PickLegacyWorkbookAsync()
    {
        if (CurrentWindow is null) return;
        var files = await CurrentWindow.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择旧翻译工作簿",
            AllowMultiple = false,
            FileTypeFilter = [WorkbookFileType],
        });
        var file = files.FirstOrDefault();
        if (file is null) return;

        _legacyWorkbookPath = file.Path.LocalPath;
        LegacyFileName = Path.GetFileName(_legacyWorkbookPath);
        MigrationStatus = "正在读取旧工作簿…";
        try
        {
            _legacyKeys = await TranslationKeyMigrationService.ReadLegacyKeysAsync(_legacyWorkbookPath);
            BuildMigrationPreview();
        }
        catch (Exception ex)
        {
            MigrationStatus = $"读取旧工作簿失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private void RefreshMigrationPreview() => BuildMigrationPreview();

    private void BuildMigrationPreview()
    {
        MigrationRows.Clear();
        if (_legacyKeys.Count == 0)
        {
            MigrationSummary = string.Empty;
            MigrationStatus = "旧工作簿没有可读取的 Key 列（需要 Translations 工作表与 Key 列）。";
            return;
        }

        var currentKeys = _getCurrentKeys();
        if (currentKeys.Count == 0)
        {
            MigrationSummary = $"旧工作簿共 {_legacyKeys.Count} 个 Key；当前没有已加载的翻译条目，无法匹配。";
            MigrationStatus = "请先在主界面加载某个 Mod 的翻译条目，再刷新预览。";
            return;
        }

        var preview = TranslationKeyMigrationService.Preview(_legacyKeys, currentKeys);
        foreach (var entry in preview.Entries.OrderBy(entry => entry.OldKey, StringComparer.Ordinal))
        {
            MigrationRows.Add(new MigrationPreviewRow(
                entry.OldKey,
                entry.Kind switch
                {
                    MigrationMatchKind.Unique => "唯一",
                    MigrationMatchKind.Equivalent => "等价",
                    MigrationMatchKind.Multiple => "多重",
                    _ => "未匹配",
                },
                string.Join("；", entry.Candidates)));
        }

        MigrationSummary =
            $"旧键 {_legacyKeys.Count}：唯一 {preview.UniqueCount}，等价 {preview.EquivalentCount}，" +
            $"多重 {preview.MultipleCount}，未匹配 {preview.UnmatchedCount}。" +
            "唯一/等价需人工确认后才可复用译文；多重/未匹配需人工处理（预览阶段不改动任何文件）。";
        MigrationStatus = $"已与当前 {currentKeys.Count} 个新键比较。";
    }

    [RelayCommand]
    private void CloseWindow() => CurrentWindow?.Close();

    private static string Tail(IReadOnlyList<string> diagnostics)
    {
        if (diagnostics.Count == 0) return "无";
        return diagnostics[^1];
    }
}
