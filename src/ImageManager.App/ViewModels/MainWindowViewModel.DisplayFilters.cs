using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using System.Diagnostics;

namespace ImageManager.App.ViewModels;

internal sealed record AppliedRatingFilter(int Threshold, IReadOnlyDictionary<string, int?> Ratings);

public partial class MainWindowViewModel
{
    [ObservableProperty] private DisplayFilterOptions _displayFilter = new();
    [ObservableProperty] private bool _isDisplayFilterBusy;
    [ObservableProperty] private int _displayFilterSourceCount;
    [ObservableProperty] private int _displayFilterUnknownCount;
    private List<string> _displayFilteredFiles = new();
    private List<string> _filteredNavigationFiles = new();
    private HashSet<string> _displayFilterUnknownPaths = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _displayFilterCts;
    private int _displayFilterVersion;
    private int _publishedDisplayFilterVersion = -1;

    private AppliedRatingFilter? _folderRatingFilter;
    private AppliedRatingFilter? _searchRatingFilter;

    public bool HasDisplayFilter => DisplayFilter.IsActive;
    public bool HasTypeFilter => DisplayFilter.TypeId != null;
    public bool HasOrientationFilter => DisplayFilter.Orientation != MediaOrientation.All;
    public bool HasContentRatingFilter => !DisplayFilter.IncludesAllContentRatings;
    public bool HasPersonalRatingFilter => DisplayFilter.PersonalRatingGreaterThan.HasValue;
    public string PersonalRatingFilterText => $"评分大于 {DisplayFilter.PersonalRatingGreaterThan} 分 ×";
    public string DisplayFilterButtonText => HasDisplayFilter
        ? $"显示筛选 ({(HasTypeFilter ? 1 : 0) + (HasOrientationFilter ? 1 : 0) + (HasContentRatingFilter ? 1 : 0) + (HasPersonalRatingFilter ? 1 : 0)}) ▾" : "显示筛选 ▾";
    public string TypeFilterText => "类型：" + (FileTypeConstants.SupportedTypes
        .FirstOrDefault(t => t.Id == DisplayFilter.TypeId)?.DisplayName ?? "全部") + " ×";
    public string OrientationFilterText => "方向：" + (DisplayFilter.Orientation switch
    {
        MediaOrientation.Landscape => "横向", MediaOrientation.Portrait => "竖向",
        MediaOrientation.Square => "正方形", _ => "不限"
    }) + (DisplayFilter.IncludeUnknownDimensions ? "（含尺寸未知）" : "") + " ×";
    public string ContentRatingFilterText => "年龄分级：" + string.Join("、", new[]
    {
        (ContentRatingFilter.General, "全年龄"),
        (ContentRatingFilter.Sensitive, "敏感"),
        (ContentRatingFilter.Questionable, "大尺度"),
        (ContentRatingFilter.Explicit, "R-18")
    }.Where(entry => DisplayFilter.ContentRatings.HasFlag(entry.Item1)).Select(entry => entry.Item2)) + " ×";
    public string DisplayFilterCountText => IsDisplayFilterBusy ? "正在筛选…"
        : $"显示 {ActiveFileList.Count} / {DisplayFilterSourceCount} 个文件";
    public string DisplayFilterUnknownText => HasOrientationFilter
        ? $"尺寸未知：{DisplayFilterUnknownCount} 个文件" : "";
    public bool IsDisplayFilterEmpty => HasDisplayFilter && !IsDisplayFilterBusy && ActiveFileList.Count == 0;

    private void NotifyDisplayFilterState()
    {
        QueueDetailsSelectionRefresh();
        OnPropertyChanged(nameof(HasDisplayFilter));
        OnPropertyChanged(nameof(HasTypeFilter));
        OnPropertyChanged(nameof(HasOrientationFilter));
        OnPropertyChanged(nameof(HasContentRatingFilter));
        OnPropertyChanged(nameof(HasPersonalRatingFilter));
        OnPropertyChanged(nameof(PersonalRatingFilterText));
        OnPropertyChanged(nameof(DisplayFilterButtonText));
        OnPropertyChanged(nameof(TypeFilterText));
        OnPropertyChanged(nameof(OrientationFilterText));
        OnPropertyChanged(nameof(ContentRatingFilterText));
        OnPropertyChanged(nameof(DisplayFilterCountText));
        OnPropertyChanged(nameof(DisplayFilterUnknownText));
        OnPropertyChanged(nameof(IsDisplayFilterEmpty));
        OnPropertyChanged(nameof(ActiveFileList));
        OnPropertyChanged(nameof(WorkspaceCountText));
        OnPropertyChanged(nameof(SearchResultInfo));
        OnPropertyChanged(nameof(HasSearchResults));
    }

    public async Task ApplyDisplayFilterAsync(DisplayFilterOptions options)
    {
        if (options.TypeId != null && !FileTypeConstants.SupportedTypes.Any(t => t.Id == options.TypeId))
            options = options with { TypeId = null };
        var type = FileTypeConstants.SupportedTypes.FirstOrDefault(t => t.Id == options.TypeId);
        if (type is { SupportsDimensions: false }) options = options with { Orientation = MediaOrientation.All };
        await RebuildDisplayFilterAsync(requestedOptions: options);
    }

    [RelayCommand]
    public Task ResetDisplayFilterAsync() => ApplyDisplayFilterAsync(new());
    [RelayCommand]
    public Task RemoveTypeFilterAsync() => ApplyDisplayFilterAsync(DisplayFilter with { TypeId = null });
    [RelayCommand]
    public Task RemoveOrientationFilterAsync() => ApplyDisplayFilterAsync(DisplayFilter with
        { Orientation = MediaOrientation.All, IncludeUnknownDimensions = true });
    [RelayCommand]
    public Task RemoveContentRatingFilterAsync() => ApplyDisplayFilterAsync(DisplayFilter with
        { ContentRatings = ContentRatingFilter.All });

    [RelayCommand]
    public Task RemovePersonalRatingFilterAsync() => ApplyDisplayFilterAsync(DisplayFilter with
        { PersonalRatingGreaterThan = null });

    private void CancelDisplayFilter()
    {
        ++_displayFilterVersion;
        _displayFilterCts?.Cancel();
        IsDisplayFilterBusy = false;
        // The owning operation disposes its CTS after its worker has stopped.
    }

    internal static AppliedRatingFilter? RemoveRatingFilterPaths(AppliedRatingFilter? filter, HashSet<string> removedPaths) =>
        filter is null ? null : filter with
        {
            Ratings = filter.Ratings.Where(pair => !removedPaths.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase)
        };

    private async Task<AppliedRatingFilter?> ReadRatingFilterAsync(
        IReadOnlyList<string> paths, DisplayFilterOptions options, AppliedRatingFilter? previous, CancellationToken token)
    {
        if (options.PersonalRatingGreaterThan is not { } threshold)
            return null;

        var ratings = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (previous?.Threshold == threshold && previous.Ratings.TryGetValue(path, out var rating))
                ratings[path] = rating;
            else
                missing.Add(path);
        }

        if (missing.Count > 0)
        {
            var loaded = await _metaRepo.GetPersonalRatingsByPathsAsync(missing, token).ConfigureAwait(false);
            foreach (var path in missing)
                ratings[path] = loaded.TryGetValue(path, out var rating) ? rating : null;
        }
        return new(threshold, ratings);
    }

    private Task<DisplayFilterResult> FilterDisplayPathsAsync(
        IReadOnlyList<string> paths, DisplayFilterOptions options, AppliedRatingFilter? ratingFilter, CancellationToken token) =>
        Task.Run(() => DisplayFileFilter.ApplyAsync(paths, options,
            async (candidates, ct) =>
            {
                var dimensions = new Dictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase);
                foreach (var batch in candidates.Chunk(500))
                {
                    ct.ThrowIfCancellationRequested();
                    foreach (var entry in await _metaRepo.GetDimensionsByPathsAsync(batch.ToList()))
                        dimensions[entry.Key] = entry.Value;
                }
                return dimensions;
            },
            async (candidates, ct) =>
            {
                var ratings = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var batch in candidates.Chunk(500))
                {
                    ct.ThrowIfCancellationRequested();
                    foreach (var entry in await _metaRepo.GetSystemRatingsByPathsAsync(batch.ToList()))
                        ratings[entry.Key] = entry.Value;
                }
                return ratings;
            },
            _thumbCache.GetDimensionsOrUnknown, token, ratingFilter?.Ratings), token);

    /// <summary>Snapshots input before background work, then atomically publishes the latest result.</summary>
    private Task<bool> UpdateDisplayFilterAsync(bool preserveNavigation = false) =>
        UpdateDisplayFilterCoreAsync(preserveNavigation);

    private async Task<bool> UpdateDisplayFilterCoreAsync(
        bool preserveNavigation = false, DisplayFilterOptions? requestedOptions = null,
        bool newSearch = false, Func<bool>? isCurrent = null, bool preserveContinuousUntilReady = false)
    {
        CancelDisplayFilter();
        if (!preserveNavigation) SearchWorkspace.ResultNavigator.IncrementNavigationVersion();
        var version = _displayFilterVersion;
        var cts = new CancellationTokenSource();
        _displayFilterCts = cts;
        var token = cts.Token;
        var options = requestedOptions ?? DisplayFilter;
        var previousFolderRatings = requestedOptions is null ? _folderRatingFilter : null;
        var previousSearchRatings = requestedOptions is null && !newSearch ? _searchRatingFilter : null;
        var showingSearch = IsShowingSearchResult;
        var sourceList = showingSearch ? SearchWorkspace.TagSearch.SearchResultFiles : _allFiles;
        IReadOnlyList<string> source = options.IsActive ? sourceList.ToArray() : sourceList;
        var navigationList = !showingSearch && SearchCoordinator.HasSimilarityScores
            ? SearchWorkspace.TagSearch.SearchResultFiles : null;
        IReadOnlyList<string>? navigationSource = options.IsActive
            ? navigationList?.ToArray() ?? Array.Empty<string>()
            : navigationList;
        bool CanPublish() => version == _displayFilterVersion && !token.IsCancellationRequested &&
            isCurrent?.Invoke() != false &&
            IsShowingSearchResult == showingSearch &&
            ReferenceEquals(sourceList, showingSearch ? SearchWorkspace.TagSearch.SearchResultFiles : _allFiles) &&
            (navigationList is null || ReferenceEquals(navigationList, SearchWorkspace.TagSearch.SearchResultFiles));

        IsDisplayFilterBusy = true;
        NotifyDisplayFilterState();
        try
        {
            var filterStopwatch = Stopwatch.StartNew();
            if (!options.IsActive)
            {
                if (!CanPublish()) return false;
                DisplayFilter = options;
                _folderRatingFilter = null;
                _searchRatingFilter = null;
                _displayFilteredFiles = sourceList;
                _filteredNavigationFiles = navigationList ?? new();
                _displayFilterUnknownPaths.Clear();
                if (preserveContinuousUntilReady && DisplayMode == ImageDisplayMode.Continuous && sourceList.Count > 0)
                    CancelContinuousGeometryWorkPreservingSource();
                else
                    InvalidateContinuousDisplayGeometry();
                DisplayFilterSourceCount = sourceList.Count;
                DisplayFilterUnknownCount = 0;
                _publishedDisplayFilterVersion = version;
                ReconcileSelectionWithPublishedResults();
                PerfLogger.Log($"[SortPerf] filter_publish_ms={filterStopwatch.ElapsedMilliseconds} count={sourceList.Count} active=false");
                if (!preserveNavigation) SearchWorkspace.ResultNavigator.CurrentResultIndex = 0;
                return true;
            }

            var sourceRatings = await ReadRatingFilterAsync(source, options,
                showingSearch ? previousSearchRatings : previousFolderRatings, token);
            var result = await FilterDisplayPathsAsync(source, options, sourceRatings, token);
            AppliedRatingFilter? navigationRatings = null;
            var navigation = new DisplayFilterResult(new(), 0);
            if (navigationSource is { Count: > 0 })
            {
                navigationRatings = await ReadRatingFilterAsync(navigationSource, options, previousSearchRatings, token);
                navigation = await FilterDisplayPathsAsync(navigationSource, options, navigationRatings, token);
            }

            if (!CanPublish()) return false;
            DisplayFilter = options;
            _folderRatingFilter = showingSearch ? previousFolderRatings : sourceRatings;
            _searchRatingFilter = showingSearch ? sourceRatings : navigationRatings;
            _displayFilteredFiles = result.Files;
            _filteredNavigationFiles = navigation.Files;
            _displayFilterUnknownPaths = result.UnknownDimensionsPaths ?? new(StringComparer.OrdinalIgnoreCase);
            if (preserveContinuousUntilReady && DisplayMode == ImageDisplayMode.Continuous && result.Files.Count > 0)
                CancelContinuousGeometryWorkPreservingSource();
            else
                InvalidateContinuousDisplayGeometry();
            DisplayFilterSourceCount = source.Count;
            DisplayFilterUnknownCount = result.UnknownDimensionsCount;
            _publishedDisplayFilterVersion = version;
            ReconcileSelectionWithPublishedResults();
            PerfLogger.Log($"[SortPerf] filter_publish_ms={filterStopwatch.ElapsedMilliseconds} count={result.Files.Count} active={options.IsActive}");
            if (!preserveNavigation) SearchWorkspace.ResultNavigator.CurrentResultIndex = 0;
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            if (CanPublish())
            {
                StatusText = $"筛选失败：{ex.Message}";
                AppLogger.Warn($"Display filter failed: {ex}");
            }
            return false;
        }
        finally
        {
            if (version == _displayFilterVersion)
            {
                IsDisplayFilterBusy = false;
                NotifyDisplayFilterState();
            }
            if (ReferenceEquals(_displayFilterCts, cts)) _displayFilterCts = null;
            cts.Dispose();
        }
    }

    private void SetDisplayPaging()
    {
        TotalPages = (ActiveFileList.Count + _pageManager.PageSize - 1) / _pageManager.PageSize;
        if (PageNumbers.Count == TotalPages) return;

        // Replacing the picker items can update its two-way SelectedIndex binding.
        var wasNavigating = _isNavigating;
        _isNavigating = true;
        try
        {
            PageNumbers = new ObservableCollection<int>(Enumerable.Range(1, TotalPages));
        }
        finally
        {
            _isNavigating = wasNavigating;
        }
    }

    private async Task<bool> RebuildDisplayFilterAsync(
        int? preferredPage = null, bool renderPage = true, DisplayFilterOptions? requestedOptions = null,
        bool newSearch = false, Func<bool>? isCurrent = null, bool preserveScrollAnchor = false)
    {
        if (!await UpdateDisplayFilterCoreAsync(
                requestedOptions: requestedOptions,
                newSearch: newSearch,
                isCurrent: isCurrent,
                preserveContinuousUntilReady: preserveScrollAnchor))
            return false;
        var version = _displayFilterVersion;
        _pageManager.CancelCurrentLoads(releaseContinuousBytes: !(preserveScrollAnchor && DisplayMode == ImageDisplayMode.Continuous));
        _pageManager.InvalidateCache();
        SetDisplayPaging();
        if (TotalPages == 0)
        {
            _isNavigating = true;
            CurrentPage = 0;
            _isNavigating = false;
            Images = new();
            LoadedInfoText = "";
            StatusText = HasDisplayFilter ? "没有符合当前筛选的文件" : "没有可显示的文件";
        }
        else if (renderPage)
        {
            await ShowPageAsync(Math.Clamp(preferredPage ?? 0, 0, TotalPages - 1), preserveScrollAnchor);
            if (version == _displayFilterVersion && isCurrent?.Invoke() != false)
                StatusText = DisplayFilterCountText;
        }
        else
        {
            // Search jump navigation publishes the new file snapshot first,
            // then renders the target page once. Rendering the old page here
            // causes a visible refresh before the actual jump.
            StatusText = DisplayFilterCountText;
        }
        return version == _displayFilterVersion && isCurrent?.Invoke() != false;
    }

    private async Task ApplyTagSearchDisplayAsync()
    {
        SearchCoordinator.ClearSimilarityResults();
        IsShowingSearchResult = true;
        var source = SearchWorkspace.TagSearch.SearchResultFiles;
        var order = CurrentSortOrder;
        var scope = CurrentSortScope;
        var searchSource = _searchScopeSnapshot;
        var recursive = searchSource?.Recursive ?? false;
        var sortVersion = Volatile.Read(ref _sortRequestVersion);
        var searchVersion = SearchCoordinator.CurrentRequestVersion;
        bool IsCurrent() => IsShowingSearchResult &&
            ReferenceEquals(source, SearchWorkspace.TagSearch.SearchResultFiles) &&
            sortVersion == Volatile.Read(ref _sortRequestVersion) &&
            searchVersion == SearchCoordinator.CurrentRequestVersion && order == CurrentSortOrder && scope == CurrentSortScope;

        var sorted = source.ToList();
        while (IsCurrent())
        {
            var metadataVersion = Volatile.Read(ref _fileSortMetadataVersion);
            try
            {
                await SortFilesAsync(sorted, order, recursive, scope, CancellationToken.None, searchSource);
            }
            catch (Exception ex)
            {
                if (IsCurrent()) StatusText = $"读取排序数据失败：{ex.Message}";
                return;
            }

            if (metadataVersion == Volatile.Read(ref _fileSortMetadataVersion))
                break;
        }

        if (!IsCurrent()) return;
        SearchWorkspace.TagSearch.SearchResultFiles = sorted;
        await RebuildDisplayFilterAsync(newSearch: true, isCurrent: () =>
            searchVersion == SearchCoordinator.CurrentRequestVersion && IsShowingSearchResult &&
            ReferenceEquals(sorted, SearchWorkspace.TagSearch.SearchResultFiles));
    }
}
