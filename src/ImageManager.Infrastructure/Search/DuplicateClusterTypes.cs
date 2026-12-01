using ImageManager.Core.Catalog.Duplicates;

namespace ImageManager.Infrastructure.Search;

/// <summary>
/// 统一单范围与跨目录 A vs B 对照的作用域判定器（MD5 / 感知 / SSCD 三档共享）：
/// - 单范围模式：返回 0=不在范围，1=在单范围内；
/// - 跨池模式：返回 0=不在范围，1=基准池 A，2=待检池 B；
///   当 Pool A 覆盖范围严格包含 Pool B（如「全图库 vs 新下载」）时，自动令 Pool B 优先，
///   使 EffectiveA = A \ B、EffectiveB = B，彻底避免全图库把待检目录吞掉。
/// </summary>
internal readonly struct DuplicateScopeFilter(
    bool isCrossPool,
    bool includeWithinPoolB,
    bool poolBTakesPrecedence,
    IReadOnlySet<long>? singleScopeIds,
    bool singleIsUnrestricted,
    IReadOnlySet<long>? poolAIds,
    bool poolAIsUnrestricted,
    IReadOnlySet<long>? poolBIds,
    bool poolBIsUnrestricted)
{
    public bool IsCrossPool { get; } = isCrossPool;
    public bool IncludeWithinPoolB { get; } = includeWithinPoolB;

    public static DuplicateScopeFilter ForSingle(IReadOnlySet<long>? allowedIds, bool isUnrestricted)
        => new(false, false, false, allowedIds, isUnrestricted, null, false, null, false);

    public static DuplicateScopeFilter ForCrossPool(
        IReadOnlySet<long>? poolAIds,
        bool poolAIsUnrestricted,
        IReadOnlySet<long>? poolBIds,
        bool poolBIsUnrestricted,
        bool includeWithinPoolB,
        bool poolBTakesPrecedence)
        => new(true, includeWithinPoolB, poolBTakesPrecedence, null, false, poolAIds, poolAIsUnrestricted, poolBIds, poolBIsUnrestricted);

    /// <summary>
    /// 分类图片所属作用域角色：0=排除，1=单范围或基准池 A，2=待检池 B。
    /// </summary>
    public byte Classify(long imageMetaId)
    {
        if (!IsCrossPool)
        {
            if (singleIsUnrestricted)
                return 1;
            return singleScopeIds is not null && singleScopeIds.Contains(imageMetaId) ? (byte)1 : (byte)0;
        }

        var inA = poolAIsUnrestricted || (poolAIds is not null && poolAIds.Contains(imageMetaId));
        var inB = poolBIsUnrestricted || (poolBIds is not null && poolBIds.Contains(imageMetaId));
        if (!inA && !inB)
            return 0;

        if (poolBTakesPrecedence)
            return inB ? (byte)2 : (byte)1;

        return inA ? (byte)1 : (byte)2;
    }

    public DuplicatePoolRole ToPoolRole(byte flag)
    {
        if (!IsCrossPool)
            return DuplicatePoolRole.Single;
        return flag == 2 ? DuplicatePoolRole.CandidateB : DuplicatePoolRole.BaselineA;
    }
}

internal readonly record struct SimilarityClusterEdge(
    long ImageIdA,
    long ImageIdB,
    float Score,
    DuplicateMatchTier Tier,
    string Reason);

internal sealed record SidecarClusterScanOutput(
    IReadOnlyList<SimilarityClusterEdge> Edges,
    int IndexedInScopeCount,
    int IgnoredPairsSkipped);

internal sealed record MedoidCluster(
    long AnchorImageId,
    IReadOnlyList<long> MemberImageIds,
    IReadOnlyDictionary<long, (float Score, DuplicateMatchTier Tier, string Reason)> MemberMatchMeta,
    float MaxScore);

/// <summary>
/// 带 Medoid 星型防雪球守卫的重复图聚类器：
/// 先提取连通分量，再对规模 > 2 的分量按度与边权和降序选取中心锚点做半径 ≤ 1 跳星型切分，
/// 彻底杜绝 A≈B≈C≈D 传递链式误聚。
/// </summary>
internal static class DuplicateClusterGraph
{
    public static (long Low, long High) NormalizePair(long idA, long idB)
        => idA < idB ? (idA, idB) : (idB, idA);

    public static List<MedoidCluster> BuildMedoidClusters(
        IEnumerable<SimilarityClusterEdge> edges,
        CancellationToken ct = default)
    {
        var adjacency = new Dictionary<long, Dictionary<long, (float Score, DuplicateMatchTier Tier, string Reason)>>();

        foreach (var edge in edges)
        {
            ct.ThrowIfCancellationRequested();
            if (edge.ImageIdA == edge.ImageIdB)
                continue;

            AddEdge(adjacency, edge.ImageIdA, edge.ImageIdB, edge.Score, edge.Tier, edge.Reason);
            AddEdge(adjacency, edge.ImageIdB, edge.ImageIdA, edge.Score, edge.Tier, edge.Reason);
        }

        if (adjacency.Count == 0)
            return [];

        var visited = new HashSet<long>(adjacency.Count);
        var clusters = new List<MedoidCluster>();
        var queue = new Queue<long>();

        foreach (var startNode in adjacency.Keys)
        {
            ct.ThrowIfCancellationRequested();
            if (!visited.Add(startNode))
                continue;

            var component = new List<long>();
            queue.Enqueue(startNode);
            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                component.Add(cur);
                if (!adjacency.TryGetValue(cur, out var neighbors))
                    continue;
                foreach (var next in neighbors.Keys)
                {
                    if (visited.Add(next))
                        queue.Enqueue(next);
                }
            }

            if (component.Count < 2)
                continue;

            if (component.Count == 2)
            {
                var a = component[0];
                var b = component[1];
                var meta = adjacency[a][b];
                clusters.Add(new MedoidCluster(
                    a,
                    [a, b],
                    new Dictionary<long, (float, DuplicateMatchTier, string)> { [b] = meta },
                    meta.Score));
                continue;
            }

            PartitionComponentByMedoid(component, adjacency, clusters, ct);
        }

        return clusters;
    }

    private static void PartitionComponentByMedoid(
        List<long> component,
        Dictionary<long, Dictionary<long, (float Score, DuplicateMatchTier Tier, string Reason)>> adjacency,
        List<MedoidCluster> output,
        CancellationToken ct)
    {
        var remaining = new HashSet<long>(component);

        while (remaining.Count >= 2)
        {
            ct.ThrowIfCancellationRequested();

            long bestAnchor = -1;
            int bestDegree = 0;
            double bestScoreSum = -1;

            foreach (var node in remaining)
            {
                var neighbors = adjacency[node];
                int activeDegree = 0;
                double scoreSum = 0;
                foreach (var kv in neighbors)
                {
                    if (!remaining.Contains(kv.Key))
                        continue;
                    activeDegree++;
                    scoreSum += kv.Value.Score;
                }

                if (activeDegree > bestDegree ||
                    (activeDegree == bestDegree && scoreSum > bestScoreSum) ||
                    (activeDegree == bestDegree && Math.Abs(scoreSum - bestScoreSum) < 1e-6 && (bestAnchor < 0 || node < bestAnchor)))
                {
                    bestDegree = activeDegree;
                    bestScoreSum = scoreSum;
                    bestAnchor = node;
                }
            }

            if (bestAnchor < 0 || bestDegree == 0)
                break;

            var members = new List<long>(bestDegree + 1) { bestAnchor };
            var matchMeta = new Dictionary<long, (float Score, DuplicateMatchTier Tier, string Reason)>(bestDegree);
            float maxScore = 0f;

            foreach (var kv in adjacency[bestAnchor])
            {
                if (!remaining.Contains(kv.Key))
                    continue;
                members.Add(kv.Key);
                matchMeta[kv.Key] = kv.Value;
                if (kv.Value.Score > maxScore)
                    maxScore = kv.Value.Score;
            }

            foreach (var id in members)
                remaining.Remove(id);

            output.Add(new MedoidCluster(bestAnchor, members, matchMeta, maxScore));
        }
    }

    private static void AddEdge(
        Dictionary<long, Dictionary<long, (float Score, DuplicateMatchTier Tier, string Reason)>> adjacency,
        long from,
        long to,
        float score,
        DuplicateMatchTier tier,
        string reason)
    {
        if (!adjacency.TryGetValue(from, out var map))
        {
            map = new Dictionary<long, (float, DuplicateMatchTier, string)>(2);
            adjacency[from] = map;
        }

        if (!map.TryGetValue(to, out var existing) || score > existing.Score)
            map[to] = (score, tier, reason);
    }
}
