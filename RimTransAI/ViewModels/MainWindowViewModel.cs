using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RimTransAI.Models;
using RimTransAI.Services;
using RimTransAI.Views;

namespace RimTransAI.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    private const string InitialLogMessage = "就绪。请先在设置页配置 Mod 来源目录。";
    private readonly ConfigService _configService;
    private readonly FileGeneratorService _fileGeneratorService;
    private readonly TranslationExcelService _translationExcelService;
    private readonly LlmService _llmService;
    private readonly ModParserService _modParserService;
    private readonly BatchingService _batchingService;
    private readonly ModInfoService _modInfoService;
    private readonly BackupService _backupService;
    private readonly WorkspaceService _workspaceService;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<MainWindowViewModel> _logger;

    private readonly Dictionary<string, List<TranslationItem>> _modItemsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<WorkspaceModItem> _allWorkspaceMods = [];

    private List<TranslationItem> _allItems = new();
    private string _currentModPath = string.Empty;
    private string? _currentPackageId;
    private string? _currentModName;
    private CancellationTokenSource? _translationCts;
    private readonly OperationLogBuffer _operationLogBuffer;

    [ObservableProperty] private bool _isTranslating;
    [ObservableProperty] private string _logOutput = InitialLogMessage;
    [ObservableProperty] private string _latestLogLine = InitialLogMessage;
    [ObservableProperty] private ModInfoViewModel? _modInfoViewModel;
    [ObservableProperty] private WorkspaceModItem? _selectedMod;
    [ObservableProperty] private string _modSearchText = string.Empty;
    [ObservableProperty] private int _modSearchModeIndex;
    [ObservableProperty] private string _currentDataState = "请选择中栏 Mod，并点击“加载翻译条目”。";
    [ObservableProperty] private bool _isTranslationTableReadOnly = true;
    [ObservableProperty] private bool _isCurrentModLoaded;
    [ObservableProperty] private bool _showOnlyMarked;
    [ObservableProperty] private bool _isSidebarCollapsed;
    [ObservableProperty] private int _statusFilterIndex;
    [ObservableProperty] private string _translationSearchText = string.Empty;

    partial void OnShowOnlyMarkedChanged(bool value) => ApplyFilter();
    partial void OnIsSidebarCollapsedChanged(bool value) => OnPropertyChanged(nameof(SidebarWidth));
    partial void OnTranslationSearchTextChanged(string value) => ApplyFilter();
    partial void OnModInfoViewModelChanged(ModInfoViewModel? value) => OnPropertyChanged(nameof(HasModInfo));
    partial void OnStatusFilterIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsAllStatusSelected));
        OnPropertyChanged(nameof(IsPendingStatusSelected));
        OnPropertyChanged(nameof(IsTranslatedStatusSelected));
        OnPropertyChanged(nameof(IsFailedStatusSelected));
        ApplyFilter();
    }

    /// <summary>侧栏宽度（折叠时为 0）。</summary>
    public GridLength SidebarWidth => IsSidebarCollapsed ? new GridLength(0) : new GridLength(240);

    // 状态筛选 chip 的选中态（0=全部，1=待翻译，2=已翻译，3=失败）。
    public bool IsAllStatusSelected => StatusFilterIndex == 0;
    public bool IsPendingStatusSelected => StatusFilterIndex == 1;
    public bool IsTranslatedStatusSelected => StatusFilterIndex == 2;
    public bool IsFailedStatusSelected => StatusFilterIndex == 3;

    // 统计与进度（基于 _allItems 中未排除的条目）。
    public int TotalCount => _allItems.Count(item => !item.IsExcluded);
    public int PendingCount => _allItems.Count(item => !item.IsExcluded && item.Status == "等待中");
    public int TranslatedCount => _allItems.Count(item => !item.IsExcluded && item.Status == "已翻译");
    public int FailedCount => _allItems.Count(item => !item.IsExcluded && item.Status == "失败");
    public double TranslationProgressPercent => TotalCount == 0 ? 0 : Math.Round((double)TranslatedCount * 100 / TotalCount, 0);
    public string TranslationProgressText => $"{TranslatedCount} / {TotalCount} {TranslationProgressPercent:0}%";
    public string TargetLanguageDisplay => _configService.CurrentConfig.TargetLanguage switch
    {
        "ChineseSimplified" or "zh-CN" or "Simplified" => "简体中文",
        "ChineseTraditional" or "zh-TW" or "Traditional" => "繁体中文",
        var value when !string.IsNullOrWhiteSpace(value) => value,
        _ => "简体中文"
    };
    public bool HasModInfo => ModInfoViewModel != null;

    [RelayCommand]
    private void SetStatusFilter(int index) => StatusFilterIndex = index;

    [RelayCommand]
    private void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

    private void RecomputeStats()
    {
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(PendingCount));
        OnPropertyChanged(nameof(TranslatedCount));
        OnPropertyChanged(nameof(FailedCount));
        OnPropertyChanged(nameof(TranslationProgressPercent));
        OnPropertyChanged(nameof(TranslationProgressText));
    }

    public ObservableCollection<TranslationItem> TranslationItems { get; } = new();
    public ObservableCollection<WorkspaceModItem> WorkspaceMods { get; } = new();
    public ReadOnlyObservableCollection<OperationLogEntry> OperationLogs => _operationLogBuffer.Entries;
    public string AppDisplayTitle { get; } = BuildAppDisplayTitle();

    private static string BuildAppDisplayTitle()
    {
        return $"RimTrans AI v{AppConfig.CurrentProgramVersion}";
    }

    partial void OnLogOutputChanged(string value)
    {
        LatestLogLine = value.Split(
                ['\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault() ?? value;
    }

    public MainWindowViewModel()
    {
        _loggerFactory = NullLoggerFactory.Instance;
        _logger = NullLogger<MainWindowViewModel>.Instance;
        _operationLogBuffer = new OperationLogBuffer(capacity: 500);
        var reflectionAnalyzer = new ReflectionAnalyzer();
        _configService = new ConfigService();
        _modParserService = new ModParserService(reflectionAnalyzer, _configService);
        _llmService = new LlmService();
        _fileGeneratorService = new FileGeneratorService();
        _translationExcelService = new TranslationExcelService();
        _batchingService = new BatchingService();
        _modInfoService = new ModInfoService();
        _backupService = new BackupService(_configService);
        _workspaceService = new WorkspaceService(_modInfoService, new IconCatalogService());

        InitializeCollections();
        LoadWorkspaceFromConfig();
    }

    public MainWindowViewModel(
        ModParserService modParserService,
        LlmService llmService,
        FileGeneratorService fileGeneratorService,
        TranslationExcelService translationExcelService,
        ConfigService configService,
        BatchingService batchingService,
        ModInfoService modInfoService,
        BackupService backupService,
        WorkspaceService workspaceService,
        ILoggerFactory loggerFactory,
        OperationLogBuffer operationLogBuffer)
    {
        _modParserService = modParserService;
        _llmService = llmService;
        _fileGeneratorService = fileGeneratorService;
        _translationExcelService = translationExcelService;
        _configService = configService;
        _batchingService = batchingService;
        _modInfoService = modInfoService;
        _backupService = backupService;
        _workspaceService = workspaceService;
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        _logger = _loggerFactory.CreateLogger<MainWindowViewModel>();
        _operationLogBuffer = operationLogBuffer ?? throw new ArgumentNullException(nameof(operationLogBuffer));

        InitializeCollections();
        LoadWorkspaceFromConfig();
    }

    private void InitializeCollections()
    {
        _operationLogBuffer.EntryAdded += OnOperationLogEntryAdded;
        _logger.LogUserInformation(InitialLogMessage);
        ModSearchModeIndex = 0;
    }

    private void OnOperationLogEntryAdded(object? sender, OperationLogEntry entry)
    {
        LatestLogLine = entry.Message;
    }

    partial void OnModSearchTextChanged(string value)
    {
        ApplyWorkspaceFilter();
    }

    partial void OnModSearchModeIndexChanged(int value)
    {
        ApplyWorkspaceFilter();
    }

    partial void OnSelectedModChanged(WorkspaceModItem? value)
    {
        OnPropertyChanged(nameof(CurrentModDisplayName));
        NotifyLoadActionStateChanged();

        if (value == null)
        {
            ShowEmptyDataState("请选择中栏 Mod，并点击“加载翻译条目”。");
            ModInfoViewModel = null;
            _currentModPath = string.Empty;
            _currentPackageId = null;
            _currentModName = null;
            return;
        }

        _currentModPath = value.ModPath;
        LoadModInfo(value.ModPath);

        if (_modItemsCache.TryGetValue(value.ModPath, out var cachedItems))
        {
            BindItems(cachedItems, editable: true, snapshotOnly: false);
            CurrentDataState = "已加载（缓存），可编辑。";
        }
        else
        {
            ShowEmptyDataState("当前 Mod 尚未加载翻译条目，请点击“加载翻译条目”。");
        }
    }

    public string CurrentModDisplayName => SelectedMod?.Name ?? "未选择";
    public bool HasSelectedModCache => SelectedMod != null && _modItemsCache.ContainsKey(SelectedMod.ModPath);
    public string LoadOrRefreshTranslationText => HasSelectedModCache ? "刷新翻译条目" : "加载翻译条目";

    private void NotifyLoadActionStateChanged()
    {
        OnPropertyChanged(nameof(HasSelectedModCache));
        OnPropertyChanged(nameof(LoadOrRefreshTranslationText));
    }

    [RelayCommand]
    private async Task OpenSettings()
    {
        var topLevel = Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            ? desktop.MainWindow
            : null;

        if (topLevel == null) return;

        var app = (App)Application.Current!;
        if (app.Services == null) return;

        var settingsVm = app.Services.GetRequiredService<SettingsViewModel>();

        var settingsWindow = new SettingsWindow
        {
            DataContext = settingsVm
        };

        await settingsWindow.ShowDialog(topLevel);
        LoadWorkspaceFromConfig();
        LogOutput += "\n设置已更新，来源列表已刷新。";
    }

    [RelayCommand]
    private async Task OpenExcelImportExport()
    {
        if (SelectedMod == null || !IsCurrentModLoaded || _allItems.Count == 0)
        {
            _logger.LogUserWarning("请先选择 Mod 并加载翻译条目，再使用 Excel 导入导出");
            return;
        }

        var owner = Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            ? desktop.MainWindow
            : null;
        if (owner == null)
            return;

        var scopeItems = _allItems.Where(item => !item.IsExcluded).ToList();
        var viewModel = new ExcelImportExportViewModel(
            _translationExcelService,
            TranslationItems.ToList(),
            scopeItems,
            SelectedMod.Name,
            _loggerFactory.CreateLogger<ExcelImportExportViewModel>());
        var window = new ExcelImportExportWindow
        {
            DataContext = viewModel
        };

        var confirmed = await window.ShowDialog<bool>(owner);
        if (!confirmed || viewModel.PreparedImport is not { CanApply: true } preview)
            return;

        _translationExcelService.ApplyImport(preview);
        ApplyFilter();
        SelectedMod.ItemCount = _allItems.Count(item => !item.IsExcluded);
        SelectedMod.Status = "Excel 已导入";
        CurrentDataState =
            $"Excel 已导入：更新 {preview.Updates.Count} 条，删除 {preview.DeletedItems.Count} 条，未变化 {preview.UnchangedCount} 条。";
        LogOutput = CurrentDataState;
        _logger.LogUserSuccess(
            "Excel 翻译表格已导入：更新 {UpdatedCount} 条，删除 {DeletedCount} 条，未变化 {UnchangedCount} 条",
            preview.Updates.Count,
            preview.DeletedItems.Count,
            preview.UnchangedCount);
    }

    [RelayCommand]
    private async Task OpenBackupManager()
    {
        if (SelectedMod == null)
        {
            LogOutput = "请先在中栏选择一个 Mod。";
            return;
        }

        var topLevel = Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            ? desktop.MainWindow
            : null;

        if (topLevel == null) return;

        var app = (App)Application.Current!;
        if (app.Services == null) return;

        var backupManagerVm = app.Services.GetRequiredService<BackupManagerViewModel>();
        backupManagerVm.CurrentModPath = SelectedMod.ModPath;
        backupManagerVm.CurrentPackageId = _currentPackageId ?? "";
        backupManagerVm.TargetLanguage = _configService.CurrentConfig.TargetLanguage;
        backupManagerVm.Refresh();

        var backupManagerWindow = new BackupManagerWindow
        {
            DataContext = backupManagerVm
        };

        backupManagerVm.CurrentWindow = backupManagerWindow;
        await backupManagerWindow.ShowDialog(topLevel);
    }

    [RelayCommand]
    private void RefreshWorkspace()
    {
        LoadWorkspaceFromConfig();
    }

    private void LoadWorkspaceFromConfig()
    {
        var previousPath = SelectedMod?.ModPath;

        _allWorkspaceMods.Clear();
        var configSources = _configService.CurrentConfig.ModSourceFolders ?? new List<ModSourceFolder>();
        var discoveredMods = _workspaceService.DiscoverModsFromSources(configSources);

        foreach (var mod in discoveredMods)
        {
            if (_modItemsCache.TryGetValue(mod.ModPath, out var cached))
            {
                mod.ItemCount = cached.Count;
                mod.Status = "已缓存";
            }

            _allWorkspaceMods.Add(mod);
        }

        if (_allWorkspaceMods.Count == 0)
        {
            WorkspaceMods.Clear();
            SelectedMod = null;
            LogOutput = "未发现 Mod。请在设置页添加有效的来源目录。";
            _logger.LogUserWarning("未发现 Mod，请在设置页添加有效的来源目录");
            return;
        }

        ApplyWorkspaceFilter(previousPath);

        LogOutput = $"已发现 {_allWorkspaceMods.Count} 个 Mod，可在中栏选择后手动加载翻译条目。";
        _logger.LogUserInformation("已发现 {ModCount} 个 Mod，可选择后加载翻译条目", _allWorkspaceMods.Count);
    }

    private void ApplyWorkspaceFilter(string? preferredPath = null)
    {
        var keyword = ModSearchText.Trim();
        IEnumerable<WorkspaceModItem> filtered = _allWorkspaceMods;

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            filtered = ModSearchModeIndex == 1
                ? filtered.Where(x => (x.PackageId ?? string.Empty).Contains(keyword, StringComparison.OrdinalIgnoreCase))
                : filtered.Where(x => (x.Name ?? string.Empty).Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        var filteredList = filtered.ToList();
        WorkspaceMods.Clear();
        foreach (var mod in filteredList)
        {
            WorkspaceMods.Add(mod);
        }

        if (WorkspaceMods.Count == 0)
        {
            return;
        }

        var targetPath = preferredPath ?? SelectedMod?.ModPath;
        var target = !string.IsNullOrWhiteSpace(targetPath)
            ? WorkspaceMods.FirstOrDefault(x => string.Equals(x.ModPath, targetPath, StringComparison.OrdinalIgnoreCase))
            : null;

        if (target != null)
        {
            SelectedMod = target;
            return;
        }

        if (SelectedMod == null || WorkspaceMods.All(x => !string.Equals(x.ModPath, SelectedMod.ModPath, StringComparison.OrdinalIgnoreCase)))
        {
            SelectedMod = WorkspaceMods[0];
        }
    }

    [RelayCommand]
    private async Task LoadOrRefreshTranslationItems()
    {
        await LoadSelectedModItemsAsync(forceRescan: HasSelectedModCache);
    }

    private async Task LoadSelectedModItemsAsync(bool forceRescan)
    {
        if (SelectedMod == null)
        {
            LogOutput = "请先选择一个 Mod。";
            _logger.LogUserWarning("请先选择一个 Mod");
            return;
        }

        var config = _configService.CurrentConfig;
        // 路径可能未配置或已失效（1.7 起核心程序集从 *_Data/Managed 移到游戏根目录），
        // 这里按“已配置 → 从 Mod 目录回溯 → Steam/GOG 探测”的顺序解析一次。
        if (RimWorldAssemblyLocator.Resolve(config.AssemblyCSharpPath, SelectedMod.ModPath) == null)
        {
            LogOutput = "错误：未找到 Assembly-CSharp.dll，请先在设置页面配置游戏核心程序集路径。";
            _logger.LogUserWarning("未找到 Assembly-CSharp.dll，请先前往设置页面配置");
            await OpenSettings();
            return;
        }

        var targetPath = SelectedMod.ModPath;

        if (!forceRescan && _modItemsCache.TryGetValue(targetPath, out var cached))
        {
            BindItems(cached, editable: true, snapshotOnly: false);
            SelectedMod.Status = "就绪(缓存)";
            CurrentDataState = "已加载（缓存），可编辑。";
            return;
        }

        using var scanScope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["OperationId"] = Guid.NewGuid().ToString("N"),
            ["OperationType"] = "Scan",
            ["ModName"] = SelectedMod.Name,
            ["ModPath"] = targetPath
        });

        try
        {
            _logger.LogUserInformation("开始扫描 Mod：{ModName}", SelectedMod.Name);
            SelectedMod.Status = "扫描中";
            LogOutput = $"正在扫描 {SelectedMod.Name} ...";

            var scannedItems = await Task.Run(() => _modParserService.ScanModFolder(targetPath));
            _modItemsCache[targetPath] = scannedItems;
            NotifyLoadActionStateChanged();

            if (SelectedMod?.ModPath == targetPath)
            {
                BindItems(scannedItems, editable: true, snapshotOnly: false);
                CurrentDataState = "已加载（实时扫描），可编辑。";
            }

            if (SelectedMod?.ModPath == targetPath)
            {
                SelectedMod.Status = "就绪";
                SelectedMod.ItemCount = scannedItems.Count;
                SelectedMod.LastScanAt = DateTime.Now.ToString("HH:mm:ss");
            }

            LogOutput = scannedItems.Count == 0
                ? "扫描完成，但未发现可翻译条目。"
                : $"扫描完成，共加载 {scannedItems.Count} 条翻译项。";
            var scanDiagnostics = _modParserService.LastScanDiagnostics;
            var scanPartiallyFailed = scanDiagnostics.ExtractionErrorCount > 0 ||
                                      scanDiagnostics.LoadFolderFallbackDueToError;
            if (scanPartiallyFailed)
            {
                if (SelectedMod?.ModPath == targetPath)
                {
                    SelectedMod.Status = "部分完成";
                }

                LogOutput = $"扫描部分完成：加载 {scannedItems.Count} 条翻译项，发现 {scanDiagnostics.ExtractionErrorCount} 个提取错误。";
                _logger.LogUserWarning(
                    "扫描部分完成：加载 {ItemCount} 条翻译项，提取错误 {ExtractionErrorCount} 个，目录规划回退：{LoadFolderFallbackDueToError}",
                    scannedItems.Count,
                    scanDiagnostics.ExtractionErrorCount,
                    scanDiagnostics.LoadFolderFallbackDueToError);
            }
            else if (scannedItems.Count == 0)
            {
                _logger.LogUserWarning("扫描完成，但未发现可翻译条目");
            }
            else
            {
                _logger.LogUserSuccess("扫描完成，共加载 {ItemCount} 条翻译项", scannedItems.Count);
            }
        }
        catch (Exception ex)
        {
            if (SelectedMod?.ModPath == targetPath)
            {
                SelectedMod.Status = "失败";
            }
            LogOutput = $"扫描失败: {ex.Message}";
            _logger.LogUserError(ex, "扫描 Mod 失败：{ErrorMessage}", ex.Message);
        }
    }

    private void BindItems(IReadOnlyList<TranslationItem> items, bool editable, bool snapshotOnly)
    {
        _allItems = items.ToList();

        ApplyFilter();
        IsTranslationTableReadOnly = !editable;
        IsCurrentModLoaded = editable;

        if (snapshotOnly)
        {
            CurrentDataState = "缓存快照（只读）。";
        }
    }

    private void ShowEmptyDataState(string message)
    {
        _allItems.Clear();
        TranslationItems.Clear();
        IsTranslationTableReadOnly = true;
        IsCurrentModLoaded = false;
        CurrentDataState = message;
    }

    private void ApplyFilter()
    {
        TranslationItems.Clear();
        if (_allItems.Count == 0)
        {
            RecomputeStats();
            return;
        }

        var filtered = _allItems
            .Where(item => !item.IsExcluded)
            .Where(item => !ShowOnlyMarked || item.Markers.Count > 0)
            .Where(item => StatusFilterIndex switch
            {
                1 => item.Status == "等待中",
                2 => item.Status == "已翻译",
                3 => item.Status == "失败",
                _ => true
            })
            .Where(item => MatchesTranslationSearch(item));

        foreach (var item in filtered)
        {
            TranslationItems.Add(item);
        }

        if (SelectedMod != null)
        {
            var activeItemCount = _allItems.Count(item => !item.IsExcluded);
            LogOutput = $"{SelectedMod.Name}: 显示 {TranslationItems.Count}/{activeItemCount} 条";
        }

        RecomputeStats();
    }

    private bool MatchesTranslationSearch(TranslationItem item)
    {
        var keyword = TranslationSearchText.Trim();
        if (keyword.Length == 0)
        {
            return true;
        }

        return item.Key.Contains(keyword, StringComparison.OrdinalIgnoreCase)
            || item.OriginalText.Contains(keyword, StringComparison.OrdinalIgnoreCase)
            || item.TranslatedText.Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand]
    private async Task StartTranslation()
    {
        if (SelectedMod == null)
        {
            LogOutput = "请先在中栏选择一个 Mod。";
            _logger.LogUserWarning("请先在中栏选择一个 Mod");
            return;
        }

        if (!IsCurrentModLoaded)
        {
            LogOutput = "请先点击“加载翻译条目”，再执行翻译。";
            _logger.LogUserWarning("请先加载翻译条目，再执行翻译");
            return;
        }

        if (TranslationItems.Count == 0)
        {
            LogOutput = "当前列表为空，请先切换版本或刷新数据。";
            _logger.LogUserWarning("当前翻译列表为空，请先切换版本或刷新数据");
            return;
        }

        var config = _configService.CurrentConfig;
        var enabledApis = (config.TranslationApis ?? [])
            .Where(api => api.IsEnabled)
            .ToList();

        if (enabledApis.Count == 0)
        {
            LogOutput = "错误：未启用任何 API，请点击“程序设置”进行配置。";
            _logger.LogUserWarning("未启用任何 API，请前往程序设置");
            await OpenSettings();
            return;
        }

        var invalidApi = enabledApis.FirstOrDefault(api =>
            string.IsNullOrWhiteSpace(api.Name) ||
            string.IsNullOrWhiteSpace(api.ApiUrl) ||
            string.IsNullOrWhiteSpace(api.ApiKey) ||
            !(api.Models?.Any(model => model.IsEnabled && !string.IsNullOrWhiteSpace(model.ModelId)) ?? false));

        if (invalidApi != null)
        {
            LogOutput = "错误：存在未完整配置的启用 API，请点击“程序设置”进行配置。";
            _logger.LogUserWarning("存在未完整配置的启用 API，请前往程序设置 ApiName={ApiName}", invalidApi.Name);
            await OpenSettings();
            return;
        }

        var enabledTargetCount = enabledApis.Sum(api => api.Models!.Count(model => model.IsEnabled));
        var apiFailoverService = new TranslationApiFailoverService(
            _llmService,
            _loggerFactory.CreateLogger<TranslationApiFailoverService>());

        var operationId = Guid.NewGuid().ToString("N");
        using var translationScope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["OperationId"] = operationId,
            ["OperationType"] = "Translation",
            ["ModName"] = SelectedMod.Name,
            ["EnabledApiCount"] = enabledApis.Count,
            ["EnabledModelCount"] = enabledTargetCount
        });

        IsTranslating = true;

        _translationCts?.Dispose();
        _translationCts = new CancellationTokenSource();
        var cancellationToken = _translationCts.Token;

        var allItems = TranslationItems.ToList();

        var distinctGroups = allItems
            .GroupBy(x => x.OriginalText)
            .ToList();

        int totalGroups = distinctGroups.Count;
        int totalItems = allItems.Count;
        int processedGroups = 0;
        int successfulBatches = 0;

        _logger.LogUserInformation(
            "开始翻译：{ModName}，共 {ItemCount} 条，去重后 {DistinctTextCount} 条文本",
            SelectedMod.Name,
            totalItems,
            totalGroups);

        var batchResult = _batchingService.CreateBatches(
            distinctGroups,
            config.MaxTokensPerBatch,
            config.MinItemsPerBatch,
            config.MaxItemsPerBatch
        );

        var batches = batchResult.Batches;
        int totalBatches = batchResult.TotalBatches;

        _logger.LogDebug(
            "翻译分批完成 TotalBatches={TotalBatches} OversizedBatches={OversizedBatches} EnabledApiCount={EnabledApiCount} EnabledModelCount={EnabledModelCount}",
            totalBatches,
            batchResult.OversizedBatches,
            enabledApis.Count,
            enabledTargetCount);
        LogOutput = $"开始翻译：{SelectedMod.Name} 共 {totalItems} 条，去重后 {totalGroups} 条文本。";
        LogOutput += $"\n已启用 API: {string.Join("、", enabledApis.Select(api => api.Name))} | 可用模型: {enabledTargetCount} | 目标: {config.TargetLanguage}";
        LogOutput += $"\n智能分批: {totalBatches} 批次";

        try
        {
            if (config.EnableMultiThreadTranslation)
            {
                successfulBatches = await ExecuteMultiThreadTranslationAsync(
                    batchResult,
                    config,
                    cancellationToken,
                    totalBatches);
            }
            else
            {
                for (int i = 0; i < batches.Count; i++)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        LogOutput += $"\n翻译已停止，完成 {i}/{totalBatches} 批次";
                        break;
                    }

                    var batch = batches[i];
                    int batchTokens = batchResult.BatchTokenCounts[i];

                    var batchDict = batch.ToDictionary(group => group.Key, group => group.Key);

                    try
                    {
                        var results = await apiFailoverService.TranslateBatchAsync(
                            config.TranslationApis ?? [],
                            batchDict,
                            config.TargetLanguage,
                            config.UseCustomPrompt && !string.IsNullOrWhiteSpace(config.CustomPrompt)
                                ? config.CustomPrompt
                                : null,
                            cancellationToken
                        );

                        foreach (var group in batch)
                        {
                            var originalText = group.Key;

                            if (results.TryGetValue(originalText, out string? translatedText) &&
                                !string.IsNullOrWhiteSpace(translatedText))
                            {
                                foreach (var item in group)
                                {
                                    item.TranslatedText = translatedText;
                                    item.Status = "已翻译";
                                }
                            }
                            else
                            {
                                foreach (var item in group)
                                {
                                    if (string.IsNullOrEmpty(item.TranslatedText))
                                        item.Status = "AI跳过";
                                }
                            }
                        }

                        RecomputeStats();
                        successfulBatches++;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }

                    processedGroups += batch.Count;
                    LogOutput = $"翻译进度: {i + 1}/{totalBatches} 批次 | {processedGroups}/{totalGroups} 文本 (~{batchTokens} tokens)";
                }
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                LogOutput += successfulBatches == totalBatches
                    ? "\n翻译任务全部完成！"
                    : $"\n翻译结束：成功 {successfulBatches}/{totalBatches} 批次，其余批次失败。";

                if (successfulBatches == totalBatches)
                {
                    _logger.LogUserSuccess("翻译任务全部完成，共 {TotalBatches} 个批次", totalBatches);
                }
                else
                {
                    _logger.LogUserWarning(
                        "翻译结束：成功 {SuccessfulBatches}/{TotalBatches} 个批次",
                        successfulBatches,
                        totalBatches);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogUserWarning(
                "翻译已取消，完成 {SuccessfulBatches}/{TotalBatches} 个批次",
                successfulBatches,
                totalBatches);
            LogOutput += "\n翻译已取消。";
        }
        catch (TranslationApiFailoverException ex)
        {
            _logger.LogUserError(ex, "翻译终止，API 调用失败 FailedApis={FailedApis}", ex.FailedApiNames);
            LogOutput += $"\n翻译终止，{ex.Message}";
        }
        catch (Exception ex)
        {
            _logger.LogUserError(ex, "翻译过程发生致命错误：{ErrorMessage}", ex.Message);
            LogOutput += $"\n发生致命错误: {ex.Message}";
        }
        finally
        {
            IsTranslating = false;
            _translationCts?.Dispose();
            _translationCts = null;
        }
    }

    [RelayCommand]
    private void StopTranslation()
    {
        if (_translationCts == null || _translationCts.IsCancellationRequested)
            return;

        _translationCts.Cancel();
        LogOutput += "\n正在停止翻译...";
        _logger.LogUserWarning("正在停止翻译");
    }

    private async Task<int> ExecuteMultiThreadTranslationAsync(
        BatchingService.BatchResult batchResult,
        AppConfig config,
        CancellationToken cancellationToken,
        int totalBatches)
    {
        using var concurrencyManager = new ConcurrencyManager(
            config.MaxThreads,
            config.ThreadIntervalMs,
            _loggerFactory.CreateLogger<ConcurrencyManager>());

        using var progressReporter = new ThreadSafeProgressReporter(
            UpdateMultiThreadProgress,
            message => _logger.LogDebug("{TranslationProgressMessage}", message));

        using var multiThreadService = new MultiThreadedTranslationService(
            _llmService,
            RunOnUiThreadAsync,
            _loggerFactory.CreateLogger<MultiThreadedTranslationService>());

        progressReporter.ReportLog($"开始多线程翻译: {config.MaxThreads} 线程, {totalBatches} 批次");

        try
        {
            return await multiThreadService.ExecuteBatchesAsync(
                batchResult,
                concurrencyManager,
                progressReporter,
                config.TranslationApis,
                config.TargetLanguage,
                config.UseCustomPrompt && !string.IsNullOrWhiteSpace(config.CustomPrompt) ? config.CustomPrompt : null,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            progressReporter.ReportLog("多线程翻译已取消");
            throw;
        }
    }

    private void UpdateMultiThreadProgress(TranslationProgress progress)
    {
        RunOnUiThread(() =>
        {
            LatestLogLine =
                $"多线程翻译进度: {progress.ProcessedBatches}/{progress.TotalBatches} 批次 | 正在运行 {progress.ActiveThreads} 个线程";
        });
    }

    private static void RunOnUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }

        Dispatcher.UIThread.Post(action);
    }

    private static Task RunOnUiThreadAsync(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    [RelayCommand]
    private async Task SaveFiles()
    {
        if (SelectedMod == null)
        {
            LogOutput = "请先选择一个 Mod。";
            _logger.LogUserWarning("请先选择一个 Mod");
            return;
        }

        if (!IsCurrentModLoaded)
        {
            LogOutput = "请先加载翻译条目，再执行保存。";
            _logger.LogUserWarning("请先加载翻译条目，再执行保存");
            return;
        }

        if (_allItems.Count == 0 || string.IsNullOrEmpty(_currentModPath))
        {
            LogOutput = "当前没有可保存的条目。";
            _logger.LogUserWarning("当前没有可保存的翻译条目");
            return;
        }

        LogOutput = "正在生成 XML 文件...";
        string targetLang = _configService.CurrentConfig.TargetLanguage;
        using var saveScope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["OperationId"] = Guid.NewGuid().ToString("N"),
            ["OperationType"] = "SaveTranslation",
            ["ModName"] = SelectedMod.Name,
            ["TargetLanguage"] = targetLang
        });

        try
        {
            _logger.LogUserInformation("开始生成翻译文件，共 {ItemCount} 条翻译项", _allItems.Count);
            var generationResult = await Task.Run(() =>
                _fileGeneratorService.GenerateFilesDetailed(_currentModPath, targetLang, _allItems));
            int count = generationResult.SuccessfulFileCount;
            int deletedCount = generationResult.DeletedFileCount;
            int changedCount = generationResult.ChangedFileCount;

            var shadowedArchives = generationResult.ShadowedArchives;
            var hasWriteFailures = generationResult.FailedFileCount > 0 || generationResult.FailedNodeCount > 0;

            LogOutput = changedCount == 0 && generationResult.IsCompleteSuccess
                ? "没有需要写入或删除的翻译文件。"
                : generationResult.IsCompleteSuccess
                    ? $"保存成功！生成 {count} 个文件，删除 {deletedCount} 个旧文件。"
                    : !hasWriteFailures && shadowedArchives.Count > 0
                        ? $"已生成 {count} 个文件，删除 {deletedCount} 个旧文件；但目标语言目录存在 .tar 压缩包，游戏不会读取本次输出。"
                        : $"部分保存成功：生成 {count} 个文件，删除 {deletedCount} 个旧文件，另有失败项。";

            if (shadowedArchives.Count > 0)
            {
                LogOutput += "\n1.7 引擎优先读取 Languages 下的语言 .tar，散文件会被忽略：" +
                             "\n  " + string.Join("\n  ", shadowedArchives) +
                             "\n请备份后删除或重命名该压缩包，再重新生成。";
                _logger.LogUserWarning(
                    "目标语言目录被 .tar 压缩包遮蔽，本次生成的散文件不会生效（{ArchiveCount} 个）：{Archives}",
                    shadowedArchives.Count,
                    string.Join("; ", shadowedArchives));
            }

            IReadOnlyList<string> backupPaths = [];
            var backupVersionCount = generationResult.SuccessfulVersions.Count;
            var autoBackupEnabled = _configService.CurrentConfig.EnableAutoBackup;
            if (changedCount > 0 && backupVersionCount > 0)
            {
                backupPaths = await Task.Run(() =>
                {
                    string packageId = _currentPackageId ?? "UnknownMod";
                    string modName = _currentModName ?? SelectedMod.Name;

                    return _backupService.BackupTranslationFolders(
                        _currentModPath,
                        modName,
                        packageId,
                        generationResult.SuccessfulVersions,
                        targetLang);
                });
            }

            if (backupPaths.Count > 0)
            {
                LogOutput += $"\n已自动创建 {backupPaths.Count} 个版本备份。";
            }
            else if (changedCount > 0 && autoBackupEnabled)
            {
                LogOutput += "\n自动备份未创建，请查看日志确认目标目录。";
            }

            if (changedCount == 0 && generationResult.IsCompleteSuccess)
            {
                _logger.LogUserWarning("没有需要写入或删除的翻译文件");
            }
            else if (generationResult.IsCompleteSuccess)
            {
                if (!autoBackupEnabled)
                {
                    _logger.LogUserSuccess(
                        "翻译文件保存完成：生成 {GeneratedFileCount} 个，删除 {DeletedFileCount} 个；自动备份未启用",
                        count,
                        deletedCount);
                }
                else if (backupPaths.Count == backupVersionCount)
                {
                    _logger.LogUserSuccess(
                        "翻译文件保存完成：生成 {GeneratedFileCount} 个，删除 {DeletedFileCount} 个；已创建 {BackupCount} 个版本备份",
                        count,
                        deletedCount,
                        backupPaths.Count);
                }
                else
                {
                    _logger.LogUserWarning(
                        "翻译文件保存完成：生成 {GeneratedFileCount} 个，删除 {DeletedFileCount} 个；自动备份仅创建 {CreatedBackupCount}/{ExpectedBackupCount} 个",
                        count,
                        deletedCount,
                        backupPaths.Count,
                        backupVersionCount);
                }
            }
            else
            {
                _logger.LogUserWarning(
                    "翻译文件部分保存成功：生成 {SuccessfulFileCount} 个，删除 {DeletedFileCount} 个，失败文件 {FailedFileCount} 个，失败节点 {FailedNodeCount} 个",
                    generationResult.SuccessfulFileCount,
                    generationResult.DeletedFileCount,
                    generationResult.FailedFileCount,
                    generationResult.FailedNodeCount);
            }
        }
        catch (NotSupportedException ex)
        {
            LogOutput = $"原位写入已被安全封口阻止：{ex.Message}";
            _logger.LogUserWarning("原位生成写入已被 B01 安全封口阻止：{ErrorMessage}", ex.Message);
        }
        catch (Exception ex)
        {
            LogOutput = $"保存失败: {ex.Message}";
            _logger.LogUserError(ex, "生成翻译文件失败：{ErrorMessage}", ex.Message);
        }
    }

    private void LoadModInfo(string modFolderPath)
    {
        try
        {
            var modInfo = _modInfoService.LoadModInfo(modFolderPath);
            if (modInfo != null)
            {
                _currentPackageId = modInfo.PackageId;
                _currentModName = modInfo.Name;

                ModInfoViewModel = new ModInfoViewModel(
                    _loggerFactory.CreateLogger<ModInfoViewModel>());
                ModInfoViewModel.LoadFromModInfo(modInfo);
            }
            else
            {
                ModInfoViewModel = null;
                _currentPackageId = null;
                _currentModName = null;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "加载 Mod 信息失败 ModFolderPath={ModFolderPath}", modFolderPath);
            ModInfoViewModel = null;
        }
    }
}
