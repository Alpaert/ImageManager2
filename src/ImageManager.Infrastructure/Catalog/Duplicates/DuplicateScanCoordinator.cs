using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Dapper;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog.Duplicates;
using ImageManager.Core.Search;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Search;
using ImageManager.Infrastructure.Services;

namespace ImageManager.Infrastructure.Catalog.Duplicates;

/// <summary>
/// 三档重复图片查重编排引擎：
/// - 统一复用 ISearchScopeResolver 支持「单范围」与「跨目录 A vs B 对照」；
/// - 顺序执行 Tier 1 (MD5) → Tier 2 (Perceptual 侧车 MIH) → Tier 3 (SSCD 侧车 BQ1+SQ8)；
/// - 产出全库互斥重复组（任意图片最多归属一组）与准确索引覆盖率遥测。
/// </summary>
public sealed class DuplicateScanCoordinator
{
    private const int HashBatchBackfillSize = 200;

    private readonly IDbContextFactory _dbFactory;
    private readonly ISearchScopeResolver _scopeResolver;
    private readonly IDuplicateIgnoreRepository _ignoreRepository;
    private readonly ILightweightFeatureSidecarStore? _lightweightSidecar;
    private readonly ISidecarVectorStore? _sidecarVectorStore;
    private readonly DuplicateCandidateHydrator _hydrator;

    public DuplicateScanCoordinator(
        IDbContextFactory dbFactory,
        ISearchScopeResolver scopeResolver,
        IDuplicateIgnoreRepository ignoreRepository,
        ILightweightFeatureSidecarStore? lightweightSidecar = null,
        ISidecarVectorStore? sidecarVectorStore = null)
    {
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
        _scopeResolver = scopeResolver ?? throw new ArgumentNullException(nameof(scopeResolver));
        _ignoreRepository = ignoreRepository ?? throw new ArgumentNullException(nameof(ignoreRepository));
        _lightweightSidecar = lightweightSidecar;
        _sidecarVectorStore = sidecarVectorStore;
        _hydrator = new DuplicateCandidateHydrator(dbFactory);
    }

    public Task<DuplicateScanResult> ScanAsync(
        DuplicateScanRequest request,
        IProgress<DuplicateScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(() => ScanCoreAsync(request, progress, ct), CancellationToken.None);
    }

    private async Task<DuplicateScanResult> ScanCoreAsync(
        DuplicateScanRequest request,
        IProgress<DuplicateScanProgress>? progress,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var watch = Stopwatch.StartNew();

        try
        {
            // 1. 解析作用域（单范围或跨目录 A vs B）
            progress?.Report(new DuplicateScanProgress("Scope", 0, 1, "正在解析查重范围…"));
            var scopeFilter = await ResolveScopeFilterAsync(request, ct).ConfigureAwait(false);
            var ignoredPairs = await _ignoreRepository.LoadIgnoredPairSetAsync(ct).ConfigureAwait(false);

            // 2. 流式扫描轻量目录元数据（不加载路径）
            progress?.Report(new DuplicateScanProgress("Catalog", 0, 1, "正在统计范围内图片与哈希覆盖率…"));
            var catalog = await StreamScopedLightRowsAsync(scopeFilter, ct).ConfigureAwait(false);
            if (catalog.TotalScoped < 2 || (scopeFilter.IsCrossPool && catalog.PoolBCount == 0))
            {
                return new DuplicateScanResult([], new DuplicateScanCoverage(
                    catalog.TotalScoped, catalog.PoolACount, catalog.PoolBCount,
                    catalog.Md5ReadyCount, 0, 0, 0, watch.ElapsedMilliseconds));
            }

            var ignoredSkippedTotal = 0;

            // 3. Tier 1: 精确重复 (MD5)
            var exactClusters = new List<List<long>>();
            var exactRepByMember = new Dictionary<long, long>();
            var exactMembersByRep = new Dictionary<long, List<long>>();
            var tier1SkipIds = new HashSet<long>();
            var md5ReadyCount = catalog.Md5ReadyCount;

            if (request.EnableExactMd5)
            {
                progress?.Report(new DuplicateScanProgress("ExactMd5", 0, catalog.TotalScoped, "阶段 1/3：检测精确重复 (MD5)…"));
                var md5Result = await RunTier1ExactMd5Async(catalog, scopeFilter, ignoredPairs, progress, ct).ConfigureAwait(false);
                exactClusters = md5Result.Clusters;
                md5ReadyCount = md5Result.FinalMd5ReadyCount;
                ignoredSkippedTotal += md5Result.IgnoredSkipped;

                foreach (var cluster in exactClusters)
                {
                    var rep = cluster[0];
                    exactMembersByRep[rep] = cluster;
                    foreach (var id in cluster)
                    {
                        exactRepByMember[id] = rep;
                        if (id != rep)
                            tier1SkipIds.Add(id);
                    }
                }
            }

            // 4. Tier 2: 视觉相似 (Perceptual 侧车 MIH)
            var perceptualClusters = new List<MedoidCluster>();
            var perceptualIndexedCount = 0;
            if (request.EnablePerceptual && _lightweightSidecar is LightweightFeatureSidecarStore percStore)
            {
                progress?.Report(new DuplicateScanProgress("Perceptual", 0, 1, "阶段 2/3：同步并检索感知指纹侧车…"));
                await percStore.EnsurePerceptualSyncedAsync(ct).ConfigureAwait(false);
                var percOut = await percStore.FindPerceptualNearDuplicatesAsync(
                    scopeFilter, tier1SkipIds, request.Sensitivity, ignoredPairs, ct).ConfigureAwait(false);
                perceptualIndexedCount = percOut.IndexedInScopeCount;
                ignoredSkippedTotal += percOut.IgnoredPairsSkipped;
                perceptualClusters = DuplicateClusterGraph.BuildMedoidClusters(percOut.Edges, ct);
            }

            // 5. Tier 3: 派生图重复 (SSCD 512d 侧车 BQ1+SQ8)
            var sscdClusters = new List<MedoidCluster>();
            var sscdIndexedCount = 0;
            if (request.EnableSscd && _sidecarVectorStore is SidecarVectorStore vecStore)
            {
                progress?.Report(new DuplicateScanProgress("Sscd", 0, 1, "阶段 3/3：同步并检索 SSCD 派生图侧车…"));
                await vecStore.EnsureSyncedFromDatabaseAsync(
                    SscdEmbeddingService.ModelKey,
                    SscdEmbeddingService.ModelVersion,
                    SscdEmbeddingService.Dimension,
                    ct).ConfigureAwait(false);

                var tier12SkipIds = new HashSet<long>(tier1SkipIds);
                foreach (var pc in perceptualClusters)
                {
                    foreach (var member in pc.MemberImageIds)
                    {
                        if (member != pc.AnchorImageId)
                            tier12SkipIds.Add(member);
                    }
                }

                var sscdOut = await vecStore.FindDerivativeDuplicatesAsync(
                    SscdEmbeddingService.ModelKey,
                    SscdEmbeddingService.ModelVersion,
                    SscdEmbeddingService.Dimension,
                    scopeFilter,
                    tier12SkipIds,
                    request.Sensitivity,
                    ignoredPairs,
                    ct).ConfigureAwait(false);
                sscdIndexedCount = sscdOut.IndexedInScopeCount;
                ignoredSkippedTotal += sscdOut.IgnoredPairsSkipped;
                sscdClusters = DuplicateClusterGraph.BuildMedoidClusters(sscdOut.Edges, ct);
            }

            // 6. 合并为全局互斥组并执行跨池过滤
            progress?.Report(new DuplicateScanProgress("Merge", 0, 1, "正在整理去重分组并水合元数据…"));
            var rawGroups = AssembleDisjointGroups(exactMembersByRep, perceptualClusters, sscdClusters, scopeFilter);

            var allCandidateIds = new HashSet<long>();
            foreach (var g in rawGroups)
            {
                foreach (var id in g.Members.Keys)
                    allCandidateIds.Add(id);
            }

            var hydrated = await _hydrator.HydrateExistingAsync(allCandidateIds, ct).ConfigureAwait(false);

            // 7. 构建最终 DuplicateGroup（应用画质优先自动推荐与排序）
            var finalGroups = BuildFinalGroups(rawGroups, hydrated, scopeFilter, request.InitialKeepStrategy);

            var coverage = new DuplicateScanCoverage(
                catalog.TotalScoped,
                catalog.PoolACount,
                catalog.PoolBCount,
                md5ReadyCount,
                perceptualIndexedCount,
                sscdIndexedCount,
                ignoredSkippedTotal,
                watch.ElapsedMilliseconds);

            progress?.Report(new DuplicateScanProgress(
                "Completed", finalGroups.Count, finalGroups.Count,
                $"扫描完成：检出 {finalGroups.Count} 组重复图（耗时 {watch.ElapsedMilliseconds} ms）"));

            return new DuplicateScanResult(finalGroups, coverage, Cancelled: false);
        }
        catch (OperationCanceledException)
        {
            return new DuplicateScanResult([], new DuplicateScanCoverage(0, 0, 0, 0, 0, 0, 0, watch.ElapsedMilliseconds), Cancelled: true);
        }
    }

    private async Task<DuplicateScopeFilter> ResolveScopeFilterAsync(DuplicateScanRequest request, CancellationToken ct)
    {
        if (request.ScopeMode == DuplicateScopeMode.SingleScope)
        {
            var scope = await _scopeResolver.ResolveSelectionAsync(
                request.SingleScope, request.CurrentLocation, ct).ConfigureAwait(false);
            return DuplicateScopeFilter.ForSingle(scope.AllowedImageMetaIds, scope.IsUnrestricted);
        }

        var scopeA = await _scopeResolver.ResolveSelectionAsync(
            request.PoolAScope ?? SearchScopeSelection.AllLibrary(), request.CurrentLocation, ct).ConfigureAwait(false);
        var scopeB = await _scopeResolver.ResolveSelectionAsync(
            request.PoolBScope ?? SearchScopeSelection.CurrentRecursive, request.CurrentLocation, ct).ConfigureAwait(false);

        var poolBTakesPrecedence = false;
        if (scopeA.IsUnrestricted && !scopeB.IsUnrestricted)
        {
            poolBTakesPrecedence = true;
        }
        else if (!scopeA.IsUnrestricted && !scopeB.IsUnrestricted &&
                 scopeA.AllowedBitmap is { } bmpA &&
                 scopeB.AllowedBitmap is { } bmpB &&
                 !bmpB.IsEmpty &&
                 bmpB.Count < bmpA.Count)
        {
            poolBTakesPrecedence = bmpB.And(bmpA).Count == bmpB.Count;
        }

        return DuplicateScopeFilter.ForCrossPool(
            scopeA.AllowedImageMetaIds,
            scopeA.IsUnrestricted,
            scopeB.AllowedImageMetaIds,
            scopeB.IsUnrestricted,
            request.IncludeWithinPoolBDuplicates,
            poolBTakesPrecedence);
    }

    private readonly record struct LightCatalogRow(long Id, long FileSize, string? FileHash, byte PoolFlag);

    private sealed record ScopedCatalogSnapshot(
        List<LightCatalogRow> Rows,
        int TotalScoped,
        int PoolACount,
        int PoolBCount,
        int Md5ReadyCount);

    private async Task<ScopedCatalogSnapshot> StreamScopedLightRowsAsync(DuplicateScopeFilter filter, CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            using var conn = _dbFactory.CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Id, FileSize, FileHash FROM ImageMeta";
            using var reader = cmd.ExecuteReader();

            var rows = new List<LightCatalogRow>(4096);
            int total = 0, poolA = 0, poolB = 0, md5Ready = 0;

            while (reader.Read())
            {
                if ((total & 0x3FFF) == 0)
                    ct.ThrowIfCancellationRequested();

                var id = reader.GetInt64(0);
                var poolFlag = filter.Classify(id);
                if (poolFlag == 0)
                    continue;

                var fileSize = reader.IsDBNull(1) ? 0L : reader.GetInt64(1);
                var fileHash = reader.IsDBNull(2) ? null : reader.GetString(2);
                if (string.IsNullOrWhiteSpace(fileHash))
                    fileHash = null;
                else
                    md5Ready++;

                total++;
                if (poolFlag == 2) poolB++;
                else poolA++;

                rows.Add(new LightCatalogRow(id, fileSize, fileHash, poolFlag));
            }

            return new ScopedCatalogSnapshot(rows, total, poolA, poolB, md5Ready);
        }, ct).ConfigureAwait(false);
    }

    private async Task<(List<List<long>> Clusters, int FinalMd5ReadyCount, int IgnoredSkipped)> RunTier1ExactMd5Async(
        ScopedCatalogSnapshot catalog,
        DuplicateScopeFilter filter,
        HashSet<(long, long)> ignoredPairs,
        IProgress<DuplicateScanProgress>? progress,
        CancellationToken ct)
    {
        var hashGroups = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        var sizeCounts = new Dictionary<long, int>(catalog.Rows.Count);
        var unhashedRows = new List<LightCatalogRow>();
        var zeroSizeUnhashedIds = new List<long>();

        foreach (var row in catalog.Rows)
        {
            ct.ThrowIfCancellationRequested();
            if (row.FileSize > 0)
                sizeCounts[row.FileSize] = sizeCounts.GetValueOrDefault(row.FileSize) + 1;

            if (row.FileHash is not null)
            {
                if (!hashGroups.TryGetValue(row.FileHash, out var list))
                {
                    list = new List<long>(2);
                    hashGroups[row.FileHash] = list;
                }
                list.Add(row.Id);
            }
            else if (row.FileSize <= 0)
            {
                zeroSizeUnhashedIds.Add(row.Id);
            }
            else
            {
                unhashedRows.Add(row);
            }
        }

        // 对极少数库内 FileSize=0 且无哈希的记录，按需探测磁盘大小再纳入剪枝
        if (zeroSizeUnhashedIds.Count > 0)
        {
            var pathMap = await _scopeResolver.GetPathsByIdsAsync(zeroSizeUnhashedIds, ct).ConfigureAwait(false);
            foreach (var row in catalog.Rows.Where(r => r.FileHash is null && r.FileSize <= 0))
            {
                ct.ThrowIfCancellationRequested();
                if (!pathMap.TryGetValue(row.Id, out var path) || !TryReadFileLength(path, out var diskLen) || diskLen <= 0)
                    continue;
                sizeCounts[diskLen] = sizeCounts.GetValueOrDefault(diskLen) + 1;
                unhashedRows.Add(row with { FileSize = diskLen });
            }
        }

        // 仅对 FileSize 出现 ≥2 次的缺哈希候选文件并行补算 MD5 并回写数据库
        var toCompute = unhashedRows.Where(r => sizeCounts.GetValueOrDefault(r.FileSize) >= 2).ToList();
        var md5Ready = catalog.Md5ReadyCount;

        if (toCompute.Count > 0)
        {
            var pathsById = await _scopeResolver.GetPathsByIdsAsync(toCompute.Select(r => r.Id).ToArray(), ct).ConfigureAwait(false);
            var computed = new ConcurrentBag<(long Id, long Size, string Hash)>();
            var processed = 0;

            await Parallel.ForEachAsync(
                toCompute,
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (row, token) =>
                {
                    if (!pathsById.TryGetValue(row.Id, out var path))
                        return;

                    var hash = await TryComputeMd5Async(path, token).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(hash))
                        computed.Add((row.Id, row.FileSize, hash));

                    var done = Interlocked.Increment(ref processed);
                    if ((done & 0x3F) == 0 || done == toCompute.Count)
                        progress?.Report(new DuplicateScanProgress("ExactMd5", done, toCompute.Count, $"阶段 1/3：补算同体积候选 MD5 ({done}/{toCompute.Count})…"));
                }).ConfigureAwait(false);

            var computedList = computed.ToList();
            md5Ready += computedList.Count;
            foreach (var item in computedList)
            {
                if (!hashGroups.TryGetValue(item.Hash, out var list))
                {
                    list = new List<long>(2);
                    hashGroups[item.Hash] = list;
                }
                list.Add(item.Id);
            }

            if (computedList.Count > 0)
                await BackfillComputedMd5Async(computedList, ct).ConfigureAwait(false);
        }

        // 过滤已忽略对，保留 ≥2 张成员的精确重复组
        var clusters = new List<List<long>>();
        var ignoredSkipped = 0;

        foreach (var group in hashGroups.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (group.Count < 2)
                continue;

            if (ignoredPairs.Count == 0)
            {
                clusters.Add(group);
                continue;
            }

            // 存在忽略记录时，经非忽略边切分精确组
            var edges = new List<SimilarityClusterEdge>();
            for (var i = 0; i < group.Count; i++)
            {
                for (var j = i + 1; j < group.Count; j++)
                {
                    if (ignoredPairs.Contains(DuplicateClusterGraph.NormalizePair(group[i], group[j])))
                    {
                        ignoredSkipped++;
                        continue;
                    }
                    edges.Add(new SimilarityClusterEdge(group[i], group[j], 1.0f, DuplicateMatchTier.ExactMd5, "MD5 完全一致"));
                }
            }

            foreach (var sub in DuplicateClusterGraph.BuildMedoidClusters(edges, ct))
                clusters.Add(sub.MemberImageIds.ToList());
        }

        return (clusters, md5Ready, ignoredSkipped);
    }

    private sealed class DisjointRawGroup
    {
        public Dictionary<long, (DuplicateMatchTier Tier, float Score, string Reason)> Members { get; } = new();
    }

    private static List<DisjointRawGroup> AssembleDisjointGroups(
        Dictionary<long, List<long>> exactMembersByRep,
        List<MedoidCluster> perceptualClusters,
        List<MedoidCluster> sscdClusters,
        DuplicateScopeFilter filter)
    {
        var groups = new List<DisjointRawGroup>();
        var groupByNode = new Dictionary<long, DisjointRawGroup>();

        void AddExactCluster(long repId)
        {
            if (!exactMembersByRep.TryGetValue(repId, out var members))
                return;
            if (groupByNode.ContainsKey(repId))
                return;

            var g = new DisjointRawGroup();
            foreach (var id in members)
            {
                g.Members[id] = (DuplicateMatchTier.ExactMd5, 1.0f, "MD5 完全一致");
                groupByNode[id] = g;
            }
            groups.Add(g);
        }

        void MergeMedoidCluster(MedoidCluster cluster)
        {
            // 若该聚类锚点或任意成员已在已有组内，优先并入该组；否则新建组
            DisjointRawGroup? target = null;
            foreach (var id in cluster.MemberImageIds)
            {
                if (groupByNode.TryGetValue(id, out var existing))
                {
                    target = existing;
                    break;
                }
            }

            if (target is null)
            {
                target = new DisjointRawGroup();
                groups.Add(target);
            }

            foreach (var id in cluster.MemberImageIds)
            {
                if (groupByNode.TryGetValue(id, out var other) && !ReferenceEquals(other, target))
                {
                    // 将另一组（如精确重复组）整体并入 target，保持严格互斥
                    foreach (var kv in other.Members)
                    {
                        target.Members[kv.Key] = kv.Value;
                        groupByNode[kv.Key] = target;
                    }
                    other.Members.Clear();
                    continue;
                }

                var (score, tier, reason) = cluster.MemberMatchMeta.TryGetValue(id, out var meta)
                    ? meta
                    : (cluster.MaxScore,
                       cluster.MemberMatchMeta.Count > 0 ? cluster.MemberMatchMeta.Values.First().Tier : DuplicateMatchTier.Perceptual,
                       cluster.MemberMatchMeta.Count > 0 ? cluster.MemberMatchMeta.Values.First().Reason : "相似主锚点");

                if (!target.Members.ContainsKey(id))
                {
                    target.Members[id] = (tier, score, reason);
                    groupByNode[id] = target;
                }

                // 若该节点本身代表一个精确 MD5 组，顺带把其余精确副本拉进同一组
                if (exactMembersByRep.TryGetValue(id, out var exactSiblings))
                {
                    foreach (var sibling in exactSiblings)
                    {
                        if (!target.Members.ContainsKey(sibling))
                        {
                            target.Members[sibling] = (DuplicateMatchTier.ExactMd5, 1.0f, "MD5 完全一致");
                            groupByNode[sibling] = target;
                        }
                    }
                }
            }
        }

        // 先放 Tier 1 精确组，再并入 Tier 2 感知聚类与 Tier 3 SSCD 派生图聚类
        foreach (var repId in exactMembersByRep.Keys)
            AddExactCluster(repId);
        foreach (var pc in perceptualClusters)
            MergeMedoidCluster(pc);
        foreach (var sc in sscdClusters)
            MergeMedoidCluster(sc);

        var surviving = new List<DisjointRawGroup>(groups.Count);
        foreach (var g in groups)
        {
            if (g.Members.Count < 2)
                continue;

            if (filter.IsCrossPool)
            {
                bool hasA = false, hasB = false;
                foreach (var id in g.Members.Keys)
                {
                    var role = filter.Classify(id);
                    if (role == 1) hasA = true;
                    else if (role == 2) hasB = true;
                }

                if (!hasB) continue;
                if (!filter.IncludeWithinPoolB && !hasA) continue;
            }

            surviving.Add(g);
        }

        return surviving;
    }

    private static List<DuplicateGroup> BuildFinalGroups(
        List<DisjointRawGroup> rawGroups,
        Dictionary<long, DuplicateCandidateHydrator.RawCandidateMetadata> hydrated,
        DuplicateScopeFilter filter,
        DuplicateKeepStrategy initialStrategy)
    {
        var results = new List<DuplicateGroup>(rawGroups.Count);
        var groupIndex = 1;

        foreach (var raw in rawGroups)
        {
            var candidates = new List<DuplicateCandidateItem>(raw.Members.Count);
            foreach (var (id, (tier, score, reason)) in raw.Members)
            {
                if (!hydrated.TryGetValue(id, out var meta))
                    continue;
                var role = filter.ToPoolRole(filter.Classify(id));
                candidates.Add(DuplicateCandidateHydrator.ToCandidateItem(meta, role, tier, score, reason));
            }

            if (candidates.Count < 2)
                continue;

            if (filter.IsCrossPool)
            {
                var hasA = candidates.Any(c => c.PoolRole == DuplicatePoolRole.BaselineA);
                var hasB = candidates.Any(c => c.PoolRole == DuplicatePoolRole.CandidateB);
                if (!hasB || (!filter.IncludeWithinPoolB && !hasA))
                    continue;
            }

            var recommended = DuplicateKeepPolicy.SelectRecommendedKeep(candidates, initialStrategy);
            candidates.Sort((a, b) =>
            {
                if (a.ImageMetaId == recommended.ImageMetaId) return -1;
                if (b.ImageMetaId == recommended.ImageMetaId) return 1;
                return DuplicateKeepPolicy.CompareForKeep(a, b, initialStrategy);
            });

            var firstHash = candidates[0].FileHash;
            var allExactMd5 = !string.IsNullOrWhiteSpace(firstHash) &&
                              candidates.All(c => string.Equals(c.FileHash, firstHash, StringComparison.OrdinalIgnoreCase));

            var groupTier = allExactMd5
                ? DuplicateMatchTier.ExactMd5
                : candidates.Any(c => c.MatchTier == DuplicateMatchTier.SscdDerivative)
                    ? DuplicateMatchTier.SscdDerivative
                    : DuplicateMatchTier.Perceptual;

            var maxSim = allExactMd5 ? 1.0f : candidates.Max(c => c.SimilarityScore);
            results.Add(new DuplicateGroup(
                $"DUP-{groupIndex++:D5}",
                groupTier,
                candidates,
                recommended.ImageMetaId,
                maxSim));
        }

        results.Sort((left, right) =>
        {
            var tierCmp = left.GroupTier.CompareTo(right.GroupTier);
            if (tierCmp != 0) return tierCmp;
            var simCmp = right.MaxSimilarityScore.CompareTo(left.MaxSimilarityScore);
            if (simCmp != 0) return simCmp;
            var leftReclaim = left.Items.Sum(i => i.FileSize) - (left.Items.FirstOrDefault(i => i.ImageMetaId == left.RecommendedKeepImageId)?.FileSize ?? 0);
            var rightReclaim = right.Items.Sum(i => i.FileSize) - (right.Items.FirstOrDefault(i => i.ImageMetaId == right.RecommendedKeepImageId)?.FileSize ?? 0);
            return rightReclaim.CompareTo(leftReclaim);
        });

        return results;
    }

    private async Task BackfillComputedMd5Async(List<(long Id, long Size, string Hash)> items, CancellationToken ct)
    {
        try
        {
            using var lease = await MetadataWriteCoordinator.EnterAsync(_dbFactory, ct).ConfigureAwait(false);
            using var conn = _dbFactory.CreateConnection();
            foreach (var batch in items.Chunk(HashBatchBackfillSize))
            {
                ct.ThrowIfCancellationRequested();
                using var txn = conn.BeginTransaction(deferred: false);
                var now = DateTime.UtcNow;
                foreach (var (id, size, hash) in batch)
                {
                    await conn.ExecuteAsync(new CommandDefinition(
                        """
                        UPDATE ImageMeta
                        SET FileHash = @Hash,
                            FileSize = CASE WHEN FileSize <= 0 THEN @Size ELSE FileSize END,
                            UpdatedAt = @Now
                        WHERE Id = @Id AND (FileHash IS NULL OR length(FileHash) = 0);
                        UPDATE ImageEmbedding
                        SET FileHash = @Hash
                        WHERE ImageMetaId = @Id
                          AND FileHash IS NULL
                          AND SourceFileSize = @Size;
                        """,
                        new { Id = id, Size = size, Hash = hash, Now = now },
                        txn,
                        cancellationToken: ct)).ConfigureAwait(false);
                }
                txn.Commit();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Warn($"[DuplicateScan] 回写补算 MD5 失败（不影响本次查重结果）: {ex.Message}");
        }
    }

    private static bool TryReadFileLength(string path, out long length)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                length = -1;
                return false;
            }
            length = info.Length;
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[DuplicateScan] 读取文件大小失败 ({path}): {ex.Message}");
            length = -1;
            return false;
        }
    }

    private static async Task<string?> TryComputeMd5Async(string path, CancellationToken ct)
    {
        try
        {
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                using var stream = File.OpenRead(path);
                var hash = MD5.HashData(stream);
                return Convert.ToHexString(hash).ToLowerInvariant();
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            AppLogger.Warn($"[DuplicateScan] 计算 MD5 失败 ({path}): {ex.Message}");
            return null;
        }
    }
}
