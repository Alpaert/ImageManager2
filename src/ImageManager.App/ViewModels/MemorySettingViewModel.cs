using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ImageManager.App.ViewModels;

public partial class MemorySettingViewModel : ViewModelBase
{
    [ObservableProperty] private string _cachePath =
        Services.StartupCacheConfig.DefaultCacheDirectory;
    [ObservableProperty] private bool _isSaving;
    [ObservableProperty] private string _diskUsageHint = string.Empty;
    [ObservableProperty] private string _deepSeekApiKey = string.Empty;

    // --- 打标模式 ---
    [ObservableProperty] private int _tagMode = 1;  // 0=单模型(PixAI), 1=双模型(WD+PixAI)
    [ObservableProperty] private string _tagModeHint = string.Empty;

    // --- 双模型流水线设置 ---
    [ObservableProperty] private int _ensembleMaxTags = 75;
    [ObservableProperty] private double _pixaiMinConfidence = 0.30;
    [ObservableProperty] private double _artistMatchThreshold = 0.35;
    [ObservableProperty] private bool _enableCharacterRecognition = true;
    [ObservableProperty] private double _characterMatchThreshold = 0.35;
    [ObservableProperty] private int _characterMaxMatches = 1;

    // --- 单模型设置 ---
    [ObservableProperty] private double _singleModelMinConfidence = 0.15;

    // --- 画师识别设置 (Kaloscope 3.0) ---
    private static readonly int[] KaloscopeBatchSizeValues = [1, 2, 4, 8];
    private static readonly int[] KaloscopeGpuMemLimitMbValues = [1024, 1536, 2048, 3072];

    [ObservableProperty] private bool _enableKaloscopeAutoTagIntegration = true;
    [ObservableProperty] private double _kaloscopeArtistSimilarityThreshold = 0.62;
    [ObservableProperty] private double _kaloscopeArtistMarginThreshold = 0.05;
    [ObservableProperty] private bool _kaloscopeEnableBuiltInFallback = true;
    [ObservableProperty] private double _kaloscopeBuiltInProbThreshold = 0.50;
    [ObservableProperty] private int _kaloscopeBatchSize = 4;
    [ObservableProperty] private int _kaloscopeGpuMemLimitMb = 2048;
    [ObservableProperty] private bool _kaloscopeAutoReleaseSessionOnIdle = true;

    public IReadOnlyList<int> KaloscopeBatchSizeOptions => KaloscopeBatchSizeValues;
    public IReadOnlyList<int> KaloscopeGpuMemLimitMbOptions => KaloscopeGpuMemLimitMbValues;

    public int SelectedKaloscopeBatchIndex
    {
        get => FindClosestOptionIndex(KaloscopeBatchSizeValues, KaloscopeBatchSize, defaultIndex: 2);
        set
        {
            if (value >= 0 && value < KaloscopeBatchSizeValues.Length)
                KaloscopeBatchSize = KaloscopeBatchSizeValues[value];
        }
    }

    public int SelectedKaloscopeGpuMemLimitIndex
    {
        get => FindClosestOptionIndex(KaloscopeGpuMemLimitMbValues, KaloscopeGpuMemLimitMb, defaultIndex: 2);
        set
        {
            if (value >= 0 && value < KaloscopeGpuMemLimitMbValues.Length)
                KaloscopeGpuMemLimitMb = KaloscopeGpuMemLimitMbValues[value];
        }
    }

    public const string DefaultCachePathHint =
        "不同缩放档位的缩略图按 w(宽度) 子目录存放 .jpg 文件；修改缓存目录将在重启后生效。";

    public Func<bool, Task<bool>>? OnSave { get; set; }
    public Func<string, long>? GetDiskUsage { get; set; }
    public bool IsCachePathReadOnly { get; }
    public bool CanEditCachePath => !IsCachePathReadOnly;
    public string CachePathHintText { get; }

    private string _originalCachePath = string.Empty;
    private int _diskUsageRefreshVersion;

    public MemorySettingViewModel(string cachePath,
        string deepSeekApiKey,
        int tagMode, int ensembleMaxTags,
        double pixaiMinConfidence, double artistMatchThreshold,
        bool enableCharacterRecognition, double characterMatchThreshold, int characterMaxMatches,
        double singleModelMinConfidence,
        Func<string, long>? getDiskUsage,
        Func<bool, Task<bool>>? onSave,
        bool enableKaloscopeAutoTagIntegration = true,
        double kaloscopeArtistSimilarityThreshold = 0.62,
        double kaloscopeArtistMarginThreshold = 0.05,
        bool kaloscopeEnableBuiltInFallback = true,
        double kaloscopeBuiltInProbThreshold = 0.50,
        int kaloscopeBatchSize = 4,
        int kaloscopeGpuMemLimitMb = 2048,
        bool kaloscopeAutoReleaseSessionOnIdle = true,
        bool isCachePathReadOnly = false,
        string? cachePathModeHint = null)
    {
        _cachePath = cachePath;
        IsCachePathReadOnly = isCachePathReadOnly;
        CachePathHintText = string.IsNullOrWhiteSpace(cachePathModeHint)
            ? DefaultCachePathHint
            : cachePathModeHint;
        _deepSeekApiKey = deepSeekApiKey ?? string.Empty;
        _tagMode = tagMode;
        _tagModeHint = GetTagModeHint(tagMode);
        _ensembleMaxTags = ensembleMaxTags > 0 ? ensembleMaxTags : 75;
        _pixaiMinConfidence = pixaiMinConfidence > 0 ? pixaiMinConfidence : 0.30;
        _artistMatchThreshold = artistMatchThreshold > 0 ? artistMatchThreshold : 0.35;
        _enableCharacterRecognition = enableCharacterRecognition;
        _characterMatchThreshold = characterMatchThreshold > 0 ? characterMatchThreshold : 0.35;
        _characterMaxMatches = Math.Clamp(characterMaxMatches > 0 ? characterMaxMatches : 1, 1, 5);
        _singleModelMinConfidence = singleModelMinConfidence > 0 ? singleModelMinConfidence : 0.15;
        _enableKaloscopeAutoTagIntegration = enableKaloscopeAutoTagIntegration;
        _kaloscopeArtistSimilarityThreshold = kaloscopeArtistSimilarityThreshold > 0
            ? Math.Clamp(kaloscopeArtistSimilarityThreshold, 0.30, 0.90)
            : 0.62;
        _kaloscopeArtistMarginThreshold = Math.Clamp(kaloscopeArtistMarginThreshold, 0.00, 0.25);
        _kaloscopeEnableBuiltInFallback = kaloscopeEnableBuiltInFallback;
        _kaloscopeBuiltInProbThreshold = kaloscopeBuiltInProbThreshold > 0
            ? Math.Clamp(kaloscopeBuiltInProbThreshold, 0.10, 0.95)
            : 0.50;
        _kaloscopeBatchSize = NormalizeOption(KaloscopeBatchSizeValues, kaloscopeBatchSize, defaultValue: 4);
        _kaloscopeGpuMemLimitMb = NormalizeOption(KaloscopeGpuMemLimitMbValues, kaloscopeGpuMemLimitMb, defaultValue: 2048);
        _kaloscopeAutoReleaseSessionOnIdle = kaloscopeAutoReleaseSessionOnIdle;
        _originalCachePath = cachePath;
        GetDiskUsage = getDiskUsage;
        OnSave = onSave;
    }

    partial void OnKaloscopeBatchSizeChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedKaloscopeBatchIndex));
    }

    partial void OnKaloscopeGpuMemLimitMbChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedKaloscopeGpuMemLimitIndex));
    }

    private static int NormalizeOption(int[] options, int value, int defaultValue)
    {
        if (value <= 0) return defaultValue;
        return options[FindClosestOptionIndex(options, value, defaultIndex: 0)];
    }

    private static int FindClosestOptionIndex(int[] options, int value, int defaultIndex)
    {
        if (value <= 0) return defaultIndex;
        int bestIndex = defaultIndex;
        int bestDiff = int.MaxValue;
        for (int i = 0; i < options.Length; i++)
        {
            int diff = Math.Abs(options[i] - value);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestIndex = i;
            }
        }
        return bestIndex;
    }

    public bool IsSingleModelMode => TagMode == 0;
    public bool IsEnsembleMode => TagMode == 1;

    partial void OnTagModeChanged(int value)
    {
        OnPropertyChanged(nameof(IsSingleModelMode));
        OnPropertyChanged(nameof(IsEnsembleMode));
        TagModeHint = GetTagModeHint(value);
    }

    private static string GetTagModeHint(int mode) => mode == 0
        ? "单模型：仅 PixAI 打标（特征+角色），无 Rating 分级；画师识别由下方 Kaloscope 3.0 负责"
        : "双模型流水线：WD 负责 Rating 分级 + PixAI 负责打标（特征+角色）；画师识别由下方 Kaloscope 3.0 负责";

    public async Task RefreshDiskUsageHintAsync()
    {
        var getDiskUsage = GetDiskUsage;
        if (getDiskUsage == null)
            return;

        var path = CachePath;
        var refreshVersion = Interlocked.Increment(ref _diskUsageRefreshVersion);
        DiskUsageHint = "正在统计缓存占用…";
        try
        {
            var bytes = await Task.Run(() => getDiskUsage(path));
            if (refreshVersion != Volatile.Read(ref _diskUsageRefreshVersion) ||
                !string.Equals(path, CachePath, StringComparison.OrdinalIgnoreCase))
                return;

            double diskMb = bytes / 1024.0 / 1024.0;
            DiskUsageHint = diskMb >= 1024
                ? $"磁盘缓存占用约 {diskMb / 1024:0.0} GB"
                : $"磁盘缓存占用约 {diskMb:0.0} MB";
        }
        catch (Exception ex)
        {
            if (refreshVersion == Volatile.Read(ref _diskUsageRefreshVersion))
                DiskUsageHint = $"无法读取缓存占用：{ex.Message}";
        }
    }

    public async Task<bool> SaveSettingsAsync()
    {
        if (IsSaving) return false;
        IsSaving = true;
        var selectedPath = CachePath;
        if (IsCachePathReadOnly)
        {
            CachePath = _originalCachePath;
            selectedPath = _originalCachePath;
        }
        try
        {
            bool pathChanged = !IsCachePathReadOnly && !string.Equals(
                (selectedPath ?? "").TrimEnd('\\', '/'),
                (_originalCachePath ?? "").TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase);

            var saved = OnSave == null || await OnSave(pathChanged);
            if (saved) _originalCachePath = selectedPath ?? string.Empty;
            return saved;
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand]
    private Task<bool> SaveAsync() => SaveSettingsAsync();
}
