using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using ImageManager.Core.Models;
using ImageManager.Core.Recognition;

namespace ImageManager.App.Recognition;

public sealed record PromoteSuppressedRequest(
    LibraryBuildTarget Target,
    string SourceEntryName,
    int SelectedImageCount,
    IReadOnlyList<RecognitionEntrySummary> ExistingEntries);

public sealed record PromoteSuppressedDecision(
    bool Confirmed,
    bool CreateNewEntry,
    string? NewEntryName,
    long? TargetExistingEntryId,
    bool ExcludeFromSourceNegativeCache);

public sealed partial class SuppressedSampleCardViewModel : ObservableObject
{
    public long ImageMetaId { get; }
    public string FilePath { get; }
    public string FileName { get; }
    public string TagName { get; }
    public bool ExcludeFromNegativeCache { get; }
    public SuppressedSampleCacheStatus CacheStatus { get; }
    public double? SimilarityToCentroid { get; }
    public double? MaxSimilarityToPositive { get; }

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private byte[]? _thumbnailData;

    public bool IsActiveInCache => CacheStatus == SuppressedSampleCacheStatus.ActiveInNegativeCache;
    public bool IsManuallyExcluded => CacheStatus == SuppressedSampleCacheStatus.ManuallyExcluded;
    public bool IsAutoLeakExcluded => CacheStatus == SuppressedSampleCacheStatus.AutoExcludedPositiveLeak;
    public bool IsMissingVector => CacheStatus == SuppressedSampleCacheStatus.MissingEmbedding;

    public string StatusBadgeText => CacheStatus switch
    {
        SuppressedSampleCacheStatus.ActiveInNegativeCache => "参与负缓存",
        SuppressedSampleCacheStatus.ManuallyExcluded => "仅单图拉黑",
        SuppressedSampleCacheStatus.AutoExcludedPositiveLeak => "疑似正图(已跳过)",
        _ => "无缓存向量"
    };

    public string ToggleExcludeButtonText => ExcludeFromNegativeCache ? "纳入负缓存" : "移出负缓存";

    public string SimilarityText => (SimilarityToCentroid, MaxSimilarityToPositive) switch
    {
        ({ } sC, { } sP) => $"中心 {sC:0.00} · 最近正图 {sP:0.00}",
        ({ } sC, null) => $"中心 {sC:0.00}",
        _ => "尚无缓存向量"
    };

    public SuppressedSampleCardViewModel(SuppressedSampleItem item)
    {
        ImageMetaId = item.ImageMetaId;
        FilePath = item.FilePath;
        FileName = Path.GetFileName(item.FilePath);
        TagName = item.TagName;
        ExcludeFromNegativeCache = item.ExcludeFromNegativeCache;
        CacheStatus = item.CacheStatus;
        SimilarityToCentroid = item.SimilarityToCentroid;
        MaxSimilarityToPositive = item.MaxSimilarityToPositive;
    }
}

public sealed partial class DryRunAffectedItemViewModel : ObservableObject
{
    public long ImageMetaId { get; }
    public string FilePath { get; }
    public string FileName { get; }
    public double PositiveSimilarity { get; }
    public double? MaxNegativeSimilarity { get; }
    public DryRunDecisionReason Reason { get; }
    public string DetailText { get; }

    [ObservableProperty] private byte[]? _thumbnailData;

    public bool IsNegativeCacheBlocked => Reason == DryRunDecisionReason.NegativeCacheBlocked;
    public bool IsThresholdLowered => Reason == DryRunDecisionReason.ThresholdLowered;

    public string BadgeText => Reason switch
    {
        DryRunDecisionReason.NegativeCacheBlocked => "负缓存拦截",
        DryRunDecisionReason.ThresholdRaised => "阈值拦截",
        DryRunDecisionReason.MarginOrCompetitionChanged => "竞争不足",
        _ => "新增命中"
    };

    public DryRunAffectedItemViewModel(DryRunAffectedItem item)
    {
        ImageMetaId = item.ImageMetaId;
        FilePath = item.FilePath;
        FileName = Path.GetFileName(item.FilePath);
        PositiveSimilarity = item.PositiveSimilarity;
        MaxNegativeSimilarity = item.MaxNegativeSimilarity;
        Reason = item.Reason;
        DetailText = item.DetailText;
    }
}
