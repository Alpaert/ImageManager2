using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using ImageManager.Core.Catalog.Duplicates;

namespace ImageManager.App.Catalog.Duplicates;

/// <summary>
/// 重复组内单张候选图片的可视化卡片模型。
/// 支持设为保留主图、勾选/取消待清理，以及按需异步解码并在销毁时释放 Bitmap 内存。
/// </summary>
public sealed partial class DuplicateCandidateCardViewModel : ObservableObject
{
    private readonly Action<DuplicateCandidateCardViewModel>? _onDisposeToggleChanged;
    private bool _suppressDisposeNotify;

    public DuplicateCandidateItem Model { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RoleActionText))]
    [NotifyPropertyChangedFor(nameof(StatusBadgeText))]
    private bool _isKept;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusBadgeText))]
    private bool _isMarkedForDispose;

    [ObservableProperty]
    private Bitmap? _thumbnail;

    public DuplicateCandidateCardViewModel(
        DuplicateCandidateItem model,
        bool isKept,
        Action<DuplicateCandidateCardViewModel>? onDisposeToggleChanged = null)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        _onDisposeToggleChanged = onDisposeToggleChanged;
        _isKept = isKept;
        _isMarkedForDispose = !isKept;
    }

    public long ImageMetaId => Model.ImageMetaId;
    public string FilePath => Model.FilePath;
    public string FileName => Model.FileName;
    public string FolderPath => Model.FolderPath;
    public string FormatText => string.IsNullOrWhiteSpace(Model.Extension)
        ? "IMG"
        : Model.Extension.TrimStart('.').ToUpperInvariant();
    public string ResolutionText => Model.Width > 0 && Model.Height > 0
        ? $"{Model.Width} × {Model.Height}"
        : "尺寸未知";
    public string FileSizeText => FormatBytes(Model.FileSize);
    public string ImportedDateText => Model.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd");
    public bool HasRating => Model.PersonalRating is > 0;
    public string RatingText => Model.PersonalRating is > 0 ? $"★ {Model.PersonalRating}" : string.Empty;
    public bool HasTags => Model.ManualTags.Count > 0;
    public string TagsSummary => Model.ManualTags.Count == 0
        ? string.Empty
        : Model.ManualTags.Count <= 4
            ? string.Join(" · ", Model.ManualTags)
            : $"{string.Join(" · ", Model.ManualTags.Take(4))} +{Model.ManualTags.Count - 4}";
    public bool HasVirtualFolders => Model.VirtualFolderNames.Count > 0;
    public string VirtualFoldersSummary => Model.VirtualFolderNames.Count == 0
        ? string.Empty
        : string.Join("、", Model.VirtualFolderNames.Take(3)) +
          (Model.VirtualFolderNames.Count > 3 ? $" +{Model.VirtualFolderNames.Count - 3}" : string.Empty);

    public bool HasPoolBadge => Model.PoolRole != DuplicatePoolRole.Single;
    public bool IsBaselinePoolA => Model.PoolRole == DuplicatePoolRole.BaselineA;
    public string PoolBadgeText => Model.PoolRole switch
    {
        DuplicatePoolRole.BaselineA => "基准池 A",
        DuplicatePoolRole.CandidateB => "待检池 B",
        _ => string.Empty
    };

    public string MatchBadgeText => Model.MatchTier switch
    {
        DuplicateMatchTier.ExactMd5 => "MD5 完全一致",
        DuplicateMatchTier.Perceptual => $"视觉相似 {Model.SimilarityScore:P0}",
        DuplicateMatchTier.SscdDerivative => $"SSCD 派生 {Model.SimilarityScore:P0}",
        _ => Model.MatchReason
    };

    public string RoleActionText => IsKept ? "当前保留" : "设为保留";
    public string StatusBadgeText => IsKept ? "保留主图" : (IsMarkedForDispose ? "待清理" : "保留");

    partial void OnIsMarkedForDisposeChanged(bool value)
    {
        if (_suppressDisposeNotify)
            return;

        _onDisposeToggleChanged?.Invoke(this);
    }

    public void SetRole(bool isKept, bool markDispose)
    {
        _suppressDisposeNotify = true;
        try
        {
            IsKept = isKept;
            IsMarkedForDispose = !isKept && markDispose;
        }
        finally
        {
            _suppressDisposeNotify = false;
        }
    }

    public void SetThumbnail(Bitmap? bitmap)
    {
        var old = Thumbnail;
        Thumbnail = bitmap;
        if (!ReferenceEquals(old, bitmap))
            old?.Dispose();
    }

    public void DisposeThumbnail()
    {
        var old = Thumbnail;
        Thumbnail = null;
        old?.Dispose();
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F2} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }
}

/// <summary>
/// 单个重复组的列表与审核状态模型。
/// </summary>
public sealed partial class DuplicateGroupItemViewModel : ObservableObject
{
    private readonly Action? _onSelectionOrDecisionChanged;
    private bool _suppressSelectionCallback;

    public DuplicateGroup Model { get; }
    public ObservableCollection<DuplicateCandidateCardViewModel> Items { get; } = new();

    [ObservableProperty] private bool _isSelectedForBatch;
    [ObservableProperty] private bool _isResolved;
    [ObservableProperty] private bool _isIgnored;
    [ObservableProperty] private string _mergePreviewText = string.Empty;
    [ObservableProperty] private bool _hasMergePreview;
    [ObservableProperty] private long _reclaimableBytes;
    [ObservableProperty] private int _disposeCandidateCount;
    [ObservableProperty] private Bitmap? _coverThumbnail;

    public DuplicateGroupItemViewModel(
        DuplicateGroup model,
        Action? onSelectionOrDecisionChanged = null)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        _onSelectionOrDecisionChanged = onSelectionOrDecisionChanged;

        foreach (var item in model.Items)
        {
            var isKeep = item.ImageMetaId == model.RecommendedKeepImageId;
            Items.Add(new DuplicateCandidateCardViewModel(item, isKeep, OnCardDisposeToggled));
        }

        if (Items.Count > 0 && Items.All(i => !i.IsKept))
            Items[0].SetRole(isKept: true, markDispose: false);

        RefreshDerivedMetrics(notifyOwner: false);
    }

    public string GroupId => Model.GroupId;
    public DuplicateMatchTier GroupTier => Model.GroupTier;
    public bool IsPureExact => Model.IsPureExact;
    public int ItemCount => Items.Count;
    public string TitleText => Items.FirstOrDefault(i => i.IsKept)?.FileName ?? Items.FirstOrDefault()?.FileName ?? GroupId;
    public string GroupTierBadge => GroupTier switch
    {
        DuplicateMatchTier.ExactMd5 => "精确 MD5",
        DuplicateMatchTier.Perceptual => "视觉相似",
        DuplicateMatchTier.SscdDerivative => "SSCD 派生",
        _ => "重复"
    };
    public string SimilarityBadgeText => GroupTier == DuplicateMatchTier.ExactMd5
        ? "100%"
        : $"{Model.MaxSimilarityScore:P0}";
    public string ReclaimableText => DuplicateCandidateCardViewModel.FormatBytes(ReclaimableBytes);
    public string GroupMetaSubtitle => $"{ItemCount} 张 · 可释放 {ReclaimableText}";

    partial void OnIsSelectedForBatchChanged(bool value)
    {
        if (!_suppressSelectionCallback)
            _onSelectionOrDecisionChanged?.Invoke();
    }

    public void SetSelectedForBatchSilent(bool value)
    {
        if (IsSelectedForBatch == value)
            return;
        _suppressSelectionCallback = true;
        try { IsSelectedForBatch = value; }
        finally { _suppressSelectionCallback = false; }
    }

    private void OnCardDisposeToggled(DuplicateCandidateCardViewModel changedCard)
    {
        if (changedCard.IsMarkedForDispose)
        {
            // 用户勾选了当前主保留图的「待清理」：释放其主保留标记，若组内仍有其他未勾选图则自动晋升为主保留图；
            // 若组内所有图均已勾选「待清理」，则允许整组全删（无主保留图）。
            if (changedCard.IsKept)
            {
                changedCard.SetRole(isKept: false, markDispose: true);
                var nextKeep = Items.FirstOrDefault(i => !ReferenceEquals(i, changedCard) && !i.IsMarkedForDispose);
                nextKeep?.SetRole(isKept: true, markDispose: false);
            }
        }
        else
        {
            // 当组内此前所有图都被勾选待清理、现取消勾选其中一张时，自动将其设为保留主图
            if (Items.All(i => !i.IsKept))
                changedCard.SetRole(isKept: true, markDispose: false);
        }

        RefreshDerivedMetrics(notifyOwner: true);
        OnPropertyChanged(nameof(TitleText));
    }

    public void SetPrimaryKeep(DuplicateCandidateCardViewModel keepCard)
    {
        ArgumentNullException.ThrowIfNull(keepCard);
        var wasDisposing = keepCard.IsMarkedForDispose;
        var oldKeep = Items.FirstOrDefault(i => i.IsKept);

        keepCard.SetRole(isKept: true, markDispose: false);
        if (oldKeep is not null && !ReferenceEquals(oldKeep, keepCard))
            oldKeep.SetRole(isKept: false, markDispose: wasDisposing);

        RefreshDerivedMetrics(notifyOwner: true);
        OnPropertyChanged(nameof(TitleText));
    }

    public void ApplyKeepStrategy(DuplicateKeepStrategy strategy)
    {
        if (IsResolved || IsIgnored || Items.Count == 0)
            return;

        var recommended = DuplicateKeepPolicy.SelectRecommendedKeep(Model.Items, strategy);
        foreach (var card in Items)
        {
            var isKeep = card.ImageMetaId == recommended.ImageMetaId;
            card.SetRole(isKeep, markDispose: !isKeep);
        }

        RefreshDerivedMetrics(notifyOwner: false);
        OnPropertyChanged(nameof(TitleText));
    }

    public DuplicateGroupDecision? BuildDecision()
    {
        if (IsResolved || IsIgnored)
            return null;

        var disposeIds = Items
            .Where(i => !i.IsKept && i.IsMarkedForDispose)
            .Select(i => i.ImageMetaId)
            .ToArray();
        if (disposeIds.Length == 0)
            return null;

        var keep = Items.FirstOrDefault(i => i.IsKept)
                   ?? Items.FirstOrDefault(i => !i.IsMarkedForDispose);
        return new DuplicateGroupDecision(GroupId, keep?.ImageMetaId ?? 0L, disposeIds);
    }

    public void RefreshDerivedMetrics(bool notifyOwner)
    {
        var keep = Items.FirstOrDefault(i => i.IsKept)
                   ?? Items.FirstOrDefault(i => !i.IsMarkedForDispose);
        var toDispose = Items.Where(i => !i.IsKept && i.IsMarkedForDispose).ToList();
        DisposeCandidateCount = toDispose.Count;
        ReclaimableBytes = toDispose.Sum(i => i.Model.FileSize);
        OnPropertyChanged(nameof(ReclaimableText));
        OnPropertyChanged(nameof(GroupMetaSubtitle));

        if (toDispose.Count == 0)
        {
            HasMergePreview = false;
            MergePreviewText = "当前未勾选待清理图片（批量清理时将自动跳过此组）。";
        }
        else if (keep is null)
        {
            HasMergePreview = true;
            MergePreviewText = $"注意：本组全部 {toDispose.Count} 张图片均已勾选「待清理」，执行清理时将全部移出（无保留主图，不做元数据合并）。";
        }
        else
        {
            var preview = DuplicateKeepPolicy.ComputeMetadataMergePreview(
                keep.Model,
                toDispose.Select(d => d.Model).ToList());

            if (!preview.HasAnyMerge)
            {
                HasMergePreview = false;
                MergePreviewText = "保留图已涵盖全部标签、评分与虚拟合集，无需额外合并。";
            }
            else
            {
                var parts = new List<string>(3);
                if (preview.TagsToAdd.Count > 0)
                {
                    var sample = string.Join("、", preview.TagsToAdd.Take(4));
                    var more = preview.TagsToAdd.Count > 4 ? $" 等 {preview.TagsToAdd.Count} 个" : string.Empty;
                    parts.Add($"合并手动标签 +{preview.TagsToAdd.Count}（{sample}{more}）");
                }
                if (preview.MergedPersonalRating.HasValue && preview.MergedPersonalRating != preview.CurrentPersonalRating)
                {
                    parts.Add($"个人评分升至 ★{preview.MergedPersonalRating.Value}");
                }
                if (preview.VirtualFoldersToAdd.Count > 0)
                {
                    var sample = string.Join("、", preview.VirtualFoldersToAdd.Take(3));
                    parts.Add($"保留虚拟合集归属 +{preview.VirtualFoldersToAdd.Count}（{sample}）");
                }

                HasMergePreview = true;
                MergePreviewText = "无损合并预览：" + string.Join("；", parts);
            }
        }

        if (notifyOwner)
            _onSelectionOrDecisionChanged?.Invoke();
    }

    public void SetCoverThumbnail(Bitmap? bitmap)
    {
        var old = CoverThumbnail;
        CoverThumbnail = bitmap;
        if (!ReferenceEquals(old, bitmap))
            old?.Dispose();
    }

    public void DisposeCardThumbnails()
    {
        foreach (var item in Items)
            item.DisposeThumbnail();
    }

    public void DisposeThumbnails()
    {
        SetCoverThumbnail(null);
        DisposeCardThumbnails();
    }
}

/// <summary>
/// 「已忽略非重复图片对」管理列表项。
/// </summary>
public sealed class DuplicateIgnoredPairItemViewModel(DuplicateIgnoredPairInfo model)
{
    public DuplicateIgnoredPairInfo Model { get; } = model;
    public long ImageIdA => Model.ImageIdA;
    public long ImageIdB => Model.ImageIdB;
    public string FileNameA => Path.GetFileName(Model.FilePathA);
    public string FileNameB => Path.GetFileName(Model.FilePathB);
    public string FolderA => Path.GetDirectoryName(Model.FilePathA) ?? string.Empty;
    public string FolderB => Path.GetDirectoryName(Model.FilePathB) ?? string.Empty;
    public string CreatedAt => Model.CreatedAt;
}
