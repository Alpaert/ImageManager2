using ImageManager.Core.Catalog;

namespace ImageManager.Core.Search;

/// <summary>
/// 面向百万级检索的轻量整型范围描述符：用于在 Tag 布尔与侧车向量检索阶段直接按 ImageMetaId 过滤，避免百万条路径字符串拷贝。
/// </summary>
public sealed record SearchIdScope(
    bool IsUnrestricted,
    IReadOnlySet<long>? AllowedImageMetaIds)
{
    public static SearchIdScope Unrestricted { get; } = new(true, null);

    public bool Contains(long imageMetaId) =>
        IsUnrestricted || (AllowedImageMetaIds?.Contains(imageMetaId) ?? false);
}

/// <summary>
/// 统一搜索范围解析契约（供后续 Phase 2/3/4 下推至 Tag 位图与侧车向量检索引擎）。
/// </summary>
public interface ISearchScopeResolver
{
    Task<SearchIdScope> ResolveIdScopeAsync(
        BrowseLocation? location,
        bool recursive,
        CancellationToken ct = default);
}
