using System;
using System.Buffers;
using System.IO;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace ImageManager.Infrastructure.Services.Inference;

/// <summary>
/// Kaloscope 3.0 image preprocessor implementing Pillow-exact anti-aliased Bilinear
/// Resize(512) + CenterCrop(512) + ImageNet normalization with optional 2x JPEG native scaling.
/// </summary>
public static class KaloscopeImagePreprocessor
{
    public const int InputSize = 512;
    public const int DefaultMinJpegShortEdge = 1024;
    public const int TensorFloatLength = 3 * InputSize * InputSize;

    private static readonly float[] Mean = [0.485f, 0.456f, 0.406f];
    private static readonly float[] Std = [0.229f, 0.224f, 0.225f];
    private static readonly float[] JpegScaleCandidates = [0.125f, 0.25f, 0.5f];

    private readonly record struct ResampleFilter(int Start, float[] Weights);

    /// <summary>
    /// Decodes and preprocesses an image file directly into an NCHW <c>[3, 512, 512]</c> float buffer.
    /// Returns <see langword="false"/> if the file cannot be read or decoded.
    /// </summary>
    public static bool TryPreprocessToBuffer(
        string imagePath,
        Span<float> destinationNchw,
        int minJpegShortEdge = DefaultMinJpegShortEdge)
    {
        if (destinationNchw.Length < TensorFloatLength)
            throw new ArgumentException(
                $"Destination buffer must have at least {TensorFloatLength} elements (got {destinationNchw.Length}).",
                nameof(destinationNchw));

        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            return false;

        try
        {
            using var stream = new FileStream(
                imagePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            using var codec = SKCodec.Create(stream);
            if (codec == null)
            {
                using var fallbackStream = new FileStream(
                    imagePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var fallbackBmp = SKBitmap.Decode(fallbackStream);
                if (fallbackBmp == null || fallbackBmp.Width <= 0 || fallbackBmp.Height <= 0)
                    return false;

                return PreprocessOwnedBitmap(fallbackBmp, SKEncodedOrigin.Default, destinationNchw);
            }

            var origin = codec.EncodedOrigin;
            int origW = codec.Info.Width;
            int origH = codec.Info.Height;
            if (origW <= 0 || origH <= 0)
                return false;

            int minOrig = Math.Min(origW, origH);
            float jpegScale = 1.0f;
            if (minJpegShortEdge > 0 && minJpegShortEdge < int.MaxValue && minOrig >= minJpegShortEdge)
            {
                foreach (float cand in JpegScaleCandidates)
                {
                    var dim = codec.GetScaledDimensions(cand);
                    if (dim.Width > 0 && dim.Height > 0 && Math.Min(dim.Width, dim.Height) >= minJpegShortEdge)
                    {
                        jpegScale = cand;
                        break;
                    }
                }
            }

            var scaledDims = jpegScale < 1.0f
                ? codec.GetScaledDimensions(jpegScale)
                : new SKSizeI(origW, origH);
            if (scaledDims.Width <= 0 || scaledDims.Height <= 0)
                scaledDims = new SKSizeI(origW, origH);

            var decodeInfo = new SKImageInfo(
                scaledDims.Width,
                scaledDims.Height,
                SKColorType.Rgba8888,
                SKAlphaType.Unpremul);

            using var decoded = new SKBitmap(decodeInfo);
            var decodeResult = codec.GetPixels(decodeInfo, decoded.GetPixels());

            SKBitmap working = decoded;
            SKBitmap? fallbackOwned = null;

            if (decodeResult != SKCodecResult.Success && decodeResult != SKCodecResult.IncompleteInput)
            {
                using var stream2 = new FileStream(
                    imagePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                fallbackOwned = SKBitmap.Decode(stream2);
                if (fallbackOwned == null || fallbackOwned.Width <= 0 || fallbackOwned.Height <= 0)
                    return false;
                working = fallbackOwned;
            }

            try
            {
                return PreprocessOwnedBitmap(working, origin, destinationNchw);
            }
            finally
            {
                fallbackOwned?.Dispose();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>
    /// Decodes and preprocesses a single image file into a <c>[1, 3, 512, 512]</c> tensor.
    /// Returns <see langword="null"/> if decoding fails.
    /// </summary>
    public static DenseTensor<float>? PreprocessSingle(
        string imagePath,
        int minJpegShortEdge = DefaultMinJpegShortEdge)
    {
        var tensor = new DenseTensor<float>(new[] { 1, 3, InputSize, InputSize });
        return TryPreprocessToBuffer(imagePath, tensor.Buffer.Span, minJpegShortEdge)
            ? tensor
            : null;
    }

    /// <summary>
    /// Preprocesses an in-memory <see cref="SKBitmap"/> with an explicit EXIF orientation into
    /// an NCHW <c>[3, 512, 512]</c> float buffer without mutating the caller's bitmap.
    /// </summary>
    public static bool TryPreprocessBitmapToBuffer(
        SKBitmap bitmap,
        SKEncodedOrigin origin,
        Span<float> destinationNchw)
    {
        if (destinationNchw.Length < TensorFloatLength)
            throw new ArgumentException(
                $"Destination buffer must have at least {TensorFloatLength} elements (got {destinationNchw.Length}).",
                nameof(destinationNchw));

        if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
            return false;

        using var copy = bitmap.Copy();
        if (copy == null || copy.Width <= 0 || copy.Height <= 0)
            return false;

        return PreprocessOwnedBitmap(copy, origin, destinationNchw);
    }

    private static bool PreprocessOwnedBitmap(
        SKBitmap working,
        SKEncodedOrigin origin,
        Span<float> destinationNchw)
    {
        if (working.Width <= 0 || working.Height <= 0)
            return false;

        var rgbaOpaque = EnsureOpaqueRgba8888(working, out bool ownsRgba);
        try
        {
            SKBitmap oriented = (origin == SKEncodedOrigin.TopLeft || origin == SKEncodedOrigin.Default)
                ? rgbaOpaque
                : ApplyExifOrigin(rgbaOpaque, origin);
            bool ownsOriented = !ReferenceEquals(oriented, rgbaOpaque);

            try
            {
                return PilBilinearCropNormalize(oriented, destinationNchw);
            }
            finally
            {
                if (ownsOriented)
                    oriented.Dispose();
            }
        }
        finally
        {
            if (ownsRgba)
                rgbaOpaque.Dispose();
        }
    }

    private static unsafe SKBitmap EnsureOpaqueRgba8888(SKBitmap src, out bool ownsResult)
    {
        if (src.ColorType == SKColorType.Rgba8888)
        {
            if (src.AlphaType != SKAlphaType.Opaque)
                CompositeWhiteInPlaceRgba(src);

            ownsResult = false;
            return src;
        }

        if (src.ColorType == SKColorType.Bgra8888)
        {
            var dst = new SKBitmap(new SKImageInfo(src.Width, src.Height, SKColorType.Rgba8888, SKAlphaType.Opaque));
            ConvertBgraToOpaqueRgba(src, dst);
            ownsResult = true;
            return dst;
        }

        var unpremulInfo = new SKImageInfo(src.Width, src.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var converted = new SKBitmap(unpremulInfo);
        using var srcPixmap = src.PeekPixels();
        if (srcPixmap != null && srcPixmap.ReadPixels(unpremulInfo, converted.GetPixels(), converted.RowBytes, 0, 0))
        {
            if (src.AlphaType != SKAlphaType.Opaque)
                CompositeWhiteInPlaceRgba(converted);

            ownsResult = true;
            return converted;
        }

        converted.Dispose();
        var opaqueCanvasBmp = new SKBitmap(new SKImageInfo(src.Width, src.Height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(opaqueCanvasBmp))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(src, 0, 0);
        }

        ownsResult = true;
        return opaqueCanvasBmp;
    }

    private static unsafe void CompositeWhiteInPlaceRgba(SKBitmap bmp)
    {
        bool premul = bmp.AlphaType == SKAlphaType.Premul;
        byte* ptr = (byte*)bmp.GetPixels().ToPointer();
        int stride = bmp.RowBytes;
        int w = bmp.Width;
        int h = bmp.Height;

        for (int y = 0; y < h; y++)
        {
            byte* row = ptr + y * stride;
            for (int x = 0; x < w; x++)
            {
                int off = x * 4;
                byte a = row[off + 3];
                if (a < 255)
                {
                    if (a == 0)
                    {
                        row[off] = 255;
                        row[off + 1] = 255;
                        row[off + 2] = 255;
                    }
                    else
                    {
                        int r = row[off];
                        int g = row[off + 1];
                        int b = row[off + 2];
                        if (premul)
                        {
                            r = Math.Min(255, (r * 255 + (a >> 1)) / a);
                            g = Math.Min(255, (g * 255 + (a >> 1)) / a);
                            b = Math.Min(255, (b * 255 + (a >> 1)) / a);
                        }

                        int invA = 255 - a;
                        row[off] = (byte)((r * a + 255 * invA + 127) / 255);
                        row[off + 1] = (byte)((g * a + 255 * invA + 127) / 255);
                        row[off + 2] = (byte)((b * a + 255 * invA + 127) / 255);
                    }
                }

                row[off + 3] = 255;
            }
        }
    }

    private static unsafe void ConvertBgraToOpaqueRgba(SKBitmap src, SKBitmap dst)
    {
        bool hasAlpha = src.AlphaType != SKAlphaType.Opaque;
        bool premul = src.AlphaType == SKAlphaType.Premul;

        byte* srcPtr = (byte*)src.GetPixels().ToPointer();
        byte* dstPtr = (byte*)dst.GetPixels().ToPointer();
        int srcStride = src.RowBytes;
        int dstStride = dst.RowBytes;
        int w = src.Width;
        int h = src.Height;

        for (int y = 0; y < h; y++)
        {
            byte* srcRow = srcPtr + y * srcStride;
            byte* dstRow = dstPtr + y * dstStride;
            for (int x = 0; x < w; x++)
            {
                int off = x * 4;
                byte b = srcRow[off];
                byte g = srcRow[off + 1];
                byte r = srcRow[off + 2];
                byte a = srcRow[off + 3];

                if (hasAlpha && a < 255)
                {
                    if (a == 0)
                    {
                        r = 255;
                        g = 255;
                        b = 255;
                    }
                    else
                    {
                        int rr = r;
                        int gg = g;
                        int bb = b;
                        if (premul)
                        {
                            rr = Math.Min(255, (rr * 255 + (a >> 1)) / a);
                            gg = Math.Min(255, (gg * 255 + (a >> 1)) / a);
                            bb = Math.Min(255, (bb * 255 + (a >> 1)) / a);
                        }

                        int invA = 255 - a;
                        r = (byte)((rr * a + 255 * invA + 127) / 255);
                        g = (byte)((gg * a + 255 * invA + 127) / 255);
                        b = (byte)((bb * a + 255 * invA + 127) / 255);
                    }
                }

                dstRow[off] = r;
                dstRow[off + 1] = g;
                dstRow[off + 2] = b;
                dstRow[off + 3] = 255;
            }
        }
    }

    private static SKBitmap ApplyExifOrigin(SKBitmap src, SKEncodedOrigin origin)
    {
        bool swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        int dstW = swap ? src.Height : src.Width;
        int dstH = swap ? src.Width : src.Height;

        var dst = new SKBitmap(new SKImageInfo(dstW, dstH, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(dst);
        canvas.Clear(SKColors.White);

        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Translate(dstW, 0);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.Translate(dstW, dstH);
                canvas.RotateDegrees(180);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Translate(0, dstH);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.Scale(-1, 1);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(dstW, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(dstW, dstH);
                canvas.Scale(-1, 1);
                canvas.RotateDegrees(270);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, dstH);
                canvas.RotateDegrees(270);
                break;
        }

        canvas.DrawBitmap(src, 0, 0);
        return dst;
    }

    private static ResampleFilter[] BuildBilinearFilters(int inSize, int outSize, int cropStart, int count)
    {
        double scale = (double)inSize / outSize;
        double filterScale = Math.Max(1.0, scale);
        double support = filterScale;
        var filters = new ResampleFilter[count];

        for (int k = 0; k < count; k++)
        {
            int outIdx = cropStart + k;
            double center = (outIdx + 0.5) * scale;
            int xmin = Math.Max(0, (int)(center - support + 0.5));
            int xmax = Math.Min(inSize, (int)(center + support + 0.5));
            if (xmax <= xmin)
            {
                xmin = Math.Clamp((int)center, 0, inSize - 1);
                xmax = xmin + 1;
            }

            int len = xmax - xmin;
            var w = new float[len];
            double sum = 0.0;
            for (int j = 0; j < len; j++)
            {
                double t = ((xmin + j + 0.5) - center) / filterScale;
                double val = Math.Max(0.0, 1.0 - Math.Abs(t));
                w[j] = (float)val;
                sum += val;
            }

            if (sum > 0.0)
            {
                float inv = (float)(1.0 / sum);
                for (int j = 0; j < len; j++)
                    w[j] *= inv;
            }
            else
            {
                w[0] = 1f;
            }

            filters[k] = new ResampleFilter(xmin, w);
        }

        return filters;
    }

    private static unsafe bool PilBilinearCropNormalize(SKBitmap oriented, Span<float> destinationNchw)
    {
        int ow = oriented.Width;
        int oh = oriented.Height;
        if (ow <= 0 || oh <= 0)
            return false;

        int newW, newH;
        if (ow <= oh)
        {
            newW = InputSize;
            newH = Math.Max(InputSize, (int)((long)InputSize * oh / ow));
        }
        else
        {
            newH = InputSize;
            newW = Math.Max(InputSize, (int)((long)InputSize * ow / oh));
        }

        int cropLeft = (int)Math.Round((newW - InputSize) / 2.0);
        int cropTop = (int)Math.Round((newH - InputSize) / 2.0);

        var hFilters = BuildBilinearFilters(ow, newW, cropLeft, InputSize);
        var vFilters = BuildBilinearFilters(oh, newH, cropTop, InputSize);

        int minSrcY = vFilters[0].Start;
        int maxSrcY = 0;
        for (int y = 0; y < InputSize; y++)
        {
            int end = vFilters[y].Start + vFilters[y].Weights.Length;
            if (end > maxSrcY)
                maxSrcY = end;
        }

        int rowsNeeded = maxSrcY - minSrcY;
        if (rowsNeeded <= 0)
            return false;

        int horizLen = rowsNeeded * InputSize * 3;
        float[] horiz = ArrayPool<float>.Shared.Rent(horizLen);

        try
        {
            byte* ptr = (byte*)oriented.GetPixels().ToPointer();
            int stride = oriented.RowBytes;
            int bpp = oriented.BytesPerPixel;

            for (int sy = minSrcY; sy < maxSrcY; sy++)
            {
                byte* srcRow = ptr + sy * stride;
                int dstRowBase = (sy - minSrcY) * InputSize * 3;
                for (int x = 0; x < InputSize; x++)
                {
                    var hf = hFilters[x];
                    float accR = 0f, accG = 0f, accB = 0f;
                    int sx = hf.Start;
                    var w = hf.Weights;
                    for (int j = 0; j < w.Length; j++)
                    {
                        float weight = w[j];
                        int off = (sx + j) * bpp;
                        accR += weight * srcRow[off];
                        accG += weight * srcRow[off + 1];
                        accB += weight * srcRow[off + 2];
                    }

                    int dstIdx = dstRowBase + x * 3;
                    horiz[dstIdx] = accR;
                    horiz[dstIdx + 1] = accG;
                    horiz[dstIdx + 2] = accB;
                }
            }

            int planeStride = InputSize * InputSize;
            float invS0 = 1f / (255f * Std[0]);
            float invS1 = 1f / (255f * Std[1]);
            float invS2 = 1f / (255f * Std[2]);
            float offset0 = Mean[0] / Std[0];
            float offset1 = Mean[1] / Std[1];
            float offset2 = Mean[2] / Std[2];

            for (int y = 0; y < InputSize; y++)
            {
                var vf = vFilters[y];
                int syStart = vf.Start;
                var vw = vf.Weights;
                int yOutBase = y * InputSize;

                for (int x = 0; x < InputSize; x++)
                {
                    float accR = 0f, accG = 0f, accB = 0f;
                    int xOff = x * 3;
                    for (int j = 0; j < vw.Length; j++)
                    {
                        float weight = vw[j];
                        int hIdx = (syStart + j - minSrcY) * InputSize * 3 + xOff;
                        accR += weight * horiz[hIdx];
                        accG += weight * horiz[hIdx + 1];
                        accB += weight * horiz[hIdx + 2];
                    }

                    int outPix = yOutBase + x;
                    destinationNchw[outPix] = accR * invS0 - offset0;
                    destinationNchw[planeStride + outPix] = accG * invS1 - offset1;
                    destinationNchw[2 * planeStride + outPix] = accB * invS2 - offset2;
                }
            }

            return true;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(horiz);
        }
    }
}
