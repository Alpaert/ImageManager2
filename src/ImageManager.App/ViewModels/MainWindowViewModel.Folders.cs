using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using ImageManager.App.Catalog;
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
    private const int InitialFolderViewportFallbackCount = 40;
    private int _folderThumbnailRequestVersion;
    private int _folderItemsRequestVersion;
    private int _folderNavigationVersion;
    private int _folderThumbnailDecodeWidth;
    private string? _folderItemsOwnerPath;
    [ObservableProperty]
    private ObservableCollection<FolderViewItem> _folderItems = new BatchObservableCollection<FolderViewItem>();

    public event Action? FolderItemsWillReplace;
    public event Action? FolderItemsReplaced;

    public BatchObservableCollection<FolderTreeNode> FlattenedFolderTree => FolderSidebar.FlattenedFolderTree;
    public ObservableCollection<VirtualFolderTreeNode> VirtualFolderTree => FolderSidebar.VirtualFolderTree;
    public BatchObservableCollection<VirtualFolderTreeNode> FlattenedVirtualFolderTree => FolderSidebar.FlattenedVirtualFolderTree;

    public bool CanUseFolderNavigationShortcuts => CurrentLocation is not null &&
        !IsShowingSearchResult && !IsRegionSearchActive && !SearchCoordinator.HasSimilarityScores;

    public Task NavigateBackAsync() => FolderSidebar.History.NavigateBackAsync();
    public Task NavigateToParentAsync() => FolderSidebar.History.NavigateToParentAsync();
    internal FolderNavigationRequest BeginFolderLocationRequest(FolderNavigationOrigin origin) => FolderSidebar.History.BeginRequest(origin);
    internal bool IsFolderLocationRequestCurrent(FolderNavigationRequest? navigation) => FolderSidebar.History.IsRequestCurrent(navigation);
    private void CommitFolderHistory(BrowseLocation destination, FolderNavigationRequest? navigation) => FolderSidebar.History.CommitHistory(destination, navigation);
    private void CommitPhysicalFolderLocation(string folder, BrowseLocation location, FolderNavigationRequest? navigation) => FolderSidebar.History.CommitPhysicalLocation(folder, location, navigation);

    public Task RefreshVirtualFolderTreeAsync(CancellationToken ct = default) => FolderSidebar.RefreshVirtualFolderTreeAsync(ct);
    public Task AddToVirtualFolderAsync(long targetFolderId, IReadOnlyCollection<MediaReference> selection, CancellationToken ct = default) =>
        FolderSidebar.AddToVirtualFolderAsync(targetFolderId, selection, ct);
    internal Task<VirtualFolderInfo> CreateVirtualFolderAsync(long? parentId, string name, CancellationToken ct = default) =>
        FolderSidebar.CreateVirtualFolderAsync(parentId, name, ct);
    internal Task RenameVirtualFolderAsync(long id, string name, CancellationToken ct = default) =>
        FolderSidebar.RenameVirtualFolderAsync(id, name, ct);
    internal Task DeleteVirtualFolderAsync(long id, string token, IReadOnlyList<long> ancestorIds, CancellationToken ct = default) =>
        FolderSidebar.DeleteVirtualFolderAsync(id, token, ancestorIds, ct);
    internal Task RemoveVirtualMembershipsAsync(long rootId, bool recursive,
        IReadOnlyCollection<VirtualFolderMembership> memberships, CancellationToken ct = default) =>
        FolderSidebar.RemoveVirtualMembershipsAsync(rootId, recursive, memberships, ct);
    internal static string DescribeVirtualFolderError(Exception ex) => FolderSidebarViewModel.DescribeVirtualFolderError(ex);
    public Task<IReadOnlyList<MediaReference>> ResolveMediaReferencesAsync(IEnumerable<string> paths, CancellationToken ct = default) =>
        FolderSidebar.ResolveMediaReferencesAsync(paths, ct);
    public Task RelinkVirtualMediaAsync(long mediaId, string expectedOldPath, string newPath, CancellationToken ct = default) =>
        FolderSidebar.RelinkVirtualMediaAsync(mediaId, expectedOldPath, newPath, ct);

    private void ResetFolderCovers(BrowseLocation? target = null) => FolderSidebar.Covers.Reset(target);
    private void PruneFolderCovers(IEnumerable<FolderViewItem> cards) => FolderSidebar.Covers.Prune(cards);
    private FolderCoverResolution? GetFolderCover(BrowseLocation location) => FolderSidebar.Covers.GetCover(location);
    private Task EnsureFolderCoverAsync(BrowseLocation location, bool validate = false, bool probeSource = false) =>
        FolderSidebar.Covers.EnsureCoverAsync(location, validate, probeSource);
    private Task RefreshKnownFolderCoversAsync() => FolderSidebar.Covers.RefreshKnownCoversAsync();

    public async Task RefreshLocationWithCoversAsync()
    {
        var location = CurrentLocation;
        ResetFolderCovers();
        QueueDetailsSelectionRefresh();
        if (IsVirtualLocation) await RefreshVirtualLocationAsync();
        else if (ShowAllSubfolders) await RebuildFileListAsync();
        else await SyncCurrentFolderAsync();
        if (!SameLocation(location, CurrentLocation)) return;
        await RefreshFolderItemsCoreAsync(CancellationToken.None, forceRecount: true);
        await RefreshKnownFolderCoversAsync();
    }

    private CancellationTokenSource? _folderCardWorkCts;
    private CancellationTokenSource? _viewportCoverDebounceCts;
    private ImageDisplayRange _folderVisibleRange;
    private ImageDisplayRange _folderRetainedRange;
    private bool _hasReportedFolderViewport;

    public bool HasFolderItems => FolderItems.Count > 0;
    // Similarity jump navigation stays in the normal media view, so it cannot
    // rely on IsShowingSearchResult alone to hide a potentially huge folder grid.
    public bool ShowFolderSection =>
        !IsShowingSearchResult && !SearchCoordinator.HasSimilarityScores &&
        !ShowAllSubfolders && HasFolderItems;

    private void NotifyFolderSectionSearchStateChanged() =>
        NotifyWorkspaceCounts();

    private void NotifyWorkspaceCounts()
    {
        OnPropertyChanged(nameof(ShowFolderSection));
        OnPropertyChanged(nameof(WorkspaceCountText));
    }

    public string WorkspaceFolderKindText => IsVirtualLocation ? "合集" : "文件夹";
    public string CurrentSearchScopeText => IsVirtualLocation ? "当前合集" : "当前文件夹";
    public string RecursiveSearchScopeText => IsVirtualLocation ? "当前及子合集" : "当前及子文件夹";
    public string IncludeChildrenText => IsVirtualLocation ? "包含子合集" : "包含子文件夹";

    public string WorkspaceCountText => ShowFolderSection
        ? $"{FolderItems.Count} 个{WorkspaceFolderKindText} · {ActiveFileList.Count} 个文件"
        : $"{ActiveFileList.Count} 个文件";

    public IReadOnlyList<FolderTreeNode> FolderBreadcrumbs
    {
        get
        {
            if (IsVirtualLocation)
                return _virtualAncestors.Select(folder => new FolderTreeNode
                {
                    VirtualFolderId = folder.Id, DisplayName = folder.Name
                }).ToArray();
            if (string.IsNullOrWhiteSpace(CurrentFolder))
                return Array.Empty<FolderTreeNode>();

            var result = new List<FolderTreeNode>();
            var importedRoot = FindImportedRoot(CurrentFolder);
            var current = CurrentFolder;
            while (!string.IsNullOrWhiteSpace(current))
            {
                var node = FindNodeByPath(current) ?? new FolderTreeNode
                {
                    Path = current,
                    DisplayName = Path.GetFileName(current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                };
                result.Insert(0, node);
                if (importedRoot != null &&
                    string.Equals(NormalizePath(current), NormalizePath(importedRoot.Path), StringComparison.OrdinalIgnoreCase))
                    break;
                var parent = Directory.GetParent(current)?.FullName;
                if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                    break;
                current = parent ?? string.Empty;
            }
            return result;
        }
    }

    public bool HasBreadcrumbs => FolderBreadcrumbs.Count > 0;

    public IReadOnlyList<FolderTreeNode> WorkspaceAncestorBreadcrumbs
    {
        get
        {
            var breadcrumbs = FolderBreadcrumbs;
            return IsShowingSearchResult ? breadcrumbs : breadcrumbs.Take(breadcrumbs.Count - 1).ToArray();
        }
    }

    public bool HasWorkspaceAncestors => WorkspaceAncestorBreadcrumbs.Count > 0;
    public bool HasWorkspaceFolderTitle => !IsShowingSearchResult && CurrentLocation is not null;

    public string WorkspaceTitle
    {
        get
        {
            if (IsShowingSearchResult)
                return "搜索结果";
            if (IsVirtualLocation)
                return _virtualAncestors.LastOrDefault()?.Name ?? "合集";
            if (string.IsNullOrWhiteSpace(CurrentFolder))
                return "文件夹浏览";

            var name = FindNodeByPath(CurrentFolder)?.DisplayName;
            if (!string.IsNullOrWhiteSpace(name))
                return name;
            name = Path.GetFileName(Path.TrimEndingDirectorySeparator(CurrentFolder));
            return string.IsNullOrWhiteSpace(name) ? CurrentFolder : name;
        }
    }

    partial void OnCurrentFolderChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            SetCurrentLocation(BrowseLocation.ForPhysical(value));
        else if (!IsVirtualLocation)
            SetCurrentLocation(null);
        NotifyWorkspaceLocationChanged();
    }

    private void NotifyWorkspaceLocationChanged()
    {
        OnPropertyChanged(nameof(WorkspaceFolderKindText));
        OnPropertyChanged(nameof(CurrentSearchScopeText));
        OnPropertyChanged(nameof(RecursiveSearchScopeText));
        OnPropertyChanged(nameof(IncludeChildrenText));
        NotifyWorkspaceCounts();
        OnPropertyChanged(nameof(FolderBreadcrumbs));
        OnPropertyChanged(nameof(HasBreadcrumbs));
        OnPropertyChanged(nameof(WorkspaceTitle));
        OnPropertyChanged(nameof(WorkspaceAncestorBreadcrumbs));
        OnPropertyChanged(nameof(HasWorkspaceAncestors));
        OnPropertyChanged(nameof(HasWorkspaceFolderTitle));
    }

    private FolderTreeNode? FindImportedRoot(string folderPath)
    {
        var normalizedFolder = NormalizePath(folderPath);
        return FolderTree
            .Where(node => IsSameOrDescendant(normalizedFolder, NormalizePath(node.Path)))
            .OrderByDescending(node => NormalizePath(node.Path).Length)
            .FirstOrDefault();
    }

    private static bool IsSameOrDescendant(string path, string root)
    {
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            return false;
        return root.EndsWith(Path.DirectorySeparatorChar) ||
               root.EndsWith(Path.AltDirectorySeparatorChar) ||
               path.Length > root.Length &&
               (path[root.Length] == Path.DirectorySeparatorChar || path[root.Length] == Path.AltDirectorySeparatorChar);
    }

    partial void OnFolderItemsChanged(ObservableCollection<FolderViewItem> value) =>
        NotifyFolderItemsPublished(value, preserveViewport: false);

    private void NotifyFolderItemsPublished(IReadOnlyList<FolderViewItem> items, bool preserveViewport)
    {
        FolderSidebar.Covers.RebuildCardIndex(items);
        if (!preserveViewport)
        {
            _hasReportedFolderViewport = false;
            _folderVisibleRange = default;
            _folderRetainedRange = default;
        }
        OnPropertyChanged(nameof(HasFolderItems));
        NotifyWorkspaceCounts();
        OnPropertyChanged(nameof(HasBreadcrumbs));
    }

    private void CancelFolderCardWork()
    {
        FolderSidebar.CardCounts.Cancel();
        _viewportCoverDebounceCts?.Cancel();
        _viewportCoverDebounceCts?.Dispose();
        _viewportCoverDebounceCts = null;
        _folderCardWorkCts?.Cancel();
        _folderCardWorkCts?.Dispose();
        _folderCardWorkCts = null;
    }

    private CancellationToken ResetFolderCardWorkScope(CancellationToken parentToken)
    {
        CancelFolderCardWork();
        _folderCardWorkCts = parentToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(parentToken)
            : new CancellationTokenSource();
        return _folderCardWorkCts.Token;
    }

    private ImageDisplayRange GetEffectiveFolderViewportRange()
    {
        var count = FolderItems.Count;
        if (count <= 0) return default;
        if (!_hasReportedFolderViewport)
            return new ImageDisplayRange(0, Math.Min(count, InitialFolderViewportFallbackCount));

        var start = Math.Clamp(_folderRetainedRange.StartIndex, 0, count);
        var end = Math.Clamp(_folderRetainedRange.EndExclusive, start, count);
        return new ImageDisplayRange(start, end - start);
    }

    public void UpdateFolderViewportRange(ImageDisplayRange visibleRange, ImageDisplayRange retainedRange)
    {
        var changed = !_hasReportedFolderViewport ||
                      _folderVisibleRange != visibleRange ||
                      _folderRetainedRange != retainedRange;
        _hasReportedFolderViewport = true;
        _folderVisibleRange = visibleRange;
        _folderRetainedRange = retainedRange;
        if (!changed || FolderItems.Count == 0 || ShowAllSubfolders)
            return;

        ScheduleVisibleFolderCardWork(debounceColdCovers: true);
    }

    public Task RefreshFolderItemsAsync(CancellationToken cancellationToken = default) =>
        RefreshFolderItemsCoreAsync(cancellationToken, forceRecount: false);

    private async Task RefreshFolderItemsCoreAsync(CancellationToken cancellationToken, bool forceRecount)
    {
        if (!cancellationToken.CanBeCanceled)
            cancellationToken = CurrentFolderWorkToken;
        if (CurrentLocation?.VirtualFolderId is { } virtualId)
        {
            _folderItemsOwnerPath = null;
            await RefreshVirtualFolderCardsAsync(virtualId, cancellationToken);
            return;
        }
        var folder = CurrentFolder;
        var requestVersion = Interlocked.Increment(ref _folderItemsRequestVersion);
        var isSameFolder = !string.IsNullOrWhiteSpace(folder) &&
            string.Equals(_folderItemsOwnerPath, folder, StringComparison.OrdinalIgnoreCase);

        if (ShowAllSubfolders || string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            Interlocked.Increment(ref _folderThumbnailRequestVersion);
            CancelFolderCardWork();
            _folderItemsOwnerPath = null;
            await PublishFolderItemsAsync(new BatchObservableCollection<FolderViewItem>());
            await PublishFolderBreadcrumbsAsync();
            return;
        }

        if (!isSameFolder)
        {
            Interlocked.Increment(ref _folderThumbnailRequestVersion);
            CancelFolderCardWork();
            _folderItemsOwnerPath = folder;
            await PublishFolderItemsAsync(new BatchObservableCollection<FolderViewItem>());
        }

        List<string>? directories;
        try
        {
            directories = await Task.Run(
                () => FolderItemsReconciler.TryEnumerateDirectories(folder, cancellationToken),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (directories is null || !IsCurrentFolderRequest(folder, requestVersion))
            return;

        await _dispatcher.InvokeAsync(() =>
        {
            if (!IsCurrentFolderRequest(folder, requestVersion))
                return;

            _folderItemsOwnerPath = folder;
            var reconciled = FolderItemsReconciler.Reconcile(FolderItems, directories);
            if (!reconciled.Changed && isSameFolder && !forceRecount)
                return;

            if (isSameFolder)
                FolderItemsWillReplace?.Invoke();

            Interlocked.Increment(ref _folderThumbnailRequestVersion);
            PruneFolderCovers(reconciled.Items);
            if (isSameFolder && FolderItems is BatchObservableCollection<FolderViewItem> batch)
            {
                batch.ReplaceAll(reconciled.Items);
                NotifyFolderItemsPublished(FolderItems, preserveViewport: _hasReportedFolderViewport);
            }
            else
            {
                FolderItems = new BatchObservableCollection<FolderViewItem>(reconciled.Items);
            }

            if (isSameFolder)
                FolderItemsReplaced?.Invoke();

            _folderThumbnailDecodeWidth = GetFolderThumbnailDecodeWidth();
            var workToken = ResetFolderCardWorkScope(cancellationToken);
            FolderSidebar.CardCounts.StartWorkers(
                requestVersion, FolderItems, isVirtual: false, workToken, skipLoaded: isSameFolder && !forceRecount);
            ScheduleVisibleFolderCardWork(debounceColdCovers: false);
        });

        if (!IsCurrentFolderRequest(folder, requestVersion))
            return;

        _ = SyncTreeWithLiveDirectoriesAsync(folder, directories, cancellationToken);
        await PublishFolderBreadcrumbsAsync();
    }

    private async Task RefreshVirtualFolderCardsAsync(long folderId, CancellationToken token,
        IReadOnlyList<VirtualFolderInfo>? preparedChildren = null, bool refreshDetails = true)
    {
        if (VirtualFolderRepository is not { } repository) return;
        var request = Interlocked.Increment(ref _folderItemsRequestVersion);
        Interlocked.Increment(ref _folderThumbnailRequestVersion);
        CancelFolderCardWork();
        bool IsCurrent() => !token.IsCancellationRequested && CurrentLocation?.VirtualFolderId == folderId &&
            request == Volatile.Read(ref _folderItemsRequestVersion);
        try
        {
            var children = preparedChildren ?? (ShowAllSubfolders ? Array.Empty<VirtualFolderInfo>() :
                await Task.Run(() => repository.GetChildrenAsync(folderId, token), token));
            if (!IsCurrent()) return;
            var cards = children.Select(child => new FolderViewItem
            {
                VirtualFolderId = child.Id, DisplayName = child.Name,
                IsSelected = child.Id == _preferredVirtualDetailFolderId
            }).ToArray();
            if (cards.All(card => !card.IsSelected)) _preferredVirtualDetailFolderId = null;
            if (!ShowAllSubfolders) PruneFolderCovers(cards);
            FolderItems = new(cards);
            _folderThumbnailDecodeWidth = GetFolderThumbnailDecodeWidth();
            if (refreshDetails)
            {
                _ = PopulateVirtualFolderDetailsAsync(folderId, IsCurrent, token);
                if (_preferredVirtualDetailFolderId is { } selectedChild)
                    _ = PopulateVirtualFolderDetailsAsync(selectedChild, IsCurrent, token);
            }
            if (!ShowAllSubfolders && cards.Length > 0)
            {
                var workToken = ResetFolderCardWorkScope(token);
                FolderSidebar.CardCounts.StartWorkers(request, FolderItems, isVirtual: true, workToken);
                ScheduleVisibleFolderCardWork(debounceColdCovers: false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (IsCurrent()) AppLogger.Warn($"Virtual folder cards failed id={folderId}: {ex}");
        }
    }

    private void ScheduleVisibleFolderCardWork(bool debounceColdCovers, bool forceRefreshCovers = false)
    {
        if (FolderItems.Count == 0 || ShowAllSubfolders) return;
        var range = GetEffectiveFolderViewportRange();
        if (range.IsEmpty) return;

        FolderSidebar.CardCounts.PrioritizeVisibleRange(Volatile.Read(ref _folderItemsRequestVersion), range);

        var coldLocations = new List<BrowseLocation>();
        var cachedToValidate = new List<(BrowseLocation Location, string Path, string? Version)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = range.StartIndex; i < range.EndExclusive && i < FolderItems.Count; i++)
        {
            var card = FolderItems[i];
            var location = FolderCoverCoordinator.GetCardLocation(card);
            if (!seen.Add(location.CacheKey)) continue;

            if (!forceRefreshCovers && FolderSidebar.Covers.TryGetCachedCover(location.CacheKey, out var read))
            {
                if (!string.Equals(card.CoverMediaPath, read.Path, StringComparison.OrdinalIgnoreCase) ||
                    (read.Preview?.Data is not null && !ReferenceEquals(card.ThumbnailData, read.Preview.Data)) ||
                    (read.Path is null && card.ThumbnailData is not null))
                {
                    card.CoverMediaPath = read.Path;
                    card.ThumbnailData = read.Preview?.Data;
                }
                card.IsLoadingThumbnail = false;
                if (read.Path != null)
                    cachedToValidate.Add((location, read.Path, read.Preview?.Version));
                continue;
            }

            if (!FolderSidebar.Covers.IsJobActive(location.CacheKey))
                coldLocations.Add(location);
        }

        if (coldLocations.Count == 0 && cachedToValidate.Count == 0)
            return;

        _viewportCoverDebounceCts?.Cancel();
        _viewportCoverDebounceCts?.Dispose();
        _viewportCoverDebounceCts = null;

        var parentToken = _folderCardWorkCts?.Token ?? CurrentFolderWorkToken;
        if (!debounceColdCovers)
        {
            _ = ExecuteViewportCoverBatchAsync(coldLocations, cachedToValidate, forceRefreshCovers, parentToken);
            return;
        }

        var requestVersion = Volatile.Read(ref _folderItemsRequestVersion);
        var debounceCts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        _viewportCoverDebounceCts = debounceCts;
        var ct = debounceCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(25, ct).ConfigureAwait(false);
                await _dispatcher.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(_viewportCoverDebounceCts, debounceCts) ||
                        ct.IsCancellationRequested ||
                        requestVersion != Volatile.Read(ref _folderItemsRequestVersion))
                        return;
                    _ = ExecuteViewportCoverBatchAsync(coldLocations, cachedToValidate, forceRefreshCovers, parentToken);
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }, CancellationToken.None);
    }

    private async Task ExecuteViewportCoverBatchAsync(
        IReadOnlyList<BrowseLocation> coldLocations,
        IReadOnlyList<(BrowseLocation Location, string Path, string? Version)> cachedToValidate,
        bool forceValidate,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;
        try
        {
            if (cachedToValidate.Count > 0)
            {
                var stale = await Task.Run(() => cachedToValidate
                    .Where(item => !FolderCoverSession.IsSourceCurrent(_thumbCache, item.Path, item.Version))
                    .Select(item => item.Location)
                    .ToArray(), ct).ConfigureAwait(false);
                if (!ct.IsCancellationRequested && stale.Length > 0)
                {
                    await _dispatcher.InvokeAsync(() =>
                    {
                        if (ct.IsCancellationRequested) return;
                        foreach (var loc in stale)
                            _ = EnsureFolderCoverAsync(loc, probeSource: true);
                    });
                }
            }

            if (!ct.IsCancellationRequested && coldLocations.Count > 0)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    if (ct.IsCancellationRequested) return;
                    var activeKeys = new HashSet<string>(StringComparer.Ordinal);
                    var range = GetEffectiveFolderViewportRange();
                    for (var i = range.StartIndex; i < range.EndExclusive && i < FolderItems.Count; i++)
                        activeKeys.Add(FolderCoverCoordinator.GetCardLocation(FolderItems[i]).CacheKey);

                    foreach (var loc in coldLocations)
                    {
                        if (activeKeys.Contains(loc.CacheKey))
                            _ = EnsureFolderCoverAsync(loc, validate: true);
                    }
                });
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLogger.Warn($"Viewport folder cover batch failed: {ex.Message}");
        }
    }

    private async Task PopulateVirtualFolderDetailsAsync(long folderId, Func<bool> isCurrent, CancellationToken token)
    {
        if (VirtualFolderRepository is not { } repository) return;
        try
        {
            var browse = _browseScope;
            var location = BrowseLocation.ForVirtual(folderId);
            var ancestors = folderId == CurrentLocation?.VirtualFolderId
                ? _virtualAncestors
                : await Task.Run(() => repository.GetAncestorsAsync(folderId, token), token);
            if (ancestors.Count == 0 || !isCurrent()) return;
            var subtree = browse is { Recursive: true } && SameLocation(browse.Location, location)
                ? browse : await ResolveMediaScopeAsync(location, recursive: true, token);
            var availabilityCache = _virtualAvailability;
            var details = await Task.Run(() =>
            {
                var missing = 0;
                var directCount = 0;
                foreach (var member in subtree.Members)
                {
                    token.ThrowIfCancellationRequested();
                    if (member.MembershipFolderIds.Contains(folderId)) directCount++;
                    var availability = availabilityCache.GetOrAdd(member.FilePath, ProbeMediaAvailability);
                    if (availability == MediaAvailability.Missing) missing++;
                }
                return new VirtualFolderDetails(ancestors[^1].Name,
                    string.Join(" / ", ancestors.Select(folder => folder.Name)),
                    directCount, subtree.Members.Count, missing, null);
            }, token);
            if (!isCurrent()) return;
            if (folderId == CurrentLocation?.VirtualFolderId)
                _virtualDetails = details;
            if (folderId == _preferredVirtualDetailFolderId)
                _virtualCardDetails = details;
            foreach (var item in Images.Concat(ContinuousImageItemSource?.GetAllCachedItems() ?? []))
            {
                if (item.MediaId.HasValue && availabilityCache.TryGetValue(item.FilePath, out var availability) &&
                    item.Availability != availability)
                    SetMediaAvailability(item, availability);
            }
            QueueDetailsSelectionRefresh();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (isCurrent()) AppLogger.Warn($"Virtual folder details failed id={folderId}: {ex}");
        }
    }

    private Task SyncTreeWithLiveDirectoriesAsync(string folder, IReadOnlyList<string> liveDirectories, CancellationToken ct) =>
        FolderSidebar.TreeSync.SyncTreeWithLiveDirectoriesAsync(folder, liveDirectories, ct);

    public Task HandleLocalFolderDeletedAsync(string deletedFolderPath, CancellationToken ct = default) =>
        FolderSidebar.TreeSync.HandleLocalFolderDeletedAsync(deletedFolderPath, ct);

    public Task HandleLocalFolderCreatedOrCopiedAsync(string createdFolderPath, CancellationToken ct = default) =>
        FolderSidebar.TreeSync.HandleLocalFolderCreatedOrCopiedAsync(createdFolderPath, ct);

    public Task HandleLocalFolderMovedAsync(string sourceDir, string destinationDir, CancellationToken ct = default) =>
        FolderSidebar.TreeSync.HandleLocalFolderMovedAsync(sourceDir, destinationDir, ct);

    private bool IsCurrentFolderRequest(string folder, int requestVersion) =>
        requestVersion == Volatile.Read(ref _folderItemsRequestVersion) &&
        !ShowAllSubfolders &&
        string.Equals(folder, CurrentFolder, StringComparison.OrdinalIgnoreCase);

    private Task PublishFolderItemsAsync(ObservableCollection<FolderViewItem> items) =>
        _dispatcher.InvokeAsync(() => FolderItems = items);

    private Task PublishFolderBreadcrumbsAsync() =>
        _dispatcher.InvokeAsync(NotifyWorkspaceLocationChanged);

    public Task RefreshFolderCardThumbnailsForCurrentScaleAsync()
    {
        var decodeWidth = GetFolderThumbnailDecodeWidth();
        if (decodeWidth == _folderThumbnailDecodeWidth || FolderItems.Count == 0)
            return Task.CompletedTask;

        _folderThumbnailDecodeWidth = decodeWidth;
        Interlocked.Increment(ref _folderThumbnailRequestVersion);
        ScheduleVisibleFolderCardWork(debounceColdCovers: true, forceRefreshCovers: true);
        return Task.CompletedTask;
    }

    private int GetFolderThumbnailDecodeWidth()
    {
        var desired = Math.Max(120, ThumbnailBaseWidth);
        return desired switch
        {
            <= 180 => 160,
            <= 280 => 240,
            <= 400 => 320,
            _ => 480
        };
    }

    private Task LoadFolderCardThumbnailAsync(
        FolderViewItem item,
        string folder,
        int requestVersion,
        int decodeWidth,
        CancellationToken cancellationToken)
    {
        var location = FolderCoverCoordinator.GetCardLocation(item);
        if (cancellationToken.IsCancellationRequested ||
            requestVersion != Volatile.Read(ref _folderThumbnailRequestVersion) ||
            !FolderSidebar.Covers.HasCardForLocation(location))
            return Task.CompletedTask;
        return EnsureFolderCoverAsync(location, validate: true);
    }

    public async Task OpenFolderFromCardAsync(FolderViewItem item)
    {
        if (item?.VirtualFolderId is { } id)
        {
            await NavigateToLocationAsync(BrowseLocation.ForVirtual(id));
            return;
        }
        if (item == null || !Directory.Exists(item.FolderPath))
        {
            StatusText = "文件夹不存在或已被移动";
            await RefreshFolderItemsAsync();
            return;
        }

        await OpenFolderWithTreeSyncAsync(item.FolderPath);
    }

    public Task OpenFolderFromCardAsync(string folderPath)
    {
        var cards = FolderSidebar.Covers.GetCardsForLocation(BrowseLocation.ForPhysical(folderPath));
        var item = cards.Count > 0 ? cards[0] : null;
        return item != null
            ? OpenFolderFromCardAsync(item)
            : OpenFolderPathAsync(folderPath);
    }

    private async Task OpenFolderPathAsync(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            StatusText = "文件夹不存在或已被移动";
            return;
        }
        await OpenFolderWithTreeSyncAsync(folderPath);
    }

    public async Task OpenBreadcrumbAsync(FolderTreeNode breadcrumb)
    {
        if (breadcrumb?.VirtualFolderId is { } id)
        {
            await NavigateToLocationAsync(BrowseLocation.ForVirtual(id));
            return;
        }
        if (breadcrumb == null || string.IsNullOrWhiteSpace(breadcrumb.Path))
            return;
        await OpenFolderWithTreeSyncAsync(breadcrumb.Path);
    }

    private async Task OpenFolderWithTreeSyncAsync(string folderPath, CancellationToken ct = default,
        FolderNavigationRequest? navigation = null)
    {
        navigation ??= BeginFolderLocationRequest(FolderNavigationOrigin.User);
        // Loading the browsing surface has priority. Tree expansion can involve
        // filesystem enumeration, so it runs concurrently and does not delay a
        // double-click or breadcrumb navigation.
        var navigationVersion = Interlocked.Increment(ref _folderNavigationVersion);
        bool IsCurrentNavigation() =>
            !ct.IsCancellationRequested &&
            IsFolderLocationRequestCurrent(navigation) &&
            navigationVersion == Volatile.Read(ref _folderNavigationVersion) &&
            string.Equals(CurrentFolder, folderPath, StringComparison.OrdinalIgnoreCase);

        var loadTask = LoadFolderCoreAsync(folderPath, preferredFilePath: null, isCurrent: null,
            cancellationToken: ct, preserveCoverSelection: false, navigation);
        // A shortcut prepares its destination before committing CurrentFolder.
        // Find the node on the existing tree after that commit.
        var treeTask = navigation.IsShortcut ? null :
            ExpandAndHighlightFolderAsync(folderPath, syncSelection: false, isCurrent: IsCurrentNavigation);
        await loadTask;
        if (!IsCurrentNavigation())
            return;

        var node = await (treeTask ?? ExpandAndHighlightFolderAsync(folderPath, syncSelection: false,
            isCurrent: IsCurrentNavigation));
        if (!IsCurrentNavigation())
            return;
        if (node == null)
        {
            await RefreshFolderTreeAsync();
            if (!IsCurrentNavigation())
                return;
            node = await ExpandAndHighlightFolderAsync(folderPath, syncSelection: false, isCurrent: IsCurrentNavigation);
        }
        if (node != null && IsCurrentNavigation())
        {
            _isProgrammaticFolderSelection = true;
            SelectedFolderNode = node;
            _isProgrammaticFolderSelection = false;
            TreeScrollToNodeRequested?.Invoke(node);
        }
        if (IsCurrentNavigation())
            _ = SaveSettingsAsync();
    }

    /// <summary>Keeps tags, hashes and vectors attached after an in-app folder move.</summary>
    public async Task UpdateMovedMediaPathsAsync(IReadOnlyDictionary<string, string> movedPaths)
    {
        foreach (var (oldPath, newPath) in movedPaths)
        {
            var metadata = await _metaRepo.GetByPathAsync(oldPath);
            if (metadata?.FolderId is long folderId)
                await _metaRepo.UpdateFilePathAsync(metadata.Id, newPath, folderId);
        }
    }
}
