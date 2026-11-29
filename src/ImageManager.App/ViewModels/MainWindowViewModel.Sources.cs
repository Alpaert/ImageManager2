using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using ImageManager.App.Catalog;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.ViewModels;

public partial class MainWindowViewModel
{
    public BrowseLocation? CurrentLocation { get; private set; }
    public bool IsVirtualLocation => CurrentLocation?.Kind == BrowseLocationKind.Virtual;

    private MediaScopeSnapshot? _browseScope;
    private MediaScopeSnapshot? _searchScopeSnapshot;
    private IReadOnlyList<VirtualFolderInfo> _virtualAncestors = [];
    private VirtualFolderDetails? _virtualDetails;
    private int _scopeContentVersion;
    private int _virtualNavigationPreparationVersion;
    private ConcurrentDictionary<string, MediaAvailability> _virtualAvailability = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _virtualPageSaveGate = new(1, 1);
    private readonly Dictionary<long, int> _virtualPageIndices = new();
    private readonly HashSet<long> _pendingVirtualPageSaves = new();
    private sealed record VirtualFolderDetails(string Name, string FullPath, int Direct, int Unique, int Missing, string? Cover);

    private void SetCurrentLocation(BrowseLocation? location)
    {
        if (SameLocation(CurrentLocation, location)) return;
        ResetFolderCovers();
        CurrentLocation = location;
        _preferredVirtualDetailFolderId = null;
        OnPropertyChanged(nameof(CurrentLocation));
        OnPropertyChanged(nameof(IsVirtualLocation));
        SearchWorkspace.NotifyLocationChanged(location, location?.Kind == BrowseLocationKind.Virtual ? _virtualAncestors.LastOrDefault()?.Name : null);
        NotifyWorkspaceLocationChanged();
    }

    private static bool SameLocation(BrowseLocation? left, BrowseLocation? right) =>
        string.Equals(left?.CacheKey, right?.CacheKey, StringComparison.Ordinal);

    public Task NavigateToLocationAsync(BrowseLocation location, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(location);
        ct.ThrowIfCancellationRequested();
        return NavigateToLocationCoreAsync(location, BeginFolderLocationRequest(FolderNavigationOrigin.User), ct);
    }

    private Task NavigateToLocationCoreAsync(BrowseLocation location, FolderNavigationRequest navigation, CancellationToken ct)
    {
        return location.PhysicalPath is { } path
            ? OpenFolderWithTreeSyncAsync(path, ct, navigation)
            : LoadVirtualLocationAsync(location, preserveState: false, newLocation: true, ct, navigation);
    }

    public Task RefreshVirtualLocationAsync(bool preserveState = true, CancellationToken ct = default) =>
        CurrentLocation is { Kind: BrowseLocationKind.Virtual } location
            ? LoadVirtualLocationAsync(location, preserveState, newLocation: false, ct)
            : Task.CompletedTask;

    public async Task NavigateAfterVirtualFolderDeletionAsync(IReadOnlyList<long> ancestorIds, CancellationToken ct = default)
    {
        if (!IsVirtualLocation || VirtualFolderRepository is not { } repository) return;
        var original = CurrentLocation;
        var request = Volatile.Read(ref _folderViewRequestVersion);
        var preparationVersion = Volatile.Read(ref _virtualNavigationPreparationVersion);
        foreach (var ancestor in ancestorIds.Reverse())
        {
            var exists = await Task.Run(() => repository.GetByIdAsync(ancestor, ct), ct);
            if (!SameLocation(original, CurrentLocation) || request != Volatile.Read(ref _folderViewRequestVersion) ||
                preparationVersion != Volatile.Read(ref _virtualNavigationPreparationVersion))
                return;
            if (exists is null) continue;
            await NavigateToLocationCoreAsync(BrowseLocation.ForVirtual(ancestor),
                BeginFolderLocationRequest(FolderNavigationOrigin.Automatic), ct);
            return;
        }
        ct.ThrowIfCancellationRequested();
        if (!SameLocation(original, CurrentLocation) || request != Volatile.Read(ref _folderViewRequestVersion) ||
            preparationVersion != Volatile.Read(ref _virtualNavigationPreparationVersion))
            return;
        BeginFolderViewRequest();
        BeginFolderWorkScope(string.Empty);
        ClearVirtualBrowseProjection();
        SetCurrentLocation(null);
        AppSettings.LastLocationKind = nameof(BrowseLocationKind.Virtual);
        AppSettings.LastVirtualFolderId = null;
        PublishAllFiles(new());
        await RebuildDisplayFilterAsync();
        if (CurrentLocation is null) StatusText = "未选择合集";
        await SaveSettingsAsync();
    }

    public bool TryCaptureVirtualMembershipScope(out long rootFolderId, out bool recursive)
    {
        var snapshot = IsShowingSearchResult ? _searchScopeSnapshot : _browseScope;
        if (snapshot?.Location.VirtualFolderId is { } id && SameLocation(snapshot.Location, CurrentLocation))
        {
            rootFolderId = id;
            recursive = snapshot.Recursive;
            return true;
        }
        rootFolderId = 0;
        recursive = false;
        return false;
    }

    public Task<MediaScopeSnapshot> ResolveMediaScopeAsync(BrowseLocation location, bool recursive, CancellationToken ct = default)
        => ResolveMediaScopeAsync(location, recursive, Volatile.Read(ref _scopeContentVersion), ct);

    private Task<MediaScopeSnapshot> ResolveMediaScopeAsync(BrowseLocation location, bool recursive, int version, CancellationToken ct)
    {
        return Task.Run(async () =>
        {
            if (location.PhysicalPath is { } path)
            {
                var enumeration = await FolderContentOperations.EnumerateMediaFilesAsync(path, recursive, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return new MediaScopeSnapshot(location, recursive, version,
                    enumeration.Files.Distinct(StringComparer.OrdinalIgnoreCase)
                        .Select(file => new MediaScopeMember(null, file, [])));
            }

            var repository = VirtualFolderRepository ?? throw new InvalidOperationException("合集服务未配置。");
            var entries = await repository.GetMembersAsync(location.VirtualFolderId!.Value, recursive, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return new MediaScopeSnapshot(location, recursive, version, entries.DistinctBy(entry => entry.Media.Id)
                .Select(entry => new MediaScopeMember(entry.Media.Id, entry.Media.FilePath, entry.MembershipFolderIds,
                    entry.MembershipFolderIds.First(), entry.GroupSortOrder)));
        }, ct);
    }

    private async Task<MediaScopeSnapshot?> ResolveSearchScopeAsync(BrowseLocation? location, bool recursive, CancellationToken ct)
    {
        if (location is null) return null;
        var scope = await ResolveMediaScopeAsync(location, recursive, ct).ConfigureAwait(false);
        // 物理目录刚刚由 FolderContentOperations.EnumerateMediaFilesAsync 实时从磁盘枚举，无需再逐一执行全量 File.Exists。
        if (location.Kind != BrowseLocationKind.Virtual)
            return scope;

        return await Task.Run(() =>
        {
            List<MediaScopeMember> available = new(scope.Members.Count);
            foreach (var member in scope.Members)
            {
                ct.ThrowIfCancellationRequested();
                if (ProbeMediaAvailability(member.FilePath) == MediaAvailability.Available)
                    available.Add(member);
            }
            return new MediaScopeSnapshot(location, recursive, scope.ContentVersion, available);
        }, ct).ConfigureAwait(false);
    }

    private async Task LoadVirtualLocationAsync(BrowseLocation location, bool preserveState, bool newLocation, CancellationToken ct,
        FolderNavigationRequest? navigation = null)
    {
        if (VirtualFolderRepository is not { } repository || location.VirtualFolderId is not { } id) return;
        ct.ThrowIfCancellationRequested();
        // Reserve navigation without releasing the still-visible workspace's images
        // or stopping its watcher. The full invalidation belongs to the commit below.
        var preparationVersion = Interlocked.Increment(ref _virtualNavigationPreparationVersion);
        var request = Volatile.Read(ref _folderViewRequestVersion);
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(CurrentFolderWorkToken, ct);
        CancellationTokenSource? contentWork = null;
        var token = preparation.Token;
        var recursive = ShowAllSubfolders;
        var keepState = preserveState && SameLocation(CurrentLocation, location);
        var previousLocation = CurrentLocation;
        var previousAncestors = _virtualAncestors;
        var workspacePublished = false;
        StatusText = "正在读取合集…";
        bool IsRequestCurrent() => !token.IsCancellationRequested &&
            request == Volatile.Read(ref _folderViewRequestVersion) && ShowAllSubfolders == recursive &&
            (workspacePublished || (preparationVersion == Volatile.Read(ref _virtualNavigationPreparationVersion) &&
                IsFolderLocationRequestCurrent(navigation)));
        bool IsCurrent() => IsRequestCurrent() && SameLocation(CurrentLocation, location);
        try
        {
            // Keep the previous workspace intact until the new header and folder grid
            // can be published together. Media sorting/filtering must not gate this shell.
            var ancestorsTask = Task.Run(() => repository.GetAncestorsAsync(id, token), token);
            var childrenTask = recursive
                ? Task.FromResult<IReadOnlyList<VirtualFolderInfo>>([])
                : Task.Run(() => repository.GetChildrenAsync(id, token), token);
            IReadOnlyList<VirtualFolderInfo> ancestors;
            IReadOnlyList<VirtualFolderInfo> children;
            try
            {
                await Task.WhenAll(ancestorsTask, childrenTask);
                ancestors = await ancestorsTask;
                children = await childrenTask;
            }
            catch (VirtualFolderOperationException ex) when (ex.Code == VirtualFolderError.FolderNotFound)
            {
                ancestors = [];
                children = [];
            }
            if (!IsRequestCurrent()) return;
            if (ancestors.Count == 0)
            {
                if (navigation?.Origin == FolderNavigationOrigin.Back)
                {
                    navigation.TargetMissing = true;
                    return;
                }
                if (SameLocation(previousLocation, location))
                    await NavigateAfterVirtualFolderDeletionAsync(previousAncestors.Select(folder => folder.Id)
                        .Where(folderId => folderId != id).ToArray(), ct);
                else
                    StatusText = "合集不存在或已被删除";
                return;
            }

            MediaScopeSnapshot? preparedScope = null;
            List<string>? preparedFiles = null;
            FileSortSnapshot? preparedSort = null;
            if (navigation is { IsShortcut: true })
            {
                try
                {
                    // The next view request increments the scope version at commit.
                    var commitScopeVersion = unchecked(Volatile.Read(ref _scopeContentVersion) + 1);
                    preparedScope = await ResolveMediaScopeAsync(location, recursive, commitScopeVersion, token);
                }
                catch (VirtualFolderOperationException ex) when (ex.Code == VirtualFolderError.FolderNotFound)
                {
                    if (!IsRequestCurrent()) return;
                    if (navigation.Origin == FolderNavigationOrigin.Back)
                        navigation.TargetMissing = true;
                    else
                        StatusText = "合集不存在或已被删除";
                    return;
                }
                if (!IsRequestCurrent()) return;
                preparedFiles = preparedScope.Members.Select(member => member.FilePath).ToList();
                preparedSort = await SortFilesUsingCurrentSettingsAsync(preparedFiles, recursive, token, preparedScope,
                    destination: location);
                if (!IsRequestCurrent()) return;
            }

            // Work started against the old location while preparation was pending
            // must not publish into the new one (search, refresh, paging or sorting).
            var previousBrowse = keepState ? _browseScope : null;
            var previousSearch = keepState ? _searchScopeSnapshot : null;
            var page = CurrentPage;
            var oldOrder = _allFiles;
            request = BeginFolderViewRequest();
            if (newLocation) ResetFolderCovers();
            StopWatchingCurrentFolder();
            var folderWorkToken = BeginFolderWorkScope(string.Empty);
            contentWork = CancellationTokenSource.CreateLinkedTokenSource(folderWorkToken, ct);
            token = contentWork.Token;
            if (!keepState)
            {
                ClearVirtualBrowseProjection();
                PublishAllFiles(new());
                _displayFilteredFiles = new();
                _filteredNavigationFiles = new();
                _displayFilterUnknownPaths = new(StringComparer.OrdinalIgnoreCase);
                DisplayFilterSourceCount = 0;
                DisplayFilterUnknownCount = 0;
                _pageManager.InvalidateCache();
                InvalidateContinuousDisplayGeometry();
                SetDisplayPaging();
                _isNavigating = true;
                CurrentPage = 0;
                _isNavigating = false;
                Images = new();
                LoadedInfoText = "";
            }
            _virtualAvailability = new(StringComparer.OrdinalIgnoreCase);
            _virtualAncestors = ancestors;
            if (SameLocation(CurrentLocation, location))
                OnPropertyChanged(nameof(CurrentLocation));
            else
            {
                CommitFolderHistory(location, navigation);
                SetCurrentLocation(location);
            }
            CurrentFolder = string.Empty;
            _isProgrammaticFolderSelection = true;
            try { SelectedFolderNode = null; }
            finally { _isProgrammaticFolderSelection = false; }
            NotifyWorkspaceLocationChanged();
            // Prepared children are published synchronously before this helper starts
            // asynchronous cover work. No frame has a new title with an empty folder grid.
            _ = RefreshVirtualFolderCardsAsync(id, CurrentFolderWorkToken, children, refreshDetails: false);
            NotifyDisplayFilterState();
            workspacePublished = true;

            var scope = preparedScope ?? await ResolveMediaScopeAsync(location, recursive, token);
            if (!IsCurrent()) return;
            var files = preparedFiles ?? scope.Members.Select(member => member.FilePath).ToList();
            var sort = preparedSort ?? await SortFilesUsingCurrentSettingsAsync(files, recursive, token, scope);
            if (!IsCurrent()) return;
            var searchScope = previousSearch is null ? null :
                await ResolveSearchScopeAsync(location, previousSearch.Recursive, token);
            var previousRegionScope = SearchWorkspace.RegionSnapshotSearchScope;
            var regionScope = previousRegionScope is null ? null : searchScope?.Recursive == previousRegionScope.Recursive
                ? searchScope : await ResolveSearchScopeAsync(location, previousRegionScope.Recursive, token);
            if (!IsCurrent()) return;

            _browseScope = scope;
            if (previousBrowse is not null)
            {
                files = scope.PreserveRelativeOrder(previousBrowse, oldOrder, files,
                    recursive && CurrentSortScope == ImageSortScope.FolderGrouped);
                var browsePaths = previousBrowse.MatchPathsById(scope);
                RemapVirtualDisplayState(browsePaths, previousSearch?.MatchPathsById(searchScope!));
                RemapRegionSnapshot(browsePaths, regionScope);
            }
            _searchScopeSnapshot = searchScope;
            PublishAllFiles(files, sort);
            NotifyWorkspaceLocationChanged();
            if (!keepState) page = _virtualPageIndices.GetValueOrDefault(id, ancestors[^1].LastPageIndex);

            AppSettings.LastLocationKind = nameof(BrowseLocationKind.Virtual);
            AppSettings.LastVirtualFolderId = id;
            if (!await RebuildDisplayFilterAsync(page, isCurrent: IsCurrent)) return;
            _ = PopulateVirtualFolderDetailsAsync(id, IsCurrent, CurrentFolderWorkToken);
            if (_preferredVirtualDetailFolderId is { } selectedChild)
                _ = PopulateVirtualFolderDetailsAsync(selectedChild, IsCurrent, CurrentFolderWorkToken);
            _ = RefreshKnownFolderCoversAsync();
            if (newLocation) await SaveSettingsAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!workspacePublished && request == Volatile.Read(ref _folderViewRequestVersion) &&
                preparationVersion == Volatile.Read(ref _virtualNavigationPreparationVersion) &&
                !CurrentFolderWorkToken.IsCancellationRequested)
                StatusText = "已取消读取合集";
        }
        catch (Exception ex)
        {
            if (IsRequestCurrent())
            {
                StatusText = $"读取合集失败：{ex.Message}";
                AppLogger.Warn($"Virtual folder load failed id={id}: {ex}");
            }
        }
        finally
        {
            contentWork?.Dispose();
            // A failed preparation keeps the old location. Restore the sidebar's
            // selection as well, so the user can click the failed target to retry.
            if (!workspacePublished && request == Volatile.Read(ref _folderViewRequestVersion) &&
                preparationVersion == Volatile.Read(ref _virtualNavigationPreparationVersion) &&
                !CurrentFolderWorkToken.IsCancellationRequested)
                OnPropertyChanged(nameof(CurrentLocation));
        }
    }

    private void ClearVirtualBrowseProjection(bool clearSelection = true)
    {
        AbandonRegionSearchSession();
        ResetTagSuggestionContext();
        SearchWorkspace.TagSearch.ClearSearchResults();
        IsShowingSearchResult = false;
        SearchCoordinator.ClearSimilarityResults();
        _folderRatingFilter = null;
        _searchRatingFilter = null;
        _browseScope = null;
        _searchScopeSnapshot = null;
        _virtualAncestors = [];
        _virtualDetails = null;
        _virtualCardDetails = null;
        FolderItems = new ObservableCollection<FolderViewItem>();
        if (clearSelection)
        {
            _selectedFilePaths.Clear();
            _pendingSelectionRestorePaths = null;
        }
        _preferredVirtualDetailFolderId = null;
    }

    private void RemapVirtualDisplayState(IReadOnlyDictionary<string, string> browsePaths,
        IReadOnlyDictionary<string, string>? searchPaths)
    {
        _folderRatingFilter = RemapRatingFilter(_folderRatingFilter, browsePaths);
        if (searchPaths is not null)
        {
            _searchRatingFilter = RemapRatingFilter(_searchRatingFilter, searchPaths);
            SearchWorkspace.TagSearch.SearchResultFiles = TranslatePaths(SearchWorkspace.TagSearch.SearchResultFiles, searchPaths).ToList();
            SearchCoordinator.RemapSimilarityPaths(searchPaths);
        }
        var selection = IsShowingSearchResult ? searchPaths ?? browsePaths : browsePaths;
        var translated = TranslatePaths(_selectedFilePaths, selection).ToArray();
        _selectedFilePaths.Clear();
        _selectedFilePaths.UnionWith(translated);
        if (_preferredDetailFilePath is { } preferred)
            _preferredDetailFilePath = selection.GetValueOrDefault(preferred);
        if (_regionDetailFilePath is { } regionDetail)
            _regionDetailFilePath = selection.GetValueOrDefault(regionDetail);
    }

    internal static IEnumerable<string> TranslatePaths(IEnumerable<string> paths, IReadOnlyDictionary<string, string> changes) =>
        paths.Select(path => changes.GetValueOrDefault(path)).OfType<string>();

    internal static void RemapPathDictionary<T>(Dictionary<string, T> dictionary, IReadOnlyDictionary<string, string> changes)
    {
        var mapped = dictionary.Where(pair => changes.ContainsKey(pair.Key)).ToArray();
        dictionary.Clear();
        foreach (var pair in mapped) dictionary[changes[pair.Key]] = pair.Value;
    }

    internal static AppliedRatingFilter? RemapRatingFilter(AppliedRatingFilter? filter, IReadOnlyDictionary<string, string> paths) =>
        filter is null ? null : filter with
        {
            Ratings = filter.Ratings.Where(pair => paths.ContainsKey(pair.Key))
                .ToDictionary(pair => paths[pair.Key], pair => pair.Value, StringComparer.OrdinalIgnoreCase)
        };

    private MediaScopeMember? GetDisplayMediaMember(string path) =>
        (IsShowingSearchResult ? _searchScopeSnapshot : _browseScope)?.ByPath.GetValueOrDefault(path);

    public long? GetMediaId(string path) => GetDisplayMediaMember(path)?.MediaId;
    public MediaAvailability GetMediaAvailability(string path) =>
        IsVirtualLocation && _virtualAvailability.TryGetValue(path, out var status) ? status : MediaAvailability.Unknown;

    private void PopulateMediaIdentity(ImageViewItem item)
    {
        if (GetDisplayMediaMember(item.FilePath) is not { } member) return;
        item.MediaId = member.MediaId;
        SetMediaAvailability(item, GetMediaAvailability(item.FilePath));
    }

    private void RememberMediaAvailability(ImageViewItem item, MediaAvailability status)
    {
        if (item.MediaId is null || item.MediaId != GetMediaId(item.FilePath)) return;
        _virtualAvailability[item.FilePath] = status;
    }

    internal static void SetMediaAvailability(ImageViewItem item, MediaAvailability availability)
    {
        item.AvailabilityMessage = availability switch
        {
            MediaAvailability.Missing => "源文件缺失",
            MediaAvailability.Unreadable => "无法读取源文件",
            _ => string.Empty
        };
        var wasUnavailable = !item.IsSourceAvailable;
        item.Availability = availability;
        if (item.IsSourceAvailable)
        {
            if (wasUnavailable)
            {
                item.HasNoPreview = false;
                item.IsLoaded = false;
            }
            return;
        }
        item.ThumbnailVersion = null;
        item.ThumbnailData = null;
        item.HasNoPreview = true;
        item.IsLoaded = true;
        item.IsLoading = false;
        item.IsRefreshingThumbnail = false;
        item.NotifyAll();
    }

    internal static MediaAvailability ProbeMediaAvailability(string path)
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return MediaAvailability.Available;
        }
        catch (FileNotFoundException) { return MediaAvailability.Missing; }
        catch (DirectoryNotFoundException) { return MediaAvailability.Missing; }
        catch (UnauthorizedAccessException) { return MediaAvailability.Unreadable; }
        catch (IOException) { return MediaAvailability.Unreadable; }
        catch (ArgumentException) { return MediaAvailability.Unreadable; }
        catch (NotSupportedException) { return MediaAvailability.Unreadable; }
    }

    private void RememberVirtualPage(int page)
    {
        if (IsShowingSearchResult || CurrentLocation?.VirtualFolderId is not { } id ||
            VirtualFolderRepository is not { } repository) return;
        if (_virtualPageIndices.TryGetValue(id, out var previous) && previous == page) return;
        _virtualPageIndices[id] = page;
        if (!_pendingVirtualPageSaves.Add(id)) return;
        RunBackgroundSafe("virtual-page-save", CancellationToken.None, async token =>
        {
            await _virtualPageSaveGate.WaitAsync(token);
            try
            {
                while (true)
                {
                    var latest = await _dispatcher.InvokeAsync(() => _virtualPageIndices[id]);
                    await repository.SetLastPageIndexAsync(id, latest, token);
                    if (await _dispatcher.InvokeAsync(() =>
                        _virtualPageIndices[id] == latest && _pendingVirtualPageSaves.Remove(id))) break;
                }
            }
            catch
            {
                await _dispatcher.InvokeAsync(() => { _pendingVirtualPageSaves.Remove(id); });
                throw;
            }
            finally { _virtualPageSaveGate.Release(); }
        });
    }
}
