using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ImageManager.App.Catalog;
using ImageManager.App.Controls;
using ImageManager.App.Helpers;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Common.Helpers;

namespace ImageManager.App.Gallery;

/// <summary>
/// 协调主窗口全局键盘快捷键、后退/返回上级目录导航以及物理与虚拟目录树的键盘展开折叠定位。
/// </summary>
internal sealed class MainWindowKeyboardAndTreeNavController
{
    internal const int ContinuousSelectAllLimit = 2000;

    private readonly Window _owner;
    private readonly ListBox _lstFolders;
    private readonly ListBox _lstVirtualFolders;
    private readonly Button _previewToggle;
    private readonly Button _regionPreviewToggle;
    private readonly Control _detailSplitter;
    private readonly Button _regionLimitButton;
    private readonly RegionSearchPane _regionSearchEditor;
    private readonly Func<MainWindowViewModel?> _getVm;
    private readonly Func<MainWindowViewModel> _requireVm;
    private readonly Func<bool> _getWindowCloseStarted;
    private readonly Func<MediaContextActionCoordinator> _getMediaActions;
    private readonly Func<VirtualFolderAndCardController> _getVirtualAndCards;
    private readonly Action<bool> _setRegionDetailsPaneOpen;
    private readonly Func<Task> _exitRegionSearchAsync;
    private readonly Action _closeHoverPreview;
    private readonly Func<ImageViewItem?> _getLastHoveredItem;
    private readonly Func<ImageViewItem, Point?, Task<bool>> _editTagForItemAsync;

    private bool _folderNavigationShortcutRunning;

    public MainWindowKeyboardAndTreeNavController(
        Window owner,
        ListBox lstFolders,
        ListBox lstVirtualFolders,
        Button previewToggle,
        Button regionPreviewToggle,
        Control detailSplitter,
        Button regionLimitButton,
        RegionSearchPane regionSearchEditor,
        Func<MainWindowViewModel?> getVm,
        Func<MainWindowViewModel> requireVm,
        Func<bool> getWindowCloseStarted,
        Func<MediaContextActionCoordinator> getMediaActions,
        Func<VirtualFolderAndCardController> getVirtualAndCards,
        Action<bool> setRegionDetailsPaneOpen,
        Func<Task> exitRegionSearchAsync,
        Action closeHoverPreview,
        Func<ImageViewItem?> getLastHoveredItem,
        Func<ImageViewItem, Point?, Task<bool>> editTagForItemAsync)
    {
        _owner = owner;
        _lstFolders = lstFolders;
        _lstVirtualFolders = lstVirtualFolders;
        _previewToggle = previewToggle;
        _regionPreviewToggle = regionPreviewToggle;
        _detailSplitter = detailSplitter;
        _regionLimitButton = regionLimitButton;
        _regionSearchEditor = regionSearchEditor;
        _getVm = getVm;
        _requireVm = requireVm;
        _getWindowCloseStarted = getWindowCloseStarted;
        _getMediaActions = getMediaActions;
        _getVirtualAndCards = getVirtualAndCards;
        _setRegionDetailsPaneOpen = setRegionDetailsPaneOpen;
        _exitRegionSearchAsync = exitRegionSearchAsync;
        _closeHoverPreview = closeHoverPreview;
        _getLastHoveredItem = getLastHoveredItem;
        _editTagForItemAsync = editTagForItemAsync;
    }

    public async Task OnWindowKeyDownAsync(KeyEventArgs e)
    {
        if (_getVm() is { IsRegionSearchActive: true } regionVm)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                if (_regionLimitButton.Flyout?.IsOpen == true) _regionLimitButton.Flyout.Hide();
                else if (regionVm.DetailsPane.IsOpen)
                    _setRegionDetailsPaneOpen(false);
                else await _exitRegionSearchAsync();
                return;
            }
            if (_regionSearchEditor.IsKeyboardFocusWithin) return;
            if (e.Key == Key.V && e.KeyModifiers == KeyModifiers.Control && e.Source is not TextBox)
            {
                e.Handled = true;
                await _regionSearchEditor.PasteImageAsync();
                return;
            }
        }
        if ((e.Key == Key.Back && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Alt) ||
            (e.Key == Key.BrowserBack && e.KeyModifiers == KeyModifiers.None))
        {
            // Both the routed source and the focus owner can sit inside a control template.
            if (UsesOwnFolderNavigationInput(e.Source) ||
                UsesOwnFolderNavigationInput(_owner.FocusManager?.GetFocusedElement()))
                return;

            await RunFolderNavigationShortcutAsync(e, goToParent: e.KeyModifiers == KeyModifiers.Alt);
            return;
        }

        if (e.Source is Visual source &&
            (ReferenceEquals(source, _previewToggle) || ReferenceEquals(source, _regionPreviewToggle) ||
             source.FindAncestorOfType<DetailPreviewPane>(includeSelf: true) is not null ||
             source.FindAncestorOfType<ResponsiveBreadcrumbBar>(includeSelf: true) is not null ||
             ReferenceEquals(source, _detailSplitter) ||
             source is Control control && (control.Classes.Contains("detail-pane-menu-item") ||
                                           control.Classes.Contains("breadcrumb-menu-item"))))
            return;

        if (e.Key == Key.Escape)
            _closeHoverPreview();

        // Don't intercept shortcuts when user is typing in a text field
        if (e.Source is TextBox)
            return;

        var mediaActions = _getMediaActions();
        var vm = _requireVm();

        // Ctrl+C — copy selected images to clipboard
        if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            await mediaActions.CopySelectedImagesToClipboardAsync();
            return;
        }

        // Delete key — delete selected images
        if (e.Key == Key.Delete && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            var selectedPaths = mediaActions.GetSelectedFilePaths();
            if (selectedPaths.Count > 0)
                await mediaActions.DeleteSelectedFilesAsync(selectedPaths);
            return;
        }

        // Ctrl+A — select all images on current page (or continuous list within safe cap)
        if (e.Key == Key.A && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            TrySelectAllGalleryItems(vm);
            return;
        }

        // Ctrl+Shift+G — force GC + LOH compaction + show memory stats (debug)
        if (e.Key == Key.G && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
        {
            e.Handled = true;
            var memBefore = GC.GetTotalMemory(false);
            var privBefore = System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64 / 1048576.0;
            MemoryPressureMonitor.CompactLoh(force: true);
            var memAfter = GC.GetTotalMemory(false);
            var privAfter = System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64 / 1048576.0;
            vm.StatusText = $"GC: Heap {memBefore/1048576:F0}→{memAfter/1048576:F0}MB | " +
                $"Private {privBefore:F0}→{privAfter:F0}MB | " +
                $"FragScore {MemoryPressureMonitor.FragmentationScore:F1} " +
                $"({MemoryPressureMonitor.Current})";
            return;
        }

        // Only handle modifier+key combos (Ctrl+X, Ctrl+Shift+X, etc.) for IME compatibility
        if (e.KeyModifiers == KeyModifiers.None)
            return;

        var gesture = KeyGestureHelper.KeyEventArgsToGesture(e);
        var bindings = vm.AppSettings.ShortcutBindings;
        var configured = bindings?.GetValueOrDefault("EditTag", "Ctrl+T");
        if (!string.Equals(gesture, configured, StringComparison.OrdinalIgnoreCase))
            return;

        e.Handled = true;

        var target = _getLastHoveredItem()
            ?? MediaContextActionCoordinator.CreateTemporaryImageItems(mediaActions.GetSelectedFilePaths()).FirstOrDefault();
        if (target == null)
            return;

        await _editTagForItemAsync(target, null);
    }

    internal static bool TrySelectAllGalleryItems(MainWindowViewModel vm)
    {
        if (vm.DisplayMode == ImageDisplayMode.Paged)
        {
            vm.ReplaceSelectedFiles(vm.Images.Select(img => img.FilePath));
            return true;
        }

        var count = vm.ActiveFileList.Count;
        if (count == 0)
        {
            vm.ReplaceSelectedFiles(Array.Empty<string>());
            return true;
        }

        if (count > ContinuousSelectAllLimit)
        {
            vm.StatusText = $"当前连续列表共 {count} 个文件（超过 {ContinuousSelectAllLimit} 张全选上限），请使用鼠标框选或 Shift 连选";
            return false;
        }

        vm.ReplaceSelectedFiles(vm.ActiveFileList);
        vm.StatusText = $"已全选 {count} 个文件";
        return true;
    }

    public async Task OnWindowBackRequestedAsync(RoutedEventArgs e)
    {
        if (UsesOwnFolderNavigationInput(_owner.FocusManager?.GetFocusedElement())) return;
        await RunFolderNavigationShortcutAsync(e, goToParent: false);
    }

    public async Task RunFolderNavigationShortcutAsync(RoutedEventArgs e, bool goToParent)
    {
        if (_getWindowCloseStarted() || _getVm() is not { CanUseFolderNavigationShortcuts: true } vm)
            return;

        e.Handled = true;
        if (_folderNavigationShortcutRunning) return;

        _folderNavigationShortcutRunning = true;
        try
        {
            if (goToParent)
                await vm.NavigateToParentAsync();
            else
                await vm.NavigateBackAsync();
        }
        catch (OperationCanceledException)
        {
            // A newer navigation or window shutdown can supersede this request.
        }
        catch (Exception ex)
        {
            _getVirtualAndCards().ReportVirtualFolderError(goToParent ? "返回上一级失败" : "返回上一位置失败", ex);
        }
        finally
        {
            _folderNavigationShortcutRunning = false;
        }
    }

    public bool UsesOwnFolderNavigationInput(object? element)
    {
        static bool OwnsInput(object item) => item is TextBox or AutoCompleteBox or NumericUpDown or
            MenuBase or MenuItem or Popup or OverlayLayer or ComboBox { IsDropDownOpen: true };

        if (element is Visual visual &&
            (TopLevel.GetTopLevel(visual) is { } topLevel && !ReferenceEquals(topLevel, _owner) ||
             visual.GetSelfAndVisualAncestors().Any(OwnsInput)))
            return true;

        return element is ILogical logical && logical.GetSelfAndLogicalAncestors().Any(OwnsInput);
    }

    public void OnFolderTreeKeyDown(KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None ||
            e.Key is not (Key.Left or Key.Right) ||
            UsesOwnFolderNavigationInput(e.Source) ||
            UsesOwnFolderNavigationInput(_owner.FocusManager?.GetFocusedElement()) ||
            _lstFolders.SelectedItem is not FolderTreeNode node)
            return;

        e.Handled = true;
        if (e.Key == Key.Right)
        {
            if (!node.IsExpanded && node.HasExpander)
            {
                node.IsExpanded = true;
                return;
            }

            if (node.IsExpanded &&
                node.Children.FirstOrDefault(c => !FolderTreeNode.IsPlaceholderNode(c)) is { } firstChild)
            {
                _lstFolders.SelectedItem = firstChild;
                ScrollTreeItemIntoViewAndFocus(_lstFolders, firstChild);
            }
            return;
        }

        if (node.IsExpanded)
        {
            node.IsExpanded = false;
            return;
        }

        if (node.Depth > 0 &&
            FindParentInFlattenedTree(_requireVm().FlattenedFolderTree, node, n => n.Depth) is { } parent)
        {
            _lstFolders.SelectedItem = parent;
            ScrollTreeItemIntoViewAndFocus(_lstFolders, parent);
        }
    }

    public void OnVirtualFolderTreeKeyDown(KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None ||
            e.Key is not (Key.Left or Key.Right) ||
            UsesOwnFolderNavigationInput(e.Source) ||
            UsesOwnFolderNavigationInput(_owner.FocusManager?.GetFocusedElement()) ||
            _lstVirtualFolders.SelectedItem is not VirtualFolderTreeNode node)
            return;

        e.Handled = true;
        if (e.Key == Key.Right)
        {
            if (!node.IsExpanded && node.HasExpander)
            {
                node.IsExpanded = true;
                return;
            }

            if (node.IsExpanded &&
                node.Children.FirstOrDefault(c => !c.IsPlaceholder) is { } firstChild)
            {
                _lstVirtualFolders.SelectedItem = firstChild;
                ScrollTreeItemIntoViewAndFocus(_lstVirtualFolders, firstChild);
            }
            return;
        }

        if (node.IsExpanded)
        {
            node.IsExpanded = false;
            return;
        }

        if (node.Depth > 0 &&
            FindParentInFlattenedTree(_requireVm().FlattenedVirtualFolderTree, node, n => n.Depth) is { } parent)
        {
            _lstVirtualFolders.SelectedItem = parent;
            ScrollTreeItemIntoViewAndFocus(_lstVirtualFolders, parent);
        }
    }

    public void OnTreeScrollToNode(FolderTreeNode node)
    {
        if (_getWindowCloseStarted()) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnTreeScrollToNode(node));
            return;
        }
        _lstFolders.UpdateLayout();
        _lstFolders.ScrollIntoView(node);
        _lstFolders.UpdateLayout();
        _lstFolders.ContainerFromItem(node)?.BringIntoView();
    }

    private static TNode? FindParentInFlattenedTree<TNode>(
        IReadOnlyList<TNode> nodes,
        TNode target,
        Func<TNode, int> getDepth) where TNode : class
    {
        var targetDepth = getDepth(target);
        if (targetDepth <= 0) return null;

        var index = -1;
        for (var i = 0; i < nodes.Count; i++)
        {
            if (ReferenceEquals(nodes[i], target))
            {
                index = i;
                break;
            }
        }

        for (var i = index - 1; i >= 0; i--)
        {
            if (getDepth(nodes[i]) == targetDepth - 1)
                return nodes[i];
        }
        return null;
    }

    private static void ScrollTreeItemIntoViewAndFocus(ListBox listBox, object item)
    {
        listBox.ScrollIntoView(item);
        listBox.UpdateLayout();
        var container = listBox.ContainerFromItem(item);
        container?.BringIntoView();
        container?.Focus();
    }
}
