using System.Collections.ObjectModel;
using System.Collections.Specialized;
using ImageManager.App.ViewModels;
using ImageManager.Core.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class FolderTreeVirtualizationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("im2-tree-virt-tests-").FullName;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void BatchObservableCollection_RangeOperationsRaiseSingleNotification()
    {
        var collection = new BatchObservableCollection<string>(["A", "D"]);
        var events = new List<NotifyCollectionChangedAction>();
        collection.CollectionChanged += (_, e) => events.Add(e.Action);

        collection.InsertRange(1, ["B", "C"]);
        Assert.Equal(["A", "B", "C", "D"], collection);
        Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Add, events[0]);

        events.Clear();
        collection.RemoveRange(1, 2);
        Assert.Equal(["A", "D"], collection);
        Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Remove, events[0]);

        events.Clear();
        collection.ReplaceAll(["X", "Y", "Z"]);
        Assert.Equal(["X", "Y", "Z"], collection);
        Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Reset, events[0]);
    }

    [Fact]
    public void FlattenedTreeSource_CollapsePreservesChildExpansionAndSkipsPlaceholders()
    {
        var roots = new ObservableCollection<TestTreeNode>();
        var flattened = new FlattenedTreeSource<TestTreeNode>(
            n => n.Children,
            n => n.IsExpanded,
            n => n.Depth,
            (n, d) => n.Depth = d,
            n => n.IsPlaceholder);
        flattened.SetRoots(roots);

        var placeholder = new TestTreeNode("...", isPlaceholder: true);
        var root = new TestTreeNode("Root");
        var child = new TestTreeNode("Child");
        var grand = new TestTreeNode("Grand");
        child.Children.Add(grand);
        child.IsExpanded = true;
        root.Children.Add(placeholder);
        root.Children.Add(child);
        roots.Add(root);

        Assert.Equal([root], flattened.VisibleNodes);
        Assert.Equal(0, root.Depth);

        root.IsExpanded = true;
        Assert.Equal([root, child, grand], flattened.VisibleNodes);
        Assert.Equal(1, child.Depth);
        Assert.Equal(2, grand.Depth);

        root.IsExpanded = false;
        Assert.Equal([root], flattened.VisibleNodes);
        Assert.True(child.IsExpanded);

        root.IsExpanded = true;
        Assert.Equal([root, child, grand], flattened.VisibleNodes);
    }

    private sealed class TestTreeNode(string name, bool isPlaceholder = false) : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
    {
        private bool _isExpanded;
        private int _depth;
        public string Name { get; } = name;
        public bool IsPlaceholder { get; } = isPlaceholder;
        public ObservableCollection<TestTreeNode> Children { get; } = new BatchObservableCollection<TestTreeNode>();
        public bool IsExpanded { get => _isExpanded; set => SetProperty(ref _isExpanded, value); }
        public int Depth { get => _depth; set => SetProperty(ref _depth, value); }
    }

    [Fact]
    public async Task FolderTreeNode_ColdExpandSavesCache_WarmExpandUsesCacheWithoutGrandchildProbe()
    {
        var parentDir = Directory.CreateDirectory(Path.Combine(_root, "Parent")).FullName;
        var childWithGrand = Directory.CreateDirectory(Path.Combine(parentDir, "Alpha")).FullName;
        var grandDir = Directory.CreateDirectory(Path.Combine(childWithGrand, "Sub")).FullName;
        Directory.CreateDirectory(Path.Combine(parentDir, "Beta"));

        var cache = new InMemoryFolderTreeCache();
        var coldNode = new FolderTreeNode { Path = parentDir, DisplayName = "Parent", TreeCache = cache };
        coldNode.IsExpanded = true;
        await coldNode.LoadTask!;

        Assert.True(coldNode.ChildrenLoaded);
        Assert.Equal(2, coldNode.Children.Count);
        Assert.True(coldNode.Children[0].HasExpander);
        Assert.False(coldNode.Children[1].HasExpander);
        Assert.Equal(1, cache.SaveCalls);

        // Delete grandchild on disk; a warm expand must trust the cached summary until synced.
        Directory.Delete(grandDir, recursive: true);

        var warmNode = new FolderTreeNode { Path = parentDir, DisplayName = "Parent", TreeCache = cache };
        warmNode.IsExpanded = true;
        await warmNode.LoadTask!;

        Assert.Equal(2, warmNode.Children.Count);
        Assert.True(warmNode.Children[0].HasExpander);
        Assert.Equal(1, cache.SaveCalls);
    }

    [Fact]
    public async Task FolderTreeNode_SyncWithDirectoriesAsync_IsNoOpWhenUnchanged_AndPreservesExistingChildrenOnDiff()
    {
        var parentDir = Directory.CreateDirectory(Path.Combine(_root, "SyncParent")).FullName;
        var alpha = Directory.CreateDirectory(Path.Combine(parentDir, "Alpha")).FullName;
        var beta = Directory.CreateDirectory(Path.Combine(parentDir, "Beta")).FullName;
        Directory.CreateDirectory(Path.Combine(alpha, "Nested"));

        var cache = new InMemoryFolderTreeCache();
        var node = new FolderTreeNode { Path = parentDir, DisplayName = "SyncParent", TreeCache = cache };
        node.IsExpanded = true;
        await node.LoadTask!;
        var originalAlpha = node.Children[0];
        originalAlpha.IsExpanded = true;
        await originalAlpha.LoadTask!;
        var savesBefore = cache.SaveCalls;

        // Identical directories: zero cache writes and same child instance.
        var changedSame = await node.SyncWithDirectoriesAsync([alpha, beta]);
        Assert.False(changedSame);
        Assert.Equal(savesBefore, cache.SaveCalls);
        Assert.Same(originalAlpha, node.Children[0]);

        // External delete Beta and create Gamma (with its own child): preserves Alpha + its expansion.
        Directory.Delete(beta, recursive: true);
        var gamma = Directory.CreateDirectory(Path.Combine(parentDir, "Gamma")).FullName;
        Directory.CreateDirectory(Path.Combine(gamma, "GammaChild"));

        var changedDiff = await node.SyncWithDirectoriesAsync([alpha, gamma]);
        Assert.True(changedDiff);
        Assert.Equal(savesBefore + 1, cache.SaveCalls);
        Assert.Equal(["Alpha", "Gamma"], node.Children.Select(c => c.DisplayName).ToArray());
        Assert.Same(originalAlpha, node.Children[0]);
        Assert.True(originalAlpha.IsExpanded);
        Assert.True(node.Children[1].HasExpander);
    }

    [Fact]
    public async Task FlattenedTreeSource_WarmCacheSyncExpand_KeepsChildTrackingForThreeLevels()
    {
        var rootDir = Directory.CreateDirectory(Path.Combine(_root, "WarmRoot")).FullName;
        var level1Dir = Directory.CreateDirectory(Path.Combine(rootDir, "Level1")).FullName;
        var level2Dir = Directory.CreateDirectory(Path.Combine(level1Dir, "Level2")).FullName;
        Directory.CreateDirectory(Path.Combine(level2Dir, "Level3"));

        var cache = new InMemoryFolderTreeCache();

        // Populate cache via cold expansion
        var coldRoot = new FolderTreeNode { Path = rootDir, DisplayName = "WarmRoot", TreeCache = cache };
        await coldRoot.EnsureExpanderVisibleAsync();
        coldRoot.IsExpanded = true;
        await coldRoot.LoadTask!;
        var coldLevel1 = Assert.Single(coldRoot.Children);
        coldLevel1.IsExpanded = true;
        await coldLevel1.LoadTask!;
        var coldLevel2 = Assert.Single(coldLevel1.Children);
        coldLevel2.IsExpanded = true;
        await coldLevel2.LoadTask!;

        // Warm expand with FlattenedTreeSource (cache hits complete synchronously)
        var warmRoot = new FolderTreeNode { Path = rootDir, DisplayName = "WarmRoot", TreeCache = cache };
        await warmRoot.EnsureExpanderVisibleAsync();
        var roots = new ObservableCollection<FolderTreeNode> { warmRoot };
        var flattened = new FlattenedTreeSource<FolderTreeNode>(
            n => n.Children,
            n => n.IsExpanded,
            n => n.Depth,
            (n, d) => n.Depth = d,
            FolderTreeNode.IsPlaceholderNode);
        flattened.SetRoots(roots);

        warmRoot.IsExpanded = true;
        await warmRoot.LoadTask!;
        var warmLevel1 = Assert.Single(warmRoot.Children);
        Assert.Equal([warmRoot, warmLevel1], flattened.VisibleNodes);
        Assert.Equal(1, warmLevel1.Depth);

        warmLevel1.IsExpanded = true;
        await warmLevel1.LoadTask!;
        var warmLevel2 = Assert.Single(warmLevel1.Children);
        Assert.Equal([warmRoot, warmLevel1, warmLevel2], flattened.VisibleNodes);
        Assert.Equal(2, warmLevel2.Depth);

        warmLevel2.IsExpanded = true;
        await warmLevel2.LoadTask!;
        var warmLevel3 = Assert.Single(warmLevel2.Children);
        Assert.Equal([warmRoot, warmLevel1, warmLevel2, warmLevel3], flattened.VisibleNodes);
        Assert.Equal(3, warmLevel3.Depth);
    }

    [Fact]
    public async Task FlattenedTreeSource_SyncWithDirectoriesAsync_PreservesTrackingAfterDiff()
    {
        var parentDir = Directory.CreateDirectory(Path.Combine(_root, "FlattenedSyncParent")).FullName;
        var alpha = Directory.CreateDirectory(Path.Combine(parentDir, "Alpha")).FullName;
        var beta = Directory.CreateDirectory(Path.Combine(parentDir, "Beta")).FullName;
        Directory.CreateDirectory(Path.Combine(alpha, "AlphaNested"));

        var cache = new InMemoryFolderTreeCache();
        var parentNode = new FolderTreeNode { Path = parentDir, DisplayName = "FlattenedSyncParent", TreeCache = cache };
        await parentNode.EnsureExpanderVisibleAsync();

        var roots = new ObservableCollection<FolderTreeNode> { parentNode };
        var flattened = new FlattenedTreeSource<FolderTreeNode>(
            n => n.Children,
            n => n.IsExpanded,
            n => n.Depth,
            (n, d) => n.Depth = d,
            FolderTreeNode.IsPlaceholderNode);
        flattened.SetRoots(roots);

        parentNode.IsExpanded = true;
        await parentNode.LoadTask!;
        var alphaNode = parentNode.Children[0];
        alphaNode.IsExpanded = true;
        await alphaNode.LoadTask!;
        Assert.Equal(4, flattened.VisibleNodes.Count); // Parent, Alpha, AlphaNested, Beta

        Directory.Delete(beta, recursive: true);
        var gamma = Directory.CreateDirectory(Path.Combine(parentDir, "Gamma")).FullName;
        Directory.CreateDirectory(Path.Combine(gamma, "GammaChild"));

        Assert.True(await parentNode.SyncWithDirectoriesAsync([alpha, gamma]));

        var gammaNode = parentNode.Children[1];
        gammaNode.IsExpanded = true;
        await gammaNode.LoadTask!;
        var gammaChild = Assert.Single(gammaNode.Children);
        Assert.Contains(gammaChild, flattened.VisibleNodes);

        // Alpha must also still respond to collapse/expand after parent SyncWithDirectoriesAsync
        alphaNode.IsExpanded = false;
        Assert.DoesNotContain(alphaNode.Children[0], flattened.VisibleNodes);
        alphaNode.IsExpanded = true;
        Assert.Contains(alphaNode.Children[0], flattened.VisibleNodes);
    }

    private sealed class InMemoryFolderTreeCache : IFolderTreeCacheService
    {
        private readonly Dictionary<string, IReadOnlyList<CachedFolderChild>> _map = new(StringComparer.OrdinalIgnoreCase);
        public int SaveCalls { get; private set; }

        public Task<IReadOnlyList<CachedFolderChild>?> TryGetChildrenAsync(string parentPath, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(_map.TryGetValue(parentPath, out var value) ? value : null);
        }

        public Task SaveChildrenAsync(string parentPath, IReadOnlyList<CachedFolderChild> children, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            SaveCalls++;
            _map[parentPath] = children.ToArray();
            return Task.CompletedTask;
        }

        public Task InvalidateAsync(string path, bool includeDescendants = false, CancellationToken ct = default)
        {
            _map.Remove(path);
            return Task.CompletedTask;
        }

        public Task FlushAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
