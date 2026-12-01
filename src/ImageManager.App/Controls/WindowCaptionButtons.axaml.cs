using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace ImageManager.App.Controls;

/// <summary>
/// 现代化一体化窗口右上角控制按钮（最小化 / 最大化还原 / 关闭）。
/// 配合 Avalonia 12 的 WindowDecorationProperties.ElementRole 原生支持 Win11 贴靠分屏（Snap Layouts），
/// 并自动跟随宿主 Window 的 WindowState、CanResize、CanMinimize 与浅/深色主题变化。
/// </summary>
public partial class WindowCaptionButtons : UserControl
{
    private Window? _hostWindow;

    public WindowCaptionButtons()
    {
        InitializeComponent();
    }

    internal static (bool ShowMinimize, bool ShowMaximize) ComputeVisibility(
        bool canMinimize,
        bool canMaximize,
        bool canResize,
        bool showInTaskbar)
    {
        var showMaximize = canResize && canMaximize;
        var showMinimize = canMinimize && (showInTaskbar || canResize);
        return (showMinimize, showMaximize);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachToHost(TopLevel.GetTopLevel(this) as Window);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachFromHost();
        base.OnDetachedFromVisualTree(e);
    }

    private void AttachToHost(Window? window)
    {
        if (ReferenceEquals(_hostWindow, window))
        {
            SyncStateFromHost();
            return;
        }

        DetachFromHost();
        _hostWindow = window;
        if (_hostWindow is not null)
            _hostWindow.PropertyChanged += OnHostWindowPropertyChanged;

        SyncStateFromHost();
    }

    private void DetachFromHost()
    {
        if (_hostWindow is not null)
        {
            _hostWindow.PropertyChanged -= OnHostWindowPropertyChanged;
            _hostWindow = null;
        }
    }

    private void OnHostWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty ||
            e.Property == Window.CanResizeProperty ||
            e.Property == Window.CanMinimizeProperty ||
            e.Property == Window.CanMaximizeProperty ||
            e.Property == Window.ShowInTaskbarProperty)
        {
            SyncStateFromHost();
        }
    }

    private void SyncStateFromHost()
    {
        if (_hostWindow is not { } win)
            return;

        var (showMin, showMax) = ComputeVisibility(
            win.CanMinimize,
            win.CanMaximize,
            win.CanResize,
            win.ShowInTaskbar);

        BtnMinimize.IsVisible = showMin;
        BtnMaximize.IsVisible = showMax;

        var isMaximized = win.WindowState == WindowState.Maximized;
        MaximizeGlyph.IsVisible = !isMaximized;
        RestoreGlyph.IsVisible = isMaximized;
        ToolTip.SetTip(BtnMaximize, isMaximized ? "向下还原" : "最大化");
    }

    private void Minimize_Click(object? sender, RoutedEventArgs e)
    {
        if (_hostWindow is { CanMinimize: true } win)
            win.WindowState = WindowState.Minimized;
    }

    private void Maximize_Click(object? sender, RoutedEventArgs e)
    {
        if (_hostWindow is not { CanResize: true, CanMaximize: true } win)
            return;

        win.WindowState = win.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void Close_Click(object? sender, RoutedEventArgs e)
    {
        _hostWindow?.Close();
    }
}
