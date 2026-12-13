using System.Collections.ObjectModel;
using System.IO;
using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.Catalog;

/// <summary>
/// 文件夹树增量同步与本地目录增删改移动后的节点与树缓存协调器。
/// </summary>
internal sealed class FolderTreeSyncCoordinator
{
    private readonly IFolderTreeCacheService? _folderTreeCache;
    private readonly IPhysicalFolderSearchService? _physicalFolderSearch;
    private readonly FolderTreeIndex _folderTreeIndex;
    private readonly Func<ObservableCollection<FolderTreeNode>> _getFolderTree;
    private readonly Func<string, FolderTreeNode?> _findNodeByPath;
    private readonly Func<CancellationToken, Task> _refreshFolderItemsAsync;
    private readonly Func<Task> _refreshFolderTreeAsync;

    public FolderTreeSyncCoordinator(
        IFolderTreeCacheService? folderTreeCache,
        IPhysicalFolderSearchService? physicalFolderSearch,
        FolderTreeIndex folderTreeIndex,
        Func<ObservableCollection<FolderTreeNode>> getFolderTree,
        Func<string, FolderTreeNode?> findNodeByPath,
        Func<CancellationToken, Task> refreshFolderItemsAsync,
        Func<Task> refreshFolderTreeAsync)
    {
        _folderTreeCache = folderTreeCache;
        _physicalFolderSearch = physicalFolderSearch;
        _folderTreeIndex = folderTreeIndex;
        _getFolderTree = getFolderTree;
        _findNodeByPath = findNodeByPath;
        _refreshFolderItemsAsync = refreshFolderItemsAsync;
        _refreshFolderTreeAsync = refreshFolderTreeAsync;
    }

    public async Task SyncTreeWithLiveDirectoriesAsync(string folder, IReadOnlyList<string> liveDirectories, CancellationToken ct)
    {
        try
        {
            _physicalFolderSearch?.NotifyDirectorySynced(folder, liveDirectories);
            var node = _findNodeByPath(folder);
            if (node != null)
            {
                await node.SyncWithDirectoriesAsync(liveDirectories, ct);
                return;
            }

            if (_folderTreeCache == null)
                return;

            var cached = await _folderTreeCache.TryGetChildrenAsync(folder, ct).ConfigureAwait(false);
            if (cached == null)
                return;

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
                await Parallel.ForEachAsync(
                    toProbe,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = 8,
                        CancellationToken = ct
                    },
                    (entry, token) =>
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
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Sync tree cache failed for {folder}: {ex.Message}");
        }
    }

    public async Task HandleLocalFolderDeletedAsync(string deletedFolderPath, CancellationToken ct = default)
    {
        _physicalFolderSearch?.InvalidatePath(deletedFolderPath, includeDescendants: true);
        await RemoveDeletedFolderFromTreeAndCacheAsync(deletedFolderPath, ct);
        await _refreshFolderItemsAsync(ct);
    }

    public async Task HandleLocalFolderCreatedOrCopiedAsync(string createdFolderPath, CancellationToken ct = default)
    {
        _physicalFolderSearch?.InvalidatePath(createdFolderPath, includeDescendants: true);
        await AddCreatedFolderToTreeAndCacheAsync(createdFolderPath, ct);
        await _refreshFolderItemsAsync(ct);
    }

    public async Task HandleLocalFolderMovedAsync(string sourceDir, string destinationDir, CancellationToken ct = default)
    {
        _physicalFolderSearch?.InvalidatePath(sourceDir, includeDescendants: true);
        _physicalFolderSearch?.InvalidatePath(destinationDir, includeDescendants: true);
        if (!string.IsNullOrWhiteSpace(sourceDir) && _folderTreeCache != null)
            await _folderTreeCache.InvalidateAsync(sourceDir, includeDescendants: true, ct);

        var normalizedSource = FolderContentOperations.NormalizeComparisonPath(sourceDir);
        var movedRoot = _getFolderTree().FirstOrDefault(r =>
            string.Equals(FolderContentOperations.NormalizeComparisonPath(r.Path), normalizedSource, StringComparison.OrdinalIgnoreCase));
        if (movedRoot != null)
        {
            await _refreshFolderTreeAsync();
            return;
        }

        await RemoveDeletedFolderFromTreeAndCacheAsync(sourceDir, ct);
        await AddCreatedFolderToTreeAndCacheAsync(destinationDir, ct);
        await _refreshFolderItemsAsync(ct);
    }

    private async Task RemoveDeletedFolderFromTreeAndCacheAsync(string deletedFolderPath, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(deletedFolderPath) && _folderTreeCache != null)
            await _folderTreeCache.InvalidateAsync(deletedFolderPath, includeDescendants: true, ct);

        var normalizedDeleted = FolderContentOperations.NormalizeComparisonPath(deletedFolderPath);
        var folderTree = _getFolderTree();
        var rootMatch = folderTree.FirstOrDefault(r =>
            string.Equals(FolderContentOperations.NormalizeComparisonPath(r.Path), normalizedDeleted, StringComparison.OrdinalIgnoreCase));
        if (rootMatch != null)
        {
            folderTree.Remove(rootMatch);
            return;
        }

        var parentPath = Path.GetDirectoryName(normalizedDeleted);
        if (string.IsNullOrWhiteSpace(parentPath))
            return;

        var parentNode = _findNodeByPath(parentPath);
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
                catch (Exception ex)
                {
                    AppLogger.Warn($"Enumerate directories after local delete failed: {parentPath} | {ex.Message}");
                    return new List<string>();
                }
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
        var normalizedCreated = FolderContentOperations.NormalizeComparisonPath(createdFolderPath);
        var parentPath = Path.GetDirectoryName(normalizedCreated);
        if (string.IsNullOrWhiteSpace(parentPath) || !Directory.Exists(normalizedCreated))
            return;

        var createdName = Path.GetFileName(normalizedCreated);
        var hasChildren = await Task.Run(() => FolderTreeNode.DirectoryHasSubdirectories(normalizedCreated), ct);
        var parentNode = _findNodeByPath(parentPath);
        if (parentNode != null)
        {
            if (parentNode.ChildrenLoaded)
            {
                var existing = parentNode.Children.FirstOrDefault(c =>
                    string.Equals(FolderContentOperations.NormalizeComparisonPath(c.Path), normalizedCreated, StringComparison.OrdinalIgnoreCase));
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
                        foreach (var n in next)
                            parentNode.Children.Add(n);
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
                await AppendCachedChildIfPresentAsync(parentPath, createdName, hasChildren, ct);
            }

            return;
        }

        await AppendCachedChildIfPresentAsync(parentPath, createdName, hasChildren, ct);
    }

    private async Task AppendCachedChildIfPresentAsync(string parentPath, string createdName, bool hasChildren, CancellationToken ct)
    {
        if (_folderTreeCache == null)
            return;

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
