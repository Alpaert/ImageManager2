using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageManager.App.Controls;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.ViewModels;

public partial class MainWindowViewModel
{
    public Task<bool> PrepareContinuousDisplayGeometryAsync(
        double containerWidth,
        CancellationToken cancellationToken = default,
        bool preserveExistingUntilReady = false) =>
        _continuousGeometry.PrepareAsync(containerWidth, cancellationToken, preserveExistingUntilReady);

    /// <summary>
    /// Reflows an already published continuous result for a new viewport width.
    /// This intentionally reuses its frozen paths, sizes, and item source: a resize
    /// must not clear visible thumbnails, query SQLite, or invoke video metadata.
    /// </summary>
    public Task<bool> ReflowContinuousDisplayGeometryAsync(
        double containerWidth,
        CancellationToken cancellationToken = default) =>
        _continuousGeometry.ReflowAsync(containerWidth, cancellationToken);

    /// <summary>
    /// Cancels outstanding geometry work and drops the lightweight snapshot. This
    /// deliberately does not start a replacement build: the future virtualizing
    /// view owns when a new container width is available.
    /// </summary>
    private void InvalidateContinuousDisplayGeometry() =>
        _continuousGeometry.Invalidate();

    private void CancelContinuousGeometryWorkPreservingSource() =>
        _continuousGeometry.CancelWorkPreservingSource();

    private Task<bool> ApplyContinuousDeletionAsync(
        ContinuousImageItemSource source,
        ContinuousDisplayGeometrySnapshot snapshot,
        HashSet<string> deletedPaths) =>
        _continuousGeometry.ApplyDeletionAsync(source, snapshot, deletedPaths);

    private ImageDisplayRange _continuousRetainedRange;
    private ContinuousScrollDirection _continuousPrefetchDirection;

    /// <summary>
    /// Coordinates state retained by the continuous panel. The panel has already
    /// materialized its bounded range before reporting it, so visible thumbnail
    /// work can only observe cached items and can never create a full result set.
    /// This method is called on the UI thread by the window hosting that panel.
    /// </summary>
    public void UpdateContinuousDisplayViewport(
        ImageDisplayRange visibleRange,
        ImageDisplayRange retainedRange,
        ContinuousScrollDirection scrollDirection = ContinuousScrollDirection.None,
        bool resumeFromScrollIdle = false)
    {
        var source = ContinuousImageItemSource;
        if (DisplayMode != ImageDisplayMode.Continuous || source is null)
            return;

        if (!ReferenceEquals(_continuousViewportSource, source))
        {
            CancelContinuousViewportThumbnailLoad();
            _continuousViewportSource = source;
        }

        var prefetchRange = GetContinuousPrefetchRange(visibleRange, scrollDirection, source.Count);
        if (!resumeFromScrollIdle && _continuousViewportThumbnailCts is not null && _continuousVisibleRange == visibleRange &&
            _continuousRetainedRange == retainedRange && _continuousPrefetchRange == prefetchRange &&
            _continuousPrefetchDirection == scrollDirection)
            return;

        source.UpdateRetainedRange(CombineRanges(retainedRange, prefetchRange, source.Count));
        _continuousVisibleRange = visibleRange;
        _continuousRetainedRange = retainedRange;
        _continuousPrefetchRange = prefetchRange;
        _continuousPrefetchDirection = scrollDirection;
        if (!visibleRange.IsEmpty)
            UpdateVirtualContinuousPage(visibleRange.StartIndex);

        var cts = _continuousViewportThumbnailCts ??= new CancellationTokenSource();
        PublishContinuousThumbnailWindow(source, cts.Token);
    }

    private bool RefreshContinuousViewportThumbnailsAfterZoom()
    {
        if (DisplayMode != ImageDisplayMode.Continuous || ContinuousImageItemSource is not { } source)
            return false;

        // The virtualizing panel owns which items exist. Keep the old bytes on its
        // current visible and prefetch items until each replacement has succeeded.
        // Retained items are already materialized but may cross into the viewport
        // before being evicted. Mark them now, then schedule only active ranges.
        foreach (var item in source.GetAllCachedItems())
        {
            if (item.ThumbnailData is { Length: > 0 })
            {
                item.IsRefreshingThumbnail = true;
                item.IsLoading = false;
            }
            else if (!item.HasNoPreview)
            {
                item.IsLoaded = false;
                item.IsLoading = true;
            }
        }

        if (!ReferenceEquals(_continuousViewportSource, source))
            return true;

        _continuousViewportThumbnailCts?.Cancel();
        _continuousViewportThumbnailCts?.Dispose();
        var cts = new CancellationTokenSource();
        _continuousViewportThumbnailCts = cts;
        PublishContinuousThumbnailWindow(source, cts.Token, forceRefresh: true);
        return true;
    }

    private void PublishContinuousThumbnailWindow(
        ContinuousImageItemSource source,
        CancellationToken cancellationToken,
        bool forceRefresh = false)
    {
        var visible = source.GetCachedItems(_continuousVisibleRange);
        var retained = source.GetCachedItems(_continuousRetainedRange);
        var prefetch = source.GetOrCreateItems(_continuousPrefetchRange);
        if (_continuousPrefetchDirection == ContinuousScrollDirection.Up)
            prefetch = prefetch.Reverse().ToArray();

        _pageManager.UpdateContinuousThumbnailWindow(visible, retained, prefetch, cancellationToken, forceRefresh);
        if (!_pageManager.IsScrollActive)
        {
            _ = HydratePersonalRatingsAsync(visible.Concat(prefetch).Distinct().ToArray(), cancellationToken);
            if (ShowTags && visible.Count > 0)
                _ = TagCatalog.PreloadTagsForFilesAsync(visible.Select(item => item.FilePath).ToList(), cancellationToken);
        }
    }

    /// <summary>
    /// Returns existing item projections only. It never materializes additional
    /// continuous items merely to service a context-menu command.
    /// </summary>
    public IReadOnlyList<ImageViewItem> GetMaterializedThumbnailItems(IEnumerable<string> filePaths)
    {
        var paths = new HashSet<string>(
            filePaths.Where(path => !string.IsNullOrWhiteSpace(path)),
            StringComparer.OrdinalIgnoreCase);
        if (paths.Count == 0)
            return Array.Empty<ImageViewItem>();

        return Images
            .Concat(_pageManager.GetCachedItemsForRatings(paths))
            .Concat(ContinuousImageItemSource?.GetAllCachedItems() ?? Array.Empty<ImageViewItem>())
            .Where(item => paths.Contains(item.FilePath))
            .Distinct()
            .ToArray();
    }

    private void CancelContinuousViewportThumbnailLoad()
    {
        _continuousViewportThumbnailCts?.Cancel();
        _continuousViewportThumbnailCts?.Dispose();
        _continuousViewportThumbnailCts = null;
        _pageManager.ClearContinuousViewport();
        _continuousViewportSource = null;
        InvalidateContinuousThumbnailRanges();
    }

    private void InvalidateContinuousThumbnailRanges()
    {
        _continuousVisibleRange = default;
        _continuousRetainedRange = default;
        _continuousPrefetchRange = default;
        _continuousPrefetchDirection = ContinuousScrollDirection.None;
    }

    internal static ImageDisplayRange GetContinuousPrefetchRange(
        ImageDisplayRange visibleRange,
        ContinuousScrollDirection scrollDirection,
        int totalCount)
    {
        if (visibleRange.IsEmpty || totalCount <= 0)
            return default;

        var count = (int)Math.Min(64, 3L * visibleRange.Count);
        if (scrollDirection == ContinuousScrollDirection.Up)
        {
            var end = Math.Clamp(visibleRange.StartIndex, 0, totalCount);
            var start = Math.Max(0, end - count);
            return new ImageDisplayRange(start, end - start);
        }

        var next = Math.Clamp(visibleRange.EndExclusive, 0, totalCount);
        return new ImageDisplayRange(next, Math.Min(count, totalCount - next));
    }

    private static ImageDisplayRange CombineRanges(
        ImageDisplayRange first,
        ImageDisplayRange second,
        int totalCount)
    {
        if (second.IsEmpty)
            return first;
        if (first.IsEmpty)
            return second;

        var start = Math.Max(0, Math.Min(first.StartIndex, second.StartIndex));
        var end = Math.Min(totalCount, Math.Max(first.EndExclusive, second.EndExclusive));
        return new ImageDisplayRange(start, Math.Max(0, end - start));
    }

    public double PreSearchScrollOffset { get; set; }
    public event Action? ScrollRestoreRequested;



    // ==================== Paging ====================

    public async Task ApplyThumbnailSettingsAsync()
    {
        var oldPageSize = _pageManager.PageSize;
        var pageSize = ImagePaging.Clamp(AppSettings.ImagesPerPage);
        AppSettings.ImagesPerPage = pageSize;
        _pageManager.PageSize = pageSize;
        SyncUISettingsFromAppData();

        if (DisplayMode == ImageDisplayMode.Paged)
        {
            var anchorIndex = SelectedFilePaths
                .Select(path => ActiveFileList.FindIndex(file =>
                    string.Equals(file, path, StringComparison.OrdinalIgnoreCase)))
                .FirstOrDefault(index => index >= 0);

            if (anchorIndex < 0)
                anchorIndex = CurrentPage * oldPageSize;

            if (ActiveFileList.Count == 0)
            {
                _isNavigating = true;
                CurrentPage = 0;
                _isNavigating = false;
                Images = new();
                LoadedInfoText = string.Empty;
            }
            else
            {
                anchorIndex = Math.Clamp(anchorIndex, 0, ActiveFileList.Count - 1);
                SetDisplayPaging();
                await ShowPageAsync(anchorIndex / pageSize);
            }
        }

        await SaveSettingsAsync();
    }

    [RelayCommand]
    private async Task PrevPageAsync() { if (CurrentPage > 0) await ShowPageAsync(CurrentPage - 1); }

    [RelayCommand]
    private async Task NextPageAsync() { if (CurrentPage < TotalPages - 1) await ShowPageAsync(CurrentPage + 1); }

    private bool _preserveContinuousScrollAnchorOnNextRefresh;

    /// <summary>The owning view rebuilds continuous layout using its viewport width.</summary>
    public event Func<int, Task>? ContinuousDisplayRefreshRequested;

    internal event Action? ContinuousGeometryWillUpdateInPlace;
    internal event Action? ContinuousGeometryUpdatedInPlace;

    internal bool ConsumePreserveContinuousScrollAnchor()
    {
        var value = _preserveContinuousScrollAnchorOnNextRefresh;
        _preserveContinuousScrollAnchorOnNextRefresh = false;
        return value;
    }

    /// <summary>Refreshes either display mode at a global result index.</summary>
    public async Task RefreshImageDisplayAsync(int preferredIndex, bool preserveScrollAnchor = false)
    {
        if (DisplayMode == ImageDisplayMode.Continuous)
        {
            UpdateVirtualContinuousPage(preferredIndex);
            // The view supplies the actual viewport width, but every result-list
            // refresh must request a rebuild, not just a display-mode change.
            if (ContinuousDisplayRefreshRequested is { } refresh)
            {
                _preserveContinuousScrollAnchorOnNextRefresh = preserveScrollAnchor;
                try
                {
                    await refresh(Math.Clamp(preferredIndex, 0, Math.Max(0, ActiveFileList.Count - 1)));
                }
                finally
                {
                    _preserveContinuousScrollAnchorOnNextRefresh = false;
                }
            }
            return;
        }

        if (ActiveFileList.Count == 0)
            return;

        preferredIndex = Math.Clamp(preferredIndex, 0, ActiveFileList.Count - 1);
        switch (DisplayMode)
        {
            case ImageDisplayMode.Paged:
                await ShowPagedDisplayAsync(preferredIndex / _pageManager.PageSize);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(DisplayMode), DisplayMode, null);
        }
    }

    private void UpdateVirtualContinuousPage(int index)
    {
        if (!IsVirtualLocation || IsShowingSearchResult || ActiveFileList.Count == 0) return;
        var page = Math.Clamp(index, 0, ActiveFileList.Count - 1) / _pageManager.PageSize;
        var wasNavigating = _isNavigating;
        _isNavigating = true;
        try { CurrentPage = page; }
        finally { _isNavigating = wasNavigating; }
        RememberVirtualPage(page);
    }

    /// <summary>
    /// Compatibility entry point for existing page navigation and UI event
    /// handlers. All callers now pass through the display-mode dispatcher.
    /// </summary>
    public Task ShowPageAsync(int pageIndex) => ShowPageAsync(pageIndex, preserveScrollAnchor: false);

    public Task ShowPageAsync(int pageIndex, bool preserveScrollAnchor)
    {
        var range = ImageDisplayRange.ForPage(pageIndex, _pageManager.PageSize, ActiveFileList.Count);
        return RefreshImageDisplayAsync(range.StartIndex, preserveScrollAnchor);
    }

    public async Task<bool> TrySetDisplayModeAsync(ImageDisplayMode mode, int? preferredIndex = null)
    {
        if (mode == DisplayMode)
            return true;

        if (mode == ImageDisplayMode.Continuous && !IsContinuousDisplayAvailable)
        {
            StatusText = "连续显示模式正在准备，当前继续使用分页显示";
            return false;
        }

        if (DisplayMode == ImageDisplayMode.Continuous)
            CancelContinuousViewportThumbnailLoad();
        _pageManager.CancelCurrentLoads();
        DisplayMode = mode;
        OnPropertyChanged(nameof(IsPagedDisplay));

        await RefreshImageDisplayAsync(preferredIndex ?? CurrentPage * _pageManager.PageSize);

        return true;
    }

    private async Task ShowPagedDisplayAsync(int pageIndex)
    {
        if (pageIndex < 0 || pageIndex >= TotalPages) return;
        var sw = Stopwatch.StartNew();
        PerfLogger.Log($"[ShowPage] START page={pageIndex}");
        DeferHashPrecomputeForPaging();
        _isNavigating = true;
        CurrentPage = pageIndex;
        _isNavigating = false;
        // Preload tag cache for the current page's files (subfolder files especially)
        var pageFiles = ActiveFileList.Skip(pageIndex * _pageManager.PageSize).Take(_pageManager.PageSize).ToList();
        if (pageFiles.Count > 0) _ = PreloadTagsForFilesAsync(pageFiles);
        await _pageManager.ShowPageAsync(pageIndex, TotalPages,
            ActiveFileList, GetTagsForFile, IsShowingSearchResult, CurrentFolder);
        PerfLogger.Log($"[ShowPage] END elapsed={sw.ElapsedMilliseconds}ms");
    }

    private void DeferHashPrecomputeForPaging()
    {
        _deferMaintenanceUntilUtc = DateTime.UtcNow.AddSeconds(15);
        NotifyGalleryInteraction();
        ScheduleAutomaticMaintenance(TimeSpan.FromSeconds(15));
    }

    // ==================== Thumbnail Zoom ====================

    private bool _isNavigating;

    // Respond to combobox page selection
    partial void OnCurrentPageChanged(int value)
    {
        if (!_isNavigating && value >= 0 && value < TotalPages)
            _ = ShowPageAsync(value);
    }

    partial void OnWaterfallModeChanged(string value)
    {
        InvalidateContinuousDisplayGeometry();
        OnPropertyChanged(nameof(GridThumbnailHeight));
        _pageManager.UpdateUiState(new PageUiState(
            ThumbnailBaseWidth, WaterfallMode, AppSettings.ThumbnailAspectRatio));
        _ = _pageManager.RefreshDecodeWidthForCurrentModeAsync();
    }
    partial void OnThumbnailBaseWidthChanged(double value)
    {
        if (DisplayMode != ImageDisplayMode.Continuous)
            InvalidateContinuousDisplayGeometry();
        OnPropertyChanged(nameof(GridThumbnailHeight));
        _ = RefreshFolderCardThumbnailsForCurrentScaleAsync();
    }
    partial void OnShowFileNameChanged(bool value) => OnPropertyChanged(nameof(ShowAnyThumbnailText));
    partial void OnShowTagsChanged(bool value) => OnPropertyChanged(nameof(ShowAnyThumbnailText));
    partial void OnShowOrientationChanged(bool value) => OnPropertyChanged(nameof(ShowAnyThumbnailText));
partial void OnKeepPaddingChanged(bool value)
{
    OnPropertyChanged(nameof(ThumbnailPadding));
    OnPropertyChanged(nameof(ThumbnailBorderThickness));
    OnPropertyChanged(nameof(ThumbnailInnerCornerRadius));
    OnPropertyChanged(nameof(ThumbnailImageStretch));
}
partial void OnCornerRadiusDipChanged(double value)
{
    OnPropertyChanged(nameof(ThumbnailCornerRadius));
    OnPropertyChanged(nameof(ThumbnailInnerCornerRadius));
    OnPropertyChanged(nameof(ThumbnailSelectionCornerRadius));
}

    partial void OnZoomTickChanged(double value)
    {
        SaveZoomForMode(WaterfallMode);
        _pageManager.UpdateUiState(new PageUiState(
            ThumbnailBaseWidth, WaterfallMode, AppSettings.ThumbnailAspectRatio));
        var (baseWidth, _) = _pageManager.OnZoomTickChanged(value, CurrentPage, TotalPages,
            ActiveFileList, GetTagsForFile);
        ThumbnailBaseWidth = baseWidth;
    }

    partial void OnShowAllSubfoldersChanged(bool value)
    {
        NotifyWorkspaceCounts();
        OnPropertyChanged(nameof(IsSortScopeEnabled));
        if (IsVirtualLocation)
        {
            _ = RefreshVirtualLocationAsync(preserveState: false);
            return;
        }
        if (string.IsNullOrEmpty(CurrentFolder)) return;
        AbandonRegionSearchSession();
        _folderRatingFilter = null;
        _searchRatingFilter = null;
        _searchScopeSnapshot = null;
        ResetTagSuggestionContext();
        SearchWorkspace.TagSearch.ClearSearchResults();
        IsShowingSearchResult = false;
        SearchCoordinator.ClearSimilarityResults();
        var requestVersion = BeginFolderViewRequest();
        var folderWorkToken = BeginFolderWorkScope(CurrentFolder);
        var folder = CurrentFolder;
        StartWatchingCurrentFolder();
        _ = RefreshFolderItemsAsync(folderWorkToken);
        _ = RebuildFileListAsync(requestVersion, folder, value, folderWorkToken);
    }

    partial void OnIsShowingSearchResultChanged(bool value)
    {
        NotifyFolderSectionSearchStateChanged();
        NotifyWorkspaceLocationChanged();
    }

    partial void OnFolderSearchTextChanged(string value)
    {
        FolderSearchSuggestions.Clear();
        var keyword = value?.Trim();
        if (string.IsNullOrEmpty(keyword))
        {
            IsFolderSearchPopupOpen = false;
            return;
        }
        foreach (var root in FolderTree)
            CollectLoadedNodes(root, FolderSearchSuggestions, keyword);
        IsFolderSearchPopupOpen = FolderSearchSuggestions.Count > 0;
    }

    private static void CollectLoadedNodes(FolderTreeNode node,
        ObservableCollection<FolderTreeNode> results, string keyword)
    {
        if (node.DisplayName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            results.Add(node);
        foreach (var child in node.Children)
        {
            if (child.DisplayName != "...") // skip placeholder
                CollectLoadedNodes(child, results, keyword);
        }
    }


}
