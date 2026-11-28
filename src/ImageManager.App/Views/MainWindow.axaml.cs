using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ImageManager.App.Catalog;
using ImageManager.App.Controls;
using ImageManager.App.Gallery;
using ImageManager.App.Helpers;
using ImageManager.App.Models;
using ImageManager.App.Search;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.App.Views.Settings;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.Views;

public partial class MainWindow : Window
{
    private MainWindowViewModel Vm => (MainWindowViewModel)DataContext!;

    private readonly HoverPreviewController _hoverPreviewController;
    private readonly TagEditDialogCoordinator _tagEditDialogs;
    private readonly SettingsDialogCoordinator _settingsDialogs;
    private readonly VirtualFolderAndCardController _virtualAndCards;
    private readonly FolderBatchMenuCoordinator _folderBatchMenu;
    private readonly MediaContextActionCoordinator _mediaActions;
    private readonly GalleryViewportController _viewportController;
    private readonly GalleryScrollController _scrollController;
    private readonly WorkspaceLayoutController _layoutController;
    private readonly GallerySelectionAndDragController _selectionController;
    private readonly MainWindowKeyboardAndTreeNavController _keyboardAndTreeNavController;
    private readonly SearchBarInteractionController _searchBarController;
    private readonly ThumbnailAppearanceResourceSync _appearanceSync;

    // 下列私有字段与内部格式供控制协调器共享及原生集成测试通过反射读取/设置。
    private readonly SmoothScrollMotion _wheelMotion = new();
    private bool _wheelFramePending;
    private double? _detailDragWidth;
    private static readonly DataFormat<string> InternalMediaDragFormat =
        DataFormat.CreateStringApplicationFormat("image-manager-media-drag");
    private string? _internalMediaDragKey;
    private IReadOnlyCollection<MediaReference>? _internalMediaDragSelection;
    private ViewModels.FolderTreeNode? _rightClickedFolder;
    private bool _windowCloseStarted;
    private bool _windowCloseReady;

    public MainWindow()
    {
        InitializeComponent();
        _appearanceSync = new ThumbnailAppearanceResourceSync(this);
        _tagEditDialogs = new TagEditDialogCoordinator(this, () => Vm);
        _settingsDialogs = new SettingsDialogCoordinator(this, () => Vm);
        _virtualAndCards = new VirtualFolderAndCardController(
            this, LstFolders, LstVirtualFolders, () => Vm, () => _windowCloseStarted,
            GetInternalDragSelection, folder => _rightClickedFolder = folder);
        _folderBatchMenu = new FolderBatchMenuCoordinator(
            this, () => DataContext as MainWindowViewModel, () => Vm, () => GetContextMenuFolder(null),
            new FolderMenuItems(
                FolderCollapseBranchMenu, FolderAutoTagMenu, FolderCharacterMenu, FolderArtistMenu,
                FolderStopArtistMenu, MenuMatchAllArtistsItem, MenuStopAllArtistsItem, FolderClearTagsMenu,
                FolderVideoMenu, FolderStopVideoMenu, FolderPrewarmThumbnailsMenu, FolderStopPrewarmThumbnailsMenu));
        _mediaActions = new MediaContextActionCoordinator(
            this, () => Vm, () => _windowCloseStarted, FindActiveFileIndex,
            (item, placement) => EditTagForItemAsync(item, placement),
            EditTagsForItemsAsync,
            OpenRegionSearchAsync,
            OpenRegionImageSearchAsync,
            SearchSimilarForFileAsync,
            _virtualAndCards.TryOpenFolderPathAsync,
            owner => _virtualAndCards.CreateVirtualFolderAsync(owner, null),
            _virtualAndCards.ReportVirtualFolderError);
        _hoverPreviewController = new HoverPreviewController(
            this, RootGrid, HoverPreviewHost, HoverPreviewContent,
            () => DataContext as MainWindowViewModel,
            path => _mediaActions.IsSourceAvailable(path));

        _viewportController = new GalleryViewportController(
            new GalleryViewportControls(ThumbnailScrollViewer, ImagePanelHost, ItemsFolders, ItemsImages, ContinuousItemsImages),
            () => DataContext as MainWindowViewModel,
            () => Vm,
            () => _windowCloseStarted,
            () => _scrollController?.IsWheelAnimating ?? false,
            () => _detailDragWidth,
            reason => _scrollController?.StopWheelAnimation(reason),
            FindActiveFileIndex);
        _scrollController = new GalleryScrollController(
            this, ThumbnailScrollViewer, _wheelMotion,
            () => _wheelFramePending, pending => _wheelFramePending = pending,
            _viewportController, CloseHoverPreview,
            () => DataContext as MainWindowViewModel, () => Vm);
        _layoutController = new WorkspaceLayoutController(
            new WorkspaceLayoutControls(
                this, RootGrid, DetailsPaneView, DetailSplitter, PreviewToggle, RegionPreviewToggle,
                PreviewToggleLabel, WorkspaceSearchBar, WorkspaceSearchModesA, WorkspaceSearchBodyA,
                WorkspaceHeader, WorkspaceViewActions, WorkspaceGallery, WorkspaceFooter,
                WorkspaceZoomSlider, WorkspaceLoadedInfo),
            () => DataContext as MainWindowViewModel, () => Vm,
            () => _windowCloseStarted,
            () => _detailDragWidth, width => _detailDragWidth = width,
            _viewportController, CloseHoverPreview, SetRegionDetailsPaneOpen);
        _selectionController = new GallerySelectionAndDragController(
            this, RootGrid, ImagePanelHost, SelectionRectangle, () => Vm,
            _viewportController, _hoverPreviewController, _virtualAndCards, _mediaActions,
            InternalMediaDragFormat,
            () => _internalMediaDragKey, key => _internalMediaDragKey = key,
            selection => _internalMediaDragSelection = selection,
            (item, placement) => EditTagForItemAsync(item, placement),
            EditTagsForItemsAsync);
        _keyboardAndTreeNavController = new MainWindowKeyboardAndTreeNavController(
            this, LstFolders, LstVirtualFolders, PreviewToggle, RegionPreviewToggle, DetailSplitter,
            RegionLimitButton, RegionSearchEditor,
            () => DataContext as MainWindowViewModel, () => Vm,
            () => _windowCloseStarted, () => _mediaActions, () => _virtualAndCards,
            SetRegionDetailsPaneOpen, ExitRegionSearchAsync, CloseHoverPreview,
            () => _selectionController.LastHoveredItem,
            (item, placement) => EditTagForItemAsync(item, placement));
        _searchBarController = new SearchBarInteractionController(
            this, RootGrid, TagSearchBoxBorderA, TagPillScrollViewerA, TxtTagSearchA,
            TagSearchSuggestionsPopupA, TagSearchSuggestionsBorderA, TxtCoTagFilterA,
            BtnWorkspaceSuggestionsA, ThumbnailScrollViewer, () => Vm, HandleImageSearchDropAsync);

        InitializeRegionSearch();
        DetailsPaneView.ActionRequested += OnDetailAction;
        SizeChanged += OnWindowSizeChanged;
        AddHandler(InputElement.KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        BackRequested += OnWindowBackRequested;
        _scrollController.Attach();
        _viewportController.AttachLayoutListeners();
        _searchBarController.Attach();
        LstFolders.AddHandler(InputElement.PointerPressedEvent,
            (_, e) =>
            {
                if (!e.GetCurrentPoint(LstFolders).Properties.IsRightButtonPressed) return;
                e.Handled = true;
                var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
                _rightClickedFolder = item?.DataContext as ViewModels.FolderTreeNode;
            },
            RoutingStrategies.Tunnel);
        LstFolders.AddHandler(InputElement.KeyDownEvent, OnFolderTreeKeyDown, RoutingStrategies.Tunnel);
        LstVirtualFolders.AddHandler(InputElement.KeyDownEvent, OnVirtualFolderTreeKeyDown, RoutingStrategies.Tunnel);
        LstVirtualFolders.AddHandler(DragDrop.DragLeaveEvent, (_, _) => _virtualAndCards.SetVirtualDropTarget(null));
        Closed += (_, _) =>
        {
            _appearanceSync.Dispose();
            Vm.CancelActiveBackgroundTasks();
        };
    }

    protected override async void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        Vm.PropertyChanged += OnViewModelPropertyChanged;
        Vm.DetailsPane.PropertyChanged += OnDetailPanePropertyChanged;
        Vm.ContinuousDisplayRefreshRequested += ApplyDisplayModeAsync;
        Vm.PageManager.UseViewportLoading = true;
        Vm.PageManager.ThumbnailRefreshRequested += _viewportController.RefreshPagedViewportThumbnails;
        await Vm.InitializeAsync();
        if (_windowCloseStarted) return;
        await _virtualAndCards.SyncVirtualTreeSelectionAsync();

        OnlineSearchHelper.SetTempDir(Path.Combine(Vm.AppSettings.DiskCacheDirectory, "search_temp"));
        OnlineSearchHelper.CleanupOldTempFiles();

        Vm.ScrollRestoreRequested += OnScrollRestore;
        Vm.ScrollToSelectedRequested += OnScrollToSelected;
        Vm.ScrollSearchResultsToTopRequested += OnScrollSearchResultsToTop;
        Vm.TreeScrollToNodeRequested += OnTreeScrollToNode;
        if (Vm.SelectedFolderNode is { } startupNode)
            Dispatcher.UIThread.Post(() =>
            {
                if (!_windowCloseStarted && ReferenceEquals(Vm.SelectedFolderNode, startupNode))
                    OnTreeScrollToNode(startupNode);
            }, DispatcherPriority.Loaded);
        _viewportController.AttachPanelsOnLoaded();

        if (Vm.AppSettings.StartupWidth > 0) Width = Vm.AppSettings.StartupWidth;
        if (Vm.AppSettings.StartupHeight > 0) Height = Vm.AppSettings.StartupHeight;
        ApplyWorkspaceGeometry(ClientSize.Width, ClientSize.Height);
        _settingsDialogs.ApplyWallpaper();

        var sw = Stopwatch.StartNew();
        var timer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) =>
        {
            var elapsed = sw.ElapsedMilliseconds;
            sw.Restart();
            if (elapsed > 2500)
                PerfLogger.Log($"[HEARTBEAT] UI THREAD BLOCKED! gap={elapsed}ms (expected ~2000ms)");
        });
        timer.Start();
    }

    // ==================== Keyboard & Tree Navigation ====================

    private async void OnWindowKeyDown(object? sender, KeyEventArgs e) => await _keyboardAndTreeNavController.OnWindowKeyDownAsync(e);
    private async void OnWindowBackRequested(object? sender, RoutedEventArgs e) => await _keyboardAndTreeNavController.OnWindowBackRequestedAsync(e);
    private void OnFolderTreeKeyDown(object? sender, KeyEventArgs e) => _keyboardAndTreeNavController.OnFolderTreeKeyDown(e);
    private void OnVirtualFolderTreeKeyDown(object? sender, KeyEventArgs e) => _keyboardAndTreeNavController.OnVirtualFolderTreeKeyDown(e);
    private void OnTreeScrollToNode(ViewModels.FolderTreeNode node) => _keyboardAndTreeNavController.OnTreeScrollToNode(node);

    // ==================== Scroll & Viewport ====================

    private void StopWheelAnimation(string reason = "interrupted") => _scrollController.StopWheelAnimation(reason);
    private void OnScrollRestore() => _scrollController.OnScrollRestore();
    private void OnScrollSearchResultsToTop() => _scrollController.OnScrollSearchResultsToTop();
    private void OnScrollToSelected() => _scrollController.OnScrollToSelected();
    private Task ApplyDisplayModeAsync(int preferredIndex) => _viewportController.ApplyDisplayModeAsync(preferredIndex);

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.CurrentLocation) or nameof(MainWindowViewModel.VirtualFolderTree))
            _ = _virtualAndCards.SyncVirtualTreeSelectionAsync();

        if (e.PropertyName == nameof(MainWindowViewModel.Images))
        {
            StopWheelAnimation();
            CloseHoverPreview();
        }

        _viewportController.OnViewModelPropertyChanged(e.PropertyName);
    }

    // ==================== Layout & Preview Splitter ====================

    private void ApplyWorkspaceGeometry(double width, double height) => _layoutController.ApplyWorkspaceGeometry(width, height);
    private void OnDetailPanePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => _layoutController.OnDetailPanePropertyChanged(e);
    private void PreviewToggle_Click(object? sender, RoutedEventArgs e) => _layoutController.TogglePreview();
    private void DetailSplitter_PointerPressed(object? sender, PointerPressedEventArgs e) => _layoutController.DetailSplitter_PointerPressed(e);
    private void DetailSplitter_PointerMoved(object? sender, PointerEventArgs e) => _layoutController.DetailSplitter_PointerMoved(e);
    private void DetailSplitter_PointerReleased(object? sender, PointerReleasedEventArgs e) => _layoutController.DetailSplitter_PointerReleased(e);
    private void DetailSplitter_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _layoutController.DetailSplitter_PointerCaptureLost(e);
    private void CommitDetailResize() => _layoutController.CommitDetailResize();
    private void DetailSplitter_KeyDown(object? sender, KeyEventArgs e) => _layoutController.DetailSplitter_KeyDown(e);
    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e) => ApplyWorkspaceGeometry(e.NewSize.Width, e.NewSize.Height);

    // ==================== Folder Panel & Virtual Tree ====================

    private async void BtnAddFolder_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.AddFolderWithPickerAsync();

    private async void BtnRemoveFolder_Click(object? sender, RoutedEventArgs e) =>
        await Vm.RemoveFolderCommand.ExecuteAsync(null);

    private async void LstFolders_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        CloseHoverPreview();
        if (Vm._isProgrammaticFolderSelection) return;
        Vm.ClearSearchHighlight();
        if (e.AddedItems.Count > 0 && e.AddedItems[0] is ViewModels.FolderTreeNode folder)
            await _settingsDialogs.OpenFolderOrRelocateAsync(folder);
    }

    private void TxtFolderSearch_GotFocus(object? sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(Vm.FolderSearchText))
            Vm.IsFolderSearchPopupOpen = Vm.FolderSearchSuggestions.Count > 0;
    }

    private void FolderSuggestion_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.DataContext is ViewModels.FolderTreeNode folder)
            Vm.SelectFolderSuggestionCommand.Execute(folder);
    }

    private async void LstVirtualFolders_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_virtualAndCards.IsSyncingVirtualTreeSelection || e.AddedItems.Count == 0) return;
        if (e.AddedItems[0] is not VirtualFolderTreeNode { Id: > 0 } node)
        {
            await _virtualAndCards.SyncVirtualTreeSelectionAsync();
            return;
        }
        CloseHoverPreview();
        await _virtualAndCards.NavigateToVirtualFolderAsync(node.Id);
    }

    private void CollapseFolderBranch_Click(object? sender, RoutedEventArgs e)
    {
        if (GetContextMenuFolder(sender) is not { } node) return;
        VirtualFolderAndCardController.CollapseBranch(node, n => n.Children, n => n.IsExpanded = false);
    }

    private void VirtualFolderContextMenu_Opened(object? sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu) _virtualAndCards.VirtualFolderContextMenuOpened(menu);
    }

    private void CollapseVirtualFolderBranch_Click(object? sender, RoutedEventArgs e) =>
        _virtualAndCards.CollapseVirtualFolderBranch(sender);

    private async void CreateVirtualRoot_Click(object? sender, RoutedEventArgs e) =>
        await _virtualAndCards.CreateVirtualFolderAsync(this, null);

    private async void CreateVirtualChild_Click(object? sender, RoutedEventArgs e) =>
        await _virtualAndCards.CreateVirtualChildAsync(sender);

    private async void RenameVirtualFolder_Click(object? sender, RoutedEventArgs e) =>
        await _virtualAndCards.RenameVirtualFolderAsync(sender);

    private async void DeleteVirtualFolder_Click(object? sender, RoutedEventArgs e) =>
        await _virtualAndCards.DeleteVirtualFolderAsync(sender);

    private void LstFolders_DragOver(object? sender, DragEventArgs e) =>
        _virtualAndCards.OnFoldersDragOver(sender, e);

    private async void LstFolders_Drop(object? sender, DragEventArgs e) =>
        await _virtualAndCards.OnFoldersDropAsync(sender, e);

    private IReadOnlyCollection<MediaReference>? GetInternalDragSelection(DragEventArgs e) =>
        _internalMediaDragKey != null && e.DataTransfer.TryGetValue(InternalMediaDragFormat) == _internalMediaDragKey
            ? _internalMediaDragSelection : null;

    // ==================== Selection, Hover & Drag ====================

    private int FindActiveFileIndex(string filePath) =>
        _selectionController.FindActiveFileIndex(filePath);

    private void SelectFolderCard(FolderViewItem folder) =>
        _selectionController.SelectFolderCard(folder);

    private void ImagePanelHost_PointerPressed(object? sender, PointerPressedEventArgs e) =>
        _selectionController.ImagePanelHost_PointerPressed(e);

    private void ImagePanelHost_PointerMoved(object? sender, PointerEventArgs e) =>
        _selectionController.ImagePanelHost_PointerMoved(e);

    private void ImagePanelHost_PointerReleased(object? sender, PointerReleasedEventArgs e) =>
        _selectionController.ImagePanelHost_PointerReleased(e);

    private async void Thumbnail_PointerPressed(object? sender, PointerPressedEventArgs e) =>
        await _selectionController.Thumbnail_PointerPressedAsync(sender, e);

    private void Thumbnail_PointerReleased(object? sender, PointerReleasedEventArgs e) =>
        _selectionController.Thumbnail_PointerReleased(sender);

    private async void Thumbnail_PointerMoved(object? sender, PointerEventArgs e) =>
        await _selectionController.Thumbnail_PointerMovedAsync(sender, e);

    private void Thumbnail_PointerEntered(object? sender, PointerEventArgs e) =>
        _hoverPreviewController.OnThumbnailPointerEntered(sender, e);

    private void Thumbnail_PointerExited(object? sender, PointerEventArgs e) =>
        _hoverPreviewController.OnThumbnailPointerExited(sender, e);

    private void CloseHoverPreview() => _hoverPreviewController.Close();

    private async void Thumbnail_DoubleTapped(object? sender, TappedEventArgs e)
    {
        CloseHoverPreview();
        if (sender is Border border && border.DataContext is ImageViewItem item)
            await _mediaActions.OpenMediaFileAsync(item.FilePath);
    }

    // ==================== Context Menu & Search Actions ====================

    private void Thumbnail_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Border border && border.DataContext is ImageViewItem item &&
            Resources.TryGetResource("SharedThumbnailContextMenu", ActualThemeVariant, out var res) &&
            res is ContextMenu menu)
        {
            e.Handled = true;
            menu.DataContext = item;
            menu.Open(border);
        }
    }

    private void ThumbnailContextMenu_Opened(object? sender, RoutedEventArgs e)
    {
        CloseHoverPreview();
        if (sender is ContextMenu menu && (menu.PlacementTarget as Control)?.DataContext is ImageViewItem clicked)
            _mediaActions.UpdateThumbnailContextMenu(menu, clicked);
    }

    private void ThumbnailContextMenu_Closed(object? sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
            Dispatcher.UIThread.Post(() =>
            {
                if (!menu.IsOpen)
                    menu.DataContext = null;
            }, DispatcherPriority.Background);
    }

    /// <summary>Get ImageViewItem from MenuItem.DataContext (Avalonia inherits from PlacementTarget)</summary>
    private static ImageViewItem? GetCtxItem(object? sender) =>
        (sender as MenuItem)?.DataContext as ImageViewItem;

    private async void MenuAddToVirtualFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } clicked) await _mediaActions.AddToVirtualFolderAsync(clicked);
    }

    private async void MenuLinkToArtistLibrary_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } clicked)
            await _mediaActions.LinkSelectedImagesToLibraryAsync(clicked, LibraryBuildTarget.Artist);
    }

    private async void MenuLinkToCharacterLibrary_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } clicked)
            await _mediaActions.LinkSelectedImagesToLibraryAsync(clicked, LibraryBuildTarget.Character);
    }

    private async void MenuRemoveVirtualMemberships_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } clicked)
            await _mediaActions.RemoveVirtualMembershipsAsync(_mediaActions.GetTargetFilePathsForContextMenu(clicked));
    }

    private async void MenuRelinkVirtualMedia_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } clicked) await _mediaActions.RelinkMissingMediaAsync(clicked.FilePath);
    }

    private async void MenuEditTag_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is not { } clicked) return;
        var targetPaths = _mediaActions.GetTargetFilePathsForContextMenu(clicked);
        if (targetPaths.Count <= 1) await EditTagForItemAsync(clicked);
        else await EditTagsForItemsAsync(await _mediaActions.CreateTemporaryImageItemsAsync(targetPaths, loadTags: true));
    }

    private async void MenuRegenerateThumbnail_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } clicked)
            await _mediaActions.RegenerateThumbnailsForFilesAsync(_mediaActions.GetTargetFilePathsForContextMenu(clicked));
    }

    private async void MenuRegenerateMusicCover_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is not { } clicked) return;
        var paths = _mediaActions.GetTargetFilePathsForContextMenu(clicked)
            .Where(FileTypeConstants.IsMusicFile).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        await _mediaActions.RegenerateThumbnailsForFilesAsync(paths, musicCover: true);
    }

    private Task<bool> EditTagForItemAsync(ImageViewItem item, Point? placement = null) =>
        _tagEditDialogs.EditTagForItemAsync(item, placement, _selectionController.LastClickScreenPos);

    private Task EditTagsForItemsAsync(List<ImageViewItem> items) =>
        _tagEditDialogs.EditTagsForItemsAsync(items);

    private async void MenuClearSelectedTags_Click(object? sender, RoutedEventArgs e) =>
        await _mediaActions.ClearSelectedTagsAsync(msg => _settingsDialogs.ShowConfirmDialogAsync(msg));

    private async void MenuAutoTag_Click(object? sender, RoutedEventArgs e)
    {
        var ctxItem = GetCtxItem(sender);
        var filePaths = ctxItem is null
            ? _mediaActions.GetSelectedFilePaths()
            : _mediaActions.GetTargetFilePathsForContextMenu(ctxItem);
        if (!_mediaActions.RequireMediaSources(filePaths)) return;
        if (filePaths.Count == 0) { Vm.StatusText = "未找到图片"; return; }
        await _folderBatchMenu.RunAutoTagAsync(null, filePaths, false);
    }

    private async void MenuCopyImage_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } item) await _mediaActions.CopyImageToClipboardAsync(item.FilePath);
    }

    private async void MenuFindSimilar_Click(object? sender, RoutedEventArgs e)
    {
        var baseItem = GetCtxItem(sender);
        if (baseItem == null) return;
        if (int.TryParse((sender as MenuItem)?.Tag?.ToString(), out var mode) && Enum.IsDefined(typeof(SimilaritySearchMode), mode))
            Vm.SelectSimilarityMode((SimilaritySearchMode)mode);
        await SearchSimilarForFileAsync(baseItem.FilePath);
    }

    private async void MenuRegionSearch_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } item && _mediaActions.RequireMediaSources([item.FilePath]))
            await OpenRegionSearchAsync(item.FilePath);
    }

    private async void ExternalRegionSearch_Click(object? sender, RoutedEventArgs e)
    {
        ImageSearchButtonA.Flyout?.Hide();
        await OpenRegionSearchAsync(null);
    }

    private async Task SearchSimilarForFileAsync(string path, SimilaritySearchMode? requestedMode = null)
    {
        if (!_mediaActions.RequireMediaSources([path])) return;
        var version = ++_regionOpenVersion;
        var mode = requestedMode ?? (SimilaritySearchMode)Math.Clamp(Vm.SelectedSimilarityMode, 0, 3);
        ImageSearchButtonA.Flyout?.Hide();
        CloseHoverPreview();
        Vm.PreSearchScrollOffset = ThumbnailScrollViewer.Offset.Y;
        await Vm.SearchWholeImageAsync(path, mode, () => !_windowCloseStarted && version == _regionOpenVersion);
    }

    private async void MenuVectorIndexSettings_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.ShowVectorIndexSettingsAsync();

    private async void MenuSearchOnline_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } item)
            await _mediaActions.SearchOnlineAsync(item, (sender as MenuItem)?.Tag as string);
    }

    private void MenuOpenInExplorer_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } item && _mediaActions.RequireMediaSources([item.FilePath]) && File.Exists(item.FilePath))
            MediaContextActionCoordinator.OpenInExplorer(item.FilePath);
    }

    private async void MenuDeleteFile_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is not { } clicked) return;
        var filePaths = _mediaActions.GetTargetFilePathsForContextMenu(clicked);
        if (filePaths.Count > 0) await _mediaActions.DeleteSelectedFilesAsync(filePaths);
    }

    private async void MenuCopyFileToFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } clicked)
            await _mediaActions.TransferFilesToFolderAsync(_mediaActions.GetTargetFilePathsForContextMenu(clicked), move: false);
    }

    private async void MenuMoveFileToFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (GetCtxItem(sender) is { } clicked)
            await _mediaActions.TransferFilesToFolderAsync(_mediaActions.GetTargetFilePathsForContextMenu(clicked), move: true);
    }

    private async void OnDetailAction(DetailPaneAction action, string? path)
    {
        if (_windowCloseStarted) return;
        if (action == DetailPaneAction.Collapse)
        {
            if (Vm.IsRegionSearchActive)
            {
                SetRegionDetailsPaneOpen(false);
                RegionPreviewToggle.Focus();
            }
            else
            {
                Vm.SetDetailsPaneOpen(false);
                PreviewToggle.Focus();
            }
            return;
        }
        await _mediaActions.HandleDetailActionAsync(action, path, DetailsPaneView);
    }

    private async void MenuRefreshFolder_Click(object? sender, RoutedEventArgs e)
    {
        try { await Vm.RefreshLocationWithCoversAsync(); }
        catch (Exception ex) { _virtualAndCards.ReportVirtualFolderError("刷新当前位置失败", ex); }
    }

    // ==================== Search Bar & Drag-Drop ====================

    private void DragSearchZone_DragOver(object? sender, DragEventArgs e) => _searchBarController.DragSearchZone_DragOver(e);
    internal static string? ExtractFirstImagePath(DragEventArgs e) => SearchBarInteractionController.ExtractFirstImagePath(e);
    private async void DragSearchZone_Drop(object? sender, DragEventArgs e) => await _searchBarController.DragSearchZone_DropAsync(e);
    private void WorkspaceTagTab_Click(object? sender, RoutedEventArgs e) => _searchBarController.WorkspaceTagTab_Click();
    private async void WorkspaceSuggestions_Click(object? sender, RoutedEventArgs e) => await _searchBarController.WorkspaceSuggestions_ClickAsync();
    private async void WorkspaceTheme_Click(object? sender, RoutedEventArgs e) => await _searchBarController.WorkspaceTheme_ClickAsync();
    private async void TagSuggestion_Click(object? sender, RoutedEventArgs e) => await _searchBarController.TagSuggestion_ClickAsync(sender);
    private void TagPill_Click(object? sender, RoutedEventArgs e) => _searchBarController.TagPill_Click(sender);
    private void TagPillRemove_Click(object? sender, RoutedEventArgs e) => _searchBarController.TagPillRemove_Click(sender);
    private void TagUntaggedShortcut_Click(object? sender, RoutedEventArgs e) => _searchBarController.TagUntaggedShortcut_Click();
    private void TxtTagSearch_GotFocus(object? sender, RoutedEventArgs e) => _searchBarController.TxtTagSearch_GotFocus(sender);
    private async void TxtTagSearch_KeyDown(object? sender, KeyEventArgs e) => await _searchBarController.TxtTagSearch_KeyDownAsync(sender, e);
    private static bool IsImeComposing(TextBox textBox) => SearchBarInteractionController.IsImeComposing(textBox);
    private void BtnStopSearch_Click(object? sender, RoutedEventArgs e) => _searchBarController.BtnStopSearch_Click();

    // ==================== Folder Context Menu & Cards ====================

    private void LstFolders_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var pt = e.GetCurrentPoint(LstFolders);
        var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (item is not { DataContext: ViewModels.FolderTreeNode fi }) return;
        if (pt.Properties.IsRightButtonPressed) return;
        if (pt.Properties.IsLeftButtonPressed) _rightClickedFolder = null;
        if (pt.Properties.IsLeftButtonPressed && Vm.NeedsRelocation(fi))
        {
            LstFolders.SelectedItem = fi;
            _ = _settingsDialogs.OpenFolderOrRelocateAsync(fi);
        }
    }

    private async void FolderCard_DoubleTapped(object? sender, TappedEventArgs e) =>
        await _virtualAndCards.FolderCardDoubleTappedAsync(sender, e);

    private void FolderCard_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control control) return;
        var point = e.GetCurrentPoint(control);
        var folder = _virtualAndCards.CaptureFolderCard(sender);
        if (folder != null && (point.Properties.IsLeftButtonPressed || point.Properties.IsRightButtonPressed))
            SelectFolderCard(folder);
    }

    private async void FolderBreadcrumb_NavigateRequested(object? sender, BreadcrumbNavigationEventArgs e)
    {
        if (e.VirtualFolderId is { } id) await _virtualAndCards.NavigateToVirtualFolderAsync(id);
        else await _virtualAndCards.TryOpenFolderPathAsync(e.Path);
    }

    private async void WorkspaceFolderTitle_Click(object? sender, RoutedEventArgs e) =>
        await _virtualAndCards.TryOpenFolderPathAsync(Vm.CurrentFolder);

    private void FolderCardContextMenu_Opened(object? sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu) _virtualAndCards.FolderCardContextMenuOpened(menu, SelectFolderCard);
    }

    private void FolderCardClearTags_Click(object? sender, RoutedEventArgs e)
    {
        _virtualAndCards.CaptureFolderCard(sender);
        if (_rightClickedFolder != null) MenuClearFolderTags_Click(sender, e);
    }

    private async void FolderCardRegenerateThumbnail_Click(object? sender, RoutedEventArgs e) =>
        await _virtualAndCards.RegenerateFolderCardThumbnailsAsync(sender);

    private void FolderCardOpenInExplorer_Click(object? sender, RoutedEventArgs e) =>
        _virtualAndCards.OpenFolderCardInExplorer(sender);

    private async void FolderCardDelete_Click(object? sender, RoutedEventArgs e) =>
        await _virtualAndCards.DeleteFolderCardAsync(sender);

    private async void FolderCardCopy_Click(object? sender, RoutedEventArgs e) =>
        await _virtualAndCards.CopyFolderCardAsync(sender);

    private async void FolderCardMove_Click(object? sender, RoutedEventArgs e) =>
        await _virtualAndCards.MoveFolderCardAsync(sender);

    private ViewModels.FolderTreeNode? GetContextMenuFolder(object? sender) =>
        _rightClickedFolder ?? LstFolders.SelectedItem as ViewModels.FolderTreeNode;

    private void FolderContextMenu_Opened(object? sender, RoutedEventArgs e) =>
        _folderBatchMenu.RefreshFolderMenuState();

    private async void MenuRenameFolder_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.RenameFolderAsync();

    private async void MenuArchiveFolder_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.ArchiveFolderAsync(LstFolders);

    private async void MenuArchivedFolders_Click(object? sender, RoutedEventArgs e) =>
        await _settingsDialogs.ShowArchivedFoldersAsync();

    private async void MenuComputeAutoTags_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.ComputeAutoTagsForFolderAsync();

    private async void MenuComputeHashes_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.ComputeHashesForFolderAsync();

    private async void MenuClearFolderTags_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.ClearFolderTagsAsync();

    private async void MenuMatchCharacterEmbeddingsRecursive_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.MatchCharacterEmbeddingsRecursiveAsync();

    private async void MenuMatchArtistsRecursive_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.MatchArtistsRecursiveAsync();

    private async void MenuMatchAllArtists_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.MatchAllArtistsAsync();

    private void MenuStopArtistMatch_Click(object? sender, RoutedEventArgs e) =>
        _folderBatchMenu.StopArtistMatch();

    private void MenuReleaseKaloscopeSession_Click(object? sender, RoutedEventArgs e) =>
        _folderBatchMenu.ReleaseKaloscopeSession();

    private void MenuStopVideoOriginalFrames_Click(object? sender, RoutedEventArgs e) =>
        _folderBatchMenu.StopVideoOriginalFrames();

    private void MenuStopPrewarmMediaThumbnails_Click(object? sender, RoutedEventArgs e) =>
        _folderBatchMenu.StopPrewarmMediaThumbnails();

    private async void MenuPrewarmMediaThumbnails_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.PrewarmMediaThumbnailsAsync();

    private async void MenuComputeVideoOriginalFramesRecursive_Click(object? sender, RoutedEventArgs e) =>
        await _folderBatchMenu.ComputeVideoOriginalFramesRecursiveAsync();

    // ==================== Window Closing ====================

    private async void Window_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (_windowCloseReady || DataContext is not MainWindowViewModel) return;

        e.Cancel = true;
        if (_windowCloseStarted) return;

        _windowCloseStarted = true;
        _virtualAndCards.CancelVirtualTreeSelection();
        ++_regionOpenVersion;
        RegionSearchEditor.CancelInteraction();
        Vm.SuspendRegionSearch();
        CommitDetailResize();
        DetailsPaneView.ActionRequested -= OnDetailAction;
        Vm.DetailsPane.PropertyChanged -= OnDetailPanePropertyChanged;
        Vm.CancelActiveBackgroundTasks();
        _folderBatchMenu.CancelActiveBatches();
        SizeChanged -= OnWindowSizeChanged;
        Vm.PropertyChanged -= OnViewModelPropertyChanged;
        Vm.ContinuousDisplayRefreshRequested -= ApplyDisplayModeAsync;
        _scrollController.Shutdown();
        _viewportController.Shutdown();
        CloseHoverPreview();
        _hoverPreviewController.ReleasePopup();
        Vm.ScrollRestoreRequested -= OnScrollRestore;
        Vm.ScrollToSelectedRequested -= OnScrollToSelected;
        Vm.ScrollSearchResultsToTopRequested -= OnScrollSearchResultsToTop;
        Vm.TreeScrollToNodeRequested -= OnTreeScrollToNode;
        Vm.ShutdownBackgroundWork();
        try { await Vm.BackgroundTasks.WaitForArtistMatchShutdownAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) { AppLogger.Warn($"等待画师识别停止超时或失败: {ex.Message}"); }
        try { await Vm.FlushFolderTreeCacheAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (Exception ex) { AppLogger.Warn($"保存目录树缓存超时或失败: {ex.Message}"); }
        App.ReleasePreviewServices();
        try
        {
            if (!await App.ShutdownMediaProcessesAsync(TimeSpan.FromSeconds(5)))
                AppLogger.Warn("部分媒体提取进程未能在关闭等待期内退出");
        }
        catch (Exception ex) { AppLogger.Warn($"等待媒体提取进程退出失败: {ex.Message}"); }
        try { await Task.Run(App.ReleaseInferenceSessions).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { AppLogger.Warn("退出时模型仍在释放，结束等待。"); }
        try
        {
            await Vm.FlushDetailsPaneSettingsAsync();
            await Vm.SaveSettingsAsync();
        }
        catch (Exception ex) { AppLogger.Error($"关闭时保存设置失败: {ex.Message}"); }
        finally
        {
            await Task.Yield();
            _windowCloseReady = true;
            Close();
        }
    }

    // ==================== Toolbar, Settings & Sort Menu ====================

    private async void BtnSelectFolder_Click(object? sender, RoutedEventArgs e) => await _settingsDialogs.SelectAndLoadFolderAsync();
    private void BtnSaveData_Click(object? sender, RoutedEventArgs e) => _ = Vm.SaveSettingsAsync();
    private async void MenuDetectDuplicates_Click(object? sender, RoutedEventArgs e) => await _settingsDialogs.SelectAndDetectDuplicatesAsync();
    private async void MenuSetMainSize_Click(object? sender, RoutedEventArgs e) => await _settingsDialogs.ShowMainSizeSettingsAsync();
    private async void MenuSetPreviewSize_Click(object? sender, RoutedEventArgs e) => await _settingsDialogs.ShowPreviewSizeSettingsAsync();
    private void MenuAiRecommend_Click(object? sender, RoutedEventArgs e) => _settingsDialogs.ShowAiRecommend();
    private void MenuTagSettings_Click(object? sender, RoutedEventArgs e) => _settingsDialogs.CycleTagSuggestionCount();
    private async void MenuAppearanceSettings_Click(object? sender, RoutedEventArgs e) => await _settingsDialogs.ShowAppearanceSettingsAsync();
    private async void MenuSearchSettings_Click(object? sender, RoutedEventArgs e) => await _settingsDialogs.ShowSearchSettingsAsync();
    private async void MenuWallpaperSettings_Click(object? sender, RoutedEventArgs e) => await _settingsDialogs.ShowWallpaperSettingsAsync();
    private async void MenuThumbnailSettings_Click(object? sender, RoutedEventArgs e) => await _settingsDialogs.ShowThumbnailSettingsAsync();
    private async void MenuMemorySettings_Click(object? sender, RoutedEventArgs e) => await _settingsDialogs.ShowMemorySettingsAsync();
    private async void MenuShortcutSettings_Click(object? sender, RoutedEventArgs e) => await _settingsDialogs.ShowShortcutSettingsAsync();
    private async void MenuArtistDbBuilder_Click(object? sender, RoutedEventArgs e) => await _settingsDialogs.OpenCustomLibraryManagerAsync(LibraryBuildTarget.Artist);
    private async void MenuCharacterDbBuilder_Click(object? sender, RoutedEventArgs e) => await _settingsDialogs.OpenCustomLibraryManagerAsync(LibraryBuildTarget.Character);
    private async void MenuTagManage_Click(object? sender, RoutedEventArgs e) => await _settingsDialogs.ShowTagManageAsync();
    private async void MenuHelp_Click(object? sender, RoutedEventArgs e) => await _settingsDialogs.ShowHelpAsync();

    private async void SortFileNameAsc_Click(object? sender, RoutedEventArgs e) => await Vm.SortImagesAsync(ImageSortOrder.FileNameAsc);
    private async void SortFileNameDesc_Click(object? sender, RoutedEventArgs e) => await Vm.SortImagesAsync(ImageSortOrder.FileNameDesc);
    private async void SortModifiedAsc_Click(object? sender, RoutedEventArgs e) => await Vm.SortImagesAsync(ImageSortOrder.ModifiedAsc);
    private async void SortModifiedDesc_Click(object? sender, RoutedEventArgs e) => await Vm.SortImagesAsync(ImageSortOrder.ModifiedDesc);
    private async void SortFileSizeAsc_Click(object? sender, RoutedEventArgs e) => await Vm.SortImagesAsync(ImageSortOrder.FileSizeAsc);
    private async void SortFileSizeDesc_Click(object? sender, RoutedEventArgs e) => await Vm.SortImagesAsync(ImageSortOrder.FileSizeDesc);
    private async void SortResolutionAsc_Click(object? sender, RoutedEventArgs e) => await Vm.SortImagesAsync(ImageSortOrder.ResolutionAsc);
    private async void SortResolutionDesc_Click(object? sender, RoutedEventArgs e) => await Vm.SortImagesAsync(ImageSortOrder.ResolutionDesc);
}
