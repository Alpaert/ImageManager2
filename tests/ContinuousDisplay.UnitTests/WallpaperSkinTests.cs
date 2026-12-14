using Avalonia.Media;
using Avalonia.Media.Immutable;
using ImageManager.App.Models;
using ImageManager.App.Services;
using ImageManager.App.ViewModels;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using Xunit;

namespace ContinuousDisplay.UnitTests;

public sealed class WallpaperSkinTests
{
    [Fact]
    public void AnalyzePixels_ExtractsDistinctHuesAndDetectsDarkTone()
    {
        const int w = 48;
        const int h = 48;
        var rgba = new byte[w * h * 4];

        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var idx = (y * w + x) * 4;
                byte r, g, b;
                if (x is >= 14 and < 34 && y is >= 14 and < 34)
                {
                    // 中心暖珊瑚色块
                    r = 228; g = 146; b = 128;
                }
                else if (y < 16)
                {
                    // 顶部青蓝条纹
                    r = 40; g = 152; b = 178;
                }
                else
                {
                    // 深靛蓝背景
                    r = 28; g = 34; b = 68;
                }

                rgba[idx] = r;
                rgba[idx + 1] = g;
                rgba[idx + 2] = b;
                rgba[idx + 3] = 255;
            }
        }

        var result = DynamicThemePaletteGenerator.AnalyzePixels(rgba, w, h, isBgraOrder: false, WallpaperToneMode.Auto);

        Assert.False(result.RecommendedLightTone);
        Assert.InRange(result.ExtractedColors.Count, 2, 4);

        // 验证任意两个提取主色的色相间距 >= 28°
        var hues = result.ExtractedColors
            .Select(hex =>
            {
                Assert.True(DynamicThemePaletteGenerator.TryParseHex(hex, out var r, out var g, out var b));
                return DynamicThemePaletteGenerator.RgbToHsl(r, g, b).H;
            })
            .ToArray();

        for (var i = 0; i < hues.Length; i++)
        {
            for (var j = i + 1; j < hues.Length; j++)
            {
                var diff = Math.Abs(hues[i] - hues[j]);
                var sep = Math.Min(diff, 360.0 - diff);
                Assert.True(sep >= 27.5, $"Extracted hues too close: {hues[i]:F1}° vs {hues[j]:F1}°");
            }
        }
    }

    [Fact]
    public void AnalyzePixels_DetectsBrightSkyLightTone()
    {
        const int w = 32;
        const int h = 32;
        var rgba = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            rgba[i * 4] = 212;     // R
            rgba[i * 4 + 1] = 232; // G
            rgba[i * 4 + 2] = 248; // B
            rgba[i * 4 + 3] = 255;
        }

        var result = DynamicThemePaletteGenerator.AnalyzePixels(rgba, w, h, isBgraOrder: false, WallpaperToneMode.Auto);

        Assert.True(result.RecommendedLightTone);
        Assert.True(result.AverageLuminance >= 0.62);
        Assert.NotEmpty(result.ExtractedColors);
    }

    [Fact]
    public void AnalyzePixels_MonochromeBufferFallsBackGracefully()
    {
        const int w = 16;
        const int h = 16;
        var rgba = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            rgba[i * 4] = 90;
            rgba[i * 4 + 1] = 90;
            rgba[i * 4 + 2] = 90;
            rgba[i * 4 + 3] = 255;
        }

        var result = DynamicThemePaletteGenerator.AnalyzePixels(rgba, w, h, isBgraOrder: false);

        Assert.Single(result.ExtractedColors);
        Assert.True(DynamicThemePaletteGenerator.TryParseHex(result.PrimaryAccentHex, out _, out _, out _));
    }

    [Fact]
    public void BuildPalette_EnforcesReadableWcagContrastForBothLightAndDarkAccents()
    {
        var pastel = DynamicThemePaletteGenerator.BuildPalette(
            hasWallpaper: true,
            isDarkThemeFallback: true,
            toneMode: WallpaperToneMode.Dark,
            averageLuminance: 0.28,
            followAccent: true,
            accentHex: "#E6A996",
            visibility: 0.70);

        Assert.Equal("#FF1E181A", pastel.AccentForegroundHex);
        Assert.True(pastel.AccentContrastRatio >= 4.5, $"Expected >= 4.5 contrast, got {pastel.AccentContrastRatio:F2}");

        var deepIndigo = DynamicThemePaletteGenerator.BuildPalette(
            hasWallpaper: true,
            isDarkThemeFallback: false,
            toneMode: WallpaperToneMode.Light,
            averageLuminance: 0.78,
            followAccent: true,
            accentHex: "#2C4EA8",
            visibility: 0.65);

        Assert.Equal("#FFFFFFFF", deepIndigo.AccentForegroundHex);
        Assert.True(deepIndigo.AccentContrastRatio >= 4.5, $"Expected >= 4.5 contrast, got {deepIndigo.AccentContrastRatio:F2}");
    }

    [Fact]
    public void BuildPalette_WithoutWallpaperReturnsOpaqueStandardSurface()
    {
        var palette = DynamicThemePaletteGenerator.BuildPalette(
            hasWallpaper: false,
            isDarkThemeFallback: true,
            toneMode: WallpaperToneMode.Light,
            averageLuminance: 0.90,
            followAccent: true,
            accentHex: "#E05A5A",
            visibility: 0.80);

        Assert.False(palette.HasWallpaperSkin);
        Assert.False(palette.IsLightTone);
        Assert.Equal("#00000000", palette.ScrimBgHex);
    }

    [Fact]
    public void BuildPalette_LiquidGlassTokensFollowWallpaperAccentHueAndToneMode()
    {
        var warmLight = DynamicThemePaletteGenerator.BuildPalette(
            hasWallpaper: true,
            isDarkThemeFallback: false,
            toneMode: WallpaperToneMode.Light,
            averageLuminance: 0.78,
            followAccent: true,
            accentHex: "#C89B4B",
            visibility: 0.68);

        var coolLight = DynamicThemePaletteGenerator.BuildPalette(
            hasWallpaper: true,
            isDarkThemeFallback: false,
            toneMode: WallpaperToneMode.Light,
            averageLuminance: 0.78,
            followAccent: true,
            accentHex: "#3B82F6",
            visibility: 0.68);

        var warmDark = DynamicThemePaletteGenerator.BuildPalette(
            hasWallpaper: true,
            isDarkThemeFallback: true,
            toneMode: WallpaperToneMode.Dark,
            averageLuminance: 0.24,
            followAccent: true,
            accentHex: "#C89B4B",
            visibility: 0.68);

        Assert.True(DynamicThemePaletteGenerator.TryParseHex(warmLight.GlassSurfaceBgHex, out var wlr, out _, out var wlb));
        Assert.True(DynamicThemePaletteGenerator.TryParseHex(coolLight.GlassSurfaceBgHex, out var clr, out _, out var clb));
        Assert.True(DynamicThemePaletteGenerator.TryParseHex(warmDark.GlassSurfaceBgHex, out var wdr, out _, out var wdb));

        // 暖色壁纸玻璃偏暖（R > B），冷蓝壁纸玻璃偏冷（B > R）
        Assert.True(wlr > wlb, $"Expected warm light glass R>B, got {warmLight.GlassSurfaceBgHex}");
        Assert.True(clb > clr, $"Expected cool light glass B>R, got {coolLight.GlassSurfaceBgHex}");
        Assert.True(wdr > wdb, $"Expected warm dark glass R>B, got {warmDark.GlassSurfaceBgHex}");

        // 浅色透叠玻璃显著亮于深色透叠玻璃，且保持半透以透出后方真实色彩
        Assert.True(wlr > 200 && wdr < 80, $"Expected light/dark glass contrast, got {warmLight.GlassSurfaceBgHex} vs {warmDark.GlassSurfaceBgHex}");
        Assert.NotEqual(warmLight.GlassChipBgHex, coolLight.GlassChipBgHex);

        // 独立子窗口玻璃分层色同步跟随壁纸主色与明暗透叠基调
        Assert.True(DynamicThemePaletteGenerator.TryParseHex(warmLight.ChildWindowGlassTintHex, out var cwlr, out _, out var cwlb));
        Assert.True(DynamicThemePaletteGenerator.TryParseHex(coolLight.ChildWindowGlassTintHex, out var cclr, out _, out var cclb));
        Assert.True(DynamicThemePaletteGenerator.TryParseHex(warmDark.ChildWindowGlassTintHex, out var cwdr, out _, out var cwdb));
        Assert.True(cwlr > cwlb, $"Expected warm light child window glass R>B, got {warmLight.ChildWindowGlassTintHex}");
        Assert.True(cclb > cclr, $"Expected cool light child window glass B>R, got {coolLight.ChildWindowGlassTintHex}");
        Assert.True(cwdr > cwdb, $"Expected warm dark child window glass R>B, got {warmDark.ChildWindowGlassTintHex}");
        Assert.True(cwlr > 200 && cwdr < 80, $"Expected light/dark child window contrast, got {warmLight.ChildWindowGlassTintHex} vs {warmDark.ChildWindowGlassTintHex}");
        Assert.NotEqual(warmLight.ChildWindowSidebarGlassHex, warmLight.ChildWindowSurfaceGlassHex);
    }

    [Fact]
    public void WallpaperSkinConfig_FromSettingsClampsOutOfRangeValues()
    {
        var cfg = WallpaperSkinConfig.FromSettings(new AppSettings
        {
            WallpaperPath = "  C:\\wall.png  ",
            WallpaperZoom = 9.5,
            WallpaperOffsetX = -150,
            WallpaperOffsetY = 200,
            WallpaperOpacity = 2.0,
            WallpaperBlurRadius = 99,
            WallpaperToneMode = "UnknownMode",
            WallpaperFollowAccent = true,
            WallpaperAccentHex = " #E6A996 "
        });

        Assert.Equal(@"C:\wall.png", cfg.SourcePath);
        Assert.Equal(2.6, cfg.Zoom);
        Assert.Equal(-60.0, cfg.OffsetXPercent);
        Assert.Equal(60.0, cfg.OffsetYPercent);
        Assert.Equal(0.95, cfg.Visibility);
        Assert.Equal(24.0, cfg.BlurRadius);
        Assert.Equal(WallpaperToneMode.Auto, cfg.ToneMode);
        Assert.Equal("#E6A996", cfg.AccentHex);
        Assert.Null(cfg.AverageLuminance);
    }

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(0.42, 0.42)]
    [InlineData(1.0, 1.0)]
    [InlineData(double.NaN, null)]
    [InlineData(-0.1, null)]
    [InlineData(1.5, null)]
    [InlineData(double.PositiveInfinity, null)]
    public void WallpaperSkinConfig_FromSettingsValidatesAverageLuminance(double raw, double? expected)
    {
        var cfg = WallpaperSkinConfig.FromSettings(new AppSettings
        {
            WallpaperPath = @"C:\wall.png",
            WallpaperAverageLuminance = raw
        });

        Assert.Equal(expected, cfg.AverageLuminance);
    }

    [Fact]
    public async Task StartupWallpaperPreloader_FullyCachedWebpBlurSkipsAnalysisAndDeferredFinalize()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"im2-startup-wall-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var srcPath = Path.Combine(tempDir, "source.png");
            var webpPath = Path.Combine(tempDir, "wallpaper_skin_blurred.webp");
            var expectedBytes = new byte[] { 0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4 };
            await File.WriteAllBytesAsync(srcPath, [0x89, 0x50, 0x4E, 0x47]);
            await File.WriteAllBytesAsync(webpPath, expectedBytes);

            var fakeService = new FakeWallpaperSkinService();
            var settings = new AppSettings
            {
                ThemeVariant = "Dark",
                WallpaperPath = srcPath,
                WallpaperBakedPath = webpPath,
                WallpaperBlurRadius = 10,
                WallpaperFollowAccent = true,
                WallpaperAccentHex = "#E6A996",
                WallpaperToneMode = "Auto",
                WallpaperAverageLuminance = 0.28
            };

            using var result = await StartupWallpaperPreloader.StartPreloadAsync(
                settings,
                fakeService,
                decodeBitmap: (_, _) => null);

            Assert.NotNull(result);
            Assert.Equal(webpPath, result!.RenderImagePath);
            Assert.Equal(expectedBytes, result.DisplayBytes);
            Assert.False(result.NeedsDeferredFinalize);
            Assert.False(result.Palette.IsLightTone);
            Assert.Equal(0, fakeService.AnalyzeCallCount);
            Assert.Equal(0, fakeService.BakeCallCount);
            Assert.Equal(0, fakeService.LoadDisplayCallCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task StartupWallpaperPreloader_LegacyPngCacheShowsImmediatelyAndMarksDeferredUpgrade()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"im2-startup-wall-legacy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var srcPath = Path.Combine(tempDir, "source.png");
            var legacyPngPath = Path.Combine(tempDir, "wallpaper_skin_blurred.png");
            await File.WriteAllBytesAsync(srcPath, [0x89, 0x50, 0x4E, 0x47]);
            await File.WriteAllBytesAsync(legacyPngPath, [0x89, 0x50, 0x4E, 0x47, 9, 8]);

            var fakeService = new FakeWallpaperSkinService();
            var settings = new AppSettings
            {
                ThemeVariant = "Dark",
                WallpaperPath = srcPath,
                WallpaperBakedPath = legacyPngPath,
                WallpaperBlurRadius = 12,
                WallpaperFollowAccent = true,
                WallpaperAccentHex = "#4EA8DE",
                WallpaperToneMode = "Auto",
                WallpaperAverageLuminance = 0.72
            };

            using var result = await StartupWallpaperPreloader.StartPreloadAsync(
                settings,
                fakeService,
                decodeBitmap: (_, _) => null);

            Assert.NotNull(result);
            Assert.Equal(legacyPngPath, result!.RenderImagePath);
            Assert.True(result.NeedsDeferredFinalize);
            Assert.True(result.Palette.IsLightTone);
            Assert.Equal(0, fakeService.AnalyzeCallCount);
            Assert.Equal(0, fakeService.BakeCallCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task StartupWallpaperPreloader_MissingLuminanceStillPreloadsAndMarksDeferredFinalize()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"im2-startup-wall-nolum-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var srcPath = Path.Combine(tempDir, "source.png");
            var webpPath = Path.Combine(tempDir, "wallpaper_skin_blurred.webp");
            await File.WriteAllBytesAsync(srcPath, [0x89, 0x50, 0x4E, 0x47]);
            await File.WriteAllBytesAsync(webpPath, [0x52, 0x49, 0x46, 0x46]);

            var fakeService = new FakeWallpaperSkinService();
            var settings = new AppSettings
            {
                ThemeVariant = "Dark",
                WallpaperPath = srcPath,
                WallpaperBakedPath = webpPath,
                WallpaperBlurRadius = 8,
                WallpaperFollowAccent = true,
                WallpaperAccentHex = "#E6A996",
                WallpaperToneMode = "Auto",
                WallpaperAverageLuminance = double.NaN
            };

            using var result = await StartupWallpaperPreloader.StartPreloadAsync(
                settings,
                fakeService,
                decodeBitmap: (_, _) => null);

            Assert.NotNull(result);
            Assert.Equal(webpPath, result!.RenderImagePath);
            Assert.True(result.NeedsDeferredFinalize);
            Assert.Equal(0, fakeService.AnalyzeCallCount);
            Assert.Equal(0, fakeService.BakeCallCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task WallpaperSettingViewModel_InitialLoadStaysCleanAndEditsTriggerLivePreviewAndBake()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"im2-wall-vm-{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(tempFile, [0x89, 0x50, 0x4E, 0x47]);

        try
        {
            var settings = new AppSettings
            {
                WallpaperPath = tempFile,
                WallpaperOpacity = 0.72,
                WallpaperZoom = 1.2,
                WallpaperBlurRadius = 4,
                WallpaperFollowAccent = true,
                WallpaperToneMode = "Auto"
            };
            var fakeService = new FakeWallpaperSkinService();
            var livePreviewCalls = 0;
            var appliedCalls = 0;

            using var wallVm = new WallpaperSettingViewModel(
                settings,
                onApply: () => appliedCalls++,
                skinService: fakeService,
                cacheDirectory: Path.GetTempPath(),
                onLivePreview: (_, _, _) => livePreviewCalls++);

            var center = new SettingsCenterViewModel(
                new AppearanceSettingViewModel("Dark", ImageDisplayMode.Paged, (_, _) => { }),
                wallVm,
                new ThumbnailSettingViewModel(settings, () => { }),
                new SearchSettingViewModel(PerceptualSearchResultMode.Ranked, 50, (_, _) => Task.CompletedTask),
                new MemorySettingViewModel("", "", 1, 75, 0.3, 0.35, true, 0.35, 1, 0.15, null, null),
                new ShortcutSettingViewModel(new Dictionary<string, string>(), _ => Task.CompletedTask),
                0, 0, 800, 600);

            using (center)
            {
                await wallVm.InitializePreviewAsync();

                Assert.False(center.HasUnsavedChanges);
                Assert.False(wallVm.HasLivePreviewed);
                Assert.Equal(0, livePreviewCalls);
                Assert.Equal(2, wallVm.ExtractedSwatches.Count);
                Assert.All(wallVm.ExtractedSwatches, s => Assert.IsType<ImmutableSolidColorBrush>(s.SwatchBrush));
                Assert.All(wallVm.ClassicSwatches, s => Assert.IsType<ImmutableSolidColorBrush>(s.SwatchBrush));

                wallVm.Zoom = 1.65;
                wallVm.BlurRadius = 10;
                wallVm.SelectSwatchCommand.Execute("#4EA8DE");
                wallVm.SelectToneModeCommand.Execute("2");

                Assert.True(center.HasUnsavedChanges);
                Assert.True(center.HasWallpaperChanges);
                Assert.True(wallVm.HasLivePreviewed);
                Assert.True(livePreviewCalls >= 4);

                var saved = await center.SaveAsync();
                Assert.True(saved);
                Assert.Equal(1, appliedCalls);
                Assert.Equal(1, fakeService.BakeCallCount);
                Assert.Equal(1.65, settings.WallpaperZoom);
                Assert.Equal(10, settings.WallpaperBlurRadius);
                Assert.Equal("#4EA8DE", settings.WallpaperAccentHex);
                Assert.Equal("Light", settings.WallpaperToneMode);
                Assert.Equal("wallpaper_skin_blurred.webp", settings.WallpaperBakedPath);
                Assert.Equal(0.32, settings.WallpaperAverageLuminance, 3);

                // 当用户将模糊度调为 0 并保存时，不应触发耗时烘焙，并应清空烘焙路径以直接渲染原图
                wallVm.BlurRadius = 0;
                var savedZeroBlur = await center.SaveAsync();
                Assert.True(savedZeroBlur);
                Assert.Equal(2, appliedCalls);
                Assert.Equal(1, fakeService.BakeCallCount);
                Assert.Equal(string.Empty, settings.WallpaperBakedPath);

                wallVm.ClearWallpaperCommand.Execute(null);
                Assert.False(wallVm.HasWallpaper);
                Assert.Empty(wallVm.ExtractedSwatches);
                var savedCleared = await center.SaveAsync();
                Assert.True(savedCleared);
                Assert.True(double.IsNaN(settings.WallpaperAverageLuminance));
            }
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Theory]
    [InlineData(6.0, 1673, 1160, 1.0, 1972.0, 1009.0)]
    [InlineData(6.0, 2560, 1440, 1.5, 1972.0, 1009.0)]
    [InlineData(12.0, 1440, 2560, 1.0, 1972.0, 1009.0)]
    [InlineData(24.0, 1920, 1080, 2.0, 1400.0, 850.0)]
    public void WallpaperBlurMath_SourceImageSigmaMatchesLiveGpuBlurOnScreen(
        double blurSetting,
        int imgW,
        int imgH,
        double zoom,
        double viewW,
        double viewH)
    {
        var liveSigmaDip = WallpaperBlurMath.ComputeScreenBlurSigmaDip(blurSetting);
        var srcSigma = WallpaperBlurMath.ComputeSourceImageBlurSigma(blurSetting, imgW, imgH, zoom, viewW, viewH);

        var srcRatio = (double)imgW / imgH;
        var dstRatio = viewW / viewH;
        var drawW = (srcRatio > dstRatio ? viewH * srcRatio : viewW) * zoom;
        var renderedSigmaDip = srcSigma * (drawW / imgW);

        Assert.InRange(Math.Abs(renderedSigmaDip - liveSigmaDip), 0.0, 0.02);
    }

    [Fact]
    public void WallpaperBlurMath_ZeroBlurProducesZeroAcrossAllStages()
    {
        Assert.Equal(0.0, WallpaperBlurMath.ComputeLiveBlurEffectRadius(0.0));
        Assert.Equal(0.0, WallpaperBlurMath.ComputeScreenBlurSigmaDip(0.0));
        Assert.Equal(0.0f, WallpaperBlurMath.ComputeSourceImageBlurSigma(0.0, 1920, 1080));
        Assert.Equal(0.0, WallpaperBlurMath.ComputePreviewBoxBlurEffectRadius(0.0, 300));
    }

    [Theory]
    [InlineData("#B18863", false)]
    [InlineData("#B18863", true)]
    [InlineData("#F5F0A0", false)] // very bright accent on light background -> deepened for contrast
    [InlineData("#1E2448", true)]  // very dark accent on dark background -> lifted for contrast
    public void BuildScrollBarPalette_ProducesProgressiveOpacityAndReadableContrast(string accentHex, bool effectiveDark)
    {
        var accent = Color.Parse(accentHex);
        var palette = ThemeSkinManager.BuildScrollBarPalette(accent, effectiveDark);

        // Resting -> Hover -> Pressed opacity strictly increases while keeping accent tint.
        Assert.True(palette.Thumb.A > 0 && palette.Thumb.A < palette.ThumbHover.A);
        Assert.True(palette.ThumbHover.A < palette.ThumbPressed.A);
        Assert.True(palette.TrackHover.A > 0 && palette.TrackHover.A < palette.Thumb.A);
        Assert.True(palette.TrackHoverBorder.A > 0);

        var lum = (0.2126 * palette.Thumb.R + 0.7152 * palette.Thumb.G + 0.0722 * palette.Thumb.B) / 255.0;
        if (effectiveDark)
            Assert.True(lum >= 0.35, $"Dark-mode scrollbar thumb should remain clearly visible, lum={lum:F2}");
        else
            Assert.True(lum <= 0.72, $"Light-mode scrollbar thumb should remain legible over bright wallpaper, lum={lum:F2}");
    }

    private sealed class FakeWallpaperSkinService : IWallpaperSkinService
    {
        public int AnalyzeCallCount { get; private set; }
        public int LoadDisplayCallCount { get; private set; }
        public int BakeCallCount { get; private set; }

        public Task<WallpaperAnalysisResult> AnalyzeImageAsync(
            string imagePath,
            WallpaperToneMode toneMode = WallpaperToneMode.Auto,
            CancellationToken ct = default)
        {
            AnalyzeCallCount++;
            return Task.FromResult(new WallpaperAnalysisResult(["#E6A996", "#4A66A0"], 0.32, false));
        }

        public Task<byte[]?> LoadDisplayImageBytesAsync(
            string imagePath,
            int maxEdge = 4096,
            CancellationToken ct = default)
        {
            LoadDisplayCallCount++;
            return Task.FromResult<byte[]?>([1, 2, 3, 4]);
        }

        public Task<string?> BakeWallpaperAsync(
            WallpaperSkinConfig config,
            string cacheDirectory,
            int maxEdge = 2560,
            double referenceViewportWidth = WallpaperBlurMath.DefaultReferenceViewportWidth,
            double referenceViewportHeight = WallpaperBlurMath.DefaultReferenceViewportHeight,
            CancellationToken ct = default)
        {
            BakeCallCount++;
            return Task.FromResult<string?>("wallpaper_skin_blurred.webp");
        }
    }
}
