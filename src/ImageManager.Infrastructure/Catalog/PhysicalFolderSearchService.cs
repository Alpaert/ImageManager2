using System.Collections.Concurrent;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Services;

namespace ImageManager.Infrastructure.Catalog;

/// <summary>
/// Provides deep physical folder search across all imported roots without requiring
/// parent tree nodes to be expanded first. Combines instant cache/in-memory hits with
/// single-flight background BFS directory indexing.
/// </summary>
public sealed class PhysicalFolderSearchService : IPhysicalFolderSearchService, IDisposable
{
    private readonly IFolderTreeCacheService? _folderTreeCache;
    private readonly ConcurrentDictionary<string, RootIndex> _rootIndexes = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;

    public PhysicalFolderSearchService(IFolderTreeCacheService? folderTreeCache = null)
    {
        _folderTreeCache = folderTreeCache;
    }

    public async Task<IReadOnlyList<PhysicalFolderSearchResult>> SearchAsync(
        IReadOnlyList<PhysicalFolderSearchRoot> roots,
        string keyword,
        int maxResults = SidebarSearchMatcher.DefaultMaxResults,
        Action<IReadOnlyList<PhysicalFolderSearchResult>>? onPartialResults = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        if (roots == null || roots.Count == 0 || string.IsNullOrWhiteSpace(keyword) || maxResults <= 0)
            return Array.Empty<PhysicalFolderSearchResult>();

        var normalizedRoots = PrepareRoots(roots);
        if (normalizedRoots.Count == 0)
            return Array.Empty<PhysicalFolderSearchResult>();

        var uncompleted = new List<(PreparedRoot Root, RootIndex Index)>();
        foreach (var root in normalizedRoots)
        {
            var index = _rootIndexes.GetOrAdd(root.NormalizedPath, static _ => new RootIndex());
            if (!index.IsComplete)
                uncompleted.Add((root, index));
        }

        // Fast path: all roots are already indexed in memory.
        if (uncompleted.Count == 0)
            return CollectAndRank(normalizedRoots, cacheSnapshot: null, keyword, maxResults);

        // Stage 1: emit instant results from already-discovered entries + persistent folder-tree cache.
        IReadOnlyDictionary<string, IReadOnlyList<CachedFolderChild>>? cacheSnapshot = null;
        if (_folderTreeCache != null)
        {
            try
            {
                cacheSnapshot = await _folderTreeCache.GetAllEntriesAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"读取文件夹树缓存快照失败: {ex.Message}");
            }
        }

        ct.ThrowIfCancellationRequested();
        var instantResults = CollectAndRank(normalizedRoots, cacheSnapshot, keyword, maxResults);
        onPartialResults?.Invoke(instantResults);

        // Stage 2: run or join single-flight background BFS indexing per uncompleted root.
        var pendingTasks = new List<Task>(uncompleted.Count);
        foreach (var (root, index) in uncompleted)
            pendingTasks.Add(EnsureRootIndexingTask(root.NormalizedPath, index));

        while (pendingTasks.Count > 0)
        {
            var completed = await Task.WhenAny(pendingTasks).WaitAsync(ct).ConfigureAwait(false);
            pendingTasks.Remove(completed);
            await completed.ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            if (pendingTasks.Count > 0 && onPartialResults != null)
            {
                var progressive = CollectAndRank(normalizedRoots, cacheSnapshot, keyword, maxResults);
                onPartialResults(progressive);
            }
        }

        return CollectAndRank(normalizedRoots, cacheSnapshot: null, keyword, maxResults);
    }

    public void InvalidatePath(string path, bool includeDescendants = true)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        var normalized = FolderContentOperations.NormalizeComparisonPath(path);
        foreach (var (rootKey, index) in _rootIndexes.ToArray())
        {
            if (string.Equals(rootKey, normalized, StringComparison.OrdinalIgnoreCase) ||
                IsDescendantOf(rootKey, normalized))
            {
                if (_rootIndexes.TryRemove(rootKey, out var removed))
                    removed.CancelAndReset();
                continue;
            }

            if (IsDescendantOf(normalized, rootKey))
                index.InvalidateSubtree(normalized, includeDescendants);
        }
    }

    public void NotifyDirectorySynced(string parentPath, IReadOnlyList<string> liveChildDirectories)
    {
        if (string.IsNullOrWhiteSpace(parentPath) || liveChildDirectories == null)
            return;

        var normalizedParent = FolderContentOperations.NormalizeComparisonPath(parentPath);
        foreach (var (rootKey, index) in _rootIndexes.ToArray())
        {
            if (!string.Equals(normalizedParent, rootKey, StringComparison.OrdinalIgnoreCase) &&
                !IsDescendantOf(normalizedParent, rootKey))
            {
                continue;
            }

            index.SyncDirectChildren(rootKey, normalizedParent, liveChildDirectories);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _disposeCts.Cancel();
        foreach (var index in _rootIndexes.Values)
            index.CancelAndReset();
        _rootIndexes.Clear();
        _disposeCts.Dispose();
    }

    private Task EnsureRootIndexingTask(string normalizedRoot, RootIndex index)
    {
        lock (index.SyncRoot)
        {
            if (index.IsComplete)
                return Task.CompletedTask;

            if (index.IndexingTask != null && !index.IndexingTask.IsCompleted)
                return index.IndexingTask;

            var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            index.IndexingCts = cts;
            index.IndexingTask = Task.Run(() => IndexRootCore(normalizedRoot, index, cts), cts.Token);
            return index.IndexingTask;
        }
    }

    private static void IndexRootCore(string normalizedRoot, RootIndex index, CancellationTokenSource scanCts)
    {
        var ct = scanCts.Token;
        try
        {
            var enumerableRoot = EnsureEnumerableDirectoryPath(normalizedRoot);
            if (!Directory.Exists(enumerableRoot))
                return;

            var queue = new Queue<(string DirPath, int Depth)>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { normalizedRoot };
            var discovered = new List<IndexedDirectory>(256);
            queue.Enqueue((enumerableRoot, 0));

            while (queue.Count > 0)
            {
                if (ct.IsCancellationRequested)
                    return;

                var (currentDir, depth) = queue.Dequeue();
                IEnumerable<string> children;
                try
                {
                    children = Directory.EnumerateDirectories(currentDir);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or DirectoryNotFoundException or PathTooLongException)
                {
                    AppLogger.Warn($"扫描子文件夹跳过受限或不可达目录: {currentDir} | {ex.Message}");
                    continue;
                }

                foreach (var child in children)
                {
                    if (ct.IsCancellationRequested)
                        return;

                    var normalizedChild = FolderContentOperations.NormalizeComparisonPath(child);
                    if (string.IsNullOrEmpty(normalizedChild) || !visited.Add(normalizedChild))
                        continue;

                    try
                    {
                        var attrs = File.GetAttributes(child);
                        if ((attrs & FileAttributes.ReparsePoint) != 0)
                            continue;
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or DirectoryNotFoundException)
                    {
                        AppLogger.Warn($"读取目录属性失败已跳过: {child} | {ex.Message}");
                        continue;
                    }

                    var name = Path.GetFileName(normalizedChild);
                    if (string.IsNullOrEmpty(name))
                        continue;

                    var nextDepth = depth + 1;
                    discovered.Add(new IndexedDirectory(normalizedChild, name, nextDepth));
                    queue.Enqueue((child, nextDepth));

                    if (discovered.Count >= 128)
                    {
                        index.MergeDiscovered(discovered);
                        discovered.Clear();
                    }
                }
            }

            if (discovered.Count > 0)
                index.MergeDiscovered(discovered);

            if (!ct.IsCancellationRequested)
                index.MarkCompleteIfCurrent(scanCts);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"后台扫描文件夹索引异常: {normalizedRoot} | {ex.Message}");
        }
        finally
        {
            index.ReleaseScanCts(scanCts);
            scanCts.Dispose();
        }
    }

    private IReadOnlyList<PhysicalFolderSearchResult> CollectAndRank(
        IReadOnlyList<PreparedRoot> roots,
        IReadOnlyDictionary<string, IReadOnlyList<CachedFolderChild>>? cacheSnapshot,
        string keyword,
        int maxResults)
    {
        var candidates = new List<PhysicalFolderSearchResult>();
        foreach (var root in roots)
        {
            candidates.Add(new PhysicalFolderSearchResult(
                root.OriginalPath,
                root.DisplayName,
                root.Alias,
                Depth: 0,
                RelativeSearchPath: root.DisplayName));

            if (_rootIndexes.TryGetValue(root.NormalizedPath, out var index))
            {
                foreach (var entry in index.SnapshotEntries())
                {
                    var relPath = BuildRelativeSearchPath(root.NormalizedPath, root.DisplayName, entry.NormalizedPath);
                    candidates.Add(new PhysicalFolderSearchResult(
                        entry.NormalizedPath,
                        entry.Name,
                        Alias: null,
                        entry.Depth,
                        RelativeSearchPath: relPath));
                }
            }

            if (cacheSnapshot != null && cacheSnapshot.Count > 0)
                AppendCachedDescendants(root, cacheSnapshot, candidates);
        }

        return SidebarSearchMatcher.RankPhysicalFolders(candidates, keyword, maxResults);
    }

    private static void AppendCachedDescendants(
        PreparedRoot root,
        IReadOnlyDictionary<string, IReadOnlyList<CachedFolderChild>> cacheSnapshot,
        List<PhysicalFolderSearchResult> target)
    {
        var queue = new Queue<(string ParentKey, int Depth)>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root.NormalizedPath };
        queue.Enqueue((root.NormalizedPath, 0));

        while (queue.Count > 0)
        {
            var (parentKey, depth) = queue.Dequeue();
            if (!cacheSnapshot.TryGetValue(parentKey, out var children) || children.Count == 0)
                continue;

            var parentPath = EnsureEnumerableDirectoryPath(parentKey);
            foreach (var child in children)
            {
                if (string.IsNullOrWhiteSpace(child.Name))
                    continue;

                var childPath = FolderContentOperations.NormalizeComparisonPath(Path.Combine(parentPath, child.Name));
                if (!visited.Add(childPath))
                    continue;

                var nextDepth = depth + 1;
                var relPath = BuildRelativeSearchPath(root.NormalizedPath, root.DisplayName, childPath);
                target.Add(new PhysicalFolderSearchResult(
                    childPath,
                    child.Name,
                    Alias: null,
                    nextDepth,
                    RelativeSearchPath: relPath));

                if (child.HasChildren)
                    queue.Enqueue((childPath, nextDepth));
            }
        }
    }

    private static List<PreparedRoot> PrepareRoots(IReadOnlyList<PhysicalFolderSearchRoot> roots)
    {
        var list = new List<PreparedRoot>(roots.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root.RootPath))
                continue;

            var normalized = FolderContentOperations.NormalizeComparisonPath(root.RootPath);
            if (string.IsNullOrEmpty(normalized) || !seen.Add(normalized))
                continue;

            var display = !string.IsNullOrWhiteSpace(root.DisplayName)
                ? root.DisplayName
                : Path.GetFileName(normalized);
            if (string.IsNullOrWhiteSpace(display))
                display = root.RootPath;

            list.Add(new PreparedRoot(root.RootPath, normalized, display, root.Alias));
        }

        return list;
    }

    private static string BuildRelativeSearchPath(string normalizedRoot, string rootDisplayName, string normalizedChild)
    {
        if (normalizedChild.Length <= normalizedRoot.Length)
            return rootDisplayName;

        var suffix = normalizedChild[normalizedRoot.Length..].TrimStart('\\', '/');
        return string.IsNullOrEmpty(suffix) ? rootDisplayName : $"{rootDisplayName}\\{suffix}";
    }

    private static string EnsureEnumerableDirectoryPath(string normalizedPath) =>
        normalizedPath.Length == 2 && normalizedPath[1] == ':'
            ? normalizedPath + "\\"
            : normalizedPath;

    private static bool IsDescendantOf(string candidateNormalized, string ancestorNormalized)
    {
        if (candidateNormalized.Length <= ancestorNormalized.Length)
            return false;

        return candidateNormalized.StartsWith(ancestorNormalized, StringComparison.OrdinalIgnoreCase) &&
               candidateNormalized[ancestorNormalized.Length] == '\\';
    }

    private readonly record struct PreparedRoot(string OriginalPath, string NormalizedPath, string DisplayName, string? Alias);
    private readonly record struct IndexedDirectory(string NormalizedPath, string Name, int Depth);

    private sealed class RootIndex
    {
        public object SyncRoot { get; } = new();
        private readonly Dictionary<string, IndexedDirectory> _entries = new(StringComparer.OrdinalIgnoreCase);
        public bool IsComplete { get; private set; }
        public Task? IndexingTask { get; set; }
        public CancellationTokenSource? IndexingCts { get; set; }

        public void MergeDiscovered(List<IndexedDirectory> batch)
        {
            lock (SyncRoot)
            {
                foreach (var item in batch)
                    _entries[item.NormalizedPath] = item;
            }
        }

        public IndexedDirectory[] SnapshotEntries()
        {
            lock (SyncRoot)
                return _entries.Values.ToArray();
        }

        public void MarkCompleteIfCurrent(CancellationTokenSource scanCts)
        {
            lock (SyncRoot)
            {
                if (ReferenceEquals(IndexingCts, scanCts))
                    IsComplete = true;
            }
        }

        public void ReleaseScanCts(CancellationTokenSource scanCts)
        {
            lock (SyncRoot)
            {
                if (ReferenceEquals(IndexingCts, scanCts))
                    IndexingCts = null;
            }
        }

        public void CancelAndReset()
        {
            CancellationTokenSource? cts;
            lock (SyncRoot)
            {
                cts = IndexingCts;
                IndexingCts = null;
                IndexingTask = null;
                IsComplete = false;
                _entries.Clear();
            }

            try { cts?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void InvalidateSubtree(string normalizedPath, bool includeDescendants)
        {
            CancellationTokenSource? cts;
            lock (SyncRoot)
            {
                cts = IndexingCts;
                IndexingCts = null;
                IndexingTask = null;
                IsComplete = false;

                var toRemove = new List<string>();
                foreach (var key in _entries.Keys)
                {
                    if (string.Equals(key, normalizedPath, StringComparison.OrdinalIgnoreCase) ||
                        (includeDescendants && IsDescendantOf(key, normalizedPath)))
                    {
                        toRemove.Add(key);
                    }
                }

                foreach (var key in toRemove)
                    _entries.Remove(key);
            }

            try { cts?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void SyncDirectChildren(string normalizedRoot, string normalizedParent, IReadOnlyList<string> liveChildren)
        {
            var liveSet = new HashSet<string>(
                liveChildren
                    .Where(static d => !string.IsNullOrWhiteSpace(d))
                    .Select(FolderContentOperations.NormalizeComparisonPath),
                StringComparer.OrdinalIgnoreCase);

            var parentDepth = string.Equals(normalizedParent, normalizedRoot, StringComparison.OrdinalIgnoreCase)
                ? 0
                : ComputeRelativeDepth(normalizedRoot, normalizedParent);
            var childDepth = parentDepth + 1;

            CancellationTokenSource? ctsToCancel = null;
            lock (SyncRoot)
            {
                var toRemove = new List<string>();
                foreach (var (key, entry) in _entries)
                {
                    if (entry.Depth == childDepth &&
                        IsDescendantOf(key, normalizedParent) &&
                        !liveSet.Contains(key))
                    {
                        toRemove.Add(key);
                    }
                }

                if (toRemove.Count > 0)
                {
                    var removedPrefixSet = new HashSet<string>(toRemove, StringComparer.OrdinalIgnoreCase);
                    var descendants = _entries.Keys
                        .Where(k => removedPrefixSet.Any(p => IsDescendantOf(k, p)))
                        .ToList();
                    foreach (var key in toRemove) _entries.Remove(key);
                    foreach (var key in descendants) _entries.Remove(key);
                }

                var addedAny = false;
                foreach (var childPath in liveSet)
                {
                    if (_entries.ContainsKey(childPath))
                        continue;

                    var name = Path.GetFileName(childPath);
                    if (string.IsNullOrEmpty(name))
                        continue;

                    _entries[childPath] = new IndexedDirectory(childPath, name, childDepth);
                    addedAny = true;
                }

                if (addedAny)
                {
                    // A newly created directory may contain nested subdirectories not yet indexed.
                    ctsToCancel = IndexingCts;
                    IndexingCts = null;
                    IndexingTask = null;
                    IsComplete = false;
                }
            }

            try { ctsToCancel?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private static int ComputeRelativeDepth(string normalizedRoot, string normalizedPath)
        {
            if (normalizedPath.Length <= normalizedRoot.Length)
                return 0;

            var rel = normalizedPath[normalizedRoot.Length..].Trim('\\', '/');
            if (string.IsNullOrEmpty(rel))
                return 0;

            return rel.Split('\\', StringSplitOptions.RemoveEmptyEntries).Length;
        }
    }
}
