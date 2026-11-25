using System.IO;
using ImageManager.Common.Constants;
using ImageManager.Core.Services;

namespace ImageManager.App.Catalog;

/// <summary>
/// 当前目录文件系统监听器与防抖刷新协作者。
/// </summary>
public sealed class FolderWatcherCoordinator
{
    private readonly IThumbnailCacheService _thumbCache;
    private readonly IDispatcher _dispatcher;
    private readonly Func<string> _getCurrentFolder;
    private readonly Func<bool> _getShowAllSubfolders;
    private readonly Action<string> _queuePreviewInvalidation;
    private readonly Action _stopPreviewChangeNotifications;
    private readonly Func<string, Task> _refreshCurrentFolderFromDiskAsync;
    private readonly Func<CancellationToken, Task> _refreshFolderItemsAsync;
    private readonly Action<string, CancellationToken, Func<CancellationToken, Task>> _runBackgroundSafe;

    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _debounceCts;

    public FolderWatcherCoordinator(
        IThumbnailCacheService thumbCache,
        IDispatcher dispatcher,
        Func<string> getCurrentFolder,
        Func<bool> getShowAllSubfolders,
        Action<string> queuePreviewInvalidation,
        Action stopPreviewChangeNotifications,
        Func<string, Task> refreshCurrentFolderFromDiskAsync,
        Func<CancellationToken, Task> refreshFolderItemsAsync,
        Action<string, CancellationToken, Func<CancellationToken, Task>> runBackgroundSafe)
    {
        _thumbCache = thumbCache;
        _dispatcher = dispatcher;
        _getCurrentFolder = getCurrentFolder;
        _getShowAllSubfolders = getShowAllSubfolders;
        _queuePreviewInvalidation = queuePreviewInvalidation;
        _stopPreviewChangeNotifications = stopPreviewChangeNotifications;
        _refreshCurrentFolderFromDiskAsync = refreshCurrentFolderFromDiskAsync;
        _refreshFolderItemsAsync = refreshFolderItemsAsync;
        _runBackgroundSafe = runBackgroundSafe;
    }

    public void Start()
    {
        Stop();
        var currentFolder = _getCurrentFolder();
        if (string.IsNullOrEmpty(currentFolder) || !Directory.Exists(currentFolder))
            return;

        _watcher = new FileSystemWatcher(currentFolder)
        {
            IncludeSubdirectories = _getShowAllSubfolders(),
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
            EnableRaisingEvents = false
        };
        _watcher.Created += OnFileCreated;
        _watcher.Deleted += OnFileDeleted;
        _watcher.Renamed += OnFileRenamed;
        _watcher.Changed += OnFileChanged;
        _watcher.EnableRaisingEvents = true;
    }

    public void Stop()
    {
        _stopPreviewChangeNotifications();
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        _debounceCts = null;

        if (_watcher != null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Created -= OnFileCreated;
            _watcher.Deleted -= OnFileDeleted;
            _watcher.Renamed -= OnFileRenamed;
            _watcher.Changed -= OnFileChanged;
            _watcher.Dispose();
            _watcher = null;
        }
    }

    public void SuppressDeletedEvent()
    {
        if (_watcher != null)
            _watcher.Deleted -= OnFileDeleted;
    }

    public void RestoreDeletedEvent()
    {
        if (_watcher != null)
            _watcher.Deleted += OnFileDeleted;
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
        => _queuePreviewInvalidation(e.FullPath);

    private void OnFileCreated(object sender, FileSystemEventArgs e)
    {
        _queuePreviewInvalidation(e.FullPath);
        QueueRefreshForEvent(e, force: Directory.Exists(e.FullPath));
    }

    private void OnFileDeleted(object sender, FileSystemEventArgs e)
    {
        _queuePreviewInvalidation(e.FullPath);
        if (FileTypeConstants.IsMediaFile(e.FullPath))
            _thumbCache.InvalidateThumbnail(e.FullPath);
        QueueRefreshForEvent(e, force: Directory.Exists(e.FullPath) || !FileTypeConstants.IsMediaFile(e.FullPath));
    }

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        _queuePreviewInvalidation(e.OldFullPath);
        _queuePreviewInvalidation(e.FullPath);
        if (!FileTypeConstants.IsMediaFile(e.Name ?? string.Empty) && !FileTypeConstants.IsMediaFile(e.OldName ?? string.Empty))
            return;

        if (FileTypeConstants.IsMediaFile(e.OldFullPath) && FileTypeConstants.IsMediaFile(e.FullPath))
            _thumbCache.MoveDiskCache(e.OldFullPath, e.FullPath);
        else if (FileTypeConstants.IsMediaFile(e.OldFullPath))
            _thumbCache.InvalidateThumbnail(e.OldFullPath);

        QueueRefreshForEvent(e, force: true);
    }

    private void QueueRefreshForEvent(FileSystemEventArgs e, bool force = false)
    {
        if (!force && !FileTypeConstants.IsMediaFile(e.FullPath))
            return;

        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        _debounceCts = new CancellationTokenSource();
        var ct = _debounceCts.Token;

        _runBackgroundSafe("folder-watcher-refresh", ct, async token =>
        {
            await Task.Delay(2000, token).ConfigureAwait(false);
            await _dispatcher.InvokeAsync(async () =>
            {
                await _refreshCurrentFolderFromDiskAsync("watcher");
                if (!_getShowAllSubfolders())
                    await _refreshFolderItemsAsync(token);
            });
        });
    }
}
