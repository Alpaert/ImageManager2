using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Channels;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.ViewModels;

public partial class MainWindowViewModel
{
    public async Task RecomputeFailedHashesForFolderAsync(FolderTreeNode folder)
    {
        if (folder == null || string.IsNullOrWhiteSpace(folder.Path))
        {
            StatusText = "未选择文件夹";
            return;
        }

        if (!Directory.Exists(folder.Path))
        {
            StatusText = "文件夹不存在";
            return;
        }

        List<string> retryPaths;
        try
        {
            retryPaths = await _metaRepo.ResetFailedHashStatusByFolderAsync(folder.Path);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Reset failed hash status failed: {folder.Path} | {ex.Message}");
            StatusText = $"重置失败项失败: {ex.Message}";
            return;
        }

        if (retryPaths.Count == 0)
        {
            StatusText = "没有需要重新计算的失败项";
            return;
        }

        var folderWorkToken = CurrentFolderWorkToken;
        try
        {
            StatusText = $"正在重新计算 {retryPaths.Count} 个失败项...";
            var files = await Task.Run(() => retryPaths.Where(path => FileTypeConstants.IsImageFile(path) && File.Exists(path)).ToList(), folderWorkToken);
            if (files.Count == 0)
            {
                StatusText = "失败项文件不存在或不是图片文件";
                return;
            }

            await PrecomputeHashesAsync(folderWorkToken, folder.DbId > 0 ? folder.DbId : null, files);
            StatusText = $"已重新计算失败项: {retryPaths.Count}";
        }
        catch (OperationCanceledException)
        {
            StatusText = "重新计算失败项已取消";
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Recompute failed hashes failed: {folder.Path} | {ex.Message}");
            StatusText = $"重新计算失败项失败: {ex.Message}";
        }
    }

    /// <summary>Compute missing or failed image hashes for a folder and all descendants.</summary>
    public async Task ComputeHashesIncrementallyForFolderAsync(FolderTreeNode folder)
    {
        if (folder == null || string.IsNullOrWhiteSpace(folder.Path) || !Directory.Exists(folder.Path))
        {
            StatusText = "文件夹不存在";
            return;
        }

        List<string> files;
        try
        {
            files = await Task.Run(() => Directory.EnumerateFiles(folder.Path, "*.*", SearchOption.AllDirectories)
                .Where(FileTypeConstants.IsImageFile)
                .ToList());
        }
        catch (Exception ex)
        {
            StatusText = $"读取文件夹失败: {ex.Message}";
            return;
        }

        if (files.Count == 0)
        {
            StatusText = "文件夹中没有图片";
            return;
        }

        var folderWorkToken = CurrentFolderWorkToken;
        try
        {
            var folderInfo = await Task.Run(() => FolderRepository.GetByPathAsync(folder.Path), folderWorkToken);
            StatusText = $"正在计算 {files.Count} 张图片的指纹...";
            await PrecomputeHashesAsync(folderWorkToken, folderInfo?.Id ?? (folder.DbId > 0 ? folder.DbId : null), files);
            StatusText = $"增量计算完成: {files.Count} 张图片";
        }
        catch (OperationCanceledException)
        {
            StatusText = "指纹计算已取消";
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Incremental hash failed: {folder.Path} | {ex.Message}");
            StatusText = $"指纹计算失败: {ex.Message}";
        }
    }

    private void StartWatchingCurrentFolder() => _folderWatcher.Start();

    private void StopWatchingCurrentFolder() => _folderWatcher.Stop();

    public void SuppressDeletedEvent() => _folderWatcher.SuppressDeletedEvent();

    public void RestoreDeletedEvent() => _folderWatcher.RestoreDeletedEvent();

    public async Task RefreshCurrentFolderFromDiskAsync(string reason = "refresh")
    {
        _ = RefreshKnownFolderCoversAsync();
        if (IsVirtualLocation)
        {
            await RefreshVirtualLocationAsync(preserveState: true);
            return;
        }
        var folderWorkToken = CurrentFolderWorkToken;
        if (string.IsNullOrEmpty(CurrentFolder) || !Directory.Exists(CurrentFolder)) return;

        try
        {
            if (folderWorkToken.IsCancellationRequested)
                return;
            FileEnumerationResult refreshEnumResult;
            if (ShowAllSubfolders)
            {
                refreshEnumResult = await FolderContentOperations.EnumerateMediaFilesAsync(CurrentFolder, recursive: true, folderWorkToken);
            }
            else
            {
                refreshEnumResult = await Task.Run(() =>
                {
                    var files = new List<string>();
                    foreach (var file in Directory.EnumerateFiles(CurrentFolder, "*.*", SearchOption.TopDirectoryOnly))
                    {
                        if (folderWorkToken.IsCancellationRequested)
                            return new FileEnumerationResult(files, true);
                        if (FileTypeConstants.IsMediaFile(file))
                            files.Add(file);
                    }
                    return new FileEnumerationResult(files, folderWorkToken.IsCancellationRequested);
                }, CancellationToken.None);
            }
            if (refreshEnumResult.Canceled)
                return;
            var diskFiles = refreshEnumResult.Files;

            var diskSnapshot = await SortFilesUsingCurrentSettingsAsync(diskFiles, ShowAllSubfolders, folderWorkToken);

            if (folderWorkToken.IsCancellationRequested) return;
            var oldSet = new HashSet<string>(_allFiles, StringComparer.OrdinalIgnoreCase);
            var newSet = new HashSet<string>(diskFiles, StringComparer.OrdinalIgnoreCase);
            var deleted = oldSet.Where(path => !newSet.Contains(path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = diskFiles.Where(path => !oldSet.Contains(path)).ToList();
            if (deleted.Count == 0 && added.Count == 0) return;

            AppLogger.Memory($"FolderRefresh reason={reason} added={added.Count} deleted={deleted.Count} showAll={ShowAllSubfolders}");
            PublishAllFiles(diskFiles, diskSnapshot);
            if (SearchWorkspace.TagSearch.SearchResultFiles.Count > 0
                && SearchWorkspace.TagSearch.SearchResultFiles.RemoveAll(path => deleted.Contains(path)) > 0)
                SearchWorkspace.TagSearch.NotifySearchResultFilesChanged();
            if (SearchWorkspace.TagSearch.IsSuggestionCoTagMode)
            {
                InvalidateCoTagSuggestionCache();
                _ = SearchWorkspace.TagSearch.RefreshCurrentCoTagSuggestionsAsync();
            }

            CaptureSelectionForNextPageRefresh();
            await RebuildDisplayFilterAsync(CurrentPage, preserveScrollAnchor: true);
            if (folderWorkToken.IsCancellationRequested) return;

            // PublishAllFiles schedules the automatic sync through the idle coordinator.
        }
        catch (OperationCanceledException)
        {
            AppLogger.Memory($"FolderRefresh canceled reason={reason} folder={Path.GetFileName(CurrentFolder)}");
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"FolderRefresh failed reason={reason}: {ex.Message}");
        }
    }

    /// <summary>
    /// Sync folder: detect new/deleted files, compute hashes for new files, refresh UI if changed.
    /// Returns true if any files were added or removed.
    /// </summary>
    private async Task<bool> SyncFolderAsync(
        string folder,
        long folderId,
        string[] exts,
        CancellationToken ct = default,
        bool recursive = false,
        Func<bool>? isCurrent = null,
        bool propagateErrors = false)
    {
        try
        {
            // Disk enum + DB query on background thread to avoid blocking UI
            var diskFiles = await Task.Run(() =>
            {
                var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var searchOption = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                foreach (var file in Directory.EnumerateFiles(folder, "*.*", searchOption))
                {
                    if (ct.IsCancellationRequested)
                        return files;
                    if (FileTypeConstants.IsMediaFile(file))
                        files.Add(file);
                }
                return files;
            }, CancellationToken.None);
            if (ct.IsCancellationRequested)
                return false;

            // Keep FolderId membership semantics: a path-only folder query would also
            // include unlinked records and could skip reattaching a reappeared file.
            var dbPaths = await Task.Run(() => _metaRepo.GetFilePathsByFolderIdAsync(folderId, ct), ct);
            ct.ThrowIfCancellationRequested();
            var dbSet = new HashSet<string>(dbPaths, StringComparer.OrdinalIgnoreCase);

            // MD5 + DB on background thread to avoid blocking UI
            (List<string> newFiles, bool deleted) = await Task.Run(async () =>
            {
                var newFiles = new List<string>();
                foreach (var file in diskFiles)
                {
                    await AutoTagRuntimeState.WaitForIdleAsync(ct);
                    if (!dbSet.Contains(file))
                    {
                        var capturedSource = await _metaRepo.GetByPathAsync(file);
                        if (FileTypeConstants.IsVideoFile(file))
                        {
                            try
                            {
                                var fi = new FileInfo(file);
                                ct.ThrowIfCancellationRequested();
                                await _metaRepo.UpsertAsync(new ImageMeta
                                {
                                    Id = capturedSource?.Id ?? 0,
                                    SourceRevision = capturedSource?.SourceRevision ?? 0,
                                    FilePath = file,
                                    FolderId = folderId,
                                    FileSize = fi.Length,
                                    LastWriteTicks = fi.LastWriteTimeUtc.Ticks,
                                    HashStatus = -1
                                });
                            }
                            catch (OperationCanceledException) { throw; }
                            catch { }

                            newFiles.Add(file);
                            continue;
                        }

                        string? md5 = null;
                        try
                        {
                            await AutoTagRuntimeState.WaitForIdleAsync(ct);
                            using var fs = File.OpenRead(file);
                            md5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(fs)).ToLowerInvariant();
                            await AutoTagRuntimeState.WaitForIdleAsync(ct);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch { }
                        if (!string.IsNullOrEmpty(md5))
                        {
                            var match = await _metaRepo.GetByFileHashAsync(md5);
                            ct.ThrowIfCancellationRequested();
                            if (match != null)
                            {
                                var tagNames = match.Tags.Select(t => t.Name).ToList();
                                if (!File.Exists(match.FilePath))
                                {
                                    if (capturedSource != null && capturedSource.Id > 0 && capturedSource.Id != match.Id)
                                    {
                                        // Destination path already exists in ImageMeta (e.g., FolderId was NULL/0);
                                        // reattach existing row and merge missing tags instead of colliding with UNIQUE(FilePath).
                                        if (!capturedSource.FolderId.HasValue || capturedSource.FolderId.Value <= 0)
                                            await _metaRepo.SetFolderIdAsync(file, folderId);

                                        var existingTags = capturedSource.Tags.Select(t => t.Name).ToList();
                                        var merged = existingTags
                                            .Concat(tagNames)
                                            .Distinct(StringComparer.OrdinalIgnoreCase)
                                            .ToList();
                                        if (merged.Count > existingTags.Count)
                                            await _metaRepo.SetTagsAsync(capturedSource.Id, merged);
                                        tagNames = merged;
                                    }
                                    else
                                    {
                                        await _metaRepo.UpdateFilePathAsync(match.Id, file, folderId);
                                    }
                                }
                                else if (string.Equals(match.FilePath, file, StringComparison.OrdinalIgnoreCase))
                                {
                                    if (!match.FolderId.HasValue || match.FolderId.Value <= 0)
                                        await _metaRepo.SetFolderIdAsync(file, folderId);
                                }
                                else
                                {
                                    var fi = new FileInfo(file);
                                    var (dupW, dupH) = match.Width > 1 && match.Height > 1
                                        ? (match.Width, match.Height)
                                        : FileTypeConstants.IsImageFile(file) ? _thumbCache.GetDimensionsOrUnknown(file) : (0, 0);
                                    var newMeta = new ImageMeta
                                    {
                                        Id = capturedSource?.Id ?? 0, SourceRevision = capturedSource?.SourceRevision ?? 0,
                                        FilePath = file, FileHash = md5, FolderId = folderId,
                                        Width = dupW, Height = dupH,
                                        FileSize = fi.Length, LastWriteTicks = fi.LastWriteTimeUtc.Ticks
                                    };
                                    var newId = await _metaRepo.UpsertAsync(newMeta);
                                    // Finish copying tags as part of this logical write. A retry
                                    // sees the inserted path and would otherwise never copy them.
                                    if (tagNames.Count > 0)
                                        await _metaRepo.SetTagsAsync(newId, tagNames);
                                }
                                TagCatalog.CacheTagsForFile(file, tagNames);
                                newFiles.Add(file);
                                continue;
                            }
                        }
                        var newFileInfo = new FileInfo(file);
                        var (dimW, dimH) = FileTypeConstants.IsImageFile(file)
                            ? _thumbCache.GetDimensionsOrUnknown(file)
                            : (0, 0);
                        ct.ThrowIfCancellationRequested();
                        await _metaRepo.UpsertAsync(new ImageMeta
                        {
                            Id = capturedSource?.Id ?? 0,
                            SourceRevision = capturedSource?.SourceRevision ?? 0,
                            FilePath = file,
                            FileHash = md5,
                            FolderId = folderId,
                            Width = dimW,
                            Height = dimH,
                            FileSize = newFileInfo.Length,
                            LastWriteTicks = newFileInfo.LastWriteTimeUtc.Ticks,
                            HashStatus = 0
                        });
                        newFiles.Add(file);
                    }
                }

                bool deleted = false;
                foreach (var path in dbPaths)
                {
                    await AutoTagRuntimeState.WaitForIdleAsync(ct);
                    if (!diskFiles.Contains(path) && !File.Exists(path))
                    {
                        ct.ThrowIfCancellationRequested();
                        await _metaRepo.SetFolderIdAsync(path, 0L);
                        _thumbCache.InvalidateThumbnail(path);
                        deleted = true;
                    }
                }
                return (newFiles, deleted);
            }, ct);

            if (newFiles.Count > 0 || deleted)
            {
                if (string.Equals(CurrentFolder, folder, StringComparison.OrdinalIgnoreCase))
                {
                    if (isCurrent?.Invoke() == false)
                        return false;

                    // Reuse RebuildFileListAsync to correctly handle ShowAllSubfolders,
                    // sorting, and page state — instead of overwriting _allFiles with
                    // top-level-only diskFiles which destroys sub-folder view.
                    await _dispatcher.InvokeAsync(async () =>
                    {
                        if (ct.IsCancellationRequested || isCurrent?.Invoke() == false) return;
                        await RebuildFileListAsync(preserveScrollAnchor: true);
                    });
                }
                return true;
            }
        }
        catch (OperationCanceledException)
        {
            if (propagateErrors) throw;
            AppLogger.Memory($"[SyncFolder] canceled folder={Path.GetFileName(folder)}");
        }
        catch when (!propagateErrors) { }
        return false;
    }

    private Task PrecomputeHashesAsync(CancellationToken ct, long? folderId = null, IReadOnlyCollection<string>? paths = null)
        => _hashPrecompute.PrecomputeManualAsync(ct, folderId, paths);

    /// <summary>用户停止切换文件夹 5 秒后执行维护任务（CleanMeta、PrecomputeHashes、SyncFolder）</summary>
    private void OnIdleTimerTick(object? sender, EventArgs e)
    {
        // A stopped timer can already have a queued dispatcher callback. Do not let it
        // stop or replace a newer maintenance schedule.
        if (sender is DispatcherTimer timer && !ReferenceEquals(timer, _idleTimer))
        {
            timer.Stop();
            return;
        }

        _idleTimer?.Stop();

        if (!_automaticMaintenance.HasPendingWork || string.IsNullOrEmpty(CurrentFolder)) return;

        // This is independent of the 350 ms thumbnail-preload scroll debounce.
        if (_pageManager.IsScrollActive || _automaticMaintenance.RemainingIdle > TimeSpan.Zero)
        {
            ScheduleAutomaticMaintenance();
            return;
        }

        var remaining = _deferMaintenanceUntilUtc - DateTime.UtcNow;
        if (remaining > TimeSpan.Zero)
        {
            ScheduleAutomaticMaintenance(remaining);
            return;
        }

        var pressure = MemoryPressureMonitor.Current;
        if (pressure >= MemoryPressureMonitor.PressureLevel.Medium)
        {
            // Release cache ownership first. A large live managed heap by itself is
            // not a reason to force full GC every fifteen seconds.
            _pageManager.TrimForMemoryPressure();
            TagCatalog.TrimForMemoryPressure();
            if (pressure >= MemoryPressureMonitor.PressureLevel.High)
                SearchCoordinator.TrimSnapshotsForMemoryPressure();
            AppLogger.Memory($"HashPrecompute deferred by memory pressure level={pressure}");
            MemoryPressureMonitor.CompactLoh();
            _deferMaintenanceUntilUtc = DateTime.UtcNow.AddSeconds(15);
            ScheduleAutomaticMaintenance(TimeSpan.FromSeconds(15));
            return;
        }

        // Capture all mutable UI state before handing work to a worker thread.
        var snapshot = _automaticMaintenanceSnapshot ??= new AutomaticMaintenanceSnapshot(
            Volatile.Read(ref _automaticMaintenanceRevision), CurrentFolder, ShowAllSubfolders,
            _allFiles.ToArray(), _metaRepo);
        if (!_automaticMaintenance.TryStart(token => RunAutomaticMaintenanceAsync(snapshot, token),
                CurrentFolderWorkToken, () => _dispatcher.Post(() => ScheduleAutomaticMaintenance())))
            ScheduleAutomaticMaintenance();
    }

    private readonly IdleMaintenanceScheduler _automaticMaintenance = new();
    private AutomaticMaintenanceSnapshot? _automaticMaintenanceSnapshot;
    private int _automaticMaintenanceRevision;

    internal void NotifyGalleryInteraction() => _automaticMaintenance.NotifyInteraction();

    private void InvalidateAutomaticMaintenance()
    {
        Interlocked.Increment(ref _automaticMaintenanceRevision);
        _automaticMaintenanceSnapshot = null;
        _automaticMaintenance.Request();
        ScheduleAutomaticMaintenance();
    }

    private void ScheduleAutomaticMaintenance(TimeSpan minimumDelay = default)
    {
        if (!_automaticMaintenance.HasPendingWork || string.IsNullOrEmpty(CurrentFolder)) return;
        var delay = _automaticMaintenance.RemainingIdle;
        if (delay < minimumDelay) delay = minimumDelay;
        if (delay < TimeSpan.FromSeconds(1)) delay = TimeSpan.FromSeconds(1);
        _idleTimer?.Stop();
        _idleTimer = new DispatcherTimer(delay, DispatcherPriority.Background, OnIdleTimerTick);
        _idleTimer.Start();
    }

    private async Task<bool> RunAutomaticMaintenanceAsync(AutomaticMaintenanceSnapshot snapshot, CancellationToken token)
    {
        var gateEntered = false;
        try
        {
            EnsureCurrent();
            if (AutoTagRuntimeState.IsRunning || !await _maintenanceGate.WaitAsync(0, token).ConfigureAwait(false))
                return false;
            gateEntered = true;
            var folderInfo = await FolderRepository.GetByPathAsync(snapshot.Folder).ConfigureAwait(false);
            EnsureCurrent();

            if (snapshot.Cleanup != null)
            {
                await snapshot.Cleanup.RunAsync(token, EnsureCurrent).ConfigureAwait(false);
                snapshot.Cleanup = null;
            }

            if (folderInfo != null)
            {
                if (!snapshot.HashesComplete)
                {
                    if (!await _hashPrecompute.TryPrecomputeAutomaticAsync(
                            folderInfo.Id, snapshot.Files, EnsureCurrent, token).ConfigureAwait(false))
                        return false;
                    snapshot.HashesComplete = true;
                }

                EnsureCurrent();
                await SyncFolderAsync(snapshot.Folder, folderInfo.Id, FileTypeConstants.AllMediaExtensions.ToArray(),
                    token, recursive: snapshot.Recursive,
                    isCurrent: () => !token.IsCancellationRequested &&
                        Volatile.Read(ref _automaticMaintenanceRevision) == snapshot.Revision,
                    propagateErrors: true).ConfigureAwait(false);
                EnsureCurrent();
            }

            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            token.ThrowIfCancellationRequested();
            var delay = _automaticMaintenance.RecordFailure(token);
            AppLogger.Warn($"Automatic maintenance failed; retry after {delay.TotalSeconds:F0}s: {ex}");
            return false;
        }
        finally { if (gateEntered) _maintenanceGate.Release(); }

        void EnsureCurrent()
        {
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _automaticMaintenanceRevision) != snapshot.Revision)
                throw new OperationCanceledException("The maintenance snapshot is no longer current.", token);
        }
    }

    private sealed class AutomaticMaintenanceSnapshot(
        int revision, string folder, bool recursive, string[] files, IImageMetaRepository repository)
    {
        public int Revision { get; } = revision;
        public string Folder { get; } = folder;
        public bool Recursive { get; } = recursive;
        public string[] Files { get; } = files;
        public FolderMetadataCleanup? Cleanup { get; set; } = new(repository, folder, recursive, files);
        public bool HashesComplete { get; set; }
    }
}
