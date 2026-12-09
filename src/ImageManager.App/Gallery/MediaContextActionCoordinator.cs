using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using ImageManager.App.Controls;
using ImageManager.App.Helpers;
using ImageManager.App.Models;
using ImageManager.App.ViewModels;
using ImageManager.App.Views;
using ImageManager.App.Views.Settings;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;

namespace ImageManager.App.Gallery;

/// <summary>
/// Coordinates thumbnail context-menu commands, preview window launching, clipboard/Explorer actions, and detail-pane actions.
/// </summary>
internal sealed class MediaContextActionCoordinator
{
    private readonly Window _owner;
    private readonly Func<MainWindowViewModel> _getVm;
    private readonly Func<bool> _isWindowClosing;
    private readonly Func<string, int> _findActiveFileIndex;
    private readonly Func<ImageViewItem, Point?, Task<bool>> _editSingleTagAsync;
    private readonly Func<List<ImageViewItem>, Task> _editBatchTagsAsync;
    private readonly Func<string?, Task> _openRegionSearchAsync;
    private readonly Func<string, Task> _openRegionImageSearchAsync;
    private readonly Func<string, SimilaritySearchMode?, Task> _searchSimilarAsync;
    private readonly Func<string?, Task<bool>> _tryOpenFolderPathAsync;
    private readonly Func<Window, Task<bool>> _createVirtualRootAsync;
    private readonly Action<string, Exception> _reportVirtualFolderError;
    private Action? _detachSharedMenuTarget;

    public MediaContextActionCoordinator(
        Window owner, Func<MainWindowViewModel> getVm, Func<bool> isWindowClosing,
        Func<string, int> findActiveFileIndex, Func<ImageViewItem, Point?, Task<bool>> editSingleTagAsync,
        Func<List<ImageViewItem>, Task> editBatchTagsAsync, Func<string?, Task> openRegionSearchAsync,
        Func<string, Task> openRegionImageSearchAsync, Func<string, SimilaritySearchMode?, Task> searchSimilarAsync,
        Func<string?, Task<bool>> tryOpenFolderPathAsync, Func<Window, Task<bool>> createVirtualRootAsync,
        Action<string, Exception> reportVirtualFolderError)
    {
        _owner = owner;
        _getVm = getVm;
        _isWindowClosing = isWindowClosing;
        _findActiveFileIndex = findActiveFileIndex;
        _editSingleTagAsync = editSingleTagAsync;
        _editBatchTagsAsync = editBatchTagsAsync;
        _openRegionSearchAsync = openRegionSearchAsync;
        _openRegionImageSearchAsync = openRegionImageSearchAsync;
        _searchSimilarAsync = searchSimilarAsync;
        _tryOpenFolderPathAsync = tryOpenFolderPathAsync;
        _createVirtualRootAsync = createVirtualRootAsync;
        _reportVirtualFolderError = reportVirtualFolderError;
    }

    public List<string> GetSelectedFilePaths() =>
        _getVm().GetValidSelectedFilePaths().Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public MediaAvailability GetAvailability(string path) => _getVm().GetMediaAvailability(path);

    public bool IsSourceAvailable(string path) => IsSourceAvailable(_getVm(), path);

    private static bool IsSourceAvailable(MainWindowViewModel vm, string path) =>
        vm.GetMediaAvailability(path) is MediaAvailability.Available or MediaAvailability.Unknown;

    public string? SourceUnavailableMessage(string path) => GetAvailability(path) switch
    {
        MediaAvailability.Missing => $"源文件缺失：{path}",
        MediaAvailability.Unreadable => $"无法读取源文件：{path}",
        _ => null
    };

    public bool RequireMediaSources(IEnumerable<string> paths)
    {
        var message = paths.Select(SourceUnavailableMessage).FirstOrDefault(error => error != null);
        if (message == null) return true;
        _getVm().StatusText = message;
        return false;
    }

    public List<string> GetTargetFilePathsForContextMenu(ImageViewItem clickedItem)
    {
        var selectedPaths = GetSelectedFilePaths();
        return selectedPaths.Count > 1 && _getVm().IsFileSelected(clickedItem.FilePath)
            ? selectedPaths
            : [clickedItem.FilePath];
    }

    /// <summary>
    /// Creates lightweight items only for APIs that still require ImageViewItem.
    /// This deliberately never walks ContinuousImageItemSource, whose uncached
    /// entries must remain unmaterialized in continuous mode.
    /// </summary>
    public static List<ImageViewItem> CreateTemporaryImageItems(IEnumerable<string> filePaths) =>
        filePaths.Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => new ImageViewItem { FilePath = path, FileName = Path.GetFileName(path) })
            .ToList();

    public async Task<List<ImageViewItem>> CreateTemporaryImageItemsAsync(IEnumerable<string> filePaths, bool loadTags)
    {
        var items = CreateTemporaryImageItems(filePaths);
        if (!loadTags || items.Count == 0) return items;
        var tagsByPath = await _getVm().EnsureTagsLoadedAsync(items.Select(item => item.FilePath).ToList());
        foreach (var item in items)
            if (tagsByPath.TryGetValue(item.FilePath, out var tags))
                item.Tags = new List<string>(tags);
        return items;
    }

    public async Task OpenPreviewForFileAsync(string filePath)
    {
        var vm = _getVm();
        var activeSnapshot = vm.ActiveFileList.ToArray();
        var isVirtualLocation = vm.IsVirtualLocation;
        // The built-in preview only decodes images. Video and music remain in
        // the browser and open through their system-default handlers.
        // Capture vm on the UI thread: calling _getVm() inside Task.Run reads Window.DataContext off-thread.
        var (fileList, index) = await Task.Run(() => BuildPreviewFileList(
            activeSnapshot,
            filePath,
            p => !isVirtualLocation || IsSourceAvailable(vm, p)));
        if (fileList.Count == 0) return;

        var win = PreviewWindow.Create(fileList, index);
        if (vm.AppSettings.PreviewWidth > 0) win.Width = vm.AppSettings.PreviewWidth;
        if (vm.AppSettings.PreviewHeight > 0) win.Height = vm.AppSettings.PreviewHeight;

        var pv = (PreviewViewModel)win.DataContext!;
        pv.SavedLeft = vm.AppSettings.PreviewLeft;
        pv.SavedTop = vm.AppSettings.PreviewTop;
        win.WindowStartupLocation = WindowStartupLocation.Manual;
        if (!double.IsNaN(pv.SavedLeft))
        {
            win.Position = new PixelPoint((int)pv.SavedLeft, (int)pv.SavedTop);
        }
        else
        {
            var bounds = (_owner.Screens.ScreenFromVisual(_owner) ?? _owner.Screens.Primary)?.WorkingArea
                ?? new PixelRect(0, 0, 1920, 1080);
            win.Position = new PixelPoint(
                bounds.X + (bounds.Width - (int)win.Width) / 2,
                bounds.Y + (bounds.Height - (int)win.Height) / 2);
        }

        // Use Show instead of ShowDialog to avoid Avalonia bug #19255 where ShowDialog ignores Window.Position on Windows.
        var tcs = new TaskCompletionSource<bool>();
        win.Closed += (_, _) =>
        {
            vm.AppSettings.PreviewWidth = win.Width;
            vm.AppSettings.PreviewHeight = win.Height;
            // Position saved during OnClosing (win.Position is stale in Closed)
            vm.AppSettings.PreviewLeft = pv.SavedLeft;
            vm.AppSettings.PreviewTop = pv.SavedTop;
            _ = vm.SaveSettingsAsync();
            tcs.TrySetResult(true);
        };
        win.Show(_owner);
        await tcs.Task;
    }

    internal static (List<string> FileList, int TargetIndex) BuildPreviewFileList(
        IReadOnlyList<string> activeSnapshot,
        string targetFilePath,
        Func<string, bool> isSourceAvailable)
    {
        var images = new List<string>(activeSnapshot.Count);
        int targetIndex = 0;
        for (var i = 0; i < activeSnapshot.Count; i++)
        {
            var p = activeSnapshot[i];
            if (!FileTypeConstants.IsImageFile(p) || !isSourceAvailable(p))
                continue;
            if (string.Equals(p, targetFilePath, StringComparison.OrdinalIgnoreCase))
                targetIndex = images.Count;
            images.Add(p);
        }
        return (images, targetIndex);
    }

    public async Task OpenMediaFileAsync(string filePath)
    {
        if (!RequireMediaSources([filePath]) || !File.Exists(filePath)) return;
        if (FileTypeConstants.IsVideoFile(filePath) || FileTypeConstants.IsMusicFile(filePath))
        {
            try { Process.Start(new ProcessStartInfo { FileName = filePath, UseShellExecute = true }); }
            catch (Exception ex) { AppLogger.Error($"Failed to open media file: {ex.Message}"); }
        }
        else
        {
            await OpenPreviewForFileAsync(filePath);
        }
    }

    public async Task DeleteSelectedFilesAsync(IEnumerable<string> filePaths)
    {
        var targets = filePaths.ToArray();
        if (RequireMediaSources(targets)) await _getVm().DeleteFilesAsync(targets);
    }

    public async Task CopySelectedImagesToClipboardAsync()
    {
        var selectedPaths = GetSelectedFilePaths();
        if (selectedPaths.Count > 0 && RequireMediaSources(selectedPaths))
            await CopyFilesToClipboardAsync(selectedPaths, useSingleFileApi: false);
    }

    public async Task CopyImageToClipboardAsync(string filePath)
    {
        if (RequireMediaSources([filePath]) && File.Exists(filePath))
            await CopyFilesToClipboardAsync([filePath], useSingleFileApi: true);
    }

    private async Task CopyFilesToClipboardAsync(IReadOnlyList<string> filePaths, bool useSingleFileApi)
    {
        var topLevel = TopLevel.GetTopLevel(_owner);
        if (topLevel?.Clipboard is not { } clipboard || topLevel.StorageProvider is not { } storageProvider) return;
        try
        {
            var pathSnapshot = filePaths.ToArray();
            var storageFiles = await Task.Run(async () =>
            {
                var resolved = new List<IStorageFile>(pathSnapshot.Length);
                foreach (var filePath in pathSnapshot)
                {
                    var sf = await storageProvider.TryGetFileFromPathAsync(filePath).ConfigureAwait(false);
                    if (sf != null) resolved.Add(sf);
                }
                return resolved;
            });
            if (storageFiles.Count == 0) return;
            if (useSingleFileApi) await clipboard.SetFileAsync(storageFiles[0]);
            else await clipboard.SetFilesAsync(storageFiles);
        }
        catch (Exception ex) { AppLogger.Warn($"复制文件到剪贴板失败: {ex.Message}"); }
    }

    public static void OpenInExplorer(string filePath)
    {
        try { Process.Start("explorer.exe", $"/select,\"{filePath}\""); }
        catch (Exception ex) { AppLogger.Warn($"在资源管理器中打开失败: {filePath}, {ex.Message}"); }
    }

    public void OpenSharedThumbnailContextMenu(ContextMenu menu, Control target, ImageViewItem item)
    {
        menu.PlacementTarget = target;
        menu.DataContext = item;
        menu.Open(target);
    }

    public void UpdateThumbnailContextMenu(ContextMenu menu, ImageViewItem clicked)
    {
        AttachSharedContextMenuLifecycle(menu, clicked);
        var vm = _getVm();
        var selection = GetTargetFilePathsForContextMenu(clicked);
        var missing = GetAvailability(clicked.FilePath) == MediaAvailability.Missing;
        var scoped = vm.TryCaptureVirtualMembershipScope(out _, out _);
        var canOperateOnSelection = selection.All(IsSourceAvailable);
        var unavailableMessage = selection.Select(SourceUnavailableMessage).FirstOrDefault(m => m != null);
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            var needsSource = item.Classes.Contains("needs-source");
            var needsSelectionSources = item.Classes.Contains("needs-selection-sources");
            if (needsSource || needsSelectionSources)
            {
                item.IsEnabled = needsSource ? IsSourceAvailable(clicked.FilePath) : canOperateOnSelection;
                ToolTip.SetTip(item, needsSource ? SourceUnavailableMessage(clicked.FilePath) : unavailableMessage);
                ToolTip.SetShowOnDisabled(item, true);
            }
            if (item.Classes.Contains("virtual-add")) item.IsVisible = vm.VirtualFolderRepository != null;
            if (item.Classes.Contains("recog-link")) item.IsVisible = vm.AiWorkspace.RecognitionLibraryRepository != null;
            if (item.Classes.Contains("virtual-remove"))
            {
                item.IsVisible = scoped;
                item.Header = missing ? "移除失效关联…" : "从合集中移除…";
            }
            if (item.Classes.Contains("virtual-relink")) item.IsVisible = missing && vm.GetMediaId(clicked.FilePath) != null;
        }
    }

    /// <summary>
    /// SharedThumbnailContextMenu 通过 menu.Open(card) 打开而非挂在 card.ContextMenu 上，
    /// 虚拟化回收/卸载卡片时 Avalonia 不会自动关闭它；此处在目标卡片脱离视觉树或 DataContext 切换时立即关闭。
    /// </summary>
    private void AttachSharedContextMenuLifecycle(ContextMenu menu, ImageViewItem clicked)
    {
        _detachSharedMenuTarget?.Invoke();
        _detachSharedMenuTarget = null;
        if (menu.PlacementTarget is not Control target)
            return;

        void CloseIfOwned()
        {
            if (menu.IsOpen && ReferenceEquals(menu.PlacementTarget, target))
                menu.Close();
        }

        void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => CloseIfOwned();
        void OnDataContextChanged(object? sender, EventArgs e)
        {
            if (!ReferenceEquals(target.DataContext, clicked))
                CloseIfOwned();
        }
        void OnMenuClosed(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            _detachSharedMenuTarget?.Invoke();
            _detachSharedMenuTarget = null;
        }

        target.DetachedFromVisualTree += OnDetached;
        target.DataContextChanged += OnDataContextChanged;
        menu.Closed += OnMenuClosed;
        _detachSharedMenuTarget = () =>
        {
            target.DetachedFromVisualTree -= OnDetached;
            target.DataContextChanged -= OnDataContextChanged;
            menu.Closed -= OnMenuClosed;
        };
    }

    public async Task AddToVirtualFolderAsync(ImageViewItem clicked)
    {
        var vm = _getVm();
        if (vm.VirtualFolderRepository is not { } repository) return;
        var paths = GetTargetFilePathsForContextMenu(clicked);
        if (!RequireMediaSources(paths)) return;
        try
        {
            var selection = await vm.ResolveMediaReferencesAsync(paths);
            using var model = new VirtualFolderPickerViewModel(repository, selection.Count,
                (id, ct) => vm.AddToVirtualFolderAsync(id, selection, ct));
            var window = new VirtualFolderPickerWindow
            {
                DataContext = model, CreateRootAsync = owner => _createVirtualRootAsync(owner)
            };
            await window.ShowDialog<bool>(_owner);
        }
        catch (Exception ex) { _reportVirtualFolderError("打开合集选择器失败", ex); }
    }

    public async Task LinkSelectedImagesToLibraryAsync(ImageViewItem clicked, LibraryBuildTarget target)
    {
        var vm = _getVm();
        if (vm.AiWorkspace.RecognitionLibraryRepository is not { } repository) return;
        var imagePaths = GetTargetFilePathsForContextMenu(clicked)
            .Where(FileTypeConstants.IsImageFile).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (imagePaths.Count == 0) { vm.StatusText = "选中的项目中没有可用于建库的图片文件。"; return; }
        if (!RequireMediaSources(imagePaths)) return;

        try
        {
            await vm.AiWorkspace.EnsureRecognitionStoreSyncedAsync(target, vm.EnsureCharacterStoreLoaded);
            var selection = await vm.ResolveMediaReferencesAsync(imagePaths);
            var model = new RecognitionSamplePickerViewModel(repository, target, selection);
            var window = new RecognitionSamplePickerWindow { DataContext = model };
            if (await window.ShowDialog<bool>(_owner) && model.Result is { } res)
            {
                vm.StatusText = res.AddedCount > 0
                    ? $"已将 {res.AddedCount} 张图片链接到「{res.EntryName}」（请前往自定义识别库管理点击「开始建库」生效）"
                    : $"选中的图片均已在「{res.EntryName}」的样本列表中。";
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error($"链接建库样本失败: {ex}");
            vm.StatusText = $"链接建库样本失败: {ex.Message}";
        }
    }

    public async Task RemoveVirtualMembershipsAsync(IReadOnlyList<string> paths)
    {
        var vm = _getVm();
        if (vm.VirtualFolderRepository is not { } repository ||
            !vm.TryCaptureVirtualMembershipScope(out var root, out var recursive)) return;
        try
        {
            var references = await vm.ResolveMediaReferencesAsync(paths);
            var mediaPaths = references.Where(r => r.ImageMetaId.HasValue)
                .ToLookup(r => r.ImageMetaId!.Value, r => r.FilePath);
            var memberships = await repository.GetMembershipsAsync(root, recursive, mediaPaths.Select(g => g.Key).ToArray());
            if (memberships.Count == 0) { vm.StatusText = "当前范围内已无可移出的关联。"; return; }
            if (recursive)
            {
                var folderPaths = new Dictionary<long, string>();
                foreach (var folderId in memberships.Select(m => m.VirtualFolderId).Distinct())
                {
                    var ancestry = await repository.GetAncestorsAsync(folderId);
                    folderPaths[folderId] = string.Join(" / ", ancestry.Select(folder => folder.Name));
                }
                var candidates = memberships.Select(m => new VirtualMembershipRemovalWindow.Candidate(
                    m, mediaPaths[m.ImageMetaId].First(), folderPaths[m.VirtualFolderId]))
                    .OrderBy(c => c.FileName, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(c => c.FilePath, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(c => c.FolderPath, StringComparer.CurrentCultureIgnoreCase).ToArray();
                var selected = await new VirtualMembershipRemovalWindow(candidates).ShowDialog<VirtualFolderMembership[]?>(_owner);
                if (selected is not { Length: > 0 }) return;
                memberships = selected;
            }
            await vm.RemoveVirtualMembershipsAsync(root, recursive, memberships);
        }
        catch (Exception ex) { _reportVirtualFolderError("从合集中移除失败", ex); }
    }

    public async Task RelinkMissingMediaAsync(string path)
    {
        var vm = _getVm();
        if (GetAvailability(path) != MediaAvailability.Missing || vm.GetMediaId(path) is not { } id) return;
        try
        {
            var files = await _owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"为「{Path.GetFileName(path)}」选择新位置",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("支持的媒体")
                {
                    Patterns = FileTypeConstants.AllMediaExtensions.Select(ext => $"*{ext}").ToArray()
                }]
            });
            if (files.Count == 0) return;
            if (files[0].TryGetLocalPath() is not { } newPath) { vm.StatusText = "请选择本地媒体文件。"; return; }
            await vm.RelinkVirtualMediaAsync(id, path, newPath);
        }
        catch (Exception ex) { _reportVirtualFolderError("重新定位失败", ex); }
    }

    public async Task RegenerateThumbnailsForFilesAsync(IReadOnlyList<string> paths, bool musicCover = false)
    {
        if (!RequireMediaSources(paths) || paths.Count == 0) return;
        var vm = _getVm();
        var items = CreateTemporaryImageItems(paths);
        items.AddRange(vm.GetMaterializedThumbnailItems(paths));

        var result = await vm.PageManager.RegenerateThumbnailsAsync(items);
        vm.RefreshDetailsForFiles(paths, reloadThumbnail: true);
        vm.StatusText = $"{(musicCover ? "音乐封面" : "缩略图")}：已生成 {result.Generated} 个" +
            (result.NoArtwork > 0 ? $"，无封面 {result.NoArtwork} 个" : "") +
            (result.Failed > 0 ? $"，失败或取消 {result.Failed} 个" : "") +
            (result.InvalidationNotSaved > 0 ? "；缓存失效状态未保存，重启后可能恢复旧缓存" : "");
    }

    public async Task ClearSelectedTagsAsync(Func<string, Task<bool>> confirmAsync)
    {
        var vm = _getVm();
        var selectedPaths = GetSelectedFilePaths();
        if (selectedPaths.Count == 0) { vm.StatusText = "未选中图片"; return; }
        if (!await confirmAsync($"确定要清空 {selectedPaths.Count} 张选中图片的所有标签？")) return;
        AppLogger.Warn($"ClearSelectedTags confirmed count={selectedPaths.Count}");
        await vm.ClearTagsFromImagesBatchAsync(selectedPaths);
        AppLogger.Info($"ClearSelectedTags tag counts refreshed count={selectedPaths.Count}");
        vm.StatusText = $"已清空 {selectedPaths.Count} 张图片的标签";
    }

    public async Task SearchOnlineAsync(ImageViewItem item, string? engineTag)
    {
        if (!RequireMediaSources([item.FilePath]) || !File.Exists(item.FilePath) || string.IsNullOrEmpty(engineTag)) return;
        var vm = _getVm();
        vm.StatusText = "正在上传搜图...";
        if (await OnlineSearchHelper.SearchAsync(item.FilePath, engineTag))
        {
            vm.StatusText = "搜图结果已打开";
        }
        else
        {
            OnlineSearchHelper.OpenHomePage(engineTag);
            vm.StatusText = "已打开搜图页面，请手动上传图片";
        }
    }

    public async Task TransferFilesToFolderAsync(IReadOnlyList<string> filePaths, bool move)
    {
        if (!RequireMediaSources(filePaths)) return;
        var folders = await _owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = move ? "选择要移动到的目标文件夹（剪贴）" : "选择要复制到的目标文件夹", AllowMultiple = false
        });
        if (folders.Count == 0) return;

        var targetDir = folders[0].Path.LocalPath;
        var vm = _getVm();
        if (move) await vm.MoveFilesAsync(filePaths, targetDir);
        else await vm.CopyFilesAsync(filePaths, targetDir);
    }

    public async Task HandleDetailActionAsync(DetailPaneAction action, string? path, Control detailsPaneView)
    {
        var vm = _getVm();
        if (_isWindowClosing() || path is null || !vm.DetailsPane.IsOpen ||
            !StringComparer.OrdinalIgnoreCase.Equals(path, vm.DetailsPane.CurrentPath) ||
            (!vm.DetailsPane.IsFolder && _findActiveFileIndex(path) < 0))
            return;

        try
        {
            if (vm.DetailsPane.IsFolder)
            {
                await HandleFolderDetailActionAsync(vm, action, path);
                return;
            }
            if (action is not (DetailPaneAction.EditTags or DetailPaneAction.CopyPath or DetailPaneAction.Relink or
                DetailPaneAction.RemoveInvalidMembership) && !RequireMediaSources([path])) return;
            await HandleMediaDetailActionAsync(vm, action, path, detailsPaneView);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"预览栏操作失败: {ex.Message}");
            vm.StatusText = $"操作失败：{ex.Message}";
        }
    }

    private async Task HandleFolderDetailActionAsync(MainWindowViewModel vm, DetailPaneAction action, string path)
    {
        switch (action)
        {
            case DetailPaneAction.Open: await _tryOpenFolderPathAsync(path); break;
            case DetailPaneAction.CopyPath when _owner.Clipboard is { } cb:
                await cb.SetTextAsync(path);
                vm.StatusText = "已复制文件夹路径";
                break;
            case DetailPaneAction.Explorer when Directory.Exists(path):
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                break;
            case DetailPaneAction.RefreshFolder:
            case DetailPaneAction.RetryPreview:
                vm.RefreshFolderDetails(path);
                break;
        }
    }

    private async Task HandleMediaDetailActionAsync(MainWindowViewModel vm, DetailPaneAction action, string path, Control detailsPaneView)
    {
        switch (action)
        {
            case DetailPaneAction.Relink: await RelinkMissingMediaAsync(path); break;
            case DetailPaneAction.RemoveInvalidMembership: await RemoveVirtualMembershipsAsync([path]); break;
            case DetailPaneAction.Open: await OpenMediaFileAsync(path); break;
            case DetailPaneAction.EditTags when vm.DetailsPane.CanEditTags:
                var item = new ImageViewItem { FilePath = path, FileName = Path.GetFileName(path) };
                await _editSingleTagAsync(item, detailsPaneView.TranslatePoint(new Point(15, 49), _owner));
                break;
            case DetailPaneAction.RegionSearch: await _openRegionSearchAsync(path); break;
            case DetailPaneAction.SimilarContent: await _openRegionImageSearchAsync(path); break;
            case DetailPaneAction.Perceptual or DetailPaneAction.Semantic or DetailPaneAction.Atmosphere or DetailPaneAction.Color:
                if (!FileTypeConstants.IsImageFile(path)) break;
                vm.SelectSimilarityMode(Enum.Parse<SimilaritySearchMode>(action.ToString()));
                await _searchSimilarAsync(path, null);
                break;
            case DetailPaneAction.CopyPath when _owner.Clipboard is { } clipboard:
                await clipboard.SetTextAsync(path);
                vm.StatusText = "已复制当前文件路径";
                break;
            case DetailPaneAction.Explorer when File.Exists(path): OpenInExplorer(path); break;
            case DetailPaneAction.CopyToFolder or DetailPaneAction.MoveToFolder:
                await TransferFilesToFolderAsync([path], move: action == DetailPaneAction.MoveToFolder);
                break;
            case DetailPaneAction.RegenerateThumbnail:
                await RegenerateThumbnailsForFilesAsync([path], FileTypeConstants.IsMusicFile(path));
                break;
            case DetailPaneAction.RetryPreview: vm.DetailsPane.RetryPreview(); break;
            case DetailPaneAction.RetrySave: await vm.DetailsPane.RetrySaveAsync(); break;
        }
    }
}
