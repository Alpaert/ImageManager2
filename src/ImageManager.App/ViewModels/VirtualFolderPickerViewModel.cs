using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.ViewModels;

public sealed record VirtualFolderPickerOptions(
    string WindowTitle = "添加到合集",
    string? HeaderText = null,
    string ConfirmButtonText = "添加",
    string SearchPlaceholder = "搜索合集名称或路径…",
    bool AutoSelectLocatedMatch = false,
    IReadOnlySet<long>? DisabledFolderIds = null,
    string DisabledFolderHint = "已关联",
    bool AllowCreateRoot = true);

public sealed partial class VirtualFolderPickerViewModel : ObservableObject, IDisposable
{
    private readonly IVirtualFolderRepository _repository;
    private readonly int _selectionCount;
    private readonly Func<long, CancellationToken, Task> _addAsync;
    private readonly VirtualFolderPickerOptions _options;
    private readonly IReadOnlySet<long> _disabledFolderIds;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly FlattenedTreeSource<VirtualFolderTreeNode> _flattenedRoots;
    private CancellationTokenSource? _request;
    private IReadOnlyList<VirtualFolderMatch> _matches = [];
    private int _matchIndex;
    private VirtualFolderTreeNode? _highlight;
    private bool _disposed;

    public VirtualFolderPickerViewModel(
        IVirtualFolderRepository repository,
        int selectionCount,
        Func<long, CancellationToken, Task> addAsync)
        : this(repository, selectionCount, addAsync, new VirtualFolderPickerOptions())
    {
    }

    public VirtualFolderPickerViewModel(
        IVirtualFolderRepository repository,
        int selectionCount,
        Func<long, CancellationToken, Task> addAsync,
        VirtualFolderPickerOptions options)
    {
        _repository = repository;
        _selectionCount = selectionCount;
        _addAsync = addAsync;
        _options = options ?? new VirtualFolderPickerOptions();
        _disabledFolderIds = _options.DisabledFolderIds ?? new HashSet<long>();
        _flattenedRoots = new FlattenedTreeSource<VirtualFolderTreeNode>(
            node => node.Children,
            node => node.IsExpanded,
            node => node.Depth,
            (node, depth) => node.Depth = depth,
            node => node.IsPlaceholder,
            OnNodeExpanded);
        _flattenedRoots.SetRoots(Roots);
    }

    public ObservableCollection<VirtualFolderTreeNode> Roots { get; } =
        new BatchObservableCollection<VirtualFolderTreeNode>();
    public BatchObservableCollection<VirtualFolderTreeNode> FlattenedRoots => _flattenedRoots.VisibleNodes;
    public string WindowTitle => _options.WindowTitle;
    public string SelectionText => _options.HeaderText ?? $"将 {_selectionCount} 项媒体添加到";
    public string ConfirmButtonText => _options.ConfirmButtonText;
    public string SearchPlaceholder => _options.SearchPlaceholder;
    public bool AllowCreateRoot => _options.AllowCreateRoot;
    public bool HasNoFolders => !IsLoadingFolders && Roots.Count == 0;
    public bool HasMatches => _matches.Count > 0 && !IsSubmitting;
    public string MatchText => string.IsNullOrWhiteSpace(Prefix) ? string.Empty : _matches.Count == 0
        ? "没有匹配的合集" : $"{_matchIndex + 1} / {_matches.Count} 个匹配 · {_matches[_matchIndex].FullPath}";
    public bool IsSelectedTargetDisabled => SelectedTarget is { Id: > 0 } target && _disabledFolderIds.Contains(target.Id);
    public bool CanAdd => SelectedTarget is { Id: > 0 } && !IsSelectedTargetDisabled && !IsSubmitting;
    public string TargetPath => SelectedTarget is { Id: > 0 } target
        ? IsSelectedTargetDisabled
            ? $"{target.FullPath}（{_options.DisabledFolderHint}）"
            : target.FullPath
        : "请选择目标合集";

    [ObservableProperty] private string? _prefix;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanAdd), nameof(TargetPath), nameof(IsSelectedTargetDisabled))]
    private VirtualFolderTreeNode? _selectedTarget;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanAdd), nameof(HasMatches))]
    private bool _isSubmitting;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNoFolders))]
    private bool _isLoadingFolders = true;
    [ObservableProperty] private string? _errorText;

    public event Action<VirtualFolderTreeNode, CancellationToken>? MatchLocated;

    public async Task InitializeAsync()
    {
        if (_disposed) return;
        var ct = _lifetime.Token;
        IsLoadingFolders = true;
        try
        {
            var roots = await _repository.GetChildrenAsync(null, ct);
            ct.ThrowIfCancellationRequested();
            var nodes = roots.Select(root => new VirtualFolderTreeNode(root)).ToArray();
            if (Roots is BatchObservableCollection<VirtualFolderTreeNode> batch)
                batch.ReplaceAll(nodes);
            else
            {
                Roots.Clear();
                foreach (var node in nodes)
                    Roots.Add(node);
            }
            OnPropertyChanged(nameof(HasNoFolders));
            ErrorText = null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { ShowError(ex); }
        finally { IsLoadingFolders = false; }
    }

    partial void OnPrefixChanged(string? value) => _ = SearchAsync();

    internal async Task SearchAsync()
    {
        if (_disposed) return;
        var request = StartRequest();
        var ct = request.Token;
        var prefix = Prefix?.Trim();
        SelectedTarget = null;
        ClearHighlight();
        ErrorText = null;
        _matches = [];
        _matchIndex = 0;
        UpdateMatchState();
        if (string.IsNullOrEmpty(prefix)) return;
        try
        {
            var matches = await _repository.SearchByKeywordAsync(prefix, SidebarSearchMatcher.DefaultMaxResults, ct);
            ct.ThrowIfCancellationRequested();
            _matches = matches;
            UpdateMatchState();
            await LocateMatchAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { if (!ct.IsCancellationRequested) ShowError(ex); }
    }

    public async Task MoveMatchAsync(int delta)
    {
        if (_disposed || !HasMatches) return;
        var ct = StartRequest().Token;
        _matchIndex = (_matchIndex + delta + _matches.Count) % _matches.Count;
        ClearHighlight();
        UpdateMatchState();
        try { await LocateMatchAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { if (!ct.IsCancellationRequested) ShowError(ex); }
    }

    private void OnNodeExpanded(VirtualFolderTreeNode node)
    {
        if (!_disposed && node.Id > 0)
            _ = ExpandAsync(node);
    }

    public async Task ExpandAsync(VirtualFolderTreeNode node)
    {
        try { await node.EnsureChildrenAsync(_repository, _lifetime.Token); }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception ex) { ShowError(ex); }
    }

    private async Task LocateMatchAsync(CancellationToken ct)
    {
        if (_matches.Count == 0) return;
        var match = _matches[_matchIndex];
        var node = await VirtualFolderTreeNode.FindAndExpandAsync(Roots, match.Ancestors, _repository, ct);
        ct.ThrowIfCancellationRequested();
        if (node == null)
        {
            ErrorText = "目标合集已变化，请刷新后重试。";
            return;
        }
        _highlight = node;
        node.IsSearchHighlight = true;
        if (_options.AutoSelectLocatedMatch)
            SelectedTarget = node;
        MatchLocated?.Invoke(node, ct);
    }

    public async Task<bool> TryAddAsync()
    {
        if (_disposed || !CanAdd || SelectedTarget is not { } target) return false;
        IsSubmitting = true;
        ErrorText = null;
        try
        {
            await _addAsync(target.Id, _lifetime.Token);
            return true;
        }
        catch (OperationCanceledException) when (_disposed) { return false; }
        catch (Exception ex)
        {
            if (ex is VirtualFolderOperationException { Code: VirtualFolderError.FolderNotFound })
            {
                SelectedTarget = null;
                await InitializeAsync();
                await SearchAsync();
            }
            ShowError(ex);
            return false;
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    private CancellationTokenSource StartRequest()
    {
        _request?.Cancel();
        _request?.Dispose();
        return _request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
    }

    private void ClearHighlight()
    {
        if (_highlight is not null) _highlight.IsSearchHighlight = false;
        _highlight = null;
    }

    private void UpdateMatchState()
    {
        OnPropertyChanged(nameof(MatchText));
        OnPropertyChanged(nameof(HasMatches));
    }

    private void ShowError(Exception ex)
    {
        AppLogger.Error($"合集选择器操作失败：{ex}");
        if (!_disposed) ErrorText = MainWindowViewModel.DescribeVirtualFolderError(ex);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _request?.Dispose();
        _lifetime.Dispose();
        MatchLocated = null;
    }
}
