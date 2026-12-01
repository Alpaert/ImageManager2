using System.Collections.Concurrent;
using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.CompilerServices;
using ImageManager.Core.Catalog.Duplicates;

namespace ImageManager.Infrastructure.Search;

/// <summary>
/// 面向几十万～百万级图库的感知指纹近重复聚类内核：
/// 1) 瞬态只读 mmap 读取 perceptual_v1/records.bin 与 histograms.bin（零托管常驻内存）；
/// 2) 先按 (pHash, dHash) 折叠超级节点，消除纯色/空白图桶爆炸；
/// 3) 构建 12 路 16-bit 多段哈希（4 路 pHash + 4 路 dHash + 4 路交错 pHash）扁平 CSR 倒排索引；
/// 4) 3-Hash POPCNT 短路 → 极少量候选读取 mmap 直方图精算综合分。
/// </summary>
internal static class PerceptualDuplicateClusterer
{
    private const int HistogramBins = PerceptualSidecarStore.HistogramBins;
    private const float InvUShortMax = 1f / ushort.MaxValue;
    private const int BandCount = 12;
    private const int BucketSpace = 65536;
    private const int MaxBucketSize = 512;
    private const int MaxSuperNodeExpand = 64;

    private readonly record struct PerceptualThresholds(
        int MaxPDist,
        int MaxDDist,
        int MaxADist,
        float MinHistogramSim,
        float MinCompositeScore);

    private readonly record struct ScopedEntry(
        int Slot,
        long ImageMetaId,
        byte PoolFlag, // 0 = Single, 1 = PoolA, 2 = PoolB
        ulong AvgHash,
        ulong DiffHash,
        ulong PercHash);

    private sealed class SuperNode(ScopedEntry representative)
    {
        public ScopedEntry Rep { get; } = representative;
        public List<ScopedEntry> Members { get; } = [representative];
        public bool HasPoolA { get; set; } = representative.PoolFlag == 1;
        public bool HasPoolB { get; set; } = representative.PoolFlag == 2;
    }

    public static unsafe SidecarClusterScanOutput FindNearDuplicates(
        string recordsPath,
        string histPath,
        int activeCount,
        in DuplicateScopeFilter scopeFilter,
        IReadOnlySet<long>? skipImageIds,
        DuplicateSensitivityPreset sensitivity,
        IReadOnlySet<(long, long)> ignoredPairs,
        CancellationToken ct)
    {
        if (activeCount <= 0 || !File.Exists(recordsPath) || !File.Exists(histPath))
            return new SidecarClusterScanOutput([], 0, 0);

        var isCrossPool = scopeFilter.IsCrossPool;
        var includeWithinPoolB = scopeFilter.IncludeWithinPoolB;

        var recSize = Unsafe.SizeOf<PerceptualSidecarStore.PerceptualRecord>();
        var expectedRecBytes = (long)activeCount * recSize;
        var expectedHistBytes = (long)activeCount * HistogramBins * sizeof(ushort);
        if (new FileInfo(recordsPath).Length < expectedRecBytes ||
            new FileInfo(histPath).Length < expectedHistBytes)
        {
            return new SidecarClusterScanOutput([], 0, 0);
        }

        var thresholds = GetThresholds(sensitivity);

        using var recStream = new FileStream(recordsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var histStream = new FileStream(histPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var recMmf = MemoryMappedFile.CreateFromFile(recStream, null, expectedRecBytes, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
        using var histMmf = MemoryMappedFile.CreateFromFile(histStream, null, expectedHistBytes, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
        using var recAccessor = recMmf.CreateViewAccessor(0, expectedRecBytes, MemoryMappedFileAccess.Read);
        using var histAccessor = histMmf.CreateViewAccessor(0, expectedHistBytes, MemoryMappedFileAccess.Read);

        byte* recRaw = null;
        byte* histRaw = null;
        recAccessor.SafeMemoryMappedViewHandle.AcquirePointer(ref recRaw);
        histAccessor.SafeMemoryMappedViewHandle.AcquirePointer(ref histRaw);
        try
        {
            var records = (PerceptualSidecarStore.PerceptualRecord*)(recRaw + recAccessor.PointerOffset);
            var histograms = (ushort*)(histRaw + histAccessor.PointerOffset);

            // 1. 过滤目标范围内的感知指纹并统计覆盖数
            var entries = new List<ScopedEntry>(Math.Min(activeCount, 65536));
            var indexedInScope = 0;

            for (var slot = 0; slot < activeCount; slot++)
            {
                if ((slot & 0x3FFF) == 0)
                    ct.ThrowIfCancellationRequested();

                ref readonly var rec = ref records[slot];
                var classified = scopeFilter.Classify(rec.ImageMetaId);
                if (classified == 0)
                    continue;
                var poolFlag = isCrossPool ? classified : (byte)0;

                indexedInScope++;
                if (skipImageIds is not null && skipImageIds.Contains(rec.ImageMetaId))
                    continue;

                entries.Add(new ScopedEntry(
                    slot,
                    rec.ImageMetaId,
                    poolFlag,
                    rec.AverageHash,
                    rec.DifferenceHash,
                    rec.PerceptualHash));
            }

            if (entries.Count < 2)
                return new SidecarClusterScanOutput([], indexedInScope, 0);

            // 2. 折叠完全相同的 (pHash, dHash) 为超级节点，防止纯色/空白图造成桶退化
            var superNodeMap = new Dictionary<(ulong Perc, ulong Diff), SuperNode>(entries.Count);
            var superNodes = new List<SuperNode>(entries.Count);
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                var key = (entry.PercHash, entry.DiffHash);
                if (!superNodeMap.TryGetValue(key, out var node))
                {
                    node = new SuperNode(entry);
                    superNodeMap[key] = node;
                    superNodes.Add(node);
                }
                else
                {
                    node.Members.Add(entry);
                    if (entry.PoolFlag == 1) node.HasPoolA = true;
                    else if (entry.PoolFlag == 2) node.HasPoolB = true;
                }
            }

            var edgeBag = new ConcurrentBag<List<SimilarityClusterEdge>>();
            var ignoredSkipped = 0;

            // 先产出超级节点内部（pHash & dHash 距离为 0）的合法匹配边
            var internalEdges = new List<SimilarityClusterEdge>();
            foreach (var node in superNodes)
            {
                ct.ThrowIfCancellationRequested();
                if (node.Members.Count < 2)
                    continue;

                var members = node.Members;
                var anchorIdx = 0;
                if (isCrossPool)
                {
                    var idxA = members.FindIndex(m => m.PoolFlag == 1);
                    if (idxA >= 0) anchorIdx = idxA;
                }

                if (members.Count <= MaxSuperNodeExpand)
                {
                    for (var i = 0; i < members.Count; i++)
                    {
                        for (var j = i + 1; j < members.Count; j++)
                        {
                            TryEvaluatePair(
                                members[i], members[j], histograms, thresholds,
                                isCrossPool, includeWithinPoolB, ignoredPairs,
                                internalEdges, ref ignoredSkipped);
                        }
                    }
                }
                else
                {
                    var anchor = members[anchorIdx];
                    for (var i = 0; i < members.Count; i++)
                    {
                        if (i == anchorIdx) continue;
                        TryEvaluatePair(
                            anchor, members[i], histograms, thresholds,
                            isCrossPool, includeWithinPoolB, ignoredPairs,
                            internalEdges, ref ignoredSkipped);
                    }
                }
            }

            if (internalEdges.Count > 0)
                edgeBag.Add(internalEdges);

            if (superNodes.Count < 2)
                return new SidecarClusterScanOutput(FlattenEdges(edgeBag), indexedInScope, ignoredSkipped);

            // 3. 确定建索引集合与查询集合（跨池对照且不查 B 内部时，仅对较小池建索引）
            List<int> indexNodeIds;
            List<int> queryNodeIds;
            bool symmetricMode;

            if (isCrossPool && !includeWithinPoolB)
            {
                var poolANodes = new List<int>();
                var poolBNodes = new List<int>();
                for (var i = 0; i < superNodes.Count; i++)
                {
                    if (superNodes[i].HasPoolA) poolANodes.Add(i);
                    if (superNodes[i].HasPoolB) poolBNodes.Add(i);
                }

                if (poolANodes.Count == 0 || poolBNodes.Count == 0)
                    return new SidecarClusterScanOutput(FlattenEdges(edgeBag), indexedInScope, ignoredSkipped);

                if (poolANodes.Count <= poolBNodes.Count)
                {
                    indexNodeIds = poolANodes;
                    queryNodeIds = poolBNodes;
                }
                else
                {
                    indexNodeIds = poolBNodes;
                    queryNodeIds = poolANodes;
                }
                symmetricMode = false;
            }
            else
            {
                indexNodeIds = new List<int>(superNodes.Count);
                for (var i = 0; i < superNodes.Count; i++)
                    indexNodeIds.Add(i);
                queryNodeIds = indexNodeIds;
                symmetricMode = true;
            }

            // 4. 构建 12 路 16-bit 扁平 CSR 倒排索引
            var bandOffsets = new int[BandCount][];
            var bandEntries = new int[BandCount][];
            var indexCount = indexNodeIds.Count;

            for (var band = 0; band < BandCount; band++)
            {
                ct.ThrowIfCancellationRequested();
                var counts = new int[BucketSpace];
                for (var idx = 0; idx < indexCount; idx++)
                {
                    var node = superNodes[indexNodeIds[idx]];
                    var bucket = ExtractBandKey(node.Rep.PercHash, node.Rep.DiffHash, band);
                    counts[bucket]++;
                }

                var offsets = new int[BucketSpace + 1];
                var sum = 0;
                for (var b = 0; b < BucketSpace; b++)
                {
                    offsets[b] = sum;
                    sum += counts[b];
                }
                offsets[BucketSpace] = sum;

                var flat = new int[sum];
                Array.Copy(offsets, counts, BucketSpace);
                for (var idx = 0; idx < indexCount; idx++)
                {
                    var nodeId = indexNodeIds[idx];
                    var node = superNodes[nodeId];
                    var bucket = ExtractBandKey(node.Rep.PercHash, node.Rep.DiffHash, band);
                    flat[counts[bucket]++] = nodeId;
                }

                bandOffsets[band] = offsets;
                bandEntries[band] = flat;
            }

            // 5. 并行探测候选对并精算直方图综合分
            var histBaseAddr = (nint)histograms;
            var workerCount = Math.Clamp(Environment.ProcessorCount, 1, 16);

            Parallel.For(
                0,
                queryNodeIds.Count,
                new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = workerCount },
                () => (Edges: new List<SimilarityClusterEdge>(), Seen: new HashSet<int>(), Ignored: 0),
                (qIdx, _, local) =>
                {
                    if ((qIdx & 0xFF) == 0)
                        ct.ThrowIfCancellationRequested();

                    var qNodeId = queryNodeIds[qIdx];
                    var qNode = superNodes[qNodeId];
                    var qRep = qNode.Rep;
                    local.Seen.Clear();
                    var histPtr = (ushort*)histBaseAddr;

                    for (var band = 0; band < BandCount; band++)
                    {
                        var bucket = ExtractBandKey(qRep.PercHash, qRep.DiffHash, band);
                        var start = bandOffsets[band][bucket];
                        var end = bandOffsets[band][bucket + 1];
                        if (end - start > MaxBucketSize)
                            continue;

                        var entriesArr = bandEntries[band];
                        for (var pos = start; pos < end; pos++)
                        {
                            var candNodeId = entriesArr[pos];
                            if (symmetricMode ? candNodeId <= qNodeId : candNodeId == qNodeId)
                                continue;
                            if (!local.Seen.Add(candNodeId))
                                continue;

                            var cNode = superNodes[candNodeId];
                            var cRep = cNode.Rep;

                            // 一级 3-Hash POPCNT 短路
                            var pDist = BitOperations.PopCount(qRep.PercHash ^ cRep.PercHash);
                            if (pDist > thresholds.MaxPDist)
                                continue;
                            var dDist = BitOperations.PopCount(qRep.DiffHash ^ cRep.DiffHash);
                            if (dDist > thresholds.MaxDDist)
                                continue;

                            if (qNode.Members.Count == 1 && cNode.Members.Count == 1)
                            {
                                TryEvaluatePair(
                                    qRep, cRep, histPtr, thresholds,
                                    isCrossPool, includeWithinPoolB, ignoredPairs,
                                    local.Edges, ref local.Ignored);
                            }
                            else
                            {
                                // 超级节点间仅连接代表与各自代表/池成员，避免 M×K 爆炸
                                var qLimit = Math.Min(qNode.Members.Count, 8);
                                var cLimit = Math.Min(cNode.Members.Count, 8);
                                for (var i = 0; i < qLimit; i++)
                                {
                                    for (var j = 0; j < cLimit; j++)
                                    {
                                        TryEvaluatePair(
                                            qNode.Members[i], cNode.Members[j], histPtr, thresholds,
                                            isCrossPool, includeWithinPoolB, ignoredPairs,
                                            local.Edges, ref local.Ignored);
                                    }
                                }
                            }
                        }
                    }

                    return local;
                },
                local =>
                {
                    if (local.Edges.Count > 0)
                        edgeBag.Add(local.Edges);
                    if (local.Ignored > 0)
                        Interlocked.Add(ref ignoredSkipped, local.Ignored);
                });

            return new SidecarClusterScanOutput(FlattenEdges(edgeBag), indexedInScope, ignoredSkipped);
        }
        finally
        {
            if (histRaw != null)
                histAccessor.SafeMemoryMappedViewHandle.ReleasePointer();
            if (recRaw != null)
                recAccessor.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void TryEvaluatePair(
        in ScopedEntry left,
        in ScopedEntry right,
        ushort* histograms,
        in PerceptualThresholds thresholds,
        bool isCrossPool,
        bool includeWithinPoolB,
        IReadOnlySet<(long, long)> ignoredPairs,
        List<SimilarityClusterEdge> output,
        ref int ignoredSkipped)
    {
        if (left.ImageMetaId == right.ImageMetaId)
            return;

        if (isCrossPool)
        {
            var isAB = (left.PoolFlag == 1 && right.PoolFlag == 2) || (left.PoolFlag == 2 && right.PoolFlag == 1);
            var isBB = includeWithinPoolB && left.PoolFlag == 2 && right.PoolFlag == 2;
            if (!isAB && !isBB)
                return;
        }

        var pDist = BitOperations.PopCount(left.PercHash ^ right.PercHash);
        if (pDist > thresholds.MaxPDist) return;
        var dDist = BitOperations.PopCount(left.DiffHash ^ right.DiffHash);
        if (dDist > thresholds.MaxDDist) return;
        var aDist = BitOperations.PopCount(left.AvgHash ^ right.AvgHash);
        if (aDist > thresholds.MaxADist) return;

        var hashBaseScore =
            0.15f * (1f - Math.Clamp(aDist / 64f, 0f, 1f)) +
            0.30f * (1f - Math.Clamp(dDist / 64f, 0f, 1f)) +
            0.40f * (1f - Math.Clamp(pDist / 64f, 0f, 1f));
        if (hashBaseScore + 0.15f < thresholds.MinCompositeScore)
            return;

        if (ignoredPairs.Count > 0 && ignoredPairs.Contains(DuplicateClusterGraph.NormalizePair(left.ImageMetaId, right.ImageMetaId)))
        {
            ignoredSkipped++;
            return;
        }

        var leftHist = histograms + (long)left.Slot * HistogramBins;
        var rightHist = histograms + (long)right.Slot * HistogramBins;
        var intersectionUnits = 0;
        for (var b = 0; b < HistogramBins; b++)
        {
            var l = leftHist[b];
            var r = rightHist[b];
            intersectionUnits += l < r ? l : r;
        }

        var histSim = intersectionUnits * InvUShortMax;
        if (histSim < thresholds.MinHistogramSim)
            return;

        var score = hashBaseScore + 0.15f * Math.Clamp(histSim, 0f, 1f);
        if (score < thresholds.MinCompositeScore)
            return;

        output.Add(new SimilarityClusterEdge(
            left.ImageMetaId,
            right.ImageMetaId,
            score,
            DuplicateMatchTier.Perceptual,
            $"视觉相似 ({score:P0})"));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ExtractBandKey(ulong percHash, ulong diffHash, int band) => band switch
    {
        0 => (int)(percHash & 0xFFFFUL),
        1 => (int)((percHash >> 16) & 0xFFFFUL),
        2 => (int)((percHash >> 32) & 0xFFFFUL),
        3 => (int)((percHash >> 48) & 0xFFFFUL),
        4 => (int)(diffHash & 0xFFFFUL),
        5 => (int)((diffHash >> 16) & 0xFFFFUL),
        6 => (int)((diffHash >> 32) & 0xFFFFUL),
        7 => (int)((diffHash >> 48) & 0xFFFFUL),
        8 => ExtractStrided16(percHash, 0),
        9 => ExtractStrided16(percHash, 1),
        10 => ExtractStrided16(percHash, 2),
        _ => ExtractStrided16(percHash, 3)
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ExtractStrided16(ulong hash, int phase)
    {
        var result = 0;
        var shifted = hash >> phase;
        for (var i = 0; i < 16; i++)
        {
            result |= (int)((shifted >> (i * 4)) & 1UL) << i;
        }
        return result;
    }

    private static PerceptualThresholds GetThresholds(DuplicateSensitivityPreset preset) => preset switch
    {
        DuplicateSensitivityPreset.Standard => new(MaxPDist: 9, MaxDDist: 9, MaxADist: 10, MinHistogramSim: 0.65f, MinCompositeScore: 0.84f),
        DuplicateSensitivityPreset.Loose => new(MaxPDist: 12, MaxDDist: 12, MaxADist: 12, MinHistogramSim: 0.55f, MinCompositeScore: 0.78f),
        _ => new(MaxPDist: 6, MaxDDist: 6, MaxADist: 8, MinHistogramSim: 0.78f, MinCompositeScore: 0.90f)
    };

    private static List<SimilarityClusterEdge> FlattenEdges(ConcurrentBag<List<SimilarityClusterEdge>> bag)
    {
        var total = 0;
        foreach (var list in bag) total += list.Count;
        var merged = new List<SimilarityClusterEdge>(total);
        foreach (var list in bag) merged.AddRange(list);
        return merged;
    }
}
