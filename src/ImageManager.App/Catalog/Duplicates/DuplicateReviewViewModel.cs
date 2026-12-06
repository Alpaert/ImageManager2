using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageManager.App.Search;
using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Catalog.Duplicates;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;

namespace ImageManager.App.Catalog.Duplicates;

/// <summary>
/// 重复图片查重工作台主 ViewModel：
/// 支持单范围与跨目录 A vs B 双入口、三档检测（MD5 / 感知 / SSCD）、
/// 默认画质优先自动保留 + 无损元数据合并、首次手动配置隔离目录。
/// </summary>
public sealed partial class DuplicateReviewViewModel : ViewModelBase, IDisposable
{
    private readonly IDuplicateWorkbenchService _workbenchService;
    private readonly IFolderRepository? _folderRepository;
    private readonly AppSettings _appSettings;
    private readonly Func<Task> _saveSettingsAsync;
    private readonly BrowseLocation? _currentLocation;
    private readonly Func<DuplicateDisposalResult, Task>? _onLibraryMutatedAsync;
    private readonly DuplicateThumbnailLoader _thumbLoader;

    private readonly List<DuplicateGroupItemViewModel> _allGroups = new();
    private DuplicateGroupItemViewModel? _lastBatchSelectionAnchorGroup;
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _disposeCts;
    private CancellationTokenSource? _searchDebounceCts;
    private bool _disposed;

    public SearchScopePickerViewModel SingleScopePicker { get; }
    public SearchScopePickerViewModel PoolAScopePicker { get; }
    public SearchScopePickerViewModel PoolBScopePicker { get; }
    public DuplicateIgnoredManagerViewModel IgnoredManager { get; }
    public ObservableCollection<DuplicateGroupItemViewModel> VisibleGroups { get; } = new BatchObservableCollection<DuplicateGroupItemViewModel>();

    public IReadOnlyList<string> SensitivityOptions { get; } =
        ["严格（默认，低误报）", "标准（推荐）", "宽松（高召回）"];

    public IReadOnlyList<string> KeepStrategyOptions { get; } =
    [
        DuplicateKeepPolicy.FormatStrategyDisplayName(DuplicateKeepStrategy.QualityFirst),
        DuplicateKeepPolicy.FormatStrategyDisplayName(DuplicateKeepStrategy.BaselinePoolAFirst),
        DuplicateKeepPolicy.FormatStrategyDisplayName(DuplicateKeepStrategy.LargestFileSizeFirst),
        DuplicateKeepPolicy.FormatStrategyDisplayName(DuplicateKeepStrategy.OldestImportedFirst),
        DuplicateKeepPolicy.FormatStrategyDisplayName(DuplicateKeepStrategy.NewestImportedFirst),
        DuplicateKeepPolicy.FormatStrategyDisplayName(DuplicateKeepStrategy.ShortestPathFirst)
    ];

    public Func<string, Task<string?>>? PickFolderAsync { get; set; }

    private Func<string, string, Task<bool>>? _confirmActionAsync;
    public Func<string, string, Task<bool>>? ConfirmActionAsync
    {
        get => _confirmActionAsync;
        set
        {
            _confirmActionAsync = value;
            IgnoredManager.ConfirmActionAsync = value;
        }
    }

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsCrossPoolMode))] private bool _isSingleScopeMode = true;
    public bool IsCrossPoolMode => !IsSingleScopeMode;

    [ObservableProperty] private bool _includeWithinPoolBDuplicates;
    [ObservableProperty] private bool _enableExactMd5 = true;
    [ObservableProperty] private bool _enablePerceptual = true;
    [ObservableProperty] private bool _enableSscd = true;
    [ObservableProperty] private int _selectedSensitivityIndex;
    [ObservableProperty] private int _selectedKeepStrategyIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFilterAll))]
    [NotifyPropertyChangedFor(nameof(IsFilterExact))]
    [NotifyPropertyChangedFor(nameof(IsFilterPerceptual))]
    [NotifyPropertyChangedFor(nameof(IsFilterSscd))]
    private int _selectedFilterTab;

    public bool IsFilterAll => SelectedFilterTab == 0;
    public bool IsFilterExact => SelectedFilterTab == 1;
    public bool IsFilterPerceptual => SelectedFilterTab == 2;
    public bool IsFilterSscd => SelectedFilterTab == 3;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartScan))]
    [NotifyPropertyChangedFor(nameof(CanExecuteDisposal))]
    private bool _isScanning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartScan))]
    [NotifyPropertyChangedFor(nameof(CanExecuteDisposal))]
    private bool _isDisposing;

    [ObservableProperty] private string _statusText = "选择查重范围与检测档位后点击「开始查重」。";
    [ObservableProperty] private string _coverageSummaryText = string.Empty;
    [ObservableProperty] private bool _hasCoverageSummary;
    [ObservableProperty] private DuplicateGroupItemViewModel? _selectedGroup;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsRecycleBinMode))] private bool _isQuarantineMode = true;
    public bool IsRecycleBinMode { get => !IsQuarantineMode; set => IsQuarantineMode = !value; }

    [ObservableProperty] private bool _mergeMetadataOnDispose = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQuarantineDirectory))]
    [NotifyPropertyChangedFor(nameof(QuarantinePathDisplay))]
    private string _quarantineDirectory = string.Empty;

    [ObservableProperty] private string _quarantineWarningText = string.Empty;
    [ObservableProperty] private bool _hasQuarantineWarning;
    [ObservableProperty] private string _groupSearchText = string.Empty;

    [ObservableProperty] private int _allGroupCount;
    [ObservableProperty] private int _exactGroupCount;
    [ObservableProperty] private int _perceptualGroupCount;
    [ObservableProperty] private int _sscdGroupCount;

    [ObservableProperty] private int _selectedBatchGroupCount;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanExecuteDisposal))] private int _selectedBatchFileCount;
    [ObservableProperty] private long _selectedBatchReclaimBytes;

    public DuplicateReviewViewModel(
        IDuplicateWorkbenchService workbenchService,
        IDuplicateIgnoreRepository ignoreRepository,
        IFolderRepository? folderRepository,
        IVirtualFolderRepository? virtualFolderRepository,
        IThumbnailCacheService? thumbCache,
        AppSettings appSettings,
        Func<Task> saveSettingsAsync,
        BrowseLocation? currentLocation,
        string? currentLocationName,
        Func<DuplicateDisposalResult, Task>? onLibraryMutatedAsync = null)
    {
        _workbenchService = workbenchService ?? throw new ArgumentNullException(nameof(workbenchService));
        _folderRepository = folderRepository;
        _appSettings = appSettings ?? throw new ArgumentNullException(nameof(appSettings));
        _saveSettingsAsync = saveSettingsAsync ?? throw new ArgumentNullException(nameof(saveSettingsAsync));
        _currentLocation = currentLocation;
        _onLibraryMutatedAsync = onLibraryMutatedAsync;
        _thumbLoader = new DuplicateThumbnailLoader(thumbCache);
        IgnoredManager = new DuplicateIgnoredManagerViewModel(ignoreRepository, msg => StatusText = msg);

        SingleScopePicker = CreatePicker(folderRepository, virtualFolderRepository, currentLocation, currentLocationName,
            "选择查重范围", "支持全图库或自由混选", SearchScopeSelection.AllLibrary(includeArchived: false));
        PoolAScopePicker = CreatePicker(folderRepository, virtualFolderRepository, currentLocation, currentLocationName,
            "选择基准保留池 A", "主图库 / 参考基准", SearchScopeSelection.AllLibrary(includeArchived: false));
        PoolBScopePicker = CreatePicker(folderRepository, virtualFolderRepository, currentLocation, currentLocationName,
            "选择待检入库池 B", "新下载 / 待比对目录",
            currentLocation is not null ? SearchScopeSelection.CurrentRecursive : SearchScopeSelection.AllLibrary());

        _quarantineDirectory = _appSettings.DuplicateQuarantineDirectory?.Trim() ?? string.Empty;
        _mergeMetadataOnDispose = _appSettings.DuplicateMergeMetadataOnDispose;
        _enableExactMd5 = _appSettings.DuplicateEnableExactMd5;
        _enablePerceptual = _appSettings.DuplicateEnablePerceptual;
        _enableSscd = _appSettings.DuplicateEnableSscd;
        _selectedSensitivityIndex = Enum.TryParse<DuplicateSensitivityPreset>(_appSettings.DuplicateSensitivityPreset, true, out var sens)
            ? (int)sens : (int)DuplicateSensitivityPreset.Strict;
        _selectedKeepStrategyIndex = Enum.TryParse<DuplicateKeepStrategy>(_appSettings.DuplicateAutoKeepRule, true, out var rule)
            ? (int)rule : (int)DuplicateKeepStrategy.QualityFirst;
    }

    public bool CanStartScan => !IsScanning && !IsDisposing;
    public bool CanExecuteDisposal => !IsScanning && !IsDisposing && SelectedBatchFileCount > 0;
    public bool HasQuarantineDirectory => !string.IsNullOrWhiteSpace(QuarantineDirectory);
    public string QuarantinePathDisplay => HasQuarantineDirectory ? QuarantineDirectory : "未设置（首次执行隔离清理时需手动选择）";
    public string SelectedBatchSummaryText => SelectedBatchGroupCount == 0
        ? "未勾选待清理组"
        : $"已勾选 {SelectedBatchGroupCount} 组 · 共 {SelectedBatchFileCount} 张副本 · 预计释放 {DuplicateCandidateCardViewModel.FormatBytes(SelectedBatchReclaimBytes)}";
    public string LeftSelectionCounterText => $"已选 {SelectedBatchGroupCount} / {VisibleGroups.Count}";
    public bool HasSelectedGroup => SelectedGroup is not null;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await IgnoredManager.RefreshCountAsync(ct);
        await RefreshQuarantineWarningAsync();
    }

    [RelayCommand] private void SelectSingleScopeMode() => IsSingleScopeMode = true;
    [RelayCommand] private void SelectCrossPoolMode() => IsSingleScopeMode = false;

    [RelayCommand]
    private void SelectFilterTab(string tabIndexStr)
    {
        if (int.TryParse(tabIndexStr, out var idx))
            SelectedFilterTab = Math.Clamp(idx, 0, 3);
    }

    [RelayCommand]
    public async Task StartScanAsync()
    {
        if (!CanStartScan) return;
        if (!EnableExactMd5 && !EnablePerceptual && !EnableSscd)
        {
            StatusText = "请至少启用一档检测能力（精确 MD5 / 视觉相似 / SSCD 派生图）。";
            return;
        }

        await PersistPreferencesAsync();
        CancelActiveScan();
        var cts = new CancellationTokenSource();
        _scanCts = cts;
        IsScanning = true;
        StatusText = "正在启动查重引擎…";

        try
        {
            var request = new DuplicateScanRequest(
                ScopeMode: IsSingleScopeMode ? DuplicateScopeMode.SingleScope : DuplicateScopeMode.CrossPoolComparison,
                SingleScope: SingleScopePicker.CurrentSelection,
                PoolAScope: PoolAScopePicker.CurrentSelection,
                PoolBScope: PoolBScopePicker.CurrentSelection,
                CurrentLocation: _currentLocation,
                EnableExactMd5: EnableExactMd5,
                EnablePerceptual: EnablePerceptual,
                EnableSscd: EnableSscd,
                Sensitivity: CurrentSensitivity,
                IncludeWithinPoolBDuplicates: IncludeWithinPoolBDuplicates,
                InitialKeepStrategy: CurrentKeepStrategy);

            var result = await _workbenchService.ScanAsync(request, new Progress<DuplicateScanProgress>(p => StatusText = p.Message), cts.Token);
            if (result.Cancelled)
            {
                StatusText = "查重已取消。";
                return;
            }

            ReplaceAllGroups(result.Groups);
            UpdateCoverageBanner(result.Coverage);
            StatusText = result.Groups.Count == 0
                ? $"扫描完成（范围 {result.Coverage.ScopedImageCount:N0} 张，耗时 {result.Coverage.ElapsedMs} ms）：未发现重复图片。"
                : $"扫描完成：共检出 {result.Groups.Count} 组重复图（精确 {ExactGroupCount} / 相似 {PerceptualGroupCount} / 派生 {SscdGroupCount}），耗时 {result.Coverage.ElapsedMs} ms。";
        }
        catch (OperationCanceledException) { StatusText = "查重已取消。"; }
        catch (Exception ex)
        {
            StatusText = $"查重失败：{ex.Message}";
            AppLogger.Error($"[DuplicateReview] 扫描失败: {ex}");
        }
        finally
        {
            IsScanning = false;
            if (ReferenceEquals(_scanCts, cts)) { _scanCts.Dispose(); _scanCts = null; }
        }
    }

    [RelayCommand]
    public void CancelScan()
    {
        CancelActiveScan();
        StatusText = "正在取消查重…";
    }

    [RelayCommand]
    public void CancelDisposal()
    {
        if (!IsDisposing) return;
        try { _disposeCts?.Cancel(); } catch (ObjectDisposedException) { }
        StatusText = "正在安全停止清理（完成当前组后中止并同步数据库）…";
    }

    [RelayCommand]
    public void SelectAllPureExact()
    {
        foreach (var group in _allGroups)
        {
            if (group.IsResolved || group.IsIgnored) continue;
            group.SetSelectedForBatchSilent(group.IsPureExact);
        }
        _lastBatchSelectionAnchorGroup = null;
        RefreshBatchSelectionSummary();
        StatusText = SelectedBatchGroupCount > 0
            ? $"已安全勾选 {SelectedBatchGroupCount} 组 100% 精确重复（不含视觉相似与派生图）。"
            : "当前结果中没有可勾选的纯精确 MD5 重复组。";
    }

    [RelayCommand]
    public void SelectAllVisible()
    {
        foreach (var group in VisibleGroups)
            if (!group.IsResolved && !group.IsIgnored) group.SetSelectedForBatchSilent(true);
        _lastBatchSelectionAnchorGroup = VisibleGroups.LastOrDefault();
        RefreshBatchSelectionSummary();
        StatusText = VisibleGroups.Count > 0 ? $"已全选当前列表 {VisibleGroups.Count} 组。" : StatusText;
    }

    [RelayCommand]
    public void ClearSelection()
    {
        foreach (var group in _allGroups) group.SetSelectedForBatchSilent(false);
        _lastBatchSelectionAnchorGroup = null;
        RefreshBatchSelectionSummary();
        StatusText = "已取消全部勾选。";
    }

    /// <summary>
    /// 勾选/取消单个重复组复选框；按住 Shift 点击复选框时，将上次锚点与当前行之间的全部可见重复组批量设为一致状态。
    /// </summary>
    public void ToggleGroupBatchSelection(DuplicateGroupItemViewModel group, bool shiftHeld)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (group.IsResolved || group.IsIgnored)
            return;

        var currentIndex = VisibleGroups.IndexOf(group);
        if (currentIndex < 0)
            return;

        var targetState = !group.IsSelectedForBatch;
        if (shiftHeld && _lastBatchSelectionAnchorGroup is { } anchor)
        {
            var anchorIndex = VisibleGroups.IndexOf(anchor);
            if (anchorIndex >= 0)
            {
                var start = Math.Min(anchorIndex, currentIndex);
                var end = Math.Max(anchorIndex, currentIndex);
                var touched = 0;
                for (var i = start; i <= end; i++)
                {
                    var item = VisibleGroups[i];
                    if (item.IsResolved || item.IsIgnored) continue;
                    item.SetSelectedForBatchSilent(targetState);
                    touched++;
                }

                _lastBatchSelectionAnchorGroup = group;
                RefreshBatchSelectionSummary();
                StatusText = targetState
                    ? $"已连续勾选 {touched} 组（第 {start + 1}～{end + 1} 项）。"
                    : $"已连续取消勾选 {touched} 组（第 {start + 1}～{end + 1} 项）。";
                return;
            }
        }

        group.SetSelectedForBatchSilent(targetState);
        _lastBatchSelectionAnchorGroup = group;
        RefreshBatchSelectionSummary();
    }

    public void NotifyGroupVisible(DuplicateGroupItemViewModel group) => _thumbLoader.OnGroupVisible(group);
    public void NotifyGroupHidden(DuplicateGroupItemViewModel group) => _thumbLoader.OnGroupHidden(group);

    [RelayCommand]
    public async Task ChooseQuarantineFolderAsync()
    {
        if (PickFolderAsync is null) return;
        var chosen = await PickFolderAsync("手动选择重复图片隔离文件夹（建议选图库外独立目录）");
        if (string.IsNullOrWhiteSpace(chosen)) return;

        QuarantineDirectory = Path.GetFullPath(chosen.Trim());
        _appSettings.DuplicateQuarantineDirectory = QuarantineDirectory;
        await _saveSettingsAsync();
        await RefreshQuarantineWarningAsync();
        StatusText = $"隔离文件夹已设置为：{QuarantineDirectory}";
    }

    [RelayCommand]
    public async Task ExecuteSelectedDisposalAsync()
    {
        var selected = _allGroups.Where(g => g.IsSelectedForBatch && !g.IsResolved && !g.IsIgnored).ToList();
        if (selected.Count == 0)
        {
            StatusText = "请先勾选需要清理的重复组。";
            return;
        }
        await ExecuteGroupsDisposalCoreAsync(selected);
    }

    [RelayCommand]
    public async Task ExecuteSingleGroupDisposalAsync(DuplicateGroupItemViewModel? group)
    {
        var target = group ?? SelectedGroup;
        if (target is null || target.IsResolved || target.IsIgnored) return;
        await ExecuteGroupsDisposalCoreAsync([target]);
    }

    [RelayCommand]
    public async Task IgnoreGroupAsync(DuplicateGroupItemViewModel? group)
    {
        var target = group ?? SelectedGroup;
        if (target is null || target.IsIgnored) return;

        try
        {
            var inserted = await IgnoredManager.AddIgnoredGroupAsync(target.Items.Select(i => i.ImageMetaId).ToArray());
            target.IsIgnored = true;
            target.IsSelectedForBatch = false;
            RemoveGroupsFromVisible([target]);
            _thumbLoader.EvictGroup(target);
            RefreshBatchSelectionSummary();
            StatusText = $"已忽略 {target.GroupId}（写入 {inserted} 条非重复对，后续扫描将不再提示）。";
        }
        catch (Exception ex)
        {
            StatusText = $"写入忽略名单失败：{ex.Message}";
            AppLogger.Error($"[DuplicateReview] 忽略组失败: {ex}");
        }
    }

    public void SetCardAsPrimaryKeep(DuplicateCandidateCardViewModel card)
    {
        SelectedGroup?.SetPrimaryKeep(card);
        RefreshBatchSelectionSummary();
    }

    partial void OnSelectedKeepStrategyIndexChanged(int value)
    {
        var strategy = CurrentKeepStrategy;
        foreach (var group in _allGroups) group.ApplyKeepStrategy(strategy);
        RefreshBatchSelectionSummary();
        _ = PersistPreferencesAsync();
    }

    partial void OnSelectedFilterTabChanged(int value) => RebuildVisibleGroups();
    partial void OnGroupSearchTextChanged(string value)
    {
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        _searchDebounceCts = null;

        if (string.IsNullOrWhiteSpace(value) || Avalonia.Application.Current is null)
        {
            RebuildVisibleGroups();
            return;
        }

        var cts = new CancellationTokenSource();
        _searchDebounceCts = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(150, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested && !_disposed)
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (!token.IsCancellationRequested && !_disposed)
                            RebuildVisibleGroups();
                    });
            }
            catch (OperationCanceledException) { }
        });
    }
    partial void OnMergeMetadataOnDisposeChanged(bool value) => _ = PersistPreferencesAsync();

    partial void OnSelectedGroupChanged(DuplicateGroupItemViewModel? value)
    {
        OnPropertyChanged(nameof(HasSelectedGroup));
        if (value is not null) _ = _thumbLoader.LoadGroupCardsAsync(value);
    }

    private DuplicateSensitivityPreset CurrentSensitivity =>
        Enum.IsDefined(typeof(DuplicateSensitivityPreset), SelectedSensitivityIndex)
            ? (DuplicateSensitivityPreset)SelectedSensitivityIndex : DuplicateSensitivityPreset.Strict;

    private DuplicateKeepStrategy CurrentKeepStrategy =>
        Enum.IsDefined(typeof(DuplicateKeepStrategy), SelectedKeepStrategyIndex)
            ? (DuplicateKeepStrategy)SelectedKeepStrategyIndex : DuplicateKeepStrategy.QualityFirst;

    private async Task ExecuteGroupsDisposalCoreAsync(List<DuplicateGroupItemViewModel> targetGroups)
    {
        if (IsScanning || IsDisposing) return;

        var decisions = new List<DuplicateGroupDecision>(targetGroups.Count);
        var activeGroupMap = new Dictionary<string, DuplicateGroupItemViewModel>();
        long plannedBytes = 0;
        var plannedFiles = 0;

        foreach (var g in targetGroups)
        {
            var d = g.BuildDecision();
            if (d is null) continue;
            decisions.Add(d);
            activeGroupMap[g.GroupId] = g;
            plannedFiles += d.DisposeImageIds.Count;
            plannedBytes += g.ReclaimableBytes;
        }

        if (decisions.Count == 0)
        {
            StatusText = "所选重复组没有勾选任何待清理副本。";
            return;
        }

        // 首次使用隔离文件夹时，强制由用户手动选择目录并保存
        if (IsQuarantineMode && !HasQuarantineDirectory)
        {
            if (PickFolderAsync is null)
            {
                StatusText = "尚未设置隔离文件夹，请先手动选择隔离目录。";
                return;
            }

            var picked = await PickFolderAsync("首次使用隔离清理 — 请手动选择重复图片隔离文件夹");
            if (string.IsNullOrWhiteSpace(picked))
            {
                StatusText = "已取消清理：尚未设置隔离文件夹。";
                return;
            }

            QuarantineDirectory = Path.GetFullPath(picked.Trim());
            _appSettings.DuplicateQuarantineDirectory = QuarantineDirectory;
            await _saveSettingsAsync();
            await RefreshQuarantineWarningAsync();
        }

        if (ConfirmActionAsync is not null)
        {
            var confirmMessage = DuplicateReviewPreferencesHelper.BuildDisposalConfirmationMessage(
                decisions, plannedFiles, plannedBytes,
                IsQuarantineMode, QuarantineDirectory, MergeMetadataOnDispose,
                HasQuarantineWarning, QuarantineWarningText);
            var confirmed = await ConfirmActionAsync("确认执行重复图片清理", confirmMessage);
            if (!confirmed) return;
        }

        await PersistPreferencesAsync();
        var cts = new CancellationTokenSource();
        _disposeCts = cts;
        IsDisposing = true;
        AppLogger.Info($"[DuplicateReview] 用户触发清理 groups={decisions.Count} files={plannedFiles} mode={(IsQuarantineMode ? "Quarantine" : "RecycleBin")}");
        try
        {
            var plan = new DuplicateDisposalPlan(
                decisions,
                IsQuarantineMode ? DuplicateDisposalMode.MoveToQuarantine : DuplicateDisposalMode.SendToRecycleBin,
                IsQuarantineMode ? QuarantineDirectory : null,
                MergeMetadataOnDispose);

            var result = await _workbenchService.ExecuteDisposalAsync(plan, new Progress<DuplicateDisposalProgress>(p => StatusText = p.CurrentMessage), cts.Token);
            var failedIds = result.Errors.Select(e => e.ImageMetaId).ToHashSet();
            var disposedPathSet = result.Cancelled
                ? new HashSet<string>(result.DisposedPaths, StringComparer.OrdinalIgnoreCase)
                : null;
            var resolvedGroups = new List<DuplicateGroupItemViewModel>();
            foreach (var d in decisions)
            {
                if (!activeGroupMap.TryGetValue(d.GroupId, out var g))
                    continue;

                var isGroupDone = disposedPathSet is null
                    ? d.DisposeImageIds.All(id => !failedIds.Contains(id))
                    : d.DisposeImageIds.All(id =>
                        g.Items.FirstOrDefault(item => item.ImageMetaId == id) is { } card &&
                        disposedPathSet.Contains(card.FilePath));

                if (isGroupDone)
                {
                    g.IsResolved = true;
                    g.IsSelectedForBatch = false;
                    resolvedGroups.Add(g);
                }
            }

            RemoveGroupsFromVisible(resolvedGroups);
            foreach (var g in resolvedGroups)
                _thumbLoader.EvictGroup(g);
            RefreshBatchSelectionSummary();
            StatusText = DuplicateReviewPreferencesHelper.FormatDisposalSummary(result);

            if (_onLibraryMutatedAsync is not null && (result.DisposedCount > 0 || result.KeptPathsWithMergedMetadata.Count > 0))
                await _onLibraryMutatedAsync(result);
        }
        catch (OperationCanceledException) { StatusText = "清理操作已取消。"; }
        catch (Exception ex)
        {
            StatusText = $"清理失败：{ex.Message}";
            AppLogger.Error($"[DuplicateReview] 清理执行失败: {ex}");
        }
        finally
        {
            IsDisposing = false;
            if (ReferenceEquals(_disposeCts, cts)) { _disposeCts.Dispose(); _disposeCts = null; }
        }
    }

    private void ReplaceAllGroups(IReadOnlyList<DuplicateGroup> groups)
    {
        _thumbLoader.ResetCoverState();
        _lastBatchSelectionAnchorGroup = null;
        foreach (var old in _allGroups) old.DisposeThumbnails();
        _allGroups.Clear();
        foreach (var group in groups)
            _allGroups.Add(new DuplicateGroupItemViewModel(group, RefreshBatchSelectionSummary));
        RebuildVisibleGroups();
        RefreshBatchSelectionSummary();
    }

    private void RemoveGroupsFromVisible(IReadOnlyList<DuplicateGroupItemViewModel> removedGroups)
    {
        if (removedGroups.Count == 0)
            return;

        var previousSelected = SelectedGroup;
        var previousIndex = previousSelected is not null ? VisibleGroups.IndexOf(previousSelected) : -1;

        if (removedGroups.Count > 32)
        {
            if (_lastBatchSelectionAnchorGroup is not null && removedGroups.Contains(_lastBatchSelectionAnchorGroup))
                _lastBatchSelectionAnchorGroup = null;
            RebuildVisibleGroups(previousIndex);
            return;
        }

        // 小批量/单组移除（如忽略此组、仅清理此组）：原地 RemoveAt 保留左侧滚动位置，并将选中项顺延至下一组（末尾则退至前一组）
        var removedSet = removedGroups.Count == 1 ? null : removedGroups.ToHashSet();
        bool IsRemoved(DuplicateGroupItemViewModel item) =>
            removedSet is not null ? removedSet.Contains(item) : ReferenceEquals(item, removedGroups[0]);

        DuplicateGroupItemViewModel? nextSelected = previousSelected;
        if (previousSelected is null || IsRemoved(previousSelected))
        {
            nextSelected = null;
            if (previousIndex >= 0)
            {
                for (var i = previousIndex + 1; i < VisibleGroups.Count; i++)
                {
                    if (!IsRemoved(VisibleGroups[i])) { nextSelected = VisibleGroups[i]; break; }
                }
                if (nextSelected is null)
                {
                    for (var i = previousIndex - 1; i >= 0; i--)
                    {
                        if (!IsRemoved(VisibleGroups[i])) { nextSelected = VisibleGroups[i]; break; }
                    }
                }
            }
            else
            {
                nextSelected = VisibleGroups.FirstOrDefault(g => !IsRemoved(g));
            }
        }

        // 先切到下一组再原地移除旧项，避免 ListBox 触发短暂 SelectedItem = null 闪屏及滚动条回顶
        SelectedGroup = nextSelected;
        for (var i = VisibleGroups.Count - 1; i >= 0; i--)
        {
            if (IsRemoved(VisibleGroups[i]))
                VisibleGroups.RemoveAt(i);
        }

        if (_lastBatchSelectionAnchorGroup is not null && IsRemoved(_lastBatchSelectionAnchorGroup))
            _lastBatchSelectionAnchorGroup = null;

        RefreshGroupTierCounts();
        OnPropertyChanged(nameof(LeftSelectionCounterText));
    }

    private void RefreshGroupTierCounts()
    {
        int all = 0, exact = 0, perc = 0, sscd = 0;
        foreach (var g in _allGroups)
        {
            if (g.IsResolved || g.IsIgnored) continue;
            all++;
            if (g.GroupTier == DuplicateMatchTier.ExactMd5) exact++;
            else if (g.GroupTier == DuplicateMatchTier.Perceptual) perc++;
            else if (g.GroupTier == DuplicateMatchTier.SscdDerivative) sscd++;
        }
        AllGroupCount = all;
        ExactGroupCount = exact;
        PerceptualGroupCount = perc;
        SscdGroupCount = sscd;
    }

    private void RebuildVisibleGroups(int preferredFallbackIndex = -1)
    {
        RefreshGroupTierCounts();

        var filter = GroupSearchText.Trim();
        var filtered = _allGroups.Where(g =>
        {
            if (g.IsResolved || g.IsIgnored) return false;
            var tierOk = SelectedFilterTab switch
            {
                1 => g.GroupTier == DuplicateMatchTier.ExactMd5,
                2 => g.GroupTier == DuplicateMatchTier.Perceptual,
                3 => g.GroupTier == DuplicateMatchTier.SscdDerivative,
                _ => true
            };
            if (!tierOk) return false;
            return filter.Length == 0 || g.Items.Any(i =>
                i.FileName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                i.FolderPath.Contains(filter, StringComparison.OrdinalIgnoreCase));
        }).ToList();

        var previousSelected = SelectedGroup;
        if (preferredFallbackIndex < 0 && previousSelected is not null)
            preferredFallbackIndex = VisibleGroups.IndexOf(previousSelected);

        ((BatchObservableCollection<DuplicateGroupItemViewModel>)VisibleGroups).ReplaceAll(filtered);

        if (previousSelected is not null && VisibleGroups.Contains(previousSelected))
            SelectedGroup = previousSelected;
        else if (VisibleGroups.Count > 0)
            SelectedGroup = preferredFallbackIndex >= 0
                ? VisibleGroups[Math.Min(preferredFallbackIndex, VisibleGroups.Count - 1)]
                : VisibleGroups[0];
        else
            SelectedGroup = null;

        OnPropertyChanged(nameof(LeftSelectionCounterText));
    }

    private void RefreshBatchSelectionSummary()
    {
        int groups = 0, files = 0;
        long bytes = 0;
        foreach (var g in _allGroups)
        {
            if (!g.IsSelectedForBatch || g.IsResolved || g.IsIgnored || g.DisposeCandidateCount <= 0) continue;
            groups++;
            files += g.DisposeCandidateCount;
            bytes += g.ReclaimableBytes;
        }
        SelectedBatchGroupCount = groups;
        SelectedBatchFileCount = files;
        SelectedBatchReclaimBytes = bytes;
        OnPropertyChanged(nameof(CanExecuteDisposal));
        OnPropertyChanged(nameof(SelectedBatchSummaryText));
        OnPropertyChanged(nameof(LeftSelectionCounterText));
    }

    private void UpdateCoverageBanner(DuplicateScanCoverage cov)
    {
        CoverageSummaryText = DuplicateReviewPreferencesHelper.FormatCoverageSummary(
            cov, IsSingleScopeMode, EnablePerceptual, EnableSscd);
        HasCoverageSummary = true;
    }

    private async Task RefreshQuarantineWarningAsync()
    {
        var (hasWarning, warningText) = await DuplicateReviewPreferencesHelper.ValidateQuarantineDirectoryAsync(
            _folderRepository, QuarantineDirectory);
        HasQuarantineWarning = hasWarning;
        QuarantineWarningText = warningText;
    }

    private Task PersistPreferencesAsync() => DuplicateReviewPreferencesHelper.PersistPreferencesAsync(
        _appSettings, _saveSettingsAsync, CurrentKeepStrategy, MergeMetadataOnDispose,
        EnableExactMd5, EnablePerceptual, EnableSscd, CurrentSensitivity);

    private static SearchScopePickerViewModel CreatePicker(
        IFolderRepository? folderRepo,
        IVirtualFolderRepository? virtualRepo,
        BrowseLocation? currentLocation,
        string? currentLocationName,
        string title,
        string subtitle,
        SearchScopeSelection initialSelection)
    {
        var picker = new SearchScopePickerViewModel(folderRepo, virtualRepo)
        {
            PopupTitle = title,
            PopupSubtitle = subtitle
        };
        picker.UpdateCurrentLocation(currentLocation, currentLocationName);
        picker.LoadFromSelection(initialSelection, notify: false);
        return picker;
    }

    private void CancelActiveScan()
    {
        try { _scanCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelActiveScan();
        try { _disposeCts?.Cancel(); } catch (ObjectDisposedException) { }
        try { _searchDebounceCts?.Cancel(); } catch (ObjectDisposedException) { }
        _scanCts?.Dispose();
        _disposeCts?.Dispose();
        _searchDebounceCts?.Dispose();
        _thumbLoader.Dispose();
        foreach (var group in _allGroups) group.DisposeThumbnails();
        _allGroups.Clear();
        VisibleGroups.Clear();
    }
}
