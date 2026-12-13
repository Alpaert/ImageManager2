using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using ImageManager.Core.Models;

namespace ImageManager.App.ViewModels;

public sealed record DeleteEntryConfirmRequest(string EntryName, bool IsBuilt, int MatchedTagCount);

public sealed record DeleteEntryConfirmDecision(bool Confirmed, bool ClearAutoTags);

public sealed record PickCollectionRequest(string EntryName, IReadOnlySet<long> AlreadyBoundIds);

public sealed record EntryListItemViewModel(
    long Id,
    LibraryBuildTarget Target,
    string Name,
    bool IsBuilt,
    int BuiltSampleCount,
    int FolderCount,
    int FolderImageCount,
    int DirectLinkCount,
    int CollectionCount,
    int CollectionImageCount,
    int DedupSampleCount,
    RecognitionEntrySyncState SyncState,
    int MatchedTagCount,
    double? CustomThreshold = null,
    bool NegativeCacheEnabled = false,
    int SuppressedCount = 0,
    int CachedNegativeCount = 0)
{
    public bool IsPending => SyncState == RecognitionEntrySyncState.Pending;
    public bool IsChanged => SyncState == RecognitionEntrySyncState.Changed;
    public bool IsSynced => SyncState == RecognitionEntrySyncState.Synced;
    public bool IsEmpty => SyncState == RecognitionEntrySyncState.Empty;
    public bool NeedsBuild => SyncState is RecognitionEntrySyncState.Pending or RecognitionEntrySyncState.Changed;
    public bool HasFolders => FolderCount > 0;
    public bool HasDirectLinks => DirectLinkCount > 0;
    public bool HasCollections => CollectionCount > 0;
    public bool HasNoSources => FolderCount == 0 && DirectLinkCount == 0 && CollectionCount == 0;

    public bool HasCustomThreshold => CustomThreshold.HasValue;
    public bool HasSuppressedSamples => SuppressedCount > 0;

    public string CustomThresholdBadgeText => CustomThreshold.HasValue
        ? $"阈值 {CustomThreshold.Value:0.00}"
        : string.Empty;

    public string NegativeCacheBadgeText => CachedNegativeCount > 0
        ? $"护栏 {CachedNegativeCount}"
        : "护栏";

    public string SuppressedBadgeText => $"抑制 {SuppressedCount}";

    public string StatusLabel => SyncState switch
    {
        RecognitionEntrySyncState.Pending => "待建库",
        RecognitionEntrySyncState.Changed => "有变动",
        RecognitionEntrySyncState.Synced => "已同步",
        _ => "无样本"
    };

    public string FolderBadgeText => $"文件夹 {FolderImageCount}";
    public string DirectLinkBadgeText => $"直链 {DirectLinkCount}";
    public string CollectionBadgeText => $"合集 {CollectionImageCount}";

    public string SubMetaText => IsBuilt
        ? (DedupSampleCount == 0 && BuiltSampleCount > 0 && HasNoSources
            ? $"已入库 {BuiltSampleCount} 张 · 命中 {MatchedTagCount} 张"
            : $"去重 {DedupSampleCount} 张 · 命中 {MatchedTagCount} 张")
        : $"去重 {DedupSampleCount} 张 · 尚未建库";
}

public sealed partial class SamplePreviewItemViewModel : ObservableObject
{
    public string FilePath { get; }
    public string FileName { get; }
    public long? ImageMetaId { get; }
    public RecognitionSampleSourceKind SourceKind { get; }
    public string SourceLabel { get; }

    public bool IsDirectLink => SourceKind == RecognitionSampleSourceKind.DirectLink && ImageMetaId.HasValue;
    public bool IsFolderSource => SourceKind == RecognitionSampleSourceKind.Folder;
    public bool IsCollectionSource => SourceKind == RecognitionSampleSourceKind.Collection;

    [ObservableProperty] private byte[]? _thumbnailData;

    public SamplePreviewItemViewModel(RecognitionResolvedSample sample)
    {
        FilePath = sample.FilePath;
        FileName = Path.GetFileName(sample.FilePath);
        ImageMetaId = sample.ImageMetaId;
        SourceKind = sample.SourceKind;
        SourceLabel = sample.SourceLabel;
    }
}
