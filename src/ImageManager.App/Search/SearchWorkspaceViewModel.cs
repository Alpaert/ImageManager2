using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;

namespace ImageManager.App.Search;

/// <summary>
/// 搜索子工作区 ViewModel：统一托管 Tag 自动补全、全图/语义搜索、结果分页导航以及局部框选搜图会话。
/// </summary>
public partial class SearchWorkspaceViewModel : ViewModelBase
{
    private readonly ITagSearchEngine _tagSearch;
    private readonly IMessenger _messenger;
    private readonly IDispatcher _dispatcher;
    private readonly ISimilarImageService _similarService;
    private readonly IRegionSearchService? _regionSearchService;
    private readonly ISearchScopeResolver? _scopeResolver;
    private bool _syncingLegacyScope;

    private HostCallbacks _host = HostCallbacks.Default;
    private SimilarityAndTextSearchCoordinator? _coordinator;
    private TagSuggestionCoordinator? _tagSuggestions;
    private SearchResultNavigator? _resultNavigator;

    private readonly SemaphoreSlim _regionInferenceGate = new(1, 1);
    private CancellationTokenSource? _regionSessionRequest;
    private IDisposable? _regionModelLease;
    private long _regionRequestVersion;
    private RegionSessionSnapshot? _regionSnapshot;
    private (string Path, ImageRegion? Region, RegionSearchMode Mode)? _regionInput;
    private (long Region, int Folder, int Search)? _regionScrollRestoreIntent;

    [ObservableProperty] private bool _isRegionSearchActive;
    [ObservableProperty] private bool _isRegionSearchBusy;
    [ObservableProperty] private bool _hasRegionSearchResults;
    [ObservableProperty] private string _regionSearchStatus = "选择图片，拖动框选区域以搜索";
    [ObservableProperty] private string _regionSearchInputName = "尚未选择图片";
    [ObservableProperty] private string _regionSearchConditionText = "整图";
    [ObservableProperty] private int _regionSearchResultCount;
    [ObservableProperty] private bool _regionSearchRecursive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelectWholeImageSearchMode))]
    [NotifyPropertyChangedFor(nameof(ImageDropSearchHint))]
    private bool _useRegionSearchOnImageDrop;

    private sealed record RegionSessionSnapshot(
        int Page,
        bool ShowingSearch,
        string[] Results,
        Dictionary<string, float> Scores,
        Dictionary<string, SimilarityMatchKind> Kinds,
        string[] Selection,
        string[] Navigation,
        int ResultIndex,
        string Status,
        DisplayFilterOptions Filter,
        AppliedRatingFilter? FolderRatings,
        AppliedRatingFilter? SearchRatings,
        BrowseLocation? Location,
        MediaScopeSnapshot? SearchScope);

    internal sealed record HostCallbacks(
        PageManager? PageManager,
        Func<AppSettings> GetAppSettings,
        Func<int> GetCurrentPage,
        Func<int> GetSearchScope,
        Func<bool> GetIsShowingSearchResult,
        Action<bool> SetIsShowingSearchResult,
        Func<MediaScopeSnapshot?> GetSearchScopeSnapshot,
        Action<MediaScopeSnapshot?> SetSearchScopeSnapshot,
        Func<string> GetStatusText,
        Action<string> SetStatusText,
        Func<int> GetFolderViewRequestVersion,
        Action CancelDisplayFilter,
        Func<IReadOnlyCollection<string>> GetSelectedFilePaths,
        Func<List<string>> GetResultNavigationFiles,
        Action<IEnumerable<string>> ReplaceSelectedFiles,
        Func<DisplayFilterOptions> GetDisplayFilter,
        Action<DisplayFilterOptions> SetDisplayFilter,
        Func<AppliedRatingFilter?> GetFolderRatingFilter,
        Action<AppliedRatingFilter?> SetFolderRatingFilter,
        Func<AppliedRatingFilter?> GetSearchRatingFilter,
        Action<AppliedRatingFilter?> SetSearchRatingFilter,
        Func<BrowseLocation?> GetCurrentLocation,
        Func<BrowseLocation?, BrowseLocation?, bool> SameLocation,
        Func<BrowseLocation?, bool, CancellationToken, Task<MediaScopeSnapshot?>> ResolveSearchScopeAsync,
        Func<IReadOnlyList<SimilaritySearchResult>, Func<bool>, CancellationToken, MediaScopeSnapshot?, Task> PublishRankedSimilarityResultsAsync,
        Func<Func<bool>, bool, int, bool, Task<bool>> RebuildSearchDisplayAsync,
        Action NotifyFolderSectionSearchStateChanged,
        Action NotifyHasSearchResultsChanged,
        Action NotifySearchResultInfoChanged,
        Func<Task> SaveSettingsAsync)
    {
        public static HostCallbacks Default { get; } = new(
            null, () => new AppSettings(), () => 0, () => 0, () => false, _ => { },
            () => null, _ => { }, () => string.Empty, _ => { }, () => 0, () => { },
            () => Array.Empty<string>(), () => [], _ => { },
            () => new DisplayFilterOptions(), _ => { }, () => null, _ => { },
            () => null, _ => { }, () => null, Equals,
            (_, _, _) => Task.FromResult<MediaScopeSnapshot?>(null),
            (_, _, _, _) => Task.CompletedTask, (_, _, _, _) => Task.FromResult(false),
            () => { }, () => { }, () => { }, () => Task.CompletedTask);
    }

    public SearchWorkspaceViewModel(
        ITagSearchEngine tagSearch,
        IMessenger messenger,
        IDispatcher dispatcher,
        ISimilarImageService? similarService = null,
        IRegionSearchService? regionSearchService = null,
        ISearchScopeResolver? scopeResolver = null,
        IFolderRepository? folderRepository = null,
        IVirtualFolderRepository? virtualFolderRepository = null)
    {
        _tagSearch = tagSearch;
        _messenger = messenger;
        _dispatcher = dispatcher;
        _similarService = similarService!;
        _regionSearchService = regionSearchService;
        _scopeResolver = scopeResolver;
        ScopePicker = new SearchScopePickerViewModel(folderRepository, virtualFolderRepository);
        ScopePicker.SelectionChanged += OnScopePickerSelectionChanged;
    }

    public ITagSearchEngine TagSearch => _tagSearch;
    public TagPillCollectionState TagPills { get; } = new();
    public SearchScopePickerViewModel ScopePicker { get; }
    public SimilarityAndTextSearchCoordinator Coordinator => _coordinator!;
    public TagSuggestionCoordinator TagSuggestions => _tagSuggestions!;
    public SearchResultNavigator ResultNavigator => _resultNavigator!;
    internal MediaScopeSnapshot? RegionSnapshotSearchScope => _regionSnapshot?.SearchScope;
    public string RegionSearchResultLimitLabel => $"最多 {Math.Clamp(_host.GetAppSettings().SimilaritySearchResultLimit, 1, 500)} 张";
    public double RegionSearchRestoreOffset { get; private set; }
    public bool CanRestoreRegionSearchScroll => !IsRegionSearchActive &&
        _regionScrollRestoreIntent is { } intent &&
        intent.Region == _regionRequestVersion &&
        intent.Folder == _host.GetFolderViewRequestVersion() &&
        intent.Search == (_coordinator?.CurrentRequestVersion ?? 0);
    public bool CanSelectWholeImageSearchMode => !UseRegionSearchOnImageDrop;
    public string ImageDropSearchHint => UseRegionSearchOnImageDrop ? "拖入图片后框选搜索" : "拖拽图片按所选模式搜索";

    partial void OnRegionSearchRecursiveChanged(bool value)
    {
        if (!_syncingLegacyScope && !ScopePicker.IsCrossLocationLocked)
            ScopePicker.SelectMode(value ? SearchScopeMode.CurrentRecursive : SearchScopeMode.CurrentDirect);

        if (IsRegionSearchActive && _regionInput is { } input)
            _ = QueueRegionSearchAsync(input.Path, input.Region, input.Mode);
    }

    public void LoadSavedSearchScope(AppSettings settings)
    {
        var saved = SearchScopeSelection.Deserialize(settings?.SearchScopeSelectionJson);
        ScopePicker.LoadFromSelection(saved, notify: false);
        _syncingLegacyScope = true;
        try { RegionSearchRecursive = saved.Mode != SearchScopeMode.CurrentDirect; }
        finally { _syncingLegacyScope = false; }
    }

    public void SyncLegacySearchScope(int legacyIndex)
    {
        var targetMode = legacyIndex != 0 ? SearchScopeMode.CurrentRecursive : SearchScopeMode.CurrentDirect;
        if (ScopePicker.CurrentSelection.Mode == targetMode)
            return;
        ScopePicker.SelectMode(targetMode);
    }

    public void NotifyLocationChanged(BrowseLocation? location, string? displayName = null)
        => ScopePicker.UpdateCurrentLocation(location, displayName);

    private void OnScopePickerSelectionChanged(SearchScopeSelection selection)
    {
        var settings = _host.GetAppSettings();
        settings.SearchScopeSelectionJson = selection.Serialize();
        _ = SaveScopePreferenceSafeAsync();

        _coordinator?.InvalidateSearchRequest();

        _syncingLegacyScope = true;
        try { RegionSearchRecursive = selection.Mode != SearchScopeMode.CurrentDirect; }
        finally { _syncingLegacyScope = false; }

        if (IsRegionSearchActive && _regionInput is { } input)
            _ = QueueRegionSearchAsync(input.Path, input.Region, input.Mode, immediate: true);
    }

    private async Task SaveScopePreferenceSafeAsync()
    {
        try { await _host.SaveSettingsAsync(); }
        catch (Exception ex) { AppLogger.Warn($"[SearchScope] 保存搜索范围失败: {ex.Message}"); }
    }

    partial void OnUseRegionSearchOnImageDropChanged(bool value) =>
        _host.GetAppSettings().UseRegionSearchOnImageDrop = value;

    internal void AttachHost(
        object suggestionMessageRecipient,
        HostCallbacks host,
        Action<string> setCurrentTagFilter,
        Func<CancellationToken, Task<MediaScopeSnapshot?>> getSearchScopeAsync,
        Action<TagCount> addTagSearchSuggestion,
        Func<bool> getIsVirtualLocation,
        Func<List<string>> getActiveFileList,
        Func<bool> getShowAllSubfolders,
        Func<string> getCurrentFolder,
        Func<ImageDisplayMode> getDisplayMode,
        Func<object?> beginFolderLocationRequest,
        Func<object?, bool> isFolderLocationRequestCurrent,
        Func<string, bool, bool, Func<bool>, Task<FolderTreeNode?>> expandAndHighlightFolderAsync,
        Func<string, List<string>, FolderTreeNode, object?, string, Func<bool>, Task<bool>> switchFolderLightweightAsync,
        Func<int, Task> showPageAsync,
        Action invokeScrollToSelected,
        Action<string[]> schedulePerceptualHashRepair,
        Func<TagSuggestionMode> getTagSuggestionMode, Action<TagSuggestionMode> setTagSuggestionMode,
        Func<int> getSearchResultSuggestionVersion, Action<int> setSearchResultSuggestionVersion,
        Func<int> getTagSuggestionVersion, Func<int> incrementTagSuggestionVersion,
        Func<string> getTagSearchText, Action<string> setTagSearchText,
        Func<string> getCoTagFilterText, Action<string> setCoTagFilterText,
        Action<ObservableCollection<TagCount>> setTagSearchSuggestions,
        Action<bool> setIsTagSearchPopupOpen,
        Func<Task> applyTagSearchDisplayAsync,
        Action notifySuggestionCoTagModeChanged)
    {
        _host = host;
        var pageManager = host.PageManager!;

        _resultNavigator = new SearchResultNavigator(
            _dispatcher, host.GetResultNavigationFiles, getActiveFileList, host.GetIsShowingSearchResult,
            getShowAllSubfolders, getCurrentFolder, host.GetCurrentPage, getDisplayMode,
            () => pageManager.PageSize, host.SetStatusText, beginFolderLocationRequest,
            isFolderLocationRequestCurrent, expandAndHighlightFolderAsync, switchFolderLightweightAsync,
            showPageAsync, host.ReplaceSelectedFiles, invokeScrollToSelected, host.NotifySearchResultInfoChanged);

        _coordinator = new SimilarityAndTextSearchCoordinator(
            _similarService, _regionSearchService, _tagSearch, pageManager,
            host.GetAppSettings, host.GetCurrentPage, host.GetSearchScope, getIsVirtualLocation,
            () => IsRegionSearchActive, host.GetIsShowingSearchResult, host.SetIsShowingSearchResult,
            host.GetSearchScopeSnapshot, host.SetSearchScopeSnapshot, setCurrentTagFilter, host.SetStatusText,
            ExitRegionSearchSessionAsync, () => _tagSuggestions?.Dismiss(), getSearchScopeAsync,
            addTagSearchSuggestion, host.PublishRankedSimilarityResultsAsync,
            (isCurrent, renderPage) => host.RebuildSearchDisplayAsync(isCurrent, renderPage, 0, true),
            host.NotifyFolderSectionSearchStateChanged,
            () => _resultNavigator.NavigateToResultAsync(forcePageReload: true),
            schedulePerceptualHashRepair,
            _scopeResolver,
            host.GetCurrentLocation,
            () => ScopePicker.CurrentSelection);

        _tagSuggestions = new TagSuggestionCoordinator(
            _tagSearch, _messenger, _dispatcher, TagPills,
            getTagSuggestionMode, setTagSuggestionMode,
            getSearchResultSuggestionVersion, setSearchResultSuggestionVersion,
            getTagSuggestionVersion, incrementTagSuggestionVersion,
            getTagSearchText, setTagSearchText, getCoTagFilterText, setCoTagFilterText,
            setTagSearchSuggestions, setIsTagSearchPopupOpen, () => IsRegionSearchActive,
            _coordinator.TryMatchPendingTagSearchScope, host.SetSearchScopeSnapshot,
            applyTagSearchDisplayAsync, notifySuggestionCoTagModeChanged);
        _tagSuggestions.RegisterMessages(suggestionMessageRecipient);
    }

    public void BeginRegionSearchSession(double scrollOffset)
    {
        if (IsRegionSearchActive) return;
        _regionModelLease = _regionSearchService?.BeginSession();
        _regionScrollRestoreIntent = null;
        Interlocked.Increment(ref _regionRequestVersion);
        _host.CancelDisplayFilter();
        _coordinator?.InvalidateSearchRequest();
        _resultNavigator?.IncrementNavigationVersion();
        _regionSnapshot = new(
            _host.GetCurrentPage(),
            _host.GetIsShowingSearchResult(),
            _tagSearch.SearchResultFiles.ToArray(),
            _coordinator?.SnapshotSimilarityScores() ?? new(StringComparer.OrdinalIgnoreCase),
            _coordinator?.SnapshotSimilarityMatchKinds() ?? new(StringComparer.OrdinalIgnoreCase),
            _host.GetSelectedFilePaths().ToArray(),
            _host.GetResultNavigationFiles().ToArray(),
            _resultNavigator?.CurrentResultIndex ?? 0,
            _host.GetStatusText(),
            _host.GetDisplayFilter(),
            _host.GetFolderRatingFilter(),
            _host.GetSearchRatingFilter(),
            _host.GetCurrentLocation(),
            _host.GetSearchScopeSnapshot());
        RegionSearchRestoreOffset = scrollOffset;
        _syncingLegacyScope = true;
        try { RegionSearchRecursive = ScopePicker.CurrentSelection.Mode != SearchScopeMode.CurrentDirect; }
        finally { _syncingLegacyScope = false; }
        _regionInput = null;
        HasRegionSearchResults = false;
        RegionSearchResultCount = 0;
        RegionSearchInputName = "尚未选择图片";
        RegionSearchConditionText = "整图";
        RegionSearchStatus = "选择图片，拖动框选区域以搜索";
        IsRegionSearchActive = true;
    }

    public void SuspendRegionSearch()
    {
        Interlocked.Increment(ref _regionRequestVersion);
        Interlocked.Exchange(ref _regionSessionRequest, null)?.Cancel();
        _host.CancelDisplayFilter();
        _host.PageManager?.CancelCurrentLoads();
        _resultNavigator?.IncrementNavigationVersion();
        IsRegionSearchBusy = false;
        if (IsRegionSearchActive)
            RegionSearchStatus = HasRegionSearchResults ? "正在调整输入，保留上次结果" : "等待输入图片或选区";
    }

    public void StopRegionSearch()
    {
        SuspendRegionSearch();
        RegionSearchStatus = HasRegionSearchResults ? "搜索已停止，保留上次结果" : "搜索已停止";
    }

    public void InvalidateRegionSearchInput()
    {
        _regionInput = null;
        SuspendRegionSearch();
    }

    public void UpdateRegionSearchInputState(string? path, ImageRegion? region, RegionSearchMode mode, bool awaitingSelection)
    {
        if (!IsRegionSearchActive) return;
        RegionSearchInputName = ScreenCaptureGeometry.FormatInputDisplayName(path);
        RegionSearchConditionText = (mode == RegionSearchMode.FindOriginal ? "找原图 · " : "相似内容 · ") +
            (awaitingSelection ? "等待框选" : region is null ? "整图" : "框选区域");
        if (path is null || awaitingSelection)
        {
            InvalidateRegionSearchInput();
            RegionSearchStatus = path is null
                ? "选择图片，拖动框选区域以搜索"
                : HasRegionSearchResults ? "等待框选，保留上次结果" : "请框选搜索区域，或点击搜索整图";
        }
    }

    public Task RefreshRegionSearchSettingsAsync()
    {
        OnPropertyChanged(nameof(RegionSearchResultLimitLabel));
        return IsRegionSearchActive && _regionInput is { } input
            ? QueueRegionSearchAsync(input.Path, input.Region, input.Mode, immediate: true)
            : Task.CompletedTask;
    }

    public async Task QueueRegionSearchAsync(string path, ImageRegion? region, RegionSearchMode mode, bool immediate = false)
    {
        if (!IsRegionSearchActive) return;
        SuspendRegionSearch();
        _regionInput = (path, region, mode);
        RegionSearchInputName = ScreenCaptureGeometry.FormatInputDisplayName(path);
        RegionSearchConditionText = (mode == RegionSearchMode.FindOriginal ? "找原图 · " : "相似内容 · ") +
                                    (region is null ? "整图" : "框选区域");
        var version = _regionRequestVersion;
        var cts = new CancellationTokenSource();
        _regionSessionRequest = cts;
        var token = cts.Token;
        var requestWatch = Stopwatch.StartNew();
        var location = _host.GetCurrentLocation();
        var selection = ScopePicker.CurrentSelection;
        var recursive = selection.Mode != SearchScopeMode.CurrentDirect;
        bool IsCurrent() => IsRegionSearchActive && version == _regionRequestVersion &&
            !token.IsCancellationRequested &&
            (selection.IsLockedCrossLocation || _host.SameLocation(location, _host.GetCurrentLocation()));
        var limit = Math.Clamp(_host.GetAppSettings().SimilaritySearchResultLimit, 1, 500);
        IsRegionSearchBusy = true;
        RegionSearchStatus = immediate ? "正在搜索…" : "等待框选稳定…";
        Task<(RegionSearchResponse Response, MediaScopeSnapshot? Scope)>? worker = null;
        try
        {
            if (!immediate) await Task.Delay(300, token);
            if (!IsCurrent()) return;
            RegionSearchStatus = mode == RegionSearchMode.SimilarContent
                ? "正在找相似内容…首次搜索需要加载模型" : "正在找原图…";
            worker = Task.Run(async () =>
            {
                await _regionInferenceGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    token.ThrowIfCancellationRequested();
                    var enumerationWatch = Stopwatch.StartNew();
                    AppLogger.Info($"RegionSearch.WorkerReady request={version} mode={mode} scopeMode={selection.Mode} waitMs={requestWatch.ElapsedMilliseconds}");
                    var service = _regionSearchService ?? throw new InvalidOperationException("局部搜图服务未配置。");
                    if (_scopeResolver is not null &&
                        service.SupportsIdScopeSearch &&
                        (selection.IsLockedCrossLocation || location is { Kind: BrowseLocationKind.Physical }))
                    {
                        var idScope = await _scopeResolver.ResolveSelectionAsync(selection, location, token).ConfigureAwait(false);
                        AppLogger.Info($"RegionSearch.IdScopeReady request={version} scopeMode={selection.Mode} scopedIds={idScope.EffectiveCount} resolveMs={enumerationWatch.ElapsedMilliseconds}");
                        token.ThrowIfCancellationRequested();
                        var idResponse = await service.SearchInScopeAsync(path, region, idScope, mode, limit, token)
                            .ConfigureAwait(false);
                        var snapshot = location is not null ? new MediaScopeSnapshot(location, recursive, 0, []) : null;
                        return (idResponse, snapshot);
                    }

                    var scope = await _host.ResolveSearchScopeAsync(location, recursive, token).ConfigureAwait(false);
                    var candidates = (scope?.Members.Select(m => m.FilePath) ?? [])
                        .Where(FileTypeConstants.IsImageFile).ToArray();
                    AppLogger.Info($"RegionSearch.ScopeReady request={version} candidates={candidates.Length} enumerateMs={enumerationWatch.ElapsedMilliseconds}");
                    token.ThrowIfCancellationRequested();
                    var response = await service.SearchAsync(path, region, candidates, mode, limit, token)
                        .ConfigureAwait(false);
                    return (response, scope);
                }
                finally { _regionInferenceGate.Release(); }
            }, token);
            var (result, searchScope) = await worker.WaitAsync(token);
            if (!IsCurrent()) return;
            var publishWatch = Stopwatch.StartNew();
            await _dispatcher.InvokeAsync(async () =>
            {
                if (!IsCurrent()) return;
                await _host.PublishRankedSimilarityResultsAsync(result.Results, IsCurrent, token, searchScope);
                if (!IsCurrent()) return;
                HasRegionSearchResults = true;
                RegionSearchResultCount = result.Results.Count;
                RegionSearchStatus = $"找到 {result.Results.Count} 张图片，向量覆盖 {result.IndexedImages}/{result.CandidateImages} 张";
                if (result.IndexedImages == 0) RegionSearchStatus += "；请在设置中建立对应向量索引";
                _host.SetStatusText(RegionSearchStatus);
            });
            if (IsCurrent())
                AppLogger.Info($"RegionSearch.Published request={version} mode={mode} results={result.Results.Count} publishMs={publishWatch.ElapsedMilliseconds} totalMs={requestWatch.ElapsedMilliseconds}");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (IsCurrent()) RegionSearchStatus = $"搜索失败：{ex.Message}";
            });
        }
        finally
        {
            await _dispatcher.InvokeAsync(() => { if (IsCurrent()) IsRegionSearchBusy = false; });
            Interlocked.CompareExchange(ref _regionSessionRequest, null, cts);
            if (worker is { IsCompleted: false }) _ = DisposeRegionWorkerAsync(worker, cts);
            else { _ = worker?.Exception; cts.Dispose(); }
        }
    }

    private static async Task DisposeRegionWorkerAsync(Task worker, CancellationTokenSource cts)
    {
        try { await worker.ConfigureAwait(false); }
        catch (Exception) { /* Observe failures from an invalidated request. */ }
        finally { cts.Dispose(); }
    }

    public async Task ExitRegionSearchSessionAsync()
    {
        if (!IsRegionSearchActive) return;
        SuspendRegionSearch();
        ReleaseRegionModelLease();
        var exitVersion = _regionRequestVersion;
        var folderVersion = _host.GetFolderViewRequestVersion();
        var searchVersion = _coordinator?.CurrentRequestVersion ?? 0;
        bool IsCurrentExit() => exitVersion == _regionRequestVersion && !IsRegionSearchActive &&
            folderVersion == _host.GetFolderViewRequestVersion() && searchVersion == (_coordinator?.CurrentRequestVersion ?? 0);
        var snapshot = _regionSnapshot;
        _regionSnapshot = null;
        _regionInput = null;
        IsRegionSearchActive = false;
        HasRegionSearchResults = false;
        if (snapshot is null || !_host.SameLocation(snapshot.Location, _host.GetCurrentLocation())) return;
        _host.SetSearchScopeSnapshot(snapshot.SearchScope);
        _tagSearch.SearchResultFiles = snapshot.Results.ToList();
        _coordinator?.RestoreSimilarityResults(snapshot.Scores, snapshot.Kinds);
        _host.SetIsShowingSearchResult(snapshot.ShowingSearch);
        _host.SetDisplayFilter(snapshot.Filter);
        _host.SetFolderRatingFilter(snapshot.FolderRatings);
        _host.SetSearchRatingFilter(snapshot.SearchRatings);
        _host.NotifyFolderSectionSearchStateChanged();
        if (!await _host.RebuildSearchDisplayAsync(IsCurrentExit, true, snapshot.Page, false)) return;
        if (!IsCurrentExit()) return;
        _host.ReplaceSelectedFiles(snapshot.Selection);
        if (_resultNavigator is not null) _resultNavigator.CurrentResultIndex = snapshot.ResultIndex;
        _host.SetStatusText(snapshot.Status);
        _host.NotifyHasSearchResultsChanged();
        _host.NotifySearchResultInfoChanged();
        _regionScrollRestoreIntent = (exitVersion, folderVersion, searchVersion);
    }

    public void ReleaseRegionModelLease() => Interlocked.Exchange(ref _regionModelLease, null)?.Dispose();

    public void AbandonRegionSearchSession()
    {
        if (!IsRegionSearchActive) return;
        SuspendRegionSearch();
        ReleaseRegionModelLease();
        _regionSnapshot = null;
        _regionInput = null;
        _regionScrollRestoreIntent = null;
        IsRegionSearchActive = false;
        HasRegionSearchResults = false;
    }

    public void RemapRegionSnapshot(IReadOnlyDictionary<string, string> browsePaths, MediaScopeSnapshot? newSearchScope)
    {
        if (_regionSnapshot is not { } snapshot) return;
        var paths = snapshot.SearchScope is { } scope && newSearchScope is not null
            ? scope.MatchPathsById(newSearchScope)
            : browsePaths;
        var selection = snapshot.ShowingSearch ? paths : browsePaths;
        var scores = new Dictionary<string, float>(snapshot.Scores, StringComparer.OrdinalIgnoreCase);
        var kinds = new Dictionary<string, SimilarityMatchKind>(snapshot.Kinds, StringComparer.OrdinalIgnoreCase);
        MainWindowViewModel.RemapPathDictionary(scores, paths);
        MainWindowViewModel.RemapPathDictionary(kinds, paths);
        _regionSnapshot = snapshot with
        {
            Results = MainWindowViewModel.TranslatePaths(snapshot.Results, paths).ToArray(),
            Selection = MainWindowViewModel.TranslatePaths(snapshot.Selection, selection).ToArray(),
            Navigation = MainWindowViewModel.TranslatePaths(snapshot.Navigation, paths).ToArray(),
            Scores = scores,
            Kinds = kinds,
            FolderRatings = MainWindowViewModel.RemapRatingFilter(snapshot.FolderRatings, browsePaths),
            SearchRatings = MainWindowViewModel.RemapRatingFilter(snapshot.SearchRatings, paths),
            SearchScope = newSearchScope
        };
    }

    public void RemoveFilesFromRegionSnapshot(HashSet<string> removedPaths)
    {
        if (IsRegionSearchActive) SuspendRegionSearch();
        else Interlocked.Increment(ref _regionRequestVersion);
        if (_regionSnapshot is not { } snapshot) return;
        var removed = new HashSet<string>(removedPaths, StringComparer.OrdinalIgnoreCase);
        var previousResult = snapshot.ResultIndex >= 0 && snapshot.ResultIndex < snapshot.Navigation.Length
            ? snapshot.Navigation[snapshot.ResultIndex] : null;
        var results = snapshot.Results.Where(path => !removed.Contains(path)).ToArray();
        var navigation = snapshot.Navigation.Where(path => !removed.Contains(path)).ToArray();
        var index = previousResult is null ? -1 : Array.FindIndex(navigation,
            path => string.Equals(path, previousResult, StringComparison.OrdinalIgnoreCase));
        _regionSnapshot = snapshot with
        {
            Results = results,
            Scores = snapshot.Scores.Where(pair => !removed.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase),
            Kinds = snapshot.Kinds.Where(pair => !removed.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase),
            Selection = snapshot.Selection.Where(path => !removed.Contains(path)).ToArray(),
            Navigation = navigation,
            FolderRatings = MainWindowViewModel.RemoveRatingFilterPaths(snapshot.FolderRatings, removed),
            SearchRatings = MainWindowViewModel.RemoveRatingFilterPaths(snapshot.SearchRatings, removed),
            ResultIndex = index >= 0 ? index : Math.Clamp(snapshot.ResultIndex, 0, Math.Max(0, navigation.Length - 1))
        };
    }

    public async Task SaveImageDropPreferenceAsync()
    {
        try { await _host.SaveSettingsAsync(); }
        catch (Exception ex) { _host.SetStatusText($"拖入搜索设置本次已生效，但未保存：{ex.Message}"); }
    }

    public void Shutdown()
    {
        _coordinator?.Shutdown();
        _tagSuggestions?.InvalidateRequest();
        _tagSearch.Dispose();
    }
}
