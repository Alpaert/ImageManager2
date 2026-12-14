using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;
using ImageManager.App.Controls;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.Services;

/// <summary>
/// 全应用动态主题色与主窗口全窗壁纸皮肤管理器：
/// 1) 全局 Application.Resources：子窗口保持纯净底色，仅同步壁纸提取的动态主题强调色；
/// 2) 主窗口 MainWindow.Resources 与 WallpaperBackdropHost：
///    使用原图（Blur=0）或全比例预模糊图（Blur&gt;0）配合 Canvas 精准定位 + HighQuality 重采样，
///    适配任意窗口宽高与多显示器分辨率；
/// 3) 状态差量更新：拖动缩放/偏移/模糊/可见度滑块时不重复重写全应用资源字典，杜绝卡顿。
/// </summary>
public static class ThemeSkinManager
{
    private static WeakReference<Window>? _mainWindowRef;
    private static WeakReference<Window>? _styledMainWindowRef;
    private static WeakReference<Application>? _styledAppRef;
    private static WeakReference<Panel>? _attachedHostRef;
    private static Bitmap? _ownedBackdropBitmap;
    private static byte[]? _lastLivePreviewBytes;
    private static DynamicThemePalette? _activePalette;
    private static WallpaperSkinConfig? _activeBackdropConfig;
    private static IWallpaperSkinService? _skinService;

    private static string? _appliedBaseSignature;
    private static string? _appliedMainPaletteSignature;
    private static bool _appliedMainHasBackdrop;

    public static DynamicThemePalette? ActivePalette => _activePalette;
    public static IWallpaperSkinService? SkinService => _skinService;
    public static bool HasOwnedBackdropBitmap => _ownedBackdropBitmap is not null;

    public static void ConfigureSkinService(IWallpaperSkinService skinService)
    {
        _skinService = skinService;
    }

    public static void RegisterMainWindow(Window mainWindow)
    {
        _mainWindowRef = new WeakReference<Window>(mainWindow);
        Win10BackdropBlurService.RegisterMainWindow(mainWindow);
    }

    /// <summary>
    /// 更新全应用基础浅/深色画刷，并在当前启用壁纸主题色时保持子窗口强调色同步（带状态差量跳过）。
    /// </summary>
    public static void ApplyBaseColors(bool dark, DynamicThemePalette? dynamicPalette = null)
    {
        var app = Application.Current;
        if (app is null)
            return;

        if (dynamicPalette is not null)
            _activePalette = dynamicPalette;

        var palette = _activePalette;
        var useDynamicAccent = palette is { HasWallpaperSkin: true };
        var effectiveDark = useDynamicAccent ? !palette!.IsLightTone : dark;
        var sig = useDynamicAccent
            ? $"{dark}|1|{effectiveDark}|{palette!.AccentHex}|{palette.AccentForegroundHex}|{palette.SelectionBgHex}|{palette.ToolbarDropBgHex}|{palette.ToolbarDropFgHex}|{palette.ChildWindowGlassTintHex}|{palette.GlassSurfaceBgHex}"
            : $"{dark}|0";

        var sameApp = _styledAppRef is not null && _styledAppRef.TryGetTarget(out var prevApp) && ReferenceEquals(prevApp, app);
        if (sameApp && string.Equals(_appliedBaseSignature, sig, StringComparison.Ordinal))
            return;

        _styledAppRef = new WeakReference<Application>(app);
        _appliedBaseSignature = sig;
        app.RequestedThemeVariant = effectiveDark ? ThemeVariant.Dark : ThemeVariant.Light;
        var resources = app.Resources;

        var accentBrush = useDynamicAccent
            ? ParseBrush(palette!.AccentHex, "#FF6366F1")
            : new ImmutableSolidColorBrush(Color.Parse("#6366F1"));
        var accentFgBrush = useDynamicAccent
            ? ParseBrush(palette!.AccentForegroundHex, "#FFFFFFFF")
            : new ImmutableSolidColorBrush(Colors.White);
        var selectedBrush = useDynamicAccent
            ? ParseBrush(palette!.SelectionBgHex, effectiveDark ? "#FF4338CA" : "#FFC7DBFF")
            : new ImmutableSolidColorBrush(Color.Parse(effectiveDark ? "#4338CA" : "#C7DBFF"));
        var dropBgBrush = useDynamicAccent
            ? ParseBrush(palette!.ToolbarDropBgHex, effectiveDark ? "#206366F1" : "#246366F1")
            : new ImmutableSolidColorBrush(Color.Parse(effectiveDark ? "#206366F1" : "#246366F1"));
        var dropFgBrush = useDynamicAccent
            ? ParseBrush(palette!.ToolbarDropFgHex, effectiveDark ? "#FFAAB0FF" : "#FF4F46E5")
            : new ImmutableSolidColorBrush(Color.Parse(effectiveDark ? "#AAB0FF" : "#4F46E5"));

        var effectivePalette = useDynamicAccent
            ? palette!
            : DynamicThemePaletteGenerator.BuildPalette(
                hasWallpaper: false,
                isDarkThemeFallback: effectiveDark,
                toneMode: WallpaperToneMode.Auto,
                averageLuminance: effectiveDark ? 0.25 : 0.80,
                followAccent: false,
                accentHex: null,
                visibility: 0.68);

        if (effectiveDark)
        {
            resources["AppOpaqueBgBrush"] = new ImmutableSolidColorBrush(Color.Parse("#19191C"));
            resources["AppBgBrush"]       = new ImmutableSolidColorBrush(Color.Parse("#1A1A24"));
            resources["AppFgBrush"]       = new ImmutableSolidColorBrush(Color.Parse("#ECECF2"));
            resources["CtrlBgBrush"]      = ParseBrush(effectivePalette.GlassChipBgHex, "#26FFFFFF");
            resources["CtrlFgBrush"]      = new ImmutableSolidColorBrush(Color.Parse("#ECECF2"));
            resources["CtrlHoverBgBrush"] = ParseBrush(effectivePalette.GlassChipHoverBgHex, "#3AFFFFFF");
            resources["CtrlBorderBrush"]  = ParseBrush(effectivePalette.GlassChipBorderHex, "#30FFFFFF");
            resources["InputBgBrush"]     = ParseBrush(effectivePalette.GlassInputBgHex, "#28FFFFFF");
            resources["SidebarBgBrush"]   = ParseBrush(effectivePalette.ChildWindowSidebarGlassHex, "#B814151E");
            resources["SurfaceBrush"]     = new ImmutableSolidColorBrush(Color.Parse("#EE22242E"));
            resources["HoverBgBrush"]     = new ImmutableSolidColorBrush(Color.Parse("#24FFFFFF"));
            resources["SecondaryFgBrush"] = new ImmutableSolidColorBrush(Color.Parse("#C4C5D2"));
            resources["MutedFgBrush"]     = new ImmutableSolidColorBrush(Color.Parse("#9496A6"));
        }
        else
        {
            resources["AppOpaqueBgBrush"] = new ImmutableSolidColorBrush(Color.Parse("#F5F5F7"));
            resources["AppBgBrush"]       = new ImmutableSolidColorBrush(Color.Parse("#F3F3F3"));
            resources["AppFgBrush"]       = new ImmutableSolidColorBrush(Color.Parse("#1D1E26"));
            resources["CtrlBgBrush"]      = ParseBrush(effectivePalette.GlassChipBgHex, "#70FFFFFF");
            resources["CtrlFgBrush"]      = new ImmutableSolidColorBrush(Color.Parse("#1D1E26"));
            resources["CtrlHoverBgBrush"] = ParseBrush(effectivePalette.GlassChipHoverBgHex, "#A6FFFFFF");
            resources["CtrlBorderBrush"]  = ParseBrush(effectivePalette.GlassChipBorderHex, "#2A181C2A");
            resources["InputBgBrush"]     = ParseBrush(effectivePalette.GlassInputBgHex, "#88FFFFFF");
            resources["SidebarBgBrush"]   = ParseBrush(effectivePalette.ChildWindowSidebarGlassHex, "#9EECEEF3");
            resources["SurfaceBrush"]     = new ImmutableSolidColorBrush(Color.Parse("#F2FFFFFF"));
            resources["HoverBgBrush"]     = new ImmutableSolidColorBrush(Color.Parse("#1A181C2A"));
            resources["SecondaryFgBrush"] = new ImmutableSolidColorBrush(Color.Parse("#525463"));
            resources["MutedFgBrush"]     = new ImmutableSolidColorBrush(Color.Parse("#737586"));
        }

        // 独立子窗口玻璃分层画刷与镜面高光边（供 WindowChromeStyles 与全部子窗口共享）
        resources["ChildWindowGlassTintBrush"] = ParseBrush(
            effectivePalette.ChildWindowGlassTintHex,
            effectiveDark ? "#A4181922" : "#8AF4F5F8");
        resources["ChildWindowSidebarBgBrush"] = ParseBrush(
            effectivePalette.ChildWindowSidebarGlassHex,
            effectiveDark ? "#B814151E" : "#9EECEEF3");
        resources["ChildWindowSurfaceBrush"] = ParseBrush(
            effectivePalette.ChildWindowSurfaceGlassHex,
            effectiveDark ? "#96242632" : "#92FFFFFF");
        resources["ChildWindowGlassRimBrush"] = ParseBrush(
            effectivePalette.ChildWindowRimHex,
            effectiveDark ? "#36FFFFFF" : "#96FFFFFF");
        resources["ChildWindowGlassTopHighlightBrush"] = BuildTopSpecularBrush(effectiveDark);

        // 全局同步液态玻璃浮层资源，使主窗内其它 Popup / Flyout 与标签联想窗完全一致
        resources["TagPopupGlassSurfaceColor"]         = ParseColor(effectivePalette.GlassSurfaceBgHex, effectiveDark ? "#761A1B24" : "#54F6F7FA");
        resources["TagPopupGlassRevealColor"]          = ParseColor(effectivePalette.GlassRevealHex, effectiveDark ? "#99FFFFFF" : "#D4FFFFFF");
        resources["TagPopupGlassInnerShadowColor"]     = Color.Parse(effectiveDark ? "#16FFFFFF" : "#24FFFFFF");
        resources["TagPopupGlassHighlightOpacity"]     = effectiveDark ? 0.44 : 0.85;
        resources["TagSuggestionInputBgBrush"]         = ParseBrush(effectivePalette.GlassInputBgHex, effectiveDark ? "#24FFFFFF" : "#80FFFFFF");
        resources["TagSuggestionInputHoverBgBrush"]    = ParseBrush(effectivePalette.GlassInputHoverBgHex, effectiveDark ? "#32FFFFFF" : "#9CFFFFFF");
        resources["TagSuggestionInputFocusBgBrush"]    = ParseBrush(effectivePalette.GlassInputFocusBgHex, effectiveDark ? "#3CFFFFFF" : "#B4FFFFFF");
        resources["TagSuggestionChipBgBrush"]          = ParseBrush(effectivePalette.GlassChipBgHex, effectiveDark ? "#1CFFFFFF" : "#68FFFFFF");
        resources["TagSuggestionChipHoverBgBrush"]     = ParseBrush(effectivePalette.GlassChipHoverBgHex, effectiveDark ? "#34FFFFFF" : "#A2FFFFFF");
        resources["TagSuggestionChipPressedBgBrush"]   = ParseBrush(effectivePalette.GlassChipPressedBgHex, effectiveDark ? "#46FFFFFF" : "#C2FFFFFF");
        resources["TagSuggestionChipBorderBrush"]      = ParseBrush(effectivePalette.GlassChipBorderHex, effectiveDark ? "#2BFFFFFF" : "#2A181C2A");
        resources["TagSuggestionChipHoverBorderBrush"] = ParseBrush(effectivePalette.GlassChipHoverBorderHex, effectiveDark ? "#4DFFFFFF" : "#48181C2A");

        resources["AccentBrush"]        = accentBrush;
        resources["AccentFgBrush"]      = accentFgBrush;
        resources["SelectedBgBrush"]    = selectedBrush;
        resources["ToolbarDropBgBrush"] = dropBgBrush;
        resources["ToolbarDropFgBrush"] = dropFgBrush;

        // 全应用动态主题色滚动条画刷（2B 壁纸主题色胶囊 + 3B 悬停液态玻璃微轨）
        var accentColor = useDynamicAccent
            ? ParseColor(palette!.AccentHex, "#FF6366F1")
            : Color.Parse("#FF6366F1");
        var scrollPalette = BuildScrollBarPalette(accentColor, effectiveDark);
        resources["ScrollBarThumbBrush"]            = new ImmutableSolidColorBrush(scrollPalette.Thumb);
        resources["ScrollBarThumbHoverBrush"]       = new ImmutableSolidColorBrush(scrollPalette.ThumbHover);
        resources["ScrollBarThumbPressedBrush"]     = new ImmutableSolidColorBrush(scrollPalette.ThumbPressed);
        resources["ScrollBarTrackHoverBrush"]       = new ImmutableSolidColorBrush(scrollPalette.TrackHover);
        resources["ScrollBarTrackHoverBorderBrush"] = new ImmutableSolidColorBrush(scrollPalette.TrackHoverBorder);
    }

    internal readonly record struct ScrollBarColorPalette(
        Color Thumb,
        Color ThumbHover,
        Color ThumbPressed,
        Color TrackHover,
        Color TrackHoverBorder);

    internal static ScrollBarColorPalette BuildScrollBarPalette(Color accent, bool effectiveDark)
    {
        var lum = (0.2126 * accent.R + 0.7152 * accent.G + 0.0722 * accent.B) / 255.0;
        Color tuned;
        if (effectiveDark)
        {
            var lift = lum < 0.42 ? Math.Clamp((0.42 - lum) / 0.42 * 0.52, 0.0, 0.52) : 0.08;
            tuned = BlendRgb(accent, Color.FromRgb(238, 240, 255), lift);
            var trackBase = BlendRgb(Color.FromRgb(24, 26, 36), tuned, 0.12);
            return new ScrollBarColorPalette(
                Thumb: Color.FromArgb(0x80, tuned.R, tuned.G, tuned.B),
                ThumbHover: Color.FromArgb(0xC7, tuned.R, tuned.G, tuned.B),
                ThumbPressed: Color.FromArgb(0xF5, tuned.R, tuned.G, tuned.B),
                TrackHover: Color.FromArgb(0x40, trackBase.R, trackBase.G, trackBase.B),
                TrackHoverBorder: Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
        }

        var deepen = lum > 0.62 ? Math.Clamp((lum - 0.62) / 0.38 * 0.48, 0.0, 0.48) : 0.06;
        tuned = BlendRgb(accent, Color.FromRgb(40, 42, 54), deepen);
        var lightTrackBase = BlendRgb(Color.FromRgb(246, 247, 250), tuned, 0.10);
        return new ScrollBarColorPalette(
            Thumb: Color.FromArgb(0x78, tuned.R, tuned.G, tuned.B),
            ThumbHover: Color.FromArgb(0xBF, tuned.R, tuned.G, tuned.B),
            ThumbPressed: Color.FromArgb(0xF2, tuned.R, tuned.G, tuned.B),
            TrackHover: Color.FromArgb(0x5C, lightTrackBase.R, lightTrackBase.G, lightTrackBase.B),
            TrackHoverBorder: Color.FromArgb(0x28, 0x18, 0x1C, 0x2A));
    }

    private static Color BlendRgb(Color from, Color to, double amount)
    {
        var t = Math.Clamp(amount, 0.0, 1.0);
        return Color.FromRgb(
            (byte)Math.Round(from.R + (to.R - from.R) * t),
            (byte)Math.Round(from.G + (to.G - from.G) * t),
            (byte)Math.Round(from.B + (to.B - from.B) * t));
    }

    private static IBrush BuildTopSpecularBrush(bool dark)
    {
        var edge = Color.Parse("#00FFFFFF");
        var peak = Color.Parse(dark ? "#42FFFFFF" : "#CCFFFFFF");
        return new ImmutableLinearGradientBrush(
            new[]
            {
                new ImmutableGradientStop(0.0, edge),
                new ImmutableGradientStop(0.22, peak),
                new ImmutableGradientStop(0.78, peak),
                new ImmutableGradientStop(1.0, edge)
            },
            startPoint: new RelativePoint(0, 0.5, RelativeUnit.Relative),
            endPoint: new RelativePoint(1, 0.5, RelativeUnit.Relative));
    }

    /// <summary>
    /// 应用已保存的壁纸皮肤到主窗口（Blur=0 使用原图直出，Blur&gt;0 使用全比例预模糊缓存），
    /// 运行时通过 Canvas + GPU HighQuality 自适应任意窗口大小。
    /// </summary>
    public static void ApplyBakedSkin(
        Window mainWindow,
        bool isBaseDark,
        DynamicThemePalette palette,
        string? imagePath,
        WallpaperSkinConfig? config = null,
        byte[]? preloadedBytes = null,
        Bitmap? predecodedBitmap = null)
    {
        RegisterMainWindow(mainWindow);
        _activePalette = palette;
        _lastLivePreviewBytes = null;

        Bitmap? loaded = null;
        if (palette.HasWallpaperSkin)
        {
            loaded = predecodedBitmap ?? TryLoadAndDecodeBitmap(preloadedBytes, imagePath);
        }
        else if (predecodedBitmap is not null)
        {
            try { predecodedBitmap.Dispose(); }
            catch (Exception ex) { AppLogger.Warn($"[ThemeSkin] 释放未使用的预解码壁纸失败: {ex.Message}"); }
        }

        ApplyToApplicationAndMainWindow(
            mainWindow,
            isBaseDark,
            palette,
            loaded,
            takeOwnership: true,
            backdropConfig: config,
            applyGpuBlurEffect: false);
    }

    /// <summary>
    /// 可安全在后台线程调用：读取并解码壁纸位图，避免 4K 壁纸阻塞 UI 线程。
    /// </summary>
    public static Bitmap? TryLoadAndDecodeBitmap(byte[]? preloadedBytes, string? imagePath)
    {
        if (Application.Current is null)
            return null;

        if (preloadedBytes is { Length: > 0 })
            return DecodeBitmapFromBytes(preloadedBytes, "已加载字节流");

        if (!string.IsNullOrWhiteSpace(imagePath) && File.Exists(imagePath))
        {
            try
            {
                var bytes = File.ReadAllBytes(imagePath);
                return DecodeBitmapFromBytes(bytes, imagePath);
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"[ThemeSkin] 读取壁纸文件失败 ({imagePath}): {ex.Message}");
            }
        }

        return null;
    }

    /// <summary>
    /// 设置中心编辑过程中的 60fps 实时预览（复用高清预览字节流，不写入磁盘，支持立即取消回滚）。
    /// </summary>
    public static void ApplyLivePreview(
        Window mainWindow,
        bool isBaseDark,
        DynamicThemePalette palette,
        byte[]? previewImageBytes,
        WallpaperSkinConfig? liveConfig)
    {
        RegisterMainWindow(mainWindow);
        _activePalette = palette;

        Bitmap? previewBmp = null;
        if (palette.HasWallpaperSkin)
        {
            if (previewImageBytes is { Length: > 0 })
            {
                if (ReferenceEquals(previewImageBytes, _lastLivePreviewBytes) && _ownedBackdropBitmap is not null)
                {
                    previewBmp = _ownedBackdropBitmap;
                }
                else
                {
                    previewBmp = DecodeBitmapFromBytes(previewImageBytes, "实时预览");
                    _lastLivePreviewBytes = previewBmp is not null ? previewImageBytes : null;
                }
            }
            else if (_ownedBackdropBitmap is not null)
            {
                // 设置刚打开、异步预览图尚在解码时用户立刻切换深浅透叠，复用现有壁纸避免闪烁消失
                previewBmp = _ownedBackdropBitmap;
            }
        }
        else
        {
            _lastLivePreviewBytes = null;
        }

        ApplyToApplicationAndMainWindow(
            mainWindow,
            isBaseDark,
            palette,
            previewBmp,
            takeOwnership: true,
            backdropConfig: liveConfig,
            applyGpuBlurEffect: true);
    }

    /// <summary>
    /// 清除壁纸皮肤并恢复默认纯净浅/深色主题。
    /// </summary>
    public static void ClearWallpaperSkin(Window? mainWindow, bool isBaseDark)
    {
        _lastLivePreviewBytes = null;
        _activeBackdropConfig = null;
        var fallbackPalette = DynamicThemePaletteGenerator.BuildPalette(
            hasWallpaper: false,
            isDarkThemeFallback: isBaseDark,
            toneMode: WallpaperToneMode.Auto,
            averageLuminance: isBaseDark ? 0.2 : 0.85,
            followAccent: false,
            accentHex: null,
            visibility: 0.68);
        _activePalette = fallbackPalette;

        var target = mainWindow ?? (_mainWindowRef is not null && _mainWindowRef.TryGetTarget(out var w) ? w : null);
        if (target is not null)
            ApplyToApplicationAndMainWindow(target, isBaseDark, fallbackPalette, null, takeOwnership: false, backdropConfig: null, applyGpuBlurEffect: false);
        else
            ApplyBaseColors(isBaseDark, fallbackPalette);
    }

    /// <summary>
    /// 当主窗口左下角 ◐ 按钮切换基础浅/深色时，同步刷新主窗与子窗口画刷；
    /// 若当前处于壁纸模式，则联动按最新 WallpaperToneMode 重建深/浅色透叠色板并保持现有壁纸零闪烁。
    /// </summary>
    public static void RefreshAfterBaseThemeToggle(AppSettings settings)
    {
        var dark = !string.Equals(settings.ThemeVariant, "Light", StringComparison.OrdinalIgnoreCase);
        var target = _mainWindowRef is not null && _mainWindowRef.TryGetTarget(out var w) ? w : null;
        if (_activePalette is { HasWallpaperSkin: true } current)
        {
            var cfg = WallpaperSkinConfig.FromSettings(settings);
            var effectiveTone = cfg.ToneMode == WallpaperToneMode.Auto
                ? (dark ? WallpaperToneMode.Dark : WallpaperToneMode.Light)
                : cfg.ToneMode;
            var accentHex = !string.IsNullOrWhiteSpace(cfg.AccentHex) ? cfg.AccentHex : current.AccentHex;
            var nextPalette = DynamicThemePaletteGenerator.BuildPalette(
                hasWallpaper: true,
                isDarkThemeFallback: dark,
                toneMode: effectiveTone,
                averageLuminance: dark ? 0.25 : 0.80,
                followAccent: cfg.FollowAccent,
                accentHex: accentHex,
                visibility: cfg.Visibility);

            _activePalette = nextPalette;
            var updatedConfig = (_activeBackdropConfig ?? cfg) with { ToneMode = effectiveTone };
            if (target is not null && _ownedBackdropBitmap is not null)
            {
                ApplyToApplicationAndMainWindow(
                    target,
                    isBaseDark: dark,
                    nextPalette,
                    backdropBitmap: _ownedBackdropBitmap,
                    takeOwnership: true,
                    backdropConfig: updatedConfig,
                    applyGpuBlurEffect: false);
            }
            else
            {
                ApplyBaseColors(dark, nextPalette);
            }
            return;
        }

        ClearWallpaperSkin(target, dark);
    }

    private static void ApplyToApplicationAndMainWindow(
        Window mainWindow,
        bool isBaseDark,
        DynamicThemePalette palette,
        Bitmap? backdropBitmap,
        bool takeOwnership,
        WallpaperSkinConfig? backdropConfig,
        bool applyGpuBlurEffect)
    {
        // 1. 全应用资源（差量跳过，避免滑块拖动触发全树广播）
        ApplyBaseColors(isBaseDark, palette);

        var hasActiveBackdrop = palette.HasWallpaperSkin && backdropBitmap is not null;

        // 2. 主窗口专属资源（仅在配色结构实质变化时才改写主窗口资源，可见度滑块只改 Scrim 不触发全树重算）
        var mainSig = hasActiveBackdrop
            ? string.Join('|',
                palette.IsLightTone ? "L" : "D",
                palette.AccentHex,
                palette.AccentHoverHex,
                palette.AccentForegroundHex,
                palette.SelectionBgHex,
                palette.WorkspaceCanvasBgHex,
                palette.WorkspaceSidebarBgHex,
                palette.WorkspaceSurfaceBgHex,
                palette.WorkspaceFooterBgHex,
                palette.WorkspaceInputBgHex,
                palette.WorkspaceLineHex,
                palette.WorkspaceTextHex,
                palette.WorkspaceMutedHex,
                palette.WorkspaceHoverBgHex,
                palette.GlassSurfaceBgHex,
                palette.GlassChipBgHex)
            : "OFF";

        var sameMainWin = _styledMainWindowRef is not null
            && _styledMainWindowRef.TryGetTarget(out var prevStyledWin)
            && ReferenceEquals(prevStyledWin, mainWindow);

        if (!sameMainWin ||
            !string.Equals(_appliedMainPaletteSignature, mainSig, StringComparison.Ordinal) ||
            _appliedMainHasBackdrop != hasActiveBackdrop)
        {
            _styledMainWindowRef = new WeakReference<Window>(mainWindow);
            _appliedMainPaletteSignature = mainSig;
            _appliedMainHasBackdrop = hasActiveBackdrop;

            var winRes = mainWindow.Resources;
            if (hasActiveBackdrop)
            {
                var targetVariant = palette.IsLightTone ? ThemeVariant.Light : ThemeVariant.Dark;
                if (mainWindow.RequestedThemeVariant != targetVariant)
                    mainWindow.RequestedThemeVariant = targetVariant;

                winRes["MainWindowOpaqueBackingBrush"] = new ImmutableSolidColorBrush(Color.Parse(palette.IsLightTone ? "#FFF6F6F7" : "#FF19191C"));
                winRes["WorkspaceCanvasBrush"]         = ParseBrush(palette.WorkspaceCanvasBgHex, "#6019191C");
                winRes["WorkspaceSidebarBrush"]        = ParseBrush(palette.WorkspaceSidebarBgHex, "#9419191C");
                winRes["WorkspaceSurfaceBrush"]        = ParseBrush(palette.WorkspaceSurfaceBgHex, "#A424242C");
                winRes["WorkspaceFooterBrush"]         = ParseBrush(palette.WorkspaceFooterBgHex, "#BA19191C");
                winRes["WorkspaceInputBgBrush"]        = ParseBrush(palette.WorkspaceInputBgHex, "#22FFFFFF");
                winRes["WorkspaceLineBrush"]           = ParseBrush(palette.WorkspaceLineHex, "#22FFFFFF");
                winRes["WorkspaceTextBrush"]           = ParseBrush(palette.WorkspaceTextHex, "#FFF3F3F7");
                winRes["WorkspaceMutedBrush"]          = ParseBrush(palette.WorkspaceMutedHex, "#B8EBECF5");
                winRes["WorkspaceHoverBrush"]          = ParseBrush(palette.WorkspaceHoverBgHex, "#1EFFFFFF");
                winRes["WorkspaceAccentBrush"]         = ParseBrush(palette.AccentHex, "#FF7671C5");
                winRes["WorkspaceSelectionBrush"]      = ParseBrush(palette.SelectionBgHex, "#487671C5");
                winRes["WorkspaceBrandBrush"]          = ParseBrush(palette.AccentHex, "#FF7671C5");
                winRes["WorkspaceButtonBrush"]         = ParseBrush(palette.AccentHex, "#FF7671C5");
                winRes["WorkspaceButtonHoverBrush"]    = ParseBrush(palette.AccentHoverHex, "#FF6B60CE");
                winRes["WorkspaceButtonFgBrush"]       = ParseBrush(palette.AccentForegroundHex, "#FFFFFFFF");
                winRes["WorkspaceNavActiveBgBrush"]    = ParseBrush(palette.AccentHex, "#FF7671C5");
                winRes["WorkspaceNavActiveFgBrush"]    = ParseBrush(palette.AccentForegroundHex, "#FFFFFFFF");

                // 同步覆写主窗域内的 Surface / Input / Ctrl / Secondary 等键，
                // 彻底避免“浅色基础主题 + 深色壁纸”时搜索范围按钮与文件夹卡片出现白底白字
                winRes["AppFgBrush"]       = ParseBrush(palette.WorkspaceTextHex, "#FFF3F3F7");
                winRes["HoverBgBrush"]     = ParseBrush(palette.WorkspaceHoverBgHex, "#1EFFFFFF");
                winRes["SelectedBgBrush"]  = ParseBrush(palette.SelectionBgHex, "#487671C5");
                winRes["InputBgBrush"]     = ParseBrush(palette.WorkspaceInputBgHex, palette.IsLightTone ? "#D8FFFFFF" : "#26FFFFFF");
                winRes["SurfaceBrush"]     = new ImmutableSolidColorBrush(Color.Parse(palette.IsLightTone ? "#F4FFFFFF" : "#EE22242E"));
                winRes["CtrlBgBrush"]      = new ImmutableSolidColorBrush(Color.Parse(palette.IsLightTone ? "#E6EEEEF4" : "#D9323442"));
                winRes["CtrlFgBrush"]      = ParseBrush(palette.WorkspaceTextHex, "#FFF3F3F7");
                winRes["CtrlHoverBgBrush"] = new ImmutableSolidColorBrush(Color.Parse(palette.IsLightTone ? "#F5E2E4EC" : "#E6434556"));
                winRes["CtrlBorderBrush"]  = ParseBrush(palette.WorkspaceLineHex, palette.IsLightTone ? "#26141620" : "#2EFFFFFF");
                winRes["SecondaryFgBrush"] = new ImmutableSolidColorBrush(Color.Parse(palette.IsLightTone ? "#FF4A4D5A" : "#FFD0D2DE"));
                winRes["MutedFgBrush"]     = new ImmutableSolidColorBrush(Color.Parse(palette.IsLightTone ? "#FF686B78" : "#FFA8AAB8"));

                // 同步液态玻璃浮层与内部半透芯片色调，自动跟随壁纸主题主色与明暗透叠基调
                winRes["TagPopupGlassSurfaceColor"]         = ParseColor(palette.GlassSurfaceBgHex, palette.IsLightTone ? "#56F6F7FA" : "#7A1A1B24");
                winRes["TagPopupGlassRevealColor"]          = ParseColor(palette.GlassRevealHex, palette.IsLightTone ? "#D8FFFFFF" : "#9EFFFFFF");
                winRes["TagPopupGlassInnerShadowColor"]     = Color.Parse(palette.IsLightTone ? "#24FFFFFF" : "#16FFFFFF");
                winRes["TagPopupGlassHighlightOpacity"]     = palette.IsLightTone ? 0.85 : 0.44;
                winRes["TagSuggestionInputBgBrush"]         = ParseBrush(palette.GlassInputBgHex, palette.IsLightTone ? "#88FFFFFF" : "#24FFFFFF");
                winRes["TagSuggestionInputHoverBgBrush"]    = ParseBrush(palette.GlassInputHoverBgHex, palette.IsLightTone ? "#A4FFFFFF" : "#32FFFFFF");
                winRes["TagSuggestionInputFocusBgBrush"]    = ParseBrush(palette.GlassInputFocusBgHex, palette.IsLightTone ? "#BEFFFFFF" : "#3CFFFFFF");
                winRes["TagSuggestionChipBgBrush"]          = ParseBrush(palette.GlassChipBgHex, palette.IsLightTone ? "#70FFFFFF" : "#1DFFFFFF");
                winRes["TagSuggestionChipHoverBgBrush"]     = ParseBrush(palette.GlassChipHoverBgHex, palette.IsLightTone ? "#A6FFFFFF" : "#36FFFFFF");
                winRes["TagSuggestionChipPressedBgBrush"]   = ParseBrush(palette.GlassChipPressedBgHex, palette.IsLightTone ? "#C6FFFFFF" : "#48FFFFFF");
                winRes["TagSuggestionChipBorderBrush"]      = ParseBrush(palette.GlassChipBorderHex, palette.IsLightTone ? "#28181C2A" : "#2EFFFFFF");
                winRes["TagSuggestionChipHoverBorderBrush"] = ParseBrush(palette.GlassChipHoverBorderHex, palette.IsLightTone ? "#48181C2A" : "#4EFFFFFF");
            }
            else
            {
                if (mainWindow.RequestedThemeVariant != ThemeVariant.Default)
                    mainWindow.RequestedThemeVariant = ThemeVariant.Default;
                foreach (var key in MainWindowOverrideKeys)
                    winRes.Remove(key);
            }
        }

        // 3. 更新主窗口底层全窗壁纸节点与实时几何排版
        var host = mainWindow.FindControl<Panel>("WallpaperBackdropHost");
        var img = mainWindow.FindControl<Image>("WallpaperBackdropImage");
        var scrim = mainWindow.FindControl<Border>("WallpaperBackdropScrim");

        var previousOwned = _ownedBackdropBitmap;
        _ownedBackdropBitmap = takeOwnership ? backdropBitmap : null;
        _activeBackdropConfig = hasActiveBackdrop ? backdropConfig : null;

        if (host is not null && img is not null && scrim is not null)
        {
            EnsureHostSizeListenerAttached(mainWindow, host, img);

            if (hasActiveBackdrop)
            {
                if (!ReferenceEquals(img.Source, backdropBitmap))
                    img.Source = backdropBitmap;

                RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);
                UpdateBackdropImageLayout(mainWindow, host, img, backdropBitmap!, backdropConfig);

                if (applyGpuBlurEffect && backdropConfig is { BlurRadius: > 0.1 })
                {
                    var blurR = WallpaperBlurMath.ComputeLiveBlurEffectRadius(backdropConfig.BlurRadius);
                    if (img.Effect is not BlurEffect existing || Math.Abs(existing.Radius - blurR) > 0.25)
                        img.Effect = new BlurEffect { Radius = blurR };
                }
                else if (img.Effect is not null)
                {
                    img.Effect = null;
                }

                scrim.Background = ParseBrush(palette.ScrimBgHex, "#6619191C");
                if (!host.IsVisible)
                    host.IsVisible = true;
            }
            else
            {
                img.Source = null;
                img.RenderTransform = null;
                img.Effect = null;
                scrim.Background = Brushes.Transparent;
                if (host.IsVisible)
                    host.IsVisible = false;
            }
        }

        if (previousOwned is not null && !ReferenceEquals(previousOwned, backdropBitmap))
        {
            Dispatcher.UIThread.Post(() =>
            {
                try { previousOwned.Dispose(); }
                catch (Exception ex) { AppLogger.Warn($"[ThemeSkin] 释放旧壁纸位图失败: {ex.Message}"); }
            }, DispatcherPriority.Background);
        }

        // 主窗口主题/壁纸变化后异步刷新 Win10 玻璃子窗口共享后景模糊纹理（无子窗打开时零开销跳过）
        Win10BackdropBlurService.NotifyMainWindowVisualChanged();
    }

    private static void EnsureHostSizeListenerAttached(Window mainWindow, Panel host, Image img)
    {
        if (_attachedHostRef is not null && _attachedHostRef.TryGetTarget(out var prevHost) && ReferenceEquals(prevHost, host))
            return;

        _attachedHostRef = new WeakReference<Panel>(host);
        host.SizeChanged += (_, _) =>
        {
            if (!host.IsVisible || _ownedBackdropBitmap is not { } bmp)
                return;
            UpdateBackdropImageLayout(mainWindow, host, img, bmp, _activeBackdropConfig);
        };
    }

    private static void UpdateBackdropImageLayout(
        Window mainWindow,
        Panel host,
        Image img,
        Bitmap bitmap,
        WallpaperSkinConfig? config)
    {
        var viewW = host.Bounds.Width > 1
            ? host.Bounds.Width
            : (mainWindow.ClientSize.Width > 1 ? mainWindow.ClientSize.Width : Math.Max(400, mainWindow.Width));
        var viewH = host.Bounds.Height > 1
            ? host.Bounds.Height
            : (mainWindow.ClientSize.Height > 1 ? mainWindow.ClientSize.Height : Math.Max(300, mainWindow.Height));

        if (bitmap.PixelSize.Width <= 0 || bitmap.PixelSize.Height <= 0 || viewW <= 1 || viewH <= 1)
            return;

        var zoom = config is not null ? Math.Clamp(config.Zoom, 1.0, 2.6) : 1.0;
        var offsetXPercent = config?.OffsetXPercent ?? 0.0;
        var offsetYPercent = config?.OffsetYPercent ?? 0.0;

        var srcRatio = (double)bitmap.PixelSize.Width / bitmap.PixelSize.Height;
        var dstRatio = viewW / viewH;
        double baseW, baseH;
        if (srcRatio > dstRatio)
        {
            baseH = viewH;
            baseW = viewH * srcRatio;
        }
        else
        {
            baseW = viewW;
            baseH = viewW / srcRatio;
        }

        var drawW = baseW * zoom;
        var drawH = baseH * zoom;
        var maxTx = Math.Max(0, (drawW - viewW) * 0.5);
        var maxTy = Math.Max(0, (drawH - viewH) * 0.5);
        var tx = Math.Clamp(offsetXPercent / 100.0 * viewW, -maxTx, maxTx);
        var ty = Math.Clamp(offsetYPercent / 100.0 * viewH, -maxTy, maxTy);
        var left = (viewW - drawW) * 0.5 + tx;
        var top = (viewH - drawH) * 0.5 + ty;

        if (img.Parent is Canvas)
        {
            img.Width = drawW;
            img.Height = drawH;
            Canvas.SetLeft(img, left);
            Canvas.SetTop(img, top);
            img.RenderTransform = null;
        }
        else
        {
            img.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
            img.RenderTransform = new TransformGroup
            {
                Children =
                {
                    new ScaleTransform(zoom, zoom),
                    new TranslateTransform(tx, ty)
                }
            };
        }
    }

    private static Bitmap? DecodeBitmapFromBytes(byte[] bytes, string sourceLabel)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            return new Bitmap(ms);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[ThemeSkin] 解码壁纸位图失败 ({sourceLabel}): {ex.Message}");
            return null;
        }
    }

    private static readonly string[] MainWindowOverrideKeys =
    [
        "MainWindowOpaqueBackingBrush",
        "WorkspaceCanvasBrush",
        "WorkspaceSidebarBrush",
        "WorkspaceSurfaceBrush",
        "WorkspaceFooterBrush",
        "WorkspaceInputBgBrush",
        "WorkspaceLineBrush",
        "WorkspaceTextBrush",
        "WorkspaceMutedBrush",
        "WorkspaceHoverBrush",
        "WorkspaceAccentBrush",
        "WorkspaceSelectionBrush",
        "WorkspaceBrandBrush",
        "WorkspaceButtonBrush",
        "WorkspaceButtonHoverBrush",
        "WorkspaceButtonFgBrush",
        "WorkspaceNavActiveBgBrush",
        "WorkspaceNavActiveFgBrush",
        "AppFgBrush",
        "HoverBgBrush",
        "SelectedBgBrush",
        "InputBgBrush",
        "SurfaceBrush",
        "CtrlBgBrush",
        "CtrlFgBrush",
        "CtrlHoverBgBrush",
        "CtrlBorderBrush",
        "SecondaryFgBrush",
        "MutedFgBrush",
        "TagPopupGlassSurfaceColor",
        "TagPopupGlassRevealColor",
        "TagPopupGlassInnerShadowColor",
        "TagPopupGlassHighlightOpacity",
        "TagSuggestionInputBgBrush",
        "TagSuggestionInputHoverBgBrush",
        "TagSuggestionInputFocusBgBrush",
        "TagSuggestionChipBgBrush",
        "TagSuggestionChipHoverBgBrush",
        "TagSuggestionChipPressedBgBrush",
        "TagSuggestionChipBorderBrush",
        "TagSuggestionChipHoverBorderBrush"
    ];

    private static Color ParseColor(string hex, string fallbackHex)
    {
        try { return Color.Parse(hex); }
        catch { return Color.Parse(fallbackHex); }
    }

    private static IBrush ParseBrush(string hex, string fallbackHex)
    {
        try { return new ImmutableSolidColorBrush(Color.Parse(hex)); }
        catch { return new ImmutableSolidColorBrush(Color.Parse(fallbackHex)); }
    }
}
