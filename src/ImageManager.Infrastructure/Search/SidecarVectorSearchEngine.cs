using System.Collections.Concurrent;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using ImageManager.Core.Search;

namespace ImageManager.Infrastructure.Search;

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct SidecarRecord
{
    public const uint FlagActive = 0;
    public const uint FlagTombstone = 1;

    public long ImageMetaId;
    public long SourceFileSize;
    public long SourceLastWriteTicks;
    public float Sq8Scale;
    public uint Flags;
}

/// <summary>
/// 基于 MemoryMappedFile 的零托管堆两阶段 SIMD 向量检索引擎：
/// 候选规模小时直接并行 SQ8 精确点积；规模大时自动执行 Stage 1（BQ1 PopCount 海选）→ Stage 2（SQ8 精排）。
/// </summary>
internal static class SidecarVectorSearchEngine
{
    internal const int TwoStageSlotThreshold = 15_000;
    private const int ChunkSize = 4096;
    private const int Stage1MinimumCandidates = 2000;
    private const int Stage1MaximumCandidates = 8192;

    public static unsafe SidecarVectorSearchResult Search(
        string recordsPath,
        string sq8Path,
        string bq1Path,
        int totalSlots,
        int activeSlots,
        int dimension,
        ReadOnlySpan<float> queryEmbedding,
        IReadOnlySet<long>? allowedImageMetaIds,
        int limit,
        CancellationToken ct)
    {
        if (totalSlots <= 0 || activeSlots <= 0 || limit <= 0 || queryEmbedding.Length != dimension)
            return new SidecarVectorSearchResult([], 0, false);

        var queryUnit = new float[dimension];
        if (!VectorQuantizer.TryNormalizeL2(queryEmbedding, queryUnit))
            return new SidecarVectorSearchResult([], 0, false);

        var expectedRecordsBytes = (long)totalSlots * sizeof(SidecarRecord);
        var expectedSq8Bytes = (long)totalSlots * dimension;
        var bq1Words = VectorQuantizer.GetBq1WordCount(dimension);
        var expectedBq1Bytes = (long)totalSlots * bq1Words * sizeof(ulong);

        var effectiveCandidates = allowedImageMetaIds is not null
            ? Math.Min(activeSlots, allowedImageMetaIds.Count)
            : activeSlots;
        var useTwoStage = effectiveCandidates > TwoStageSlotThreshold &&
                          File.Exists(bq1Path) &&
                          new FileInfo(bq1Path).Length >= expectedBq1Bytes;

        using var recStream = new FileStream(recordsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sq8Stream = new FileStream(sq8Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (recStream.Length < expectedRecordsBytes || sq8Stream.Length < expectedSq8Bytes)
            return new SidecarVectorSearchResult([], 0, false);

        using var recMap = MemoryMappedFile.CreateFromFile(
            recStream, null, expectedRecordsBytes, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
        using var sq8Map = MemoryMappedFile.CreateFromFile(
            sq8Stream, null, expectedSq8Bytes, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
        using var recAccessor = recMap.CreateViewAccessor(0, expectedRecordsBytes, MemoryMappedFileAccess.Read);
        using var sq8Accessor = sq8Map.CreateViewAccessor(0, expectedSq8Bytes, MemoryMappedFileAccess.Read);

        byte* recBase = null;
        byte* sq8Base = null;
        try
        {
            recAccessor.SafeMemoryMappedViewHandle.AcquirePointer(ref recBase);
            sq8Accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref sq8Base);

            var recPtr = (SidecarRecord*)(recBase + recAccessor.PointerOffset);
            var sq8Ptr = (sbyte*)(sq8Base + sq8Accessor.PointerOffset);

            if (!useTwoStage)
            {
                var (matches, evaluated) = SearchSingleStageSq8(
                    recPtr, sq8Ptr, totalSlots, dimension, queryUnit, allowedImageMetaIds, limit, ct);
                return new SidecarVectorSearchResult(matches, evaluated, UsedTwoStageBq1: false);
            }

            using var bq1Stream = new FileStream(bq1Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var bq1Map = MemoryMappedFile.CreateFromFile(
                bq1Stream, null, expectedBq1Bytes, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
            using var bq1Accessor = bq1Map.CreateViewAccessor(0, expectedBq1Bytes, MemoryMappedFileAccess.Read);

            byte* bq1Base = null;
            try
            {
                bq1Accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref bq1Base);
                var bq1Ptr = (ulong*)(bq1Base + bq1Accessor.PointerOffset);

                var stage1Limit = Math.Clamp(Math.Max(Stage1MinimumCandidates, limit * 10), limit, Stage1MaximumCandidates);
                var (matches, evaluated) = SearchTwoStageBq1ThenSq8(
                    recPtr, bq1Ptr, sq8Ptr, totalSlots, dimension, bq1Words,
                    queryUnit, allowedImageMetaIds, stage1Limit, limit, ct);
                return new SidecarVectorSearchResult(matches, evaluated, UsedTwoStageBq1: true);
            }
            finally
            {
                if (bq1Base != null)
                    bq1Accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }
        finally
        {
            if (sq8Base != null)
                sq8Accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            if (recBase != null)
                recAccessor.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    private static unsafe (List<SidecarVectorMatch> Matches, int Evaluated) SearchSingleStageSq8(
        SidecarRecord* recPtr,
        sbyte* sq8Ptr,
        int totalSlots,
        int dimension,
        float[] queryUnit,
        IReadOnlySet<long>? allowedIds,
        int limit,
        CancellationToken ct)
    {
        var chunkCount = (totalSlots + ChunkSize - 1) / ChunkSize;
        var localHeaps = new ConcurrentBag<PriorityQueue<SidecarVectorMatch, float>>();
        var evaluatedTotal = 0;

        Parallel.For(0, chunkCount, new ParallelOptions { CancellationToken = ct },
            () => new PriorityQueue<SidecarVectorMatch, float>(limit + 1),
            (chunkIndex, _, localHeap) =>
            {
                var start = chunkIndex * ChunkSize;
                var end = Math.Min(totalSlots, start + ChunkSize);
                var querySpan = queryUnit.AsSpan();
                var localEvaluated = 0;

                for (var slot = start; slot < end; slot++)
                {
                    var rec = recPtr[slot];
                    if (rec.Flags != SidecarRecord.FlagActive)
                        continue;
                    if (allowedIds is not null && !allowedIds.Contains(rec.ImageMetaId))
                        continue;

                    localEvaluated++;
                    var candidateSq8 = new ReadOnlySpan<sbyte>(sq8Ptr + (long)slot * dimension, dimension);
                    var score = VectorQuantizer.DotProductFloatSq8(querySpan, candidateSq8, rec.Sq8Scale);
                    if (!float.IsFinite(score))
                        continue;

                    EnqueueTopScore(localHeap, new SidecarVectorMatch(
                        rec.ImageMetaId, score, rec.SourceFileSize, rec.SourceLastWriteTicks), score, limit);
                }

                if (localEvaluated > 0)
                    Interlocked.Add(ref evaluatedTotal, localEvaluated);

                return localHeap;
            },
            localHeap =>
            {
                if (localHeap.Count > 0)
                    localHeaps.Add(localHeap);
            });

        return (MergeScoreHeaps(localHeaps, limit), evaluatedTotal);
    }

    private static unsafe (List<SidecarVectorMatch> Matches, int Evaluated) SearchTwoStageBq1ThenSq8(
        SidecarRecord* recPtr,
        ulong* bq1Ptr,
        sbyte* sq8Ptr,
        int totalSlots,
        int dimension,
        int bq1Words,
        float[] queryUnit,
        IReadOnlySet<long>? allowedIds,
        int stage1Limit,
        int limit,
        CancellationToken ct)
    {
        var queryBq1 = new ulong[bq1Words];
        VectorQuantizer.QuantizeBq1(queryUnit, queryBq1);

        var chunkCount = (totalSlots + ChunkSize - 1) / ChunkSize;
        var localStage1Heaps = new ConcurrentBag<PriorityQueue<int, int>>();
        var evaluatedTotal = 0;
        var maxDistanceComparer = Comparer<int>.Create(static (a, b) => b.CompareTo(a));

        // Stage 1: 并行扫描 BQ1 二值编码，按汉明距离保留最小的前 stage1Limit 个槽位。
        Parallel.For(0, chunkCount, new ParallelOptions { CancellationToken = ct },
            () => new PriorityQueue<int, int>(stage1Limit + 1, maxDistanceComparer),
            (chunkIndex, loopState, localHeap) =>
            {
                var start = chunkIndex * ChunkSize;
                var end = Math.Min(totalSlots, start + ChunkSize);
                var qSpan = queryBq1.AsSpan();
                var localEvaluated = 0;

                for (var slot = start; slot < end; slot++)
                {
                    var rec = recPtr[slot];
                    if (rec.Flags != SidecarRecord.FlagActive)
                        continue;
                    if (allowedIds is not null && !allowedIds.Contains(rec.ImageMetaId))
                        continue;

                    localEvaluated++;
                    var cSpan = new ReadOnlySpan<ulong>(bq1Ptr + (long)slot * bq1Words, bq1Words);
                    var dist = VectorQuantizer.ComputeHammingDistance(qSpan, cSpan);

                    if (localHeap.Count < stage1Limit)
                    {
                        localHeap.Enqueue(slot, dist);
                    }
                    else if (localHeap.TryPeek(out int _, out var worstDist) && dist < worstDist)
                    {
                        localHeap.Dequeue();
                        localHeap.Enqueue(slot, dist);
                    }
                }

                if (localEvaluated > 0)
                    Interlocked.Add(ref evaluatedTotal, localEvaluated);

                return localHeap;
            },
            localHeap =>
            {
                if (localHeap.Count > 0)
                    localStage1Heaps.Add(localHeap);
            });

        // 合并 Stage 1 局部堆得到全局最优 stage1Limit 个槽位，并按槽位升序排列以优化页缓存顺序读。
        var mergedStage1 = new PriorityQueue<int, int>(stage1Limit + 1, maxDistanceComparer);
        foreach (var heap in localStage1Heaps)
        {
            while (heap.TryDequeue(out var slot, out var dist))
            {
                if (mergedStage1.Count < stage1Limit)
                {
                    mergedStage1.Enqueue(slot, dist);
                }
                else if (mergedStage1.TryPeek(out _, out var worstDist) && dist < worstDist)
                {
                    mergedStage1.Dequeue();
                    mergedStage1.Enqueue(slot, dist);
                }
            }
        }

        if (mergedStage1.Count == 0)
            return ([], evaluatedTotal);

        var stage1Slots = new int[mergedStage1.Count];
        for (var i = 0; i < stage1Slots.Length; i++)
            stage1Slots[i] = mergedStage1.Dequeue();
        Array.Sort(stage1Slots);

        // Stage 2: 仅对粗排筛出的少量槽位从 SQ8 矩阵精算高精度余弦相似度。
        var finalHeap = new PriorityQueue<SidecarVectorMatch, float>(limit + 1);
        var querySpan = queryUnit.AsSpan();
        foreach (var slot in stage1Slots)
        {
            ct.ThrowIfCancellationRequested();
            var rec = recPtr[slot];
            var candidateSq8 = new ReadOnlySpan<sbyte>(sq8Ptr + (long)slot * dimension, dimension);
            var score = VectorQuantizer.DotProductFloatSq8(querySpan, candidateSq8, rec.Sq8Scale);
            if (!float.IsFinite(score))
                continue;

            EnqueueTopScore(finalHeap, new SidecarVectorMatch(
                rec.ImageMetaId, score, rec.SourceFileSize, rec.SourceLastWriteTicks), score, limit);
        }

        var results = new List<SidecarVectorMatch>(finalHeap.Count);
        while (finalHeap.TryDequeue(out var match, out _))
            results.Add(match);
        results.Sort(CompareMatchesDescending);
        return (results, evaluatedTotal);
    }

    private static void EnqueueTopScore(
        PriorityQueue<SidecarVectorMatch, float> heap,
        SidecarVectorMatch item,
        float score,
        int limit)
    {
        if (heap.Count < limit)
        {
            heap.Enqueue(item, score);
        }
        else if (heap.TryPeek(out _, out var minScore) && score > minScore)
        {
            heap.Dequeue();
            heap.Enqueue(item, score);
        }
    }

    private static List<SidecarVectorMatch> MergeScoreHeaps(
        ConcurrentBag<PriorityQueue<SidecarVectorMatch, float>> localHeaps,
        int limit)
    {
        var global = new PriorityQueue<SidecarVectorMatch, float>(limit + 1);
        foreach (var heap in localHeaps)
        {
            while (heap.TryDequeue(out var item, out var score))
                EnqueueTopScore(global, item, score, limit);
        }

        var results = new List<SidecarVectorMatch>(global.Count);
        while (global.TryDequeue(out var match, out _))
            results.Add(match);
        results.Sort(CompareMatchesDescending);
        return results;
    }

    private static int CompareMatchesDescending(SidecarVectorMatch left, SidecarVectorMatch right)
    {
        var cmp = right.Score.CompareTo(left.Score);
        return cmp != 0 ? cmp : left.ImageMetaId.CompareTo(right.ImageMetaId);
    }
}
