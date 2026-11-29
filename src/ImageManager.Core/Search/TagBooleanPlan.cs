namespace ImageManager.Core.Search;

/// <summary>
/// 一个逻辑标签名在数据库中解析出的整型 TagId 组（兼容历史库中大小写重复项）及其命中估算行数。
/// </summary>
public sealed record ResolvedTagGroup(
    string NormalizedName,
    IReadOnlyList<long> TagIds,
    long EstimatedCount);

public enum TagBooleanPlanKind
{
    Empty,
    DriveByIncludeAll,
    DriveByIncludeAny,
    ExcludeOnly
}

/// <summary>
/// 多条件 Tag 布尔查询的纯整型执行计划：以最稀有必含标签组驱动，其余条件转为整型 EXISTS/NOT EXISTS。
/// </summary>
public sealed record TagBooleanExecutionPlan(
    TagBooleanPlanKind Kind,
    ResolvedTagGroup? DriverGroup,
    IReadOnlyList<ResolvedTagGroup> AdditionalIncludeAllGroups,
    IReadOnlyList<long> IncludeAnyTagIds,
    IReadOnlyList<long> ExcludeTagIds)
{
    public static TagBooleanExecutionPlan Empty { get; } =
        new(TagBooleanPlanKind.Empty, null, [], [], []);
}

/// <summary>
/// 纯内存 Tag 布尔执行计划生成器：负责去重、缺失短路、冲突短路（必含与排除重合）以及最稀有标签驱动排序。
/// </summary>
public static class TagBooleanPlanner
{
    public static List<string> NormalizeDistinctNames(IEnumerable<string>? names)
    {
        if (names is null)
            return [];

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in names)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var trimmed = raw.Trim();
            if (seen.Add(trimmed))
                result.Add(trimmed);
        }

        return result;
    }

    public static TagBooleanExecutionPlan BuildPlan(
        IReadOnlyList<string> includeAllNames,
        IReadOnlyList<string> includeAnyNames,
        IReadOnlyList<string> excludeNames,
        IReadOnlyDictionary<string, ResolvedTagGroup> resolvedLookup)
    {
        var excludeIds = FlattenResolvedIds(excludeNames, resolvedLookup);
        var excludeSet = excludeIds.Count > 0 ? new HashSet<long>(excludeIds) : null;

        var includeAllGroups = new List<ResolvedTagGroup>(includeAllNames.Count);
        foreach (var name in includeAllNames)
        {
            if (!resolvedLookup.TryGetValue(name, out var group) || group.TagIds.Count == 0)
                return TagBooleanExecutionPlan.Empty;

            // 若某个必含标签组的所有 TagId 都在排除集合中，结果必然为空，直接短路。
            if (excludeSet is not null && group.TagIds.All(excludeSet.Contains))
                return TagBooleanExecutionPlan.Empty;

            includeAllGroups.Add(group);
        }

        IReadOnlyList<long> includeAnyIds = [];
        if (includeAnyNames.Count > 0)
        {
            var rawAnyIds = FlattenResolvedIds(includeAnyNames, resolvedLookup);
            if (excludeSet is not null && rawAnyIds.Count > 0)
                rawAnyIds = rawAnyIds.Where(id => !excludeSet.Contains(id)).ToList();

            if (rawAnyIds.Count == 0)
                return TagBooleanExecutionPlan.Empty;

            includeAnyIds = rawAnyIds;
        }

        if (includeAllGroups.Count > 0)
        {
            includeAllGroups.Sort(static (left, right) =>
            {
                var cmp = left.EstimatedCount.CompareTo(right.EstimatedCount);
                if (cmp != 0)
                    return cmp;
                return left.TagIds[0].CompareTo(right.TagIds[0]);
            });

            var driver = includeAllGroups[0];
            var additional = includeAllGroups.Count > 1
                ? includeAllGroups.GetRange(1, includeAllGroups.Count - 1)
                : (IReadOnlyList<ResolvedTagGroup>)[];

            return new TagBooleanExecutionPlan(
                TagBooleanPlanKind.DriveByIncludeAll,
                driver,
                additional,
                includeAnyIds,
                excludeIds);
        }

        if (includeAnyIds.Count > 0)
        {
            return new TagBooleanExecutionPlan(
                TagBooleanPlanKind.DriveByIncludeAny,
                null,
                [],
                includeAnyIds,
                excludeIds);
        }

        return new TagBooleanExecutionPlan(
            TagBooleanPlanKind.ExcludeOnly,
            null,
            [],
            [],
            excludeIds);
    }

    private static List<long> FlattenResolvedIds(
        IReadOnlyList<string> names,
        IReadOnlyDictionary<string, ResolvedTagGroup> resolvedLookup)
    {
        if (names.Count == 0)
            return [];

        var seen = new HashSet<long>();
        var ids = new List<long>(names.Count);
        foreach (var name in names)
        {
            if (!resolvedLookup.TryGetValue(name, out var group))
                continue;

            foreach (var id in group.TagIds)
            {
                if (seen.Add(id))
                    ids.Add(id);
            }
        }

        ids.Sort();
        return ids;
    }
}
