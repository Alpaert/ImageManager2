using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using ImageManager.App.Models;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;

namespace ImageManager.App.ViewModels;

public partial class MainWindowViewModel
{
    private static readonly SimilaritySearchMode[] SimilaritySearchModeValues =
        [SimilaritySearchMode.Perceptual, SimilaritySearchMode.Semantic, SimilaritySearchMode.Atmosphere, SimilaritySearchMode.Color];

    // ==================== Tag Search & Autocomplete ====================

    [RelayCommand]
    private Task SearchByTag() => SearchCoordinator.SearchByTagAsync(TagSearchText);

    [RelayCommand]
    private Task SelectTagSuggestion(TagCount tag) => _tagSuggestions.SelectSuggestion(tag);

    partial void OnTagSearchTextChanged(string value) => _tagSuggestions.OnTagSearchTextChanged(value);
    partial void OnCoTagFilterTextChanged(string value) => _tagSuggestions.OnCoTagFilterTextChanged(value);

    public Task OnTagSearchGotFocusAsync(bool preserveCurrentMode = false) =>
        _tagSuggestions.OnGotFocusAsync(preserveCurrentMode, IsTagSearchPopupOpen);

    public void DismissTagSearchSuggestions() => _tagSuggestions.Dismiss();
    private void ResetTagSuggestionContext() => _tagSuggestions.ResetContext();
    private void InvalidateCoTagSuggestionCache() => _tagSuggestions.InvalidateCoTagCache();
    private void InvalidateTagSuggestionRequest() => _tagSuggestions.InvalidateRequest();

    // ==================== Incremental View Removal ====================

    /// <summary>Remove deleted files incrementally, keeping existing thumbnails intact.</summary>
    public async Task RemoveFilesFromViewAsync(HashSet<string> deletedPaths)
    {
        if (deletedPaths.Count == 0) return;
        RemoveFilesFromRegionSnapshot(deletedPaths);

        var hasFilterSnapshot = HasDisplayFilter || _publishedDisplayFilterVersion >= 0;
        var filterNeedsRebuild = IsDisplayFilterBusy ||
            (hasFilterSnapshot && _publishedDisplayFilterVersion != _displayFilterVersion);
        var page = CurrentPage;
        var wasContinuous = DisplayMode == ImageDisplayMode.Continuous;
        var continuousAnchor = _continuousVisibleRange.StartIndex;
        var continuousSource = wasContinuous ? ContinuousImageItemSource : null;
        var continuousSnapshot = wasContinuous ? ContinuousDisplayGeometrySnapshot : null;
        var selectedResult = _resultNavigator.CaptureSelectedResultPath();

        if (wasContinuous && continuousAnchor > 0)
            continuousAnchor -= ActiveFileList.Take(continuousAnchor).Count(deletedPaths.Contains);

        CancelDisplayFilter();
        var deletionVersion = _displayFilterVersion;
        var activeFiles = ActiveFileList.Where(path => !deletedPaths.Contains(path)).ToList();
        _displayFilteredFiles = activeFiles;
        _folderRatingFilter = RemoveRatingFilterPaths(_folderRatingFilter, deletedPaths);
        _searchRatingFilter = RemoveRatingFilterPaths(_searchRatingFilter, deletedPaths);
        _filteredNavigationFiles = _filteredNavigationFiles.Where(path => !deletedPaths.Contains(path)).ToList();
        PublishAllFiles(_allFiles.Where(path => !deletedPaths.Contains(path)).ToList());
        _selectedFilePaths.RemoveWhere(deletedPaths.Contains);
        QueueDetailsSelectionRefresh();

        if (_tagSearch.SearchResultFiles.RemoveAll(deletedPaths.Contains) > 0)
            _tagSearch.NotifySearchResultFilesChanged();
        if (_tagSearch.IsSuggestionCoTagMode)
        {
            InvalidateCoTagSuggestionCache();
            _ = _tagSearch.RefreshCurrentCoTagSuggestionsAsync();
        }

        if (filterNeedsRebuild)
        {
            CaptureSelectionForNextPageRefresh();
            await RebuildDisplayFilterAsync(page);
            return;
        }

        _publishedDisplayFilterVersion = deletionVersion;
        _displayFilterUnknownPaths.ExceptWith(deletedPaths);
        DisplayFilterUnknownCount = _displayFilterUnknownPaths.Count;
        DisplayFilterSourceCount = (IsShowingSearchResult ? _tagSearch.SearchResultFiles : _allFiles).Count;
        _resultNavigator.ReconcileAfterDeletion(deletedPaths, selectedResult, ResultNavigationFiles);

        var wasNavigating = _isNavigating;
        _isNavigating = true;
        try
        {
            SetDisplayPaging();
            CurrentPage = Math.Clamp(page, 0, Math.Max(0, TotalPages - 1));
        }
        finally
        {
            _isNavigating = wasNavigating;
        }
        NotifyDisplayFilterState();

        if (TotalPages == 0)
        {
            Images.Clear();
            LoadedInfoText = string.Empty;
            StatusText = HasDisplayFilter ? "没有符合当前筛选的文件" : "没有可显示的文件";
        }

        if (wasContinuous)
        {
            _pageManager.InvalidateCache();
            if (continuousSource is not null && continuousSnapshot is not null)
            {
                CancelContinuousGeometryWorkPreservingSource();
                if (await ApplyContinuousDeletionAsync(continuousSource, continuousSnapshot, deletedPaths))
                    return;
            }

            if (deletionVersion != _displayFilterVersion || !ReferenceEquals(activeFiles, ActiveFileList) ||
                DisplayMode != ImageDisplayMode.Continuous)
                return;

            InvalidateContinuousDisplayGeometry();
            if (activeFiles.Count > 0 && ContinuousDisplayRefreshRequested is { } refresh)
                await refresh(Math.Clamp(continuousAnchor, 0, activeFiles.Count - 1));
            return;
        }

        InvalidateContinuousDisplayGeometry();
        if (TotalPages == 0)
        {
            _pageManager.InvalidateCache();
            return;
        }

        await UpdatePagedDisplayAfterDeletionAsync();
    }

    private async Task UpdatePagedDisplayAfterDeletionAsync()
    {
        var desiredPage = ActiveFileList.Skip(CurrentPage * _pageManager.PageSize)
            .Take(_pageManager.PageSize).ToList();
        var desiredPaths = desiredPage.ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (var i = Images.Count - 1; i >= 0; i--)
            if (!desiredPaths.Contains(Images[i].FilePath))
                Images.RemoveAt(i);

        for (var i = 0; i < desiredPage.Count; i++)
        {
            var path = desiredPage[i];
            var existingIndex = i;
            while (existingIndex < Images.Count &&
                   !string.Equals(Images[existingIndex].FilePath, path, StringComparison.OrdinalIgnoreCase))
            {
                existingIndex++;
            }

            if (existingIndex == Images.Count)
            {
                Images.Insert(i, new ImageViewItem
                {
                    FilePath = path,
                    FileName = Path.GetFileName(path),
                    Tags = GetTagsForFile(path),
                    IsSelected = IsFileSelected(path),
                    IsLoading = true
                });
            }
            else if (existingIndex != i)
            {
                Images.Move(existingIndex, i);
            }
        }
        while (Images.Count > desiredPage.Count)
            Images.RemoveAt(Images.Count - 1);

        LoadedInfoText = $"当前页: {CurrentPage + 1}/{TotalPages}  每页 {_pageManager.PageSize} 张";
        var pageItems = Images.ToList();
        _pageManager.InvalidateCacheExceptPage(CurrentPage, pageItems);
        await _pageManager.LoadThumbnailsForItemsAsync(pageItems);
    }

    // ==================== Sort ====================

    public string SortMenuHeader => SortOrderPresentation.FormatMenuHeader(CurrentSortOrder);
    public bool IsSortScopeEnabled => ShowAllSubfolders;
    public bool IsAllFilesSortScope => CurrentSortScope == ImageSortScope.AllFiles;
    public bool IsFolderGroupedSortScope => CurrentSortScope == ImageSortScope.FolderGrouped;
    public bool IsSortByFileName => CurrentSortOrder is ImageSortOrder.FileNameAsc or ImageSortOrder.FileNameDesc;
    public bool IsSortByModified => CurrentSortOrder is ImageSortOrder.ModifiedAsc or ImageSortOrder.ModifiedDesc;
    public bool IsSortByFileSize => CurrentSortOrder is ImageSortOrder.FileSizeAsc or ImageSortOrder.FileSizeDesc;
    public bool IsSortByResolution => CurrentSortOrder is ImageSortOrder.ResolutionAsc or ImageSortOrder.ResolutionDesc;
    public bool IsSortByPersonalRating => CurrentSortOrder is ImageSortOrder.PersonalRatingAsc or ImageSortOrder.PersonalRatingDesc;
    public bool IsSortAscending => SortOrderPresentation.IsAscending(CurrentSortOrder);
    public bool IsSortDescending => !IsSortAscending;

    partial void OnCurrentSortOrderChanged(ImageSortOrder value) => NotifySortMenuState();
    partial void OnCurrentSortScopeChanged(ImageSortScope value) => NotifySortMenuState();

    private void NotifySortMenuState()
    {
        OnPropertyChanged(nameof(SortMenuHeader));
        OnPropertyChanged(nameof(IsAllFilesSortScope));
        OnPropertyChanged(nameof(IsFolderGroupedSortScope));
        OnPropertyChanged(nameof(IsSortByFileName));
        OnPropertyChanged(nameof(IsSortByModified));
        OnPropertyChanged(nameof(IsSortByFileSize));
        OnPropertyChanged(nameof(IsSortByResolution));
        OnPropertyChanged(nameof(IsSortByPersonalRating));
        OnPropertyChanged(nameof(IsSortAscending));
        OnPropertyChanged(nameof(IsSortDescending));
    }

    [RelayCommand]
    private async Task SetSortScope(string? scope)
    {
        if (!ShowAllSubfolders || !Enum.TryParse<ImageSortScope>(scope, true, out var parsed) ||
            parsed == CurrentSortScope)
            return;

        CurrentSortScope = parsed;
        await SortImagesAsync(CurrentSortOrder);
    }

    [RelayCommand]
    private async Task SetSortField(string? field)
    {
        var order = SortOrderPresentation.WithField(CurrentSortOrder, field);
        if (order != CurrentSortOrder)
            await SortImagesAsync(order);
    }

    [RelayCommand]
    private async Task SetSortDirection(string? direction)
    {
        var ascending = string.Equals(direction, "Ascending", StringComparison.OrdinalIgnoreCase);
        var descending = string.Equals(direction, "Descending", StringComparison.OrdinalIgnoreCase);
        if ((!ascending && !descending) || ascending == IsSortAscending)
            return;

        await SortImagesAsync(SortOrderPresentation.WithDirection(CurrentSortOrder, ascending));
    }

    public async Task SortImagesAsync(ImageSortOrder order)
    {
        CurrentSortOrder = order;
        AppSettings.ImageSortOrder = order.ToString();
        AppSettings.ImageSortScope = CurrentSortScope.ToString();
        var sortVersion = BeginSortRequest();
        var sortToken = _sortCts.Token;
        await SaveSettingsAsync();
        if (sortToken.IsCancellationRequested) return;

        var location = CurrentLocation;
        var showAllSubfolders = ShowAllSubfolders;
        var sortScope = CurrentSortScope;
        var source = _allFiles;
        var mutationVersion = _fileListMutationVersion;
        var metadataVersion = Volatile.Read(ref _fileSortMetadataVersion);
        var sorted = source.ToList();
        FileSortSnapshot sortSnapshot;
        List<string> searchSource;
        List<string>? sortedSearch;
        try
        {
            sortSnapshot = await BuildFileSortSnapshotAsync(
                sorted, showAllSubfolders, mutationVersion, useFolderQuery: true, sortToken);
            searchSource = _tagSearch.SearchResultFiles;
            sortedSearch = !SearchCoordinator.HasSimilarityScores ? searchSource.ToList() : null;
            var sortMainTask = SortFilesAsync(sorted, order, showAllSubfolders, sortScope, sortSnapshot, sortToken);
            Task sortSearchTask = Task.CompletedTask;
            if (sortedSearch is { Count: > 0 })
            {
                var searchScope = _searchScopeSnapshot;
                var searchRecursive = searchScope?.Recursive ?? showAllSubfolders;
                var searchSnapshot = await BuildFileSortSnapshotAsync(
                    sortedSearch, searchRecursive, mutationVersion, useFolderQuery: false, sortToken, searchScope);
                sortSearchTask = SortFilesAsync(sortedSearch, order, searchRecursive, sortScope, searchSnapshot, sortToken);
            }
            await Task.WhenAll(sortMainTask, sortSearchTask);
        }
        catch (OperationCanceledException) when (sortToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            if (sortVersion == Volatile.Read(ref _sortRequestVersion) && !sortToken.IsCancellationRequested)
                StatusText = $"读取排序数据失败：{ex.Message}";
            return;
        }

        if (!ReferenceEquals(source, _allFiles) || mutationVersion != _fileListMutationVersion ||
            sortVersion != Volatile.Read(ref _sortRequestVersion) ||
            !SameLocation(location, CurrentLocation) ||
            CurrentSortOrder != order || CurrentSortScope != sortScope || ShowAllSubfolders != showAllSubfolders)
            return;

        if (metadataVersion != Volatile.Read(ref _fileSortMetadataVersion))
        {
            await SortImagesAsync(order);
            return;
        }

        PublishAllFiles(sorted, sortSnapshot, contentChanged: false);
        if (sortedSearch is not null && ReferenceEquals(searchSource, _tagSearch.SearchResultFiles))
            _tagSearch.SearchResultFiles = sortedSearch;
        if (!await RebuildDisplayFilterAsync(CurrentPage)) return;

        StatusText = SortOrderPresentation.FormatStatus(order, sortScope, showAllSubfolders);
    }

    // ==================== Search Orchestration & Navigation ====================

    [RelayCommand]
    private async Task ClearFilter()
    {
        InvalidateSearchRequest();
        ResetTagSuggestionContext();
        _tagSearch.ClearSearchResults();
        TagSearchText = string.Empty;
        CurrentTagFilter = string.Empty;
        DisplayFilter = new();
        IsShowingSearchResult = false;
        SearchCoordinator.ClearSimilarityResults();
        NotifyFolderSectionSearchStateChanged();
        await RebuildDisplayFilterAsync();
    }

    [RelayCommand]
    private Task SearchSimilarAsync(string filePath) => SearchWholeImageAsync(filePath,
        SimilaritySearchModeValues[Math.Clamp(SelectedSimilarityMode, 0, SimilaritySearchModeValues.Length - 1)]);

    public Task SearchWholeImageAsync(string filePath, SimilaritySearchMode mode, Func<bool>? isCurrentIntent = null) =>
        SearchCoordinator.SearchWholeImageAsync(filePath, mode, isCurrentIntent);

    public Task SearchRegionAsync(string path, ImageRegion? region, RegionSearchMode mode) =>
        SearchCoordinator.SearchRegionAsync(path, region, mode);

    public void SelectSimilarityMode(SimilaritySearchMode mode)
    {
        var index = Array.IndexOf(SimilaritySearchModeValues, mode);
        if (index >= 0) SelectedSimilarityMode = index;
    }

    [RelayCommand]
    private Task SearchNaturalLanguageAsync() => SearchCoordinator.SearchNaturalLanguageAsync(NaturalLanguageQuery);

    [RelayCommand]
    private void StopSearch() => SearchCoordinator.StopSearch();

    private void InvalidateSearchRequest() => SearchCoordinator.InvalidateSearchRequest();
    partial void OnSearchScopeChanged(int value) => InvalidateSearchRequest();

    private static List<string> ScopePaths(MediaScopeSnapshot? scope) =>
        scope?.Members.Select(member => member.FilePath).ToList() ?? new();

    private List<string> ResultNavigationFiles =>
        IsShowingSearchResult ? ActiveFileList : _filteredNavigationFiles;

    [RelayCommand]
    private Task PrevResult() => _resultNavigator.PrevResultAsync();

    [RelayCommand]
    private Task NextResult() => _resultNavigator.NextResultAsync();

    private async Task<bool> SwitchToNavigationFolderAsync(
        string targetDir,
        List<string> folderFiles,
        FolderTreeNode targetNode,
        object? folderNavigation,
        string targetPath,
        Func<bool> isCurrentNavigation)
    {
        BeginFolderWorkScope(targetDir);
        PublishAllFiles(folderFiles);
        _folderRatingFilter = null;
        CommitPhysicalFolderLocation(targetDir, BrowseLocation.ForPhysical(targetDir), (FolderNavigationRequest?)folderNavigation);
        StartWatchingCurrentFolder();
        _ = RefreshFolderItemsAsync(CurrentFolderWorkToken);
        if (!await UpdateDisplayFilterAsync(preserveNavigation: true) || !isCurrentNavigation())
            return false;

        _resultNavigator.CurrentResultIndex = Math.Max(0, ResultNavigationFiles.FindIndex(f =>
            string.Equals(f, targetPath, StringComparison.OrdinalIgnoreCase)));
        SetDisplayPaging();
        _pageManager.InvalidateCache();
        _isProgrammaticFolderSelection = true;
        SelectedFolderNode = targetNode;
        AppSettings.LastFolder = targetDir;
        AppSettings.LastLocationKind = nameof(BrowseLocationKind.Physical);
        AppSettings.LastVirtualFolderId = null;
        _isProgrammaticFolderSelection = false;
        return true;
    }

    [RelayCommand]
    private async Task BackFromSearch()
    {
        if (!IsShowingSearchResult) return;
        InvalidateSearchRequest();
        ResetTagSuggestionContext();
        _tagSearch.ClearSearchResults();
        IsShowingSearchResult = false;
        SearchCoordinator.ClearSimilarityResults();
        NotifyFolderSectionSearchStateChanged();
        OnPropertyChanged(nameof(HasSearchResults));

        var page = _pageManager.TryRestorePreSearchState(out var savedPage) ? savedPage : 0;
        if (!await RebuildDisplayFilterAsync(page)) return;
        ScrollRestoreRequested?.Invoke();
    }
}
