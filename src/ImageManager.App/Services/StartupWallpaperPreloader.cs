using System.IO;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.Services;

/// <summary>
/// Pre-decoded wallpaper payload prepared on a background thread before <c>MainWindow.Show()</c>
/// so the first rendered frame already displays the user's wallpaper and matching palette.
/// </summary>
public sealed class StartupWallpaperResult : IDisposable
{
    private Bitmap? _decodedBitmap;
    private int _applyClaimed;

    public StartupWallpaperResult(
        WallpaperSkinConfig config,
        bool isBaseDark,
        DynamicThemePalette palette,
        string renderImagePath,
        byte[]? displayBytes,
        Bitmap? decodedBitmap,
        bool needsDeferredFinalize)
    {
        Config = config;
        IsBaseDark = isBaseDark;
        Palette = palette;
        RenderImagePath = renderImagePath;
        DisplayBytes = displayBytes;
        _decodedBitmap = decodedBitmap;
        NeedsDeferredFinalize = needsDeferredFinalize;
    }

    public WallpaperSkinConfig Config { get; }
    public bool IsBaseDark { get; }
    public DynamicThemePalette Palette { get; }
    public string RenderImagePath { get; }
    public byte[]? DisplayBytes { get; }
    public bool NeedsDeferredFinalize { get; }

    public bool TryClaimApply() => Interlocked.Exchange(ref _applyClaimed, 1) == 0;

    public Bitmap? TakeDecodedBitmap() => Interlocked.Exchange(ref _decodedBitmap, null);

    public void Dispose()
    {
        var bmp = Interlocked.Exchange(ref _decodedBitmap, null);
        if (bmp is null)
            return;

        try { bmp.Dispose(); }
        catch (Exception ex) { AppLogger.Warn($"[WallpaperSkin] 释放未使用的启动壁纸位图失败: {ex.Message}"); }
    }
}

/// <summary>
/// Handoff state from pre-Show startup preload into <c>MainWindow.OnLoaded</c> / <c>SettingsDialogCoordinator</c>.
/// </summary>
public sealed record StartupWallpaperHandoff(
    bool AppliedBeforeShow,
    bool NeedsDeferredFinalize,
    Task<StartupWallpaperResult?>? PendingPreloadTask);

/// <summary>
/// Overlaps wallpaper disk read and bitmap decode with window construction so the first window frame
/// renders with the wallpaper already attached, while keeping slow disks strictly bounded.
/// </summary>
public static class StartupWallpaperPreloader
{
    public static readonly TimeSpan DefaultPreShowWaitBudget = TimeSpan.FromMilliseconds(350);

    public static bool IsLegacyBlurCachePath(string? bakedPath)
    {
        if (string.IsNullOrWhiteSpace(bakedPath))
            return false;

        return bakedPath.EndsWith("wallpaper_skin_baked.jpg", StringComparison.OrdinalIgnoreCase)
            || bakedPath.EndsWith("wallpaper_skin_blurred.png", StringComparison.OrdinalIgnoreCase);
    }

    public static bool NeedsPaletteAnalysis(WallpaperSkinConfig config)
        => !config.AverageLuminance.HasValue
            || (config.FollowAccent && string.IsNullOrWhiteSpace(config.AccentHex));

    public static Task<StartupWallpaperResult?> StartPreloadAsync(
        AppSettings settings,
        IWallpaperSkinService? skinService,
        Func<byte[]?, string?, Bitmap?>? decodeBitmap = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var cfg = WallpaperSkinConfig.FromSettings(settings);
        if (!cfg.HasWallpaper || !File.Exists(cfg.SourcePath))
            return Task.FromResult<StartupWallpaperResult?>(null);

        var isBaseDark = !string.Equals(settings.ThemeVariant, "Light", StringComparison.OrdinalIgnoreCase);
        var bakedPath = settings.WallpaperBakedPath?.Trim() ?? string.Empty;
        var decoder = decodeBitmap ?? ThemeSkinManager.TryLoadAndDecodeBitmap;

        return Task.Run<StartupWallpaperResult?>(async () =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                string renderPath = cfg.SourcePath;
                byte[]? displayBytes = null;
                bool needsBlurFinalize = false;

                if (cfg.BlurRadius > 0.1)
                {
                    if (!string.IsNullOrWhiteSpace(bakedPath) && File.Exists(bakedPath))
                    {
                        renderPath = bakedPath;
                        displayBytes = File.ReadAllBytes(bakedPath);
                        needsBlurFinalize = IsLegacyBlurCachePath(bakedPath);
                    }
                    else
                    {
                        // Show original immediately on frame 1 while background task bakes the WebP blur cache.
                        renderPath = cfg.SourcePath;
                        displayBytes = skinService is not null
                            ? await skinService.LoadDisplayImageBytesAsync(cfg.SourcePath, maxEdge: 4096, ct).ConfigureAwait(false)
                            : File.ReadAllBytes(cfg.SourcePath);
                        needsBlurFinalize = true;
                    }
                }
                else
                {
                    displayBytes = skinService is not null
                        ? await skinService.LoadDisplayImageBytesAsync(cfg.SourcePath, maxEdge: 4096, ct).ConfigureAwait(false)
                        : File.ReadAllBytes(cfg.SourcePath);
                    needsBlurFinalize = !string.IsNullOrWhiteSpace(bakedPath);
                }

                ct.ThrowIfCancellationRequested();
                var decoded = decoder(displayBytes, renderPath);
                if (ct.IsCancellationRequested)
                {
                    decoded?.Dispose();
                    return null;
                }

                var avgLum = cfg.AverageLuminance ?? (isBaseDark ? 0.25 : 0.80);
                var palette = DynamicThemePaletteGenerator.BuildPalette(
                    hasWallpaper: true,
                    isDarkThemeFallback: isBaseDark,
                    toneMode: cfg.ToneMode,
                    averageLuminance: avgLum,
                    followAccent: cfg.FollowAccent,
                    accentHex: cfg.AccentHex,
                    visibility: cfg.Visibility);

                var needsDeferredFinalize = needsBlurFinalize || NeedsPaletteAnalysis(cfg);
                return new StartupWallpaperResult(
                    cfg,
                    isBaseDark,
                    palette,
                    renderPath,
                    displayBytes,
                    decoded,
                    needsDeferredFinalize);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"[WallpaperSkin] 启动预加载壁纸失败 ({cfg.SourcePath}): {ex.Message}");
                return null;
            }
        }, ct);
    }

    public static async Task<StartupWallpaperHandoff> ApplyBeforeShowAsync(
        Window mainWindow,
        Task<StartupWallpaperResult?> preloadTask,
        TimeSpan preShowWaitBudget)
    {
        if (!preloadTask.IsCompleted && preShowWaitBudget > TimeSpan.Zero)
        {
            using var delayCts = new CancellationTokenSource();
            var delayTask = Task.Delay(preShowWaitBudget, delayCts.Token);
            var finished = await Task.WhenAny(preloadTask, delayTask);
            if (ReferenceEquals(finished, preloadTask))
                delayCts.Cancel();
        }

        if (preloadTask.IsCompletedSuccessfully)
        {
            var result = preloadTask.Result;
            if (result is null)
                return new StartupWallpaperHandoff(AppliedBeforeShow: false, NeedsDeferredFinalize: false, PendingPreloadTask: null);

            TryApplyPendingResult(mainWindow, result);
            return new StartupWallpaperHandoff(
                AppliedBeforeShow: true,
                NeedsDeferredFinalize: result.NeedsDeferredFinalize,
                PendingPreloadTask: null);
        }

        if (preloadTask.IsFaulted || preloadTask.IsCanceled)
        {
            if (preloadTask.Exception is not null)
                AppLogger.Warn($"[WallpaperSkin] 启动壁纸预加载异常: {preloadTask.Exception.GetBaseException().Message}");
            return new StartupWallpaperHandoff(AppliedBeforeShow: false, NeedsDeferredFinalize: true, PendingPreloadTask: null);
        }

        // Slow disk exceeded budget: show window immediately and attach result as soon as preload finishes,
        // completely independent of gallery/database initialization.
        AttachDelayedContinuation(mainWindow, preloadTask);
        return new StartupWallpaperHandoff(
            AppliedBeforeShow: false,
            NeedsDeferredFinalize: true,
            PendingPreloadTask: preloadTask);
    }

    public static bool TryApplyPendingResult(Window mainWindow, StartupWallpaperResult result)
    {
        if (!result.TryClaimApply())
            return false;

        using (result)
        {
            if (ThemeSkinManager.HasOwnedBackdropBitmap)
                return false;

            ApplyResultToWindow(mainWindow, result);
            return true;
        }
    }

    private static void AttachDelayedContinuation(Window mainWindow, Task<StartupWallpaperResult?> preloadTask)
    {
        _ = preloadTask.ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully || t.Result is null)
                return;

            var result = t.Result;
            Dispatcher.UIThread.Post(() =>
            {
                if (!mainWindow.IsVisible)
                {
                    result.Dispose();
                    return;
                }

                TryApplyPendingResult(mainWindow, result);
            }, DispatcherPriority.Render);
        }, TaskScheduler.Default);
    }

    private static void ApplyResultToWindow(Window mainWindow, StartupWallpaperResult result)
    {
        ThemeSkinManager.ApplyBakedSkin(
            mainWindow,
            result.IsBaseDark,
            result.Palette,
            imagePath: result.RenderImagePath,
            config: result.Config,
            preloadedBytes: result.DisplayBytes,
            predecodedBitmap: result.TakeDecodedBitmap());
    }
}
