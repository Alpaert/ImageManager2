using System.Collections.ObjectModel;
using System.IO;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.Catalog;

/// <summary>
/// 文件夹与虚拟合集侧栏子工作区 ViewModel：集中管理目录树/虚拟合集树、树索引、封面会话与历史导航。
/// </summary>
public partial class FolderSidebarViewModel : ViewModelBase
{
    private readonly IFolderRepository _folderRepo;
    private readonly IImageMetaRepository _metaRepo;
    private readonly IThumbnailCacheService _thumbCache;
    private readonly IDispatcher _dispatcher;
    private readonly FlattenedTreeSource<FolderTreeNode> _flattenedFolderTreeSource;
    private readonly FlattenedTreeSource<VirtualFolderTreeNode> _flattenedVirtualFolderTreeSource;
    private readonly FolderTreeIndex _folderTreeIndex;
    private readonly IPhysicalFolderSearchService? _physicalFolderSearch;

    private FolderCardCountCoordinator? _cardCounts;
    private FolderTreeSyncCoordinator? _treeSync;
    private FolderSidebarCoordinator? _sidebar;
    private FolderCoverCoordinator? _covers;
    private FolderNavigationHistoryCoordinator? _history;
    private Func<long, Task> _navigateToVirtualFolderAsync = _ => Task.CompletedTask;
    private HostCallbacks _host = HostCallbacks.Default;
    private bool _addingToVirtualFolder;
    private int _virtualTreeVersion;

    internal sealed record HostCallbacks(
        Func<ObservableCollection<FolderTreeNode>> GetFolderTree,
        Action<ObservableCollection<FolderTreeNode>> SetFolderTree,
        Func<FolderTreeNode?> GetSelectedFolderNode,
        Action<FolderTreeNode?> SetSelectedFolderNode,
        Func<string> GetCurrentFolder,
        Action<string> SetCurrentFolder,
        Func<BrowseLocation?> GetCurrentLocation,
        Action<BrowseLocation> SetCurrentLocation,
        Func<bool> GetIsVirtualLocation,
        Func<long?> GetMediaId,
        Func<ObservableCollection<FolderViewItem>> GetFolderItems,
        Func<ImageDisplayRange> GetEffectiveViewportRange,
        Func<int> GetDecodeWidth,
        Func<bool> GetIsDisposed,
        Func<long?> GetPreferredVirtualDetailFolderId,
        Func<string?> GetPreferredDetailFolderPath,
        Func<bool> GetDetailsPaneIsFolder,
        Func<string?> GetDetailsPaneCurrentPath,
        Action QueueDetailsSelectionRefresh,
        Func<BrowseLocation?, BrowseLocation?, bool> SameLocation,
        Func<bool> GetCanUseNavigationShortcuts,
        Func<string, FolderTreeNode?> FindImportedRoot,
        Func<IReadOnlyList<FolderTreeNode>> GetBreadcrumbs,
        Func<BrowseLocation, FolderNavigationRequest, CancellationToken, Task> NavigateToLocationCoreAsync,
        Func<CancellationToken, Task> RefreshFolderItemsAsync,
        Func<bool, Task> RefreshVirtualLocationAsync,
        Func<IReadOnlyList<long>, Task> NavigateAfterVirtualFolderDeletionAsync,
        Action<string> SetStatusText,
        Action InvalidatePageCache,
        Action InvalidateFileSortSnapshot)
    {
        public static HostCallbacks Default { get; } = new(
            () => [], _ => { }, () => null, _ => { }, () => string.Empty, _ => { },
            () => null, _ => { }, () => false, () => null, () => [], () => default,
            () => 160, () => false, () => null, () => null, () => false, () => null,
            () => { }, Equals, () => false, _ => null, () => Array.Empty<FolderTreeNode>(),
            (_, _, _) => Task.CompletedTask, _ => Task.CompletedTask, _ => Task.CompletedTask,
            _ => Task.CompletedTask, _ => { }, () => { }, () => { });
    }

    public FolderSidebarViewModel(
        IFolderRepository? folderRepo = null,
        IImageMetaRepository? metaRepo = null,
        IThumbnailCacheService? thumbCache = null,
        IDispatcher? dispatcher = null,
        IVirtualFolderRepository? virtualFolderRepository = null,
        IFolderTreeCacheService? folderTreeCacheService = null,
        IFolderDetailsService? folderDetailsService = null,
        IMediaRelinkService? mediaRelinkService = null,
        IPhysicalFolderSearchService? physicalFolderSearchService = null)
    {
        _folderRepo = folderRepo!;
        _metaRepo = metaRepo!;
        _thumbCache = thumbCache!;
        _dispatcher = dispatcher!;
        VirtualFolderRepository = virtualFolderRepository;
        FolderTreeCache = folderTreeCacheService;
        FolderDetailsService = folderDetailsService;
        MediaRelinkService = mediaRelinkService;
        _physicalFolderSearch = physicalFolderSearchService;

        _flattenedFolderTreeSource = new FlattenedTreeSource<FolderTreeNode>(
            node => node.Children,
            node => node.IsExpanded,
            node => node.Depth,
            (node, depth) => node.Depth = depth,
            FolderTreeNode.IsPlaceholderNode);
        _flattenedVirtualFolderTreeSource = new FlattenedTreeSource<VirtualFolderTreeNode>(
            node => node.Children,
            node => node.IsExpanded,
            node => node.Depth,
            (node, depth) => node.Depth = depth,
            node => node.IsPlaceholder,
            EnsureVirtualNodeChildrenSafe);
        _folderTreeIndex = new FolderTreeIndex(FolderTreeCache, _flattenedFolderTreeSource);
        _flattenedVirtualFolderTreeSource.SetRoots(VirtualFolderTree);
        Search = new SidebarSearchViewModel(
            _physicalFolderSearch,
            VirtualFolderRepository,
            _dispatcher,
            GetPhysicalSearchRoots,
            path => _sidebar != null ? _sidebar.SelectFolderSuggestionByPathAsync(path) : Task.CompletedTask,
            id => _navigateToVirtualFolderAsync(id));
    }

    public IFolderRepository FolderRepository => _folderRepo;
    public IVirtualFolderRepository? VirtualFolderRepository { get; }
    public IMediaRelinkService? MediaRelinkService { get; }
    internal IFolderDetailsService? FolderDetailsService { get; }
    internal IFolderTreeCacheService? FolderTreeCache { get; }

    public ObservableCollection<VirtualFolderTreeNode> VirtualFolderTree { get; } =
        new BatchObservableCollection<VirtualFolderTreeNode>();
    public BatchObservableCollection<FolderTreeNode> FlattenedFolderTree => _flattenedFolderTreeSource.VisibleNodes;
    public BatchObservableCollection<VirtualFolderTreeNode> FlattenedVirtualFolderTree => _flattenedVirtualFolderTreeSource.VisibleNodes;
    public SidebarSearchViewModel Search { get; }

    internal FolderTreeIndex TreeIndex => _folderTreeIndex;
    internal FolderCardCountCoordinator CardCounts => _cardCounts!;
    internal FolderTreeSyncCoordinator TreeSync => _treeSync!;
    internal FolderSidebarCoordinator Sidebar => _sidebar!;
    internal FolderCoverCoordinator Covers => _covers!;
    internal FolderNavigationHistoryCoordinator History => _history!;

    internal void AttachHost(
        Func<ObservableCollection<FolderTreeNode>> getFolderTree,
        Action<ObservableCollection<FolderTreeNode>> setFolderTree,
        Func<FolderTreeNode?> getSelectedFolderNode,
        Action<FolderTreeNode?> setSelectedFolderNode,
        Func<string> getCurrentFolder,
        Action<string> setCurrentFolder,
        Func<BrowseLocation?> getCurrentLocation,
        Action<BrowseLocation> setCurrentLocation,
        Func<long, Task> navigateToVirtualFolderAsync,
        Action<bool> setIsProgrammaticFolderSelection,
        Action<string> setStatusText,
        Action beginFolderViewRequest,
        Action<string> beginFolderWorkScope,
        Action stopWatchingCurrentFolder,
        Action clearDisplayedImages,
        Action<List<string>> publishAllFiles,
        Func<string, Task> loadFolderAsync,
        Func<Task> saveSettingsAsync,
        Action clearSearchHighlight,
        Action notifyWorkspaceTitleChanged,
        Action<FolderTreeNode> requestTreeScrollToNode,
        Func<int> getFolderItemsRequestVersion,
        Func<ObservableCollection<FolderViewItem>> getFolderItems,
        Func<ImageDisplayRange> getEffectiveViewportRange,
        Func<int> getDecodeWidth,
        Func<bool> getIsDisposed,
        Func<long?> getPreferredVirtualDetailFolderId,
        Func<string?> getPreferredDetailFolderPath,
        Func<bool> getDetailsPaneIsFolder,
        Func<string?> getDetailsPaneCurrentPath,
        Action queueDetailsSelectionRefresh,
        Func<BrowseLocation?, BrowseLocation?, bool> sameLocation,
        Func<bool> getCanUseNavigationShortcuts,
        Func<string, FolderTreeNode?> findImportedRoot,
        Func<IReadOnlyList<FolderTreeNode>> getBreadcrumbs,
        Func<BrowseLocation, FolderNavigationRequest, CancellationToken, Task> navigateToLocationCoreAsync,
        Func<CancellationToken, Task> refreshFolderItemsAsync,
        Func<bool> getIsVirtualLocation,
        Func<bool, Task> refreshVirtualLocationAsync,
        Func<IReadOnlyList<long>, Task> navigateAfterVirtualFolderDeletionAsync,
        Func<string, long?> getMediaIdByPath,
        Action invalidatePageCache,
        Action invalidateFileSortSnapshot)
    {
        _folderTreeIndex.Attach(getFolderTree());
        _host = new HostCallbacks(
            getFolderTree, setFolderTree, getSelectedFolderNode, setSelectedFolderNode,
            getCurrentFolder, setCurrentFolder, getCurrentLocation, setCurrentLocation,
            getIsVirtualLocation, () => null, getFolderItems, getEffectiveViewportRange,
            getDecodeWidth, getIsDisposed, getPreferredVirtualDetailFolderId,
            getPreferredDetailFolderPath, getDetailsPaneIsFolder, getDetailsPaneCurrentPath,
            queueDetailsSelectionRefresh, sameLocation, getCanUseNavigationShortcuts,
            findImportedRoot, getBreadcrumbs, navigateToLocationCoreAsync,
            refreshFolderItemsAsync, refreshVirtualLocationAsync,
            navigateAfterVirtualFolderDeletionAsync, setStatusText, invalidatePageCache, invalidateFileSortSnapshot);
        _getMediaIdByPath = getMediaIdByPath;
        _navigateToVirtualFolderAsync = navigateToVirtualFolderAsync;

        _cardCounts = new FolderCardCountCoordinator(
            _dispatcher, () => VirtualFolderRepository, getFolderItemsRequestVersion, getEffectiveViewportRange);
        _treeSync = new FolderTreeSyncCoordinator(
            FolderTreeCache, _physicalFolderSearch, _folderTreeIndex, getFolderTree, _folderTreeIndex.FindByPath,
            refreshFolderItemsAsync, () => _sidebar!.RefreshFolderTreeAsync());
        _sidebar = new FolderSidebarCoordinator(
            _folderRepo, _metaRepo, _thumbCache, FolderTreeCache, _physicalFolderSearch, _folderTreeIndex, _dispatcher,
            getFolderTree, setFolderTree, getSelectedFolderNode, setSelectedFolderNode,
            getCurrentFolder, setCurrentFolder,
            setIsProgrammaticFolderSelection, setStatusText, beginFolderViewRequest,
            beginFolderWorkScope, stopWatchingCurrentFolder, clearDisplayedImages, publishAllFiles,
            loadFolderAsync, saveSettingsAsync, clearSearchHighlight, notifyWorkspaceTitleChanged,
            requestTreeScrollToNode);
        _covers = new FolderCoverCoordinator(
            _thumbCache, _dispatcher, () => VirtualFolderRepository, getCurrentLocation,
            getFolderItems, getEffectiveViewportRange, getDecodeWidth, getIsDisposed,
            getPreferredVirtualDetailFolderId, getPreferredDetailFolderPath,
            getDetailsPaneIsFolder, getDetailsPaneCurrentPath, queueDetailsSelectionRefresh, sameLocation);
        _history = new FolderNavigationHistoryCoordinator(
            getCurrentLocation, setCurrentFolder, setCurrentLocation,
            getCanUseNavigationShortcuts, findImportedRoot, getBreadcrumbs,
            navigateToLocationCoreAsync, setStatusText, sameLocation);
    }

    private Func<string, long?> _getMediaIdByPath = _ => null;

    public Task FlushTreeCacheAsync() => FolderTreeCache?.FlushAsync() ?? Task.CompletedTask;

    public void CancelSearchTasks() => Search.CancelPendingSearches();

    private IReadOnlyList<PhysicalFolderSearchRoot> GetPhysicalSearchRoots()
    {
        var tree = _host.GetFolderTree();
        if (tree == null || tree.Count == 0)
            return Array.Empty<PhysicalFolderSearchRoot>();

        return tree
            .Where(n => !string.IsNullOrWhiteSpace(n.Path))
            .Select(n => new PhysicalFolderSearchRoot(n.Path, n.DisplayName, n.Alias))
            .ToArray();
    }

    private async void EnsureVirtualNodeChildrenSafe(VirtualFolderTreeNode node)
    {
        if (node.Id <= 0 || VirtualFolderRepository is not { } repository) return;
        try { await node.EnsureChildrenAsync(repository); }
        catch (Exception ex) { AppLogger.Warn($"加载子合集失败：{ex.Message}"); }
    }

    public async Task RefreshVirtualFolderTreeAsync(CancellationToken ct = default)
    {
        if (VirtualFolderRepository is not { } repository) return;
        var version = ++_virtualTreeVersion;
        var expanded = new HashSet<long>();
        var oldNodes = new Stack<VirtualFolderTreeNode>(VirtualFolderTree);
        while (oldNodes.TryPop(out var node))
        {
            if (node.IsExpanded) expanded.Add(node.Id);
            foreach (var child in node.Children) oldNodes.Push(child);
        }

        var roots = (await repository.GetChildrenAsync(null, ct)).Select(folder => new VirtualFolderTreeNode(folder)).ToArray();
        var nodes = new Stack<VirtualFolderTreeNode>(roots);
        while (nodes.TryPop(out var node))
        {
            if (version != _virtualTreeVersion) return;
            ct.ThrowIfCancellationRequested();
            if (!expanded.Contains(node.Id)) continue;
            await node.EnsureChildrenAsync(repository, ct);
            node.IsExpanded = node.Children.Count > 0;
            foreach (var child in node.Children) nodes.Push(child);
        }

        ct.ThrowIfCancellationRequested();
        if (version != _virtualTreeVersion) return;
        ((BatchObservableCollection<VirtualFolderTreeNode>)VirtualFolderTree).ReplaceAll(roots);
        OnPropertyChanged(nameof(VirtualFolderTree));
    }

    public async Task AddToVirtualFolderAsync(long targetFolderId, IReadOnlyCollection<MediaReference> selection,
        CancellationToken ct = default)
    {
        if (selection.Count == 0) return;
        if (_addingToVirtualFolder) throw new InvalidOperationException("正在添加媒体，请等待当前操作完成。");
        var repository = RequireVirtualFolderRepository();
        _addingToVirtualFolder = true;
        try
        {
            var result = await repository.AddMembersAsync(targetFolderId, selection, ct);
            await RefreshAfterVirtualMembershipChangeAsync($"已新增 {result.AddedCount} 条关联，已有 {result.ExistingCount} 条。");
        }
        finally { _addingToVirtualFolder = false; }
    }

    internal async Task<VirtualFolderInfo> CreateVirtualFolderAsync(long? parentId, string name, CancellationToken ct = default)
    {
        var created = await RequireVirtualFolderRepository().CreateAsync(parentId, name, ct);
        await RefreshAfterVirtualTreeChangeAsync($"已创建合集「{created.Name}」。");
        return created;
    }

    internal async Task RenameVirtualFolderAsync(long id, string name, CancellationToken ct = default)
    {
        await RequireVirtualFolderRepository().RenameAsync(id, name, ct);
        await RefreshAfterVirtualTreeChangeAsync("已重命名合集。");
    }

    internal async Task DeleteVirtualFolderAsync(long id, string token, IReadOnlyList<long> ancestorIds,
        CancellationToken ct = default)
    {
        var repository = RequireVirtualFolderRepository();
        await repository.DeleteSubtreeAsync(id, token, ct);
        await RefreshAfterVirtualTreeChangeAsync("已删除合集及其中的关联，源文件已保留。", async () =>
        {
            if (_host.GetCurrentLocation()?.VirtualFolderId is { } currentId && await repository.GetByIdAsync(currentId) == null
                && _host.GetCurrentLocation()?.VirtualFolderId == currentId)
                await _host.NavigateAfterVirtualFolderDeletionAsync(ancestorIds);
        });
    }

    internal async Task RemoveVirtualMembershipsAsync(long rootId, bool recursive,
        IReadOnlyCollection<VirtualFolderMembership> memberships, CancellationToken ct = default)
    {
        var removed = await RequireVirtualFolderRepository().RemoveMembersAsync(rootId, recursive, memberships, ct);
        await RefreshAfterVirtualMembershipChangeAsync($"已移出 {removed} 条关联，源文件已保留。");
    }

    public async Task<IReadOnlyList<MediaReference>> ResolveMediaReferencesAsync(
        IEnumerable<string> paths, CancellationToken ct = default)
    {
        var selected = paths.Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        ct.ThrowIfCancellationRequested();
        var result = selected.Select(path => new MediaReference(_getMediaIdByPath(path), path)).ToArray();
        var unresolved = result.Where(item => item.ImageMetaId is null).Select(item => item.FilePath).ToList();
        if (unresolved.Count > 0)
        {
            var ids = await Task.Run(() => _metaRepo.GetIdsByPathsAsync(unresolved), ct);
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < result.Length; i++)
                if (result[i].ImageMetaId is null && ids.TryGetValue(result[i].FilePath, out var id))
                    result[i] = result[i] with { ImageMetaId = id };
        }

        return result;
    }

    public async Task RelinkVirtualMediaAsync(long mediaId, string expectedOldPath, string newPath,
        CancellationToken ct = default)
    {
        var service = MediaRelinkService ?? throw new InvalidOperationException("媒体重新定位服务不可用。");
        var result = await service.RelinkAsync(new(mediaId, expectedOldPath, newPath), ct);
        FolderDetailsService?.Invalidate(result.OldPath);
        FolderDetailsService?.Invalidate(result.NewPath);
        _host.InvalidatePageCache();
        _host.InvalidateFileSortSnapshot();
        if (_host.GetIsVirtualLocation()) await _host.RefreshVirtualLocationAsync(true);
        await RefreshVirtualFolderTreeAsync();
        _host.SetStatusText($"已重新定位：{Path.GetFileName(result.NewPath)}");
    }

    internal static string DescribeVirtualFolderError(Exception ex) => ex switch
    {
        VirtualFolderOperationException { Code: VirtualFolderError.InvalidName } => "请输入有效的合集名称。名称不能仅含空白或包含斜杠、控制字符。",
        VirtualFolderOperationException { Code: VirtualFolderError.DuplicateName } => "同级已有同名合集。",
        VirtualFolderOperationException { Code: VirtualFolderError.FolderNotFound } => "合集已删除或无法找到。",
        VirtualFolderOperationException { Code: VirtualFolderError.ScopeChanged } => "操作范围已变化，请重新确认。",
        VirtualFolderOperationException { Code: VirtualFolderError.IdentityConflict } => "所选路径已属于另一条媒体记录。",
        _ => ex.Message
    };

    private IVirtualFolderRepository RequireVirtualFolderRepository() => VirtualFolderRepository ??
        throw new InvalidOperationException("合集当前不可用。");

    private async Task RefreshAfterVirtualMembershipChangeAsync(string successMessage)
    {
        try
        {
            if (_host.GetIsVirtualLocation()) await _host.RefreshVirtualLocationAsync(true);
            _host.SetStatusText(successMessage);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"合集关系已保存，刷新失败：{ex}");
            _host.SetStatusText($"{successMessage} 刷新失败，可手动刷新。");
        }
    }

    private async Task RefreshAfterVirtualTreeChangeAsync(string successMessage, Func<Task>? beforeRefresh = null)
    {
        try
        {
            if (beforeRefresh != null) await beforeRefresh();
            await RefreshVirtualFolderTreeAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Error($"合集结构已保存，刷新失败：{ex}");
            successMessage += " 侧栏刷新失败。";
        }

        await RefreshAfterVirtualMembershipChangeAsync(successMessage);
    }
}
