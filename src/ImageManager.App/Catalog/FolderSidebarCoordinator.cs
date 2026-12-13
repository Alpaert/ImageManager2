using System.Collections.ObjectModel;
using System.IO;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Services;

namespace ImageManager.App.Catalog;

/// <summary>
/// 文件夹侧栏目录树增删归档、重定位、建议跳转与逐级展开高亮协作者。
/// </summary>
internal sealed class FolderSidebarCoordinator
{
    private readonly IFolderRepository _folderRepo;
    private readonly IImageMetaRepository _metaRepo;
    private readonly IThumbnailCacheService _thumbCache;
    private readonly IFolderTreeCacheService? _folderTreeCache;
    private readonly IPhysicalFolderSearchService? _physicalFolderSearch;
    private readonly FolderTreeIndex _folderTreeIndex;
    private readonly IDispatcher _dispatcher;
    private readonly Func<ObservableCollection<FolderTreeNode>> _getFolderTree;
    private readonly Action<ObservableCollection<FolderTreeNode>> _setFolderTree;
    private readonly Func<FolderTreeNode?> _getSelectedFolderNode;
    private readonly Action<FolderTreeNode?> _setSelectedFolderNode;
    private readonly Func<string> _getCurrentFolder;
    private readonly Action<string> _setCurrentFolder;
    private readonly Action<bool> _setIsProgrammaticFolderSelection;
    private readonly Action<string> _setStatusText;
    private readonly Action _beginFolderViewRequest;
    private readonly Action<string> _beginFolderWorkScope;
    private readonly Action _stopWatchingCurrentFolder;
    private readonly Action _clearDisplayedImages;
    private readonly Action<List<string>> _publishAllFiles;
    private readonly Func<string, Task> _loadFolderAsync;
    private readonly Func<Task> _saveSettingsAsync;
    private readonly Action _clearSearchHighlight;
    private readonly Action _notifyWorkspaceTitleChanged;
    private readonly Action<FolderTreeNode> _requestTreeScrollToNode;

    public FolderSidebarCoordinator(
        IFolderRepository folderRepo,
        IImageMetaRepository metaRepo,
        IThumbnailCacheService thumbCache,
        IFolderTreeCacheService? folderTreeCache,
        IPhysicalFolderSearchService? physicalFolderSearch,
        FolderTreeIndex folderTreeIndex,
        IDispatcher dispatcher,
        Func<ObservableCollection<FolderTreeNode>> getFolderTree,
        Action<ObservableCollection<FolderTreeNode>> setFolderTree,
        Func<FolderTreeNode?> getSelectedFolderNode,
        Action<FolderTreeNode?> setSelectedFolderNode,
        Func<string> getCurrentFolder,
        Action<string> setCurrentFolder,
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
        Action<FolderTreeNode> requestTreeScrollToNode)
    {
        _folderRepo = folderRepo;
        _metaRepo = metaRepo;
        _thumbCache = thumbCache;
        _folderTreeCache = folderTreeCache;
        _physicalFolderSearch = physicalFolderSearch;
        _folderTreeIndex = folderTreeIndex;
        _dispatcher = dispatcher;
        _getFolderTree = getFolderTree;
        _setFolderTree = setFolderTree;
        _getSelectedFolderNode = getSelectedFolderNode;
        _setSelectedFolderNode = setSelectedFolderNode;
        _getCurrentFolder = getCurrentFolder;
        _setCurrentFolder = setCurrentFolder;
        _setIsProgrammaticFolderSelection = setIsProgrammaticFolderSelection;
        _setStatusText = setStatusText;
        _beginFolderViewRequest = beginFolderViewRequest;
        _beginFolderWorkScope = beginFolderWorkScope;
        _stopWatchingCurrentFolder = stopWatchingCurrentFolder;
        _clearDisplayedImages = clearDisplayedImages;
        _publishAllFiles = publishAllFiles;
        _loadFolderAsync = loadFolderAsync;
        _saveSettingsAsync = saveSettingsAsync;
        _clearSearchHighlight = clearSearchHighlight;
        _notifyWorkspaceTitleChanged = notifyWorkspaceTitleChanged;
        _requestTreeScrollToNode = requestTreeScrollToNode;
    }

    public async Task AddFolderAsync(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return;

        await _folderRepo.AddAsync(folderPath);
        var info = await _folderRepo.GetByPathAsync(folderPath);
        var folderTree = _getFolderTree();
        if (info != null && folderTree.All(f => !string.Equals(f.Path, folderPath, StringComparison.OrdinalIgnoreCase)))
        {
            var node = _folderTreeIndex.CreateRootNode(info);
            await node.EnsureExpanderVisibleAsync();
            folderTree.Add(node);
            _physicalFolderSearch?.InvalidatePath(folderPath, includeDescendants: true);
        }

        await _saveSettingsAsync();
    }

    public async Task RemoveFolderAsync()
    {
        var folder = _getSelectedFolderNode();
        if (folder == null)
            return;

        if (folder.DbId > 0 || !string.IsNullOrEmpty(folder.Path))
        {
            var folderDbId = folder.DbId;
            var folderPath = folder.Path;
            try
            {
                await Task.Run(async () =>
                {
                    IReadOnlyList<string> pathsToInvalidate;
                    if (folderDbId > 0)
                    {
                        pathsToInvalidate = await _metaRepo.GetFilePathsByFolderIdAsync(folderDbId).ConfigureAwait(false) ?? [];
                        var unlinked = await _metaRepo.UnlinkFolderIdAsync(folderDbId).ConfigureAwait(false);
                        AppLogger.Info($"RemoveFolder unlink folderId={folderDbId} path={folderPath} count={unlinked}");
                    }
                    else
                    {
                        var sortMetas = await _metaRepo.GetSortMetadataByFolderAsync(folderPath, recursive: true).ConfigureAwait(false) ?? [];
                        pathsToInvalidate = sortMetas.Select(m => m.FilePath).ToArray();
                    }

                    foreach (var path in pathsToInvalidate)
                        _thumbCache.InvalidateThumbnail(path);
                });
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"RemoveFolder cleanup metadata/thumbnail failed: {folder.Path} | {ex.Message}");
            }
        }

        if (_folderTreeCache != null && !string.IsNullOrWhiteSpace(folder.Path))
            await _folderTreeCache.InvalidateAsync(folder.Path, includeDescendants: true);
        _physicalFolderSearch?.InvalidatePath(folder.Path, includeDescendants: true);

        await _folderRepo.RemoveAsync(folder.Path);
        _getFolderTree().Remove(folder);
        await _saveSettingsAsync();
    }

    public async Task ArchiveFolderAsync()
    {
        var folder = _getSelectedFolderNode();
        if (folder == null || folder.DbId <= 0)
            return;

        await _folderRepo.SetArchivedAsync(folder.DbId, true);
        if (_folderTreeCache != null && !string.IsNullOrWhiteSpace(folder.Path))
            await _folderTreeCache.InvalidateAsync(folder.Path, includeDescendants: true);
        _physicalFolderSearch?.InvalidatePath(folder.Path, includeDescendants: true);

        if (string.Equals(_getCurrentFolder(), folder.Path, StringComparison.OrdinalIgnoreCase))
        {
            _beginFolderViewRequest();
            _beginFolderWorkScope(string.Empty);
            _stopWatchingCurrentFolder();
            _setCurrentFolder(string.Empty);
            _clearDisplayedImages();
            _publishAllFiles(new List<string>());
            _setStatusText("文件夹已归档");
        }

        _getFolderTree().Remove(folder);
        _setSelectedFolderNode(null);
        await _saveSettingsAsync();
    }

    public async Task RefreshFolderTreeAsync()
    {
        var folders = await _folderRepo.GetAllAsync();
        var nodes = folders.Where(f => !f.IsArchived).Select(_folderTreeIndex.CreateRootNode).ToList();
        await Task.WhenAll(nodes.Select(n => n.EnsureExpanderVisibleAsync()));
        _setFolderTree(new ObservableCollection<FolderTreeNode>(nodes));
    }

    public Task SelectFolderSuggestionAsync(FolderTreeNode folder) =>
        SelectFolderSuggestionByPathAsync(folder.Path);

    public async Task SelectFolderSuggestionByPathAsync(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            return;

        var resolvedNode = await ExpandAndHighlightFolderAsync(folderPath, syncSelection: true);

        if (!Directory.Exists(folderPath))
        {
            _setStatusText($"文件夹路径已变更: {folderPath}");
            return;
        }

        var targetPath = resolvedNode?.Path ?? folderPath;
        _setIsProgrammaticFolderSelection(true);
        try
        {
            if (resolvedNode != null)
                _setSelectedFolderNode(resolvedNode);
            await _loadFolderAsync(targetPath);
            await _saveSettingsAsync();
        }
        finally
        {
            _setIsProgrammaticFolderSelection(false);
        }
    }

    public async Task UpdateFolderAliasAsync(string folderPath, string? alias)
    {
        await _folderRepo.UpdateAliasAsync(folderPath, alias);
        var node = _folderTreeIndex.FindByPath(folderPath);
        if (node != null)
        {
            node.Alias = alias;
            node.DisplayName = alias ?? Path.GetFileName(folderPath.TrimEnd('\\', '/'));
            if (string.Equals(
                    FolderContentOperations.NormalizeComparisonPath(folderPath),
                    FolderContentOperations.NormalizeComparisonPath(_getCurrentFolder()),
                    StringComparison.OrdinalIgnoreCase))
            {
                _notifyWorkspaceTitleChanged();
            }
        }
    }

    public async Task RelocateFolderAsync(long folderId, string newFolderPath)
    {
        await _folderRepo.RelocateFolderAsync(folderId, newFolderPath);
        var node = _folderTreeIndex.FindByPath(newFolderPath) ?? FindNodeByDbId(_getFolderTree(), folderId);
        if (node != null)
        {
            if (_folderTreeCache != null && !string.IsNullOrWhiteSpace(node.Path))
                await _folderTreeCache.InvalidateAsync(node.Path, includeDescendants: true);
            _physicalFolderSearch?.InvalidatePath(node.Path, includeDescendants: true);
            node.Path = newFolderPath;
            _physicalFolderSearch?.InvalidatePath(newFolderPath, includeDescendants: true);
            _folderTreeIndex.Rebuild();
        }
    }

    public async Task SelectFolderAsync(FolderTreeNode? folder)
    {
        if (folder == null)
            return;

        if (!Directory.Exists(folder.Path))
        {
            if (folder.DbId <= 0)
            {
                await SyncParentAfterMissingChildAsync(folder.Path);
                _setStatusText($"文件夹已不存在: {folder.DisplayName}");
            }
            else
            {
                _setStatusText($"文件夹路径已变更: {folder.Path}");
            }

            return;
        }

        _setSelectedFolderNode(folder);
        await _loadFolderAsync(folder.Path);
        await _saveSettingsAsync();
    }

    public async Task<FolderTreeNode?> ExpandAndHighlightFolderAsync(
        string targetPath,
        bool syncSelection = false,
        bool forceScroll = false,
        Func<bool>? isCurrent = null)
    {
        targetPath = FolderContentOperations.NormalizeComparisonPath(targetPath);
        if (isCurrent?.Invoke() == false)
            return null;

        _clearSearchHighlight();

        var parts = BuildHierarchyParts(targetPath);
        if (parts.Count == 0)
        {
            _setStatusText("路径解析失败");
            return null;
        }

        var folderTree = _getFolderTree();
        FolderTreeNode? rootNode = null;
        var startIdx = -1;
        for (var i = 0; i < parts.Count; i++)
        {
            var normalizedPart = FolderContentOperations.NormalizeComparisonPath(parts[i]);
            rootNode = folderTree.FirstOrDefault(n =>
                string.Equals(FolderContentOperations.NormalizeComparisonPath(n.Path), normalizedPart, StringComparison.OrdinalIgnoreCase));
            if (rootNode != null)
            {
                startIdx = i;
                break;
            }
        }

        if (rootNode == null || startIdx < 0)
        {
            var availableRoots = string.Join(", ", folderTree.Select(n => $"[{FolderContentOperations.NormalizeComparisonPath(n.Path)}]"));
            var attemptedPaths = string.Join(", ", parts.Select(p => $"[{FolderContentOperations.NormalizeComparisonPath(p)}]"));
            _setStatusText($"无法找到根节点。尝试: {attemptedPaths}；可用根节点: {availableRoots}");
            return null;
        }

        var currentNode = rootNode;
        for (var i = startIdx + 1; i < parts.Count; i++)
        {
            var targetPathAtLevel = parts[i];
            if (!await EnsureNodeExpandedAndLoadedAsync(currentNode, isCurrent))
                return null;

            var normalizedLevel = FolderContentOperations.NormalizeComparisonPath(targetPathAtLevel);
            var nextNode = currentNode.Children.FirstOrDefault(child =>
                string.Equals(FolderContentOperations.NormalizeComparisonPath(child.Path), normalizedLevel, StringComparison.OrdinalIgnoreCase));

            if (nextNode == null && Directory.Exists(targetPathAtLevel))
            {
                var liveDirs = await EnumerateSubdirectoriesSafeAsync(currentNode.Path);
                if (isCurrent?.Invoke() == false)
                    return null;
                await currentNode.SyncWithDirectoriesAsync(liveDirs);
                if (isCurrent?.Invoke() == false)
                    return null;

                nextNode = currentNode.Children.FirstOrDefault(child =>
                    string.Equals(FolderContentOperations.NormalizeComparisonPath(child.Path), normalizedLevel, StringComparison.OrdinalIgnoreCase));
            }

            if (nextNode == null)
            {
                _setStatusText($"无法展开到 {Path.GetFileName(targetPathAtLevel)}");
                return null;
            }

            currentNode = nextNode;
        }

        currentNode.IsSearchHighlight = true;
        _folderTreeIndex.MarkHighlight(currentNode);

        if (syncSelection)
        {
            _setIsProgrammaticFolderSelection(true);
            try
            {
                _setSelectedFolderNode(currentNode);
            }
            finally
            {
                _setIsProgrammaticFolderSelection(false);
            }
        }

        if (forceScroll || syncSelection)
            await _dispatcher.InvokeAsync(() => _requestTreeScrollToNode(currentNode));

        return currentNode;
    }

    private async Task SyncParentAfterMissingChildAsync(string missingChildPath)
    {
        var normalized = FolderContentOperations.NormalizeComparisonPath(missingChildPath);
        var parentPath = Path.GetDirectoryName(normalized);
        if (string.IsNullOrWhiteSpace(parentPath))
            return;

        if (_folderTreeCache != null)
            await _folderTreeCache.InvalidateAsync(normalized, includeDescendants: true);
        _physicalFolderSearch?.InvalidatePath(normalized, includeDescendants: true);

        var parentNode = _folderTreeIndex.FindByPath(parentPath);
        if (parentNode == null)
            return;

        var liveDirs = await EnumerateSubdirectoriesSafeAsync(parentPath);
        await parentNode.SyncWithDirectoriesAsync(liveDirs);
    }

    private static async Task<bool> EnsureNodeExpandedAndLoadedAsync(FolderTreeNode node, Func<bool>? isCurrent)
    {
        if (!node.IsExpanded)
        {
            node.IsExpanded = true;
            if (node.LoadTask != null)
                await node.LoadTask;
        }
        else if (!node.ChildrenLoaded)
        {
            if (node.LoadTask == null)
            {
                node.IsExpanded = false;
                await Task.Delay(1);
                node.IsExpanded = true;
            }

            if (node.LoadTask != null)
                await node.LoadTask;
        }
        else if (node.LoadTask != null && !node.LoadTask.IsCompleted)
        {
            await node.LoadTask;
        }

        return isCurrent?.Invoke() != false;
    }

    private static List<string> BuildHierarchyParts(string targetPath)
    {
        var parts = new List<string>();
        var current = targetPath;
        while (!string.IsNullOrEmpty(current))
        {
            parts.Insert(0, current);
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) ||
                string.Equals(
                    FolderContentOperations.NormalizeComparisonPath(parent),
                    FolderContentOperations.NormalizeComparisonPath(current),
                    StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = parent;
        }

        return parts;
    }

    private static Task<List<string>> EnumerateSubdirectoriesSafeAsync(string parentPath) => Task.Run(() =>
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
            AppLogger.Warn($"Enumerate directories failed: {parentPath} | {ex.Message}");
            return new List<string>();
        }
    });

    private static FolderTreeNode? FindNodeByDbId(IEnumerable<FolderTreeNode> nodes, long id)
    {
        foreach (var n in nodes)
        {
            if (n.DbId == id)
                return n;

            var found = FindNodeByDbId(n.Children, id);
            if (found != null)
                return found;
        }

        return null;
    }
}
