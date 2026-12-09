using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ImageManager.App.Controls;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;

namespace ImageManager.App.Gallery;

/// <summary>
/// 打包工作区响应式布局与分割条控制所需的控件引用。
/// </summary>
internal sealed record WorkspaceLayoutControls(
    Window Owner,
    Grid RootGrid,
    DetailPreviewPane DetailsPaneView,
    Control DetailSplitter,
    Button PreviewToggle,
    Button RegionPreviewToggle,
    TextBlock PreviewToggleLabel,
    Border WorkspaceSearchBar,
    Control WorkspaceSearchModesA,
    Control WorkspaceSearchBodyA,
    Border WorkspaceHeader,
    WrapPanel WorkspaceViewActions,
    Grid WorkspaceGallery,
    Border WorkspaceFooter,
    Slider WorkspaceZoomSlider,
    TextBlock WorkspaceLoadedInfo);

/// <summary>
/// 协调主工作区列宽响应式布局、详情预览栏分割条拖拽与键盘调节及搜索栏窄屏堆叠。
/// </summary>
internal sealed class WorkspaceLayoutController
{
    private readonly WorkspaceLayoutControls _controls;
    private readonly Func<MainWindowViewModel?> _getVm;
    private readonly Func<MainWindowViewModel> _requireVm;
    private readonly Func<bool> _getWindowCloseStarted;
    private readonly Func<double?> _getDetailDragWidth;
    private readonly Action<double?> _setDetailDragWidth;
    private readonly GalleryViewportController _viewport;
    private readonly Action _closeHoverPreview;
    private readonly Action<bool> _setRegionDetailsPaneOpen;

    private IPointer? _detailResizePointer;
    private double _detailDragStartX;
    private double _detailDragStartWidth;
    private DetailPaneLayout _workspaceLayout;

    public WorkspaceLayoutController(
        WorkspaceLayoutControls controls,
        Func<MainWindowViewModel?> getVm,
        Func<MainWindowViewModel> requireVm,
        Func<bool> getWindowCloseStarted,
        Func<double?> getDetailDragWidth,
        Action<double?> setDetailDragWidth,
        GalleryViewportController viewport,
        Action closeHoverPreview,
        Action<bool> setRegionDetailsPaneOpen)
    {
        _controls = controls;
        _getVm = getVm;
        _requireVm = requireVm;
        _getWindowCloseStarted = getWindowCloseStarted;
        _getDetailDragWidth = getDetailDragWidth;
        _setDetailDragWidth = setDetailDragWidth;
        _viewport = viewport;
        _closeHoverPreview = closeHoverPreview;
        _setRegionDetailsPaneOpen = setRegionDetailsPaneOpen;
    }

    public void ApplyWorkspaceGeometry(double width, double height)
    {
        if (width <= 0 || _getVm() is not { } viewModel)
            return;

        var details = viewModel.DetailsPane;
        var regionSearch = viewModel.IsRegionSearchActive;
        var sidebar = regionSearch ? 0 : width <= 880 ? 184 : 210;
        var layout = DetailPaneLayout.Calculate(width, sidebar, details.IsOpen,
            _getDetailDragWidth() ?? details.PreferredWidth, regionSearch);
        if (Math.Abs(_workspaceLayout.GalleryWidth - layout.GalleryWidth) >= 1)
            _viewport.CaptureContinuousResizeAnchor();

        _workspaceLayout = layout;
        _controls.RootGrid.ColumnDefinitions[0].Width = new GridLength(sidebar);
        _controls.RootGrid.ColumnDefinitions[2].Width = new GridLength(layout.SplitterWidth);
        _controls.RootGrid.ColumnDefinitions[3].Width = new GridLength(layout.IsOverlay ? 0 : layout.PaneWidth);
        Grid.SetColumn(_controls.DetailsPaneView, layout.IsOverlay ? 1 : 3);
        _controls.DetailsPaneView.ApplySize(layout.PaneWidth, height, layout.IsOverlay);
        _controls.DetailsPaneView.IsVisible = details.IsOpen;
        _controls.DetailSplitter.IsVisible = layout.SplitterWidth > 0;
        var regionInputWidth = Math.Min(Math.Clamp(width * .4, 300, 620), layout.GalleryWidth / 2);
        _controls.WorkspaceGallery.ColumnDefinitions[0].Width = new GridLength(regionSearch ? regionInputWidth : 0);
        Grid.SetRow(_controls.DetailsPaneView, regionSearch ? 2 : 1);
        Grid.SetRowSpan(_controls.DetailsPaneView, regionSearch ? 1 : 3);
        Grid.SetRow(_controls.DetailSplitter, regionSearch ? 2 : 1);
        Grid.SetRowSpan(_controls.DetailSplitter, regionSearch ? 1 : 3);
        AutomationProperties.SetName(_controls.DetailSplitter, $"调整预览栏宽度，当前 {layout.PaneWidth:0} DIP");
        var toggleText = details.IsOpen ? "收起预览栏" : "展开预览栏";
        AutomationProperties.SetName(_controls.PreviewToggle, toggleText);
        ToolTip.SetTip(_controls.PreviewToggle, toggleText);
        AutomationProperties.SetName(_controls.RegionPreviewToggle, toggleText);
        ToolTip.SetTip(_controls.RegionPreviewToggle, toggleText);
        _controls.PreviewToggleLabel.IsVisible = width > 720;

        var (searchGutter, narrowGallery, gutter, galleryMargin, stackSearch) =
            CalculateChromeMetrics(width, sidebar, layout.GalleryWidth);
        _controls.WorkspaceSearchBar.Padding = new Thickness(searchGutter, 2, searchGutter, 10);
        _controls.WorkspaceHeader.Padding = new Thickness(gutter, 12, gutter, 8);
        // Left side aligns cards with header/footer; right side releases the gutter corridor
        // to the dedicated 16 DIP gallery scrollbar track so the capsule never overlaps thumbnails.
        _controls.WorkspaceGallery.Margin = galleryMargin;
        _controls.WorkspaceFooter.Padding = new Thickness(gutter, 0, gutter, 0);
        _controls.WorkspaceZoomSlider.Width = narrowGallery ? 52 : 80;
        _controls.WorkspaceLoadedInfo.MaxWidth = narrowGallery ? 90 : double.PositiveInfinity;

        Grid.SetColumn(_controls.WorkspaceViewActions, narrowGallery ? 0 : 1);
        Grid.SetRow(_controls.WorkspaceViewActions, narrowGallery ? 1 : 0);
        _controls.WorkspaceViewActions.Margin = narrowGallery ? new Thickness(0, 3, 0, 0) : new Thickness(8, 0, 0, 0);

        SetWorkspaceSearchRows(_controls.WorkspaceSearchModesA, _controls.WorkspaceSearchBodyA, stackSearch);
    }

    internal static (double SearchGutter, bool NarrowGallery, double Gutter, Thickness GalleryMargin, bool StackSearch)
        CalculateChromeMetrics(double width, double sidebar, double galleryWidth)
    {
        var searchGutter = Math.Round(Math.Clamp(width * 0.021, 16, 32));
        var narrowGallery = galleryWidth <= 520;
        var gutter = narrowGallery ? 12 : searchGutter;
        var galleryMargin = new Thickness(gutter - 5, 0, Math.Max(4, gutter - 24), 0);
        var stackSearch = width - sidebar <= 1009;
        return (searchGutter, narrowGallery, gutter, galleryMargin, stackSearch);
    }

    public void OnDetailPanePropertyChanged(PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DetailPaneViewModel.IsOpen) or nameof(DetailPaneViewModel.PreferredWidth))
            ApplyWorkspaceGeometry(_controls.Owner.ClientSize.Width, _controls.Owner.ClientSize.Height);
    }

    public void TogglePreview()
    {
        var vm = _requireVm();
        if (vm.IsRegionSearchActive)
            _setRegionDetailsPaneOpen(!vm.DetailsPane.IsOpen);
        else
        {
            _closeHoverPreview();
            vm.SetDetailsPaneOpen(!vm.DetailsPane.IsOpen);
        }
    }

    public void DetailSplitter_PointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(_controls.DetailSplitter).Properties.IsLeftButtonPressed)
            return;

        _controls.DetailSplitter.Focus();
        _closeHoverPreview();
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            _requireVm().SetDetailsPaneWidth(DetailPaneLayout.DefaultWidth);
            return;
        }

        _detailResizePointer = e.Pointer;
        _detailDragStartX = e.GetPosition(_controls.RootGrid).X;
        _detailDragStartWidth = _workspaceLayout.PaneWidth;
        e.Pointer.Capture(_controls.DetailSplitter);
    }

    public void DetailSplitter_PointerMoved(PointerEventArgs e)
    {
        if (!ReferenceEquals(_detailResizePointer, e.Pointer))
            return;

        var delta = _detailDragStartX - e.GetPosition(_controls.RootGrid).X;
        if (_getDetailDragWidth() is null && Math.Abs(delta) < 1)
            return;
        _setDetailDragWidth(DetailPaneLayout.NormalizePreferredWidth(_detailDragStartWidth + delta));
        ApplyWorkspaceGeometry(_controls.Owner.ClientSize.Width, _controls.Owner.ClientSize.Height);
        e.Handled = true;
    }

    public void DetailSplitter_PointerReleased(PointerReleasedEventArgs e)
    {
        if (!ReferenceEquals(_detailResizePointer, e.Pointer))
            return;
        CommitDetailResize();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    public void DetailSplitter_PointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        if (ReferenceEquals(_detailResizePointer, e.Pointer))
            CommitDetailResize();
    }

    public void DetailSplitter_KeyDown(KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Left or Key.Right))
            return;
        var delta = e.Key == Key.Left ? DetailPaneLayout.KeyboardStep : -DetailPaneLayout.KeyboardStep;
        CommitDetailPaneWidth(_workspaceLayout.PaneWidth + delta);
        e.Handled = true;
    }

    public void CommitDetailResize()
    {
        _detailResizePointer = null;
        if (_getDetailDragWidth() is not { } width)
            return;
        _setDetailDragWidth(null);
        CommitDetailPaneWidth(width);
        var vm = _requireVm();
        if (!_getWindowCloseStarted() && vm.DisplayMode == ImageDisplayMode.Continuous &&
            vm.ContinuousDisplayGeometryIndex is not null)
            _viewport.QueueContinuousGeometryReflow(_viewport.GetContinuousAnchorIndex());
    }

    private void CommitDetailPaneWidth(double width)
    {
        var vm = _requireVm();
        var regionSearch = vm.IsRegionSearchActive;
        var sidebar = regionSearch ? 0 : _controls.Owner.ClientSize.Width <= 880 ? 184 : 210;
        vm.SetDetailsPaneWidth(DetailPaneLayout.AdjustPreferredWidth(_controls.Owner.ClientSize.Width,
            sidebar, vm.DetailsPane.PreferredWidth, width, regionSearch));
    }

    private static void SetWorkspaceSearchRows(Control modes, Control body, bool stacked)
    {
        if (modes.Parent is Grid grid)
            grid.RowSpacing = stacked ? 5 : 0;
        Grid.SetColumnSpan(modes, stacked ? 2 : 1);
        Grid.SetRow(body, stacked ? 1 : 0);
        Grid.SetColumn(body, stacked ? 0 : 1);
        Grid.SetColumnSpan(body, stacked ? 2 : 1);
    }
}
