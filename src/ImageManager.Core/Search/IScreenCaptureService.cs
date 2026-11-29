using System.Runtime.InteropServices;
using ImageManager.Core.Models;

namespace ImageManager.Core.Search;

/// <summary>
/// 屏幕物理像素坐标矩形（允许负坐标以适配位于主屏左侧或上方的多显示器）。
/// </summary>
public readonly record struct ScreenPixelRect(int X, int Y, int Width, int Height);

/// <summary>
/// 请求采集的单台显示器描述。
/// </summary>
public sealed record ScreenCaptureDisplayRequest(ScreenPixelRect Bounds, double Scaling);

/// <summary>
/// 单台显示器的无损物理像素快照（Top-Down BGRA8888），使用原生非托管堆与原子引用计数管理生命周期，避免托管 LOH 膨胀。
/// </summary>
public sealed class CapturedDisplayFrame : IDisposable
{
    private IntPtr _buffer;
    private int _refCount;
    private int _ownerDisposed;

    private CapturedDisplayFrame(ScreenPixelRect bounds, double scaling, int stride, int byteLength, IntPtr buffer)
    {
        Bounds = bounds;
        Scaling = scaling;
        Stride = stride;
        ByteLength = byteLength;
        _buffer = buffer;
        _refCount = 1;
    }

    public CapturedDisplayFrame(ScreenPixelRect bounds, double scaling, int stride, byte[] bgraPixels)
    {
        ValidateParameters(bounds, scaling, stride, out var requiredBytes);
        ArgumentNullException.ThrowIfNull(bgraPixels);
        if (bgraPixels.Length < requiredBytes)
            throw new ArgumentException("像素缓冲区长度不足。", nameof(bgraPixels));

        var buffer = Marshal.AllocHGlobal(requiredBytes);
        try
        {
            Marshal.Copy(bgraPixels, 0, buffer, requiredBytes);
        }
        catch
        {
            Marshal.FreeHGlobal(buffer);
            throw;
        }

        Bounds = bounds;
        Scaling = scaling;
        Stride = stride;
        ByteLength = requiredBytes;
        _buffer = buffer;
        _refCount = 1;
    }

    public static CapturedDisplayFrame Allocate(ScreenPixelRect bounds, double scaling, int stride)
    {
        ValidateParameters(bounds, scaling, stride, out var byteLength);
        var buffer = Marshal.AllocHGlobal(byteLength);
        return new CapturedDisplayFrame(bounds, scaling, stride, byteLength, buffer);
    }

    public ScreenPixelRect Bounds { get; }
    public double Scaling { get; }
    public int Stride { get; }
    public int ByteLength { get; }

    public int PixelWidth => Bounds.Width;
    public int PixelHeight => Bounds.Height;

    /// <summary>
    /// 仅在已通过 <see cref="TryAddRef"/> 持有有效引用（或确定尚未释放）时读取原生像素指针。
    /// </summary>
    public IntPtr PixelBufferPointer => Volatile.Read(ref _buffer);

    /// <summary>
    /// 原生像素缓冲区是否已归还操作系统。
    /// </summary>
    public bool IsBufferReleased => Volatile.Read(ref _buffer) == IntPtr.Zero;

    /// <summary>
    /// 尝试增加一次活跃引用（例如提交到渲染线程绘制前），成功时必须配对调用 <see cref="Release"/>。
    /// </summary>
    public bool TryAddRef()
    {
        while (true)
        {
            var current = Volatile.Read(ref _refCount);
            if (current <= 0)
                return false;

            if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                return true;
        }
    }

    /// <summary>
    /// 归还由 <see cref="TryAddRef"/> 获取的引用；当引用计数降为 0 时立即向操作系统释放原生像素缓冲区。
    /// </summary>
    public void Release()
    {
        var remaining = Interlocked.Decrement(ref _refCount);
        if (remaining == 0)
        {
            FreeNativeBuffer();
            GC.SuppressFinalize(this);
        }
    }

    /// <summary>
    /// 按帧内物理像素坐标读取 RGB 分量（用于放大镜中心像素取色）。
    /// </summary>
    public bool TryGetPixelRgb(int pixelX, int pixelY, out byte r, out byte g, out byte b)
    {
        if (pixelX < 0 || pixelX >= PixelWidth || pixelY < 0 || pixelY >= PixelHeight)
        {
            r = g = b = 0;
            return false;
        }

        if (!TryAddRef())
        {
            r = g = b = 0;
            return false;
        }

        try
        {
            var ptr = Volatile.Read(ref _buffer);
            if (ptr == IntPtr.Zero)
            {
                r = g = b = 0;
                return false;
            }

            var offset = pixelY * Stride + pixelX * 4;
            b = Marshal.ReadByte(ptr, offset);
            g = Marshal.ReadByte(ptr, offset + 1);
            r = Marshal.ReadByte(ptr, offset + 2);
            return true;
        }
        finally
        {
            Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _ownerDisposed, 1) == 0)
            Release();
    }

    ~CapturedDisplayFrame()
    {
        FreeNativeBuffer();
    }

    private void FreeNativeBuffer()
    {
        var ptr = Interlocked.Exchange(ref _buffer, IntPtr.Zero);
        if (ptr != IntPtr.Zero)
            Marshal.FreeHGlobal(ptr);
    }

    private static void ValidateParameters(ScreenPixelRect bounds, double scaling, int stride, out int byteLength)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(bounds), "显示器像素尺寸必须大于 0。");
        if (scaling <= 0 || double.IsNaN(scaling) || double.IsInfinity(scaling))
            throw new ArgumentOutOfRangeException(nameof(scaling), "缩放系数必须大于 0。");
        if (stride < checked(bounds.Width * 4))
            throw new ArgumentOutOfRangeException(nameof(stride), "行字节跨度不足。");

        byteLength = checked(stride * bounds.Height);
    }
}

/// <summary>
/// 桌面多屏无损截图与选区裁剪导出服务契约。
/// </summary>
public interface IScreenCaptureService
{
    bool IsSupported { get; }

    Task<IReadOnlyList<CapturedDisplayFrame>> CaptureDisplaysAsync(
        IReadOnlyList<ScreenCaptureDisplayRequest> displays,
        CancellationToken ct = default);

    Task<string> SaveCroppedRegionAsync(
        CapturedDisplayFrame frame,
        ImageRegion region,
        CancellationToken ct = default);
}
