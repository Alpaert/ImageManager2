using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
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
    private readonly SemaphoreSlim _folderMetadataGate = new(8, 8);
    private const int InitialFolderViewportFallbackCount = 40;
    private int _folderThumbnailRequestVersion;
    private int _folderItemsRequestVersion;
    private int _folderNavigationVersion;
    private int _folderThumbnailDecodeWidth;
    [ObservableProperty]
    private ObservableCollection<FolderViewItem> _folderItems = new();

    public BatchObservableCollection<FolderTreeNode> FlattenedFolderTree => _flattenedFolderTreeSource.VisibleNodes;

    private CancellationTokenSource? _folderCardWorkCts;
    private CancellationTokenSource? _viewportCoverDebounceCts;
    private FolderCountWorkState? _activeCountWork;
    private ImageDisplayRange _folderVisibleRange;
    private ImageDisplayRange _folderRetainedRange;
    private bool _hasReportedFolderViewport;

    private sealed class FolderCountWorkState
    {
        public readonly int RequestVersion;
        public readonly IReadOnlyList<FolderViewItem> Items;
        public readonly bool IsVirtual;
        public readonly CancellationToken Token;
        public readonly object Gate = new();
        public readonly bool[] Claimed;
        public readonly bool[] QueuedPriority;
        public readonly Queue<int> PriorityQueue = new();
        public readonly ConcurrentQueue<(int Index, int Count)> PendingResults = new();
        public int NextBackgroundIndex;
        public int FlushScheduled;

        public FolderCountWorkState(int requestVersion, IReadOnlyList<FolderViewItem> items, bool isVirtual, CancellationToken token)
        {
            RequestVersion = requestVersion;
            Items = items;
            IsVirtual = isVirtual;
            Token = token;
            Claimed = new bool[items.Count];
            QueuedPriority = new bool[items.Count];
        }
    }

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

    partial void OnFolderItemsChanged(ObservableCollection<FolderViewItem> value)
    {
        RebuildFolderCardIndex(value);
        _hasReportedFolderViewport = false;
        _folderVisibleRange = default;
        _folderRetainedRange = default;
        OnPropertyChanged(nameof(HasFolderItems));
        NotifyWorkspaceCounts();
        OnPropertyChanged(nameof(HasBreadcrumbs));
    }

    private void CancelFolderCardWork()
    {
        _activeCountWork = null;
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

    public async Task RefreshFolderItemsAsync(CancellationToken cancellationToken = default)
    {
        if (!cancellationToken.CanBeCanceled)
            cancellationToken = CurrentFolderWorkToken;
        if (CurrentLocation?.VirtualFolderId is { } virtualId)
        {
            await RefreshVirtualFolderCardsAsync(virtualId, cancellationToken);
            return;
        }
        var folder = CurrentFolder;
        var requestVersion = Interlocked.Increment(ref _folderItemsRequestVersion);
        Interlocked.Increment(ref _folderThumbnailRequestVersion);
        CancelFolderCardWork();
        await PublishFolderItemsAsync(new ObservableCollection<FolderViewItem>());
        if (ShowAllSubfolders || string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            await PublishFolderBreadcrumbsAsync();
            return;
        }

        var directories = await Task.Run(() =>
        {
            try
            {
                return Directory.EnumerateDirectories(folder)
                    .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch
            {
                return new List<string>();
            }
        }, cancellationToken);

        if (!IsCurrentFolderRequest(folder, requestVersion))
            return;

        var items = directories.Select(directory => new FolderViewItem
        {
            FolderPath = directory,
            DisplayName = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        }).ToList();
        await _dispatcher.InvokeAsync(() =>
        {
            if (IsCurrentFolderRequest(folder, requestVersion))
            {
                PruneFolderCovers(items);
                FolderItems = new ObservableCollection<FolderViewItem>(items);
                _folderThumbnailDecodeWidth = GetFolderThumbnailDecodeWidth();
                var workToken = ResetFolderCardWorkScope(cancellationToken);
                StartFolderCountWorkers(requestVersion, FolderItems, isVirtual: false, workToken);
                ScheduleVisibleFolderCardWork(debounceColdCovers: false);
            }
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
                StartFolderCountWorkers(request, FolderItems, isVirtual: true, workToken);
                ScheduleVisibleFolderCardWork(debounceColdCovers: false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (IsCurrent()) AppLogger.Warn($"Virtual folder cards failed id={folderId}: {ex}");
        }
    }

    private void StartFolderCountWorkers(
        int requestVersion,
        IReadOnlyList<FolderViewItem> items,
        bool isVirtual,
        CancellationToken token)
    {
        if (items.Count == 0 || token.IsCancellationRequested) return;
        var state = new FolderCountWorkState(requestVersion, items, isVirtual, token);
        _activeCountWork = state;
        PrioritizeCountRange(state, GetEffectiveFolderViewportRange());

        var workerCount = Math.Min(4, items.Count);
        for (var w = 0; w < workerCount; w++)
        {
            _ = Task.Run(async () => await RunFolderCountWorkerAsync(state), CancellationToken.None);
        }
    }

    private static void PrioritizeCountRange(FolderCountWorkState state, ImageDisplayRange range)
    {
        if (range.IsEmpty) return;
        var start = Math.Clamp(range.StartIndex, 0, state.Items.Count);
        var end = Math.Clamp(range.EndExclusive, start, state.Items.Count);
        lock (state.Gate)
        {
            for (var i = start; i < end; i++)
            {
                if (!state.Claimed[i] && !state.QueuedPriority[i])
                {
                    state.QueuedPriority[i] = true;
                    state.PriorityQueue.Enqueue(i);
                }
            }
        }
    }

    private static int TryTakeNextCountIndex(FolderCountWorkState state)
    {
        lock (state.Gate)
        {
            while (state.PriorityQueue.Count > 0)
            {
                var idx = state.PriorityQueue.Dequeue();
                if (!state.Claimed[idx])
                {
                    state.Claimed[idx] = true;
                    return idx;
                }
            }

            while (state.NextBackgroundIndex < state.Items.Count)
            {
                var idx = state.NextBackgroundIndex++;
                if (!state.Claimed[idx])
                {
                    state.Claimed[idx] = true;
                    return idx;
                }
            }

            return -1;
        }
    }

    private async Task RunFolderCountWorkerAsync(FolderCountWorkState state)
    {
        try
        {
            while (!state.Token.IsCancellationRequested &&
                   state.RequestVersion == Volatile.Read(ref _folderItemsRequestVersion))
            {
                var idx = TryTakeNextCountIndex(state);
                if (idx < 0) break;

                var item = state.Items[idx];
                int count;
                if (state.IsVirtual)
                {
                    if (VirtualFolderRepository is not { } repository || item.VirtualFolderId is not { } id)
                        continue;
                    var members = await repository.GetMembersAsync(id, false, state.Token).ConfigureAwait(false);
                    count = members.Count;
                }
                else
                {
                    count = CountDirectMediaFiles(item.FolderPath, state.Token);
                }

                if (state.Token.IsCancellationRequested ||
                    state.RequestVersion != Volatile.Read(ref _folderItemsRequestVersion))
                    break;

                state.PendingResults.Enqueue((idx, count));
                SchedulePendingCountFlush(state);
            }
        }
        catch (OperationCanceledException) when (state.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLogger.Warn($"Folder card count worker failed: {ex.Message}");
        }
    }

    private void SchedulePendingCountFlush(FolderCountWorkState state)
    {
        if (Interlocked.CompareExchange(ref state.FlushScheduled, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(35, state.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Exchange(ref state.FlushScheduled, 0);
                return;
            }

            await _dispatcher.InvokeAsync(() =>
            {
                Interlocked.Exchange(ref state.FlushScheduled, 0);
                if (state.Token.IsCancellationRequested ||
                    state.RequestVersion != Volatile.Read(ref _folderItemsRequestVersion))
                    return;

                var applied = 0;
                while (state.PendingResults.TryDequeue(out var update))
                {
                    if ((uint)update.Index < (uint)state.Items.Count)
                        state.Items[update.Index].SetMediaCount(update.Count);
                    applied++;
                    if (applied >= 250 && !state.PendingResults.IsEmpty)
                    {
                        SchedulePendingCountFlush(state);
                        break;
                    }
                }
            });
        }, CancellationToken.None);
    }

    private void ScheduleVisibleFolderCardWork(bool debounceColdCovers, bool forceRefreshCovers = false)
    {
        if (FolderItems.Count == 0 || ShowAllSubfolders) return;
        var range = GetEffectiveFolderViewportRange();
        if (range.IsEmpty) return;

        if (_activeCountWork is { } countWork &&
            countWork.RequestVersion == Volatile.Read(ref _folderItemsRequestVersion))
        {
            PrioritizeCountRange(countWork, range);
        }

        var coldLocations = new List<BrowseLocation>();
        var cachedToValidate = new List<(BrowseLocation Location, string Path, string? Version)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = range.StartIndex; i < range.EndExclusive && i < FolderItems.Count; i++)
        {
            var card = FolderItems[i];
            var location = GetCardLocation(card);
            if (!seen.Add(location.CacheKey)) continue;

            if (!forceRefreshCovers && _folderCovers.TryGetValue(location.CacheKey, out var existing))
            {
                var read = existing.Read();
                if (!string.Equals(card.CoverMediaPath, read.Path, StringComparison.OrdinalIgnoreCase) ||
                    !ReferenceEquals(card.ThumbnailData, read.Preview?.Data))
                {
                    card.CoverMediaPath = read.Path;
                    card.ThumbnailData = read.Preview?.Data;
                }
                card.IsLoadingThumbnail = false;
                if (read.Path != null)
                    cachedToValidate.Add((location, read.Path, read.Preview?.Version));
                continue;
            }

            if (!_folderCoverJobs.ContainsKey(location.CacheKey))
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
                        activeKeys.Add(GetCardLocation(FolderItems[i]).CacheKey);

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

    private async Task SyncTreeWithLiveDirectoriesAsync(string folder, IReadOnlyList<string> liveDirectories, CancellationToken ct)
    {
        try
        {
            var node = FindNodeByPath(folder);
            if (node != null)
            {
                await node.SyncWithDirectoriesAsync(liveDirectories, ct);
                return;
            }

            if (_folderTreeCache == null) return;
            var cached = await _folderTreeCache.TryGetChildrenAsync(folder, ct).ConfigureAwait(false);
            if (cached == null) return;

            var liveNames = liveDirectories
                .Select(d => Path.GetFileName(d.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
                .ToArray();
            if (cached.Count == liveNames.Length &&
                cached.Select(c => c.Name).SequenceEqual(liveNames, StringComparer.OrdinalIgnoreCase))
                return;

            var cachedLookup = cached.ToDictionary(c => c.Name, c => c.HasChildren, StringComparer.OrdinalIgnoreCase);
            var updated = new CachedFolderChild[liveDirectories.Count];
            var toProbe = new List<(int Index, string Path, string Name)>();
            for (var i = 0; i < liveDirectories.Count; i++)
            {
                var path = liveDirectories[i];
                var name = liveNames[i];
                if (cachedLookup.TryGetValue(name, out var hasChildren))
                    updated[i] = new CachedFolderChild(name, hasChildren);
                else
                    toProbe.Add((i, path, name));
            }

            if (toProbe.Count > 0)
            {
                await Parallel.ForEachAsync(toProbe, new ParallelOptions
                {
                    MaxDegreeOfParallelism = 8,
                    CancellationToken = ct
                }, (entry, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    updated[entry.Index] = new CachedFolderChild(
                        entry.Name,
                        FolderTreeNode.DirectoryHasSubdirectories(entry.Path));
                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);
            }

            await _folderTreeCache.SaveChildrenAsync(folder, updated, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLogger.Warn($"Sync tree cache failed for {folder}: {ex.Message}");
        }
    }

    public async Task HandleLocalFolderDeletedAsync(string deletedFolderPath, CancellationToken ct = default)
    {
        await RemoveDeletedFolderFromTreeAndCacheAsync(deletedFolderPath, ct);
        await RefreshFolderItemsAsync(ct);
    }

    public async Task HandleLocalFolderCreatedOrCopiedAsync(string createdFolderPath, CancellationToken ct = default)
    {
        await AddCreatedFolderToTreeAndCacheAsync(createdFolderPath, ct);
        await RefreshFolderItemsAsync(ct);
    }

    public async Task HandleLocalFolderMovedAsync(string sourceDir, string destinationDir, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(sourceDir) && _folderTreeCache != null)
            await _folderTreeCache.InvalidateAsync(sourceDir, includeDescendants: true, ct);

        var normalizedSource = NormalizePath(sourceDir);
        var movedRoot = FolderTree.FirstOrDefault(r =>
            string.Equals(NormalizePath(r.Path), normalizedSource, StringComparison.OrdinalIgnoreCase));
        if (movedRoot != null)
        {
            await RefreshFolderTreeAsync();
            return;
        }

        await RemoveDeletedFolderFromTreeAndCacheAsync(sourceDir, ct);
        await AddCreatedFolderToTreeAndCacheAsync(destinationDir, ct);
        await RefreshFolderItemsAsync(ct);
    }

    private async Task RemoveDeletedFolderFromTreeAndCacheAsync(string deletedFolderPath, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(deletedFolderPath) && _folderTreeCache != null)
            await _folderTreeCache.InvalidateAsync(deletedFolderPath, includeDescendants: true, ct);

        var normalizedDeleted = NormalizePath(deletedFolderPath);
        var rootMatch = FolderTree.FirstOrDefault(r =>
            string.Equals(NormalizePath(r.Path), normalizedDeleted, StringComparison.OrdinalIgnoreCase));
        if (rootMatch != null)
        {
            FolderTree.Remove(rootMatch);
            return;
        }

        var parentPath = Path.GetDirectoryName(normalizedDeleted);
        if (string.IsNullOrWhiteSpace(parentPath)) return;

        var parentNode = FindNodeByPath(parentPath);
        if (parentNode != null && parentNode.ChildrenLoaded)
        {
            var liveDirs = await Task.Run(() =>
            {
                try
                {
                    return Directory.Exists(parentPath)
                        ? Directory.EnumerateDirectories(parentPath)
                            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                            .ToList()
                        : new List<string>();
                }
                catch { return new List<string>(); }
            }, ct);
            await parentNode.SyncWithDirectoriesAsync(liveDirs, ct);
        }
        else if (_folderTreeCache != null)
        {
            var cached = await _folderTreeCache.TryGetChildrenAsync(parentPath, ct);
            if (cached != null)
            {
                var deletedName = Path.GetFileName(normalizedDeleted);
                var updated = cached.Where(c => !string.Equals(c.Name, deletedName, StringComparison.OrdinalIgnoreCase)).ToArray();
                await _folderTreeCache.SaveChildrenAsync(parentPath, updated, ct);
            }
        }
    }

    private async Task AddCreatedFolderToTreeAndCacheAsync(string createdFolderPath, CancellationToken ct)
    {
        var normalizedCreated = NormalizePath(createdFolderPath);
        var parentPath = Path.GetDirectoryName(normalizedCreated);
        if (string.IsNullOrWhiteSpace(parentPath) || !Directory.Exists(normalizedCreated)) return;

        var createdName = Path.GetFileName(normalizedCreated);
        var hasChildren = await Task.Run(() => FolderTreeNode.DirectoryHasSubdirectories(normalizedCreated), ct);
        var parentNode = FindNodeByPath(parentPath);
        if (parentNode != null)
        {
            if (parentNode.ChildrenLoaded)
            {
                var existing = parentNode.Children.FirstOrDefault(c =>
                    string.Equals(NormalizePath(c.Path), normalizedCreated, StringComparison.OrdinalIgnoreCase));
                if (existing == null)
                {
                    var inserted = new FolderTreeNode
                    {
                        Path = normalizedCreated,
                        DisplayName = createdName,
                        TreeCache = _folderTreeCache,
                        ChildrenUpdated = _folderTreeIndex.OnNodeChildrenUpdated
                    };
                    inserted.SetHasRealChildrenHint(hasChildren);
                    var next = parentNode.Children
                        .Where(c => !FolderTreeNode.IsPlaceholderNode(c))
                        .Append(inserted)
                        .OrderBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (parentNode.Children is BatchObservableCollection<FolderTreeNode> batch)
                        batch.ReplaceAll(next);
                    else
                    {
                        parentNode.Children.Clear();
                        foreach (var n in next) parentNode.Children.Add(n);
                    }
                    _folderTreeIndex.OnNodeChildrenUpdated(parentNode);
                    if (_folderTreeCache != null)
                    {
                        var summary = next.Select(c => new CachedFolderChild(
                            Path.GetFileName(c.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                            c.HasExpander)).ToArray();
                        await _folderTreeCache.SaveChildrenAsync(parentPath, summary, ct);
                    }
                }
            }
            else
            {
                parentNode.SetHasRealChildrenHint(true);
                if (_folderTreeCache != null)
                {
                    var cached = await _folderTreeCache.TryGetChildrenAsync(parentPath, ct);
                    if (cached != null && !cached.Any(c => string.Equals(c.Name, createdName, StringComparison.OrdinalIgnoreCase)))
                    {
                        var updated = cached.Append(new CachedFolderChild(createdName, hasChildren))
                            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                            .ToArray();
                        await _folderTreeCache.SaveChildrenAsync(parentPath, updated, ct);
                    }
                }
            }
            return;
        }

        if (_folderTreeCache != null)
        {
            var cached = await _folderTreeCache.TryGetChildrenAsync(parentPath, ct);
            if (cached != null && !cached.Any(c => string.Equals(c.Name, createdName, StringComparison.OrdinalIgnoreCase)))
            {
                var updated = cached.Append(new CachedFolderChild(createdName, hasChildren))
                    .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                await _folderTreeCache.SaveChildrenAsync(parentPath, updated, ct);
            }
        }
    }

    private bool IsCurrentFolderRequest(string folder, int requestVersion) =>
        requestVersion == Volatile.Read(ref _folderItemsRequestVersion) &&
        !ShowAllSubfolders &&
        string.Equals(folder, CurrentFolder, StringComparison.OrdinalIgnoreCase);

    private Task PublishFolderItemsAsync(ObservableCollection<FolderViewItem> items) =>
        _dispatcher.InvokeAsync(() => FolderItems = items);

    private Task PublishFolderBreadcrumbsAsync() =>
        _dispatcher.InvokeAsync(NotifyWorkspaceLocationChanged);

    private static int CountDirectMediaFiles(string folder, CancellationToken ct)
    {
        try
        {
            var count = 0;
            foreach (var file in Directory.EnumerateFiles(folder, "*.*", SearchOption.TopDirectoryOnly))
            {
                ct.ThrowIfCancellationRequested();
                if (FileTypeConstants.IsMediaFile(file))
                    count++;
            }
            return count;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return 0;
        }
    }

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
        if (cancellationToken.IsCancellationRequested ||
            requestVersion != Volatile.Read(ref _folderThumbnailRequestVersion) ||
            !_folderCardsByCacheKey.ContainsKey(GetCardLocation(item).CacheKey))
            return Task.CompletedTask;
        return EnsureFolderCoverAsync(GetCardLocation(item), validate: true);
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
        var cards = GetCardsForLocation(BrowseLocation.ForPhysical(folderPath));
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
