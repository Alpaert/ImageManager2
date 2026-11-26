using ImageManager.Infrastructure.Search;
using ImageManager.Infrastructure.Services;
using ImageManager.Infrastructure.Video;
using SkiaSharp;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class ChineseClipAndVideoServiceTests : IDisposable
{
    private readonly string _testRoot;
    private readonly string _cacheDir;

    public ChineseClipAndVideoServiceTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), "IM2-MediaServiceTests-" + Guid.NewGuid().ToString("N"));
        _cacheDir = Path.Combine(_testRoot, "cache");
        Directory.CreateDirectory(_cacheDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testRoot))
                Directory.Delete(_testRoot, true);
        }
        catch { }
    }

    [Fact]
    public void Qwen3Vl_ValidateModelFiles_ThrowsFileNotFoundException_WhenMissing()
    {
        using var service = new Qwen3VlEmbeddingService(_cacheDir);

        Assert.Contains(Qwen3VlEmbeddingService.DefaultModelKey, service.ModelDirectory);
        Assert.Equal(768, service.EmbeddingDimension);

        var ex = Assert.Throws<FileNotFoundException>(() => service.ValidateModelFiles());
        Assert.Contains("Qwen3-VL", ex.Message);
    }

    [Fact]
    public async Task Qwen3Vl_GetTextEmbeddingAsync_NullOrWhitespace_ReturnsEmptyArray()
    {
        using var service = new Qwen3VlEmbeddingService(_cacheDir);

        var resultEmpty = await service.GetTextEmbeddingAsync(string.Empty);
        Assert.Empty(resultEmpty);

        var resultWhitespace = await service.GetTextEmbeddingAsync("   \t\r\n  ");
        Assert.Empty(resultWhitespace);
    }

    [Fact]
    public void Qwen3Vl_ReleaseModelAndDispose_CanBeCalledSafely()
    {
        using var service = new Qwen3VlEmbeddingService(_cacheDir);

        service.ReleaseModel();
    }

    [Fact]
    public void VideoMediaProcessor_CanHandle_RecognizesStandardVideoFormats()
    {
        var frameCache = new VideoOriginalFrameCacheService(_cacheDir);
        var processor = new VideoMediaProcessor(frameCache);

        Assert.True(processor.CanHandle(".mp4"));
        Assert.True(processor.CanHandle(".mkv"));
        Assert.True(processor.CanHandle(".avi"));
        Assert.True(processor.CanHandle(".mov"));
        Assert.True(processor.CanHandle(".wmv"));
        Assert.True(processor.CanHandle(".flv"));
        Assert.True(processor.CanHandle(".webm"));
        Assert.True(processor.CanHandle(".m4v"));

        Assert.False(processor.CanHandle(".png"));
        Assert.False(processor.CanHandle(".jpg"));
        Assert.False(processor.CanHandle(".mp3"));
        Assert.False(processor.CanHandle(".txt"));
    }

    [Fact]
    public async Task VideoMediaProcessor_MissingFile_ReturnsNullOrFallbackDimensions()
    {
        var frameCache = new VideoOriginalFrameCacheService(_cacheDir);
        var processor = new VideoMediaProcessor(frameCache);

        var missingVideo = Path.Combine(_testRoot, "nonexistent.mp4");

        // Missing dimensions remain unknown; never persist a fabricated landscape size.
        var dims = processor.GetDimensions(missingVideo);
        Assert.Equal(0, dims.Width);
        Assert.Equal(0, dims.Height);

        // Missing file thumbnail returns null
        var thumb = await processor.ExtractThumbnailAsync(missingVideo, 200, CancellationToken.None);
        Assert.Null(thumb);
    }

    [Fact]
    public void VideoMediaProcessor_UnversionedOriginalFrame_IsNotTrusted()
    {
        var frameCache = new VideoOriginalFrameCacheService(_cacheDir);
        var processor = new VideoMediaProcessor(frameCache);

        var fakeVideo = Path.Combine(_testRoot, "test_movie.mp4");
        File.WriteAllBytes(fakeVideo, [0x00, 0x00, 0x00, 0x20]); // dummy file

        // Create an original frame cached image (e.g. 640x360)
        var cachedFramePath = frameCache.GetOriginalFramePath(fakeVideo);
        Directory.CreateDirectory(Path.GetDirectoryName(cachedFramePath)!);

        using (var bitmap = new SKBitmap(640, 360))
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.DarkGreen);
            using var img = SKImage.FromBitmap(bitmap);
            using var data = img.Encode(SKEncodedImageFormat.Jpeg, 85);
            File.WriteAllBytes(cachedFramePath, data.ToArray());
        }

        // A JPEG alone has no source identity and cannot authorize reuse after same-path replacement.
        var dims = processor.GetDimensions(fakeVideo);
        Assert.Equal(0, dims.Width);
        Assert.Equal(0, dims.Height);
        Assert.False(frameCache.Exists(fakeVideo));
    }

    [Fact]
    public async Task VideoService_HandlesMissingFilesGracefully()
    {
        var videoService = new VideoService();
        var missingPath = Path.Combine(_testRoot, "missing.mp4");

        // Non-existent video returns (0, 0)
        var dims = videoService.GetVideoDimensions(missingPath);
        Assert.Equal(0, dims.Width);
        Assert.Equal(0, dims.Height);

        // Non-existent video thumbnail returns null
        var thumb = await videoService.ExtractThumbnailAsync(missingPath, 200);
        Assert.Null(thumb);
    }
}
