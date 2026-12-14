using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using SkiaSharp;

namespace ImageManager.Infrastructure.Media;

/// <summary>
/// 基于 SkiaSharp 的动态壁纸皮肤服务：
/// 1) 96×96 快速降采样并委托 Core 层进行 18 色相桶加权聚类取色；
/// 2) 模糊度为 0 时尽可能零转码直接提供原始分辨率图片字节，仅超大尺寸用 CatmullRom 三次重采样等比防护；
/// 3) 模糊度 &gt; 0 时保留原图完整宽高比仅离线施加高斯模糊（不裁死 16:9），避免滚动图库时的实时 GPU 模糊开销。
/// </summary>
public sealed class SkiaWallpaperSkinService : IWallpaperSkinService
{
    private const int SampleSize = 96;
    private const int BlurredWebpQuality = 92;
    public const string BlurredCacheFileName = "wallpaper_skin_blurred.webp";
    public const string LegacyBlurredPngCacheFileName = "wallpaper_skin_blurred.png";
    public const string LegacyBakedCacheFileName = "wallpaper_skin_baked.jpg";

    public Task<WallpaperAnalysisResult> AnalyzeImageAsync(
        string imagePath,
        WallpaperToneMode toneMode = WallpaperToneMode.Auto,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            var isLight = toneMode == WallpaperToneMode.Light;
            return Task.FromResult(new WallpaperAnalysisResult(
                [isLight ? "#5C57B8" : "#A8A3F0"],
                isLight ? 0.80 : 0.25,
                isLight));
        }

        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var oriented = DecodeOrientedBitmap(imagePath, maxDecodeEdge: 512, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                if (oriented is null)
                {
                    var isLight = toneMode == WallpaperToneMode.Light;
                    return new WallpaperAnalysisResult(
                        [isLight ? "#5C57B8" : "#A8A3F0"],
                        isLight ? 0.80 : 0.25,
                        isLight);
                }

                ct.ThrowIfCancellationRequested();
                var sampleInfo = new SKImageInfo(SampleSize, SampleSize, SKColorType.Rgba8888, SKAlphaType.Premul);
                using var sampled = new SKBitmap(sampleInfo);
                using (var canvas = new SKCanvas(sampled))
                using (var paint = new SKPaint { IsAntialias = true })
                {
                    canvas.Clear(SKColors.Transparent);
                    canvas.DrawBitmap(oriented, new SKRect(0, 0, SampleSize, SampleSize), paint);
                }

                return DynamicThemePaletteGenerator.AnalyzePixels(
                    sampled.GetPixelSpan(),
                    SampleSize,
                    SampleSize,
                    isBgraOrder: false,
                    toneMode);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLogger.Warn($"[WallpaperSkin] 壁纸取色采样失败 ({imagePath}): {ex.Message}");
                var isLight = toneMode == WallpaperToneMode.Light;
                return new WallpaperAnalysisResult(
                    [isLight ? "#5C57B8" : "#A8A3F0"],
                    isLight ? 0.80 : 0.25,
                    isLight);
            }
        }, ct);
    }

    public Task<byte[]?> LoadDisplayImageBytesAsync(
        string imagePath,
        int maxEdge = 4096,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            return Task.FromResult<byte[]?>(null);

        return Task.Run<byte[]?>(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var clampedEdge = Math.Clamp(maxEdge, 256, 8192);
                if (CanPassthroughOriginalFile(imagePath, clampedEdge))
                    return File.ReadAllBytes(imagePath);

                using var decoded = DecodeOrientedBitmap(
                    imagePath,
                    maxDecodeEdge: clampedEdge,
                    new SKSamplingOptions(SKCubicResampler.CatmullRom));
                if (decoded is null)
                    return null;

                ct.ThrowIfCancellationRequested();
                using var img = SKImage.FromBitmap(decoded);
                using var encoded = img.Encode(SKEncodedImageFormat.Png, 100);
                return encoded?.ToArray();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLogger.Warn($"[WallpaperSkin] 读取壁纸显示图像失败 ({imagePath}): {ex.Message}");
                return null;
            }
        }, ct);
    }

    public Task<string?> BakeWallpaperAsync(
        WallpaperSkinConfig config,
        string cacheDirectory,
        int maxEdge = 2560,
        double referenceViewportWidth = WallpaperBlurMath.DefaultReferenceViewportWidth,
        double referenceViewportHeight = WallpaperBlurMath.DefaultReferenceViewportHeight,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.BlurRadius <= 0.1)
            return Task.FromResult<string?>(null);
        if (string.IsNullOrWhiteSpace(config.SourcePath) || !File.Exists(config.SourcePath))
            return Task.FromResult<string?>(null);
        if (string.IsNullOrWhiteSpace(cacheDirectory))
            return Task.FromResult<string?>(null);

        return Task.Run<string?>(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var clampedEdge = Math.Clamp(maxEdge, 512, 4096);
                using var src = DecodeOrientedBitmap(
                    config.SourcePath,
                    maxDecodeEdge: clampedEdge,
                    new SKSamplingOptions(SKCubicResampler.CatmullRom));
                if (src is null || src.Width <= 0 || src.Height <= 0)
                    return null;

                ct.ThrowIfCancellationRequested();

                // 保留原图完整宽高比，仅对整张图预计算高斯模糊，不做任何构图裁死
                var outW = src.Width;
                var outH = src.Height;
                var surfaceInfo = new SKImageInfo(outW, outH, SKColorType.Rgba8888, SKAlphaType.Premul);
                using var surface = SKSurface.Create(surfaceInfo);
                if (surface is null)
                    return null;

                var canvas = surface.Canvas;
                canvas.Clear(SKColors.Transparent);

                var blurSigma = WallpaperBlurMath.ComputeSourceImageBlurSigma(
                    config.BlurRadius,
                    outW,
                    outH,
                    config.Zoom,
                    referenceViewportWidth,
                    referenceViewportHeight);

                using var paint = new SKPaint
                {
                    IsAntialias = true,
                    ImageFilter = SKImageFilter.CreateBlur(blurSigma, blurSigma, SKShaderTileMode.Clamp)
                };
                using var srcImage = SKImage.FromBitmap(src);
                var sampling = new SKSamplingOptions(SKCubicResampler.CatmullRom);
                canvas.DrawImage(srcImage, new SKRect(0, 0, outW, outH), sampling, paint);
                canvas.Flush();

                ct.ThrowIfCancellationRequested();

                Directory.CreateDirectory(cacheDirectory);
                var finalPath = Path.Combine(cacheDirectory, BlurredCacheFileName);
                var tempPath = finalPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

                try
                {
                    using (var snapshot = surface.Snapshot())
                    using (var data = snapshot.Encode(SKEncodedImageFormat.Webp, BlurredWebpQuality))
                    {
                        if (data is null)
                            return null;
                        using var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        data.SaveTo(fs);
                        fs.Flush(true);
                    }

                    File.Move(tempPath, finalPath, overwrite: true);
                    TryDeleteLegacyBlurredCaches(cacheDirectory);
                    return finalPath;
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tempPath))
                            File.Delete(tempPath);
                    }
                    catch (Exception cleanupEx)
                    {
                        AppLogger.Warn($"[WallpaperSkin] 清理壁纸临时模糊文件失败 ({tempPath}): {cleanupEx.Message}");
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLogger.Warn($"[WallpaperSkin] 离线预计算模糊壁纸失败 ({config.SourcePath}): {ex.Message}");
                return null;
            }
        }, ct);
    }

    private static void TryDeleteLegacyBlurredCaches(string cacheDirectory)
    {
        foreach (var legacyName in new[] { LegacyBlurredPngCacheFileName, LegacyBakedCacheFileName })
        {
            var legacyPath = Path.Combine(cacheDirectory, legacyName);
            try
            {
                if (File.Exists(legacyPath))
                    File.Delete(legacyPath);
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"[WallpaperSkin] 清理旧版壁纸模糊缓存失败 ({legacyPath}): {ex.Message}");
            }
        }
    }

    private static bool CanPassthroughOriginalFile(string filePath, int maxEdge)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            using var codec = SKCodec.Create(stream);
            if (codec is null)
                return false;

            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0)
                return false;

            var origin = codec.EncodedOrigin;
            if (origin != SKEncodedOrigin.TopLeft && origin != SKEncodedOrigin.Default)
                return false;

            if (codec.FrameCount > 1)
                return false;

            var format = codec.EncodedFormat;
            if (format is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Bmp or SKEncodedImageFormat.Webp))
                return false;

            return Math.Max(info.Width, info.Height) <= maxEdge;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[WallpaperSkin] 检查壁纸原图头信息失败 ({filePath}): {ex.Message}");
            return false;
        }
    }

    private static SKBitmap? DecodeOrientedBitmap(string filePath, int maxDecodeEdge, SKSamplingOptions resizeSampling)
    {
        using var stream = File.OpenRead(filePath);
        using var codec = SKCodec.Create(stream);
        if (codec is null)
            return null;

        var rawInfo = codec.Info;
        if (rawInfo.Width <= 0 || rawInfo.Height <= 0)
            return null;

        var rawMaxSide = Math.Max(rawInfo.Width, rawInfo.Height);
        var scale = rawMaxSide <= maxDecodeEdge * 1.5
            ? 1.0f
            : Math.Min(1.0f, (float)(maxDecodeEdge * 1.15) / rawMaxSide);
        var scaledSize = codec.GetScaledDimensions(scale);
        var decodeInfo = new SKImageInfo(
            Math.Max(1, scaledSize.Width),
            Math.Max(1, scaledSize.Height),
            SKColorType.Rgba8888,
            SKAlphaType.Premul);

        var decoded = new SKBitmap(decodeInfo);
        var result = codec.GetPixels(decodeInfo, decoded.GetPixels());
        if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
        {
            decoded.Dispose();
            return null;
        }

        var origin = codec.EncodedOrigin;
        SKBitmap oriented;
        if (origin == SKEncodedOrigin.TopLeft || origin == SKEncodedOrigin.Default)
        {
            oriented = decoded;
        }
        else
        {
            oriented = ApplyExifOrigin(decoded, origin);
            decoded.Dispose();
        }

        var maxSide = Math.Max(oriented.Width, oriented.Height);
        if (maxSide <= maxDecodeEdge)
            return oriented;

        var resizeRatio = (double)maxDecodeEdge / maxSide;
        var targetW = Math.Max(1, (int)Math.Round(oriented.Width * resizeRatio));
        var targetH = Math.Max(1, (int)Math.Round(oriented.Height * resizeRatio));
        var resizedInfo = new SKImageInfo(targetW, targetH, SKColorType.Rgba8888, SKAlphaType.Premul);
        var resized = new SKBitmap(resizedInfo);
        using (var canvas = new SKCanvas(resized))
        using (var srcImg = SKImage.FromBitmap(oriented))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawImage(srcImg, new SKRect(0, 0, targetW, targetH), resizeSampling);
        }

        oriented.Dispose();
        return resized;
    }

    private static SKBitmap ApplyExifOrigin(SKBitmap source, SKEncodedOrigin origin)
    {
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var outW = swap ? source.Height : source.Width;
        var outH = swap ? source.Width : source.Height;

        var target = new SKBitmap(new SKImageInfo(outW, outH, source.ColorType, source.AlphaType));
        using var canvas = new SKCanvas(target);
        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Scale(-1, 1, outW * 0.5f, outH * 0.5f);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.RotateDegrees(180, outW * 0.5f, outH * 0.5f);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Scale(1, -1, outW * 0.5f, outH * 0.5f);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(outW, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, outH);
                canvas.RotateDegrees(270);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.Translate(outW, 0);
                canvas.RotateDegrees(90);
                canvas.Scale(1, -1, source.Width * 0.5f, source.Height * 0.5f);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(0, outH);
                canvas.RotateDegrees(270);
                canvas.Scale(1, -1, source.Width * 0.5f, source.Height * 0.5f);
                break;
        }

        canvas.DrawBitmap(source, 0, 0);
        return target;
    }
}
