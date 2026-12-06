using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using ImageManager.App.Controls;
using ImageManager.App.Models;
using ImageManager.App.ViewModels;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;

namespace ImageManager.App.Gallery;

/// <summary>
/// Manages hover-preview debounce timing, background pixel decoding, and popup lifecycle for gallery thumbnails.
/// </summary>
internal sealed class HoverPreviewController
{
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    private readonly Window _owner;
    private readonly Control _rootGrid;
    private readonly Popup _host;
    private readonly HoverPreviewPopup _popup;
    private readonly Func<MainWindowViewModel?> _getVm;
    private readonly Func<string, bool> _isSourceAvailable;
    private readonly DispatcherTimer _hoverPreviewTimer;
    private DispatcherTimer _hoverPreviewCloseTimer = null!;
    private CancellationTokenSource? _hoverPreviewCts;
    private ImageViewItem? _hoverPreviewCandidate;
    private Border? _hoverPreviewSource;
    private PixelRect? _hoverPreviewSourceRect;
    private PixelPoint _hoverPreviewAnchor;
    private PixelPoint? _hoverPreviewLastPointerScreen;
    private int _hoverPreviewRequestVersion;
    private int _hoverPreviewCloseGeneration;

    public HoverPreviewController(
        Window owner,
        Control rootGrid,
        Popup host,
        HoverPreviewPopup popup,
        Func<MainWindowViewModel?> getVm,
        Func<string, bool> isSourceAvailable)
    {
        _owner = owner;
        _rootGrid = rootGrid;
        _host = host;
        _popup = popup;
        _getVm = getVm;
        _isSourceAvailable = isSourceAvailable;

        _host.PlacementTarget = _rootGrid;
        _hoverPreviewTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(600),
            DispatcherPriority.Background,
            OnHoverPreviewTimerTick);
        CreateHoverPreviewCloseTimer();
    }

    public void ReleasePopup()
    {
        _host.IsOpen = false;
        _popup.ResetPreviewSurface();
    }

    public void OnThumbnailPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is not Border border || border.DataContext is not ImageViewItem item)
            return;
        if (!_isSourceAvailable(item.FilePath) || !FileTypeConstants.IsImageFile(item.FilePath))
            return;

        var pointer = _owner.PointToScreen(e.GetPosition(_owner));
        _hoverPreviewLastPointerScreen = pointer;
        BeginHoverPreview(border, item, pointer);
    }

    public void OnThumbnailPointerExited(object? sender, PointerEventArgs e)
    {
        if (sender is Border border && border.DataContext == _hoverPreviewCandidate)
            ScheduleHoverPreviewClose();
    }

    public void OnThumbnailPointerMoved(Border border, ImageViewItem item, PixelPoint pointer)
    {
        if (_hoverPreviewCandidate != item || !ReferenceEquals(_hoverPreviewSource, border))
            BeginHoverPreview(border, item, pointer);
        else
            UpdatePendingHoverPreviewAnchor(border, item, pointer);
    }

    public void Close()
    {
        _hoverPreviewTimer.Stop();
        StopHoverPreviewCloseTimer();
        _hoverPreviewCandidate = null;
        _hoverPreviewSource = null;
        _hoverPreviewSourceRect = null;
        _hoverPreviewLastPointerScreen = null;
        _hoverPreviewRequestVersion++;

        var cts = _hoverPreviewCts;
        _hoverPreviewCts = null;
        cts?.Cancel();

        _host.IsOpen = false;
        _popup.ResetPreviewSurface();
    }

    private void CreateHoverPreviewCloseTimer()
    {
        var generation = ++_hoverPreviewCloseGeneration;
        _hoverPreviewCloseTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(220),
            DispatcherPriority.Background,
            (_, _) =>
            {
                if (generation == _hoverPreviewCloseGeneration)
                    CloseHoverPreviewIfPointerLeftHoverSession();
            });
    }

    private void StopHoverPreviewCloseTimer()
    {
        _hoverPreviewCloseGeneration++;
        _hoverPreviewCloseTimer.Stop();
    }

    private static int GetHoverPreviewMaxSize(MainWindowViewModel vm) =>
        vm.AppSettings.HoverPreviewMaxSize > 0
            ? vm.AppSettings.HoverPreviewMaxSize
            : HoverPreviewPopup.DefaultMaxPreviewWidth;

    private void BeginHoverPreview(Border source, ImageViewItem item, PixelPoint anchor)
    {
        StopHoverPreviewCloseTimer();
        if (_hoverPreviewCandidate == item && ReferenceEquals(_hoverPreviewSource, source))
            return;

        Close();
        _hoverPreviewCandidate = item;
        _hoverPreviewSource = source;
        _hoverPreviewSourceRect = GetScreenRect(source);
        _hoverPreviewAnchor = anchor;
        _hoverPreviewLastPointerScreen = anchor;
        _hoverPreviewTimer.Start();
    }

    private void UpdatePendingHoverPreviewAnchor(Border source, ImageViewItem item, PixelPoint anchor)
    {
        if (_hoverPreviewCandidate != item || !ReferenceEquals(_hoverPreviewSource, source) || _host.IsOpen)
            return;

        _hoverPreviewAnchor = anchor;
        _hoverPreviewLastPointerScreen = anchor;
        _hoverPreviewSourceRect = GetScreenRect(source);
        _hoverPreviewTimer.Stop();

        // Movement during an in-flight decode starts a fresh stillness session.
        // The completed old request is discarded by the request version check.
        var cts = _hoverPreviewCts;
        _hoverPreviewCts = null;
        if (cts != null)
        {
            _hoverPreviewRequestVersion++;
            cts.Cancel();
        }

        _hoverPreviewTimer.Start();
    }

    private void OnHoverPreviewTimerTick(object? sender, EventArgs e)
    {
        _hoverPreviewTimer.Stop();
        if (_hoverPreviewCandidate is not { } item || !FileTypeConstants.IsImageFile(item.FilePath))
            return;

        var cts = new CancellationTokenSource();
        _hoverPreviewCts = cts;
        var requestVersion = ++_hoverPreviewRequestVersion;
        _ = ShowHoverPreviewAsync(item, _hoverPreviewAnchor, requestVersion, cts);
    }

    private async Task ShowHoverPreviewAsync(
        ImageViewItem item,
        PixelPoint anchor,
        int requestVersion,
        CancellationTokenSource cts)
    {
        try
        {
            var vm = _getVm();
            if (vm == null)
                return;

            var maxPreviewSize = GetHoverPreviewMaxSize(vm);
            var thumbCache = vm.ThumbnailCache;
            var result = await Task.Run(() =>
            {
                cts.Token.ThrowIfCancellationRequested();
                if (!File.Exists(item.FilePath))
                    return (Pixels: (byte[]?)null, DecodedWidth: 0, DecodedHeight: 0, OriginalWidth: 0, OriginalHeight: 0, FileSize: 0L);

                var (width, height) = thumbCache.GetDimensions(item.FilePath);
                if (width <= 0 || height <= 0)
                    return (Pixels: (byte[]?)null, DecodedWidth: 0, DecodedHeight: 0, OriginalWidth: 0, OriginalHeight: 0, FileSize: 0L);

                var scale = Math.Min(1d, Math.Min(maxPreviewSize / (double)width, maxPreviewSize / (double)height));
                var decodeWidth = Math.Max(1, (int)Math.Round(width * scale));
                var (pixels, decodedWidth, decodedHeight) = thumbCache.DecodeRawPixels(item.FilePath, decodeWidth);
                cts.Token.ThrowIfCancellationRequested();
                long fileSize = new FileInfo(item.FilePath).Length;
                return (Pixels: pixels, DecodedWidth: decodedWidth, DecodedHeight: decodedHeight,
                    OriginalWidth: width, OriginalHeight: height, FileSize: fileSize);
            }, cts.Token);

            if (cts.Token.IsCancellationRequested || requestVersion != _hoverPreviewRequestVersion ||
                _hoverPreviewCandidate != item || result.Pixels == null)
                return;

            _popup.MaxPreviewWidth = maxPreviewSize;
            _popup.MaxPreviewHeight = maxPreviewSize;
            var sourceRect = GetScreenRect(_hoverPreviewSource!);
            _hoverPreviewSourceRect = sourceRect;
            var popupPosition = _popup.Present(
                result.Pixels,
                result.DecodedWidth,
                result.DecodedHeight,
                item.FileName,
                result.OriginalWidth,
                result.OriginalHeight,
                result.FileSize,
                _owner,
                anchor,
                sourceRect);
            if (popupPosition is not { } position)
                return;

            var clientPosition = _rootGrid.PointToClient(position);
            _host.PlacementRect = new Rect(clientPosition, new Size(1, 1));
            _host.IsOpen = true;
            Dispatcher.UIThread.Post(_popup.RefreshActualScreenRect, DispatcherPriority.Loaded);
        }
        catch (OperationCanceledException)
        {
            // Pointer movement and view changes intentionally cancel pending reads.
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"悬停预览加载失败: {Path.GetFileName(item.FilePath)}: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_hoverPreviewCts, cts))
                _hoverPreviewCts = null;
            cts.Dispose();
        }
    }

    private static PixelRect GetScreenRect(Border source)
    {
        var topLeft = source.PointToScreen(new Point(0, 0));
        var bottomRight = source.PointToScreen(new Point(source.Bounds.Width, source.Bounds.Height));
        return new PixelRect(
            topLeft.X,
            topLeft.Y,
            Math.Max(1, bottomRight.X - topLeft.X),
            Math.Max(1, bottomRight.Y - topLeft.Y));
    }

    private bool TryGetCursorScreenPoint(out PixelPoint point)
    {
        if (OperatingSystem.IsWindows() && GetCursorPos(out var nativePoint))
        {
            point = new PixelPoint(nativePoint.X, nativePoint.Y);
            _hoverPreviewLastPointerScreen = point;
            return true;
        }

        if (_hoverPreviewLastPointerScreen is { } lastPoint)
        {
            point = lastPoint;
            return true;
        }

        point = default;
        return false;
    }

    private bool IsCursorInActiveHoverSession()
    {
        if (_hoverPreviewCandidate == null || !TryGetCursorScreenPoint(out var cursor))
            return false;

        var sourceRect = _hoverPreviewSource != null
            ? GetScreenRect(_hoverPreviewSource)
            : _hoverPreviewSourceRect;
        return sourceRect is { } source && cursor.X >= source.X && cursor.X < source.Right &&
            cursor.Y >= source.Y && cursor.Y < source.Bottom;
    }

    private void ScheduleHoverPreviewClose()
    {
        _hoverPreviewTimer.Stop();
        StopHoverPreviewCloseTimer();
        CreateHoverPreviewCloseTimer();
        _hoverPreviewCloseTimer.Start();
    }

    private void CloseHoverPreviewIfPointerLeftHoverSession()
    {
        if (IsCursorInActiveHoverSession())
        {
            StopHoverPreviewCloseTimer();
            return;
        }

        Close();
    }
}
