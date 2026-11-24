using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using ImageManager.Common.Helpers;
using ImageManager.Core.Services;

namespace ImageManager.App.ViewModels;

public partial class FolderTreeNode : ObservableObject
{
    public long? VirtualFolderId { get; init; }
    private static readonly FolderTreeNode Placeholder = new() { DisplayName = "..." };

    public string Path { get; set; } = string.Empty;
    [ObservableProperty] private string _displayName = string.Empty;
    [ObservableProperty] private string? _alias;
    public long DbId { get; init; }

    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isSearchHighlight;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasExpander))]
    private ObservableCollection<FolderTreeNode> _children = new BatchObservableCollection<FolderTreeNode>();
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IndentMargin))]
    private int _depth;

    public Thickness IndentMargin => new(Depth * 16, 0, 0, 0);
    public string HighlightColor => IsSearchHighlight ? "#AA98FB98" : "Transparent";
    public bool HasExpander =>
        (!_childrenLoaded && _hasRealChildren) || Children.Any(c => !IsPlaceholderNode(c));

    partial void OnIsSearchHighlightChanged(bool value) => OnPropertyChanged(nameof(HighlightColor));

    private bool _childrenLoaded;
    private bool _hasRealChildren;
    private bool _hasRealChildrenChecked;
    private CancellationTokenSource? _loadCts;

    public bool ChildrenLoaded => _childrenLoaded;
    public Task? LoadTask { get; private set; }

    internal static bool IsPlaceholderNode(FolderTreeNode node) => ReferenceEquals(node, Placeholder);
    internal IFolderTreeCacheService? TreeCache { get; set; }
    internal Action<FolderTreeNode>? ChildrenUpdated { get; set; }

    public FolderTreeNode()
    {
        // Defer — caller should call EnsureExpanderVisibleAsync after setting Path
        _children.CollectionChanged += OnChildrenCollectionChanged;
    }

    internal static bool DirectoryHasSubdirectories(string path)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(path) &&
                   Directory.Exists(path) &&
                   Directory.EnumerateDirectories(path).Any();
        }
        catch
        {
            return false;
        }
    }

    internal void SetHasRealChildrenHint(bool hasChildren)
    {
        _hasRealChildren = hasChildren;
        _hasRealChildrenChecked = true;
        OnPropertyChanged(nameof(HasExpander));
    }

    /// <summary>
    /// Checks if this folder has subdirectories (offloaded to background thread on first call).
    /// Safe to call from UI thread.
    /// </summary>
    public async Task EnsureExpanderVisibleAsync()
    {
        if (_childrenLoaded) return;
        if (!_hasRealChildrenChecked)
        {
            var dir = Path;
            var hasChildren = await Task.Run(() => DirectoryHasSubdirectories(dir));
            _hasRealChildren = hasChildren;
            _hasRealChildrenChecked = true;
            OnPropertyChanged(nameof(HasExpander));
        }
        if (_hasRealChildren && Children.Count == 0)
            Children.Add(Placeholder);
    }

    partial void OnChildrenChanged(ObservableCollection<FolderTreeNode>? oldValue, ObservableCollection<FolderTreeNode> newValue)
    {
        if (oldValue != null)
            oldValue.CollectionChanged -= OnChildrenCollectionChanged;
        if (newValue != null)
            newValue.CollectionChanged += OnChildrenCollectionChanged;
        OnPropertyChanged(nameof(HasExpander));
    }

    private void OnChildrenCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        OnPropertyChanged(nameof(HasExpander));

    partial void OnIsExpandedChanged(bool value)
    {
        if (value)
        {
            if (!_childrenLoaded)
            {
                CancelActiveLoad();
                var cts = new CancellationTokenSource();
                _loadCts = cts;
                LoadTask = LoadChildrenAsync(cts);
            }
        }
        else if (!_childrenLoaded)
        {
            CancelActiveLoad();
        }
    }

    private void CancelActiveLoad()
    {
        var active = Interlocked.Exchange(ref _loadCts, null);
        if (active == null) return;
        try { active.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task LoadChildrenAsync(CancellationTokenSource cts)
    {
        var ct = cts.Token;
        var dir = Path;
        var treeCache = TreeCache;
        var childrenUpdated = ChildrenUpdated;

        try
        {
            if (ct.IsCancellationRequested)
                return;

            List<FolderTreeNode> buffer;
            IReadOnlyList<CachedFolderChild>? cached = null;
            if (treeCache != null && !string.IsNullOrWhiteSpace(dir))
            {
                try
                {
                    cached = await treeCache.TryGetChildrenAsync(dir, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    AppLogger.Warn($"读取目录树缓存失败: {dir} | {ex.Message}");
                }
            }

            ct.ThrowIfCancellationRequested();

            if (cached != null)
            {
                buffer = cached
                    .Where(entry => !string.IsNullOrWhiteSpace(entry.Name))
                    .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(entry =>
                    {
                        var subPath = System.IO.Path.Combine(dir, entry.Name);
                        var node = CreateChildNode(subPath, entry.Name, treeCache, childrenUpdated);
                        node.SetHasRealChildrenHint(entry.HasChildren);
                        return node;
                    })
                    .ToList();
            }
            else
            {
                var subDirs = await Task.Run(() =>
                {
                    if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                        return Array.Empty<string>();
                    try
                    {
                        return Directory.EnumerateDirectories(dir)
                            .OrderBy(GetDirectoryName, StringComparer.OrdinalIgnoreCase)
                            .ToArray();
                    }
                    catch
                    {
                        return Array.Empty<string>();
                    }
                }, ct);

                ct.ThrowIfCancellationRequested();

                var results = new (FolderTreeNode Node, CachedFolderChild Summary)[subDirs.Length];
                if (subDirs.Length > 0)
                {
                    await Parallel.ForEachAsync(
                        Enumerable.Range(0, subDirs.Length),
                        new ParallelOptions
                        {
                            MaxDegreeOfParallelism = 8,
                            CancellationToken = ct
                        },
                        (index, token) =>
                        {
                            token.ThrowIfCancellationRequested();
                            var subPath = subDirs[index];
                            var name = GetDirectoryName(subPath);
                            var hasChildren = DirectoryHasSubdirectories(subPath);
                            var node = CreateChildNode(subPath, name, treeCache, childrenUpdated);
                            node.SetHasRealChildrenHint(hasChildren);
                            results[index] = (node, new CachedFolderChild(name, hasChildren));
                            return ValueTask.CompletedTask;
                        });
                }

                ct.ThrowIfCancellationRequested();

                buffer = new List<FolderTreeNode>(results.Length);
                var cacheEntries = new CachedFolderChild[results.Length];
                for (var i = 0; i < results.Length; i++)
                {
                    buffer.Add(results[i].Node);
                    cacheEntries[i] = results[i].Summary;
                }

                if (treeCache != null && !string.IsNullOrWhiteSpace(dir))
                {
                    try
                    {
                        await treeCache.SaveChildrenAsync(dir, cacheEntries, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn($"保存目录树缓存失败: {dir} | {ex.Message}");
                    }
                }
            }

            ct.ThrowIfCancellationRequested();

            await RunOnUiThreadAsync(() =>
            {
                if (ct.IsCancellationRequested || !ReferenceEquals(_loadCts, cts))
                    return;

                _childrenLoaded = true;
                ReplaceChildren(buffer);
                OnPropertyChanged(nameof(HasExpander));
                ChildrenUpdated?.Invoke(this);
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Collapsing an in-flight node keeps _childrenLoaded false so a later expand retries.
        }
        finally
        {
            if (Interlocked.CompareExchange(ref _loadCts, null, cts) == cts || LoadTask != null)
            {
                if (_loadCts == null)
                    LoadTask = Task.CompletedTask;
            }
            cts.Dispose();
        }
    }

    public async Task<bool> SyncWithDirectoriesAsync(IReadOnlyList<string> liveDirectories, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var dir = Path;
        var treeCache = TreeCache;
        var childrenUpdated = ChildrenUpdated;

        var normalizedLive = liveDirectories
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => (Path: TrimTrailingSeparators(d), Name: GetDirectoryName(d)))
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Name))
            .DistinctBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase)
            .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (!_childrenLoaded)
        {
            if (treeCache == null || string.IsNullOrWhiteSpace(dir))
                return false;

            var cached = await treeCache.TryGetChildrenAsync(dir, ct);
            if (cached == null)
                return false;

            var liveNames = normalizedLive.Select(entry => entry.Name).ToArray();
            if (cached.Count == liveNames.Length &&
                cached.Select(c => c.Name).SequenceEqual(liveNames, StringComparer.OrdinalIgnoreCase))
                return false;

            var cachedLookup = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in cached)
                cachedLookup[entry.Name] = entry.HasChildren;

            var updated = new CachedFolderChild[normalizedLive.Length];
            var toProbe = new List<(int Index, string Path, string Name)>();
            for (var i = 0; i < normalizedLive.Length; i++)
            {
                var item = normalizedLive[i];
                if (cachedLookup.TryGetValue(item.Name, out var hasChildren))
                    updated[i] = new CachedFolderChild(item.Name, hasChildren);
                else
                    toProbe.Add((i, item.Path, item.Name));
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
                        updated[entry.Index] = new CachedFolderChild(entry.Name, DirectoryHasSubdirectories(entry.Path));
                        return ValueTask.CompletedTask;
                    });
            }

            ct.ThrowIfCancellationRequested();
            await treeCache.SaveChildrenAsync(dir, updated, ct);
            await RunOnUiThreadAsync(() =>
            {
                if (!ct.IsCancellationRequested && !_childrenLoaded)
                    SetHasRealChildrenHint(normalizedLive.Length > 0);
            });
            return true;
        }

        List<FolderTreeNode>? existingChildren = null;
        await RunOnUiThreadAsync(() =>
        {
            existingChildren = Children.Where(c => !IsPlaceholderNode(c)).ToList();
        });
        existingChildren ??= [];

        if (existingChildren.Count == normalizedLive.Length &&
            existingChildren.Select(c => GetDirectoryName(c.Path))
                .SequenceEqual(normalizedLive.Select(entry => entry.Name), StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        var existingByPath = new Dictionary<string, FolderTreeNode>(StringComparer.OrdinalIgnoreCase);
        var existingByName = new Dictionary<string, FolderTreeNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in existingChildren)
        {
            if (!string.IsNullOrWhiteSpace(child.Path))
                existingByPath[TrimTrailingSeparators(child.Path)] = child;
            var childName = GetDirectoryName(child.Path);
            if (!string.IsNullOrWhiteSpace(childName))
                existingByName[childName] = child;
        }

        var nextNodes = new FolderTreeNode[normalizedLive.Length];
        var cacheEntries = new CachedFolderChild[normalizedLive.Length];
        var newEntries = new List<(int Index, string Path, string Name)>();
        for (var i = 0; i < normalizedLive.Length; i++)
        {
            var entry = normalizedLive[i];
            if (existingByPath.TryGetValue(entry.Path, out var existing) ||
                existingByName.TryGetValue(entry.Name, out existing))
            {
                existing.TreeCache ??= treeCache;
                existing.ChildrenUpdated ??= childrenUpdated;
                nextNodes[i] = existing;
                cacheEntries[i] = new CachedFolderChild(entry.Name, existing.HasExpander);
            }
            else
            {
                newEntries.Add((i, entry.Path, entry.Name));
            }
        }

        if (newEntries.Count > 0)
        {
            await Parallel.ForEachAsync(
                newEntries,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = 8,
                    CancellationToken = ct
                },
                (entry, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    var hasChildren = DirectoryHasSubdirectories(entry.Path);
                    var node = CreateChildNode(entry.Path, entry.Name, treeCache, childrenUpdated);
                    node.SetHasRealChildrenHint(hasChildren);
                    nextNodes[entry.Index] = node;
                    cacheEntries[entry.Index] = new CachedFolderChild(entry.Name, hasChildren);
                    return ValueTask.CompletedTask;
                });
        }

        ct.ThrowIfCancellationRequested();

        if (treeCache != null && !string.IsNullOrWhiteSpace(dir))
        {
            try
            {
                await treeCache.SaveChildrenAsync(dir, cacheEntries, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"同步目录树缓存失败: {dir} | {ex.Message}");
            }
        }

        await RunOnUiThreadAsync(() =>
        {
            if (ct.IsCancellationRequested || !_childrenLoaded)
                return;

            ReplaceChildren(nextNodes);
            OnPropertyChanged(nameof(HasExpander));
            ChildrenUpdated?.Invoke(this);
        });

        return true;
    }

    private static FolderTreeNode CreateChildNode(
        string path,
        string displayName,
        IFolderTreeCacheService? treeCache,
        Action<FolderTreeNode>? childrenUpdated) =>
        new()
        {
            Path = path,
            DisplayName = displayName,
            TreeCache = treeCache,
            ChildrenUpdated = childrenUpdated
        };

    private static string TrimTrailingSeparators(string path)
    {
        var trimmed = path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 0) return path;
        return trimmed.Length == 2 && trimmed[1] == System.IO.Path.VolumeSeparatorChar
            ? trimmed + System.IO.Path.DirectorySeparatorChar
            : trimmed;
    }

    private static string GetDirectoryName(string path)
    {
        var trimmed = TrimTrailingSeparators(path);
        var name = System.IO.Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? trimmed : name;
    }

    private void ReplaceChildren(IEnumerable<FolderTreeNode> nodes)
    {
        if (Children is BatchObservableCollection<FolderTreeNode> batch)
        {
            batch.ReplaceAll(nodes);
        }
        else
        {
            Children.Clear();
            foreach (var node in nodes)
                Children.Add(node);
        }
    }

    private static Task RunOnUiThreadAsync(Action action)
    {
        if (Avalonia.Application.Current == null || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }
}
