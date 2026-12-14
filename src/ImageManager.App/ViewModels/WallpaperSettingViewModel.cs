using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.ViewModels;

public sealed partial class WallpaperColorSwatchItem : ObservableObject
{
    public string Hex { get; }
    public string Label { get; }
    public bool IsExtracted { get; }
    public IBrush SwatchBrush { get; }

    [ObservableProperty] private bool _isSelected;

    public WallpaperColorSwatchItem(string hex, string label, bool isExtracted)
    {
        Hex = hex;
        Label = label;
        IsExtracted = isExtracted;
        SwatchBrush = ParseBrush(hex);
    }

    private static IBrush ParseBrush(string hex)
    {
        // ImmutableSolidColorBrush 无线程亲和性，防止二次打开设置中心时被 Avalonia 合成线程拒绝访问
        try { return new ImmutableSolidColorBrush(Color.Parse(hex)); }
        catch { return new ImmutableSolidColorBrush(Color.Parse("#6761C5")); }
    }
}

public partial class WallpaperSettingViewModel : ViewModelBase, IDisposable
{
    private readonly AppSettings _data;
    private readonly Action _onApply;
    private readonly Func<Task>? _onApplyAsync;
    private readonly IWallpaperSkinService? _skinService;
    private readonly string? _cacheDirectory;
    private readonly Action<WallpaperSkinConfig, WallpaperAnalysisResult?, byte[]?>? _onLivePreview;
    private readonly Func<(double Width, double Height)>? _getReferenceViewport;

    private CancellationTokenSource? _loadCts;
    private WallpaperAnalysisResult? _lastAnalysis;
    private byte[]? _previewBytes;
    private bool _suppressLivePreview;
    private bool _syncingOpacity;
    private bool _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWallpaper))]
    private string _wallpaperPath = string.Empty;

    [ObservableProperty] private int _stretchIndex;
    [ObservableProperty] private int _alignmentIndex;
    [ObservableProperty] private double _opacity = 0.68;
    [ObservableProperty] private string _opacityText = "0.68";
    [ObservableProperty] private double _visibilityPercent = 68.0;
    [ObservableProperty] private string _visibilityText = "68%";
    [ObservableProperty] private double _zoom = 1.0;
    [ObservableProperty] private string _zoomText = "1.00x";
    [ObservableProperty] private double _offsetXPercent;
    [ObservableProperty] private double _offsetYPercent;
    [ObservableProperty] private double _blurRadius = 3.0;
    [ObservableProperty] private string _blurText = "3 px";
    [ObservableProperty] private bool _followAccent = true;
    [ObservableProperty] private string? _selectedAccentHex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAutoTone))]
    [NotifyPropertyChangedFor(nameof(IsDarkTone))]
    [NotifyPropertyChangedFor(nameof(IsLightTone))]
    private int _toneModeIndex;

    [ObservableProperty] private byte[]? _previewData;
    [ObservableProperty] private Bitmap? _previewBitmap;
    [ObservableProperty] private bool _isAnalyzing;
    [ObservableProperty] private bool _isBaking;
    [ObservableProperty] private string _analysisSummaryText = "未设置壁纸，当前使用默认主题色。";

    public ObservableCollection<WallpaperColorSwatchItem> ExtractedSwatches { get; } = new();
    public IReadOnlyList<WallpaperColorSwatchItem> ClassicSwatches { get; }

    public string[] StretchModes { get; } = { "Uniform", "UniformToFill", "Fill", "None" };
    public string[] Alignments { get; } = { "Center", "TopLeft", "TopRight", "BottomLeft", "BottomRight" };

    public bool HasWallpaper => !string.IsNullOrWhiteSpace(WallpaperPath);
    public bool HasExtractedSwatches => ExtractedSwatches.Count > 0;
    public bool IsAutoTone => ToneModeIndex == 0;
    public bool IsDarkTone => ToneModeIndex == 1;
    public bool IsLightTone => ToneModeIndex == 2;
    public bool HasLivePreviewed { get; private set; }
    internal bool IsInitializing { get; private set; }
    public WallpaperAnalysisResult? LastAnalysis => _lastAnalysis;
    public byte[]? CachedDisplayBytes => _previewBytes;

    public WallpaperSettingViewModel(
        AppSettings data,
        Action onApply,
        IWallpaperSkinService? skinService = null,
        string? cacheDirectory = null,
        Action<WallpaperSkinConfig, WallpaperAnalysisResult?, byte[]?>? onLivePreview = null,
        Func<Task>? onApplyAsync = null,
        Func<(double Width, double Height)>? getReferenceViewport = null)
    {
        _data = data;
        _onApply = onApply;
        _onApplyAsync = onApplyAsync;
        _skinService = skinService;
        _cacheDirectory = cacheDirectory;
        _onLivePreview = onLivePreview;
        _getReferenceViewport = getReferenceViewport;

        ClassicSwatches =
        [
            new WallpaperColorSwatchItem(DynamicThemePaletteGenerator.ClassicAccentSwatches[0], "经典靛紫", false),
            new WallpaperColorSwatchItem(DynamicThemePaletteGenerator.ClassicAccentSwatches[1], "经典绯红", false),
            new WallpaperColorSwatchItem(DynamicThemePaletteGenerator.ClassicAccentSwatches[2], "经典晴蓝", false)
        ];

        _suppressLivePreview = true;
        IsInitializing = true;
        try
        {
            var cfg = WallpaperSkinConfig.FromSettings(data);
            WallpaperPath = cfg.SourcePath;
            Zoom = cfg.Zoom;
            OffsetXPercent = cfg.OffsetXPercent;
            OffsetYPercent = cfg.OffsetYPercent;
            Opacity = cfg.Visibility;
            VisibilityPercent = Math.Round(cfg.Visibility * 100.0);
            BlurRadius = cfg.BlurRadius;
            FollowAccent = cfg.FollowAccent;
            SelectedAccentHex = cfg.AccentHex;
            ToneModeIndex = (int)cfg.ToneMode;

            StretchIndex = (data.WallpaperStretch ?? "UniformToFill") switch
            {
                "UniformToFill" => 1, "Fill" => 2, "None" => 3, _ => 0
            };
            AlignmentIndex = (data.WallpaperAlignment ?? "Center") switch
            {
                "TopLeft" => 1, "TopRight" => 2, "BottomLeft" => 3, "BottomRight" => 4, _ => 0
            };

            SyncSwatchSelections();
            UpdateAnalysisSummaryText();
        }
        finally
        {
            _suppressLivePreview = false;
            IsInitializing = false;
        }
    }

    public WallpaperToneMode CurrentToneMode => (WallpaperToneMode)Math.Clamp(ToneModeIndex, 0, 2);

    /// <summary>
    /// 解析当前壁纸透叠实际生效的浅/深色基调（手动优先，自动模式取壁纸分析亮度，未分析完时回退传入基调）。
    /// </summary>
    public bool ResolveEffectiveIsLightTone(bool fallbackIsLight)
    {
        return CurrentToneMode switch
        {
            WallpaperToneMode.Light => true,
            WallpaperToneMode.Dark => false,
            _ => _lastAnalysis?.RecommendedLightTone ?? fallbackIsLight
        };
    }

    public WallpaperSkinConfig BuildCurrentConfig() => new(
        SourcePath: WallpaperPath?.Trim() ?? string.Empty,
        Zoom: Math.Clamp(Zoom, 1.0, 2.6),
        OffsetXPercent: Math.Clamp(OffsetXPercent, -60.0, 60.0),
        OffsetYPercent: Math.Clamp(OffsetYPercent, -60.0, 60.0),
        Visibility: Math.Clamp(Opacity, 0.10, 0.95),
        BlurRadius: Math.Clamp(BlurRadius, 0.0, 24.0),
        FollowAccent: FollowAccent,
        AccentHex: string.IsNullOrWhiteSpace(SelectedAccentHex) ? null : SelectedAccentHex.Trim(),
        ToneMode: CurrentToneMode,
        AverageLuminance: _lastAnalysis?.AverageLuminance
            ?? (string.Equals(_data.WallpaperPath?.Trim(), WallpaperPath?.Trim(), StringComparison.OrdinalIgnoreCase)
                && double.IsFinite(_data.WallpaperAverageLuminance)
                && _data.WallpaperAverageLuminance is >= 0.0 and <= 1.0
                    ? _data.WallpaperAverageLuminance
                    : null));

    /// <summary>打开设置中心时异步加载已保存壁纸的轻量预览与取色结果（不触发脏状态或实时预览覆盖）。</summary>
    public Task InitializePreviewAsync()
    {
        if (!HasWallpaper || !File.Exists(WallpaperPath))
            return Task.CompletedTask;
        return LoadWallpaperFileAsync(WallpaperPath, isUserSelection: false);
    }

    /// <summary>兼容旧同步调用入口（在 UI 线程安全启动异步加载）。</summary>
    public void LoadPreview(string path) => _ = RunLoadPreviewOnUiAsync(path);

    private async Task RunLoadPreviewOnUiAsync(string path)
    {
        try
        {
            await LoadWallpaperFileAsync(path, isUserSelection: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error($"[WallpaperSetting] LoadPreview 异常: {ex}");
        }
    }

    /// <summary>加载新壁纸并执行高清原比例显示数据准备 + 智能取色分析。</summary>
    public async Task LoadWallpaperFileAsync(string path, bool isUserSelection = true)
    {
        if (_disposed || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;

        if (isUserSelection)
        {
            _suppressLivePreview = true;
            try
            {
                if (!string.Equals(WallpaperPath?.Trim(), path.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    _lastAnalysis = null;
                    OnPropertyChanged(nameof(LastAnalysis));
                }
                WallpaperPath = path;
                Zoom = 1.0;
                OffsetXPercent = 0.0;
                OffsetYPercent = 0.0;
            }
            finally
            {
                _suppressLivePreview = false;
            }
        }

        IsAnalyzing = true;
        try
        {
            byte[]? bytes;
            WallpaperAnalysisResult? analysis = null;

            if (_skinService is not null)
            {
                var displayTask = _skinService.LoadDisplayImageBytesAsync(path, 4096, ct);
                var analyzeTask = _skinService.AnalyzeImageAsync(path, CurrentToneMode, ct);
                await Task.WhenAll(displayTask, analyzeTask);
                bytes = displayTask.Result;
                analysis = analyzeTask.Result;
            }
            else
            {
                bytes = await Task.Run(() => File.ReadAllBytes(path), ct);
            }

            if (ct.IsCancellationRequested || _disposed)
                return;

            Bitmap? decodedPreview = null;
            if (bytes is { Length: > 0 } && Application.Current is not null)
            {
                decodedPreview = await Task.Run(() => DecodePreviewBitmap(bytes), ct);
                if (ct.IsCancellationRequested || _disposed)
                {
                    decodedPreview?.Dispose();
                    return;
                }
            }

            var prevInit = IsInitializing;
            var prevSuppress = _suppressLivePreview;
            if (!isUserSelection)
                IsInitializing = true;
            _suppressLivePreview = true;

            try
            {
                _lastAnalysis = analysis;
                OnPropertyChanged(nameof(LastAnalysis));
                _previewBytes = bytes;
                PreviewData = bytes;
                ReplacePreviewBitmap(decodedPreview);

                ExtractedSwatches.Clear();
                if (analysis is not null)
                {
                    for (var i = 0; i < analysis.ExtractedColors.Count; i++)
                        ExtractedSwatches.Add(new WallpaperColorSwatchItem(analysis.ExtractedColors[i], $"提取主色 {i + 1}", true));
                }
                OnPropertyChanged(nameof(HasExtractedSwatches));

                if (analysis is not null && (isUserSelection || string.IsNullOrWhiteSpace(SelectedAccentHex)))
                    SelectedAccentHex = analysis.PrimaryAccentHex;

                SyncSwatchSelections();
                UpdateAnalysisSummaryText();
            }
            finally
            {
                if (!isUserSelection)
                    IsInitializing = prevInit;
                _suppressLivePreview = prevSuppress;
            }

            if (isUserSelection)
                EmitLivePreview();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Warn($"[WallpaperSetting] 加载壁纸预览或分析失败 ({path}): {ex.Message}");
            AnalysisSummaryText = $"读取壁纸失败：{ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
                IsAnalyzing = false;
        }
    }

    partial void OnOpacityChanged(double value)
    {
        var clamped = Math.Clamp(value, 0.10, 0.95);
        OpacityText = clamped.ToString("0.00");
        if (!_syncingOpacity)
        {
            _syncingOpacity = true;
            try
            {
                VisibilityPercent = Math.Round(clamped * 100.0);
                VisibilityText = $"{VisibilityPercent:0}%";
            }
            finally { _syncingOpacity = false; }
        }
        EmitLivePreview();
    }

    partial void OnVisibilityPercentChanged(double value)
    {
        var clamped = Math.Clamp(Math.Round(value), 10.0, 95.0);
        VisibilityText = $"{clamped:0}%";
        if (!_syncingOpacity)
        {
            _syncingOpacity = true;
            try { Opacity = Math.Round(clamped / 100.0, 2); }
            finally { _syncingOpacity = false; }
        }
        EmitLivePreview();
    }

    partial void OnZoomChanged(double value)
    {
        ZoomText = $"{Math.Clamp(value, 1.0, 2.6):0.00}x";
        EmitLivePreview();
    }

    partial void OnOffsetXPercentChanged(double value) => EmitLivePreview();
    partial void OnOffsetYPercentChanged(double value) => EmitLivePreview();

    partial void OnBlurRadiusChanged(double value)
    {
        BlurText = $"{Math.Round(Math.Clamp(value, 0.0, 24.0)):0} px";
        EmitLivePreview();
    }

    partial void OnFollowAccentChanged(bool value)
    {
        UpdateAnalysisSummaryText();
        EmitLivePreview();
    }

    partial void OnSelectedAccentHexChanged(string? value)
    {
        SyncSwatchSelections();
        UpdateAnalysisSummaryText();
        EmitLivePreview();
    }

    partial void OnToneModeIndexChanged(int value)
    {
        UpdateAnalysisSummaryText();
        EmitLivePreview();
    }

    [RelayCommand]
    private void SelectSwatch(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return;
        if (!FollowAccent)
            FollowAccent = true;
        SelectedAccentHex = hex;
    }

    [RelayCommand]
    private void SelectToneMode(string? modeIndexStr)
    {
        if (int.TryParse(modeIndexStr, out var idx))
            ToneModeIndex = Math.Clamp(idx, 0, 2);
    }

    [RelayCommand]
    private void ResetPosition()
    {
        _suppressLivePreview = true;
        try
        {
            Zoom = 1.0;
            OffsetXPercent = 0.0;
            OffsetYPercent = 0.0;
        }
        finally
        {
            _suppressLivePreview = false;
        }
        EmitLivePreview();
    }

    [RelayCommand]
    private void ClearWallpaper()
    {
        _loadCts?.Cancel();
        _suppressLivePreview = true;
        try
        {
            WallpaperPath = string.Empty;
            _previewBytes = null;
            _lastAnalysis = null;
            PreviewData = null;
            ReplacePreviewBitmap(null);
            ExtractedSwatches.Clear();
            OnPropertyChanged(nameof(HasExtractedSwatches));
            SelectedAccentHex = null;
            Zoom = 1.0;
            OffsetXPercent = 0.0;
            OffsetYPercent = 0.0;
            SyncSwatchSelections();
            UpdateAnalysisSummaryText();
        }
        finally
        {
            _suppressLivePreview = false;
        }
        EmitLivePreview();
    }

    [RelayCommand]
    private void Save()
    {
        WriteSettingsToModel();
        if (!HasWallpaper)
            _data.WallpaperBakedPath = string.Empty;
        _onApply();
    }

    public async Task SaveAndBakeAsync(CancellationToken ct = default)
    {
        WriteSettingsToModel();

        if (HasWallpaper && BlurRadius > 0.1 && _skinService is not null && !string.IsNullOrWhiteSpace(_cacheDirectory))
        {
            IsBaking = true;
            try
            {
                var (refW, refH) = _getReferenceViewport?.Invoke()
                    ?? (WallpaperBlurMath.DefaultReferenceViewportWidth, WallpaperBlurMath.DefaultReferenceViewportHeight);
                var baked = await _skinService.BakeWallpaperAsync(
                    BuildCurrentConfig(),
                    _cacheDirectory,
                    referenceViewportWidth: refW,
                    referenceViewportHeight: refH,
                    ct: ct);
                _data.WallpaperBakedPath = baked ?? string.Empty;
            }
            finally
            {
                IsBaking = false;
            }
        }
        else
        {
            _data.WallpaperBakedPath = string.Empty;
            CleanupStaleBlurCacheFiles();
        }

        _onApply();
        if (_onApplyAsync is not null)
            await _onApplyAsync();
    }

    private void CleanupStaleBlurCacheFiles()
    {
        if (string.IsNullOrWhiteSpace(_cacheDirectory))
            return;

        string[] candidates = ["wallpaper_skin_blurred.webp", "wallpaper_skin_blurred.png", "wallpaper_skin_baked.jpg"];
        foreach (var fileName in candidates)
        {
            var path = Path.Combine(_cacheDirectory, fileName);
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"[WallpaperSetting] 清理旧壁纸缓存文件失败 ({path}): {ex.Message}");
            }
        }
    }

    private void WriteSettingsToModel()
    {
        var cfg = BuildCurrentConfig();
        var sourceChanged = !string.Equals(_data.WallpaperPath?.Trim(), cfg.SourcePath, StringComparison.OrdinalIgnoreCase);
        _data.WallpaperPath = cfg.SourcePath;
        _data.WallpaperStretch = StretchModes[Math.Clamp(StretchIndex, 0, StretchModes.Length - 1)];
        _data.WallpaperAlignment = Alignments[Math.Clamp(AlignmentIndex, 0, Alignments.Length - 1)];
        _data.WallpaperOpacity = cfg.Visibility;
        _data.WallpaperZoom = cfg.Zoom;
        _data.WallpaperOffsetX = cfg.OffsetXPercent;
        _data.WallpaperOffsetY = cfg.OffsetYPercent;
        _data.WallpaperBlurRadius = cfg.BlurRadius;
        _data.WallpaperFollowAccent = cfg.FollowAccent;
        _data.WallpaperAccentHex = cfg.AccentHex ?? string.Empty;
        _data.WallpaperToneMode = cfg.ToneMode.ToString();
        if (!HasWallpaper)
            _data.WallpaperAverageLuminance = double.NaN;
        else if (_lastAnalysis is not null)
            _data.WallpaperAverageLuminance = _lastAnalysis.AverageLuminance;
        else if (sourceChanged)
            _data.WallpaperAverageLuminance = double.NaN;
    }

    private void EmitLivePreview()
    {
        if (_suppressLivePreview || IsInitializing || _disposed || _onLivePreview is null)
            return;

        HasLivePreviewed = true;
        _onLivePreview(BuildCurrentConfig(), _lastAnalysis, _previewBytes);
    }

    private static Bitmap? DecodePreviewBitmap(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            return new Bitmap(ms);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[WallpaperSetting] 预览位图解码失败: {ex.Message}");
            return null;
        }
    }

    private void ReplacePreviewBitmap(Bitmap? next)
    {
        var previous = PreviewBitmap;
        PreviewBitmap = next;
        if (previous is not null && !ReferenceEquals(previous, next))
        {
            if (Application.Current is not null)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    try { previous.Dispose(); }
                    catch (Exception ex) { AppLogger.Warn($"[WallpaperSetting] 释放旧预览位图失败: {ex.Message}"); }
                }, DispatcherPriority.Background);
            }
            else
            {
                previous.Dispose();
            }
        }
    }

    private void SyncSwatchSelections()
    {
        var active = SelectedAccentHex;
        foreach (var item in ExtractedSwatches)
            item.IsSelected = !string.IsNullOrWhiteSpace(active)
                && string.Equals(item.Hex, active, StringComparison.OrdinalIgnoreCase);
        foreach (var item in ClassicSwatches)
            item.IsSelected = !string.IsNullOrWhiteSpace(active)
                && string.Equals(item.Hex, active, StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateAnalysisSummaryText()
    {
        if (!HasWallpaper)
        {
            AnalysisSummaryText = "未设置壁纸，当前使用默认主题色。";
            return;
        }

        var cfg = BuildCurrentConfig();
        var avgLum = _lastAnalysis?.AverageLuminance ?? 0.30;
        var palette = DynamicThemePaletteGenerator.BuildPalette(
            hasWallpaper: true,
            isDarkThemeFallback: true,
            toneMode: cfg.ToneMode,
            averageLuminance: avgLum,
            followAccent: cfg.FollowAccent,
            accentHex: cfg.AccentHex,
            visibility: cfg.Visibility);

        var toneDesc = cfg.ToneMode switch
        {
            WallpaperToneMode.Light => "手动浅色透叠",
            WallpaperToneMode.Dark => "手动深色透叠",
            _ => palette.IsLightTone ? "自动匹配浅色透叠" : "自动匹配深色透叠"
        };
        var accentDesc = cfg.FollowAccent
            ? $"主题色 {palette.AccentHex[3..]}（文字对比度 {palette.AccentContrastRatio:0.0}:1）"
            : "已关闭主题色跟随（保持默认靛紫）";
        var countPrefix = ExtractedSwatches.Count > 0 ? $"已提取 {ExtractedSwatches.Count} 个主色 · " : string.Empty;
        AnalysisSummaryText = $"{countPrefix}{toneDesc} · {accentDesc}";
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        ReplacePreviewBitmap(null);
    }
}
