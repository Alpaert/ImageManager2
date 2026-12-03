using ImageManager.App.Helpers;
using ImageManager.App.Services;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.Catalog;

/// <summary>
/// Coordinates file/directory move, copy, deletion, and batch tag-clear operations with UI refresh synchronization.
/// </summary>
public sealed class MediaFileTransferCoordinator
{
    private readonly IMediaMoveService? _mediaMoveService;
    private readonly IImageMetaRepository _metaRepo;
    private readonly IThumbnailCacheService _thumbCache;
    private readonly IFolderDetailsService? _folderDetailsService;
    private readonly PageManager _pageManager;

    private readonly Func<string> _getCurrentFolder;
    private readonly Func<bool> _getShowAllSubfolders;
    private readonly Func<bool> _getIsShowingSearchResult;
    private readonly Func<bool> _getIsVirtualLocation;
    private readonly Action<string> _setStatusText;
    private readonly Action _suppressDeletedEvent;
    private readonly Action _restoreDeletedEvent;
    private readonly Func<HashSet<string>, Task> _removeFilesFromViewAsync;
    private readonly Func<Task> _refreshVirtualLocationAsync;
    private readonly Func<string, Task> _refreshCurrentFolderFromDiskAsync;
    private readonly Func<string, Task> _loadFolderPreserveCoverAsync;
    private readonly Func<string, string, Task> _handleLocalFolderMovedAsync;
    private readonly Func<IEnumerable<string>, Task> _refreshTagsAfterExternalWriteAsync;

    private readonly object _lock = new();
    private CancellationTokenSource? _mediaMoveCts;
    private CancellationTokenSource? _mediaCopyCts;
    private CancellationTokenSource? _mediaDeleteCts;

    public MediaFileTransferCoordinator(
        IMediaMoveService? mediaMoveService,
        IImageMetaRepository metaRepo,
        IThumbnailCacheService thumbCache,
        IFolderDetailsService? folderDetailsService,
        PageManager pageManager,
        Func<string> getCurrentFolder,
        Func<bool> getShowAllSubfolders,
        Func<bool> getIsShowingSearchResult,
        Func<bool> getIsVirtualLocation,
        Action<string> setStatusText,
        Action suppressDeletedEvent,
        Action restoreDeletedEvent,
        Func<HashSet<string>, Task> removeFilesFromViewAsync,
        Func<Task> refreshVirtualLocationAsync,
        Func<string, Task> refreshCurrentFolderFromDiskAsync,
        Func<string, Task> loadFolderPreserveCoverAsync,
        Func<string, string, Task> handleLocalFolderMovedAsync,
        Func<IEnumerable<string>, Task> refreshTagsAfterExternalWriteAsync)
    {
        _mediaMoveService = mediaMoveService;
        _metaRepo = metaRepo;
        _thumbCache = thumbCache;
        _folderDetailsService = folderDetailsService;
        _pageManager = pageManager;
        _getCurrentFolder = getCurrentFolder;
        _getShowAllSubfolders = getShowAllSubfolders;
        _getIsShowingSearchResult = getIsShowingSearchResult;
        _getIsVirtualLocation = getIsVirtualLocation;
        _setStatusText = setStatusText;
        _suppressDeletedEvent = suppressDeletedEvent;
        _restoreDeletedEvent = restoreDeletedEvent;
        _removeFilesFromViewAsync = removeFilesFromViewAsync;
        _refreshVirtualLocationAsync = refreshVirtualLocationAsync;
        _refreshCurrentFolderFromDiskAsync = refreshCurrentFolderFromDiskAsync;
        _loadFolderPreserveCoverAsync = loadFolderPreserveCoverAsync;
        _handleLocalFolderMovedAsync = handleLocalFolderMovedAsync;
        _refreshTagsAfterExternalWriteAsync = refreshTagsAfterExternalWriteAsync;
    }

    public void CancelAll()
    {
        lock (_lock)
        {
            CancelSafely(_mediaMoveCts);
            CancelSafely(_mediaCopyCts);
            CancelSafely(_mediaDeleteCts);
        }
    }

    public async Task MoveFilesAsync(IReadOnlyList<string> filePaths, string targetDir, CancellationToken ct = default)
    {
        if (filePaths == null || filePaths.Count == 0 || string.IsNullOrWhiteSpace(targetDir)) return;
        if (_mediaMoveService == null)
        {
            _setStatusText("文件移动服务不可用");
            return;
        }

        var cts = ReplaceCts(ref _mediaMoveCts, ct, out var token);
        _setStatusText("正在移动...");
        var progress = new CoalescingProgress<MediaMoveProgress>(p => _setStatusText($"正在移动文件 ({p.Processed}/{p.Total})..."));
        try
        {
            var result = await _mediaMoveService.MoveFilesAsync(new MediaMoveRequest(filePaths, targetDir), progress, cancellationToken: token);
            progress.Stop();
            var moved = result.Items.Where(item => item.Status == MediaMoveItemStatus.Success).ToArray();
            foreach (var item in moved)
            {
                _folderDetailsService?.Invalidate(item.SourcePath);
                if (item.TargetPath != null) _folderDetailsService?.Invalidate(item.TargetPath);
            }

            if (_getIsVirtualLocation())
            {
                _pageManager.InvalidateCache();
                await _refreshVirtualLocationAsync();
            }
            else
            {
                await _removeFilesFromViewAsync(moved.Select(item => item.SourcePath).ToHashSet(StringComparer.OrdinalIgnoreCase));
            }

            if (token.IsCancellationRequested)
            {
                _setStatusText("文件移动已取消");
                return;
            }

            var currentFolder = _getCurrentFolder();
            bool currentFolderAffected = !_getIsShowingSearchResult() && !string.IsNullOrWhiteSpace(currentFolder) &&
                (string.Equals(Path.GetFullPath(targetDir).TrimEnd('\\', '/'), Path.GetFullPath(currentFolder).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) ||
                 (_getShowAllSubfolders() && Path.GetFullPath(targetDir).StartsWith(Path.GetFullPath(currentFolder).TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));
            if (currentFolderAffected)
                await _refreshCurrentFolderFromDiskAsync("move");

            _setStatusText(MediaMoveResultFormatter.Format(result, targetDir));
        }
        catch (OperationCanceledException)
        {
            progress.Stop();
            _setStatusText("文件移动已取消");
        }
        catch (Exception ex)
        {
            progress.Stop();
            _setStatusText($"移动文件失败: {ex.Message}");
            AppLogger.Error($"Move files failed: {ex}");
        }
        finally
        {
            progress.Stop();
            ReleaseCts(ref _mediaMoveCts, cts);
        }
    }

    public async Task<MediaMoveItemResult> MoveDirectoryAsync(string sourceDir, string targetParentDir, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sourceDir) || string.IsNullOrWhiteSpace(targetParentDir))
            return new MediaMoveItemResult(sourceDir, null, MediaMoveItemStatus.Failed, "路径无效");

        if (_mediaMoveService == null)
        {
            _setStatusText("文件夹移动服务不可用");
            return new MediaMoveItemResult(sourceDir, null, MediaMoveItemStatus.Failed, "文件夹移动服务不可用");
        }

        var cts = ReplaceCts(ref _mediaMoveCts, ct, out var token);
        var dirName = Path.GetFileName(sourceDir.TrimEnd('\\', '/'));
        _setStatusText($"正在移动文件夹：{dirName}…");
        var progress = new CoalescingProgress<MediaMoveProgress>(p => _setStatusText($"{p.CurrentStage}：{dirName}"));

        try
        {
            _suppressDeletedEvent();
            var result = await _mediaMoveService.MoveDirectoryAsync(new DirectoryMoveRequest(sourceDir, targetParentDir), progress, token);
            progress.Stop();
            if (result.Status == MediaMoveItemStatus.Success)
            {
                await _handleLocalFolderMovedAsync(sourceDir, result.TargetPath ?? Path.Combine(targetParentDir, dirName));
                if (_getIsVirtualLocation()) await _refreshVirtualLocationAsync();
                else await _loadFolderPreserveCoverAsync(_getCurrentFolder());
                _setStatusText($"已移动文件夹到：{result.TargetPath ?? targetParentDir}");
            }
            else if (result.Status == MediaMoveItemStatus.Cancelled)
            {
                _setStatusText($"移动文件夹已取消：{dirName}");
            }
            else if (result.Status == MediaMoveItemStatus.CompensationFailed)
            {
                _setStatusText($"文件夹移动异常需人工核查：{result.Error ?? "目录状态不确定，请检查磁盘"}");
            }
            else
            {
                _setStatusText($"移动文件夹失败：{result.Error}");
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            progress.Stop();
            _setStatusText($"移动文件夹已取消：{dirName}");
            return new MediaMoveItemResult(sourceDir, null, MediaMoveItemStatus.Cancelled);
        }
        catch (Exception ex)
        {
            progress.Stop();
            _setStatusText($"移动文件夹失败: {ex.Message}");
            AppLogger.Error($"Move directory failed: {ex}");
            return new MediaMoveItemResult(sourceDir, null, MediaMoveItemStatus.Failed, ex.Message);
        }
        finally
        {
            progress.Stop();
            _restoreDeletedEvent();
            ReleaseCts(ref _mediaMoveCts, cts);
        }
    }

    public async Task CopyFilesAsync(IReadOnlyList<string> filePaths, string targetDir, CancellationToken ct = default)
    {
        if (filePaths == null || filePaths.Count == 0 || string.IsNullOrWhiteSpace(targetDir)) return;
        var cts = ReplaceCts(ref _mediaCopyCts, ct, out var token);
        _setStatusText("正在复制...");
        int success = 0, failed = 0;

        try
        {
            await Task.Run(() =>
            {
                Directory.CreateDirectory(targetDir);
                foreach (var filePath in filePaths)
                {
                    if (token.IsCancellationRequested) break;
                    if (!File.Exists(filePath)) continue;
                    try
                    {
                        var destPath = PathHelper.GetNonConflictingPath(Path.Combine(targetDir, Path.GetFileName(filePath)));
                        File.Copy(filePath, destPath);
                        Interlocked.Increment(ref success);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref failed);
                        AppLogger.Warn($"复制文件失败: {filePath}; {ex.Message}");
                    }
                }
            }, token);

            if (token.IsCancellationRequested)
            {
                _setStatusText("文件复制已取消");
                return;
            }

            var currentFolder = _getCurrentFolder();
            if (!string.IsNullOrWhiteSpace(currentFolder) &&
                string.Equals(Path.GetFullPath(targetDir).TrimEnd('\\', '/'), Path.GetFullPath(currentFolder).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            {
                await _loadFolderPreserveCoverAsync(currentFolder);
            }

            _setStatusText(failed == 0
                ? $"已复制 {success} 个文件到: {targetDir}"
                : $"已复制 {success} 个文件，失败 {failed} 个到: {targetDir}");
        }
        catch (OperationCanceledException)
        {
            _setStatusText("文件复制已取消");
        }
        catch (Exception ex)
        {
            _setStatusText($"复制文件失败: {ex.Message}");
            AppLogger.Error($"Copy files failed: {ex}");
        }
        finally
        {
            ReleaseCts(ref _mediaCopyCts, cts);
        }
    }

    public async Task DeleteFilesAsync(IEnumerable<string> filePaths, CancellationToken ct = default)
    {
        if (filePaths == null) return;
        var targets = filePaths.Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (targets.Count == 0) return;

        var cts = ReplaceCts(ref _mediaDeleteCts, ct, out var token);
        _setStatusText("正在删除文件...");
        var deletedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int successCount = 0, failedCount = 0;

        _pageManager.CancelCurrentLoads();
        _suppressDeletedEvent();
        try
        {
            await Task.Run(() =>
            {
                foreach (var filePath in targets)
                {
                    if (token.IsCancellationRequested) break;
                    if (!File.Exists(filePath)) continue;
                    try
                    {
                        bool deleted = false;
                        for (int attempt = 0; attempt < 5; attempt++)
                        {
                            try { File.Delete(filePath); deleted = true; break; }
                            catch (IOException) when (attempt < 4) { Thread.Sleep(30); }
                        }
                        if (!deleted) File.Delete(filePath);
                        _thumbCache.InvalidateThumbnail(filePath);
                        lock (deletedPaths) deletedPaths.Add(filePath);
                        Interlocked.Increment(ref successCount);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref failedCount);
                        AppLogger.Warn($"删除文件失败: {filePath}; {ex.Message}");
                    }
                }
            }, token);

            _setStatusText(token.IsCancellationRequested
                ? "删除文件已取消"
                : failedCount == 0 ? $"已删除 {successCount} 个文件" : $"已删除 {successCount} 个文件，失败 {failedCount} 个");
        }
        catch (OperationCanceledException)
        {
            _setStatusText("删除文件已取消");
        }
        catch (Exception ex)
        {
            _setStatusText($"删除文件失败: {ex.Message}");
            AppLogger.Error($"Delete files failed: {ex}");
        }
        finally
        {
            _restoreDeletedEvent();
            ReleaseCts(ref _mediaDeleteCts, cts);
        }

        if (deletedPaths.Count > 0)
        {
            if (_getIsVirtualLocation())
            {
                _pageManager.InvalidateCache();
                await _refreshVirtualLocationAsync();
            }
            else
            {
                await _removeFilesFromViewAsync(deletedPaths);
            }
        }
    }

    public async Task<int> ClearFilesTagsAndStatusAsync(List<string> files)
    {
        if (files.Count == 0) return 0;
        await Task.Run(() => _metaRepo.ClearTagsAndStatusBatchAsync(files));
        _pageManager.InvalidateCache();
        await _refreshTagsAfterExternalWriteAsync(files);
        return files.Count;
    }

    private CancellationTokenSource ReplaceCts(ref CancellationTokenSource? field, CancellationToken ct, out CancellationToken token)
    {
        lock (_lock)
        {
            field?.Cancel();
            field?.Dispose();
            var cts = ct.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(ct) : new CancellationTokenSource();
            field = cts;
            token = cts.Token;
            return cts;
        }
    }

    private void ReleaseCts(ref CancellationTokenSource? field, CancellationTokenSource cts)
    {
        lock (_lock)
        {
            if (field == cts)
            {
                field?.Dispose();
                field = null;
            }
        }
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        if (cts == null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}
