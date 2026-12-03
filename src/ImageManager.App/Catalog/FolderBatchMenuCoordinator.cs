using Avalonia.Controls;
using ImageManager.App.Helpers;
using ImageManager.App.ViewModels;
using ImageManager.App.Views.Settings;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.Catalog;

internal sealed record FolderMenuItems(
    MenuItem CollapseBranch, MenuItem AutoTag, MenuItem Character, MenuItem Artist,
    MenuItem StopArtist, MenuItem MatchAllArtists, MenuItem StopAllArtists, MenuItem ClearTags,
    MenuItem Video, MenuItem StopVideo, MenuItem PrewarmThumbnails, MenuItem StopPrewarmThumbnails);

/// <summary>
/// Coordinates folder context-menu batch jobs (auto-tag, hashing, tag clear, recognition, video frames, prewarm).
/// </summary>
internal sealed class FolderBatchMenuCoordinator
{
    private readonly Window _owner;
    private readonly Func<MainWindowViewModel?> _getVmOrNull;
    private readonly Func<MainWindowViewModel> _getVm;
    private readonly Func<FolderTreeNode?> _getContextMenuFolder;
    private readonly FolderMenuItems _menu;

    private int _autoTagRunVersion;
    private bool _lastAutoTagRecursive;
    // Accessed only on the UI thread; reserve before the first await and release in finally.
    private FolderOperationScope? _autoTagScope;
    private FolderOperationScope? _characterMatchScope;
    private FolderOperationScope? _artistMatchScope;
    private bool _artistMatchGlobalRunning;
    private FolderOperationScope? _clearTagsScope;
    private string? _videoOriginalFrameTargetName;
    private string? _videoOriginalFrameTargetPath;
    private int _videoOriginalFrameBatchRunning;
    private CancellationTokenSource? _videoOriginalFrameBatchCts;
    private string? _prewarmThumbnailsTargetName;
    private string? _prewarmThumbnailsTargetPath;
    private int _prewarmThumbnailsRunning;
    private CancellationTokenSource? _prewarmThumbnailsCts;

    public FolderBatchMenuCoordinator(
        Window owner, Func<MainWindowViewModel?> getVmOrNull, Func<MainWindowViewModel> getVm,
        Func<FolderTreeNode?> getContextMenuFolder, FolderMenuItems menu)
    {
        _owner = owner;
        _getVmOrNull = getVmOrNull;
        _getVm = getVm;
        _getContextMenuFolder = getContextMenuFolder;
        _menu = menu;
    }

    public void CancelActiveBatches()
    {
        _prewarmThumbnailsCts?.Cancel();
        _videoOriginalFrameBatchCts?.Cancel();
    }

    public void RefreshFolderMenuState()
    {
        var vm = _getVmOrNull();
        if (vm == null) return;
        _menu.CollapseBranch.IsEnabled = _getContextMenuFolder() is { } node &&
            VirtualFolderAndCardController.EnumerateTreeBranch(node, n => n.Children).Any(n => n.IsExpanded);
        _menu.AutoTag.IsEnabled = !vm.BackgroundTasks.IsAutoTagRunning;
        _menu.Character.IsEnabled = _characterMatchScope == null;
        var artistRunning = _artistMatchScope != null || _artistMatchGlobalRunning;
        _menu.Artist.IsEnabled = !artistRunning;
        _menu.StopArtist.IsVisible = _menu.StopArtist.IsEnabled = artistRunning;
        _menu.MatchAllArtists.IsEnabled = !artistRunning && _clearTagsScope == null;
        _menu.StopAllArtists.IsVisible = _menu.StopAllArtists.IsEnabled = artistRunning;
        _menu.ClearTags.IsEnabled = _clearTagsScope == null;

        var videoRunning = Volatile.Read(ref _videoOriginalFrameBatchRunning) != 0;
        _menu.Video.IsEnabled = !videoRunning;
        _menu.StopVideo.IsVisible = videoRunning;
        _menu.StopVideo.IsEnabled = _videoOriginalFrameBatchCts?.IsCancellationRequested == false;
        _menu.StopVideo.Header = $"停止视频原始帧生成：{_videoOriginalFrameTargetName}";
        ToolTip.SetTip(_menu.StopVideo, _videoOriginalFrameTargetPath);

        var prewarmRunning = Volatile.Read(ref _prewarmThumbnailsRunning) != 0;
        _menu.PrewarmThumbnails.IsEnabled = !prewarmRunning;
        _menu.StopPrewarmThumbnails.IsVisible = prewarmRunning;
        _menu.StopPrewarmThumbnails.IsEnabled = _prewarmThumbnailsCts?.IsCancellationRequested == false;
        _menu.StopPrewarmThumbnails.Header = $"停止媒体缩略图预生成：{_prewarmThumbnailsTargetName}";
        ToolTip.SetTip(_menu.StopPrewarmThumbnails, _prewarmThumbnailsTargetPath);
    }

    private FolderTreeNode? CaptureContextMenuFolder() => _getContextMenuFolder() is { } folder
        ? new FolderTreeNode { Path = folder.Path, DisplayName = folder.DisplayName, Alias = folder.Alias, DbId = folder.DbId }
        : null;

    private bool IsBlockedByTagClear(FolderOperationScope scope)
    {
        if (_clearTagsScope?.Overlaps(scope) != true) return false;
        _getVm().StatusText = "目标范围正在清空标签，请等待完成后再开始。";
        return true;
    }

    public async Task RenameFolderAsync()
    {
        var folder = CaptureContextMenuFolder();
        if (folder == null) return;
        var alias = await FolderActionDialog.ShowAliasAsync(_owner, folder.DisplayName, folder.Path, folder.Alias);
        if (alias == null) return;
        var vm = _getVm();
        try { await vm.UpdateFolderAliasAsync(folder.Path, string.IsNullOrWhiteSpace(alias) ? null : alias); }
        catch (Exception ex) { vm.StatusText = $"保存显示名称失败：{ex.Message}"; AppLogger.Error($"Folder alias failed: {ex}"); }
    }

    public async Task ArchiveFolderAsync(ListBox lstFolders)
    {
        var folder = _getContextMenuFolder();
        if (folder == null) return;
        if (!await FolderActionDialog.ShowConfirmAsync(_owner, "归档文件夹", folder.DisplayName, folder.Path,
            "归档后文件夹不会显示在左侧目录中，数据仍会保留，可在设置中恢复显示。", "归档")) return;
        lstFolders.SelectedItem = folder;
        await _getVm().ArchiveFolderCommand.ExecuteAsync(null);
    }

    public async Task ComputeAutoTagsForFolderAsync()
    {
        var vm = _getVm();
        var folder = CaptureContextMenuFolder();
        if (folder == null || vm.BackgroundTasks.IsAutoTagRunning) return;
        var recursive = await FolderActionDialog.ShowScopeAsync(_owner, "自动打标", folder.DisplayName, folder.Path,
            "为所选范围内的图片计算标签，自动跳过已打标图片。", "开始打标", _lastAutoTagRecursive);
        if (recursive == null) return;
        _lastAutoTagRecursive = recursive.Value;
        await RunAutoTagAsync(folder, null, recursive.Value);
    }

    public async Task ComputeHashesForFolderAsync()
    {
        var folder = CaptureContextMenuFolder();
        if (folder == null) return;
        var failedOnly = await FolderActionDialog.ShowHashModeAsync(_owner, folder.DisplayName, folder.Path);
        if (failedOnly == null) return;
        var vm = _getVm();
        try
        {
            if (failedOnly.Value) await vm.RecomputeFailedHashesForFolderAsync(folder);
            else await vm.ComputeHashesIncrementallyForFolderAsync(folder);
        }
        catch (Exception ex) { vm.StatusText = $"计算图片指纹失败：{ex.Message}"; AppLogger.Error($"Folder fingerprints failed: {ex}"); }
    }

    public async Task ClearFolderTagsAsync()
    {
        var vm = _getVm();
        var folder = CaptureContextMenuFolder();
        if (folder == null || _clearTagsScope != null) return;
        var recursive = await FolderActionDialog.ShowScopeAsync(_owner, "清空标签", folder.DisplayName, folder.Path,
            "将删除所选范围内的全部标签（包括手动和自动标签），并重置打标状态。图片和视频文件不会被删除。此操作无法撤销。", "清空标签");
        if (recursive == null) return;
        var scope = FolderOperationScope.ForFolder(folder.Path, recursive.Value);
        if (_clearTagsScope != null || _autoTagScope?.Overlaps(scope) == true || _characterMatchScope?.Overlaps(scope) == true ||
            _artistMatchGlobalRunning || _artistMatchScope?.Overlaps(scope) == true)
        {
            vm.StatusText = "目标范围正在打标、匹配角色/画师标签或清空标签，请等待完成后重试。";
            return;
        }
        _clearTagsScope = scope;
        RefreshFolderMenuState();
        try
        {
            var files = await GetFilesAsync(folder.Path, FileTypeConstants.IsMediaFile, recursive.Value);
            if (files.Count == 0) { vm.StatusText = "所选范围内没有图片或视频。"; return; }
            vm.StatusText = $"正在清空 {files.Count} 个文件的标签…";
            await vm.MediaTransfers.ClearFilesTagsAndStatusAsync(files);
            AppLogger.Info($"ClearFolderTags: folder={folder.Path}, recursive={recursive}, files={files.Count}");
            vm.StatusText = $"已清空 {files.Count} 个文件的标签。";
        }
        catch (Exception ex) { vm.StatusText = $"清空标签失败：{ex.Message}"; AppLogger.Error($"ClearFolderTags failed: {ex}"); }
        finally { _clearTagsScope = null; RefreshFolderMenuState(); }
    }

    public async Task MatchCharacterEmbeddingsRecursiveAsync()
    {
        var folder = CaptureContextMenuFolder();
        if (folder == null || _characterMatchScope != null) return;
        if (!await FolderActionDialog.ShowConfirmAsync(_owner, "匹配角色标签", folder.DisplayName, folder.Path,
            "将处理当前文件夹及所有子文件夹，使用已有图片向量与角色库匹配并添加角色标签。缺少向量的图片会跳过；请先准备图片向量和角色库。",
            "开始匹配")) return;
        var scope = FolderOperationScope.ForFolder(folder.Path, true);
        if (_characterMatchScope != null || IsBlockedByTagClear(scope)) return;
        _characterMatchScope = scope;
        RefreshFolderMenuState();
        try { await _getVm().BackgroundTasks.RunCharacterMatchAsync(folder.Path); }
        finally { _characterMatchScope = null; RefreshFolderMenuState(); }
    }

    private string? BuildLegacyArtistStoreWarning()
    {
        var vm = _getVm();
        return vm.AiWorkspace.HasLegacyArtistStoreDimensionMismatch
            ? $"检测到旧版 {vm.AiWorkspace.LoadedArtistStoreDimension} 维 (PixAI) 自训练画师库已停用；本次将跳过自训练库（若已启用兜底仍可使用内置 44k 画师头）。可在「AI → 画师嵌入库构建」中一键重建为 256 维 Kaloscope 3.0 画师库。"
            : null;
    }

    public async Task MatchArtistsRecursiveAsync()
    {
        var folder = CaptureContextMenuFolder();
        if (folder == null || _artistMatchScope != null || _artistMatchGlobalRunning) return;
        var mode = await FolderActionDialog.ShowArtistMatchModeAsync(_owner, folder.DisplayName, folder.Path, BuildLegacyArtistStoreWarning());
        if (mode == null) return;
        var scope = FolderOperationScope.ForFolder(folder.Path, true);
        if (_artistMatchScope != null || _artistMatchGlobalRunning || IsBlockedByTagClear(scope)) return;

        _artistMatchScope = scope;
        RefreshFolderMenuState();
        try { await _getVm().BackgroundTasks.RunArtistMatchAsync(folder.Path, mode.Value, recursive: true); }
        finally { _artistMatchScope = null; RefreshFolderMenuState(); }
    }

    public async Task MatchAllArtistsAsync()
    {
        var vm = _getVm();
        if (_artistMatchScope != null || _artistMatchGlobalRunning || _clearTagsScope != null)
        {
            vm.StatusText = _clearTagsScope != null ? "正在清空标签，请等待完成后再执行全库画师识别。" : "已有画师识别任务正在运行。";
            return;
        }
        var mode = await FolderActionDialog.ShowArtistMatchModeAsync(_owner, "全库图片", "全部未归档文件夹", BuildLegacyArtistStoreWarning());
        if (mode == null) return;
        if (_artistMatchScope != null || _artistMatchGlobalRunning || _clearTagsScope != null)
        {
            vm.StatusText = _clearTagsScope != null ? "正在清空标签，请等待完成后再执行全库画师识别。" : "已有画师识别任务正在运行。";
            return;
        }

        _artistMatchGlobalRunning = true;
        RefreshFolderMenuState();
        try { await vm.BackgroundTasks.RunArtistMatchAsync(null, mode.Value, recursive: true); }
        finally { _artistMatchGlobalRunning = false; RefreshFolderMenuState(); }
    }

    public void StopArtistMatch()
    {
        if (_artistMatchScope == null && !_artistMatchGlobalRunning) return;
        var vm = _getVm();
        vm.BackgroundTasks.CancelArtistMatch();
        vm.StatusText = "正在停止 Kaloscope 画师识别…";
    }

    public async Task ReleaseKaloscopeSessionAsync()
    {
        var vm = _getVm();
        await vm.AiWorkspace.ReleaseKaloscopeSessionAsync(msg => vm.StatusText = msg);
    }

    public void StopVideoOriginalFrames()
    {
        var cts = _videoOriginalFrameBatchCts;
        if (_videoOriginalFrameBatchRunning == 0 || cts == null) return;
        cts.Cancel();
        _getVm().StatusText = $"正在停止视频原始帧生成：{_videoOriginalFrameTargetName}…";
        RefreshFolderMenuState();
    }

    public void StopPrewarmMediaThumbnails()
    {
        var cts = _prewarmThumbnailsCts;
        if (_prewarmThumbnailsRunning == 0 || cts == null) return;
        cts.Cancel();
        _getVm().StatusText = $"正在停止媒体缩略图预生成：{_prewarmThumbnailsTargetName}…";
        RefreshFolderMenuState();
    }

    public async Task PrewarmMediaThumbnailsAsync()
    {
        var folder = CaptureContextMenuFolder();
        if (folder == null || _prewarmThumbnailsRunning != 0) return;
        if (!await FolderActionDialog.ShowConfirmAsync(_owner, "预生成媒体缩略图", folder.DisplayName, folder.Path,
            "将递归处理当前文件夹及所有子文件夹中的图片、视频和音乐。视频缺少原始帧时会安全跳过；运行中可在文件夹菜单中停止。",
            "开始预生成")) return;
        if (Interlocked.CompareExchange(ref _prewarmThumbnailsRunning, 1, 0) != 0) return;

        var batchCts = new CancellationTokenSource();
        _prewarmThumbnailsCts = batchCts;
        _prewarmThumbnailsTargetName = folder.DisplayName;
        _prewarmThumbnailsTargetPath = folder.Path;
        RefreshFolderMenuState();
        await RunMediaThumbnailPrewarmAsync(folder.Path, batchCts);
    }

    private async Task RunMediaThumbnailPrewarmAsync(string rootPath, CancellationTokenSource batchCts)
    {
        var vm = _getVm();
        var token = batchCts.Token;
        try
        {
            vm.StatusText = "正在扫描媒体文件…";
            vm.BackgroundStatusText = "";
            var paths = await Task.Run(() => FolderContentOperations.EnumerateMediaFiles(rootPath, recursive: true), token);
            token.ThrowIfCancellationRequested();
            if (paths.Count == 0) { vm.StatusText = "文件夹及子文件夹中没有支持的媒体文件"; return; }

            vm.StatusText = $"正在预生成 {paths.Count} 个媒体缩略图…";
            var progress = new CoalescingProgress<MediaThumbnailPrewarmProgress>(u =>
                vm.BackgroundStatusText = $"媒体缩略图 {u.Completed}/{u.Total} | 命中 {u.Cached} / 生成 {u.Generated} / 无封面 {u.NoPreview} / 跳过视频 {u.SkippedVideos} / 失败 {u.Failed}");
            try
            {
                var result = await vm.BackgroundTasks.PrewarmMediaThumbnailsAsync(paths, progress, token);
                progress.Stop();
                if (result is { } val)
                    vm.StatusText = $"媒体缩略图预生成完成: 总数 {val.Total}, 命中 {val.Cached}, 生成 {val.Generated}, 无封面 {val.NoPreview}, 跳过视频 {val.SkippedVideos}, 失败 {val.Failed}";
            }
            finally
            {
                progress.Stop();
            }
        }
        catch (OperationCanceledException) { vm.StatusText = "媒体缩略图预生成已停止"; }
        catch (Exception ex) { AppLogger.Error($"Media thumbnail prewarm failed: {ex}"); vm.StatusText = $"媒体缩略图预生成失败: {ex.Message}"; }
        finally
        {
            vm.BackgroundStatusText = "";
            _prewarmThumbnailsRunning = 0;
            _prewarmThumbnailsCts = null;
            _prewarmThumbnailsTargetName = _prewarmThumbnailsTargetPath = null;
            batchCts.Dispose();
            RefreshFolderMenuState();
        }
    }

    public async Task ComputeVideoOriginalFramesRecursiveAsync()
    {
        var folder = CaptureContextMenuFolder();
        if (folder == null || _videoOriginalFrameBatchRunning != 0) return;
        if (!await FolderActionDialog.ShowConfirmAsync(_owner, "生成视频原始帧", folder.DisplayName, folder.Path,
            "将处理当前文件夹及所有子文件夹中的视频，跳过已有原始帧缓存的视频。运行中可在文件夹菜单中停止。", "开始生成")) return;
        if (Interlocked.CompareExchange(ref _videoOriginalFrameBatchRunning, 1, 0) != 0) return;
        var batchCts = new CancellationTokenSource();
        _videoOriginalFrameBatchCts = batchCts;
        _videoOriginalFrameTargetName = folder.DisplayName;
        _videoOriginalFrameTargetPath = folder.Path;
        RefreshFolderMenuState();
        await RunVideoOriginalFrameBatchAsync(folder.Path, batchCts);
    }

    private async Task RunVideoOriginalFrameBatchAsync(string rootPath, CancellationTokenSource batchCts)
    {
        var vm = _getVm();
        var token = batchCts.Token;
        try
        {
            await App.UI.InvokeAsync(() => { vm.StatusText = "正在扫描视频文件..."; vm.BackgroundStatusText = ""; });
            var videos = await GetFilesAsync(rootPath, FileTypeConstants.IsVideoFile, recursive: true);
            token.ThrowIfCancellationRequested();
            await vm.BackgroundTasks.PrewarmVideoOriginalFramesAsync(videos, token);
        }
        catch (OperationCanceledException)
        {
            await App.UI.InvokeAsync(() => { vm.StatusText = "视频原始帧计算已停止"; vm.BackgroundStatusText = ""; });
        }
        catch (Exception ex)
        {
            AppLogger.Error($"VideoOriginalFrames batch error: {ex}");
            await App.UI.InvokeAsync(() => { vm.StatusText = $"视频原始帧计算失败: {ex.Message}"; vm.BackgroundStatusText = ""; });
        }
        finally
        {
            await App.UI.InvokeAsync(() =>
            {
                _videoOriginalFrameBatchRunning = 0;
                _videoOriginalFrameBatchCts = null;
                _videoOriginalFrameTargetName = _videoOriginalFrameTargetPath = null;
                batchCts.Dispose();
                RefreshFolderMenuState();
            });
        }
    }

    private static async Task<List<string>> GetFilesAsync(string root, Func<string, bool> predicate, bool recursive)
    {
        try
        {
            return await Task.Run(() =>
            {
                if (!recursive) return Directory.EnumerateFiles(root).Where(predicate).ToList();
                var files = new List<string>();
                var dirs = new Queue<string>();
                dirs.Enqueue(root);
                while (dirs.Count > 0)
                {
                    var dir = dirs.Dequeue();
                    try
                    {
                        foreach (var f in Directory.EnumerateFiles(dir)) if (predicate(f)) files.Add(f);
                        foreach (var sub in Directory.EnumerateDirectories(dir)) dirs.Enqueue(sub);
                    }
                    catch (Exception ex) { AppLogger.Warn($"扫描子目录失败: {dir}, {ex.Message}"); }
                }
                return files;
            });
        }
        catch (Exception ex) { AppLogger.Warn($"扫描目录文件失败: {root}, {ex.Message}"); return []; }
    }

    public async Task RunAutoTagAsync(FolderTreeNode? folder, List<string>? filePaths, bool recursive)
    {
        var vm = _getVm();
        if (vm.BackgroundTasks.IsAutoTagRunning) { vm.StatusText = "自动打标正在进行中"; return; }
        var scope = folder != null ? FolderOperationScope.ForFolder(folder.Path, recursive) : FolderOperationScope.ForFiles(filePaths ?? []);
        if (IsBlockedByTagClear(scope)) return;

        var runVersion = Interlocked.Increment(ref _autoTagRunVersion);
        vm.BackgroundTasks.IsAutoTagRunning = true;
        _autoTagScope = scope;
        RefreshFolderMenuState();
        try { await vm.BackgroundTasks.RunAutoTagAsync(folder?.DbId, folder?.Path, filePaths, recursive); }
        catch (Exception ex)
        {
            await App.UI.InvokeAsync(() => { vm.StatusText = $"打标失败: {ex.Message}"; AppLogger.Error($"AutoTag UI failed: {ex}"); });
        }
        finally
        {
            await App.UI.InvokeAsync(() =>
            {
                if (runVersion == Volatile.Read(ref _autoTagRunVersion))
                {
                    vm.BackgroundTasks.IsAutoTagRunning = false;
                    _autoTagScope = null;
                    RefreshFolderMenuState();
                }
            });
        }
    }
}
