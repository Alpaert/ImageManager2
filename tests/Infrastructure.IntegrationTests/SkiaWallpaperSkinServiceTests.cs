using ImageManager.Core.Models;
using ImageManager.Infrastructure.Media;
using SkiaSharp;
using Xunit;

namespace Infrastructure.IntegrationTests;

public sealed class SkiaWallpaperSkinServiceTests : IDisposable
{
    private readonly string _testRoot;
    private readonly string _samplePngPath;
    private readonly SkiaWallpaperSkinService _service = new();

    public SkiaWallpaperSkinServiceTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), "IM2-WallpaperSkinTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testRoot);
        _samplePngPath = Path.Combine(_testRoot, "sample_wallpaper.png");
        CreateMultiColorSampleImage(_samplePngPath, 1600, 1200);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testRoot))
                Directory.Delete(_testRoot, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup race in CI
        }
    }

    [Fact]
    public async Task AnalyzeImageAsync_ExtractsDistinctColorsFromRealPng()
    {
        var analysis = await _service.AnalyzeImageAsync(_samplePngPath, WallpaperToneMode.Auto);

        Assert.InRange(analysis.ExtractedColors.Count, 2, 4);
        Assert.False(analysis.RecommendedLightTone);
        Assert.True(analysis.AverageLuminance is > 0.05 and < 0.62);
    }

    [Fact]
    public async Task LoadDisplayImageBytesAsync_PassthroughsOriginalBytesWithoutRecompressionWithinLimit()
    {
        var originalBytes = await File.ReadAllBytesAsync(_samplePngPath);
        var loaded = await _service.LoadDisplayImageBytesAsync(_samplePngPath, maxEdge: 4096);

        Assert.NotNull(loaded);
        Assert.Equal(originalBytes, loaded);
    }

    [Fact]
    public async Task LoadDisplayImageBytesAsync_ResizesOversizedImageProportionallyWhenExceedingMaxEdge()
    {
        var loaded = await _service.LoadDisplayImageBytesAsync(_samplePngPath, maxEdge: 480);

        Assert.NotNull(loaded);
        Assert.NotEmpty(loaded!);

        using var decoded = SKBitmap.Decode(loaded);
        Assert.NotNull(decoded);
        Assert.Equal(480, decoded!.Width);
        Assert.Equal(360, decoded.Height);
    }

    [Fact]
    public async Task BakeWallpaperAsync_ReturnsNullWhenBlurIsZeroAndPreservesAspectRatioWhenBlurred()
    {
        var cacheDir = Path.Combine(_testRoot, "cache");
        var cfgZeroBlur = new WallpaperSkinConfig(
            SourcePath: _samplePngPath,
            Zoom: 1.45,
            OffsetXPercent: 18.0,
            OffsetYPercent: -12.0,
            Visibility: 0.72,
            BlurRadius: 0.0,
            FollowAccent: true,
            AccentHex: "#E6A996",
            ToneMode: WallpaperToneMode.Dark);

        // 模糊度为 0 时直接返回 null，主窗口直接采用原图渲染不降画质
        var noBake = await _service.BakeWallpaperAsync(cfgZeroBlur, cacheDir);
        Assert.Null(noBake);

        // 预设旧版 PNG / JPG 缓存文件，验证烘焙为 WebP 后自动清理旧缓存
        Directory.CreateDirectory(cacheDir);
        var legacyPng = Path.Combine(cacheDir, SkiaWallpaperSkinService.LegacyBlurredPngCacheFileName);
        var legacyJpg = Path.Combine(cacheDir, "wallpaper_skin_baked.jpg");
        await File.WriteAllBytesAsync(legacyPng, [1, 2, 3]);
        await File.WriteAllBytesAsync(legacyJpg, [4, 5, 6]);

        // 启用模糊时保留原图完整 4:3 宽高比（不裁死 16:9），输出高质量 WebP
        var baked1 = await _service.BakeWallpaperAsync(cfgZeroBlur with { BlurRadius = 8.0 }, cacheDir, maxEdge: 800);
        Assert.NotNull(baked1);
        Assert.True(File.Exists(baked1));
        Assert.EndsWith(".webp", baked1, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(legacyPng));
        Assert.False(File.Exists(legacyJpg));

        using (var bmp = SKBitmap.Decode(baked1))
        {
            Assert.NotNull(bmp);
            Assert.Equal(800, bmp!.Width);
            Assert.Equal(600, bmp.Height);
        }

        // 第二次覆盖写入时验证原子替换且不遗留 .tmp 文件
        var baked2 = await _service.BakeWallpaperAsync(
            cfgZeroBlur with { BlurRadius = 14.0 },
            cacheDir,
            maxEdge: 800);
        Assert.Equal(baked1, baked2);
        Assert.Empty(Directory.GetFiles(cacheDir, "*.tmp"));
    }

    [Fact]
    public async Task BakeWallpaperAsync_HonorsCancellationToken()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _service.BakeWallpaperAsync(
                new WallpaperSkinConfig(_samplePngPath, BlurRadius: 6.0),
                Path.Combine(_testRoot, "cancelled"),
                ct: cts.Token));
    }

    private static void CreateMultiColorSampleImage(string path, int width, int height)
    {
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        using var canvas = new SKCanvas(bitmap);

        // 深蓝底色
        canvas.Clear(new SKColor(24, 30, 58));

        // 中心珊瑚粉插画色块
        using (var coralPaint = new SKPaint { Color = new SKColor(232, 148, 128), IsAntialias = true })
            canvas.DrawRoundRect(new SKRect(width * 0.28f, height * 0.22f, width * 0.72f, height * 0.74f), 40, 40, coralPaint);

        // 右上湖青装饰色块
        using (var tealPaint = new SKPaint { Color = new SKColor(58, 178, 198), IsAntialias = true })
            canvas.DrawCircle(width * 0.80f, height * 0.24f, 180, tealPaint);

        // 左下金橙光晕
        using (var amberPaint = new SKPaint { Color = new SKColor(238, 176, 72), IsAntialias = true })
            canvas.DrawCircle(width * 0.20f, height * 0.78f, 160, amberPaint);

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 90);
        using var fs = File.Create(path);
        data.SaveTo(fs);
    }
}
