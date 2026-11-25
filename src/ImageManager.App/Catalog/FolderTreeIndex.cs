using System.Collections.ObjectModel;
using System.Collections.Specialized;
using ImageManager.App.ViewModels;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.Catalog;

/// <summary>
/// Maintains path lookups, child tracking, highlight bookkeeping, and flattened visibility for the folder tree.
/// </summary>
internal sealed class FolderTreeIndex
{
    private readonly IFolderTreeCacheService? _folderTreeCache;
    private readonly FlattenedTreeSource<FolderTreeNode> _flattenedSource;
    private readonly Dictionary<string, FolderTreeNode> _nodesByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<FolderTreeNode, List<string>> _indexedChildPathsByParent = new();
    private readonly HashSet<FolderTreeNode> _highlightedNodes = new();
    private ObservableCollection<FolderTreeNode>? _subscribedTree;

    public FolderTreeIndex(
        IFolderTreeCacheService? folderTreeCache,
        FlattenedTreeSource<FolderTreeNode> flattenedSource)
    {
        _folderTreeCache = folderTreeCache;
        _flattenedSource = flattenedSource;
    }

    public FolderTreeNode? FindByPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        return _nodesByPath.TryGetValue(FolderContentOperations.NormalizeComparisonPath(path), out var node)
            ? node
            : null;
    }

    public FolderTreeNode CreateRootNode(FolderInfo folder) => new()
    {
        Path = folder.Path,
        DisplayName = folder.DisplayName,
        Alias = folder.Alias,
        DbId = folder.Id,
        TreeCache = _folderTreeCache,
        ChildrenUpdated = OnNodeChildrenUpdated
    };

    public void Attach(ObservableCollection<FolderTreeNode> tree)
    {
        if (_subscribedTree != null)
            _subscribedTree.CollectionChanged -= OnTreeCollectionChanged;

        _subscribedTree = tree;
        _subscribedTree.CollectionChanged += OnTreeCollectionChanged;
        Rebuild(tree);
        _flattenedSource.SetRoots(tree);
    }

    public void Rebuild(IEnumerable<FolderTreeNode>? roots = null)
    {
        var rootCollection = roots ?? _subscribedTree;
        _nodesByPath.Clear();
        _indexedChildPathsByParent.Clear();
        _highlightedNodes.Clear();
        if (rootCollection == null) return;

        foreach (var root in rootCollection)
            IndexSubtree(root);
    }

    public void MarkHighlight(FolderTreeNode node) => _highlightedNodes.Add(node);

    public void ClearHighlights(IEnumerable<FolderTreeNode> roots)
    {
        foreach (var node in _highlightedNodes)
            node.IsSearchHighlight = false;
        _highlightedNodes.Clear();
        foreach (var root in roots)
            if (root.IsSearchHighlight)
                root.IsSearchHighlight = false;
    }

    private void OnTreeCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems != null)
        {
            foreach (var item in e.NewItems)
                if (item is FolderTreeNode node)
                    IndexSubtree(node);
            return;
        }

        if (e.Action == NotifyCollectionChangedAction.Remove && e.OldItems != null)
        {
            foreach (var item in e.OldItems)
                if (item is FolderTreeNode node)
                    RemoveSubtree(node);
            return;
        }

        Rebuild();
    }

    public void OnNodeChildrenUpdated(FolderTreeNode parent)
    {
        if (_indexedChildPathsByParent.TryGetValue(parent, out var previousChildPaths))
            foreach (var oldPath in previousChildPaths)
                RemoveIndexedPathAndLoadedDescendants(oldPath);

        var childPaths = new List<string>(parent.Children.Count);
        foreach (var child in parent.Children)
        {
            if (FolderTreeNode.IsPlaceholderNode(child) || string.IsNullOrWhiteSpace(child.Path))
                continue;
            childPaths.Add(FolderContentOperations.NormalizeComparisonPath(child.Path));
            IndexSubtree(child);
        }
        _indexedChildPathsByParent[parent] = childPaths;
    }

    private void IndexSubtree(FolderTreeNode node)
    {
        node.TreeCache ??= _folderTreeCache;
        node.ChildrenUpdated ??= OnNodeChildrenUpdated;
        if (!string.IsNullOrWhiteSpace(node.Path))
            _nodesByPath[FolderContentOperations.NormalizeComparisonPath(node.Path)] = node;
        if (node.IsSearchHighlight)
            _highlightedNodes.Add(node);

        var childPaths = new List<string>();
        foreach (var child in node.Children)
        {
            if (FolderTreeNode.IsPlaceholderNode(child)) continue;
            if (!string.IsNullOrWhiteSpace(child.Path))
                childPaths.Add(FolderContentOperations.NormalizeComparisonPath(child.Path));
            IndexSubtree(child);
        }
        _indexedChildPathsByParent[node] = childPaths;
    }

    private void RemoveSubtree(FolderTreeNode node)
    {
        _highlightedNodes.Remove(node);
        if (!string.IsNullOrWhiteSpace(node.Path))
        {
            var key = FolderContentOperations.NormalizeComparisonPath(node.Path);
            if (_nodesByPath.TryGetValue(key, out var existing) && ReferenceEquals(existing, node))
                _nodesByPath.Remove(key);
        }
        if (_indexedChildPathsByParent.Remove(node, out var childPaths))
            foreach (var childPath in childPaths)
                RemoveIndexedPathAndLoadedDescendants(childPath);

        foreach (var child in node.Children)
            if (!FolderTreeNode.IsPlaceholderNode(child))
                RemoveSubtree(child);
    }

    private void RemoveIndexedPathAndLoadedDescendants(string normalizedPath)
    {
        if (_nodesByPath.Remove(normalizedPath, out var removedNode))
            RemoveSubtree(removedNode);
    }
}
