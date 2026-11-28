using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using SkiaSharp;

namespace ImageManager.Infrastructure.Services.Inference;

internal static class OnnxWorkerCommands
{
    public const string Ping = "ping";
    public const string Shutdown = "shutdown";

    public const string WdLoad = "wd_load";
    public const string WdPredictPath = "wd_predict_path";
    public const string WdPredictRgba = "wd_predict_rgba";
    public const string WdRatingPath = "wd_rating_path";
    public const string WdRatingRgba = "wd_rating_rgba";
    public const string WdRelease = "wd_release";

    public const string PixaiLoad = "pixai_load";
    public const string PixaiPredictPath = "pixai_predict_path";
    public const string PixaiPredictRgba = "pixai_predict_rgba";
    public const string PixaiEmbeddingPath = "pixai_embedding_path";
    public const string PixaiEmbeddingsBatch = "pixai_embeddings_batch";
    public const string PixaiPredictWithEmbeddingRgba = "pixai_predict_with_embedding_rgba";
    public const string PixaiEncodeRegionRgba = "pixai_encode_region_rgba";
    public const string PixaiRelease = "pixai_release";

    public const string KaloscopeConfigureMem = "kaloscope_configure_mem";
    public const string KaloscopeLoad = "kaloscope_load";
    public const string KaloscopeInferBatch = "kaloscope_infer_batch";
    public const string KaloscopeRelease = "kaloscope_release";

    public const string SscdValidate = "sscd_validate";
    public const string SscdEncodeRgba = "sscd_encode_rgba";
    public const string SscdRelease = "sscd_release";
}

internal sealed class OnnxWorkerRequest
{
    public long Id { get; set; }
    public string Cmd { get; set; } = string.Empty;
    public string? ModelDir { get; set; }
    public string? ModelsRoot { get; set; }
    public string? AppBaseDir { get; set; }
    public string? ImagePath { get; set; }
    public List<string>? ImagePaths { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool UseAllCategories { get; set; }
    public int GpuMemLimitMb { get; set; }
}

internal sealed class OnnxWorkerTagDto
{
    public string Name { get; set; } = string.Empty;
    public double Confidence { get; set; }
}

internal sealed class OnnxWorkerKaloscopeItemDto
{
    public bool Valid { get; set; }
    public int Top1ClassId { get; set; }
    public float Top1Probability { get; set; }
    public string? Top1ArtistName { get; set; }
    public int EmbeddingOffsetFloats { get; set; }
}

internal sealed class OnnxWorkerResponse
{
    public long Id { get; set; }
    public bool Ok { get; set; }
    public string? ErrorType { get; set; }
    public string? Error { get; set; }
    public int Rating { get; set; }
    public List<OnnxWorkerTagDto>? Tags { get; set; }
    public bool HasEmbedding { get; set; }
    public int EmbeddingDim { get; set; }
    public int BatchCount { get; set; }
    public List<OnnxWorkerKaloscopeItemDto>? KaloscopeItems { get; set; }
    public string? StatusMessage { get; set; }
}

/// <summary>
/// Binary frame codec for the out-of-process ONNX inference worker.
/// Wire layout: [int32 headerLen][UTF-8 JSON header][int32 payloadLen][raw binary payload].
/// </summary>
internal static class OnnxWorkerProtocol
{
    public const int MaxHeaderBytes = 16 * 1024 * 1024;
    public const int MaxPayloadBytes = 64 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static async Task WriteFrameAsync<THeader>(
        Stream stream,
        THeader header,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct)
    {
        var headerBytes = JsonSerializer.SerializeToUtf8Bytes(header, JsonOptions);
        if (headerBytes.Length == 0 || headerBytes.Length > MaxHeaderBytes)
            throw new InvalidDataException($"ONNX worker header size out of range: {headerBytes.Length}");
        if (payload.Length > MaxPayloadBytes)
            throw new InvalidDataException($"ONNX worker payload size out of range: {payload.Length}");

        var lenBuf = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, headerBytes.Length);
        await stream.WriteAsync(lenBuf, ct).ConfigureAwait(false);
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);

        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, payload.Length);
        await stream.WriteAsync(lenBuf, ct).ConfigureAwait(false);
        if (!payload.IsEmpty)
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<(THeader Header, byte[] Payload)?> ReadFrameAsync<THeader>(
        Stream stream,
        CancellationToken ct)
    {
        var lenBuf = new byte[4];
        int firstRead = await ReadExactOrEofAsync(stream, lenBuf, ct).ConfigureAwait(false);
        if (firstRead == 0)
            return null;
        if (firstRead < 4)
            throw new EndOfStreamException("Unexpected EOF while reading ONNX worker frame header length.");

        int headerLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (headerLen <= 0 || headerLen > MaxHeaderBytes)
            throw new InvalidDataException($"Invalid ONNX worker frame header length: {headerLen}");

        var headerBytes = new byte[headerLen];
        await ReadExactAsync(stream, headerBytes, ct).ConfigureAwait(false);

        var header = JsonSerializer.Deserialize<THeader>(headerBytes, JsonOptions)
            ?? throw new InvalidDataException("Failed to deserialize ONNX worker frame header.");

        await ReadExactAsync(stream, lenBuf, ct).ConfigureAwait(false);
        int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (payloadLen < 0 || payloadLen > MaxPayloadBytes)
            throw new InvalidDataException($"Invalid ONNX worker frame payload length: {payloadLen}");

        var payload = payloadLen == 0 ? Array.Empty<byte>() : new byte[payloadLen];
        if (payloadLen > 0)
            await ReadExactAsync(stream, payload, ct).ConfigureAwait(false);

        return (header, payload);
    }

    public static (byte[] Pixels, int Width, int Height) PackBitmapRgba(SKBitmap source)
    {
        ArgumentNullException.ThrowIfNull(source);
        int width = source.Width;
        int height = source.Height;
        if (width <= 0 || height <= 0)
            throw new InvalidDataException($"Invalid bitmap dimensions: {width}x{height}");

        int rowBytes = checked(width * 4);
        int totalBytes = checked(rowBytes * height);
        var pixels = new byte[totalBytes];

        if (source.ColorType == SKColorType.Rgba8888 && source.AlphaType == SKAlphaType.Premul)
        {
            IntPtr srcPtr = source.GetPixels();
            int srcStride = source.RowBytes;
            for (int y = 0; y < height; y++)
                Marshal.Copy(IntPtr.Add(srcPtr, y * srcStride), pixels, y * rowBytes, rowBytes);
            return (pixels, width, height);
        }

        var targetInfo = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var converted = new SKBitmap(targetInfo);
        using (var img = SKImage.FromBitmap(source))
        {
            if (!img.ReadPixels(targetInfo, converted.GetPixels(), converted.RowBytes, 0, 0))
            {
                using var canvas = new SKCanvas(converted);
                canvas.Clear(SKColors.Transparent);
                canvas.DrawBitmap(source, 0, 0);
                canvas.Flush();
            }
        }

        IntPtr convPtr = converted.GetPixels();
        int convStride = converted.RowBytes;
        for (int y = 0; y < height; y++)
            Marshal.Copy(IntPtr.Add(convPtr, y * convStride), pixels, y * rowBytes, rowBytes);
        return (pixels, width, height);
    }

    public static SKBitmap UnpackBitmapRgba(byte[] pixels, int width, int height)
    {
        if (width <= 0 || height <= 0)
            throw new InvalidDataException($"Invalid RGBA dimensions: {width}x{height}");
        int rowBytes = checked(width * 4);
        int expectedBytes = checked(rowBytes * height);
        if (pixels.Length < expectedBytes)
            throw new InvalidDataException($"RGBA payload too short: expected {expectedBytes}, got {pixels.Length}");

        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap(info);
        IntPtr dstPtr = bitmap.GetPixels();
        int dstStride = bitmap.RowBytes;
        for (int y = 0; y < height; y++)
            Marshal.Copy(pixels, y * rowBytes, IntPtr.Add(dstPtr, y * dstStride), rowBytes);
        return bitmap;
    }

    public static byte[] PackFloats(ReadOnlySpan<float> values)
    {
        if (values.IsEmpty)
            return Array.Empty<byte>();
        var bytes = new byte[checked(values.Length * sizeof(float))];
        MemoryMarshal.AsBytes(values).CopyTo(bytes);
        return bytes;
    }

    public static float[] UnpackFloats(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return Array.Empty<float>();
        if (bytes.Length % sizeof(float) != 0)
            throw new InvalidDataException($"Float payload byte length {bytes.Length} is not a multiple of 4.");
        var values = new float[bytes.Length / sizeof(float)];
        bytes.CopyTo(MemoryMarshal.AsBytes(values.AsSpan()));
        return values;
    }

    public static Exception RecreateRemoteException(OnnxWorkerResponse response)
    {
        var message = string.IsNullOrWhiteSpace(response.Error)
            ? "ONNX worker request failed."
            : response.Error;

        return response.ErrorType switch
        {
            nameof(FileNotFoundException) => new FileNotFoundException(message),
            nameof(InvalidDataException) => new InvalidDataException(message),
            nameof(ArgumentException) => new ArgumentException(message),
            nameof(OperationCanceledException) => new OperationCanceledException(message),
            _ => new InvalidOperationException(message)
        };
    }

    private static async Task<int> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct)
                .ConfigureAwait(false);
            if (read == 0)
                return totalRead;
            totalRead += read;
        }
        return totalRead;
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int read = await ReadExactOrEofAsync(stream, buffer, ct).ConfigureAwait(false);
        if (read < buffer.Length)
            throw new EndOfStreamException($"Unexpected EOF while reading ONNX worker frame ({read}/{buffer.Length} bytes).");
    }
}
