using System.Diagnostics;
using ImageManager.App.Services;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;

namespace ImageManager.App.Search;

/// <summary>
/// Orchestrates Tag, whole-image similarity, region, and natural-language search requests plus similarity score state.
/// </summary>
public sealed class SimilarityAndTextSearchCoordinator
{
    private readonly ISimilarImageService _similarService;
    private readonly IRegionSearchService? _regionSearchService;
    private readonly ITagSearchEngine _tagSearch;
    private readonly PageManager _pageManager;
    private readonly ISearchScopeResolver? _scopeResolver;
    private readonly Func<BrowseLocation?>? _getCurrentLocation;
    private readonly Func<SearchScopeSelection>? _getSearchScopeSelection;

    private readonly Func<AppSettings> _getAppSettings;
    private readonly Func<int> _getCurrentPage;
    private readonly Func<int> _getSearchScope;
    private readonly Func<bool> _getIsVirtualLocation;
    private readonly Func<bool> _getIsRegionSearchActive;
    private readonly Func<bool> _getIsShowingSearchResult;
    private readonly Action<bool> _setIsShowingSearchResult;
    private readonly Func<MediaScopeSnapshot?> _getSearchScopeSnapshot;
    private readonly Action<MediaScopeSnapshot?> _setSearchScopeSnapshot;
    private readonly Action<string> _setCurrentTagFilter;
    private readonly Action<string> _setStatusText;
    private readonly Func<Task> _exitRegionSearchSessionAsync;
    private readonly Action _dismissTagSearchSuggestions;
    private readonly Func<CancellationToken, Task<MediaScopeSnapshot?>> _getSearchScopeAsync;
    private readonly Action<TagCount> _addTagSearchSuggestion;
    private readonly Func<IReadOnlyList<SimilaritySearchResult>, Func<bool>, CancellationToken, MediaScopeSnapshot?, Task> _publishRankedSimilarityResultsAsync;
    private readonly Func<Func<bool>, bool, Task<bool>> _rebuildSearchDisplayAsync;
    private readonly Action _notifyFolderSectionSearchStateChanged;
    private readonly Func<Task> _navigateToFirstResultAsync;
    private readonly Action<string[]> _schedulePerceptualHashRepair;

    private CancellationTokenSource? _searchCts;
    private int _searchRequestVersion;
    private (int Version, MediaScopeSnapshot? Scope)? _pendingTagSearchScope;
    private readonly Dictionary<string, float> _similarityScores = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SimilarityMatchKind> _similarityMatchKinds = new(StringComparer.OrdinalIgnoreCase);

    public void TrimSnapshotsForMemoryPressure() => _similarService.TrimSnapshotsForMemoryPressure();

    public SimilarityAndTextSearchCoordinator(
        ISimilarImageService similarService,
        IRegionSearchService? regionSearchService,
        ITagSearchEngine tagSearch,
        PageManager pageManager,
        Func<AppSettings> getAppSettings,
        Func<int> getCurrentPage,
        Func<int> getSearchScope,
        Func<bool> getIsVirtualLocation,
        Func<bool> getIsRegionSearchActive,
        Func<bool> getIsShowingSearchResult,
        Action<bool> setIsShowingSearchResult,
        Func<MediaScopeSnapshot?> getSearchScopeSnapshot,
        Action<MediaScopeSnapshot?> setSearchScopeSnapshot,
        Action<string> setCurrentTagFilter,
        Action<string> setStatusText,
        Func<Task> exitRegionSearchSessionAsync,
        Action dismissTagSearchSuggestions,
        Func<CancellationToken, Task<MediaScopeSnapshot?>> getSearchScopeAsync,
        Action<TagCount> addTagSearchSuggestion,
        Func<IReadOnlyList<SimilaritySearchResult>, Func<bool>, CancellationToken, MediaScopeSnapshot?, Task> publishRankedSimilarityResultsAsync,
        Func<Func<bool>, bool, Task<bool>> rebuildSearchDisplayAsync,
        Action notifyFolderSectionSearchStateChanged,
        Func<Task> navigateToFirstResultAsync,
        Action<string[]> schedulePerceptualHashRepair,
        ISearchScopeResolver? scopeResolver = null,
        Func<BrowseLocation?>? getCurrentLocation = null,
        Func<SearchScopeSelection>? getSearchScopeSelection = null)
    {
        _similarService = similarService;
        _regionSearchService = regionSearchService;
        _tagSearch = tagSearch;
        _pageManager = pageManager;
        _scopeResolver = scopeResolver;
        _getCurrentLocation = getCurrentLocation;
        _getSearchScopeSelection = getSearchScopeSelection;
        _getAppSettings = getAppSettings;
        _getCurrentPage = getCurrentPage;
        _getSearchScope = getSearchScope;
        _getIsVirtualLocation = getIsVirtualLocation;
        _getIsRegionSearchActive = getIsRegionSearchActive;
        _getIsShowingSearchResult = getIsShowingSearchResult;
        _setIsShowingSearchResult = setIsShowingSearchResult;
        _getSearchScopeSnapshot = getSearchScopeSnapshot;
        _setSearchScopeSnapshot = setSearchScopeSnapshot;
        _setCurrentTagFilter = setCurrentTagFilter;
        _setStatusText = setStatusText;
        _exitRegionSearchSessionAsync = exitRegionSearchSessionAsync;
        _dismissTagSearchSuggestions = dismissTagSearchSuggestions;
        _getSearchScopeAsync = getSearchScopeAsync;
        _addTagSearchSuggestion = addTagSearchSuggestion;
        _publishRankedSimilarityResultsAsync = publishRankedSimilarityResultsAsync;
        _rebuildSearchDisplayAsync = rebuildSearchDisplayAsync;
        _notifyFolderSectionSearchStateChanged = notifyFolderSectionSearchStateChanged;
        _navigateToFirstResultAsync = navigateToFirstResultAsync;
        _schedulePerceptualHashRepair = schedulePerceptualHashRepair;
    }

    public int CurrentRequestVersion => Volatile.Read(ref _searchRequestVersion);
    public bool HasSimilarityScores => _similarityScores.Count > 0;
    public IRegionSearchService? RegionSearchService => _regionSearchService;

    public void ClearSimilarityResults()
    {
        _similarityScores.Clear();
        _similarityMatchKinds.Clear();
    }

    public void ReplaceSimilarityResults(IEnumerable<SimilaritySearchResult> results)
    {
        ClearSimilarityResults();
        foreach (var result in results)
        {
            _similarityScores[result.FilePath] = result.Score;
            _similarityMatchKinds[result.FilePath] = result.MatchKind;
        }
    }

    public void RestoreSimilarityResults(
        IReadOnlyDictionary<string, float> scores,
        IReadOnlyDictionary<string, SimilarityMatchKind> kinds)
    {
        ClearSimilarityResults();
        foreach (var pair in scores) _similarityScores[pair.Key] = pair.Value;
        foreach (var pair in kinds) _similarityMatchKinds[pair.Key] = pair.Value;
    }

    public Dictionary<string, float> SnapshotSimilarityScores() =>
        new(_similarityScores, StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, SimilarityMatchKind> SnapshotSimilarityMatchKinds() =>
        new(_similarityMatchKinds, StringComparer.OrdinalIgnoreCase);

    public void RemapSimilarityPaths(IReadOnlyDictionary<string, string> changes)
    {
        RemapDictionary(_similarityScores, changes);
        RemapDictionary(_similarityMatchKinds, changes);
    }

    public string FormatSearchResultInfo(IReadOnlyList<string> files, int currentIndex) =>
        SimilaritySearchFormatter.FormatResultInfo(files, currentIndex, _similarityScores, _similarityMatchKinds);

    public void StopSearch() => Volatile.Read(ref _searchCts)?.Cancel();
    public void Shutdown() => Volatile.Read(ref _searchCts)?.Cancel();

    public void InvalidateSearchRequest()
    {
        Interlocked.Increment(ref _searchRequestVersion);
        _pendingTagSearchScope = null;
        Volatile.Read(ref _searchCts)?.Cancel();
    }

    public (bool Valid, MediaScopeSnapshot? Scope) TryMatchPendingTagSearchScope()
    {
        if (_pendingTagSearchScope is { } pending && pending.Version == Volatile.Read(ref _searchRequestVersion))
            return (true, pending.Scope);
        return (false, null);
    }

    public async Task SearchByTagAsync(TagSearchQuery query)
    {
        if (_getIsRegionSearchActive()) await _exitRegionSearchSessionAsync();
        var (version, cts) = BeginSearchRequest();
        if (query is null || query.IsEmpty)
        {
            _setCurrentTagFilter(string.Empty);
            CompleteSearchRequest(cts);
            return;
        }

        _dismissTagSearchSuggestions();
        _setCurrentTagFilter(query.ToDisplaySummary());
        if (!_getIsShowingSearchResult()) _pageManager.SavePreSearchState(_getCurrentPage());

        try
        {
            var selection = ResolveEffectiveScopeSelection();
            var location = _getCurrentLocation?.Invoke();
            if (_scopeResolver is not null &&
                _tagSearch.SupportsIdScopeSearch &&
                (selection.IsLockedCrossLocation || location is { Kind: BrowseLocationKind.Physical }))
            {
                var idScope = await _scopeResolver.ResolveSelectionAsync(selection, location, cts.Token);
                if (!IsCurrentSearchRequest(version, cts)) return;
                var lightweightScope = CreateLightweightSnapshot(location, selection);
                _pendingTagSearchScope = (version, lightweightScope);
                await _tagSearch.SearchByTagInScopeAsync(query, idScope, cts.Token);
                return;
            }

            var scope = await _getSearchScopeAsync(cts.Token);
            if (!IsCurrentSearchRequest(version, cts)) return;
            _pendingTagSearchScope = (version, scope);
            await _tagSearch.SearchByTagAsync(query, ScopePaths(scope), cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex) { if (IsCurrentSearchRequest(version, cts)) _setStatusText($"搜索失败: {ex.Message}"); }
        finally { CompleteSearchRequest(cts); }
    }

    public async Task SearchWholeImageAsync(string filePath, SimilaritySearchMode mode, Func<bool>? isCurrentIntent = null)
    {
        var (version, cts) = BeginSearchRequest();
        bool IsCurrent() => !cts.IsCancellationRequested &&
            IsCurrentSearchRequest(version, cts) && (isCurrentIntent?.Invoke() ?? true);
        try
        {
            if (_getIsRegionSearchActive()) await _exitRegionSearchSessionAsync();
            if (!IsCurrent()) return;
            _setStatusText("正在搜索相似图片...");
            if (!_getIsShowingSearchResult()) _pageManager.SavePreSearchState(_getCurrentPage());

            var resultLimit = Math.Clamp(_getAppSettings().SimilaritySearchResultLimit, 1, 500);
            var location = _getCurrentLocation?.Invoke();
            var selection = ResolveEffectiveScopeSelection();
            if (_scopeResolver is not null &&
                _similarService.SupportsIdScopeSearch &&
                (selection.IsLockedCrossLocation || location is { Kind: BrowseLocationKind.Physical }))
            {
                var idScope = await _scopeResolver.ResolveSelectionAsync(selection, location, cts.Token);
                if (!idScope.IsEmpty || mode != SimilaritySearchMode.Perceptual || selection.IsLockedCrossLocation)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    if (!IsCurrent()) return;
                    AppLogger.Info($"SimilarSearch backend=idScope scopeMode={selection.Mode} scopedIds={idScope.EffectiveCount} mode={mode} file={filePath}");
                    var idResults = await Task.Run(() => _similarService.SearchByImageInScopeAsync(
                        filePath, idScope, mode, resultLimit, cts.Token), cts.Token);
                    await ApplySimilarityResultsAsync(idResults, mode, IsCurrent, cts.Token, CreateLightweightSnapshot(location, selection));
                    return;
                }
            }

            var searchScope = await _getSearchScopeAsync(cts.Token);
            var candidates = ScopePaths(searchScope);
            cts.Token.ThrowIfCancellationRequested();
            if (!IsCurrent()) return;

            AppLogger.Info($"SimilarSearch scope={_getSearchScope()} candidates={candidates.Count} mode={mode} file={filePath}");
            var results = await Task.Run(() => _similarService.SearchByImageAsync(
                filePath, candidates, mode, resultLimit, cts.Token), cts.Token);
            await ApplySimilarityResultsAsync(results, mode, IsCurrent, cts.Token, searchScope);
            if (IsCurrent() && mode == SimilaritySearchMode.Perceptual && !_getIsVirtualLocation())
                _schedulePerceptualHashRepair(candidates.ToArray());
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentSearchRequest(version, cts) && (isCurrentIntent?.Invoke() ?? true))
                _setStatusText("搜索已取消");
        }
        catch (Exception ex) { if (IsCurrent()) _setStatusText($"相似搜索失败: {ex.Message}"); }
        finally { CompleteSearchRequest(cts); }
    }

    public async Task SearchRegionAsync(string path, ImageRegion? region, RegionSearchMode mode)
    {
        var (version, cts) = BeginSearchRequest();
        var token = cts.Token;
        var watch = Stopwatch.StartNew();
        Task<RegionSearchResponse>? worker = null;
        _setStatusText(mode == RegionSearchMode.SimilarContent
            ? "正在找相似内容…首次搜索需要加载 PixAI，可随时停止"
            : "正在找原图…");
        if (!_getIsShowingSearchResult()) _pageManager.SavePreSearchState(_getCurrentPage());

        try
        {
            var service = _regionSearchService ?? throw new InvalidOperationException("局部搜图服务未配置。");
            var limit = Math.Clamp(_getAppSettings().SimilaritySearchResultLimit, 1, 500);
            var location = _getCurrentLocation?.Invoke();
            var selection = ResolveEffectiveScopeSelection();
            MediaScopeSnapshot? searchScope;
            if (_scopeResolver is not null &&
                service.SupportsIdScopeSearch &&
                (selection.IsLockedCrossLocation || location is { Kind: BrowseLocationKind.Physical }))
            {
                var idScope = await _scopeResolver.ResolveSelectionAsync(selection, location, token);
                token.ThrowIfCancellationRequested();
                searchScope = CreateLightweightSnapshot(location, selection);
                AppLogger.Info($"RegionSearch.Start request={version} backend=idScope scopeMode={selection.Mode} mode={mode} scopedIds={idScope.EffectiveCount}");
                worker = Task.Run(() => service.SearchInScopeAsync(path, region, idScope, mode, limit, token), token);
            }
            else
            {
                searchScope = await _getSearchScopeAsync(token);
                var candidates = ScopePaths(searchScope).Where(FileTypeConstants.IsImageFile).ToArray();
                token.ThrowIfCancellationRequested();
                AppLogger.Info($"RegionSearch.Start request={version} mode={mode} candidates={candidates.Length}");
                worker = Task.Run(() => service.SearchAsync(path, region, candidates, mode, limit, token), token);
            }
            var result = await worker.WaitAsync(TimeSpan.FromMinutes(5), token);
            token.ThrowIfCancellationRequested();

            AppLogger.Info($"RegionSearch.ResultsReady request={version} results={result.Results.Count} ms={watch.ElapsedMilliseconds}");
            _setStatusText("搜索完成，正在显示结果…");
            var publishWatch = Stopwatch.StartNew();
            await ApplySimilarityResultsAsync(result.Results, SimilaritySearchMode.Semantic,
                () => !token.IsCancellationRequested && IsCurrentSearchRequest(version, cts), token, searchScope);
            token.ThrowIfCancellationRequested();

            var summary = $"找到 {result.Results.Count} 张图片，向量覆盖 {result.IndexedImages}/{result.CandidateImages} 张";
            if (result.IndexedImages == 0 && mode == RegionSearchMode.FindOriginal)
                summary += "。可在「工具 → 搜索索引与指纹维护」中补算 SSCD";
            _setStatusText(summary);
            AppLogger.Info($"RegionSearch.Done request={version} mode={mode} indexed={result.IndexedImages} results={result.Results.Count} publishMs={publishWatch.ElapsedMilliseconds} ms={watch.ElapsedMilliseconds}");
        }
        catch (TimeoutException) when (worker is { IsCompleted: false })
        {
            cts.Cancel();
            AppLogger.Warn($"RegionSearch.Timeout request={version} mode={mode} ms={watch.ElapsedMilliseconds}");
            if (IsCurrentSearchRequest(version, cts))
                _setStatusText("框选搜图等待超时，已停止等待。可缩小搜索范围后重试。");
        }
        catch (OperationCanceledException)
        {
            AppLogger.Info($"RegionSearch.Canceled request={version} mode={mode} ms={watch.ElapsedMilliseconds}");
            if (IsCurrentSearchRequest(version, cts)) _setStatusText("搜索已取消");
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"RegionSearch.Failed mode={mode} ms={watch.ElapsedMilliseconds}: {ex}");
            if (IsCurrentSearchRequest(version, cts)) _setStatusText($"框选搜图失败：{ex.Message}");
        }
        finally
        {
            Interlocked.CompareExchange(ref _searchCts, null, cts);
            if (worker is { IsCompleted: false }) _ = ObserveDetachedRegionSearchAsync(worker, cts, version);
            else { _ = worker?.Exception; cts.Dispose(); }
        }
    }

    public async Task SearchNaturalLanguageAsync(string rawQuery)
    {
        if (_getIsRegionSearchActive()) await _exitRegionSearchSessionAsync();
        var query = rawQuery.Trim();
        if (query.Length == 0) { _setStatusText("请输入自然语言描述"); return; }

        var (version, cts) = BeginSearchRequest();
        _setStatusText("正在进行自然语言搜索...");
        if (!_getIsShowingSearchResult()) _pageManager.SavePreSearchState(_getCurrentPage());

        try
        {
            var resultLimit = Math.Clamp(_getAppSettings().SimilaritySearchResultLimit, 1, 500);
            var location = _getCurrentLocation?.Invoke();
            var selection = ResolveEffectiveScopeSelection();
            if (_scopeResolver is not null &&
                _similarService.SupportsIdScopeSearch &&
                (selection.IsLockedCrossLocation || location is { Kind: BrowseLocationKind.Physical }))
            {
                var idScope = await _scopeResolver.ResolveSelectionAsync(selection, location, cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                var idResults = await _similarService.SearchByTextInScopeAsync(query, idScope, resultLimit, cts.Token);
                await ApplySimilarityResultsAsync(idResults, SimilaritySearchMode.Semantic,
                    () => IsCurrentSearchRequest(version, cts), cts.Token, CreateLightweightSnapshot(location, selection));
                return;
            }

            var searchScope = await _getSearchScopeAsync(cts.Token);
            var candidates = ScopePaths(searchScope);
            cts.Token.ThrowIfCancellationRequested();
            var results = await _similarService.SearchByTextAsync(query, candidates, resultLimit, cts.Token);
            await ApplySimilarityResultsAsync(results, SimilaritySearchMode.Semantic,
                () => IsCurrentSearchRequest(version, cts), cts.Token, searchScope);
        }
        catch (OperationCanceledException) { if (IsCurrentSearchRequest(version, cts)) _setStatusText("搜索已取消"); }
        catch (Exception ex) { if (IsCurrentSearchRequest(version, cts)) _setStatusText($"自然语言搜索失败: {ex.Message}"); }
        finally { CompleteSearchRequest(cts); }
    }

    private async Task ApplySimilarityResultsAsync(
        IReadOnlyList<SimilaritySearchResult> results,
        SimilaritySearchMode searchMode,
        Func<bool> isCurrentSearch,
        CancellationToken token,
        MediaScopeSnapshot? searchScope)
    {
        if (!isCurrentSearch()) return;

        var useRankedResults = _getIsVirtualLocation() || _getIsRegionSearchActive() ||
            searchMode != SimilaritySearchMode.Perceptual ||
            _getAppSettings().PerceptualSearchResultMode == PerceptualSearchResultMode.Ranked;
        var displayedResults = useRankedResults
            ? results
            : results.Where(result => result.MatchKind == SimilarityMatchKind.PerceptualStrict).ToArray();

        if (useRankedResults)
        {
            await _publishRankedSimilarityResultsAsync(displayedResults, isCurrentSearch, token, searchScope);
            if (!isCurrentSearch()) return;
        }
        else
        {
            var previousScores = SnapshotSimilarityScores();
            var previousKinds = SnapshotSimilarityMatchKinds();
            var previousResults = _tagSearch.SearchResultFiles;
            var previouslyShowingResults = _getIsShowingSearchResult();
            var previousScope = _getSearchScopeSnapshot();
            _setSearchScopeSnapshot(searchScope);
            ReplaceSimilarityResults(displayedResults);
            _tagSearch.SearchResultFiles = displayedResults.Select(result => result.FilePath).ToList();
            var newResults = _tagSearch.SearchResultFiles;
            _setIsShowingSearchResult(false);
            _notifyFolderSectionSearchStateChanged();

            if (!await _rebuildSearchDisplayAsync(isCurrentSearch, displayedResults.Count == 0))
            {
                if (isCurrentSearch() && ReferenceEquals(newResults, _tagSearch.SearchResultFiles))
                {
                    _tagSearch.SearchResultFiles = previousResults;
                    _setSearchScopeSnapshot(previousScope);
                    RestoreSimilarityResults(previousScores, previousKinds);
                    _setIsShowingSearchResult(previouslyShowingResults);
                    _notifyFolderSectionSearchStateChanged();
                }
                return;
            }

            if (displayedResults.Count > 0)
            {
                _setStatusText(SimilaritySearchFormatter.FormatResultStatus(displayedResults, searchMode, useRankedResults));
                await _navigateToFirstResultAsync();
                return;
            }
        }

        _setStatusText(SimilaritySearchFormatter.FormatResultStatus(displayedResults, searchMode, useRankedResults));
    }

    private (int Version, CancellationTokenSource Cancellation) BeginSearchRequest()
    {
        var version = Interlocked.Increment(ref _searchRequestVersion);
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _searchCts, cts)?.Cancel();
        return (version, cts);
    }

    private bool IsCurrentSearchRequest(int version, CancellationTokenSource cts) =>
        version == Volatile.Read(ref _searchRequestVersion) && ReferenceEquals(Volatile.Read(ref _searchCts), cts);

    private void CompleteSearchRequest(CancellationTokenSource cts)
    {
        Interlocked.CompareExchange(ref _searchCts, null, cts);
        cts.Dispose();
    }

    private SearchScopeSelection ResolveEffectiveScopeSelection() =>
        _getSearchScopeSelection?.Invoke()
        ?? (_getSearchScope() != 0 ? SearchScopeSelection.CurrentRecursive : SearchScopeSelection.CurrentDirect);

    private static MediaScopeSnapshot? CreateLightweightSnapshot(BrowseLocation? location, SearchScopeSelection selection) =>
        location is not null
            ? new MediaScopeSnapshot(location, selection.Mode != SearchScopeMode.CurrentDirect, 0, [])
            : null;

    private static List<string> ScopePaths(MediaScopeSnapshot? scope) =>
        scope?.Members.Select(member => member.FilePath).ToList() ?? new();

    private static void RemapDictionary<T>(Dictionary<string, T> dictionary, IReadOnlyDictionary<string, string> changes)
    {
        var mapped = dictionary.Where(pair => changes.ContainsKey(pair.Key)).ToArray();
        dictionary.Clear();
        foreach (var pair in mapped) dictionary[changes[pair.Key]] = pair.Value;
    }

    private static async Task ObserveDetachedRegionSearchAsync(
        Task<RegionSearchResponse> worker, CancellationTokenSource cancellation, int version)
    {
        try { await worker.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLogger.Warn($"RegionSearch.DetachedFailed request={version}: {ex.Message}"); }
        finally { cancellation.Dispose(); }
    }
}
