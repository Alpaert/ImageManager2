using System.IO.Pipes;
using ImageManager.Infrastructure.Imaging;
using ImageManager.Infrastructure.Services.Inference;
using SkiaSharp;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class OnnxWorkerAndThumbnailMemoryTests : IDisposable
{
    private readonly string _testRoot;

    public OnnxWorkerAndThumbnailMemoryTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), "IM2-MemOptTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testRoot))
                Directory.Delete(_testRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void ThumbnailGenerator_ComputeTargetSize_PreservesNormalClarityAndCapsExtremeStrips()
    {
        // Normal portrait at 768px bucket stays untouched (768*1152 = 884,736 <= 1,500,000).
        var normal = ThumbnailGenerator.ComputeTargetSize(2000, 3000, 768);
        Assert.Equal((768, 1152), normal);

        // Small image is never upscaled beyond its native width.
        var small = ThumbnailGenerator.ComputeTargetSize(300, 400, 512);
        Assert.Equal((300, 400), small);

        // Extreme tall strip (1:15 ratio) is bounded by MaxThumbnailPixels while preserving aspect ratio.
        var strip = ThumbnailGenerator.ComputeTargetSize(1000, 15000, 768);
        Assert.True((long)strip.Width * strip.Height <= ThumbnailGenerator.MaxThumbnailPixels + strip.Width + strip.Height);
        Assert.True(strip.Width < 768);
        double ratio = (double)strip.Height / strip.Width;
        Assert.InRange(ratio, 14.5, 15.5);
    }

    [Fact]
    public void ThumbnailGenerator_Generate_ExtremeStripPng_RespectsPixelAreaBudget()
    {
        var path = Path.Combine(_testRoot, "strip.png");
        using (var bmp = new SKBitmap(600, 9000))
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.DarkSlateBlue);
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(path, data.ToArray());
        }

        var thumb = ThumbnailGenerator.Generate(path, decodeWidth: 768);
        Assert.NotNull(thumb);
        var (w, h) = ThumbnailGenerator.GetDimensions(thumb);
        Assert.True(w > 0 && h > 0);
        Assert.True((long)w * h <= ThumbnailGenerator.MaxThumbnailPixels + w + h);
    }

    [Fact]
    public async Task OnnxWorkerProtocol_RoundTripsFramesRgbaBitmapsAndFloatPayloads()
    {
        using var ms = new MemoryStream();
        using var srcBitmap = new SKBitmap(new SKImageInfo(16, 12, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(srcBitmap))
        {
            canvas.Clear(new SKColor(12, 180, 240, 255));
        }

        var (pixels, width, height) = OnnxWorkerProtocol.PackBitmapRgba(srcBitmap);
        Assert.Equal(16, width);
        Assert.Equal(12, height);
        Assert.Equal(16 * 12 * 4, pixels.Length);

        var request = new OnnxWorkerRequest
        {
            Id = 42,
            Cmd = OnnxWorkerCommands.SscdEncodeRgba,
            Width = width,
            Height = height
        };
        await OnnxWorkerProtocol.WriteFrameAsync(ms, request, pixels, CancellationToken.None);

        ms.Position = 0;
        var decoded = await OnnxWorkerProtocol.ReadFrameAsync<OnnxWorkerRequest>(ms, CancellationToken.None);
        Assert.NotNull(decoded);
        Assert.Equal(42, decoded.Value.Header.Id);
        Assert.Equal(OnnxWorkerCommands.SscdEncodeRgba, decoded.Value.Header.Cmd);

        using var unpacked = OnnxWorkerProtocol.UnpackBitmapRgba(decoded.Value.Payload, width, height);
        var pixel = unpacked.GetPixel(4, 4);
        Assert.Equal(12, pixel.Red);
        Assert.Equal(180, pixel.Green);
        Assert.Equal(240, pixel.Blue);

        var floats = new[] { 0.25f, -1.5f, 3.14159f, 0f };
        var floatBytes = OnnxWorkerProtocol.PackFloats(floats);
        Assert.Equal(floats, OnnxWorkerProtocol.UnpackFloats(floatBytes));

        Assert.IsType<FileNotFoundException>(OnnxWorkerProtocol.RecreateRemoteException(
            new OnnxWorkerResponse { ErrorType = nameof(FileNotFoundException), Error = "missing" }));
        Assert.IsType<InvalidDataException>(OnnxWorkerProtocol.RecreateRemoteException(
            new OnnxWorkerResponse { ErrorType = nameof(InvalidDataException), Error = "bad data" }));
    }

    [Fact]
    public async Task OnnxInferenceWorkerHost_NamedPipeLoop_HandlesPingErrorAndShutdown()
    {
        var pipeName = $"imgmgr-test-onnx-{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        var connectTask = server.WaitForConnectionAsync();
        await client.ConnectAsync(5000);
        await connectTask;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var hostTask = Task.Run(() => OnnxInferenceWorkerHost.RunSessionAsync(client, _testRoot, cts.Token), cts.Token);

        // 1. Ping succeeds
        await OnnxWorkerProtocol.WriteFrameAsync(
            server,
            new OnnxWorkerRequest { Id = 1, Cmd = OnnxWorkerCommands.Ping },
            default,
            cts.Token);
        var pingResp = await OnnxWorkerProtocol.ReadFrameAsync<OnnxWorkerResponse>(server, cts.Token);
        Assert.NotNull(pingResp);
        Assert.True(pingResp.Value.Header.Ok);
        Assert.Equal(1, pingResp.Value.Header.Id);

        // 2. Unknown command returns structured error without crashing the host loop
        await OnnxWorkerProtocol.WriteFrameAsync(
            server,
            new OnnxWorkerRequest { Id = 2, Cmd = "nonexistent_command" },
            default,
            cts.Token);
        var errResp = await OnnxWorkerProtocol.ReadFrameAsync<OnnxWorkerResponse>(server, cts.Token);
        Assert.NotNull(errResp);
        Assert.False(errResp.Value.Header.Ok);
        Assert.Equal(nameof(ArgumentException), errResp.Value.Header.ErrorType);

        // 3. Shutdown replies Ok and ends the host session loop cleanly
        await OnnxWorkerProtocol.WriteFrameAsync(
            server,
            new OnnxWorkerRequest { Id = 3, Cmd = OnnxWorkerCommands.Shutdown },
            default,
            cts.Token);
        var shutdownResp = await OnnxWorkerProtocol.ReadFrameAsync<OnnxWorkerResponse>(server, cts.Token);
        Assert.NotNull(shutdownResp);
        Assert.True(shutdownResp.Value.Header.Ok);

        await hostTask;
    }
}
