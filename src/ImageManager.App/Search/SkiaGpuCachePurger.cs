using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;

namespace ImageManager.App.Search;

public readonly record struct SkiaGpuPurgeResult(
    bool Purged,
    long BeforeBytes,
    long AfterBytes,
    int BeforeResources,
    int AfterResources);

/// <summary>
/// 挂接在主窗口上的极轻量 1×1 透明清理触发器：仅在显式请求时于下一帧渲染线程上执行一次
/// <c>GRContext.PurgeUnlockedResources(false)</c>，用于即时驱逐全屏截图窗口退出后残留的 Skia GPU 纹理与离屏缓存。
/// </summary>
public sealed class SkiaGpuCachePurger : Control
{
    private readonly object _gate = new();
    private TaskCompletionSource<SkiaGpuPurgeResult>? _pending;

    public SkiaGpuCachePurger()
    {
        Width = 1;
        Height = 1;
        IsHitTestVisible = false;
        Focusable = false;
    }

    public Task<SkiaGpuPurgeResult> PurgeAsync()
    {
        TaskCompletionSource<SkiaGpuPurgeResult> tcs;
        lock (_gate)
        {
            if (_pending is { Task.IsCompleted: false } existing)
                return existing.Task;

            tcs = new TaskCompletionSource<SkiaGpuPurgeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending = tcs;
        }

        InvalidateVisual();
        return tcs.Task;
    }

    public override void Render(DrawingContext context)
    {
        TaskCompletionSource<SkiaGpuPurgeResult>? tcs;
        lock (_gate)
        {
            tcs = _pending;
            _pending = null;
        }

        if (tcs is not null)
            context.Custom(new PurgeDrawOperation(new Rect(0, 0, 1, 1), tcs));
    }

    private sealed class PurgeDrawOperation(Rect bounds, TaskCompletionSource<SkiaGpuPurgeResult> completion)
        : ICustomDrawOperation
    {
        private readonly TaskCompletionSource<SkiaGpuPurgeResult> _completion = completion;

        public Rect Bounds { get; } = bounds;

        public bool HitTest(Point p) => false;

        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);

        public void Render(ImmediateDrawingContext context)
        {
            var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature is null)
            {
                _completion.TrySetResult(default);
                return;
            }

            using var lease = feature.Lease();
            var grContext = lease.GrContext;
            if (grContext is null)
            {
                _completion.TrySetResult(default);
                return;
            }

            grContext.GetResourceCacheUsage(out var beforeResources, out var beforeBytes);
            grContext.PurgeUnlockedResources(scratchResourcesOnly: false);
            grContext.GetResourceCacheUsage(out var afterResources, out var afterBytes);
            _completion.TrySetResult(new SkiaGpuPurgeResult(
                Purged: true,
                BeforeBytes: beforeBytes,
                AfterBytes: afterBytes,
                BeforeResources: beforeResources,
                AfterResources: afterResources));
        }

        public void Dispose()
        {
            _completion.TrySetResult(default);
        }
    }
}
