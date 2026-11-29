using System.Collections;
using ImageManager.Core.Catalog;

namespace ImageManager.Core.Search;

/// <summary>
/// 将 CompressedIdBitmap 零拷贝适配为 IReadOnlySet&lt;long&gt;，
/// 使侧车检索层无需构造百万级 HashSet&lt;long&gt; 即可执行 O(log chunks) + O(1) 位图过滤。
/// </summary>
public sealed class CompressedIdBitmapSet(CompressedIdBitmap bitmap) : IReadOnlySet<long>
{
    public CompressedIdBitmap Bitmap { get; } = bitmap ?? throw new ArgumentNullException(nameof(bitmap));

    public int Count => (int)Math.Min(Bitmap.Count, int.MaxValue);

    public bool Contains(long item) => Bitmap.Contains(item);

    public IEnumerator<long> GetEnumerator() => Bitmap.EnumerateIds().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool IsProperSubsetOf(IEnumerable<long> other)
    {
        var otherSet = new HashSet<long>(other);
        return Count < otherSet.Count && Bitmap.EnumerateIds().All(otherSet.Contains);
    }

    public bool IsProperSupersetOf(IEnumerable<long> other)
    {
        var seen = new HashSet<long>();
        foreach (var item in other)
        {
            if (!Contains(item))
                return false;
            seen.Add(item);
        }
        return seen.Count < Count;
    }

    public bool IsSubsetOf(IEnumerable<long> other)
    {
        var otherSet = new HashSet<long>(other);
        return Bitmap.EnumerateIds().All(otherSet.Contains);
    }

    public bool IsSupersetOf(IEnumerable<long> other)
    {
        foreach (var item in other)
        {
            if (!Contains(item))
                return false;
        }
        return true;
    }

    public bool Overlaps(IEnumerable<long> other)
    {
        foreach (var item in other)
        {
            if (Contains(item))
                return true;
        }
        return false;
    }

    public bool SetEquals(IEnumerable<long> other)
    {
        var seen = new HashSet<long>();
        foreach (var item in other)
        {
            if (!Contains(item))
                return false;
            seen.Add(item);
        }
        return seen.Count == Count;
    }
}

/// <summary>
/// 面向百万级检索的轻量整型范围描述符：
/// 优先持有 Roaring 压缩位图（百万图仅 ~130 KB），避免百万条完整 FilePath 字符串与超大 HashSet 拷贝。
/// </summary>
public sealed record SearchIdScope(
    bool IsUnrestricted,
    IReadOnlySet<long>? AllowedImageMetaIds,
    CompressedIdBitmap? AllowedBitmap = null,
    int EstimatedCandidateCount = 0)
{
    public static SearchIdScope Unrestricted { get; } = new(true, null, null, 0);

    public static SearchIdScope Empty { get; } = new(false, new CompressedIdBitmapSet(CompressedIdBitmap.Empty), CompressedIdBitmap.Empty, 0);

    public static SearchIdScope FromBitmap(CompressedIdBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (bitmap.IsEmpty)
            return Empty;
        return new SearchIdScope(
            false,
            new CompressedIdBitmapSet(bitmap),
            bitmap,
            (int)Math.Min(bitmap.Count, int.MaxValue));
    }

    public bool IsEmpty =>
        !IsUnrestricted &&
        (AllowedBitmap is not null
            ? AllowedBitmap.IsEmpty
            : (AllowedImageMetaIds is null || AllowedImageMetaIds.Count == 0));

    public int EffectiveCount =>
        IsUnrestricted
            ? EstimatedCandidateCount
            : AllowedBitmap is not null
                ? (int)Math.Min(AllowedBitmap.Count, int.MaxValue)
                : (AllowedImageMetaIds?.Count ?? 0);

    public bool Contains(long imageMetaId) =>
        IsUnrestricted ||
        (AllowedBitmap is not null
            ? AllowedBitmap.Contains(imageMetaId)
            : (AllowedImageMetaIds?.Contains(imageMetaId) ?? false));

    public IReadOnlySet<long>? ToAllowedSet() =>
        IsUnrestricted
            ? null
            : AllowedImageMetaIds ?? (AllowedBitmap is not null ? new CompressedIdBitmapSet(AllowedBitmap) : null);

    public SearchIdScope Excluding(long excludedImageMetaId)
    {
        if (IsUnrestricted || IsEmpty || !Contains(excludedImageMetaId))
            return this;

        if (AllowedBitmap is not null)
        {
            var excluded = CompressedIdBitmap.FromSortedIds([excludedImageMetaId]);
            return FromBitmap(AllowedBitmap.AndNot(excluded));
        }

        if (AllowedImageMetaIds is not null)
        {
            var copy = new HashSet<long>(AllowedImageMetaIds);
            copy.Remove(excludedImageMetaId);
            return new SearchIdScope(false, copy, null, copy.Count);
        }

        return this;
    }
}

/// <summary>
/// 统一搜索范围解析契约：基于数据库覆盖索引直接生成压缩整型 ImageMetaId 位图范围，
/// 并支持仅对最终命中的 Top-K ID 批量回表映射 FilePath。
/// </summary>
public interface ISearchScopeResolver
{
    Task<SearchIdScope> ResolveIdScopeAsync(
        BrowseLocation? location,
        bool recursive,
        CancellationToken ct = default);

    Task<SearchIdScope> ResolveSelectionAsync(
        SearchScopeSelection selection,
        BrowseLocation? currentLocation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        return selection.Mode switch
        {
            SearchScopeMode.CurrentDirect => ResolveIdScopeAsync(currentLocation, recursive: false, ct),
            SearchScopeMode.CurrentRecursive => ResolveIdScopeAsync(currentLocation, recursive: true, ct),
            SearchScopeMode.AllLibrary => Task.FromResult(SearchIdScope.Unrestricted),
            _ => Task.FromResult(SearchIdScope.Empty)
        };
    }

    Task<Dictionary<long, string>> GetPathsByIdsAsync(
        IReadOnlyCollection<long> imageMetaIds,
        CancellationToken ct = default);

    Task<long?> GetImageIdByPathAsync(
        string filePath,
        CancellationToken ct = default);
}
