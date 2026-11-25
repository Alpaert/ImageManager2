using ImageManager.App.Models;
using ImageManager.App.ViewModels;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Services;

namespace ImageManager.App.Search;

/// <summary>
/// Navigates prev/next similarity search results, switching folders when needed and centering the viewport item.
/// </summary>
public sealed class SearchResultNavigator
{
    private readonly IDispatcher _dispatcher;
    private readonly Func<List<string>> _getResultNavigationFiles;
    private readonly Func<List<string>> _getActiveFileList;
    private readonly Func<bool> _getIsShowingSearchResult;
    private readonly Func<bool> _getShowAllSubfolders;
    private readonly Func<string> _getCurrentFolder;
    private readonly Func<int> _getCurrentPage;
    private readonly Func<ImageDisplayMode> _getDisplayMode;
    private readonly Func<int> _getPageSize;
    private readonly Action<string> _setStatusText;
    private readonly Func<object?> _beginFolderLocationRequest;
    private readonly Func<object?, bool> _isFolderLocationRequestCurrent;
    private readonly Func<string, bool, bool, Func<bool>, Task<FolderTreeNode?>> _expandAndHighlightFolderAsync;
    private readonly Func<string, List<string>, FolderTreeNode, object?, string, Func<bool>, Task<bool>> _switchFolderLightweightAsync;
    private readonly Func<int, Task> _showPageAsync;
    private readonly Action<IEnumerable<string>> _replaceSelectedFiles;
    private readonly Action _invokeScrollToSelected;
    private readonly Action _notifySearchResultInfoChanged;

    private int _currentResultIndex;
    private int _resultNavigationVersion;

    public SearchResultNavigator(
        IDispatcher dispatcher,
        Func<List<string>> getResultNavigationFiles,
        Func<List<string>> getActiveFileList,
        Func<bool> getIsShowingSearchResult,
        Func<bool> getShowAllSubfolders,
        Func<string> getCurrentFolder,
        Func<int> getCurrentPage,
        Func<ImageDisplayMode> getDisplayMode,
        Func<int> getPageSize,
        Action<string> setStatusText,
        Func<object?> beginFolderLocationRequest,
        Func<object?, bool> isFolderLocationRequestCurrent,
        Func<string, bool, bool, Func<bool>, Task<FolderTreeNode?>> expandAndHighlightFolderAsync,
        Func<string, List<string>, FolderTreeNode, object?, string, Func<bool>, Task<bool>> switchFolderLightweightAsync,
        Func<int, Task> showPageAsync,
        Action<IEnumerable<string>> replaceSelectedFiles,
        Action invokeScrollToSelected,
        Action notifySearchResultInfoChanged)
    {
        _dispatcher = dispatcher;
        _getResultNavigationFiles = getResultNavigationFiles;
        _getActiveFileList = getActiveFileList;
        _getIsShowingSearchResult = getIsShowingSearchResult;
        _getShowAllSubfolders = getShowAllSubfolders;
        _getCurrentFolder = getCurrentFolder;
        _getCurrentPage = getCurrentPage;
        _getDisplayMode = getDisplayMode;
        _getPageSize = getPageSize;
        _setStatusText = setStatusText;
        _beginFolderLocationRequest = beginFolderLocationRequest;
        _isFolderLocationRequestCurrent = isFolderLocationRequestCurrent;
        _expandAndHighlightFolderAsync = expandAndHighlightFolderAsync;
        _switchFolderLightweightAsync = switchFolderLightweightAsync;
        _showPageAsync = showPageAsync;
        _replaceSelectedFiles = replaceSelectedFiles;
        _invokeScrollToSelected = invokeScrollToSelected;
        _notifySearchResultInfoChanged = notifySearchResultInfoChanged;
    }

    public int CurrentResultIndex
    {
        get => _currentResultIndex;
        set => _currentResultIndex = value;
    }

    public void IncrementNavigationVersion() => Interlocked.Increment(ref _resultNavigationVersion);

    public string? CaptureSelectedResultPath()
    {
        var files = _getResultNavigationFiles();
        return _currentResultIndex >= 0 && _currentResultIndex < files.Count ? files[_currentResultIndex] : null;
    }

    public void ReconcileAfterDeletion(HashSet<string> deletedPaths, string? selectedResult, IReadOnlyList<string> remainingResults)
    {
        var preservedIndex = selectedResult is null
            ? -1
            : FindPathIndex(remainingResults, selectedResult);
        _currentResultIndex = preservedIndex >= 0
            ? preservedIndex
            : Math.Clamp(_currentResultIndex, 0, Math.Max(0, remainingResults.Count - 1));
        if (selectedResult is not null && deletedPaths.Contains(selectedResult))
            Interlocked.Increment(ref _resultNavigationVersion);
    }

    public async Task PrevResultAsync()
    {
        var total = _getResultNavigationFiles().Count;
        if (total == 0) return;
        _currentResultIndex = (_currentResultIndex - 1 + total) % total;
        await NavigateToResultAsync();
    }

    public async Task NextResultAsync()
    {
        var total = _getResultNavigationFiles().Count;
        if (total == 0) return;
        _currentResultIndex = (_currentResultIndex + 1) % total;
        await NavigateToResultAsync();
    }

    public async Task NavigateToResultAsync(bool forcePageReload = false)
    {
        var navigationVersion = Interlocked.Increment(ref _resultNavigationVersion);
        bool IsCurrentNavigation() => navigationVersion == Volatile.Read(ref _resultNavigationVersion);

        var files = _getResultNavigationFiles();
        if (files.Count == 0) return;

        var targetPath = files[_currentResultIndex];
        var targetDir = Path.GetDirectoryName(targetPath) ?? "";

        bool needSwitchFolder = !_getIsShowingSearchResult() && !_getShowAllSubfolders() &&
                                !string.Equals(_getCurrentFolder(), targetDir, StringComparison.OrdinalIgnoreCase);
        var folderNavigation = needSwitchFolder ? _beginFolderLocationRequest() : null;
        bool shouldScroll = _getShowAllSubfolders() || needSwitchFolder;

        var targetNode = await _expandAndHighlightFolderAsync(targetDir, false, shouldScroll, IsCurrentNavigation);
        if (!IsCurrentNavigation() || !_isFolderLocationRequestCurrent(folderNavigation)) return;
        if (targetNode == null) { _setStatusText("无法展开到目标文件夹"); return; }

        if (needSwitchFolder)
        {
            if (!Directory.Exists(targetDir)) { _setStatusText("目标文件夹不存在"); return; }

            var exts = FileTypeConstants.AllMediaExtensions;
            var folderFiles = await Task.Run(() =>
            {
                try
                {
                    return Directory.EnumerateFiles(targetDir, "*.*", SearchOption.TopDirectoryOnly)
                        .Where(f => exts.Contains(Path.GetExtension(f))).ToList();
                }
                catch (Exception ex) { AppLogger.Warn($"枚举结果目录失败: {targetDir}; {ex.Message}"); return new List<string>(); }
            });

            if (!IsCurrentNavigation() || !_isFolderLocationRequestCurrent(folderNavigation)) return;
            if (folderFiles.Count == 0) { _setStatusText("该文件夹内没有图片文件"); return; }

            if (!await _switchFolderLightweightAsync(targetDir, folderFiles, targetNode, folderNavigation, targetPath, IsCurrentNavigation))
                return;
            forcePageReload = true;
        }

        var indexInList = FindPathIndex(_getActiveFileList(), targetPath);
        if (indexInList < 0) { _setStatusText("目标图片不在当前列表中"); return; }

        int targetPage = indexInList / _getPageSize();
        if (forcePageReload || targetPage != _getCurrentPage())
        {
            await _showPageAsync(targetPage);
            if (!IsCurrentNavigation()) return;
        }

        await SelectAndScrollToImageAsync(targetPath, IsCurrentNavigation);
        if (!IsCurrentNavigation()) return;
        _notifySearchResultInfoChanged();
    }

    private async Task SelectAndScrollToImageAsync(string targetPath, Func<bool> isCurrent)
    {
        if (string.IsNullOrWhiteSpace(targetPath)) return;
        _replaceSelectedFiles(new[] { targetPath });
        if (_getDisplayMode() == ImageDisplayMode.Continuous)
        {
            await _dispatcher.InvokeAsync(_invokeScrollToSelected);
            return;
        }

        await Task.Delay(80);
        if (!isCurrent()) return;
        await _dispatcher.InvokeAsync(_invokeScrollToSelected);
        await Task.Delay(100);
    }

    private static int FindPathIndex(IReadOnlyList<string> paths, string targetPath)
    {
        for (var i = 0; i < paths.Count; i++)
            if (string.Equals(paths[i], targetPath, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }
}
