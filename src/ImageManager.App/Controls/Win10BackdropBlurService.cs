using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using ImageManager.Common.Helpers;
using SkiaSharp;

namespace ImageManager.App.Controls;

/// <summary>
/// Windows 10 独立玻璃子窗口共享后景模糊纹理服务：
/// - 所有打开的 Win10 玻璃子窗口共用同一份 1/4 分辨率预模糊纹理（单屏 ~0.9MB / 双屏 ~2.4MB）；
/// - 首个子窗口打开前同步完成一次轻量化桌面底图捕获，并在后台线程异步完成高斯模糊与色彩提纯，不阻塞界面弹出；
/// - 主窗口壁纸/主题切换或移动/缩放时，带防抖异步调用 PrintWindow 刷新主窗口区域并无缝替换纹理；
/// - 当最后一个玻璃子窗口关闭时自动释放全部缓存，空闲状态零 CPU、零 GPU、零常驻内存。
/// </summary>
public static class Win10BackdropBlurService
{
    private const int MainRefreshDebounceMs = 90;

    internal sealed class BlurredBackdropSnapshot : IDisposable
    {
        public WriteableBitmap Bitmap { get; }
        public Win10BackdropBlurEngine.VirtualScreenBounds VirtualBounds { get; }
        public int PixelWidth { get; }
        public int PixelHeight { get; }

        public BlurredBackdropSnapshot(
            WriteableBitmap bitmap,
            Win10BackdropBlurEngine.VirtualScreenBounds virtualBounds,
            int pixelWidth,
            int pixelHeight)
        {
            Bitmap = bitmap;
            VirtualBounds = virtualBounds;
            PixelWidth = pixelWidth;
            PixelHeight = pixelHeight;
        }

        public void Dispose() => Bitmap.Dispose();
    }

    private static readonly HashSet<Win10BackdropBlurLayer> ActiveLayers = [];
    private static WeakReference<Window>? _mainWindowRef;
    private static SKBitmap? _baseDesktopQuarter;
    private static Win10BackdropBlurEngine.VirtualScreenBounds _baseVirtualBounds;
    private static BlurredBackdropSnapshot? _currentSnapshot;
    private static DispatcherTimer? _mainRefreshTimer;
    private static int _generation;

    internal static BlurredBackdropSnapshot? CurrentSnapshot => _currentSnapshot;

    private static bool IsWin10CustomGlassSupported =>
        OperatingSystem.IsWindows() && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    public static void RegisterMainWindow(Window mainWindow)
    {
        if (!IsWin10CustomGlassSupported)
            return;

        if (_mainWindowRef is not null
            && _mainWindowRef.TryGetTarget(out var existing)
            && ReferenceEquals(existing, mainWindow))
        {
            return;
        }

        _mainWindowRef = new WeakReference<Window>(mainWindow);
        mainWindow.PositionChanged += OnMainWindowGeometryChanged;
        mainWindow.SizeChanged += OnMainWindowGeometryChanged;
    }

    /// <summary>
    /// 在 Win10 玻璃子窗口即将显示前预先抓取干净的桌面底图并异步构建预模糊纹理。
    /// </summary>
    internal static void PrepareForOpeningWindow(Window openingWindow)
    {
        if (!IsWin10CustomGlassSupported)
            return;

        // 已有活跃子窗与可用纹理时直接复用，避免把已打开的子窗抓进背景里
        if (_currentSnapshot is not null && ActiveLayers.Count > 0)
            return;

        var openingHandle = openingWindow.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        var dpiScale = ResolveEffectiveDpiScale(openingWindow);

        if (!Win10BackdropBlurEngine.IsHandleVisibleOnScreen(openingHandle))
        {
            var rawQuarter = Win10BackdropBlurEngine.CaptureVirtualDesktopQuarter(out var virtBounds);
            if (rawQuarter is not null && virtBounds.IsValid)
            {
                ReplaceBaseDesktop(rawQuarter, virtBounds);
                ScheduleBackgroundBlurFromClone(rawQuarter, virtBounds, dpiScale);
                return;
            }
        }

        // 若窗口已可见或桌面捕获受限，退回通过 PrintWindow 仅抓主窗口画面（永不拍到子窗口自身）
        ScheduleMainWindowRefresh(immediate: true);
    }

    internal static void RegisterLayer(Win10BackdropBlurLayer layer, Window ownerWindow)
    {
        if (!IsWin10CustomGlassSupported)
            return;

        ActiveLayers.Add(layer);
        if (_currentSnapshot is not null)
        {
            layer.InvalidateVisual();
            return;
        }

        if (_baseDesktopQuarter is null)
            PrepareForOpeningWindow(ownerWindow);
    }

    internal static void UnregisterLayer(Win10BackdropBlurLayer layer)
    {
        ActiveLayers.Remove(layer);
        if (ActiveLayers.Count == 0)
            ReleaseAllCaches();
    }

    /// <summary>
    /// 主窗口壁纸/主题变化或布局显著更新时调用；无打开的子窗口时零开销立即返回。
    /// </summary>
    public static void NotifyMainWindowVisualChanged()
    {
        if (!IsWin10CustomGlassSupported || ActiveLayers.Count == 0)
            return;

        ScheduleMainWindowRefresh(immediate: false);
    }

    private static void OnMainWindowGeometryChanged(object? sender, EventArgs e)
    {
        if (ActiveLayers.Count == 0)
            return;

        ScheduleMainWindowRefresh(immediate: false);
    }

    private static void ScheduleMainWindowRefresh(bool immediate)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ScheduleMainWindowRefresh(immediate));
            return;
        }

        if (immediate)
        {
            _mainRefreshTimer?.Stop();
            RefreshMainWindowRegionNow();
            return;
        }

        _mainRefreshTimer ??= CreateDebounceTimer();
        _mainRefreshTimer.Stop();
        _mainRefreshTimer.Start();
    }

    private static DispatcherTimer CreateDebounceTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(MainRefreshDebounceMs) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (ActiveLayers.Count > 0)
                RefreshMainWindowRegionNow();
        };
        return timer;
    }

    private static void RefreshMainWindowRegionNow()
    {
        if (_mainWindowRef is null || !_mainWindowRef.TryGetTarget(out var mainWindow))
            return;
        if (!mainWindow.IsVisible || mainWindow.WindowState == WindowState.Minimized)
            return;

        var mainHwnd = mainWindow.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (mainHwnd == IntPtr.Zero)
            return;

        var mainQuarter = Win10BackdropBlurEngine.CaptureWindowQuarter(
            mainHwnd,
            out var mainLeft,
            out var mainTop,
            out var mainWidth,
            out var mainHeight);
        if (mainQuarter is null)
            return;

        var virtBounds = _baseVirtualBounds.IsValid
            ? _baseVirtualBounds
            : Win10BackdropBlurEngine.GetVirtualScreenBounds();
        if (!virtBounds.IsValid)
        {
            mainQuarter.Dispose();
            return;
        }

        var baseCopy = _baseDesktopQuarter?.Copy();
        var mainDpi = mainWindow.RenderScaling > 0 ? mainWindow.RenderScaling : 1.0;
        var isMainMaximized = mainWindow.WindowState == WindowState.Maximized;
        var fallbackColor = ResolveFallbackBgColor();
        var gen = Interlocked.Increment(ref _generation);

        Task.Run(() =>
        {
            SKBitmap? composited = null;
            try
            {
                composited = Win10BackdropBlurEngine.CompositeMainWindowOntoQuarter(
                    baseCopy,
                    virtBounds,
                    mainQuarter,
                    mainLeft,
                    mainTop,
                    mainWidth,
                    mainHeight,
                    mainDpi,
                    isMainMaximized,
                    fallbackColor);

                var quarterSigma = Win10BackdropBlurEngine.ComputeQuarterSigma(mainDpi);
                var blurred = Win10BackdropBlurEngine.BlurQuarterBitmap(composited, quarterSigma);
                CommitBlurredBitmapOnUiThread(blurred, virtBounds, gen);
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Win10BackdropBlurService: 刷新主窗口后景模糊失败 ({ex.Message})");
            }
            finally
            {
                baseCopy?.Dispose();
                mainQuarter.Dispose();
                composited?.Dispose();
            }
        });
    }

    private static void ReplaceBaseDesktop(SKBitmap rawQuarter, Win10BackdropBlurEngine.VirtualScreenBounds bounds)
    {
        var oldBase = _baseDesktopQuarter;
        _baseDesktopQuarter = rawQuarter;
        _baseVirtualBounds = bounds;
        oldBase?.Dispose();
    }

    private static void ScheduleBackgroundBlurFromClone(
        SKBitmap rawQuarter,
        Win10BackdropBlurEngine.VirtualScreenBounds bounds,
        double dpiScale)
    {
        var clone = rawQuarter.Copy();
        var gen = Interlocked.Increment(ref _generation);
        var quarterSigma = Win10BackdropBlurEngine.ComputeQuarterSigma(dpiScale);

        Task.Run(() =>
        {
            try
            {
                var blurred = Win10BackdropBlurEngine.BlurQuarterBitmap(clone, quarterSigma);
                CommitBlurredBitmapOnUiThread(blurred, bounds, gen);
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Win10BackdropBlurService: 后台计算预模糊纹理失败 ({ex.Message})");
            }
            finally
            {
                clone.Dispose();
            }
        });
    }

    private static void CommitBlurredBitmapOnUiThread(
        SKBitmap blurred,
        Win10BackdropBlurEngine.VirtualScreenBounds bounds,
        int gen)
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (gen != Volatile.Read(ref _generation))
                    return;

                var wb = CreateWriteableBitmapFromSkBitmap(blurred);
                var next = new BlurredBackdropSnapshot(wb, bounds, blurred.Width, blurred.Height);
                var previous = _currentSnapshot;
                _currentSnapshot = next;

                foreach (var layer in ActiveLayers)
                    layer.InvalidateVisual();

                if (previous is not null)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        try { previous.Dispose(); }
                        catch (Exception ex) { AppLogger.Warn($"Win10BackdropBlurService: 释放旧模糊纹理失败 ({ex.Message})"); }
                    }, DispatcherPriority.Background);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Win10BackdropBlurService: 提交预模糊纹理到 UI 失败 ({ex.Message})");
            }
            finally
            {
                blurred.Dispose();
            }
        }, DispatcherPriority.Render);
    }

    private static WriteableBitmap CreateWriteableBitmapFromSkBitmap(SKBitmap src)
    {
        var wb = new WriteableBitmap(
            new PixelSize(src.Width, src.Height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Opaque);

        using var fb = wb.Lock();
        var srcPtr = src.GetPixels();
        var srcStride = src.RowBytes;
        var dstStride = fb.RowBytes;
        var copyRowBytes = Math.Min(srcStride, dstStride);

        if (srcStride == dstStride)
        {
            var total = srcStride * src.Height;
            var buffer = new byte[total];
            Marshal.Copy(srcPtr, buffer, 0, total);
            Marshal.Copy(buffer, 0, fb.Address, total);
        }
        else
        {
            var rowBuf = new byte[copyRowBytes];
            for (var y = 0; y < src.Height; y++)
            {
                Marshal.Copy(srcPtr + y * srcStride, rowBuf, 0, copyRowBytes);
                Marshal.Copy(rowBuf, 0, fb.Address + y * dstStride, copyRowBytes);
            }
        }

        return wb;
    }

    private static double ResolveEffectiveDpiScale(Window openingWindow)
    {
        if (openingWindow.RenderScaling > 0)
            return openingWindow.RenderScaling;
        if (_mainWindowRef is not null && _mainWindowRef.TryGetTarget(out var main) && main.RenderScaling > 0)
            return main.RenderScaling;
        return 1.0;
    }

    private static SKColor ResolveFallbackBgColor()
    {
        var isDark = Application.Current?.RequestedThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        return isDark ? new SKColor(25, 25, 28) : new SKColor(244, 245, 248);
    }

    private static void ReleaseAllCaches()
    {
        Interlocked.Increment(ref _generation);
        _mainRefreshTimer?.Stop();

        var oldBase = _baseDesktopQuarter;
        _baseDesktopQuarter = null;
        _baseVirtualBounds = default;
        oldBase?.Dispose();

        var oldSnapshot = _currentSnapshot;
        _currentSnapshot = null;
        if (oldSnapshot is not null)
        {
            Dispatcher.UIThread.Post(() =>
            {
                try { oldSnapshot.Dispose(); }
                catch (Exception ex) { AppLogger.Warn($"Win10BackdropBlurService: 清理闲置模糊缓存失败 ({ex.Message})"); }
            }, DispatcherPriority.Background);
        }
    }
}
