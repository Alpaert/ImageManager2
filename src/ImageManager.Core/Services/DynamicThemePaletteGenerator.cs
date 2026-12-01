using ImageManager.Core.Models;

namespace ImageManager.Core.Services;

/// <summary>
/// 动态壁纸智能取色与协调主题色板生成器（纯内存无外部依赖）：
/// 1) 18 色相桶加权聚类（中心焦点权重 × 饱和度 × 适中明度），自动提取最多 4 个高区分度壁纸主色；
/// 2) 基于 WCAG 2.1 相对亮度计算按钮/胶囊前景文字色，确保任何浅色/深色主色下文字对比度清晰可读；
/// 3) 自动生成带轻微主色倾向（低饱和度）的半透明遮罩与主窗玻璃面板色板。
/// </summary>
public static class DynamicThemePaletteGenerator
{
    public static readonly IReadOnlyList<string> ClassicAccentSwatches =
        ["#6761C5", "#E05A5A", "#4EA8DE"];

    private const int HueBucketCount = 18; // 每桶 20°
    private const double MinHueSeparationDegrees = 28.0;

    /// <summary>
    /// 从降采样后的 BGRA8888 / RGBA8888 像素缓冲提取壁纸主色候选与平均亮度。
    /// </summary>
    public static WallpaperAnalysisResult AnalyzePixels(
        ReadOnlySpan<byte> pixels,
        int width,
        int height,
        bool isBgraOrder,
        WallpaperToneMode toneMode = WallpaperToneMode.Auto)
    {
        if (width <= 0 || height <= 0 || pixels.Length < width * height * 4)
        {
            var defaultLight = toneMode == WallpaperToneMode.Light;
            return new WallpaperAnalysisResult(
                [defaultLight ? "#5C57B8" : "#A8A3F0"],
                defaultLight ? 0.80 : 0.25,
                defaultLight);
        }

        var bucketWeight = new double[HueBucketCount];
        var bucketR = new double[HueBucketCount];
        var bucketG = new double[HueBucketCount];
        var bucketB = new double[HueBucketCount];

        double lumSum = 0;
        var validPixels = 0;
        var halfW = width * 0.5;
        var halfH = height * 0.5;

        for (var y = 0; y < height; y++)
        {
            var dy = (y - halfH) / Math.Max(1.0, halfH);
            for (var x = 0; x < width; x++)
            {
                var idx = (y * width + x) * 4;
                var a = pixels[idx + 3];
                if (a < 128)
                    continue;

                byte r, g, b;
                if (isBgraOrder)
                {
                    b = pixels[idx];
                    g = pixels[idx + 1];
                    r = pixels[idx + 2];
                }
                else
                {
                    r = pixels[idx];
                    g = pixels[idx + 1];
                    b = pixels[idx + 2];
                }

                lumSum += (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;
                validPixels++;

                var (h, s, l) = RgbToHsl(r, g, b);
                if (s < 0.14 || l < 0.10 || l > 0.92)
                    continue;

                var dx = (x - halfW) / Math.Max(1.0, halfW);
                var centerBoost = 1.35 - 0.5 * Math.Sqrt(dx * dx + dy * dy);
                var weight = (0.35 + s * 1.45) * (1.0 - Math.Abs(l - 0.56) * 0.7) * Math.Max(0.5, centerBoost);
                var bucket = ((int)(h / 20.0)) % HueBucketCount;
                if (bucket < 0) bucket += HueBucketCount;

                bucketWeight[bucket] += weight;
                bucketR[bucket] += r * weight;
                bucketG[bucket] += g * weight;
                bucketB[bucket] += b * weight;
            }
        }

        var avgLum = validPixels > 0 ? lumSum / validPixels : 0.30;
        var recommendedLight = avgLum >= 0.62;
        var targetLightTone = toneMode switch
        {
            WallpaperToneMode.Light => true,
            WallpaperToneMode.Dark => false,
            _ => recommendedLight
        };

        var order = Enumerable.Range(0, HueBucketCount)
            .Where(i => bucketWeight[i] > 0)
            .OrderByDescending(i => bucketWeight[i])
            .ToArray();

        var chosenHues = new List<double>(4);
        var chosenHexes = new List<string>(4);

        foreach (var i in order)
        {
            var r = (byte)Math.Clamp(Math.Round(bucketR[i] / bucketWeight[i]), 0, 255);
            var g = (byte)Math.Clamp(Math.Round(bucketG[i] / bucketWeight[i]), 0, 255);
            var b = (byte)Math.Clamp(Math.Round(bucketB[i] / bucketWeight[i]), 0, 255);
            var (h, s, l) = RgbToHsl(r, g, b);

            var tooClose = chosenHues.Any(prev =>
            {
                var diff = Math.Abs(prev - h);
                return Math.Min(diff, 360.0 - diff) < MinHueSeparationDegrees;
            });
            if (tooClose)
                continue;

            // 温和校准饱和度与亮度：深色皮肤偏柔亮不发暗，浅色皮肤偏沉稳不发白
            var tunedS = Math.Clamp(s, 0.32, 0.76);
            var tunedL = targetLightTone
                ? Math.Clamp(l, 0.36, 0.54)
                : Math.Clamp(l, 0.58, 0.76);
            var (tr, tg, tb) = HslToRgb(h, tunedS, tunedL);
            chosenHues.Add(h);
            chosenHexes.Add(FormatHex(tr, tg, tb));
            if (chosenHexes.Count >= 4)
                break;
        }

        if (chosenHexes.Count == 0)
            chosenHexes.Add(targetLightTone ? "#5C57B8" : "#A8A3F0");

        return new WallpaperAnalysisResult(chosenHexes, avgLum, recommendedLight);
    }

    /// <summary>
    /// 基于壁纸配置、采样明暗与当前是否启用壁纸，生成完整协调主题色板。
    /// </summary>
    public static DynamicThemePalette BuildPalette(
        bool hasWallpaper,
        bool isDarkThemeFallback,
        WallpaperToneMode toneMode,
        double averageLuminance,
        bool followAccent,
        string? accentHex,
        double visibility)
    {
        var isLight = hasWallpaper
            ? toneMode switch
            {
                WallpaperToneMode.Light => true,
                WallpaperToneMode.Dark => false,
                _ => averageLuminance >= 0.62
            }
            : !isDarkThemeFallback;

        var effectiveAccent = (hasWallpaper && followAccent && TryParseHex(accentHex, out var ar, out var ag, out var ab))
            ? FormatHex(ar, ag, ab)
            : (isLight ? "#6761C5" : "#7671C5");

        TryParseHex(effectiveAccent, out ar, out ag, out ab);
        var (ah, asat, alum) = RgbToHsl(ar, ag, ab);

        // 按钮悬停色微调
        var (hr, hg, hb) = HslToRgb(
            ah,
            Math.Min(0.85, asat + 0.05),
            isLight ? Math.Max(0.28, alum - 0.06) : Math.Min(0.84, alum + 0.06));
        var accentHover = FormatHex(hr, hg, hb);

        // WCAG 对比度抉择按钮/激活胶囊前景色
        var contrastWhite = ComputeContrastRatio(ar, ag, ab, 255, 255, 255);
        var contrastDark = ComputeContrastRatio(ar, ag, ab, 30, 24, 26);
        var accentFg = contrastWhite >= contrastDark ? "#FFFFFFFF" : "#FF1E181A";
        var bestContrast = Math.Max(contrastWhite, contrastDark);

        // 选中高亮与拖放提示
        var selectionBg = FormatArgb(isLight ? (byte)56 : (byte)74, ar, ag, ab);
        var selectionFg = isLight ? "#FF1D1D24" : "#FFFFFFFF";
        var toolbarDropBg = FormatArgb(38, ar, ag, ab);
        var toolbarDropFg = isLight
            ? FormatHex(HslToRgb(ah, Math.Clamp(asat, 0.45, 0.80), Math.Min(0.42, alum)))
            : FormatHex(HslToRgb(ah, Math.Clamp(asat, 0.40, 0.80), Math.Max(0.74, alum)));

        // 壁纸主色微染的遮罩与半透明主窗玻璃面板
        var tintSat = hasWallpaper && followAccent ? Math.Min(0.22, asat * 0.35) : 0.06;
        var (tr, tg, tb) = HslToRgb(ah, tintSat, isLight ? 0.96 : 0.10);
        var clampedVis = Math.Clamp(visibility, 0.10, 0.95);
        var scrimAlpha = (byte)Math.Clamp(Math.Round((1.0 - clampedVis * 0.72) * 255.0), 40, 238);

        // 液态玻璃浮层（仅做低饱和同色系微染，配合 SrcOver 保留后方缩略图与壁纸的真实色彩）
        var glassSat = hasWallpaper && followAccent ? Math.Clamp(asat * 0.55, 0.14, 0.34) : 0.06;
        var (gr, gg, gb) = HslToRgb(ah, glassSat, isLight ? 0.92 : 0.14);
        var (cr, cg, cb) = HslToRgb(ah, Math.Min(0.30, glassSat * 0.80), isLight ? 0.96 : 0.88);
        var (br, bg, bb) = HslToRgb(ah, Math.Min(0.28, glassSat), isLight ? 0.16 : 0.88);

        // 独立子窗口玻璃分层色（叠在 Windows DWM AcrylicBlur 之上，跟随壁纸主色微染与明暗基调）
        var childSat = hasWallpaper && followAccent ? Math.Clamp(asat * 0.45, 0.12, 0.28) : 0.05;
        var (cwr, cwg, cwb) = HslToRgb(ah, childSat, isLight ? 0.95 : 0.12);
        var (csr, csg, csb) = HslToRgb(ah, childSat * 1.05, isLight ? 0.91 : 0.10);
        var (ccr, ccg, ccb) = HslToRgb(ah, childSat * 0.70, isLight ? 0.98 : 0.19);
        var (rimR, rimG, rimB) = HslToRgb(ah, Math.Min(0.24, childSat * 0.65), isLight ? 0.98 : 0.90);

        if (!hasWallpaper)
        {
            return isLight
                ? new DynamicThemePalette(
                    IsLightTone: true, HasWallpaperSkin: false,
                    AccentHex: FormatArgb(255, ar, ag, ab), AccentHoverHex: accentHover, AccentForegroundHex: accentFg,
                    SelectionBgHex: "#FFE4E3F2", SelectionFgHex: "#FF292930",
                    ToolbarDropBgHex: toolbarDropBg, ToolbarDropFgHex: toolbarDropFg,
                    ScrimBgHex: "#00000000",
                    WorkspaceCanvasBgHex: "#FFF6F6F7", WorkspaceSidebarBgHex: "#FFEFEFF1",
                    WorkspaceSurfaceBgHex: "#FFFFFFFF", WorkspaceFooterBgHex: "#FFF6F6F7",
                    WorkspaceInputBgHex: "#FFFFFFFF", WorkspaceHoverBgHex: "#FFE5E5EA",
                    WorkspaceLineHex: "#FFDDDDE3", WorkspaceTextHex: "#FF292930", WorkspaceMutedHex: "#FF656571",
                    AccentContrastRatio: bestContrast,
                    GlassSurfaceBgHex: "#54F6F7FA",
                    GlassRevealHex: "#D4FFFFFF",
                    GlassInputBgHex: "#80FFFFFF",
                    GlassInputHoverBgHex: "#9CFFFFFF",
                    GlassInputFocusBgHex: "#B4FFFFFF",
                    GlassChipBgHex: "#68FFFFFF",
                    GlassChipHoverBgHex: "#A2FFFFFF",
                    GlassChipPressedBgHex: "#C2FFFFFF",
                    GlassChipBorderHex: "#2A181C2A",
                    GlassChipHoverBorderHex: "#48181C2A",
                    ChildWindowGlassTintHex: "#8AF4F5F8",
                    ChildWindowSidebarGlassHex: "#9EECEEF3",
                    ChildWindowSurfaceGlassHex: "#92FFFFFF",
                    ChildWindowRimHex: "#96FFFFFF")
                : new DynamicThemePalette(
                    IsLightTone: false, HasWallpaperSkin: false,
                    AccentHex: FormatArgb(255, ar, ag, ab), AccentHoverHex: accentHover, AccentForegroundHex: accentFg,
                    SelectionBgHex: "#FF30303E", SelectionFgHex: "#FFE8E8ED",
                    ToolbarDropBgHex: toolbarDropBg, ToolbarDropFgHex: toolbarDropFg,
                    ScrimBgHex: "#00000000",
                    WorkspaceCanvasBgHex: "#FF19191C", WorkspaceSidebarBgHex: "#FF202024",
                    WorkspaceSurfaceBgHex: "#FF27272B", WorkspaceFooterBgHex: "#FF19191C",
                    WorkspaceInputBgHex: "#FF27272B", WorkspaceHoverBgHex: "#FF2B2B31",
                    WorkspaceLineHex: "#FF333338", WorkspaceTextHex: "#FFE8E8ED", WorkspaceMutedHex: "#FFA5A5AF",
                    AccentContrastRatio: bestContrast,
                    GlassSurfaceBgHex: "#761A1B24",
                    GlassRevealHex: "#99FFFFFF",
                    GlassInputBgHex: "#24FFFFFF",
                    GlassInputHoverBgHex: "#32FFFFFF",
                    GlassInputFocusBgHex: "#3CFFFFFF",
                    GlassChipBgHex: "#1CFFFFFF",
                    GlassChipHoverBgHex: "#34FFFFFF",
                    GlassChipPressedBgHex: "#46FFFFFF",
                    GlassChipBorderHex: "#2BFFFFFF",
                    GlassChipHoverBorderHex: "#4DFFFFFF",
                    ChildWindowGlassTintHex: "#A4181922",
                    ChildWindowSidebarGlassHex: "#B814151E",
                    ChildWindowSurfaceGlassHex: "#96242632",
                    ChildWindowRimHex: "#36FFFFFF");
        }

        if (isLight)
        {
            return new DynamicThemePalette(
                IsLightTone: true, HasWallpaperSkin: true,
                AccentHex: FormatArgb(255, ar, ag, ab), AccentHoverHex: accentHover, AccentForegroundHex: accentFg,
                SelectionBgHex: selectionBg, SelectionFgHex: selectionFg,
                ToolbarDropBgHex: toolbarDropBg, ToolbarDropFgHex: toolbarDropFg,
                ScrimBgHex: FormatArgb(scrimAlpha, tr, tg, tb),
                WorkspaceCanvasBgHex: FormatArgb(112, tr, tg, tb),
                WorkspaceSidebarBgHex: FormatArgb(156, tr, tg, tb),
                WorkspaceSurfaceBgHex: "#B8FFFFFF",
                WorkspaceFooterBgHex: FormatArgb(192, tr, tg, tb),
                WorkspaceInputBgHex: "#A8FFFFFF",
                WorkspaceHoverBgHex: "#18141620",
                WorkspaceLineHex: "#20141620",
                WorkspaceTextHex: "#FF1F2028",
                WorkspaceMutedHex: "#B8232530",
                AccentContrastRatio: bestContrast,
                GlassSurfaceBgHex: FormatArgb(0x56, gr, gg, gb),
                GlassRevealHex: FormatArgb(0xD8, cr, cg, cb),
                GlassInputBgHex: FormatArgb(0x88, cr, cg, cb),
                GlassInputHoverBgHex: FormatArgb(0xA4, cr, cg, cb),
                GlassInputFocusBgHex: FormatArgb(0xBE, cr, cg, cb),
                GlassChipBgHex: FormatArgb(0x70, cr, cg, cb),
                GlassChipHoverBgHex: FormatArgb(0xA6, cr, cg, cb),
                GlassChipPressedBgHex: FormatArgb(0xC6, cr, cg, cb),
                GlassChipBorderHex: FormatArgb(0x28, br, bg, bb),
                GlassChipHoverBorderHex: FormatArgb(0x48, br, bg, bb),
                ChildWindowGlassTintHex: FormatArgb(0x84, cwr, cwg, cwb),
                ChildWindowSidebarGlassHex: FormatArgb(0x9A, csr, csg, csb),
                ChildWindowSurfaceGlassHex: FormatArgb(0x8E, ccr, ccg, ccb),
                ChildWindowRimHex: FormatArgb(0xA4, rimR, rimG, rimB));
        }

        var sr = (byte)Math.Min(255, tr + 14);
        var sg = (byte)Math.Min(255, tg + 14);
        var sb = (byte)Math.Min(255, tb + 18);
        return new DynamicThemePalette(
            IsLightTone: false, HasWallpaperSkin: true,
            AccentHex: FormatArgb(255, ar, ag, ab), AccentHoverHex: accentHover, AccentForegroundHex: accentFg,
            SelectionBgHex: selectionBg, SelectionFgHex: selectionFg,
            ToolbarDropBgHex: toolbarDropBg, ToolbarDropFgHex: toolbarDropFg,
            ScrimBgHex: FormatArgb(scrimAlpha, tr, tg, tb),
            WorkspaceCanvasBgHex: FormatArgb(96, tr, tg, tb),
            WorkspaceSidebarBgHex: FormatArgb(148, tr, tg, tb),
            WorkspaceSurfaceBgHex: FormatArgb(164, sr, sg, sb),
            WorkspaceFooterBgHex: FormatArgb(186, tr, tg, tb),
            WorkspaceInputBgHex: "#22FFFFFF",
            WorkspaceHoverBgHex: "#1EFFFFFF",
            WorkspaceLineHex: "#22FFFFFF",
            WorkspaceTextHex: "#FFF3F3F7",
            WorkspaceMutedHex: "#B8EBECF5",
            AccentContrastRatio: bestContrast,
            GlassSurfaceBgHex: FormatArgb(0x7A, gr, gg, gb),
            GlassRevealHex: FormatArgb(0x9E, cr, cg, cb),
            GlassInputBgHex: FormatArgb(0x24, cr, cg, cb),
            GlassInputHoverBgHex: FormatArgb(0x32, cr, cg, cb),
            GlassInputFocusBgHex: FormatArgb(0x3C, cr, cg, cb),
            GlassChipBgHex: FormatArgb(0x1D, cr, cg, cb),
            GlassChipHoverBgHex: FormatArgb(0x36, cr, cg, cb),
            GlassChipPressedBgHex: FormatArgb(0x48, cr, cg, cb),
            GlassChipBorderHex: FormatArgb(0x2E, br, bg, bb),
            GlassChipHoverBorderHex: FormatArgb(0x4E, br, bg, bb),
            ChildWindowGlassTintHex: FormatArgb(0xA0, cwr, cwg, cwb),
            ChildWindowSidebarGlassHex: FormatArgb(0xB4, csr, csg, csb),
            ChildWindowSurfaceGlassHex: FormatArgb(0x90, ccr, ccg, ccb),
            ChildWindowRimHex: FormatArgb(0x40, rimR, rimG, rimB));
    }

    public static double ComputeContrastRatio(byte r1, byte g1, byte b1, byte r2, byte g2, byte b2)
    {
        var l1 = RelativeLuminance(r1, g1, b1);
        var l2 = RelativeLuminance(r2, g2, b2);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    public static bool TryParseHex(string? hex, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(hex))
            return false;

        var span = hex.AsSpan().Trim();
        if (span.StartsWith("#"))
            span = span[1..];
        if (span.Length == 8)
            span = span[2..]; // 跳过 AA
        if (span.Length != 6)
            return false;

        return byte.TryParse(span[..2], System.Globalization.NumberStyles.HexNumber, null, out r)
            && byte.TryParse(span.Slice(2, 2), System.Globalization.NumberStyles.HexNumber, null, out g)
            && byte.TryParse(span.Slice(4, 2), System.Globalization.NumberStyles.HexNumber, null, out b);
    }

    public static (double H, double S, double L) RgbToHsl(byte rByte, byte gByte, byte bByte)
    {
        var r = rByte / 255.0;
        var g = gByte / 255.0;
        var b = bByte / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var l = (max + min) * 0.5;
        if (Math.Abs(max - min) < 1e-6)
            return (0, 0, l);

        var d = max - min;
        var s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
        double h;
        if (Math.Abs(max - r) < 1e-6)
            h = (g - b) / d + (g < b ? 6.0 : 0.0);
        else if (Math.Abs(max - g) < 1e-6)
            h = (b - r) / d + 2.0;
        else
            h = (r - g) / d + 4.0;
        return (h * 60.0, s, l);
    }

    public static (byte R, byte G, byte B) HslToRgb(double h, double s, double l)
    {
        h = ((h % 360.0) + 360.0) % 360.0;
        var c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
        var x = c * (1.0 - Math.Abs(((h / 60.0) % 2.0) - 1.0));
        var m = l - c * 0.5;

        var (r, g, b) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };

        return (
            (byte)Math.Clamp(Math.Round((r + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((g + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((b + m) * 255.0), 0, 255));
    }

    private static double RelativeLuminance(byte r, byte g, byte b)
    {
        static double Linearize(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linearize(r) + 0.7152 * Linearize(g) + 0.0722 * Linearize(b);
    }

    private static string FormatHex(byte r, byte g, byte b) => $"#{r:X2}{g:X2}{b:X2}";
    private static string FormatHex((byte R, byte G, byte B) rgb) => FormatHex(rgb.R, rgb.G, rgb.B);
    private static string FormatArgb(byte a, byte r, byte g, byte b) => $"#{a:X2}{r:X2}{g:X2}{b:X2}";
}
