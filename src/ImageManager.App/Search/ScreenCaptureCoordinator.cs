using Avalonia.Controls;
using Avalonia.Threading;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Search;

namespace ImageManager.App.Search;

public enum ScreenCaptureStatus
{
    Succeeded,
    Cancelled,
    Failed
}

public sealed record ScreenCaptureResult(
    ScreenCaptureStatus Status,
    string? SavedImagePath = null,
    string? ErrorMessage = null);

/// <summary>
/// 多显示器桌面截图会话协调器：负责抓屏准备缓冲、每屏 1:1 零拷贝覆盖窗生命周期、分阶段原生内存释放与 Skia GPU 缓存清理。
/// </summary>
public sealed class ScreenCaptureCoordinator(IScreenCaptureService captureService)
{
    private readonly IScreenCaptureService _captureService = captureService;
    private bool _isCapturing;

    public async Task<ScreenCaptureResult> CaptureRegionAsync(
        Window owner,
        Func<Task>? prepareBeforeCapture = null,
        SkiaGpuCachePurger? gpuCachePurger = null,
        CancellationToken ct = default)
    {
        if (_isCapturing)
            return new ScreenCaptureResult(ScreenCaptureStatus.Cancelled);

        if (!_captureService.IsSupported)
            return new ScreenCaptureResult(ScreenCaptureStatus.Failed, ErrorMessage: "当前系统暂不支持屏幕截图功能。");

        _isCapturing = true;
        IReadOnlyList<CapturedDisplayFrame>? frames = null;
        var overlayOpened = false;
        try
        {
            AppLogger.Memory("ScreenCapture.Start");

            if (prepareBeforeCapture is not null)
                await prepareBeforeCapture();

            // 等待一帧渲染与短暂 DWM 合成刷新，确保下拉菜单/悬停预览已彻底退出再抓屏（主窗口保持不隐藏）。
            await Dispatcher.Yield(DispatcherPriority.Render);
            await Task.Delay(60, ct);

            var displays = CollectDisplayRequests(owner);
            if (displays.Count == 0)
                return new ScreenCaptureResult(ScreenCaptureStatus.Failed, ErrorMessage: "未检测到可用的显示器。");

            frames = await _captureService.CaptureDisplaysAsync(displays, ct);
            if (frames.Count == 0)
                return new ScreenCaptureResult(ScreenCaptureStatus.Failed, ErrorMessage: "屏幕画面采集失败。");

            long totalBytes = 0;
            foreach (var f in frames)
                totalBytes += f.ByteLength;
            AppLogger.Memory($"ScreenCapture.Captured displays={frames.Count} nativeMB={totalBytes / 1048576.0:F1}");

            overlayOpened = true;
            var picked = await ShowOverlaySessionAsync(owner, frames, ct);

            // 覆盖窗全部关闭后，第一时间释放所有未选中的副屏原生像素帧，只保留待裁剪的 1 块屏幕帧。
            var selectedFrame = picked?.Frame;
            foreach (var frame in frames)
            {
                if (!ReferenceEquals(frame, selectedFrame))
                    frame.Dispose();
            }

            AppLogger.Memory($"ScreenCapture.OverlayClosed picked={picked is not null}");

            if (picked is null)
                return new ScreenCaptureResult(ScreenCaptureStatus.Cancelled);

            var savedPath = await _captureService.SaveCroppedRegionAsync(picked.Value.Frame, picked.Value.Region, ct);
            return new ScreenCaptureResult(ScreenCaptureStatus.Succeeded, SavedImagePath: savedPath);
        }
        catch (OperationCanceledException)
        {
            return new ScreenCaptureResult(ScreenCaptureStatus.Cancelled);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[ScreenCapture] 截图流程异常: {ex.Message}");
            return new ScreenCaptureResult(ScreenCaptureStatus.Failed, ErrorMessage: $"截图失败：{ex.Message}");
        }
        finally
        {
            if (frames is not null)
            {
                foreach (var frame in frames)
                    frame.Dispose();
            }

            if (overlayOpened)
                await PurgeSkiaGpuCacheBestEffortAsync(gpuCachePurger);

            _isCapturing = false;
        }
    }

    private static async Task PurgeSkiaGpuCacheBestEffortAsync(SkiaGpuCachePurger? purger)
    {
        if (purger is null)
        {
            AppLogger.Memory("ScreenCapture.End");
            return;
        }

        try
        {
            // 等待 1 帧让 Avalonia 渲染线程处理完刚关闭的全屏覆盖窗离屏表面销毁，再执行 GPU 缓存驱逐。
            await Dispatcher.Yield(DispatcherPriority.Background);
            var purgeTask = purger.PurgeAsync();
            var completed = await Task.WhenAny(purgeTask, Task.Delay(350));
            if (ReferenceEquals(completed, purgeTask))
            {
                var result = await purgeTask;
                AppLogger.Memory(
                    $"ScreenCapture.AfterPurge purged={result.Purged} " +
                    $"gpuCache={result.BeforeBytes / 1048576.0:F1}->{result.AfterBytes / 1048576.0:F1}MB " +
                    $"res={result.BeforeResources}->{result.AfterResources}");
            }
            else
            {
                AppLogger.Memory("ScreenCapture.AfterPurge timedOut=True");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[ScreenCapture] 清理 Skia GPU 缓存失败: {ex.Message}");
        }
    }

    private static List<ScreenCaptureDisplayRequest> CollectDisplayRequests(Window owner)
    {
        var requests = new List<ScreenCaptureDisplayRequest>();
        var screens = owner.Screens.All;
        if (screens.Count == 0 && owner.Screens.Primary is { } primary)
            screens = [primary];

        foreach (var screen in screens)
        {
            var bounds = screen.Bounds;
            if (bounds.Width <= 0 || bounds.Height <= 0)
                continue;

            var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
            requests.Add(new ScreenCaptureDisplayRequest(
                new ScreenPixelRect(bounds.X, bounds.Y, bounds.Width, bounds.Height),
                scaling));
        }

        return requests;
    }

    private static async Task<(CapturedDisplayFrame Frame, ImageRegion Region)?> ShowOverlaySessionAsync(
        Window owner,
        IReadOnlyList<CapturedDisplayFrame> frames,
        CancellationToken ct)
    {
        var completion = new TaskCompletionSource<(CapturedDisplayFrame Frame, ImageRegion Region)?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var windows = new List<ScreenCaptureOverlayWindow>(frames.Count);
        var closingAll = false;

        void CloseAllAndComplete((CapturedDisplayFrame Frame, ImageRegion Region)? result)
        {
            if (closingAll)
                return;
            closingAll = true;

            foreach (var win in windows)
            {
                try { win.Close(); }
                catch (Exception ex) { AppLogger.Warn($"[ScreenCapture] 关闭覆盖窗失败: {ex.Message}"); }
            }

            completion.TrySetResult(result);
        }

        void ClearPeerSelections(ScreenCaptureOverlayWindow activeWindow)
        {
            foreach (var win in windows)
            {
                if (!ReferenceEquals(win, activeWindow))
                    win.ClearSelectionFromPeer();
            }
        }

        using var cancelRegistration = ct.Register(() =>
            Dispatcher.UIThread.Post(() => CloseAllAndComplete(null)));

        try
        {
            var ownerScreen = owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary;
            ScreenCaptureOverlayWindow? preferredWindow = null;

            foreach (var frame in frames)
            {
                var overlay = new ScreenCaptureOverlayWindow(
                    frame,
                    ClearPeerSelections,
                    (selectedFrame, region) => CloseAllAndComplete((selectedFrame, region)),
                    () => CloseAllAndComplete(null));

                overlay.Closed += (_, _) =>
                {
                    if (!closingAll)
                        CloseAllAndComplete(null);
                };

                windows.Add(overlay);
                if (ownerScreen is not null &&
                    ownerScreen.Bounds.X == frame.Bounds.X &&
                    ownerScreen.Bounds.Y == frame.Bounds.Y)
                {
                    preferredWindow = overlay;
                }
            }

            foreach (var win in windows)
                win.Show();

            var active = preferredWindow ?? windows.FirstOrDefault();
            active?.Activate();
            active?.Focus();

            return await completion.Task;
        }
        finally
        {
            CloseAllAndComplete(null);
            if (owner.IsVisible)
                owner.Activate();
        }
    }
}
