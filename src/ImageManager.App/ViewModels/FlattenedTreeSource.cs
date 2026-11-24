using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace ImageManager.App.ViewModels;

/// <summary>
/// Projects a hierarchical observable node collection into a flat list of currently visible rows
/// for use with a ListBox + VirtualizingStackPanel, keeping exact uniform row heights.
/// </summary>
public sealed class FlattenedTreeSource<TNode> where TNode : class, INotifyPropertyChanged
{
    private readonly Func<TNode, ObservableCollection<TNode>> _getChildren;
    private readonly Func<TNode, bool> _getIsExpanded;
    private readonly Func<TNode, int> _getDepth;
    private readonly Action<TNode, int> _setDepth;
    private readonly Func<TNode, bool> _isPlaceholder;
    private readonly Action<TNode>? _onNodeExpanded;

    private ObservableCollection<TNode>? _roots;
    private readonly HashSet<TNode> _trackedNodes = new();
    private readonly Dictionary<ObservableCollection<TNode>, TNode> _childrenOwners = new();

    public BatchObservableCollection<TNode> VisibleNodes { get; } = new();

    public FlattenedTreeSource(
        Func<TNode, ObservableCollection<TNode>> getChildren,
        Func<TNode, bool> getIsExpanded,
        Func<TNode, int> getDepth,
        Action<TNode, int> setDepth,
        Func<TNode, bool> isPlaceholder,
        Action<TNode>? onNodeExpanded = null)
    {
        _getChildren = getChildren;
        _getIsExpanded = getIsExpanded;
        _getDepth = getDepth;
        _setDepth = setDepth;
        _isPlaceholder = isPlaceholder;
        _onNodeExpanded = onNodeExpanded;
    }

    public void SetRoots(ObservableCollection<TNode> roots)
    {
        if (ReferenceEquals(_roots, roots))
            return;

        if (_roots != null)
            _roots.CollectionChanged -= OnRootsCollectionChanged;

        UntrackAll();
        _roots = roots;
        _roots.CollectionChanged += OnRootsCollectionChanged;
        RebuildAll();
    }

    public void RebuildAll()
    {
        UntrackAll();
        if (_roots == null)
        {
            VisibleNodes.ReplaceAll([]);
            return;
        }

        var flat = new List<TNode>();
        foreach (var root in _roots)
            CollectVisible(root, 0, flat);
        VisibleNodes.ReplaceAll(flat);
    }

    private void OnRootsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems != null && e.NewStartingIndex >= 0)
        {
            var insertIndex = FindRootFlatIndex(e.NewStartingIndex);
            var added = new List<TNode>();
            foreach (var item in e.NewItems)
            {
                if (item is TNode node)
                    CollectVisible(node, 0, added);
            }
            VisibleNodes.InsertRange(insertIndex, added);
            return;
        }

        if (e.Action == NotifyCollectionChangedAction.Remove && e.OldItems != null && e.OldStartingIndex >= 0)
        {
            foreach (var item in e.OldItems)
            {
                if (item is not TNode node) continue;
                var idx = VisibleNodes.IndexOf(node);
                if (idx < 0) continue;
                var span = CountSubtreeSpan(idx, 0);
                for (var i = idx; i < idx + span; i++)
                    UntrackNode(VisibleNodes[i]);
                VisibleNodes.RemoveRange(idx, span);
            }
            return;
        }

        RebuildAll();
    }

    private int FindRootFlatIndex(int rootIndex)
    {
        if (_roots == null || rootIndex <= 0) return 0;
        var currentRoot = 0;
        for (var i = 0; i < VisibleNodes.Count; i++)
        {
            if (_getDepth(VisibleNodes[i]) != 0) continue;
            if (currentRoot == rootIndex) return i;
            currentRoot++;
        }
        return VisibleNodes.Count;
    }

    private void CollectVisible(TNode node, int depth, List<TNode> output)
    {
        if (_isPlaceholder(node)) return;
        _setDepth(node, depth);
        TrackNode(node);
        output.Add(node);
        if (!_getIsExpanded(node)) return;

        foreach (var child in _getChildren(node))
            CollectVisible(child, depth + 1, output);
    }

    private void TrackNode(TNode node)
    {
        if (_trackedNodes.Add(node))
            node.PropertyChanged += OnNodePropertyChanged;

        var children = _getChildren(node);
        if (_childrenOwners.TryAdd(children, node))
            children.CollectionChanged += OnChildrenCollectionChanged;
    }

    private void UntrackNode(TNode node)
    {
        if (_trackedNodes.Remove(node))
            node.PropertyChanged -= OnNodePropertyChanged;

        var children = _getChildren(node);
        if (_childrenOwners.Remove(children))
            children.CollectionChanged -= OnChildrenCollectionChanged;
    }

    private void UntrackAll()
    {
        foreach (var node in _trackedNodes)
            node.PropertyChanged -= OnNodePropertyChanged;
        _trackedNodes.Clear();

        foreach (var children in _childrenOwners.Keys)
            children.CollectionChanged -= OnChildrenCollectionChanged;
        _childrenOwners.Clear();
    }

    private void OnNodePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not TNode node) return;

        if (e.PropertyName == "Children")
        {
            foreach (var pair in _childrenOwners.Where(p => ReferenceEquals(p.Value, node)).ToArray())
            {
                pair.Key.CollectionChanged -= OnChildrenCollectionChanged;
                _childrenOwners.Remove(pair.Key);
            }
            var children = _getChildren(node);
            if (_childrenOwners.TryAdd(children, node))
                children.CollectionChanged += OnChildrenCollectionChanged;
            if (_getIsExpanded(node))
                SyncNodeSubtree(node);
            return;
        }

        if (e.PropertyName != "IsExpanded") return;

        if (_getIsExpanded(node))
        {
            _onNodeExpanded?.Invoke(node);
            SyncNodeSubtree(node);
        }
        else
        {
            var index = VisibleNodes.IndexOf(node);
            if (index < 0) return;
            var descendantCount = CountDescendantSpan(index, _getDepth(node));
            if (descendantCount <= 0) return;
            for (var i = index + 1; i <= index + descendantCount; i++)
                UntrackNode(VisibleNodes[i]);
            VisibleNodes.RemoveRange(index + 1, descendantCount);
        }
    }

    private void OnChildrenCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (sender is not ObservableCollection<TNode> children ||
            !_childrenOwners.TryGetValue(children, out var owner))
            return;
        if (!_getIsExpanded(owner)) return;
        SyncNodeSubtree(owner);
    }

    private void SyncNodeSubtree(TNode owner)
    {
        var index = VisibleNodes.IndexOf(owner);
        if (index < 0) return;

        var ownerDepth = _getDepth(owner);
        var oldDescendantCount = CountDescendantSpan(index, ownerDepth);
        var desired = new List<(TNode Node, int Depth)>();
        foreach (var child in _getChildren(owner))
            CollectVisibleUnbound(child, ownerDepth + 1, desired);

        if (oldDescendantCount == desired.Count && IsSubtreeInSync(index + 1, desired))
        {
            for (var i = 0; i < desired.Count; i++)
                TrackNode(desired[i].Node);
            return;
        }

        if (oldDescendantCount > 0)
        {
            for (var i = index + 1; i <= index + oldDescendantCount; i++)
                UntrackNode(VisibleNodes[i]);
            VisibleNodes.RemoveRange(index + 1, oldDescendantCount);
        }

        if (desired.Count > 0)
        {
            var nodesToInsert = new List<TNode>(desired.Count);
            foreach (var (child, depth) in desired)
            {
                _setDepth(child, depth);
                TrackNode(child);
                nodesToInsert.Add(child);
            }
            VisibleNodes.InsertRange(index + 1, nodesToInsert);
        }
    }

    private void CollectVisibleUnbound(TNode node, int depth, List<(TNode Node, int Depth)> output)
    {
        if (_isPlaceholder(node)) return;
        output.Add((node, depth));
        if (!_getIsExpanded(node)) return;

        foreach (var child in _getChildren(node))
            CollectVisibleUnbound(child, depth + 1, output);
    }

    private bool IsSubtreeInSync(int startIndex, List<(TNode Node, int Depth)> desired)
    {
        for (var i = 0; i < desired.Count; i++)
        {
            var existing = VisibleNodes[startIndex + i];
            var (expected, depth) = desired[i];
            if (!ReferenceEquals(existing, expected) || _getDepth(existing) != depth)
                return false;
        }
        return true;
    }

    private int CountDescendantSpan(int parentIndex, int parentDepth)
    {
        var count = 0;
        for (var i = parentIndex + 1; i < VisibleNodes.Count; i++)
        {
            if (_getDepth(VisibleNodes[i]) <= parentDepth) break;
            count++;
        }
        return count;
    }

    private int CountSubtreeSpan(int rootIndex, int rootDepth) =>
        1 + CountDescendantSpan(rootIndex, rootDepth);
}
