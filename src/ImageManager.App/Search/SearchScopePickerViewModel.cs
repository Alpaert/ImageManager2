using System.Collections.ObjectModel;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;

namespace ImageManager.App.Search;

/// <summary>
/// 搜索范围多选树中的单个节点（物理文件夹或虚拟合集，支持展开子级与节点级「含子项/仅直属」切换）。
/// </summary>
public sealed partial class ScopePickerNodeItem : ObservableObject
{
    public BrowseLocationKind Kind { get; init; }
    public string? PhysicalPath { get; init; }
    public long? VirtualFolderId { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public int Depth { get; init; }
    public bool IsArchived { get; init; }
    public ScopePickerNodeItem? Parent { get; init; }
    public List<ScopePickerNodeItem> Children { get; } = new();
    public bool ChildrenLoaded { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRecursiveToggle))]
    private bool _hasChildren;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpanderGlyph))]
    private bool _isExpanded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRecursiveToggle))]
    private bool _isDirectlyChecked;

    [ObservableProperty]
    private bool _isChecked;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCheckboxEnabled))]
    [NotifyPropertyChangedFor(nameof(ShowRecursiveToggle))]
    [NotifyPropertyChangedFor(nameof(NodeOpacity))]
    private bool _isCoveredByAncestor;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecursiveToggleText))]
    private bool _recursive = true;

    public Thickness IndentMargin => new(Depth * 16, 0, 0, 0);
    public string ExpanderGlyph => IsExpanded ? "▾" : "▸";
    public bool IsCheckboxEnabled => !IsCoveredByAncestor;
    public bool ShowRecursiveToggle => IsDirectlyChecked && HasChildren && !IsCoveredByAncestor;
    public string RecursiveToggleText => Recursive ? "含子项" : "仅直属";
    public double NodeOpacity => IsCoveredByAncestor ? 0.65 : 1.0;

    public string Key => Kind == BrowseLocationKind.Physical
        ? $"P:{PhysicalPath}"
        : $"V:{VirtualFolderId}";
}

/// <summary>
/// 全局统一搜索范围选择器 ViewModel：
/// 由主搜索栏与框选/截图搜图顶条共同绑定同一实例，确保全部 8 大搜索入口完全同步。
/// </summary>
public sealed partial class SearchScopePickerViewModel : ViewModelBase
{
    private readonly IFolderRepository? _folderRepository;
    private readonly IVirtualFolderRepository? _virtualFolderRepository;

    private readonly Dictionary<string, SearchScopeTarget> _customPhysical = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, SearchScopeTarget> _customVirtual = new();
    private readonly HashSet<string> _expandedKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ScopePickerNodeItem> _physicalRoots = new();
    private readonly List<ScopePickerNodeItem> _virtualRoots = new();

    private BrowseLocation? _currentLocation;
    private string? _currentLocationName;
    private SearchScopeSelection _currentSelection = SearchScopeSelection.Default;
    private int _archivedRootCount;
    private bool _suppressNotify;

    [ObservableProperty] private string _filterText = string.Empty;
    [ObservableProperty] private bool _isLoadingTree;
    [ObservableProperty] private string _popupTitle = "选择搜索范围";
    [ObservableProperty] private string _popupSubtitle = "全搜索入口同步生效";

    public ObservableCollection<ScopePickerNodeItem> VisiblePhysicalNodes { get; } = new();
    public ObservableCollection<ScopePickerNodeItem> VisibleVirtualNodes { get; } = new();

    public event Action<SearchScopeSelection>? SelectionChanged;

    public SearchScopePickerViewModel(
        IFolderRepository? folderRepository = null,
        IVirtualFolderRepository? virtualFolderRepository = null)
    {
        _folderRepository = folderRepository;
        _virtualFolderRepository = virtualFolderRepository;
    }

    public SearchScopeSelection CurrentSelection => _currentSelection;
    public BrowseLocation? CurrentLocation => _currentLocation;

    public string ButtonLabel => _currentSelection.FormatButtonLabel(_currentLocation);
    public string ButtonTooltip => _currentSelection.FormatTooltip(_currentLocation);
    public bool IsCrossLocationLocked => _currentSelection.IsLockedCrossLocation;
    public bool IsCurrentDirectMode => _currentSelection.Mode == SearchScopeMode.CurrentDirect;
    public bool IsCurrentRecursiveMode => _currentSelection.Mode == SearchScopeMode.CurrentRecursive;
    public bool IsAllLibraryMode => _currentSelection.Mode == SearchScopeMode.AllLibrary;
    public bool IsCustomMode => _currentSelection.Mode == SearchScopeMode.Custom;
    public bool HasPhysicalNodes => VisiblePhysicalNodes.Count > 0;
    public bool HasVirtualNodes => VisibleVirtualNodes.Count > 0;
    public bool HasArchivedFolders => _archivedRootCount > 0;
    public string ArchivedFoldersHint => _archivedRootCount > 0 ? $"含 {_archivedRootCount} 个已归档目录" : string.Empty;

    public bool IncludeArchivedFolders
    {
        get => _currentSelection.IncludeArchivedFolders;
        set
        {
            if (_currentSelection.IncludeArchivedFolders == value)
                return;
            CommitSelection(_currentSelection with { IncludeArchivedFolders = value });
        }
    }

    public string CurrentDirectSubtitle
    {
        get
        {
            var name = ResolveCurrentLocationShortName();
            return string.IsNullOrEmpty(name) ? "仅当前一层" : $"仅「{name}」";
        }
    }

    public string CurrentRecursiveSubtitle
    {
        get
        {
            var name = ResolveCurrentLocationShortName();
            return string.IsNullOrEmpty(name) ? "含全部子项" : $"「{name}」及子项";
        }
    }

    public string CustomSubtitle => _currentSelection.EffectiveCustomTargets.Count > 0
        ? $"已选 {_currentSelection.EffectiveCustomTargets.Count} 项（可混选）"
        : "勾选下方目录或合集";

    public string FooterSummaryText => _currentSelection.Mode switch
    {
        SearchScopeMode.CurrentDirect => $"范围：{ButtonLabel}（跟随左侧浏览位置）",
        SearchScopeMode.CurrentRecursive => $"范围：{ButtonLabel}（跟随左侧浏览位置）",
        SearchScopeMode.AllLibrary => IncludeArchivedFolders
            ? "范围：全图库（含已归档文件夹，跨目录锁定）"
            : "范围：全图库（自动排除归档，跨目录锁定）",
        SearchScopeMode.Custom => _currentSelection.EffectiveCustomTargets.Count == 0
            ? "请勾选至少 1 个文件夹或合集"
            : $"已选 {_currentSelection.EffectiveCustomTargets.Count} 项并集（父子重叠已自动去重）",
        _ => string.Empty
    };

    partial void OnFilterTextChanged(string value) => RebuildVisibleCollections();

    public void LoadFromSelection(SearchScopeSelection selection, bool notify = false)
    {
        ArgumentNullException.ThrowIfNull(selection);
        _suppressNotify = !notify;
        try
        {
            _customPhysical.Clear();
            _customVirtual.Clear();
            foreach (var target in selection.EffectiveCustomTargets)
            {
                if (target.Kind == BrowseLocationKind.Physical && !string.IsNullOrWhiteSpace(target.PhysicalPath))
                    _customPhysical[SearchScopeTarget.NormalizePhysicalPath(target.PhysicalPath!)] = target;
                else if (target.Kind == BrowseLocationKind.Virtual && target.VirtualFolderId is > 0)
                    _customVirtual[target.VirtualFolderId.Value] = target;
            }

            _currentSelection = selection with
            {
                CustomTargets = SearchScopeSelection.NormalizeCustomTargets(BuildCombinedCustomTargets())
            };
            SyncAllTreeNodeStates();
            NotifyAllStateProperties();
            if (notify)
                SelectionChanged?.Invoke(_currentSelection);
        }
        finally
        {
            _suppressNotify = false;
        }
    }

    public void UpdateCurrentLocation(BrowseLocation? location, string? displayName = null)
    {
        _currentLocation = location;
        _currentLocationName = displayName;
        NotifyAllStateProperties();
    }

    public void SelectMode(SearchScopeMode mode)
    {
        if (_currentSelection.Mode == mode)
            return;

        var targets = mode == SearchScopeMode.Custom
            ? SearchScopeSelection.NormalizeCustomTargets(BuildCombinedCustomTargets())
            : _currentSelection.EffectiveCustomTargets;
        CommitSelection(new SearchScopeSelection(mode, _currentSelection.IncludeArchivedFolders, targets));
    }

    [RelayCommand]
    private void SelectCurrentDirect() => SelectMode(SearchScopeMode.CurrentDirect);

    [RelayCommand]
    private void SelectCurrentRecursive() => SelectMode(SearchScopeMode.CurrentRecursive);

    [RelayCommand]
    private void SelectAllLibrary() => SelectMode(SearchScopeMode.AllLibrary);

    [RelayCommand]
    private void SelectCustomMode() => SelectMode(SearchScopeMode.Custom);

    [RelayCommand]
    public void UnlockToCurrentRecursive()
    {
        CommitSelection(new SearchScopeSelection(
            SearchScopeMode.CurrentRecursive,
            _currentSelection.IncludeArchivedFolders,
            _currentSelection.EffectiveCustomTargets));
    }

    [RelayCommand]
    public void SelectAllActiveRoots()
    {
        _customPhysical.Clear();
        _customVirtual.Clear();
        foreach (var root in _physicalRoots)
        {
            if (root.IsArchived || string.IsNullOrWhiteSpace(root.PhysicalPath))
                continue;
            var normalized = SearchScopeTarget.NormalizePhysicalPath(root.PhysicalPath);
            _customPhysical[normalized] = SearchScopeTarget.ForPhysical(normalized, recursive: true, root.DisplayName);
        }

        CommitSelection(new SearchScopeSelection(
            SearchScopeMode.Custom,
            _currentSelection.IncludeArchivedFolders,
            SearchScopeSelection.NormalizeCustomTargets(BuildCombinedCustomTargets())));
    }

    [RelayCommand]
    public void ClearCustomSelection()
    {
        _customPhysical.Clear();
        _customVirtual.Clear();
        CommitSelection(new SearchScopeSelection(
            SearchScopeMode.Custom,
            _currentSelection.IncludeArchivedFolders,
            []));
    }

    public void ToggleNodeChecked(ScopePickerNodeItem node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.IsCoveredByAncestor)
            return;

        if (node.Kind == BrowseLocationKind.Physical && !string.IsNullOrWhiteSpace(node.PhysicalPath))
        {
            var normalized = SearchScopeTarget.NormalizePhysicalPath(node.PhysicalPath);
            if (_customPhysical.ContainsKey(normalized))
                _customPhysical.Remove(normalized);
            else
                _customPhysical[normalized] = SearchScopeTarget.ForPhysical(normalized, node.Recursive, node.DisplayName);
        }
        else if (node.Kind == BrowseLocationKind.Virtual && node.VirtualFolderId is > 0)
        {
            var id = node.VirtualFolderId.Value;
            if (_customVirtual.ContainsKey(id))
                _customVirtual.Remove(id);
            else
                _customVirtual[id] = SearchScopeTarget.ForVirtual(id, node.Recursive, node.DisplayName);
        }

        CommitSelection(new SearchScopeSelection(
            SearchScopeMode.Custom,
            _currentSelection.IncludeArchivedFolders,
            SearchScopeSelection.NormalizeCustomTargets(BuildCombinedCustomTargets())));
    }

    public void ToggleNodeRecursive(ScopePickerNodeItem node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!node.IsDirectlyChecked || node.IsCoveredByAncestor)
            return;

        var nextRecursive = !node.Recursive;
        if (node.Kind == BrowseLocationKind.Physical && !string.IsNullOrWhiteSpace(node.PhysicalPath))
        {
            var normalized = SearchScopeTarget.NormalizePhysicalPath(node.PhysicalPath);
            if (_customPhysical.TryGetValue(normalized, out var existing))
                _customPhysical[normalized] = existing with { Recursive = nextRecursive };
        }
        else if (node.Kind == BrowseLocationKind.Virtual && node.VirtualFolderId is > 0)
        {
            var id = node.VirtualFolderId.Value;
            if (_customVirtual.TryGetValue(id, out var existing))
                _customVirtual[id] = existing with { Recursive = nextRecursive };
        }

        CommitSelection(new SearchScopeSelection(
            SearchScopeMode.Custom,
            _currentSelection.IncludeArchivedFolders,
            SearchScopeSelection.NormalizeCustomTargets(BuildCombinedCustomTargets())));
    }

    public async Task RefreshTreeAsync(CancellationToken ct = default)
    {
        if (IsLoadingTree)
            return;

        IsLoadingTree = true;
        try
        {
            var physicalList = _folderRepository is not null
                ? await _folderRepository.GetAllAsync()
                : [];
            ct.ThrowIfCancellationRequested();

            var virtualRoots = _virtualFolderRepository is not null
                ? await _virtualFolderRepository.GetChildrenAsync(null, ct)
                : [];
            ct.ThrowIfCancellationRequested();

            var physicalModels = await Task.Run(() =>
            {
                var built = new List<ScopePickerNodeItem>(physicalList.Count);
                foreach (var folder in physicalList)
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(folder.Path))
                        continue;

                    var normalized = SearchScopeTarget.NormalizePhysicalPath(folder.Path);
                    var display = !string.IsNullOrWhiteSpace(folder.Alias)
                        ? folder.Alias!
                        : Path.GetFileName(normalized);
                    if (string.IsNullOrWhiteSpace(display))
                        display = normalized;

                    var node = new ScopePickerNodeItem
                    {
                        Kind = BrowseLocationKind.Physical,
                        PhysicalPath = normalized,
                        DisplayName = display,
                        Depth = 0,
                        IsArchived = folder.IsArchived,
                        HasChildren = HasPhysicalSubdirectories(normalized)
                    };
                    if (_expandedKeys.Contains(node.Key))
                    {
                        LoadPhysicalChildrenSync(node, ct);
                        node.IsExpanded = true;
                    }
                    built.Add(node);
                }
                return built;
            }, ct);

            var virtualModels = new List<ScopePickerNodeItem>(virtualRoots.Count);
            foreach (var vf in virtualRoots)
            {
                ct.ThrowIfCancellationRequested();
                var node = new ScopePickerNodeItem
                {
                    Kind = BrowseLocationKind.Virtual,
                    VirtualFolderId = vf.Id,
                    DisplayName = vf.Name,
                    Depth = 0,
                    HasChildren = vf.HasChildren
                };
                if (_expandedKeys.Contains(node.Key) && vf.HasChildren)
                {
                    await LoadVirtualChildrenAsync(node, ct);
                    node.IsExpanded = true;
                }
                virtualModels.Add(node);
            }

            _physicalRoots.Clear();
            _physicalRoots.AddRange(physicalModels);
            _archivedRootCount = _physicalRoots.Count(r => r.IsArchived);

            _virtualRoots.Clear();
            _virtualRoots.AddRange(virtualModels);

            SyncAllTreeNodeStates();
            RebuildVisibleCollections();
            NotifyAllStateProperties();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Warn($"[SearchScopePicker] 刷新目录树失败: {ex.Message}");
        }
        finally
        {
            IsLoadingTree = false;
        }
    }

    public async Task ToggleExpandAsync(ScopePickerNodeItem node, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!node.HasChildren)
            return;

        if (node.IsExpanded)
        {
            node.IsExpanded = false;
            _expandedKeys.Remove(node.Key);
            RebuildVisibleCollections();
            return;
        }

        if (!node.ChildrenLoaded)
        {
            if (node.Kind == BrowseLocationKind.Physical)
                await Task.Run(() => LoadPhysicalChildrenSync(node, ct), ct);
            else if (node.Kind == BrowseLocationKind.Virtual)
                await LoadVirtualChildrenAsync(node, ct);
        }

        node.IsExpanded = true;
        _expandedKeys.Add(node.Key);
        SyncAllTreeNodeStates();
        RebuildVisibleCollections();
    }

    private void CommitSelection(SearchScopeSelection next)
    {
        _currentSelection = next;
        SyncAllTreeNodeStates();
        NotifyAllStateProperties();
        if (!_suppressNotify)
            SelectionChanged?.Invoke(_currentSelection);
    }

    private List<SearchScopeTarget> BuildCombinedCustomTargets()
    {
        var list = new List<SearchScopeTarget>(_customPhysical.Count + _customVirtual.Count);
        list.AddRange(_customPhysical.Values);
        list.AddRange(_customVirtual.Values);
        return list;
    }

    private void SyncAllTreeNodeStates()
    {
        foreach (var root in _physicalRoots)
            SyncNodeStateRecursive(root, ancestorRecursiveChecked: false);
        foreach (var root in _virtualRoots)
            SyncNodeStateRecursive(root, ancestorRecursiveChecked: false);
    }

    private void SyncNodeStateRecursive(ScopePickerNodeItem node, bool ancestorRecursiveChecked)
    {
        SearchScopeTarget? directTarget = null;
        if (node.Kind == BrowseLocationKind.Physical && !string.IsNullOrWhiteSpace(node.PhysicalPath))
            _customPhysical.TryGetValue(SearchScopeTarget.NormalizePhysicalPath(node.PhysicalPath!), out directTarget);
        else if (node.Kind == BrowseLocationKind.Virtual && node.VirtualFolderId is > 0)
            _customVirtual.TryGetValue(node.VirtualFolderId.Value, out directTarget);

        node.IsCoveredByAncestor = ancestorRecursiveChecked;
        node.IsDirectlyChecked = directTarget is not null && !ancestorRecursiveChecked;
        node.Recursive = directTarget?.Recursive ?? true;
        node.IsChecked = ancestorRecursiveChecked || directTarget is not null;

        var childCovered = ancestorRecursiveChecked || (directTarget is { Recursive: true });
        foreach (var child in node.Children)
            SyncNodeStateRecursive(child, childCovered);
    }

    private void RebuildVisibleCollections()
    {
        var filter = FilterText.Trim();
        RebuildFlattened(_physicalRoots, VisiblePhysicalNodes, filter);
        RebuildFlattened(_virtualRoots, VisibleVirtualNodes, filter);
        OnPropertyChanged(nameof(HasPhysicalNodes));
        OnPropertyChanged(nameof(HasVirtualNodes));
    }

    private static void RebuildFlattened(
        List<ScopePickerNodeItem> roots,
        ObservableCollection<ScopePickerNodeItem> target,
        string filter)
    {
        target.Clear();
        foreach (var root in roots)
            AppendVisibleRecursive(root, target, filter);
    }

    private static bool AppendVisibleRecursive(
        ScopePickerNodeItem node,
        ObservableCollection<ScopePickerNodeItem> target,
        string filter)
    {
        var hasFilter = filter.Length > 0;
        var selfMatch = !hasFilter ||
            node.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            (node.PhysicalPath?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false);

        if (!hasFilter)
        {
            target.Add(node);
            if (node.IsExpanded)
            {
                foreach (var child in node.Children)
                    AppendVisibleRecursive(child, target, filter);
            }
            return true;
        }

        var childMatches = new List<ScopePickerNodeItem>();
        foreach (var child in node.Children)
        {
            var subList = new ObservableCollection<ScopePickerNodeItem>();
            if (AppendVisibleRecursive(child, subList, filter))
                childMatches.AddRange(subList);
        }

        if (selfMatch || childMatches.Count > 0)
        {
            target.Add(node);
            foreach (var item in childMatches)
                target.Add(item);
            return true;
        }

        return false;
    }

    private void LoadPhysicalChildrenSync(ScopePickerNodeItem parent, CancellationToken ct)
    {
        parent.Children.Clear();
        if (string.IsNullOrWhiteSpace(parent.PhysicalPath) || !Directory.Exists(parent.PhysicalPath))
        {
            parent.HasChildren = false;
            parent.ChildrenLoaded = true;
            return;
        }

        try
        {
            var dirs = Directory.EnumerateDirectories(parent.PhysicalPath)
                .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase);

            foreach (var dir in dirs)
            {
                ct.ThrowIfCancellationRequested();
                var attr = File.GetAttributes(dir);
                if ((attr & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                    continue;

                var normalized = SearchScopeTarget.NormalizePhysicalPath(dir);
                var child = new ScopePickerNodeItem
                {
                    Kind = BrowseLocationKind.Physical,
                    PhysicalPath = normalized,
                    DisplayName = Path.GetFileName(normalized),
                    Depth = parent.Depth + 1,
                    Parent = parent,
                    HasChildren = HasPhysicalSubdirectories(normalized)
                };
                if (_expandedKeys.Contains(child.Key))
                {
                    LoadPhysicalChildrenSync(child, ct);
                    child.IsExpanded = true;
                }
                parent.Children.Add(child);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn($"[SearchScopePicker] 读取子目录失败 ({parent.PhysicalPath}): {ex.Message}");
        }

        parent.HasChildren = parent.Children.Count > 0;
        parent.ChildrenLoaded = true;
    }

    private async Task LoadVirtualChildrenAsync(ScopePickerNodeItem parent, CancellationToken ct)
    {
        parent.Children.Clear();
        if (_virtualFolderRepository is null || parent.VirtualFolderId is not { } id)
        {
            parent.HasChildren = false;
            parent.ChildrenLoaded = true;
            return;
        }

        var children = await _virtualFolderRepository.GetChildrenAsync(id, ct);
        foreach (var vf in children)
        {
            ct.ThrowIfCancellationRequested();
            var child = new ScopePickerNodeItem
            {
                Kind = BrowseLocationKind.Virtual,
                VirtualFolderId = vf.Id,
                DisplayName = vf.Name,
                Depth = parent.Depth + 1,
                Parent = parent,
                HasChildren = vf.HasChildren
            };
            if (_expandedKeys.Contains(child.Key) && vf.HasChildren)
            {
                await LoadVirtualChildrenAsync(child, ct);
                child.IsExpanded = true;
            }
            parent.Children.Add(child);
        }

        parent.HasChildren = parent.Children.Count > 0;
        parent.ChildrenLoaded = true;
    }

    private static bool HasPhysicalSubdirectories(string path)
    {
        if (!Directory.Exists(path))
            return false;

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(path))
            {
                var attr = File.GetAttributes(dir);
                if ((attr & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                    return true;
            }
        }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }
        return false;
    }

    private string ResolveCurrentLocationShortName()
    {
        if (!string.IsNullOrWhiteSpace(_currentLocationName))
            return _currentLocationName!;

        if (_currentLocation?.PhysicalPath is { Length: > 0 } p)
        {
            var trimmed = p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var name = Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(name) ? trimmed : name;
        }

        return _currentLocation?.Kind == BrowseLocationKind.Virtual ? "当前合集" : string.Empty;
    }

    private void NotifyAllStateProperties()
    {
        OnPropertyChanged(nameof(CurrentSelection));
        OnPropertyChanged(nameof(ButtonLabel));
        OnPropertyChanged(nameof(ButtonTooltip));
        OnPropertyChanged(nameof(IsCrossLocationLocked));
        OnPropertyChanged(nameof(IsCurrentDirectMode));
        OnPropertyChanged(nameof(IsCurrentRecursiveMode));
        OnPropertyChanged(nameof(IsAllLibraryMode));
        OnPropertyChanged(nameof(IsCustomMode));
        OnPropertyChanged(nameof(IncludeArchivedFolders));
        OnPropertyChanged(nameof(CurrentDirectSubtitle));
        OnPropertyChanged(nameof(CurrentRecursiveSubtitle));
        OnPropertyChanged(nameof(CustomSubtitle));
        OnPropertyChanged(nameof(FooterSummaryText));
        OnPropertyChanged(nameof(HasArchivedFolders));
        OnPropertyChanged(nameof(ArchivedFoldersHint));
    }
}
