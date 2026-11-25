using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageManager.App.Catalog;
using ImageManager.App.Controls;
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
    // ==================== Folder Commands ====================

    [RelayCommand]
    private Task AddFolderAsync(string folderPath) =>
        FolderSidebar.Sidebar.AddFolderAsync(folderPath);

    [RelayCommand]
    private Task RemoveFolderAsync() =>
        FolderSidebar.Sidebar.RemoveFolderAsync();

    [RelayCommand]
    private Task ArchiveFolderAsync() =>
        FolderSidebar.Sidebar.ArchiveFolderAsync();

    public Task RefreshFolderTreeAsync() =>
        FolderSidebar.Sidebar.RefreshFolderTreeAsync();

    [RelayCommand]
    private Task SelectFolderSuggestion(FolderTreeNode folder) =>
        FolderSidebar.Sidebar.SelectFolderSuggestionAsync(folder);

    internal bool _isProgrammaticFolderSelection;

    public Task UpdateFolderAliasAsync(string folderPath, string? alias) =>
        FolderSidebar.Sidebar.UpdateFolderAliasAsync(folderPath, alias);

    /// <summary>Relocate a folder whose path changed externally. Updates all paths in DB.</summary>
    public Task RelocateFolderAsync(long folderId, string newFolderPath) =>
        FolderSidebar.Sidebar.RelocateFolderAsync(folderId, newFolderPath);

    /// <summary>Returns true if folder needs relocation (path doesn't exist on disk)</summary>
    public bool NeedsRelocation(FolderTreeNode folder) => folder.DbId > 0 && !Directory.Exists(folder.Path);

    public Task SelectFolderAsync(FolderTreeNode? folder) =>
        FolderSidebar.Sidebar.SelectFolderAsync(folder);

    // ==================== Folder Loading ====================

    private int GetStartPageForLoadedFolder(string? preferredFilePath, int? lastPage)
    {
        if (!string.IsNullOrEmpty(preferredFilePath))
        {
            var preferredIndex = ActiveFileList.FindIndex(f =>
                string.Equals(f, preferredFilePath, StringComparison.OrdinalIgnoreCase));
            if (preferredIndex >= 0)
                return preferredIndex / _pageManager.PageSize;
        }

        return Math.Clamp(lastPage ?? 0, 0, Math.Max(0, TotalPages - 1));
    }

    public Task LoadFolderAsync(string folder, string? preferredFilePath = null, Func<bool>? isCurrent = null,
        CancellationToken cancellationToken = default, bool preserveCoverSelection = false)
    {
        if (cancellationToken.IsCancellationRequested || isCurrent?.Invoke() == false) return Task.CompletedTask;
        return LoadFolderCoreAsync(folder, preferredFilePath, isCurrent, cancellationToken, preserveCoverSelection,
            preserveCoverSelection ? null : BeginFolderLocationRequest(FolderNavigationOrigin.User));
    }

    public Task LoadFolderAfterDeletionAsync(string folder)
        => LoadFolderCoreAsync(folder, null, null, CancellationToken.None, false,
            BeginFolderLocationRequest(FolderNavigationOrigin.Automatic));

    private async Task LoadFolderCoreAsync(string folder, string? preferredFilePath, Func<bool>? isCurrent,
        CancellationToken cancellationToken, bool preserveCoverSelection, FolderNavigationRequest? navigation)
    {
        if (cancellationToken.IsCancellationRequested || isCurrent?.Invoke() == false ||
            !IsFolderLocationRequestCurrent(navigation)) return;
        var showAllSubfolders = ShowAllSubfolders;
        List<string>? preparedFiles = null;
        FileSortSnapshot? preparedSort = null;
        FolderInfo? folderInfo = null;
        if (navigation is { IsShortcut: true })
        {
            var viewVersion = Volatile.Read(ref _folderViewRequestVersion);
            using var preparation = CancellationTokenSource.CreateLinkedTokenSource(
                CurrentFolderWorkToken, cancellationToken);
            var preparationToken = preparation.Token;
            bool IsPreparationCurrent() => !preparationToken.IsCancellationRequested &&
                isCurrent?.Invoke() != false && IsFolderLocationRequestCurrent(navigation) &&
                viewVersion == Volatile.Read(ref _folderViewRequestVersion) && ShowAllSubfolders == showAllSubfolders;
            try
            {
                preparedFiles = await Task.Run(() =>
                    FolderNavigationHistoryCoordinator.EnumerateShortcutMedia(folder, showAllSubfolders, preparationToken), preparationToken);
                if (!IsPreparationCurrent()) return;
                folderInfo = await Task.Run(() => FolderRepository.GetByPathAsync(folder), preparationToken);
                if (!IsPreparationCurrent()) return;
                preparedSort = await SortFilesUsingCurrentSettingsAsync(preparedFiles, showAllSubfolders,
                    preparationToken, destination: BrowseLocation.ForPhysical(folder));
            }
            catch (OperationCanceledException) when (preparationToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                if (!IsPreparationCurrent()) return;
                if (ex is (FileNotFoundException or DirectoryNotFoundException) &&
                    navigation.Origin == FolderNavigationOrigin.Back)
                {
                    var availability = await Task.Run(() => FolderNavigationHistoryCoordinator.ProbeBackTarget(folder));
                    if (!IsPreparationCurrent()) return;
                    if (availability == FolderAvailability.Missing)
                    {
                        navigation.TargetMissing = true;
                        return;
                    }
                }
                StatusText = $"读取文件夹失败: {ex.Message}";
                return;
            }
            if (!IsPreparationCurrent()) return;
        }
        var sw = Stopwatch.StartNew();
        PerfLogger.Log($"[LoadFolder] START folder={Path.GetFileName(folder)} showAll={ShowAllSubfolders}");
        var requestVersion = BeginFolderViewRequest();
        BeginFolderWorkScope(folder);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(CurrentFolderWorkToken, cancellationToken);
        var folderWorkToken = linked.Token;

        if (preparedFiles is null && !Directory.Exists(folder))
        {
            // Try to relocate if this was a previously imported folder
            var existingFolder = await Task.Run(() => FolderRepository.GetByPathAsync(folder));
            if (folderWorkToken.IsCancellationRequested || isCurrent?.Invoke() == false ||
                !IsFolderLocationRequestCurrent(navigation)) return;
            if (existingFolder != null)
            {
                StatusText = "文件夹路径已变更，请在侧边栏重新点击该文件夹以重定位";
            }
            else
            {
                StatusText = "文件夹不存在";
            }
            return;
        }

        var location = BrowseLocation.ForPhysical(folder);
        if (!preserveCoverSelection) ResetFolderCovers();
        var sameLocation = SameLocation(CurrentLocation, location);
        ClearVirtualBrowseProjection(clearSelection: !sameLocation);
        _virtualAvailability.Clear();
        if (!sameLocation || !HasPersonalRatingFilter && !IsSortByPersonalRating)
        {
            Images.Clear();
            _displayFilteredFiles = new();
            _filteredNavigationFiles = new();
            _displayFilterUnknownPaths = new(StringComparer.OrdinalIgnoreCase);
            DisplayFilterSourceCount = 0;
            DisplayFilterUnknownCount = 0;
            CurrentPage = 0;
            TotalPages = 0;
        }
        PublishAllFiles(new());
        _folderRatingFilter = null;
        _searchRatingFilter = null;
        NotifyDisplayFilterState();
        _pageManager.InvalidateCache();
        _hashPrecompute.ClearCache();
        TagCatalog.ClearAllTagCache();
        _metaCache.Clear();
        if (!BackgroundTasks.IsArtistMatchRunning)
            BackgroundStatusText = "";
        CommitPhysicalFolderLocation(folder, location, navigation);
        AppSettings.LastLocationKind = nameof(BrowseLocationKind.Physical);
        AppSettings.LastVirtualFolderId = null;
        AppSettings.LastFolder = folder;
        _ = RefreshFolderItemsAsync(CurrentFolderWorkToken);
        StartWatchingCurrentFolder();
        PerfLogger.Log($"[LoadFolder] 1-cleanup done {sw.ElapsedMilliseconds}ms");
        AppLogger.Memory($"LoadFolder.Cleanup {Path.GetFileName(folder)}");

        // 重置空闲定时器：用户停止切换 5 秒后执行维护任务
        ScheduleAutomaticMaintenance(TimeSpan.FromSeconds(5));

        await Task.Yield();
        if (folderWorkToken.IsCancellationRequested) return;
        PerfLogger.Log($"[LoadFolder] 2-yield done {sw.ElapsedMilliseconds}ms");

        // 线程池诊断
        ThreadPool.GetAvailableThreads(out var w, out var io);
        ThreadPool.GetMaxThreads(out var mw, out var mio);
        PerfLogger.Log($"[ThreadPool] workers={mw-w}/{mw} io-threads={mio-io}/{mio}");

        if (isCurrent?.Invoke() == false)
            return;

        if (preparedFiles is null)
        {
            try
            {
                folderInfo = await Task.Run(() => FolderRepository.GetByPathAsync(folder), folderWorkToken);
            }
            catch (OperationCanceledException) when (folderWorkToken.IsCancellationRequested) { return; }
        }
        if (folderWorkToken.IsCancellationRequested || isCurrent?.Invoke() == false) return;
        if (showAllSubfolders)
        {
            await RebuildFileListAsync(requestVersion, folder, true, folderWorkToken, folderInfo?.LastPageIndex,
                preparedFiles, preparedSort);
            PerfLogger.Log($"[SortPerf] total_time_to_first_visible_ms={sw.ElapsedMilliseconds} count={_allFiles.Count}");
            PerfLogger.Log($"[LoadFolder] END (showAll) total={_allFiles.Count} elapsed={sw.ElapsedMilliseconds}ms");
            return;
        }

        // Check if this folder already has FolderId markers in DB
        PerfLogger.Log($"[LoadFolder] 3-db-query-folder start {sw.ElapsedMilliseconds}ms");
        PerfLogger.Log($"[LoadFolder] 3-db-query-folder done {sw.ElapsedMilliseconds}ms");
        if (folderWorkToken.IsCancellationRequested || isCurrent?.Invoke() == false)
            return;
        var exts = FileTypeConstants.AllMediaExtensions.ToArray();

        // 磁盘枚举先行（<1ms），DB 查询在后台异步运行，不阻塞 LoadFolderAsync
        PerfLogger.Log($"[LoadFolder] disk-enum start {sw.ElapsedMilliseconds}ms");
        List<string> loadedFiles;
        var enumerationStopwatch = Stopwatch.StartNew();
        try
        {
            loadedFiles = preparedFiles ?? await Task.Run(() =>
            {
                var files = new List<string>();
                foreach (var file in Directory.EnumerateFiles(folder, "*.*", SearchOption.TopDirectoryOnly))
                {
                    if (folderWorkToken.IsCancellationRequested)
                        return files;
                    if (exts.Contains(Path.GetExtension(file).ToLower()))
                        files.Add(file);
                }
                return files;
            }, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            AppLogger.Memory($"[FolderWork] load canceled folder={Path.GetFileName(folder)}");
            return;
        }
        catch (Exception ex)
        {
            if (!folderWorkToken.IsCancellationRequested) StatusText = $"读取文件夹失败: {ex.Message}";
            return;
        }
        if (folderWorkToken.IsCancellationRequested || isCurrent?.Invoke() == false ||
            !IsFolderViewRequestCurrent(requestVersion, folder, showAllSubfolders)) return;
        PerfLogger.Log($"[SortPerf] enumeration_ms={enumerationStopwatch.ElapsedMilliseconds} count={loadedFiles.Count} recursive=false");
        var loadedSnapshot = preparedSort ??
            await TrySortFolderFilesAsync(loadedFiles, requestVersion, folder, showAllSubfolders, folderWorkToken);
        if (loadedSnapshot is null) return;
        if (folderWorkToken.IsCancellationRequested || isCurrent?.Invoke() == false ||
            !IsFolderViewRequestCurrent(requestVersion, folder, showAllSubfolders)) return;
        PublishAllFiles(loadedFiles, loadedSnapshot);
        PerfLogger.Log($"[LoadFolder] disk-enum done count={_allFiles.Count} {sw.ElapsedMilliseconds}ms");
        AppLogger.Memory($"LoadFolder.DiskEnum count={_allFiles.Count}");

        if (!await UpdateDisplayFilterCoreAsync(isCurrent: () => !folderWorkToken.IsCancellationRequested &&
            isCurrent?.Invoke() != false && IsFolderViewRequestCurrent(requestVersion, folder, showAllSubfolders))) return;
        SetDisplayPaging();
        if (ActiveFileList.Count == 0)
        {
            _isNavigating = true;
            CurrentPage = 0;
            _isNavigating = false;
            Images = new();
            LoadedInfoText = "";
            StatusText = HasDisplayFilter ? "没有符合当前筛选的文件" : "该文件夹内没有媒体文件";
            return;
        }
        StatusText = DisplayFilterCountText;

        // 立即显示第一页 — 无后台 Task.Run，和 ShowAll 路径一致
        PerfLogger.Log($"[LoadFolder] A-before-getstart {sw.ElapsedMilliseconds}ms tid={Environment.CurrentManagedThreadId}");
        int startPage = GetStartPageForLoadedFolder(preferredFilePath, folderInfo?.LastPageIndex);
        PerfLogger.Log($"[LoadFolder] A-before-showpage page={startPage} {sw.ElapsedMilliseconds}ms");
        PerfLogger.Log($"[LoadFolder] show-page start page={startPage} {sw.ElapsedMilliseconds}ms");
        var firstPageStopwatch = Stopwatch.StartNew();
        await ShowPageAsync(startPage);
        PerfLogger.Log($"[SortPerf] first_page_ms={firstPageStopwatch.ElapsedMilliseconds} page={startPage}");
        PerfLogger.Log($"[SortPerf] total_time_to_first_visible_ms={sw.ElapsedMilliseconds} count={_allFiles.Count}");

        PerfLogger.Log($"[LoadFolder] END total={_allFiles.Count} elapsed={sw.ElapsedMilliseconds}ms");
        AppLogger.Memory($"LoadFolder.End total={_allFiles.Count}");
    }

    /// <summary>Public wrapper for code-behind: sync current folder and refresh UI, then compute missing hashes</summary>
    public async Task SyncCurrentFolderAsync()
    {
        var folderWorkToken = CurrentFolderWorkToken;
        if (string.IsNullOrEmpty(CurrentFolder)) return;
        var fi = await FolderRepository.GetByPathAsync(CurrentFolder);
        if (fi == null) return;
        var exts = FileTypeConstants.AllMediaExtensions.ToArray();
        await SyncFolderAsync(CurrentFolder, fi.Id, exts, folderWorkToken);

        RunBackgroundSafe("sync-current-folder-hash", folderWorkToken, async token =>
        {
            await Task.Delay(3000, token);
            await PrecomputeHashesAsync(token, fi.Id);
        });
    }

    public void ClearSearchHighlight() => FolderSidebar.TreeIndex.ClearHighlights(FolderTree);

    private void CaptureSelectionForNextPageRefresh()
    {
        var selected = Images
            .Where(i => i.IsSelected && !string.IsNullOrWhiteSpace(i.FilePath))
            .Select(i => i.FilePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var path in selected)
            _selectedFilePaths.Add(path);
        _pendingSelectionRestorePaths = selected.Count > 0 ? selected : null;
        QueueDetailsSelectionRefresh();
    }

    private void RestorePendingSelection(IEnumerable<ImageViewItem> items)
    {
        var selectedPaths = _pendingSelectionRestorePaths;
        _pendingSelectionRestorePaths = null;
        if (selectedPaths is not { Count: > 0 }) return;

        foreach (var item in items)
        {
            if (selectedPaths.Contains(item.FilePath))
            {
                _selectedFilePaths.Add(item.FilePath);
                item.IsSelected = true;
            }
        }
        QueueDetailsSelectionRefresh();
    }

    public Task<FolderTreeNode?> ExpandAndHighlightFolderAsync(
        string targetPath,
        bool syncSelection = false,
        bool forceScroll = false,
        Func<bool>? isCurrent = null) =>
        FolderSidebar.Sidebar.ExpandAndHighlightFolderAsync(targetPath, syncSelection, forceScroll, isCurrent);

    public Task RebuildFileListAsync()
    {
        if (IsVirtualLocation) return RefreshVirtualLocationAsync();
        var requestVersion = BeginFolderViewRequest();
        return RebuildFileListAsync(requestVersion, CurrentFolder, ShowAllSubfolders, CurrentFolderWorkToken);
    }

    private async Task RebuildFileListAsync(
        int requestVersion,
        string folderPath,
        bool showAllSubfolders,
        CancellationToken folderWorkToken = default,
        int? preferredPage = null,
        List<string>? preparedFiles = null,
        FileSortSnapshot? preparedSort = null)
    {
        if (preparedFiles is null && (string.IsNullOrEmpty(folderPath) || !Directory.Exists(folderPath)))
            return;

        if (folderWorkToken.IsCancellationRequested)
            return;
        var enumerationStopwatch = Stopwatch.StartNew();
        FileEnumerationResult rebuildEnumResult;
        if (preparedFiles is not null)
        {
            rebuildEnumResult = new FileEnumerationResult(preparedFiles, false);
        }
        else if (showAllSubfolders)
        {
            rebuildEnumResult = await FolderContentOperations.EnumerateMediaFilesAsync(folderPath, recursive: true, folderWorkToken);
        }
        else
        {
            rebuildEnumResult = await Task.Run(() =>
            {
                var files = new List<string>();
                foreach (var file in Directory.EnumerateFiles(folderPath, "*.*", SearchOption.TopDirectoryOnly))
                {
                    if (folderWorkToken.IsCancellationRequested)
                        return new FileEnumerationResult(files, true);
                    if (FileTypeConstants.IsMediaFile(file))
                        files.Add(file);
                }
                return new FileEnumerationResult(files, folderWorkToken.IsCancellationRequested);
            }, CancellationToken.None);
        }
        if (rebuildEnumResult.Canceled)
            return;
        var rebuiltFiles = rebuildEnumResult.Files;
        PerfLogger.Log($"[SortPerf] enumeration_ms={enumerationStopwatch.ElapsedMilliseconds} count={rebuiltFiles.Count} recursive={showAllSubfolders}");

        if (folderWorkToken.IsCancellationRequested ||
            !IsFolderViewRequestCurrent(requestVersion, folderPath, showAllSubfolders))
            return;

        var rebuiltSnapshot = preparedSort ??
            await TrySortFolderFilesAsync(rebuiltFiles, requestVersion, folderPath, showAllSubfolders, folderWorkToken);
        if (rebuiltSnapshot is null) return;
        if (folderWorkToken.IsCancellationRequested ||
            !IsFolderViewRequestCurrent(requestVersion, folderPath, showAllSubfolders))
            return;

        PublishAllFiles(rebuiltFiles, rebuiltSnapshot);
        AppLogger.Memory($"RebuildList count={rebuiltFiles.Count}");
        CaptureSelectionForNextPageRefresh();
        var firstPageStopwatch = Stopwatch.StartNew();
        if (!await RebuildDisplayFilterAsync(preferredPage ?? CurrentPage, isCurrent: () =>
            !folderWorkToken.IsCancellationRequested && IsFolderViewRequestCurrent(requestVersion, folderPath, showAllSubfolders))) return;
        PerfLogger.Log($"[SortPerf] first_page_ms={firstPageStopwatch.ElapsedMilliseconds} page={CurrentPage}");
        if (folderWorkToken.IsCancellationRequested ||
            !IsFolderViewRequestCurrent(requestVersion, folderPath, showAllSubfolders)) return;

        // Load tags in background — page already visible, tags fill in asynchronously
        if (showAllSubfolders)
        {
            RunBackgroundSafe("show-all-tags", folderWorkToken, async token =>
            {
                token.ThrowIfCancellationRequested();
                var tagMap = await _metaRepo.GetTagMapByFolderAsync(folderPath);
                if (token.IsCancellationRequested ||
                    !IsFolderViewRequestCurrent(requestVersion, folderPath, showAllSubfolders))
                    return;
                int loadedCount = TagCatalog.SeedMissingTags(tagMap);
                    if (loadedCount > 0)
                    {
                        // Refresh current page to show newly loaded tags
                        _ = _dispatcher.InvokeAsync(() =>
                        {
                            if (token.IsCancellationRequested ||
                                !IsFolderViewRequestCurrent(requestVersion, folderPath, showAllSubfolders)) return;
                            foreach (var item in Images)
                            {
                                if (tagMap.TryGetValue(item.FilePath, out var tags))
                                {
                                    item.Tags = new List<string>(tags);
                                    item.NotifyAll();
                                }
                            }
                            StatusText = $"总文件数: {_allFiles.Count} (含子文件夹) | 标签: {loadedCount}";
                        });
                    }

                    // Automatic hashes are scheduled by PublishAllFiles after genuine idle.
            });
        }
    }

    private int _fileSortMetadataVersion;

    private void InvalidateFileSortSnapshot()
    {
        _fileSortSnapshot = null;
        Interlocked.Increment(ref _fileSortMetadataVersion);
    }

    private async Task<FileSortSnapshot?> TrySortFolderFilesAsync(
        List<string> files, int requestVersion, string folder, bool recursive, CancellationToken token)
    {
        try
        {
            return await SortFilesUsingCurrentSettingsAsync(files, recursive, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && IsFolderViewRequestCurrent(requestVersion, folder, recursive))
                StatusText = $"读取排序数据失败：{ex.Message}";
        }
        return null;
    }

    private void PublishAllFiles(
        List<string> files,
        FileSortSnapshot? snapshot = null,
        bool contentChanged = true)
    {
        _allFiles = files;
        if (!contentChanged)
        {
            _fileSortSnapshot = snapshot?.MutationVersion == _fileListMutationVersion ? snapshot : null;
            return;
        }

        var mutationVersion = Interlocked.Increment(ref _fileListMutationVersion);
        _fileSortSnapshot = snapshot?.MutationVersion == mutationVersion ? snapshot : null;
        InvalidateAutomaticMaintenance();
    }

    private async Task<FileSortSnapshot> BuildFileSortSnapshotAsync(
        IReadOnlyList<string> files,
        bool showAllSubfolders,
        int mutationVersion,
        bool useFolderQuery,
        CancellationToken cancellationToken = default,
        MediaScopeSnapshot? mediaScope = null,
        BrowseLocation? destination = null)
    {
        var cached = new Dictionary<string, ImageMeta>(StringComparer.OrdinalIgnoreCase);
        if (destination is null)
            foreach (var pair in _metaCache)
                cached[pair.Key] = pair.Value;

        var source = mediaScope ?? (destination is null ? _browseScope : null);
        var sourceKey = source?.Location.CacheKey ?? (destination ?? CurrentLocation)?.CacheKey;
        var root = destination is null ? CurrentFolder : destination.PhysicalPath;
        return await _fileSortSnapshotBuilder.BuildAsync(
            files,
            root,
            showAllSubfolders,
            mutationVersion,
            _metaRepo,
            useFolderQuery,
            cached,
            destination is null && source == _browseScope ? _fileSortSnapshot : null,
            cancellationToken,
            sourceKey,
            source?.Location.Kind == BrowseLocationKind.Virtual ? source.ByPath : null).ConfigureAwait(false);
    }

    private int BeginFolderViewRequest()
    {
        Interlocked.Increment(ref _scopeContentVersion);
        InvalidateSearchRequest();
        if (IsRegionSearchActive) SuspendRegionSearch();
        InvalidateAutomaticMaintenance();
        CancelDisplayFilter();
        InvalidateFileSortSnapshot();
        InvalidateContinuousDisplayGeometry();
        SearchWorkspace.ResultNavigator.IncrementNavigationVersion();
        return Interlocked.Increment(ref _folderViewRequestVersion);
    }

    private int BeginSortRequest()
    {
        CancelDisplayFilter();
        InvalidateContinuousDisplayGeometry();
        SearchWorkspace.ResultNavigator.IncrementNavigationVersion();
        var nextCts = CancellationTokenSource.CreateLinkedTokenSource(CurrentFolderWorkToken);
        var previousCts = Interlocked.Exchange(ref _sortCts, nextCts);
        previousCts.Cancel();
        previousCts.Dispose();
        return Interlocked.Increment(ref _sortRequestVersion);
    }

    private CancellationToken BeginFolderWorkScope(string folderPath)
    {
        var oldCts = Interlocked.Exchange(ref _folderWorkCts, new CancellationTokenSource());
        try
        {
            oldCts.Cancel();
            AppLogger.Memory($"[FolderWork] cancel old folder={Path.GetFileName(CurrentFolder ?? "")}");
        }
        catch { }
        finally
        {
            oldCts.Dispose();
        }

        _pageManager.CancelCurrentLoads();
        _idleTimer?.Stop();
        return _folderWorkCts.Token;
    }

    internal CancellationToken CurrentFolderWorkToken => Volatile.Read(ref _folderWorkCts).Token;

    private void RunBackgroundSafe(string name, CancellationToken ct, Func<CancellationToken, Task> work)
    {
        if (ct.IsCancellationRequested)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                await work(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                AppLogger.Memory($"[Background] canceled name={name}");
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"[Background] failed name={name}: {ex.Message}");
            }
        }, CancellationToken.None);
    }


}
