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

    private readonly object _refreshGate = new();
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _debounceCts;
    private bool _refreshRunning;
    private bool _refreshPending;
    private long _watcherGeneration;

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

        var includeSubdirectories = _getShowAllSubfolders();
        _watcher = new FileSystemWatcher(currentFolder)
        {
            IncludeSubdirectories = includeSubdirectories,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            EnableRaisingEvents = false
        };
        _watcher.Created += OnFileCreated;
        _watcher.Deleted += OnFileDeleted;
        _watcher.Renamed += OnFileRenamed;
        _watcher.Changed += OnFileChanged;
        _watcher.Error += OnWatcherError;
        _watcher.EnableRaisingEvents = true;
        _thumbCache.ConfigureWatchedScope(currentFolder, includeSubdirectories);
    }

    public void Stop()
    {
        _stopPreviewChangeNotifications();
        _thumbCache.ConfigureWatchedScope(null, false);
        _thumbCache.InvalidateWatchedVersions();
        lock (_refreshGate)
        {
            Interlocked.Increment(ref _watcherGeneration);
            _refreshRunning = false;
            _refreshPending = false;
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;
        }

        if (_watcher != null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Created -= OnFileCreated;
            _watcher.Deleted -= OnFileDeleted;
            _watcher.Renamed -= OnFileRenamed;
            _watcher.Changed -= OnFileChanged;
            _watcher.Error -= OnWatcherError;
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

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        _thumbCache.InvalidateWatchedVersions();
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        if (FolderItemsReconciler.IsTemporaryDownloadFile(e.FullPath))
            return;
        _thumbCache.InvalidateWatchedVersions(e.FullPath);
        _queuePreviewInvalidation(e.FullPath);
    }

    private void OnFileCreated(object sender, FileSystemEventArgs e)
    {
        if (FolderItemsReconciler.IsTemporaryDownloadFile(e.FullPath))
            return;
        _thumbCache.InvalidateWatchedVersions(e.FullPath);
        _queuePreviewInvalidation(e.FullPath);
        QueueRefreshForEvent(e.FullPath, force: Directory.Exists(e.FullPath));
    }

    private void OnFileDeleted(object sender, FileSystemEventArgs e)
    {
        if (FolderItemsReconciler.IsTemporaryDownloadFile(e.FullPath))
            return;
        _thumbCache.InvalidateWatchedVersions(e.FullPath);
        _queuePreviewInvalidation(e.FullPath);
        if (FileTypeConstants.IsMediaFile(e.FullPath))
            _thumbCache.InvalidateThumbnail(e.FullPath);
        QueueRefreshForEvent(e.FullPath, force: Directory.Exists(e.FullPath) || !FileTypeConstants.IsMediaFile(e.FullPath));
    }

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        if (!FolderItemsReconciler.IsTemporaryDownloadFile(e.OldFullPath))
        {
            _thumbCache.InvalidateWatchedVersions(e.OldFullPath);
            _queuePreviewInvalidation(e.OldFullPath);
        }
        if (!FolderItemsReconciler.IsTemporaryDownloadFile(e.FullPath))
        {
            _thumbCache.InvalidateWatchedVersions(e.FullPath);
            _queuePreviewInvalidation(e.FullPath);
        }
        if (!FileTypeConstants.IsMediaFile(e.Name ?? string.Empty) && !FileTypeConstants.IsMediaFile(e.OldName ?? string.Empty))
            return;

        if (FileTypeConstants.IsMediaFile(e.OldFullPath) && FileTypeConstants.IsMediaFile(e.FullPath))
            _thumbCache.MoveDiskCache(e.OldFullPath, e.FullPath);
        else if (FileTypeConstants.IsMediaFile(e.OldFullPath))
            _thumbCache.InvalidateThumbnail(e.OldFullPath);

        QueueRefreshForEvent(e.FullPath, force: true);
    }

    internal void QueueRefreshForEvent(string fullPath, bool force = false, int debounceMs = 2000)
    {
        if (!force && !FileTypeConstants.IsMediaFile(fullPath))
            return;

        long generation;
        lock (_refreshGate)
        {
            generation = Volatile.Read(ref _watcherGeneration);
            if (_refreshRunning)
            {
                _refreshPending = true;
                return;
            }
        }

        ScheduleDebouncedRefresh(generation, debounceMs);
    }

    private void ScheduleDebouncedRefresh(long generation, int debounceMs)
    {
        CancellationToken ct;
        lock (_refreshGate)
        {
            if (generation != Volatile.Read(ref _watcherGeneration))
                return;
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = new CancellationTokenSource();
            ct = _debounceCts.Token;
        }

        _runBackgroundSafe("folder-watcher-refresh", ct, async token =>
        {
            if (debounceMs > 0)
                await Task.Delay(debounceMs, token).ConfigureAwait(false);

            lock (_refreshGate)
            {
                if (token.IsCancellationRequested || generation != Volatile.Read(ref _watcherGeneration) || _refreshRunning)
                    return;
                _refreshRunning = true;
                _refreshPending = false;
            }

            var reschedule = false;
            try
            {
                await _dispatcher.InvokeAsync(async () =>
                {
                    if (generation != Volatile.Read(ref _watcherGeneration))
                        return;
                    await _refreshCurrentFolderFromDiskAsync("watcher");
                    if (generation == Volatile.Read(ref _watcherGeneration) && !_getShowAllSubfolders())
                        await _refreshFolderItemsAsync(CancellationToken.None);
                });
            }
            finally
            {
                lock (_refreshGate)
                {
                    if (generation == Volatile.Read(ref _watcherGeneration))
                    {
                        _refreshRunning = false;
                        reschedule = _refreshPending;
                        _refreshPending = false;
                    }
                }
            }

            if (reschedule)
                ScheduleDebouncedRefresh(generation, debounceMs);
        });
    }
}
