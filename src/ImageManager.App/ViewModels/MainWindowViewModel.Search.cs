using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.ViewModels;

public partial class MainWindowViewModel
{
    // ==================== Tag Search ====================

    [RelayCommand]
    private async Task SearchByTag()
    {
        if (IsRegionSearchActive) await ExitRegionSearchSessionAsync();
        var (version, cts) = BeginSearchRequest();
        var raw = TagSearchText.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            CurrentTagFilter = string.Empty;
            CompleteSearchRequest(cts);
            return;
        }

        DismissTagSearchSuggestions();
        CurrentTagFilter = raw;

        if (!IsShowingSearchResult)
            _pageManager.SavePreSearchState(CurrentPage);

        try
        {
            var scope = await GetSearchScopeAsync(cts.Token);
            if (!IsCurrentSearchRequest(version, cts)) return;
            _pendingTagSearchScope = (version, scope);
            await _tagSearch.SearchByTagAsync(raw, ScopePaths(scope), IsShowingSearchResult,
                list => { foreach (var t in list) TagSearchSuggestions.Add(t); }, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (IsCurrentSearchRequest(version, cts)) StatusText = $"搜索失败: {ex.Message}";
        }
        finally { CompleteSearchRequest(cts); }
    }

    [RelayCommand]
    private Task SelectTagSuggestion(TagCount tag)
    {
        var wasCoTagMode = _tagSearch.IsSuggestionCoTagMode;
        _tagSearch.SelectSuggestion(tag, TagSearchText,
            name =>
            {
                if (!wasCoTagMode)
                {
                    TagSearchText = name;
                    return;
                }

                _suppressTagSearchTextChange = true;
                try
                {
                    TagSearchText = name;
                }
                finally
                {
                    _suppressTagSearchTextChange = false;
                }
            },
            open => IsTagSearchPopupOpen = open,
            () => SearchByTagCommand.ExecuteAsync(null));
        return Task.CompletedTask;
    }

    partial void OnTagSearchTextChanged(string value)
    {
        if (_suppressTagSearchTextChange)
            return;

        if (string.IsNullOrWhiteSpace(value) && _isTagSearchInputFocused)
        {
            PublishFocusTagSuggestions();
            return;
        }

        InvalidateTagSuggestionRequest();
        _tagSuggestionMode = TagSuggestionMode.TypedSuggestions;
        SetCoTagFilterTextWithoutRefresh(string.Empty);
        _coTagSuggestionBase.Clear();
        _coTagSuggestionBaseLoaded = false;
        _coTagSuggestionFiles.Clear();
        OnPropertyChanged(nameof(IsSuggestionCoTagMode));
        _tagSearch.OnTextChanged(value, TagSearchText,
            () => OnPropertyChanged(nameof(SearchBoxBorderColor)),
            keyword => UpdateTagSuggestions(keyword));
    }

    private void UpdateTagSuggestions(string keyword)
    {
        _tagSuggestionMode = TagSuggestionMode.TypedSuggestions;
        PublishTagSuggestions(_tagSearch.GetTypedSuggestions(keyword));
        OnPropertyChanged(nameof(IsSuggestionCoTagMode));
    }

    partial void OnCoTagFilterTextChanged(string value)
    {
        if (!_suppressCoTagFilterChange && IsSuggestionCoTagMode)
            FilterCoTagSuggestions(value);
    }

    public Task OnTagSearchGotFocusAsync(bool preserveCurrentMode = false)
    {
        _isTagSearchInputFocused = true;
        if (preserveCurrentMode && IsTagSearchPopupOpen)
            return Task.CompletedTask;

        PublishFocusTagSuggestions();
        return Task.CompletedTask;
    }

    public void DismissTagSearchSuggestions()
    {
        _isTagSearchInputFocused = false;
        InvalidateTagSuggestionRequest();
        IsTagSearchPopupOpen = false;
    }

    private void ResetTagSuggestionContext()
    {
        DismissTagSearchSuggestions();
        SetCoTagFilterTextWithoutRefresh(string.Empty);
        _tagSuggestionMode = TagSuggestionMode.None;
        _coTagSuggestionBase.Clear();
        _coTagSuggestionBaseLoaded = false;
        _coTagSuggestionFiles.Clear();
        TagSearchSuggestions = new ObservableCollection<TagCount>();
        OnPropertyChanged(nameof(IsSuggestionCoTagMode));
    }

    private void InvalidateCoTagSuggestionCache()
    {
        CancelCoTagFilterRequest();
        _coTagSuggestionBase.Clear();
        _coTagSuggestionBaseLoaded = false;
        _coTagSuggestionFiles.Clear();
        if (_tagSuggestionMode == TagSuggestionMode.SearchResultCoTags && _isTagSearchInputFocused)
            PublishTagSuggestions(GetImmediateTagSuggestions(TagSearchText), keepOpen: true);
    }

    private void PublishFocusTagSuggestions()
    {
        InvalidateTagSuggestionRequest();
        var hasSearchResultContext = _tagSearch.IsSuggestionCoTagMode
            && _coTagSuggestionFiles.Count > 0;
        _tagSuggestionMode = hasSearchResultContext
            ? TagSuggestionMode.SearchResultCoTags
            : TagSuggestionMode.FocusCoTags;
        if (hasSearchResultContext)
            _searchResultSuggestionVersion = _tagSuggestionVersion;
        SetCoTagFilterTextWithoutRefresh(string.Empty);
        var suggestions = _coTagSuggestionBaseLoaded
            ? _coTagSuggestionBase
            : GetImmediateTagSuggestions(TagSearchText);
        PublishTagSuggestions(suggestions, keepOpen: true);
        OnPropertyChanged(nameof(IsSuggestionCoTagMode));

        if (hasSearchResultContext && !_coTagSuggestionBaseLoaded)
            _ = _tagSearch.RefreshCurrentCoTagSuggestionsAsync();
    }

    private void FilterCoTagSuggestions(string value)
    {
        if (!IsSuggestionCoTagMode)
            return;

        IReadOnlyList<TagCount> filtered;
        if (_tagSuggestionMode == TagSuggestionMode.FocusCoTags
            && !string.IsNullOrWhiteSpace(value))
        {
            filtered = _tagSearch.GetTypedSuggestions(value);
        }
        else
        {
            var baseSuggestions = _coTagSuggestionBaseLoaded
                ? _coTagSuggestionBase
                : GetImmediateTagSuggestions(TagSearchText);
            filtered = string.IsNullOrWhiteSpace(value)
                ? baseSuggestions
                : baseSuggestions
                    .Where(tag => tag.Name.Contains(value, StringComparison.OrdinalIgnoreCase))
                    .ToList();
        }
        PublishTagSuggestions(filtered, keepOpen: true);

        CancelCoTagFilterRequest();
        if (string.IsNullOrWhiteSpace(value)
            || _tagSuggestionMode != TagSuggestionMode.SearchResultCoTags)
            return;

        var requestVersion = ++_coTagFilterVersion;
        var requestCts = new CancellationTokenSource();
        lock (_coTagFilterCtsSync)
            _coTagFilterCts = requestCts;
        _ = RefreshFilteredCoTagsAsync(value, requestVersion, requestCts);
    }

    private async Task RefreshFilteredCoTagsAsync(
        string filter,
        int requestVersion,
        CancellationTokenSource requestCts)
    {
        try
        {
            await Task.Delay(200, requestCts.Token).ConfigureAwait(false);
            var suggestions = await _tagSearch.QueryCurrentCoTagSuggestionsAsync(
                filter,
                requestCts.Token).ConfigureAwait(false);

            await _dispatcher.InvokeAsync(() =>
            {
                if (requestCts.IsCancellationRequested
                    || requestVersion != _coTagFilterVersion
                    || !_isTagSearchInputFocused
                    || _tagSuggestionMode != TagSuggestionMode.SearchResultCoTags
                    || !string.Equals(CoTagFilterText, filter, StringComparison.Ordinal))
                    return;

                PublishTagSuggestions(suggestions, keepOpen: true);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"共现 Tag 联想查询失败: {ex.Message}");
        }
        finally
        {
            lock (_coTagFilterCtsSync)
            {
                if (ReferenceEquals(_coTagFilterCts, requestCts))
                    _coTagFilterCts = null;
                requestCts.Dispose();
            }
        }
    }

    private void CancelCoTagFilterRequest()
    {
        ++_coTagFilterVersion;
        lock (_coTagFilterCtsSync)
        {
            var previous = _coTagFilterCts;
            _coTagFilterCts = null;
            previous?.Cancel();
        }
    }

    private IReadOnlyList<TagCount> GetImmediateTagSuggestions(string keyword)
    {
        if (!string.IsNullOrWhiteSpace(keyword))
            return _tagSearch.GetTypedSuggestions(keyword);

        return _tagSearch.AllTagCounts
            .OrderByDescending(tag => tag.Count)
            .Take(300)
            .ToList();
    }

    private void InvalidateTagSuggestionRequest()
    {
        CancelCoTagFilterRequest();
        ++_tagSuggestionVersion;
        _tagSuggestionCts?.Cancel();
        _tagSuggestionCts?.Dispose();
        _tagSuggestionCts = null;
    }

    private void PublishTagSuggestions(IEnumerable<TagCount> suggestions, bool keepOpen = false)
    {
        var snapshot = suggestions.ToList();
        TagSearchSuggestions = new ObservableCollection<TagCount>(snapshot);
        IsTagSearchPopupOpen = keepOpen || snapshot.Count > 0;
    }

    private void SetCoTagFilterTextWithoutRefresh(string value)
    {
        _suppressCoTagFilterChange = true;
        try
        {
            CoTagFilterText = value;
        }
        finally
        {
            _suppressCoTagFilterChange = false;
        }
    }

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
        var resultFiles = ResultNavigationFiles;
        var selectedResult = _currentResultIndex >= 0 && _currentResultIndex < resultFiles.Count
            ? resultFiles[_currentResultIndex]
            : null;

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

        // A request that had not published its results must finish with the new source list.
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

        var remainingResults = ResultNavigationFiles;
        var preservedResultIndex = selectedResult is null
            ? -1
            : remainingResults.FindIndex(path => string.Equals(path, selectedResult, StringComparison.OrdinalIgnoreCase));
        _currentResultIndex = preservedResultIndex >= 0
            ? preservedResultIndex
            : Math.Clamp(_currentResultIndex, 0, Math.Max(0, remainingResults.Count - 1));
        if (selectedResult is not null && deletedPaths.Contains(selectedResult))
            Interlocked.Increment(ref _resultNavigationVersion);

        // Keep page picker bindings from launching a full reload while the count changes.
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

            // A newer filter, deletion, or mode switch now owns the view.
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
        {
            if (!desiredPaths.Contains(Images[i].FilePath))
                Images.RemoveAt(i);
        }

        // Keep cards bound to their files and place incoming thumbnails in sort order.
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
        // Publish the corrected page before loading; later navigation owns its own cache.
        _pageManager.InvalidateCacheExceptPage(CurrentPage, pageItems);
        await _pageManager.LoadThumbnailsForItemsAsync(pageItems);
    }

    // ==================== Sort ====================

    public string SortMenuHeader => $"排序：{GetSortFieldLabel(CurrentSortOrder)} {(IsSortAscending ? "↑" : "↓")}";
    public bool IsSortScopeEnabled => ShowAllSubfolders;
    public bool IsAllFilesSortScope => CurrentSortScope == ImageSortScope.AllFiles;
    public bool IsFolderGroupedSortScope => CurrentSortScope == ImageSortScope.FolderGrouped;
    public bool IsSortByFileName => CurrentSortOrder is ImageSortOrder.FileNameAsc or ImageSortOrder.FileNameDesc;
    public bool IsSortByModified => CurrentSortOrder is ImageSortOrder.ModifiedAsc or ImageSortOrder.ModifiedDesc;
    public bool IsSortByFileSize => CurrentSortOrder is ImageSortOrder.FileSizeAsc or ImageSortOrder.FileSizeDesc;
    public bool IsSortByResolution => CurrentSortOrder is ImageSortOrder.ResolutionAsc or ImageSortOrder.ResolutionDesc;
    public bool IsSortByPersonalRating => CurrentSortOrder is ImageSortOrder.PersonalRatingAsc or ImageSortOrder.PersonalRatingDesc;
    public bool IsSortAscending => CurrentSortOrder is ImageSortOrder.FileNameAsc or ImageSortOrder.ModifiedAsc or
        ImageSortOrder.FileSizeAsc or ImageSortOrder.ResolutionAsc or ImageSortOrder.PersonalRatingAsc;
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
        var ascending = IsSortAscending;
        var order = field switch
        {
            "FileName" => ascending ? ImageSortOrder.FileNameAsc : ImageSortOrder.FileNameDesc,
            "Modified" => ascending ? ImageSortOrder.ModifiedAsc : ImageSortOrder.ModifiedDesc,
            "FileSize" => ascending ? ImageSortOrder.FileSizeAsc : ImageSortOrder.FileSizeDesc,
            "PersonalRating" => ascending ? ImageSortOrder.PersonalRatingAsc : ImageSortOrder.PersonalRatingDesc,
            "Resolution" => ascending ? ImageSortOrder.ResolutionAsc : ImageSortOrder.ResolutionDesc,
            _ => CurrentSortOrder
        };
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

        var order = CurrentSortOrder switch
        {
            ImageSortOrder.FileNameAsc or ImageSortOrder.FileNameDesc =>
                ascending ? ImageSortOrder.FileNameAsc : ImageSortOrder.FileNameDesc,
            ImageSortOrder.ModifiedAsc or ImageSortOrder.ModifiedDesc =>
                ascending ? ImageSortOrder.ModifiedAsc : ImageSortOrder.ModifiedDesc,
            ImageSortOrder.FileSizeAsc or ImageSortOrder.FileSizeDesc =>
                ascending ? ImageSortOrder.FileSizeAsc : ImageSortOrder.FileSizeDesc,
            ImageSortOrder.PersonalRatingAsc or ImageSortOrder.PersonalRatingDesc =>
                ascending ? ImageSortOrder.PersonalRatingAsc : ImageSortOrder.PersonalRatingDesc,
            _ => ascending ? ImageSortOrder.ResolutionAsc : ImageSortOrder.ResolutionDesc
        };
        await SortImagesAsync(order);
    }

    public async Task SortImagesAsync(ImageSortOrder order)
    {
        CurrentSortOrder = order;
        AppSettings.ImageSortOrder = order.ToString();
        AppSettings.ImageSortScope = CurrentSortScope.ToString();
        var sortVersion = BeginSortRequest();
        var sortToken = _sortCts.Token;
        await SaveSettingsAsync();
        if (sortToken.IsCancellationRequested)
            return;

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
                sorted,
                showAllSubfolders,
                mutationVersion,
                useFolderQuery: true,
                sortToken);
            searchSource = _tagSearch.SearchResultFiles;
            sortedSearch = _similarityScores.Count == 0 ? searchSource.ToList() : null;
            var sortMainTask = SortFilesAsync(
                sorted, order, showAllSubfolders, sortScope, sortSnapshot, sortToken);
            Task sortSearchTask = Task.CompletedTask;
            if (sortedSearch is { Count: > 0 })
            {
                var searchScope = _searchScopeSnapshot;
                var searchRecursive = searchScope?.Recursive ?? showAllSubfolders;
                var searchSnapshot = await BuildFileSortSnapshotAsync(
                    sortedSearch, searchRecursive, mutationVersion, useFolderQuery: false, sortToken, searchScope);
                sortSearchTask = SortFilesAsync(
                    sortedSearch, order, searchRecursive, sortScope, searchSnapshot, sortToken);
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
            CurrentSortOrder != order || CurrentSortScope != sortScope || ShowAllSubfolders != showAllSubfolders) return;
        if (metadataVersion != Volatile.Read(ref _fileSortMetadataVersion))
        {
            await SortImagesAsync(order);
            return;
        }
        PublishAllFiles(sorted, sortSnapshot, contentChanged: false);
        // Similarity result order is its relevance rank; only ordinary Tag results use file sorting.
        if (sortedSearch is not null && ReferenceEquals(searchSource, _tagSearch.SearchResultFiles))
            _tagSearch.SearchResultFiles = sortedSearch;
        if (!await RebuildDisplayFilterAsync(CurrentPage)) return;

        var scopeLabel = showAllSubfolders
            ? (sortScope == ImageSortScope.AllFiles ? "全部文件混排" : "按文件夹分组") + " · "
            : string.Empty;
        StatusText = $"排序：{scopeLabel}{GetSortFieldLabel(order)} {(IsSortAscending ? "↑" : "↓")}";
    }

    private static string GetSortFieldLabel(ImageSortOrder order) => order switch
    {
        ImageSortOrder.FileNameAsc or ImageSortOrder.FileNameDesc => "文件名",
        ImageSortOrder.ModifiedAsc or ImageSortOrder.ModifiedDesc => "修改时间",
        ImageSortOrder.FileSizeAsc or ImageSortOrder.FileSizeDesc => "文件大小",
        ImageSortOrder.PersonalRatingAsc or ImageSortOrder.PersonalRatingDesc => "个人评分",
        _ => "分辨率"
    };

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
        _similarityScores.Clear();
        _similarityMatchKinds.Clear();
        NotifyFolderSectionSearchStateChanged();
        await RebuildDisplayFilterAsync();
    }

    // ==================== Similar Image Search ====================

    [RelayCommand]
    private Task SearchSimilarAsync(string filePath) => SearchWholeImageAsync(filePath,
        SimilaritySearchModeValues[Math.Clamp(SelectedSimilarityMode, 0, SimilaritySearchModeValues.Length - 1)]);

    public async Task SearchWholeImageAsync(string filePath, SimilaritySearchMode mode, Func<bool>? isCurrentIntent = null)
    {
        var (requestVersion, requestCts) = BeginSearchRequest();
        bool IsCurrent() => !requestCts.IsCancellationRequested &&
            IsCurrentSearchRequest(requestVersion, requestCts) && (isCurrentIntent?.Invoke() ?? true);
        try
        {
            if (IsRegionSearchActive) await ExitRegionSearchSessionAsync();
            if (!IsCurrent()) return;
            StatusText = "正在搜索相似图片...";
            if (!IsShowingSearchResult)
                _pageManager.SavePreSearchState(CurrentPage);
            var searchScope = await GetSearchScopeAsync(requestCts.Token);
            var candidates = ScopePaths(searchScope);
            requestCts.Token.ThrowIfCancellationRequested();
            if (!IsCurrent()) return;
            AppLogger.Info($"SimilarSearch scope={SearchScope} candidates={candidates.Count} mode={mode} file={filePath}");
            var resultLimit = Math.Clamp(AppSettings.SimilaritySearchResultLimit, 1, 500);
            var results = await Task.Run(() => _similarService.SearchByImageAsync(
                filePath, candidates, mode, resultLimit, requestCts.Token), requestCts.Token);
            await ApplySimilarityResultsAsync(
                results,
                mode,
                IsCurrent, requestCts.Token, searchScope);
            if (IsCurrent() && mode == SimilaritySearchMode.Perceptual && !IsVirtualLocation)
            {
                var searchPaths = candidates.ToArray();
                RunBackgroundSafe("similar-search-hash-repair", CurrentFolderWorkToken,
                    async token =>
                    {
                        await AutoTagRuntimeState.WaitForIdleAsync(token);
                        token.ThrowIfCancellationRequested();
                        await PrecomputeHashesAsync(token, paths: searchPaths);
                    });
            }
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentSearchRequest(requestVersion, requestCts) && (isCurrentIntent?.Invoke() ?? true))
                StatusText = "搜索已取消";
        }
        catch (Exception ex)
        {
            if (IsCurrent())
                StatusText = $"相似搜索失败: {ex.Message}";
        }
        finally
        {
            CompleteSearchRequest(requestCts);
        }
    }

    public async Task SearchRegionAsync(string path, ImageRegion? region, RegionSearchMode mode)
    {
        var (version, cts) = BeginSearchRequest();
        var token = cts.Token;
        var watch = Stopwatch.StartNew();
        Task<RegionSearchResponse>? worker = null;
        StatusText = mode == RegionSearchMode.SimilarContent
            ? "正在找相似内容…首次搜索需要加载 PixAI，可随时停止"
            : "正在找原图…";
        if (!IsShowingSearchResult)
            _pageManager.SavePreSearchState(CurrentPage);

        try
        {
            var searchScope = await GetSearchScopeAsync(token);
            var candidates = ScopePaths(searchScope)
                .Where(FileTypeConstants.IsImageFile).ToArray();
            token.ThrowIfCancellationRequested();
            var service = _regionSearchService ?? throw new InvalidOperationException("局部搜图服务未配置。");
            var limit = Math.Clamp(AppSettings.SimilaritySearchResultLimit, 1, 500);
            AppLogger.Info($"RegionSearch.Start request={version} mode={mode} candidates={candidates.Length}");
            // SQLite's async API can execute synchronously, and the candidate
            // validity checks read file metadata. Keep both off the dispatcher.
            worker = Task.Run(() => service.SearchAsync(
                path, region, candidates, mode, limit, token), token);
            var result = await worker.WaitAsync(TimeSpan.FromMinutes(5), token);
            token.ThrowIfCancellationRequested();
            AppLogger.Info($"RegionSearch.ResultsReady request={version} results={result.Results.Count} ms={watch.ElapsedMilliseconds}");
            StatusText = "搜索完成，正在显示结果…";
            var publishWatch = Stopwatch.StartNew();
            await ApplySimilarityResultsAsync(result.Results, SimilaritySearchMode.Semantic,
                () => !token.IsCancellationRequested && IsCurrentSearchRequest(version, cts), token, searchScope);
            token.ThrowIfCancellationRequested();

            StatusText = $"找到 {result.Results.Count} 张图片，向量覆盖 {result.IndexedImages}/{result.CandidateImages} 张";
            if (result.IndexedImages == 0 && mode == RegionSearchMode.FindOriginal)
                StatusText += "。可在「相似搜索向量索引」中补算 SSCD";
            AppLogger.Info($"RegionSearch.Done request={version} mode={mode} indexed={result.IndexedImages} results={result.Results.Count} publishMs={publishWatch.ElapsedMilliseconds} ms={watch.ElapsedMilliseconds}");
        }
        catch (TimeoutException) when (worker is { IsCompleted: false })
        {
            cts.Cancel();
            AppLogger.Warn($"RegionSearch.Timeout request={version} mode={mode} ms={watch.ElapsedMilliseconds}");
            if (IsCurrentSearchRequest(version, cts))
                StatusText = "框选搜图等待超时，已停止等待。可缩小搜索范围后重试。";
        }
        catch (OperationCanceledException)
        {
            AppLogger.Info($"RegionSearch.Canceled request={version} mode={mode} ms={watch.ElapsedMilliseconds}");
            if (IsCurrentSearchRequest(version, cts))
                StatusText = "搜索已取消";
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"RegionSearch.Failed mode={mode} ms={watch.ElapsedMilliseconds}: {ex}");
            if (IsCurrentSearchRequest(version, cts))
                StatusText = $"框选搜图失败：{ex.Message}";
        }
        finally
        {
            // Cancellation ends the UI wait even if a native call is still
            // running. Keep the token source alive until that call unwinds.
            Interlocked.CompareExchange(ref _searchCts, null, cts);
            if (worker is { IsCompleted: false })
                _ = ObserveDetachedRegionSearchAsync(worker, cts, version);
            else
            {
                _ = worker?.Exception;
                cts.Dispose();
            }
        }
    }

    private static async Task ObserveDetachedRegionSearchAsync(
        Task<RegionSearchResponse> worker, CancellationTokenSource cancellation, int version)
    {
        try { await worker.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLogger.Warn($"RegionSearch.DetachedFailed request={version}: {ex.Message}"); }
        finally { cancellation.Dispose(); }
    }

    public void SelectSimilarityMode(SimilaritySearchMode mode)
    {
        var index = Array.IndexOf(SimilaritySearchModeValues, mode);
        if (index >= 0)
            SelectedSimilarityMode = index;
    }

    [RelayCommand]
    private async Task SearchNaturalLanguageAsync()
    {
        if (IsRegionSearchActive) await ExitRegionSearchSessionAsync();
        var query = NaturalLanguageQuery.Trim();
        if (query.Length == 0)
        {
            StatusText = "请输入自然语言描述";
            return;
        }

        var (requestVersion, requestCts) = BeginSearchRequest();
        StatusText = "正在进行自然语言搜索...";
        if (!IsShowingSearchResult)
            _pageManager.SavePreSearchState(CurrentPage);

        try
        {
            var searchScope = await GetSearchScopeAsync(requestCts.Token);
            var candidates = ScopePaths(searchScope);
            requestCts.Token.ThrowIfCancellationRequested();
            var resultLimit = Math.Clamp(AppSettings.SimilaritySearchResultLimit, 1, 500);
            var results = await _similarService.SearchByTextAsync(
                query, candidates, resultLimit, requestCts.Token);
            await ApplySimilarityResultsAsync(
                results,
                SimilaritySearchMode.Semantic,
                () => IsCurrentSearchRequest(requestVersion, requestCts), requestCts.Token, searchScope);
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentSearchRequest(requestVersion, requestCts))
                StatusText = "搜索已取消";
        }
        catch (Exception ex)
        {
            if (IsCurrentSearchRequest(requestVersion, requestCts))
                StatusText = $"自然语言搜索失败: {ex.Message}";
        }
        finally
        {
            CompleteSearchRequest(requestCts);
        }
    }

    [RelayCommand]
    private void StopSearch()
    {
        Volatile.Read(ref _searchCts)?.Cancel();
    }

    private (int Version, CancellationTokenSource Cancellation) BeginSearchRequest()
    {
        var requestVersion = Interlocked.Increment(ref _searchRequestVersion);
        var requestCts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _searchCts, requestCts);
        previous?.Cancel();
        return (requestVersion, requestCts);
    }

    private (int Version, MediaScopeSnapshot? Scope)? _pendingTagSearchScope;

    private void InvalidateSearchRequest()
    {
        Interlocked.Increment(ref _searchRequestVersion);
        _pendingTagSearchScope = null;
        Volatile.Read(ref _searchCts)?.Cancel();
    }

    partial void OnSearchScopeChanged(int value) => InvalidateSearchRequest();

    private static List<string> ScopePaths(MediaScopeSnapshot? scope) =>
        scope?.Members.Select(member => member.FilePath).ToList() ?? new();

    private bool IsCurrentSearchRequest(int requestVersion, CancellationTokenSource requestCts)
    {
        return requestVersion == Volatile.Read(ref _searchRequestVersion) &&
               ReferenceEquals(Volatile.Read(ref _searchCts), requestCts);
    }

    private void CompleteSearchRequest(CancellationTokenSource requestCts)
    {
        Interlocked.CompareExchange(ref _searchCts, null, requestCts);
        requestCts.Dispose();
    }

    private async Task ApplySimilarityResultsAsync(
        IReadOnlyList<SimilaritySearchResult> results,
        SimilaritySearchMode searchMode,
        Func<bool> isCurrentSearch,
        CancellationToken token, MediaScopeSnapshot? searchScope = null)
    {
        if (!isCurrentSearch())
            return;

        var useRankedResults = IsVirtualLocation || IsRegionSearchActive || searchMode != SimilaritySearchMode.Perceptual ||
                               AppSettings.PerceptualSearchResultMode == PerceptualSearchResultMode.Ranked;
        var displayedResults = useRankedResults ? results
            : results.Where(result => result.MatchKind == SimilarityMatchKind.PerceptualStrict).ToArray();

        if (useRankedResults)
        {
            await PublishRankedSimilarityResultsAsync(displayedResults, isCurrentSearch, token, searchScope);
            if (!isCurrentSearch()) return;
        }
        else
        {
            var previousScores = new Dictionary<string, float>(_similarityScores, StringComparer.OrdinalIgnoreCase);
            var previousKinds = new Dictionary<string, SimilarityMatchKind>(_similarityMatchKinds, StringComparer.OrdinalIgnoreCase);
            var previousResults = _tagSearch.SearchResultFiles;
            var previouslyShowingResults = IsShowingSearchResult;
            var previousScope = _searchScopeSnapshot;
            _searchScopeSnapshot = searchScope;
            _similarityScores.Clear();
            _similarityMatchKinds.Clear();
            foreach (var result in displayedResults)
            {
                _similarityScores[result.FilePath] = result.Score;
                _similarityMatchKinds[result.FilePath] = result.MatchKind;
            }
            _tagSearch.SearchResultFiles = displayedResults.Select(result => result.FilePath).ToList();
            var newResults = _tagSearch.SearchResultFiles;
            IsShowingSearchResult = false;
            NotifyFolderSectionSearchStateChanged();

            // Navigation renders the target page once the new list is ready.
            if (!await RebuildSearchDisplayAsync(isCurrentSearch, renderPage: displayedResults.Count == 0, newSearch: true))
            {
                if (isCurrentSearch() && ReferenceEquals(newResults, _tagSearch.SearchResultFiles))
                {
                    _tagSearch.SearchResultFiles = previousResults;
                    _searchScopeSnapshot = previousScope;
                    _similarityScores.Clear();
                    foreach (var pair in previousScores) _similarityScores[pair.Key] = pair.Value;
                    _similarityMatchKinds.Clear();
                    foreach (var pair in previousKinds) _similarityMatchKinds[pair.Key] = pair.Value;
                    IsShowingSearchResult = previouslyShowingResults;
                    NotifyFolderSectionSearchStateChanged();
                }
                return;
            }

            if (displayedResults.Count > 0)
            {
                StatusText = FormatSimilarityStatus(displayedResults, searchMode);
                await NavigateToResultAsync(forcePageReload: true);
                return;
            }
        }

        StatusText = displayedResults.Count > 0 ? FormatSimilarityStatus(displayedResults, searchMode)
            : searchMode switch
            {
                SimilaritySearchMode.Perceptual when !useRankedResults => "除原图外未找到严格相似图片",
                SimilaritySearchMode.Perceptual => "未找到达到基础相似度的图片",
                _ => "未找到结果；请先在设置中建立对应向量索引"
            };
    }

    private List<string> ResultNavigationFiles =>
        IsShowingSearchResult ? ActiveFileList : _filteredNavigationFiles;

    private string FormatSearchResultInfo()
    {
        var files = ResultNavigationFiles;
        if (files.Count == 0) return "当前筛选下没有相似结果";
        var scoreText = _currentResultIndex >= 0 && _currentResultIndex < files.Count &&
                        _similarityScores.TryGetValue(files[_currentResultIndex], out var score)
            ? $"  相似度 {score:0.000}"
            : string.Empty;
        var matchKindText = _currentResultIndex >= 0 && _currentResultIndex < files.Count &&
                            _similarityMatchKinds.TryGetValue(files[_currentResultIndex], out var matchKind)
            ? matchKind switch
            {
                SimilarityMatchKind.PerceptualStrict => "  严格近重复",
                SimilarityMatchKind.PerceptualFallback => "  宽松候选",
                _ => string.Empty
            }
            : string.Empty;
        return $"找到 {files.Count} 张相似图片  第 {_currentResultIndex + 1}/{files.Count}{matchKindText}{scoreText}";
    }

    private static string FormatSimilarityStatus(
        IReadOnlyCollection<SimilaritySearchResult> results,
        SimilaritySearchMode searchMode)
    {
        if (searchMode != SimilaritySearchMode.Perceptual)
            return $"找到 {results.Count} 张相似图片";
        var strictCount = results.Count(result => result.MatchKind == SimilarityMatchKind.PerceptualStrict);
        var fallbackCount = results.Count - strictCount;
        return fallbackCount > 0
            ? $"找到 {results.Count} 张图片（严格 {strictCount}，宽松候选 {fallbackCount}）"
            : $"找到 {strictCount} 张严格相似图片";
    }

    [RelayCommand]
    private async Task PrevResult()
    {
        var total = ResultNavigationFiles.Count;
        if (total == 0) return;
        _currentResultIndex = (_currentResultIndex - 1 + total) % total;
        await NavigateToResultAsync();
    }

    [RelayCommand]
    private async Task NextResult()
    {
        var total = ResultNavigationFiles.Count;
        if (total == 0) return;
        _currentResultIndex = (_currentResultIndex + 1) % total;
        await NavigateToResultAsync();
    }

    private async Task NavigateToResultAsync(bool forcePageReload = false)
    {
        // === 阶段0：版本控制 ===
        var navigationVersion = Interlocked.Increment(ref _resultNavigationVersion);
        bool IsCurrentNavigation() => navigationVersion == Volatile.Read(ref _resultNavigationVersion);

        var files = ResultNavigationFiles;
        if (files.Count == 0) return;

        var targetPath = files[_currentResultIndex];
        var targetDir = Path.GetDirectoryName(targetPath) ?? "";

        // === 阶段1：展开并高亮目标文件夹 ===
        bool needSwitchFolder = !IsShowingSearchResult && !ShowAllSubfolders &&
                                !string.Equals(CurrentFolder, targetDir, StringComparison.OrdinalIgnoreCase);
        var folderNavigation = needSwitchFolder
            ? BeginFolderLocationRequest(FolderNavigationOrigin.User) : null;
        bool shouldScroll = ShowAllSubfolders || needSwitchFolder;

        var targetNode = await ExpandAndHighlightFolderAsync(
            targetDir,
            syncSelection: false,
            forceScroll: shouldScroll,
            IsCurrentNavigation);

        if (!IsCurrentNavigation() || !IsFolderLocationRequestCurrent(folderNavigation)) return;
        if (targetNode == null)
        {
            StatusText = "无法展开到目标文件夹";
            return;
        }

        // === 阶段2：切换文件夹（轻量级 — 不调用 LoadFolderAsync，避免销毁缓存和搜索状态）===
        if (needSwitchFolder)
        {
            if (!Directory.Exists(targetDir))
            {
                StatusText = "目标文件夹不存在";
                return;
            }

            // 轻量级文件枚举：仅加载目标文件夹的文件列表，不清除缓存和搜索状态
            var exts = FileTypeConstants.AllMediaExtensions;
            var folderFiles = await Task.Run(() =>
            {
                try
                {
                    return Directory.EnumerateFiles(targetDir, "*.*", SearchOption.TopDirectoryOnly)
                        .Where(f => exts.Contains(Path.GetExtension(f)))
                        .ToList();
                }
                catch { return new List<string>(); }
            });

            if (!IsCurrentNavigation() || !IsFolderLocationRequestCurrent(folderNavigation)) return;

            if (folderFiles.Count == 0)
            {
                StatusText = "该文件夹内没有图片文件";
                return;
            }

            // 更新文件列表并跳到目标文件所在页
            BeginFolderWorkScope(targetDir);
            PublishAllFiles(folderFiles);
            _folderRatingFilter = null;
            CommitPhysicalFolderLocation(targetDir, BrowseLocation.ForPhysical(targetDir), folderNavigation);
            StartWatchingCurrentFolder();
            _ = RefreshFolderItemsAsync(CurrentFolderWorkToken);
            // Refilter the new folder; preserve the selected result after filter publication resets navigation.
            if (!await UpdateDisplayFilterAsync(preserveNavigation: true) || !IsCurrentNavigation()) return;
            _currentResultIndex = Math.Max(0, ResultNavigationFiles.FindIndex(f =>
                string.Equals(f, targetPath, StringComparison.OrdinalIgnoreCase)));
            SetDisplayPaging();
            _pageManager.InvalidateCache();
            forcePageReload = true;

            // 更新文件夹树选中状态（抑制 SelectionChanged 重入）
            _isProgrammaticFolderSelection = true;
            SelectedFolderNode = targetNode;
            AppSettings.LastFolder = targetDir;
            AppSettings.LastLocationKind = nameof(BrowseLocationKind.Physical);
            AppSettings.LastVirtualFolderId = null;
            _isProgrammaticFolderSelection = false;
        }

        // === 阶段3：定位并选中目标图片 ===
        var indexInList = ActiveFileList.FindIndex(f =>
            string.Equals(f, targetPath, StringComparison.OrdinalIgnoreCase));

        if (indexInList < 0)
        {
            StatusText = $"目标图片不在当前列表中";
            return;
        }

        // 切换到目标页
        int targetPage = indexInList / _pageManager.PageSize;
        if (forcePageReload || targetPage != CurrentPage)
        {
            await ShowPageAsync(targetPage);
            if (!IsCurrentNavigation()) return;
        }

        // 选中并滚动到图片
        await SelectAndScrollToImageAsync(targetPath, IsCurrentNavigation);
        if (!IsCurrentNavigation()) return;

        OnPropertyChanged(nameof(SearchResultInfo));
    }

    /// <summary>选中指定图片并滚动到可见区域</summary>
    private void SelectAndScrollToImage(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return;

        ReplaceSelectedFiles(new[] { targetPath });
        _dispatcher.InvokeAsync(
            () => ScrollToSelectedRequested?.Invoke());
    }

    /// <summary>
    /// 等待树节点的UI容器生成完成
    /// </summary>
    private async Task<bool> WaitForTreeContainerAsync(FolderTreeNode node, Func<bool>? isCurrent = null)
    {
        const int maxAttempts = 20;  // 增加到20次，1秒总等待
        const int delayMs = 50;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (isCurrent?.Invoke() == false) return false;

            var ready = await _dispatcher.InvokeAsync(() =>
            {
                // 改进检测：节点已展开且子节点已加载
                return TreeScrollToNodeRequested?.GetInvocationList().Length > 0
                       && node.IsExpanded
                       && node.ChildrenLoaded;
            });

            if (ready)
            {
                await Task.Delay(100);  // 更长的稳定时间
                return true;
            }

            await Task.Delay(delayMs);
        }

        return false;  // 超时返回false
    }

    /// <summary>
    /// 等待 Images 集合更新完成。
    /// 如果 _imagesUpdatedTcs 已在外部提前创建（如在 LoadFolderAsync 之前），则复用已存在的 TCS，
    /// 避免 PageChanged 事件在 LoadFolderAsync 内触发时 TCS 尚未创建的竞态问题。
    /// </summary>
    private async Task WaitForImagesUpdatedAsync(string targetPath, Func<bool>? isCurrent = null)
    {
        // 复用已存在的 TCS（由 NavigateToResultAsync 在 LoadFolderAsync 之前创建），否则创建新的
        if (_imagesUpdatedTcs == null)
            _imagesUpdatedTcs = new TaskCompletionSource<bool>();

        using var cts = new CancellationTokenSource(5000); // 5秒超时
        using var registration = cts.Token.Register(() =>
            _imagesUpdatedTcs.TrySetCanceled());

        try
        {
            // 等待 PageChanged 事件触发（可能已经在 LoadFolderAsync 内触发过了）
            await _imagesUpdatedTcs.Task;

            // 额外延迟确保UI绑定完成
            await Task.Delay(50);

            // 再次检查导航版本
            if (isCurrent?.Invoke() == false) return;
        }
        catch (OperationCanceledException)
        {
            // 超时或取消
            StatusText = "图片加载超时";
        }
        finally
        {
            _imagesUpdatedTcs = null;
        }
    }

    /// <summary>
    /// 异步选中并滚动到指定图片
    /// </summary>
    private async Task SelectAndScrollToImageAsync(string targetPath, Func<bool>? isCurrent = null)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return;

        // Continuous display does not materialize an ImageViewItem for every
        // result. Keep navigation path-based so both display modes can locate
        // the target before its container exists.
        ReplaceSelectedFiles(new[] { targetPath });

        if (DisplayMode == ImageDisplayMode.Continuous)
        {
            // ApplyDisplayModeAsync has already published the geometry and
            // positioned the virtualized panel at the target index. Dispatch
            // the selection notification immediately; fixed sleeps only delay
            // continuous navigation and do not improve panel readiness.
            await _dispatcher.InvokeAsync(
                () => { ScrollToSelectedRequested?.Invoke(); });
            return;
        }

        // 跨文件夹首次跳转时 Images 集合刚被 PageChanged 替换为新实例，
        // Avalonia 的 ItemsControl 需要至少一次 layout pass 才能创建 child 容器。
        // 等待一段时间，再由 View 端的 OnScrollToSelected 自带重试循环兜底。
        await Task.Delay(80);
        if (isCurrent?.Invoke() == false) return;

        await _dispatcher.InvokeAsync(
            () => { ScrollToSelectedRequested?.Invoke(); });

        await Task.Delay(100);
    }

    [RelayCommand]
    private async Task BackFromSearch()
    {
        if (!IsShowingSearchResult) return;
        InvalidateSearchRequest();
        ResetTagSuggestionContext();
        _tagSearch.ClearSearchResults();
        IsShowingSearchResult = false;
        _similarityScores.Clear();
        _similarityMatchKinds.Clear();
        NotifyFolderSectionSearchStateChanged();
        OnPropertyChanged(nameof(HasSearchResults));

        var page = _pageManager.TryRestorePreSearchState(out var savedPage) ? savedPage : 0;
        if (!await RebuildDisplayFilterAsync(page)) return;
        ScrollRestoreRequested?.Invoke();
    }


}
