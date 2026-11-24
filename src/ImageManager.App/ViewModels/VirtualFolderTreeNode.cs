using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.ViewModels;

public sealed partial class VirtualFolderTreeNode : ObservableObject
{
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private bool _childrenLoaded;

    public VirtualFolderTreeNode(VirtualFolderInfo folder, string? parentPath = null)
    {
        Id = folder.Id;
        Name = folder.Name;
        FullPath = parentPath == null ? Name : $"{parentPath} / {Name}";
        _childrenLoaded = !folder.HasChildren;
        if (folder.HasChildren)
            Children.Add(new(new VirtualFolderInfo { Name = "正在加载…" }));
        Children.CollectionChanged += OnChildrenCollectionChanged;
    }

    public long Id { get; }
    public string Name { get; }
    public string FullPath { get; }
    public ObservableCollection<VirtualFolderTreeNode> Children { get; } =
        new BatchObservableCollection<VirtualFolderTreeNode>();

    internal bool IsPlaceholder => Id <= 0;
    public bool HasExpander => !_childrenLoaded || Children.Any(c => !c.IsPlaceholder);
    public Thickness IndentMargin => new(Depth * 16, 0, 0, 0);

    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isSearchHighlight;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IndentMargin))]
    private int _depth;

    private void OnChildrenCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        OnPropertyChanged(nameof(HasExpander));

    public async Task EnsureChildrenAsync(IVirtualFolderRepository repository, CancellationToken ct = default)
    {
        if (_childrenLoaded) return;
        await _loadGate.WaitAsync(ct);
        try
        {
            if (_childrenLoaded) return;
            var children = await repository.GetChildrenAsync(Id, ct);
            ct.ThrowIfCancellationRequested();
            var next = children.Select(child => new VirtualFolderTreeNode(child, FullPath)).ToArray();
            _childrenLoaded = true;
            if (Children is BatchObservableCollection<VirtualFolderTreeNode> batch)
                batch.ReplaceAll(next);
            else
            {
                Children.Clear();
                foreach (var child in next)
                    Children.Add(child);
            }
            OnPropertyChanged(nameof(HasExpander));
        }
        finally
        {
            _loadGate.Release();
        }
    }

    public static async Task<VirtualFolderTreeNode?> FindAndExpandAsync(
        IReadOnlyCollection<VirtualFolderTreeNode> roots, IReadOnlyList<VirtualFolderInfo> ancestors,
        IVirtualFolderRepository repository, CancellationToken ct)
    {
        VirtualFolderTreeNode? node = null;
        for (var i = 0; i < ancestors.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var level = node is null ? (IEnumerable<VirtualFolderTreeNode>)roots : node.Children;
            node = level
                .FirstOrDefault(candidate => candidate.Id == ancestors[i].Id);
            if (node == null) return null;
            if (i == ancestors.Count - 1) break;
            await node.EnsureChildrenAsync(repository, ct);
            ct.ThrowIfCancellationRequested();
            node.IsExpanded = true;
        }
        return node;
    }
}
