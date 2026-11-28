using System.Runtime.InteropServices;
using ImageManager.Common.Constants;
using SkiaSharp;

namespace ImageManager.Infrastructure.Imaging;


/// <summary>Decoded GIF frame with JPEG data and display duration.</summary>
public sealed class GifFrame(byte[] jpegData, int durationMs)
{
    public byte[] JpegData { get; } = jpegData;
    public int DurationMs { get; } = durationMs;
}
public static class ThumbnailGenerator
{
    internal const long MaxThumbnailPixels = 1_500_000;

    internal static (int Width, int Height) ComputeTargetSize(int origW, int origH, int decodeWidth)
    {
        int targetWidth = Math.Max(1, Math.Min(Math.Max(1, decodeWidth), origW));
        int targetHeight = Math.Max(1, (int)Math.Round(origH * ((double)targetWidth / origW)));
        long pixels = (long)targetWidth * targetHeight;
        if (pixels > MaxThumbnailPixels)
        {
            double shrink = Math.Sqrt((double)MaxThumbnailPixels / pixels);
            targetWidth = Math.Max(1, (int)Math.Round(targetWidth * shrink));
            targetHeight = Math.Max(1, (int)Math.Round(targetHeight * shrink));
        }
        return (targetWidth, targetHeight);
    }

    /// <summary>Re-encodes in-memory artwork as a JPEG constrained by its longest edge.</summary>
    public static byte[]? NormalizeJpeg(byte[] imageData, int maxLongestEdge)
    {
        try
        {
            using var stream = new MemoryStream(imageData, writable: false);
            using var codec = SKCodec.Create(stream);
            if (codec == null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
                return null;

            var longestEdge = Math.Max(codec.Info.Width, codec.Info.Height);
            var scale = Math.Min(1f, (float)maxLongestEdge / longestEdge);
            var targetWidth = Math.Max(1, (int)Math.Round(codec.Info.Width * scale));
            var targetHeight = Math.Max(1, (int)Math.Round(codec.Info.Height * scale));
            var colorType = codec.Info.ColorType == SKColorType.Unknown ? SKColorType.Rgba8888 : codec.Info.ColorType;
            var alphaType = codec.Info.AlphaType == SKAlphaType.Unknown ? SKAlphaType.Premul : codec.Info.AlphaType;

            using var decoded = new SKBitmap(new SKImageInfo(codec.Info.Width, codec.Info.Height, colorType, alphaType));
            if (codec.GetPixels(decoded.Info, decoded.GetPixels()) != SKCodecResult.Success)
                return null;

            SKBitmap? resized = null;
            try
            {
                var output = targetWidth == decoded.Width && targetHeight == decoded.Height
                    ? decoded
                    : resized = decoded.Resize(new SKSizeI(targetWidth, targetHeight),
                        new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                if (output == null)
                    return null;

                using var image = SKImage.FromBitmap(output);
                using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, 85);
                return jpeg?.ToArray();
            }
            finally
            {
                resized?.Dispose();
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Generates a JPEG thumbnail from an already cached JPEG cover.</summary>
    public static byte[]? Generate(byte[] imageData, int decodeWidth)
    {
        try
        {
            using var stream = new MemoryStream(imageData, writable: false);
            using var codec = SKCodec.Create(stream);
            if (codec == null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
                return null;

            var (targetWidth, targetHeight) = ComputeTargetSize(codec.Info.Width, codec.Info.Height, decodeWidth);
            var colorType = codec.Info.ColorType == SKColorType.Unknown ? SKColorType.Rgba8888 : codec.Info.ColorType;
            var alphaType = codec.Info.AlphaType == SKAlphaType.Unknown ? SKAlphaType.Premul : codec.Info.AlphaType;
            using var decoded = new SKBitmap(new SKImageInfo(codec.Info.Width, codec.Info.Height, colorType, alphaType));
            if (codec.GetPixels(decoded.Info, decoded.GetPixels()) != SKCodecResult.Success)
                return null;

            SKBitmap? resized = null;
            try
            {
                var output = targetWidth == decoded.Width && targetHeight == decoded.Height
                    ? decoded
                    : resized = decoded.Resize(new SKSizeI(targetWidth, targetHeight),
                        new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                if (output == null)
                    return null;

                using var image = SKImage.FromBitmap(output);
                using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, 85);
                return jpeg?.ToArray();
            }
            finally
            {
                resized?.Dispose();
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Generate thumbnail bytes (JPEG). Always uses SKCodec-based decode to avoid
    /// loading full-resolution bitmaps into memory, even for images with moderate
    /// pixel dimensions but large file sizes (e.g. 200 MB+ high-bit-depth TIFFs).
    /// </summary>
    public static byte[]? Generate(string filePath, int decodeWidth)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            using var codec = SKCodec.Create(stream);
            if (codec == null) return null;

            int origW = codec.Info.Width;
            int origH = codec.Info.Height;
            if (origW <= 0 || origH <= 0) return null;
            var (targetWidth, targetHeight) = ComputeTargetSize(origW, origH, decodeWidth);

            // JPEG supports 1/1, 1/2, 1/4, 1/8. Pick the smallest scale >= desiredScale
            // so the decode is never smaller than target (avoids upscale blur).
            float desiredScale = (float)targetWidth / origW;

            bool useDirectDecode = false;
            int decodeW, decodeH;

            if (desiredScale >= 1f)
            {
                // Target >= original: decode at full size (small image fits in memory)
                decodeW = origW;
                decodeH = origH;
            }
            else
            {
                float jpegScale;
                if (desiredScale <= 0.125f) jpegScale = 0.125f;
                else if (desiredScale <= 0.25f) jpegScale = 0.25f;
                else if (desiredScale <= 0.5f) jpegScale = 0.5f;
                else jpegScale = 1f;

                if (jpegScale >= 1f)
                {
                    // No native scale-down available for this ratio.
                    // If original is more than 2x target, decode directly at target
                    // size to avoid loading a huge full-resolution bitmap.
                    if (origW > targetWidth * 2 || origH > targetHeight * 2)
                    {
                        useDirectDecode = true;
                        decodeW = targetWidth;
                        decodeH = targetHeight;
                    }
                    else
                    {
                        decodeW = origW;
                        decodeH = origH;
                    }
                }
                else
                {
                    var decodeSize = codec.GetScaledDimensions(jpegScale);
                    decodeW = decodeSize.Width;
                    decodeH = decodeSize.Height;

                    // Format doesn't support native scale-down (PNG, TIFF, etc.)
                    if (decodeW == 0 || decodeH == 0)
                    {
                        useDirectDecode = true;
                        decodeW = targetWidth;
                        decodeH = targetHeight;
                    }
                }
            }

            if (useDirectDecode)
            {
                // Re-open file for a fresh codec
                using var stream2 = File.OpenRead(filePath);
                using var codec2 = SKCodec.Create(stream2);
                if (codec2 == null) return null;

                var cInfo = codec2.Info;
                var ct = cInfo.ColorType != SKColorType.Unknown ? cInfo.ColorType : SKColorType.Rgba8888;
                var at = cInfo.AlphaType != SKAlphaType.Unknown ? cInfo.AlphaType : SKAlphaType.Premul;
                var info = new SKImageInfo(targetWidth, targetHeight, ct, at);

                using var bitmap = new SKBitmap(info);
                if (codec2.GetPixels(info, bitmap.GetPixels()) != SKCodecResult.Success)
                    return null;
                using var image = SKImage.FromBitmap(bitmap);
                using var data = image.Encode(SKEncodedImageFormat.Jpeg, 85);
                return data.ToArray();
            }

            // Match output format to codec''s native color type
            var ci = codec.Info;
            var outColorType = ci.ColorType != SKColorType.Unknown ? ci.ColorType : SKColorType.Rgba8888;
            var outAlphaType = ci.AlphaType != SKAlphaType.Unknown ? ci.AlphaType : SKAlphaType.Premul;

            var decodeInfo = new SKImageInfo(decodeW, decodeH, outColorType, outAlphaType);
            using var decoded = new SKBitmap(decodeInfo);
            if (codec.GetPixels(decodeInfo, decoded.GetPixels()) != SKCodecResult.Success)
                return null;

            SKBitmap? resized = null;
            try
            {
                var final = decodeW == targetWidth && decodeH == targetHeight
                    ? decoded
                    : resized = decoded.Resize(new SKSizeI(targetWidth, targetHeight),
                        new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                if (final == null) return null;
                using var skImage = SKImage.FromBitmap(final);
                using var jpeg = skImage.Encode(SKEncodedImageFormat.Jpeg, 85);
                return jpeg?.ToArray();
            }
            finally { resized?.Dispose(); }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Decode image to raw BGRA pixels for direct WriteableBitmap fill.
    /// Uses SKCanvas.DrawBitmap for RELIABLE color space conversion (not ScalePixels).
    /// Caller owns the returned byte array. Returns (pixels, width, height).
    /// </summary>
    public static (byte[]? Pixels, int Width, int Height) DecodeRawPixels(string filePath, int maxWidth)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            using var codec = SKCodec.Create(stream);
            if (codec == null) return (null, 0, 0);

            int origW = codec.Info.Width;
            int origH = codec.Info.Height;

            int targetW = Math.Min(origW, maxWidth);
            int targetH = Math.Max(1, (int)(origH * ((float)maxWidth / origW)));
            if (targetH > origH) { targetH = origH; targetW = origW; }

            float desiredScale = (float)targetW / origW;
            bool useDirectDecode = false;
            int decodeW, decodeH;

            if (desiredScale >= 1f) { decodeW = origW; decodeH = origH; }
            else
            {
                float js;
                if (desiredScale <= 0.125f) js = 0.125f;
                else if (desiredScale <= 0.25f) js = 0.25f;
                else if (desiredScale <= 0.5f) js = 0.5f;
                else js = 1f;

                if (js >= 1f)
                {
                    if (origW > targetW * 2 || origH > targetH * 2)
                    { useDirectDecode = true; decodeW = targetW; decodeH = targetH; }
                    else { decodeW = origW; decodeH = origH; }
                }
                else
                {
                    var ds = codec.GetScaledDimensions(js);
                    decodeW = ds.Width; decodeH = ds.Height;
                    if (decodeW == 0 || decodeH == 0)
                    { useDirectDecode = true; decodeW = targetW; decodeH = targetH; }
                }
            }

            var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);

            for (int attempt = 0; attempt < 2; attempt++)
            {
                SKBitmap? decoded = null;
                try
                {
                    // 1. Decode at native format, then resize to target
                    SKColorType ct;
                    SKAlphaType at;

                    if (useDirectDecode)
                    {
                        using var s2 = File.OpenRead(filePath);
                        using var c2 = SKCodec.Create(s2);
                        if (c2 == null) return (null, 0, 0);
                        var ci = c2.Info;
                        ct = ci.ColorType != SKColorType.Unknown ? ci.ColorType : SKColorType.Rgba8888;
                        at = ci.AlphaType != SKAlphaType.Unknown ? ci.AlphaType : SKAlphaType.Premul;
                        var info = new SKImageInfo(targetW, targetH, ct, at);
                        decoded = new SKBitmap(info);
                        if (c2.GetPixels(info, decoded.GetPixels()) != SKCodecResult.Success)
                        { decoded.Dispose(); return (null, 0, 0); }
                    }
                    else
                    {
                        var ci = codec.Info;
                        ct = ci.ColorType != SKColorType.Unknown ? ci.ColorType : SKColorType.Rgba8888;
                        at = ci.AlphaType != SKAlphaType.Unknown ? ci.AlphaType : SKAlphaType.Premul;
                        var di = new SKImageInfo(decodeW, decodeH, ct, at);
                        decoded = new SKBitmap(di);
                        if (codec.GetPixels(di, decoded.GetPixels()) != SKCodecResult.Success)
                        { decoded.Dispose(); return (null, 0, 0); }

                        if (decodeW != targetW || decodeH != targetH)
                        {
                            // Resize into target-size bitmap with SAME native format
                            var ri = new SKImageInfo(targetW, targetH, ct, at);
                            var r = new SKBitmap(ri);
                            if (decoded.ScalePixels(r, sampling)) { decoded.Dispose(); decoded = r; }
                            else { r.Dispose(); decoded.Dispose(); return (null, 0, 0); }
                        }
                    }

                    // 2. Convert to BGRA — try ReadPixels first (correct for all formats incl. CMYK),
                    //    fall back to SKCanvas.DrawBitmap if ReadPixels fails.
                    var bgraInfo = new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul);
                    using var bgra = new SKBitmap(bgraInfo);
                    using (var srcImage = SKImage.FromBitmap(decoded))
                    {
                        if (!srcImage.ReadPixels(bgraInfo, bgra.GetPixels(), bgra.RowBytes, 0, 0))
                        {
                            // Fallback: canvas draw
                            using var canvas = new SKCanvas(bgra);
                            canvas.DrawBitmap(decoded, 0, 0);
                            canvas.Flush();
                        }
                    }
                    decoded.Dispose();

                    // 3. Extract pixels row-by-row (RowBytes may have alignment padding)
                    int pixelStride = targetW * 4;
                    byte[] pixels = new byte[targetH * pixelStride];
                    IntPtr src = bgra.GetPixels();
                    int srcRowBytes = bgra.RowBytes;
                    for (int y = 0; y < targetH; y++)
                    {
                        Marshal.Copy(IntPtr.Add(src, y * srcRowBytes), pixels, y * pixelStride, pixelStride);
                    }
                    return (pixels, targetW, targetH);
                }
                catch
                {
                    decoded?.Dispose();
                    if (attempt == 0 && !useDirectDecode) { useDirectDecode = true; continue; }
                    return (null, 0, 0);
                }
            }
            return (null, 0, 0);
        }
        catch
        {
            return (null, 0, 0);
        }
    }

    /// <summary>
    /// Get raw image dimensions from file header only (no pixel decode).
    /// </summary>
    public static (int Width, int Height) GetDimensions(string filePath)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            using var codec = SKCodec.Create(stream);
            if (codec == null) return (1, 1);
            return (codec.Info.Width, codec.Info.Height);
        }
        catch
        {
            return (1, 1);
        }
    }

    /// <summary>Reads actual header dimensions; unreadable inputs remain unknown, not a synthetic square.</summary>
    public static (int Width, int Height) GetDimensionsOrUnknown(string filePath)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            using var codec = SKCodec.Create(stream);
            return codec == null ? (0, 0) : (codec.Info.Width, codec.Info.Height);
        }
        catch { return (0, 0); }
    }

    /// <summary>Get image dimensions from byte array (no disk I/O)</summary>
    public static (int Width, int Height) GetDimensions(byte[] data)
    {
        try
        {
            using var stream = new MemoryStream(data);
            using var codec = SKCodec.Create(stream);
            if (codec == null) return (1, 1);
            return (codec.Info.Width, codec.Info.Height);
        }
        catch
        {
            return (1, 1);
        }
    }

    /// <summary>
    /// Decode file at low resolution (max side <= maxSize), encode to JPEG.
    /// Returns small byte[] suitable for hash computation ?? avoids loading full image into memory.
    /// </summary>
    public static byte[]? DecodeForHashInput(string filePath, int maxSize = 256)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            using var codec = SKCodec.Create(stream);
            if (codec == null) return null;

            int origW = codec.Info.Width;
            int origH = codec.Info.Height;

            int targetW = maxSize;
            int targetH = Math.Max(1, (int)(origH * ((float)maxSize / origW)));
            if (targetH > maxSize)
            {
                targetH = maxSize;
                targetW = Math.Max(1, (int)(origW * ((float)maxSize / origH)));
            }

            float desiredScale = (float)targetW / origW;
            bool useDirectDecode = false;
            int decodeW, decodeH;

            if (desiredScale >= 1f)
            {
                decodeW = origW;
                decodeH = origH;
            }
            else
            {
                float jpegScale;
                if (desiredScale <= 0.125f) jpegScale = 0.125f;
                else if (desiredScale <= 0.25f) jpegScale = 0.25f;
                else if (desiredScale <= 0.5f) jpegScale = 0.5f;
                else jpegScale = 1f;

                if (jpegScale >= 1f)
                {
                    if (origW > targetW * 2 || origH > targetH * 2)
                    {
                        useDirectDecode = true;
                        decodeW = targetW;
                        decodeH = targetH;
                    }
                    else
                    {
                        decodeW = origW;
                        decodeH = origH;
                    }
                }
                else
                {
                    var ds = codec.GetScaledDimensions(jpegScale);
                    decodeW = ds.Width;
                    decodeH = ds.Height;

                    if (decodeW == 0 || decodeH == 0)
                    {
                        useDirectDecode = true;
                        decodeW = targetW;
                        decodeH = targetH;
                    }
                }
            }

            SKBitmap? final = null;
            try
            {
                if (useDirectDecode)
                {
                    using var stream2 = File.OpenRead(filePath);
                    using var codec2 = SKCodec.Create(stream2);
                    if (codec2 == null) return null;

                    var cInfo = codec2.Info;
                    var ct = cInfo.ColorType != SKColorType.Unknown ? cInfo.ColorType : SKColorType.Rgba8888;
                    var at = cInfo.AlphaType != SKAlphaType.Unknown ? cInfo.AlphaType : SKAlphaType.Premul;
                    var info = new SKImageInfo(targetW, targetH, ct, at);

                    final = new SKBitmap(info);
                    if (codec2.GetPixels(info, final.GetPixels()) != SKCodecResult.Success)
                        return null;
                }
                else
                {
                    var ci = codec.Info;
                    var outColorType = ci.ColorType != SKColorType.Unknown ? ci.ColorType : SKColorType.Rgba8888;
                    var outAlphaType = ci.AlphaType != SKAlphaType.Unknown ? ci.AlphaType : SKAlphaType.Premul;
                    var decodeInfo = new SKImageInfo(decodeW, decodeH, outColorType, outAlphaType);

                    final = new SKBitmap(decodeInfo);
                    if (codec.GetPixels(decodeInfo, final.GetPixels()) != SKCodecResult.Success)
                        return null;

                    if (decodeW != targetW || decodeH != targetH)
                    {
                        var r = final.Resize(new SKSizeI(targetW, targetH),
                            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                        if (r == null) return null;
                        final.Dispose();
                        final = r;
                    }
                }

                using var skImage = SKImage.FromBitmap(final);
                using var jpeg = skImage.Encode(SKEncodedImageFormat.Jpeg, 85);
                return jpeg?.ToArray();
            }
            finally
            {
                final?.Dispose();
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Decode image to SkiaSharp bitmap at reduced size for analysis.
    /// Uses SKCodec-based decoding to avoid full-resolution bitmap allocation.
    /// </summary>
    public static SKBitmap? DecodeForAnalysis(string filePath, int maxSize)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            using var codec = SKCodec.Create(stream);
            if (codec == null) return null;

            int origW = codec.Info.Width;
            int origH = codec.Info.Height;

            int maxDim = Math.Max(origW, origH);
            float scale = Math.Min(1.0f, (float)maxSize / maxDim);
            int targetW = Math.Max(1, (int)(origW * scale));
            int targetH = Math.Max(1, (int)(origH * scale));

            // Try native JPEG scale first
            float jpegScale;
            if (scale >= 1f) jpegScale = 1f;
            else if (scale >= 0.5f) jpegScale = 0.5f;
            else if (scale >= 0.25f) jpegScale = 0.25f;
            else jpegScale = 0.125f;

            var scaledDims = codec.GetScaledDimensions(jpegScale);
            int decodeW = scaledDims.Width;
            int decodeH = scaledDims.Height;

            if (decodeW == 0 || decodeH == 0)
            {
                // No native scaling (PNG, TIFF, etc.): decode directly at target size
                using var stream2 = File.OpenRead(filePath);
                using var codec2 = SKCodec.Create(stream2);
                if (codec2 == null) return null;

                var cInfo = codec2.Info;
                var ct = cInfo.ColorType != SKColorType.Unknown ? cInfo.ColorType : SKColorType.Rgba8888;
                var at = cInfo.AlphaType != SKAlphaType.Unknown ? cInfo.AlphaType : SKAlphaType.Premul;
                var info = new SKImageInfo(targetW, targetH, ct, at);
                var bitmap = new SKBitmap(info);
                if (codec2.GetPixels(info, bitmap.GetPixels()) != SKCodecResult.Success)
                {
                    bitmap.Dispose();
                    return null;
                }
                return bitmap;
            }

            // Decode at native scale, then resize to exact target
            var ci = codec.Info;
            var outCT = ci.ColorType != SKColorType.Unknown ? ci.ColorType : SKColorType.Rgba8888;
            var outAT = ci.AlphaType != SKAlphaType.Unknown ? ci.AlphaType : SKAlphaType.Premul;
            var decodeInfo = new SKImageInfo(decodeW, decodeH, outCT, outAT);
            var decoded = new SKBitmap(decodeInfo);
            if (codec.GetPixels(decodeInfo, decoded.GetPixels()) != SKCodecResult.Success)
            {
                decoded.Dispose();
                return null;
            }

            if (decodeW == targetW && decodeH == targetH)
                return decoded;

            var resized = decoded.Resize(new SKSizeI(targetW, targetH),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            decoded.Dispose();
            return resized;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Load grayscale bytes from image file, scaled to maxSize.
    /// </summary>
    public static (byte[]? Pixels, int Width, int Height) LoadGrayBytes(string filePath, int maxSize)
    {
        try
        {
            using var bmp = DecodeForAnalysis(filePath, maxSize);
            if (bmp == null) return (null, 0, 0);

            int w = bmp.Width;
            int h = bmp.Height;
            byte[] pixels = new byte[w * h];

            unsafe
            {
                byte* ptr = (byte*)bmp.GetPixels().ToPointer();
                int stride = bmp.RowBytes;
                int bpp = bmp.BytesPerPixel;

                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        int offset = y * stride + x * bpp;
                        byte gray = (byte)(0.299 * ptr[offset] + 0.587 * ptr[offset + 1] + 0.114 * ptr[offset + 2]);
                        pixels[y * w + x] = gray;
                    }
                }
            }

            return (pixels, w, h);
        }
        catch
        {
            return (null, 0, 0);
        }
    }

    /// <summary>
    /// Decode only the first frame of a GIF. Fast path for showing initial preview
    /// before background decoding of remaining frames.
    /// </summary>
    public static GifFrame? DecodeFirstGifFrame(string filePath, int maxSize)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            using var codec = SKCodec.Create(stream);
            if (codec == null) return null;
            if (codec.FrameCount < 1) return null;

            int origW = codec.Info.Width;
            int origH = codec.Info.Height;
            int maxDim = Math.Max(origW, origH);
            float scale = maxDim > maxSize ? (float)maxSize / maxDim : 1f;
            int targetW = Math.Max(1, (int)(origW * scale));
            int targetH = Math.Max(1, (int)(origH * scale));

            var ci = codec.Info;
            var colorType = ci.ColorType != SKColorType.Unknown ? ci.ColorType : SKColorType.Rgba8888;
            var alphaType = ci.AlphaType != SKAlphaType.Unknown ? ci.AlphaType : SKAlphaType.Premul;
            var fullInfo = new SKImageInfo(origW, origH, colorType, alphaType);

            using var frameBitmap = new SKBitmap(fullInfo);
            if (codec.GetPixels(fullInfo, frameBitmap.GetPixels(), new SKCodecOptions(0))
                != SKCodecResult.Success)
                return null;

            int durationMs = codec.FrameInfo[0].Duration;
            if (durationMs <= 0) durationMs = 100;
            if (durationMs > 5000) durationMs = 5000;

            SKBitmap? resized = null;
            try
            {
                resized = scale >= 1f
                    ? frameBitmap.Copy()
                    : frameBitmap.Resize(new SKSizeI(targetW, targetH),
                        new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                if (resized == null) return null;

                using var skImage = SKImage.FromBitmap(resized);
                using var jpeg = skImage.Encode(SKEncodedImageFormat.Jpeg, 80);
                var jpegData = jpeg?.ToArray();
                return jpegData != null ? new GifFrame(jpegData, durationMs) : null;
            }
            finally
            {
                resized?.Dispose();
            }
        }
        catch
        {
            return null;
        }
    }

    public static List<GifFrame>? DecodeGifFrames(string filePath, int maxSize)
    {
        try
        {
            var fileBytes = File.ReadAllBytes(filePath);

            using var stream = new MemoryStream(fileBytes);
            using var codec = SKCodec.Create(stream);
            if (codec == null) return null;

            int frameCount = codec.FrameCount;
            if (frameCount <= 1) return null;

            int origW = codec.Info.Width;
            int origH = codec.Info.Height;
            int maxDim = Math.Max(origW, origH);
            float scale = maxDim > maxSize ? (float)maxSize / maxDim : 1f;
            int targetW = Math.Max(1, (int)(origW * scale));
            int targetH = Math.Max(1, (int)(origH * scale));

            var frames = new List<GifFrame>(frameCount);

            var ci = codec.Info;
            var colorType = ci.ColorType != SKColorType.Unknown ? ci.ColorType : SKColorType.Rgba8888;
            var alphaType = ci.AlphaType != SKAlphaType.Unknown ? ci.AlphaType : SKAlphaType.Premul;
            var fullInfo = new SKImageInfo(origW, origH, colorType, alphaType);

            for (int i = 0; i < frameCount; i++)
            {
                var frameInfo = codec.FrameInfo[i];
                int durationMs = frameInfo.Duration;
                if (durationMs <= 0) durationMs = 100;
                if (durationMs > 5000) durationMs = 5000;

                using var frameStream = new MemoryStream(fileBytes);
                using var frameCodec = SKCodec.Create(frameStream);
                if (frameCodec == null) return null;

                using var frameBitmap = new SKBitmap(fullInfo);
                if (frameCodec.GetPixels(fullInfo, frameBitmap.GetPixels(), new SKCodecOptions(i))
                        != SKCodecResult.Success)
                    continue;

                SKBitmap? resized = null;
                try
                {
                    if (scale >= 1f)
                        resized = frameBitmap.Copy();
                    else
                        resized = frameBitmap.Resize(new SKSizeI(targetW, targetH),
                            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                    if (resized == null) continue;

                    using var skImage = SKImage.FromBitmap(resized);
                    using var jpeg = skImage.Encode(SKEncodedImageFormat.Jpeg, 80);
                    var jpegData = jpeg?.ToArray();
                    if (jpegData != null)
                        frames.Add(new GifFrame(jpegData, durationMs));
                }
                finally
                {
                    resized?.Dispose();
                }
            }

            return frames.Count > 0 ? frames : null;
        }
        catch
        {
            return null;
        }
    }
}
