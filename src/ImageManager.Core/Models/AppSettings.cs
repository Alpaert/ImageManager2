namespace ImageManager.Core.Models;

public class AppSettings
{
    public static string DefaultDiskCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ImageManager",
        "Cache");

    public double StartupWidth { get; set; }
    public double StartupHeight { get; set; }
    public double PreviewWidth { get; set; }
    public double PreviewHeight { get; set; }
    public double PreviewLeft { get; set; } = double.NaN;
    public double PreviewTop { get; set; } = double.NaN;
    public bool DetailsPaneOpen { get; set; } = true;
    public double DetailsPaneWidth { get; set; } = 312;
    public string WallpaperPath { get; set; } = string.Empty;
    public string WallpaperStretch { get; set; } = "UniformToFill";
    public string WallpaperAlignment { get; set; } = "Center";
    public double WallpaperOpacity { get; set; } = 0.68;
    public double WallpaperZoom { get; set; } = 1.0;
    public double WallpaperOffsetX { get; set; }
    public double WallpaperOffsetY { get; set; }
    public double WallpaperBlurRadius { get; set; } = 3.0;
    public bool WallpaperFollowAccent { get; set; } = true;
    public string WallpaperAccentHex { get; set; } = string.Empty;
    public double WallpaperAverageLuminance { get; set; } = double.NaN;
    public string WallpaperToneMode { get; set; } = "Auto";
    public string WallpaperBakedPath { get; set; } = string.Empty;
    public bool ShowThumbnailFileName { get; set; } = true;
    public bool ShowThumbnailTags { get; set; } = true;
    public bool ShowThumbnailOrientation { get; set; } = true;
    public bool ShowThumbnailPersonalRating { get; set; }
    public double ThumbnailAspectRatio { get; set; } = 1.0;
    public string ThumbnailNoTextStretch { get; set; } = "Uniform";
    public bool ThumbnailNoTextKeepPadding { get; set; } = false;
    public double ThumbnailCornerRadius { get; set; }
    public string ThemeVariant { get; set; } = "Dark";
    /// <summary>Image result projection: Paged or Continuous.</summary>
    public string ImageDisplayMode { get; set; } = "Paged";
    /// <summary>File ordering scope: AllFiles or FolderGrouped.</summary>
    public string ImageSortScope { get; set; } = "FolderGrouped";
    /// <summary>Last image sort order used by the browser.</summary>
    public string ImageSortOrder { get; set; } = "FileNameAsc";
    public int ImagesPerPage { get; set; } = ImagePaging.Default;
    public string WaterfallMode { get; set; } = "None";
    public double GridZoomLevel { get; set; } = 1;
    public double VerticalZoomLevel { get; set; } = 1;
    public double HorizontalZoomLevel { get; set; } = 1;
    public string ThumbnailBorderColor { get; set; } = "#FF808080";
    public string ThumbnailBackgroundColor { get; set; } = "#CCFFFFFF";
    public double ThumbnailOpacity { get; set; } = 1.0;
    /// <summary>Maximum edge length, in pixels, for the thumbnail hover preview.</summary>
    public int HoverPreviewMaxSize { get; set; } = 840;
    public string DiskCacheDirectory { get; set; } = DefaultDiskCacheDirectory;
    public int MaxTagSuggestionCount { get; set; } = 30;
    public string LastFolder { get; set; } = string.Empty;
    public string LastLocationKind { get; set; } = "Physical";
    public long? LastVirtualFolderId { get; set; }
    public List<string> FavoriteTags { get; set; } = new();
    public Dictionary<string, string> FolderAliases { get; set; } = new();
    public Dictionary<string, string> ShortcutBindings { get; set; } = new();
    public PerceptualSearchResultMode PerceptualSearchResultMode { get; set; } = PerceptualSearchResultMode.Ranked;
    public int SimilaritySearchResultLimit { get; set; } = 50;
    public bool UseRegionSearchOnImageDrop { get; set; }
    /// <summary>Serialized unified search scope selection (CurrentDirect / CurrentRecursive / AllLibrary / Custom).</summary>
    public string SearchScopeSelectionJson { get; set; } = string.Empty;

    /// <summary>Hash algorithm version — bump to force re-computation of all perceptual hashes</summary>
    public string HashVersion { get; set; } = "1";

    // ==================== Auto-Tag Settings ====================
    public string DeepSeekApiKey { get; set; } = string.Empty;

    // ==================== Ensemble Tag Settings ====================
    public int TagMode { get; set; } = 1;                    // 0=单模型(PixAI), 1=双模型(WD+PixAI)
    public int EnsembleMaxTagsPerImage { get; set; } = 75;
    public double EnsemblePixaiMinConfidence { get; set; } = 0.30;   // PixAI 打标置信度
    public double ArtistMatchThreshold { get; set; } = 0.35;          // 画师嵌入匹配阈值
    public bool EnableCharacterRecognition { get; set; } = true;
    public double CharacterMatchThreshold { get; set; } = 0.35;
    public int CharacterMaxMatchesPerImage { get; set; } = 1;
    public double SingleModelMinConfidence { get; set; } = 0.15;

    // ==================== Kaloscope 3.0 Artist Settings ====================
    public bool EnableKaloscopeAutoTagIntegration { get; set; } = true;
    public double KaloscopeArtistSimilarityThreshold { get; set; } = 0.62;
    public double KaloscopeArtistMarginThreshold { get; set; } = 0.05;
    public bool KaloscopeEnableBuiltInFallback { get; set; } = true;
    public double KaloscopeBuiltInProbThreshold { get; set; } = 0.50;
    public int KaloscopeBatchSize { get; set; } = 4;
    public int KaloscopeGpuMemLimitMb { get; set; } = 2048;
    public bool KaloscopeAutoReleaseSessionOnIdle { get; set; } = true;

    // ==================== Duplicate Workbench Settings ====================
    /// <summary>用户手动选择的重复图隔离目录（首次使用必须由用户指定，默认留空）。</summary>
    public string DuplicateQuarantineDirectory { get; set; } = string.Empty;
    public string DuplicateAutoKeepRule { get; set; } = "QualityFirst";
    public bool DuplicateMergeMetadataOnDispose { get; set; } = true;
    public bool DuplicateEnableExactMd5 { get; set; } = true;
    public bool DuplicateEnablePerceptual { get; set; } = true;
    public bool DuplicateEnableSscd { get; set; } = true;
    public string DuplicateSensitivityPreset { get; set; } = "Strict";
}
