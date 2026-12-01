namespace ImageManager.Core.Catalog.Duplicates;

/// <summary>
/// 重复图片自动保留策略与无损元数据合并预览纯领域规则（零 UI / 零数据库依赖）。
/// 默认策略为画质优先：像素分辨率 → 无损/高保真格式等级 → 文件体积 → 个人评分 → 元数据完整度 → 基准池 A → 入库时间。
/// </summary>
public static class DuplicateKeepPolicy
{
    /// <summary>
    /// 按格式无损保真程度打分：无损位图 > 现代高保真 > WebP > JPEG > GIF > 其他。
    /// </summary>
    public static int GetFormatQualityRank(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return 10;

        var ext = extension.StartsWith('.') ? extension.ToLowerInvariant() : "." + extension.ToLowerInvariant();
        return ext switch
        {
            ".png" or ".bmp" or ".tif" or ".tiff" => 50,
            ".avif" or ".jxl" => 40,
            ".webp" => 35,
            ".jpg" or ".jpeg" => 25,
            ".gif" => 15,
            _ => 10
        };
    }

    /// <summary>
    /// 按指定策略从重复组候选列表中选出推荐保留的唯一图片。
    /// </summary>
    public static DuplicateCandidateItem SelectRecommendedKeep(
        IReadOnlyList<DuplicateCandidateItem> items,
        DuplicateKeepStrategy strategy = DuplicateKeepStrategy.QualityFirst)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
            throw new ArgumentException("重复组候选列表不能为空。", nameof(items));

        var best = items[0];
        for (var i = 1; i < items.Count; i++)
        {
            if (CompareForKeep(items[i], best, strategy) < 0)
                best = items[i];
        }

        return best;
    }

    /// <summary>
    /// 比较两张候选图的保留优先级；返回负数表示 <paramref name="left"/> 更值得保留。
    /// </summary>
    public static int CompareForKeep(
        DuplicateCandidateItem left,
        DuplicateCandidateItem right,
        DuplicateKeepStrategy strategy)
    {
        int cmp;
        switch (strategy)
        {
            case DuplicateKeepStrategy.BaselinePoolAFirst:
                cmp = GetPoolKeepRank(right.PoolRole).CompareTo(GetPoolKeepRank(left.PoolRole));
                if (cmp != 0) return cmp;
                return CompareQualityFirst(left, right);

            case DuplicateKeepStrategy.LargestFileSizeFirst:
                cmp = right.FileSize.CompareTo(left.FileSize);
                if (cmp != 0) return cmp;
                return CompareQualityFirst(left, right);

            case DuplicateKeepStrategy.OldestImportedFirst:
                cmp = left.CreatedAt.CompareTo(right.CreatedAt);
                if (cmp != 0) return cmp;
                return CompareQualityFirst(left, right);

            case DuplicateKeepStrategy.NewestImportedFirst:
                cmp = right.CreatedAt.CompareTo(left.CreatedAt);
                if (cmp != 0) return cmp;
                return CompareQualityFirst(left, right);

            case DuplicateKeepStrategy.ShortestPathFirst:
                cmp = GetPathDepth(left.FilePath).CompareTo(GetPathDepth(right.FilePath));
                if (cmp != 0) return cmp;
                cmp = left.FilePath.Length.CompareTo(right.FilePath.Length);
                if (cmp != 0) return cmp;
                return CompareQualityFirst(left, right);

            case DuplicateKeepStrategy.QualityFirst:
            default:
                return CompareQualityFirst(left, right);
        }
    }

    /// <summary>
    /// 依据保留图与待清理副本，计算执行清理前将无损合并的手动标签、最高个人评分与虚拟合集。
    /// </summary>
    public static DuplicateMetadataMergePreview ComputeMetadataMergePreview(
        DuplicateCandidateItem keep,
        IReadOnlyList<DuplicateCandidateItem> toDispose)
    {
        ArgumentNullException.ThrowIfNull(keep);
        ArgumentNullException.ThrowIfNull(toDispose);

        var keepTags = new HashSet<string>(keep.ManualTags, StringComparer.OrdinalIgnoreCase);
        var addedTags = new List<string>();
        var addedTagSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var keepVirtualIds = new HashSet<long>(keep.VirtualFolderIds);
        var addedVirtualNames = new List<string>();
        var addedVirtualIds = new HashSet<long>();

        int? bestRating = keep.PersonalRating;

        foreach (var item in toDispose)
        {
            if (item.ImageMetaId == keep.ImageMetaId)
                continue;

            if (item.PersonalRating is { } r && (!bestRating.HasValue || r > bestRating.Value))
                bestRating = r;

            foreach (var tag in item.ManualTags)
            {
                if (string.IsNullOrWhiteSpace(tag))
                    continue;
                if (!keepTags.Contains(tag) && addedTagSet.Add(tag))
                    addedTags.Add(tag);
            }

            var vfCount = Math.Min(item.VirtualFolderIds.Count, item.VirtualFolderNames.Count);
            for (var i = 0; i < vfCount; i++)
            {
                var vfId = item.VirtualFolderIds[i];
                if (!keepVirtualIds.Contains(vfId) && addedVirtualIds.Add(vfId))
                    addedVirtualNames.Add(item.VirtualFolderNames[i]);
            }
        }

        return new DuplicateMetadataMergePreview(
            addedTags,
            keep.PersonalRating,
            bestRating,
            addedVirtualNames);
    }

    public static string FormatStrategyDisplayName(DuplicateKeepStrategy strategy) => strategy switch
    {
        DuplicateKeepStrategy.QualityFirst => "画质优先（分辨率 → 无损格式 → 体积）",
        DuplicateKeepStrategy.BaselinePoolAFirst => "基准池 A 优先（同池内画质优先）",
        DuplicateKeepStrategy.LargestFileSizeFirst => "最大文件体积优先",
        DuplicateKeepStrategy.OldestImportedFirst => "最早入库优先",
        DuplicateKeepStrategy.NewestImportedFirst => "最新入库优先",
        DuplicateKeepStrategy.ShortestPathFirst => "路径层级更浅优先",
        _ => "画质优先"
    };

    private static int CompareQualityFirst(DuplicateCandidateItem left, DuplicateCandidateItem right)
    {
        // 1. 像素分辨率优先
        var cmp = right.Pixels.CompareTo(left.Pixels);
        if (cmp != 0) return cmp;

        // 2. 格式无损/高保真等级优先
        cmp = GetFormatQualityRank(right.Extension).CompareTo(GetFormatQualityRank(left.Extension));
        if (cmp != 0) return cmp;

        // 3. 文件体积优先（同分辨率同格式下压缩损失更少）
        cmp = right.FileSize.CompareTo(left.FileSize);
        if (cmp != 0) return cmp;

        // 4. 个人评分更高优先
        cmp = (right.PersonalRating ?? 0).CompareTo(left.PersonalRating ?? 0);
        if (cmp != 0) return cmp;

        // 5. 已有人工整理资产更多优先（合集权重 2 + 手动标签权重 1）
        var leftCuration = left.ManualTags.Count + left.VirtualFolderIds.Count * 2;
        var rightCuration = right.ManualTags.Count + right.VirtualFolderIds.Count * 2;
        cmp = rightCuration.CompareTo(leftCuration);
        if (cmp != 0) return cmp;

        // 6. 跨目录对照时同质情况下优先保留基准池 A
        cmp = GetPoolKeepRank(right.PoolRole).CompareTo(GetPoolKeepRank(left.PoolRole));
        if (cmp != 0) return cmp;

        // 7. 入库更早优先
        cmp = left.CreatedAt.CompareTo(right.CreatedAt);
        if (cmp != 0) return cmp;

        // 8. 路径更短、ID 更小作为完全确定性决胜条件
        cmp = left.FilePath.Length.CompareTo(right.FilePath.Length);
        if (cmp != 0) return cmp;

        return left.ImageMetaId.CompareTo(right.ImageMetaId);
    }

    private static int GetPoolKeepRank(DuplicatePoolRole role) => role switch
    {
        DuplicatePoolRole.BaselineA => 2,
        DuplicatePoolRole.Single => 1,
        _ => 0
    };

    private static int GetPathDepth(string path)
    {
        if (string.IsNullOrEmpty(path))
            return int.MaxValue;
        var depth = 0;
        foreach (var ch in path)
        {
            if (ch is '\\' or '/')
                depth++;
        }
        return depth;
    }
}
