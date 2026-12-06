using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using ImageManager.App.Catalog;
using ImageManager.App.Models;
using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;

namespace ImageManager.App.Gallery;

/// <summary>
/// 协调主画廊的框选矩形、文件夹卡片选中、缩略图点选/Ctrl 多选/Shift 连选以及内部外拖出。
/// </summary>
internal sealed class GallerySelectionAndDragController
{
    private readonly Window _owner;
    private readonly Grid _rootGrid;
    private readonly Grid _imagePanelHost;
    private readonly Rectangle _selectionRectangle;
    private readonly Func<MainWindowViewModel> _requireVm;
    private readonly GalleryViewportController _viewport;
    private readonly HoverPreviewController _hoverPreviewController;
    private readonly VirtualFolderAndCardController _virtualAndCards;
    private readonly MediaContextActionCoordinator _mediaActions;
    private readonly DataFormat<string> _internalMediaDragFormat;
    private readonly Func<string?> _getInternalMediaDragKey;
    private readonly Action<string?> _setInternalMediaDragKey;
    private readonly Action<IReadOnlyCollection<MediaReference>?> _setInternalMediaDragSelection;
    private readonly Func<ImageViewItem, Point?, Task<bool>> _editTagForItemAsync;
    private readonly Func<List<ImageViewItem>, Task> _editTagsForItemsAsync;

    private bool _isDraggingSelection;
    private Point _selectionStartPoint;
    private Point _lastSelectionOwnerPoint;
    private bool _hasLastSelectionOwnerPoint;
    private IPointer? _selectionPointer;
    private FolderViewItem? _selectedFolderCard;
    private PointerPressedEventArgs? _dragPressArgs;
    private Point? _lastClickScreenPos;
    private ImageViewItem? _lastHoveredItem;
    private ImageViewItem? _pendingClick;
    private int _lastSelectedIndex = -1;

    public GallerySelectionAndDragController(
        Window owner,
        Grid rootGrid,
        Grid imagePanelHost,
        Rectangle selectionRectangle,
        Func<MainWindowViewModel> requireVm,
        GalleryViewportController viewport,
        HoverPreviewController hoverPreviewController,
        VirtualFolderAndCardController virtualAndCards,
        MediaContextActionCoordinator mediaActions,
        DataFormat<string> internalMediaDragFormat,
        Func<string?> getInternalMediaDragKey,
        Action<string?> setInternalMediaDragKey,
        Action<IReadOnlyCollection<MediaReference>?> setInternalMediaDragSelection,
        Func<ImageViewItem, Point?, Task<bool>> editTagForItemAsync,
        Func<List<ImageViewItem>, Task> editTagsForItemsAsync)
    {
        _owner = owner;
        _rootGrid = rootGrid;
        _imagePanelHost = imagePanelHost;
        _selectionRectangle = selectionRectangle;
        _requireVm = requireVm;
        _viewport = viewport;
        _hoverPreviewController = hoverPreviewController;
        _virtualAndCards = virtualAndCards;
        _mediaActions = mediaActions;
        _internalMediaDragFormat = internalMediaDragFormat;
        _getInternalMediaDragKey = getInternalMediaDragKey;
        _setInternalMediaDragKey = setInternalMediaDragKey;
        _setInternalMediaDragSelection = setInternalMediaDragSelection;
        _editTagForItemAsync = editTagForItemAsync;
        _editTagsForItemsAsync = editTagsForItemsAsync;

        _imagePanelHost.PointerCaptureLost += OnImagePanelHostPointerCaptureLost;
        _viewport.ScrollOffsetChanged += OnGalleryScrollOffsetChanged;
    }

    public Point? LastClickScreenPos => _lastClickScreenPos;
    public ImageViewItem? LastHoveredItem => _lastHoveredItem;

    public int FindActiveFileIndex(string filePath) =>
        _requireVm().ActiveFileList.FindIndex(path => string.Equals(path, filePath, StringComparison.OrdinalIgnoreCase));

    public void SetLastSelectedIndex(string filePath)
    {
        var index = FindActiveFileIndex(filePath);
        if (index >= 0)
            _lastSelectedIndex = index;
    }

    public void ClearSelectedFolderCard()
    {
        if (_selectedFolderCard == null) return;
        _selectedFolderCard.IsSelected = false;
        _selectedFolderCard = null;
    }

    public void SelectFolderCard(FolderViewItem folder)
    {
        if (ReferenceEquals(_selectedFolderCard, folder)) return;
        ClearSelectedFolderCard();
        _selectedFolderCard = folder;
        folder.IsSelected = true;
        var vm = _requireVm();
        vm.ReplaceSelectedFiles(Array.Empty<string>());
        if (folder.VirtualFolderId is { } virtualId) vm.FocusVirtualFolder(virtualId);
        else vm.FocusDetailFolder(folder.FolderPath);
    }

    public void ImagePanelHost_PointerPressed(PointerPressedEventArgs e)
    {
        _hoverPreviewController.Close();
        // Only start box selection if clicked on empty area (not on a thumbnail Border)
        var source = e.Source as Control;
        while (source != null)
        {
            if (source is Border b &&
                (b.DataContext is ImageViewItem || b.DataContext is FolderViewItem))
                return; // Thumbnail/folder card handlers own their pointer gestures.
            source = source.Parent as Control;
        }

        var vm = _requireVm();
        vm.DismissTagSearchSuggestions();
        _rootGrid.Focus();

        var point = e.GetCurrentPoint(_imagePanelHost);
        if (!point.Properties.IsLeftButtonPressed) return;

        _isDraggingSelection = true;
        _selectionPointer = e.Pointer;
        e.Pointer.Capture(_imagePanelHost);
        _selectionStartPoint = e.GetPosition(_imagePanelHost);
        _lastSelectionOwnerPoint = e.GetPosition(_owner);
        _hasLastSelectionOwnerPoint = true;

        // Clear the canonical selection; recycled continuous items project this on realization.
        vm.ReplaceSelectedFiles(Array.Empty<string>());
        ClearSelectedFolderCard();

        _selectionRectangle.IsVisible = true;
        _selectionRectangle.Width = 0;
        _selectionRectangle.Height = 0;
        _selectionRectangle.Margin = new Thickness(_selectionStartPoint.X, _selectionStartPoint.Y, 0, 0);
        e.Handled = true;
    }

    public void ImagePanelHost_PointerMoved(PointerEventArgs e)
    {
        if (!_isDraggingSelection) return;

        _lastSelectionOwnerPoint = e.GetPosition(_owner);
        _hasLastSelectionOwnerPoint = true;
        UpdateBoxSelection(e.GetPosition(_imagePanelHost));
        e.Handled = true;
    }

    public void ImagePanelHost_PointerReleased(PointerReleasedEventArgs e)
    {
        if (!_isDraggingSelection) return;
        EndBoxSelection(e.Pointer);
        e.Handled = true;
    }

    private void OnImagePanelHostPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isDraggingSelection) return;
        if (_selectionPointer is null || ReferenceEquals(_selectionPointer, e.Pointer))
            EndBoxSelection(pointer: null);
    }

    private void OnGalleryScrollOffsetChanged()
    {
        if (!_isDraggingSelection || !_hasLastSelectionOwnerPoint) return;
        if (_owner.TranslatePoint(_lastSelectionOwnerPoint, _imagePanelHost) is { } currentInHost)
            UpdateBoxSelection(currentInHost);
    }

    private void EndBoxSelection(IPointer? pointer)
    {
        _isDraggingSelection = false;
        _hasLastSelectionOwnerPoint = false;
        _selectionPointer = null;
        pointer?.Capture(null);
        _selectionRectangle.IsVisible = false;
    }

    private void UpdateBoxSelection(Point current)
    {
        double x = Math.Min(_selectionStartPoint.X, current.X);
        double y = Math.Min(_selectionStartPoint.Y, current.Y);
        double w = Math.Abs(current.X - _selectionStartPoint.X);
        double h = Math.Abs(current.Y - _selectionStartPoint.Y);

        _selectionRectangle.Margin = new Thickness(x, y, 0, 0);
        _selectionRectangle.Width = w;
        _selectionRectangle.Height = h;

        var selRect = new Rect(x, y, w, h);
        var vm = _requireVm();

        if (vm.DisplayMode == ImageDisplayMode.Paged)
        {
            if (_viewport.TryGetPagedIntersectingPaths(selRect, out var pagedPaths))
                vm.ReplaceSelectedFiles(pagedPaths);
            return;
        }

        if (_viewport.TryGetContinuousIntersectingPaths(selRect, out var continuousPaths))
        {
            vm.ReplaceSelectedFiles(continuousPaths);
            return;
        }

        // Fallback if continuous geometry is not yet ready: hit-test realized containers only.
        var selectedPaths = new List<string>();
        foreach (var (img, container) in _viewport.GetVisibleThumbnailContainers())
        {
            try
            {
                var transform = container.TransformToVisual(_imagePanelHost);
                if (transform == null) continue;
                var topLeft = transform.Value.Transform(new Point(0, 0));
                var itemRect = new Rect(topLeft, new Size(container.Bounds.Width, container.Bounds.Height));
                if (selRect.Intersects(itemRect))
                    selectedPaths.Add(img.FilePath);
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"框选命中检测异常: {ex.Message}");
            }
        }
        vm.ReplaceSelectedFiles(selectedPaths);
    }

    public async Task Thumbnail_PointerPressedAsync(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border border || border.DataContext is not ImageViewItem item) return;

        ClearSelectedFolderCard();
        _hoverPreviewController.Close();

        var vm = _requireVm();
        vm.DismissTagSearchSuggestions();
        _rootGrid.Focus();

        // Store for potential drag-drop initiation
        _dragPressArgs = e;
        _lastClickScreenPos = e.GetPosition(_owner);

        var point = e.GetCurrentPoint(border);

        // Middle mouse button: open tag editor for this image
        if (point.Properties.IsMiddleButtonPressed)
        {
            var selectedPaths = _mediaActions.GetSelectedFilePaths();
            if (selectedPaths.Count > 1 && vm.IsFileSelected(item.FilePath))
                await _editTagsForItemsAsync(await _mediaActions.CreateTemporaryImageItemsAsync(selectedPaths, loadTags: true));
            else
                await _editTagForItemAsync(item, null);
            return;
        }

        if (!point.Properties.IsLeftButtonPressed) return;

        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        if (ctrl)
        {
            vm.SetFileSelected(item.FilePath, !vm.IsFileSelected(item.FilePath));
            if (vm.IsFileSelected(item.FilePath))
                vm.FocusDetailFile(item.FilePath);
            SetLastSelectedIndex(item.FilePath);
        }
        else if (shift && _lastSelectedIndex >= 0)
        {
            int clickedIdx = FindActiveFileIndex(item.FilePath);
            if (clickedIdx < 0) return;
            int start = Math.Min(_lastSelectedIndex, clickedIdx);
            int end = Math.Max(_lastSelectedIndex, clickedIdx);
            vm.ReplaceSelectedFiles(vm.ActiveFileList.Skip(start).Take(end - start + 1));
            vm.FocusDetailFile(item.FilePath);
        }
        else
        {
            bool multiSelected = vm.SelectedFilePaths.Count > 1;
            if (multiSelected && vm.IsFileSelected(item.FilePath))
            {
                // Defer single-select to pointer release (allow drag to cancel)
                _pendingClick = item;
            }
            else
            {
                vm.ReplaceSelectedFiles(new[] { item.FilePath });
                vm.FocusDetailFile(item.FilePath);
                SetLastSelectedIndex(item.FilePath);
            }
        }
    }

    public void Thumbnail_PointerReleased(object? sender)
    {
        if (_pendingClick == null) return;
        if (sender is not Border border || border.DataContext is not ImageViewItem item) return;
        if (item != _pendingClick) return;

        var vm = _requireVm();
        vm.ReplaceSelectedFiles(new[] { item.FilePath });
        vm.FocusDetailFile(item.FilePath);
        SetLastSelectedIndex(item.FilePath);
        _pendingClick = null;
    }

    public async Task Thumbnail_PointerMovedAsync(object? sender, PointerEventArgs e)
    {
        if (sender is not Border border || border.DataContext is not ImageViewItem item) return;

        _lastHoveredItem = item;
        _pendingClick = null; // movement cancels deferred single-select
        var point = e.GetCurrentPoint(border);
        var pointer = _owner.PointToScreen(e.GetPosition(_owner));
        if (!point.Properties.IsLeftButtonPressed && _mediaActions.IsSourceAvailable(item.FilePath))
            _hoverPreviewController.OnThumbnailPointerMoved(border, item, pointer);

        if (!point.Properties.IsLeftButtonPressed) return;
        _hoverPreviewController.Close();
        if (_dragPressArgs == null || _getInternalMediaDragKey() != null) return;
        var dragPress = _dragPressArgs;
        _dragPressArgs = null;

        var vm = _requireVm();
        if (!vm.IsFileSelected(item.FilePath))
            vm.ReplaceSelectedFiles(new[] { item.FilePath });

        var filePaths = _mediaActions.GetSelectedFilePaths();
        if (filePaths.Count == 0 || !_mediaActions.RequireMediaSources(filePaths)) return;
        var dragKey = Guid.NewGuid().ToString("N");
        _setInternalMediaDragKey(dragKey);

        try
        {
            _setInternalMediaDragSelection(await vm.ResolveMediaReferencesAsync(filePaths));
            var dt = new DataTransfer();
            var topLevel = TopLevel.GetTopLevel(border);
            if (topLevel?.StorageProvider is { } storageProvider)
            {
                var pathSnapshot = filePaths.ToArray();
                var storageFiles = await Task.Run(async () =>
                {
                    var resolved = new List<IStorageItem>(pathSnapshot.Length);
                    foreach (var path in pathSnapshot)
                    {
                        try
                        {
                            var file = await storageProvider.TryGetFileFromPathAsync(path).ConfigureAwait(false);
                            if (file != null) resolved.Add(file);
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Warn($"解析拖拽文件失败: {path}, {ex.Message}");
                        }
                    }
                    return resolved;
                });

                if (storageFiles.Count == 0) return;

                foreach (var file in storageFiles)
                {
                    var dropItem = new DataTransferItem();
                    dropItem.SetFile(file);
                    dt.Add(dropItem);
                }

                var textItem = new DataTransferItem();
                textItem.SetText(string.Join("\r\n", filePaths));
                textItem.Set(_internalMediaDragFormat, dragKey);
                dt.Add(textItem);
            }

            if (dt.Items.Count == 0) return;

            await DragDrop.DoDragDropAsync(dragPress, dt, DragDropEffects.Copy);
        }
        catch (Exception ex) { _virtualAndCards.ReportVirtualFolderError("拖动媒体失败", ex); }
        finally
        {
            _setInternalMediaDragKey(null);
            _setInternalMediaDragSelection(null);
            _virtualAndCards.SetVirtualDropTarget(null);
        }
    }
}
