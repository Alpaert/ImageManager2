namespace ImageManager.Core.Models;

/// <summary>壁纸皮肤文字与遮罩基调模式。</summary>
public enum WallpaperToneMode
{
    Auto = 0,
    Dark = 1,
    Light = 2
}

/// <summary>壁纸皮肤完整渲染与配色参数（与预览安全框严格 1:1 对齐）。</summary>
public sealed record WallpaperSkinConfig(
    string SourcePath,
    double Zoom = 1.0,
    double OffsetXPercent = 0.0,
    double OffsetYPercent = 0.0,
    double Visibility = 0.68,
    double BlurRadius = 3.0,
    bool FollowAccent = true,
    string? AccentHex = null,
    WallpaperToneMode ToneMode = WallpaperToneMode.Auto,
    double? AverageLuminance = null)
{
    public bool HasWallpaper => !string.IsNullOrWhiteSpace(SourcePath);

    public static WallpaperSkinConfig FromSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var tone = Enum.TryParse<WallpaperToneMode>(settings.WallpaperToneMode, true, out var parsed)
            ? parsed
            : WallpaperToneMode.Auto;
        // 兼容旧配置（过去默认 0.25）：允许范围 [0.10, 0.95]
        var visibility = settings.WallpaperOpacity > 0
            ? Math.Clamp(settings.WallpaperOpacity, 0.10, 0.95)
            : 0.68;
        var zoom = settings.WallpaperZoom >= 1.0
            ? Math.Clamp(settings.WallpaperZoom, 1.0, 2.6)
            : 1.0;

        double? averageLuminance = double.IsFinite(settings.WallpaperAverageLuminance)
            && settings.WallpaperAverageLuminance >= 0.0
            && settings.WallpaperAverageLuminance <= 1.0
            ? settings.WallpaperAverageLuminance
            : null;

        return new WallpaperSkinConfig(
            SourcePath: settings.WallpaperPath?.Trim() ?? string.Empty,
            Zoom: zoom,
            OffsetXPercent: Math.Clamp(settings.WallpaperOffsetX, -60.0, 60.0),
            OffsetYPercent: Math.Clamp(settings.WallpaperOffsetY, -60.0, 60.0),
            Visibility: visibility,
            BlurRadius: Math.Clamp(settings.WallpaperBlurRadius, 0.0, 24.0),
            FollowAccent: settings.WallpaperFollowAccent,
            AccentHex: string.IsNullOrWhiteSpace(settings.WallpaperAccentHex) ? null : settings.WallpaperAccentHex.Trim(),
            ToneMode: tone,
            AverageLuminance: averageLuminance);
    }
}

/// <summary>对壁纸采样分析后的主色候选列表与明暗评估结果。</summary>
public sealed record WallpaperAnalysisResult(
    IReadOnlyList<string> ExtractedColors,
    double AverageLuminance,
    bool RecommendedLightTone)
{
    public string PrimaryAccentHex => ExtractedColors.Count > 0
        ? ExtractedColors[0]
        : (RecommendedLightTone ? "#5C57B8" : "#A8A3F0");
}

/// <summary>由壁纸主色与明暗基调衍生出的整套协调主题色 Token（#AARRGGBB 格式）。</summary>
public sealed record DynamicThemePalette(
    bool IsLightTone,
    bool HasWallpaperSkin,
    string AccentHex,
    string AccentHoverHex,
    string AccentForegroundHex,
    string SelectionBgHex,
    string SelectionFgHex,
    string ToolbarDropBgHex,
    string ToolbarDropFgHex,
    string ScrimBgHex,
    string WorkspaceCanvasBgHex,
    string WorkspaceSidebarBgHex,
    string WorkspaceSurfaceBgHex,
    string WorkspaceFooterBgHex,
    string WorkspaceInputBgHex,
    string WorkspaceHoverBgHex,
    string WorkspaceLineHex,
    string WorkspaceTextHex,
    string WorkspaceMutedHex,
    double AccentContrastRatio,
    string GlassSurfaceBgHex = "#54F6F7FA",
    string GlassRevealHex = "#D4FFFFFF",
    string GlassInputBgHex = "#80FFFFFF",
    string GlassInputHoverBgHex = "#9CFFFFFF",
    string GlassInputFocusBgHex = "#B4FFFFFF",
    string GlassChipBgHex = "#68FFFFFF",
    string GlassChipHoverBgHex = "#A2FFFFFF",
    string GlassChipPressedBgHex = "#C2FFFFFF",
    string GlassChipBorderHex = "#2A181C2A",
    string GlassChipHoverBorderHex = "#48181C2A",
    string ChildWindowGlassTintHex = "#8AF4F5F8",
    string ChildWindowSidebarGlassHex = "#9EECEEF3",
    string ChildWindowSurfaceGlassHex = "#92FFFFFF",
    string ChildWindowRimHex = "#96FFFFFF");

/// <summary>
/// 统一对齐 Avalonia GPU BlurEffect、设置页小裁切框与 Skia 离线预模糊的高斯模糊换算：
/// Avalonia Skia 后端内部按 sigma = 0.288675 * Radius + 0.5 将 BlurEffect.Radius 转为 Skia 高斯标准差。
/// </summary>
public static class WallpaperBlurMath
{
    public const double DefaultReferenceViewportWidth = 1920.0;
    public const double DefaultReferenceViewportHeight = 1080.0;
    private const double SkiaRadiusToSigmaFactor = 0.288675;
    private const double SkiaRadiusToSigmaBias = 0.5;

    /// <summary>主窗口实时预览施加给 Avalonia BlurEffect.Radius 的逻辑半径（DIP）。</summary>
    public static double ComputeLiveBlurEffectRadius(double blurSetting)
    {
        if (blurSetting <= 0.1)
            return 0.0;
        return Math.Clamp(blurSetting * 1.15, 0.0, 28.0);
    }

    /// <summary>与 Avalonia Skia DrawingContextImpl.SkBlurRadiusToSigma 严格一致的屏幕 DIP 标准差。</summary>
    public static double ComputeScreenBlurSigmaDip(double blurSetting)
    {
        var radius = ComputeLiveBlurEffectRadius(blurSetting);
        return radius <= 0.0 ? 0.0 : SkiaRadiusToSigmaFactor * radius + SkiaRadiusToSigmaBias;
    }

    /// <summary>
    /// 计算离线预模糊图（源图像素空间）中应使用的 Skia CreateBlur 标准差，
    /// 使该图按 Cover + Zoom 铺满主窗口参考视口后，屏幕上的视觉模糊半径与实时预览 1:1 一致。
    /// </summary>
    public static float ComputeSourceImageBlurSigma(
        double blurSetting,
        int imageWidth,
        int imageHeight,
        double zoom = 1.0,
        double referenceViewportWidth = DefaultReferenceViewportWidth,
        double referenceViewportHeight = DefaultReferenceViewportHeight)
    {
        var sigmaDip = ComputeScreenBlurSigmaDip(blurSetting);
        if (sigmaDip <= 0.0 || imageWidth <= 0 || imageHeight <= 0)
            return 0.0f;

        var refW = referenceViewportWidth > 64 ? referenceViewportWidth : DefaultReferenceViewportWidth;
        var refH = referenceViewportHeight > 64 ? referenceViewportHeight : DefaultReferenceViewportHeight;
        var clampedZoom = Math.Clamp(zoom, 1.0, 2.6);

        var srcRatio = (double)imageWidth / imageHeight;
        var dstRatio = refW / refH;
        var baseW = srcRatio > dstRatio ? refH * srcRatio : refW;
        var drawW = baseW * clampedZoom;
        var displayScale = drawW / imageWidth;

        return (float)Math.Clamp(sigmaDip / Math.Max(0.1, displayScale), 0.1, 64.0);
    }

    /// <summary>计算设置页小裁切安全框中的 BlurEffect.Radius，使其按安全框宽度等比映射主窗口模糊观感。</summary>
    public static double ComputePreviewBoxBlurEffectRadius(
        double blurSetting,
        double safeBoxWidth,
        double referenceViewportWidth = DefaultReferenceViewportWidth)
    {
        var sigmaDip = ComputeScreenBlurSigmaDip(blurSetting);
        if (sigmaDip <= 0.0)
            return 0.0;

        var refW = referenceViewportWidth > 64 ? referenceViewportWidth : DefaultReferenceViewportWidth;
        var boxW = safeBoxWidth > 40 ? safeBoxWidth : 300.0;
        var targetSigma = sigmaDip * (boxW / refW);
        return Math.Clamp((targetSigma - SkiaRadiusToSigmaBias) / SkiaRadiusToSigmaFactor, 0.15, 24.0);
    }
}
