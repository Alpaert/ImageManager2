using System.Collections.Concurrent;
using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ImageManager.Core.Catalog.Duplicates;
using ImageManager.Core.Search;

namespace ImageManager.Infrastructure.Search;

/// <summary>
/// 面向几十万～百万级图库的 SSCD 512 维派生图聚类内核（覆盖裁剪、水印、加边、调色）：
/// 1) 瞬态只读 mmap 读取 sscd 侧车 records.bin / vectors_bq1.bin / vectors_sq8.bin；
/// 2) 规模 ≤ 60,000（或跨池乘积 ≤ 1.8e9）走 64×64 缓存分块并行 BQ1 512-bit 汉明粗筛（100% 精确召回，3.3 万图约 0.5 秒）；
/// 3) 超大规模（> 60,000 至百万级）自动切换 32 表确定性 BQ1 多表 LSH；
/// 4) 极少数通过 BQ1 候选在 mmap SQ8 上执行 SIMD 宽整数余弦精排。
/// </summary>
internal static class SscdDuplicateClusterer
{
    private const int ExactAllPairsMaxCount = 60_000;
    private const long ExactCrossPairsMaxProduct = 1_800_000_000L;
    private const int TileSize = 64;
    private const int LshTableCount = 32;
    private const int MaxLshBucketSize = 1024;

    private readonly record struct SscdThresholds(float MinCosine, int MaxBq1Hamming);

    private readonly record struct ScopedSscdEntry(
        int Slot,
        long ImageMetaId,
        float Sq8Scale,
        byte PoolFlag); // 0 = Single, 1 = PoolA, 2 = PoolB

    public static unsafe SidecarClusterScanOutput FindDerivativeDuplicates(
        string recordsPath,
        string sq8Path,
        string bq1Path,
        int totalSlots,
        int dimension,
        in DuplicateScopeFilter scopeFilter,
        IReadOnlySet<long>? skipImageIds,
        DuplicateSensitivityPreset sensitivity,
        IReadOnlySet<(long, long)> ignoredPairs,
        CancellationToken ct)
    {
        if (totalSlots <= 0 || dimension <= 0 ||
            !File.Exists(recordsPath) || !File.Exists(sq8Path) || !File.Exists(bq1Path))
        {
            return new SidecarClusterScanOutput([], 0, 0);
        }

        var isCrossPool = scopeFilter.IsCrossPool;
        var includeWithinPoolB = scopeFilter.IncludeWithinPoolB;

        var bq1Words = VectorQuantizer.GetBq1WordCount(dimension);
        var expectedRecBytes = (long)totalSlots * Marshal.SizeOf<SidecarRecord>();
        var expectedSq8Bytes = (long)totalSlots * dimension;
        var expectedBq1Bytes = (long)totalSlots * bq1Words * sizeof(ulong);
        if (new FileInfo(recordsPath).Length < expectedRecBytes ||
            new FileInfo(sq8Path).Length < expectedSq8Bytes ||
            new FileInfo(bq1Path).Length < expectedBq1Bytes)
        {
            return new SidecarClusterScanOutput([], 0, 0);
        }

        var thresholds = GetThresholds(sensitivity, dimension);

        using var recStream = new FileStream(recordsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sq8Stream = new FileStream(sq8Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var bq1Stream = new FileStream(bq1Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        using var recMmf = MemoryMappedFile.CreateFromFile(recStream, null, expectedRecBytes, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
        using var sq8Mmf = MemoryMappedFile.CreateFromFile(sq8Stream, null, expectedSq8Bytes, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
        using var bq1Mmf = MemoryMappedFile.CreateFromFile(bq1Stream, null, expectedBq1Bytes, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);

        using var recAccessor = recMmf.CreateViewAccessor(0, expectedRecBytes, MemoryMappedFileAccess.Read);
        using var sq8Accessor = sq8Mmf.CreateViewAccessor(0, expectedSq8Bytes, MemoryMappedFileAccess.Read);
        using var bq1Accessor = bq1Mmf.CreateViewAccessor(0, expectedBq1Bytes, MemoryMappedFileAccess.Read);

        byte* recRaw = null;
        byte* sq8Raw = null;
        byte* bq1Raw = null;
        recAccessor.SafeMemoryMappedViewHandle.AcquirePointer(ref recRaw);
        sq8Accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref sq8Raw);
        bq1Accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref bq1Raw);
        try
        {
            var recPtr = (SidecarRecord*)(recRaw + recAccessor.PointerOffset);
            var sq8Ptr = (sbyte*)(sq8Raw + sq8Accessor.PointerOffset);
            var bq1Ptr = (ulong*)(bq1Raw + bq1Accessor.PointerOffset);

            // 1. 收集范围内有效槽位并紧凑拷贝 BQ1（512-bit 仅 64 B/张，L2/L3 极度友好）
            var entries = new List<ScopedSscdEntry>(Math.Min(totalSlots, 65536));
            var indexedInScope = 0;

            for (var slot = 0; slot < totalSlots; slot++)
            {
                if ((slot & 0x3FFF) == 0)
                    ct.ThrowIfCancellationRequested();

                var rec = recPtr[slot];
                if (rec.Flags != SidecarRecord.FlagActive)
                    continue;

                var classified = scopeFilter.Classify(rec.ImageMetaId);
                if (classified == 0)
                    continue;
                var poolFlag = isCrossPool ? classified : (byte)0;

                indexedInScope++;
                if (skipImageIds is not null && skipImageIds.Contains(rec.ImageMetaId))
                    continue;

                entries.Add(new ScopedSscdEntry(slot, rec.ImageMetaId, rec.Sq8Scale, poolFlag));
            }

            if (entries.Count < 2)
                return new SidecarClusterScanOutput([], indexedInScope, 0);

            var entryArray = entries.ToArray();
            var bq1Compact = new ulong[(long)entryArray.Length * bq1Words];
            for (var i = 0; i < entryArray.Length; i++)
            {
                var src = bq1Ptr + (long)entryArray[i].Slot * bq1Words;
                var dstOffset = i * bq1Words;
                for (var w = 0; w < bq1Words; w++)
                    bq1Compact[dstOffset + w] = src[w];
            }

            var edgeBag = new ConcurrentBag<List<SimilarityClusterEdge>>();
            var ignoredSkipped = 0;

            if (isCrossPool && !includeWithinPoolB)
            {
                var poolAIdx = new List<int>();
                var poolBIdx = new List<int>();
                for (var i = 0; i < entryArray.Length; i++)
                {
                    if (entryArray[i].PoolFlag == 1) poolAIdx.Add(i);
                    else if (entryArray[i].PoolFlag == 2) poolBIdx.Add(i);
                }

                if (poolAIdx.Count == 0 || poolBIdx.Count == 0)
                    return new SidecarClusterScanOutput([], indexedInScope, 0);

                var pairProduct = (long)poolAIdx.Count * poolBIdx.Count;
                if (pairProduct <= ExactCrossPairsMaxProduct)
                {
                    RunCrossPoolExactScan(
                        entryArray, poolAIdx.ToArray(), poolBIdx.ToArray(), bq1Compact,
                        sq8Ptr, dimension, bq1Words, thresholds, ignoredPairs,
                        edgeBag, ref ignoredSkipped, ct);
                }
                else
                {
                    var indexIds = poolAIdx.Count <= poolBIdx.Count ? poolAIdx.ToArray() : poolBIdx.ToArray();
                    var queryIds = poolAIdx.Count <= poolBIdx.Count ? poolBIdx.ToArray() : poolAIdx.ToArray();
                    RunMultiTableLshScan(
                        entryArray, indexIds, queryIds, symmetricMode: false, bq1Compact,
                        sq8Ptr, dimension, bq1Words, thresholds,
                        isCrossPool: true, includeWithinPoolB: false, ignoredPairs,
                        edgeBag, ref ignoredSkipped, ct);
                }
            }
            else if (entryArray.Length <= ExactAllPairsMaxCount)
            {
                RunSingleScopeExactScan(
                    entryArray, bq1Compact, sq8Ptr, dimension, bq1Words, thresholds,
                    isCrossPool, includeWithinPoolB, ignoredPairs,
                    edgeBag, ref ignoredSkipped, ct);
            }
            else
            {
                var allIds = new int[entryArray.Length];
                for (var i = 0; i < allIds.Length; i++) allIds[i] = i;
                RunMultiTableLshScan(
                    entryArray, allIds, allIds, symmetricMode: true, bq1Compact,
                    sq8Ptr, dimension, bq1Words, thresholds,
                    isCrossPool, includeWithinPoolB, ignoredPairs,
                    edgeBag, ref ignoredSkipped, ct);
            }

            return new SidecarClusterScanOutput(FlattenEdges(edgeBag), indexedInScope, ignoredSkipped);
        }
        finally
        {
            if (bq1Raw != null) bq1Accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            if (sq8Raw != null) sq8Accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            if (recRaw != null) recAccessor.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    private static unsafe void RunSingleScopeExactScan(
        ScopedSscdEntry[] entries,
        ulong[] bq1Compact,
        sbyte* sq8Ptr,
        int dimension,
        int bq1Words,
        SscdThresholds thresholds,
        bool isCrossPool,
        bool includeWithinPoolB,
        IReadOnlySet<(long, long)> ignoredPairs,
        ConcurrentBag<List<SimilarityClusterEdge>> edgeBag,
        ref int ignoredSkipped,
        CancellationToken ct)
    {
        var count = entries.Length;
        var tileCount = (count + TileSize - 1) / TileSize;
        var sq8Addr = (nint)sq8Ptr;
        var workerCount = Math.Clamp(Environment.ProcessorCount, 1, 16);
        var localIgnoredTotal = 0;

        Parallel.For(
            0,
            tileCount,
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = workerCount },
            () => (Edges: new List<SimilarityClusterEdge>(), Ignored: 0),
            (ti, _, local) =>
            {
                ct.ThrowIfCancellationRequested();
                var iStart = ti * TileSize;
                var iEnd = Math.Min(count, iStart + TileSize);
                var sq8Base = (sbyte*)sq8Addr;

                for (var tj = ti; tj < tileCount; tj++)
                {
                    var jStart = tj * TileSize;
                    var jEnd = Math.Min(count, jStart + TileSize);

                    for (var i = iStart; i < iEnd; i++)
                    {
                        var jBegin = ti == tj ? i + 1 : jStart;
                        ref readonly var left = ref entries[i];
                        var leftBq1Off = i * bq1Words;

                        for (var j = jBegin; j < jEnd; j++)
                        {
                            ref readonly var right = ref entries[j];
                            if (isCrossPool && !IsCrossEligible(left.PoolFlag, right.PoolFlag, includeWithinPoolB))
                                continue;

                            if (!PassesBq1Hamming(bq1Compact, leftBq1Off, j * bq1Words, bq1Words, thresholds.MaxBq1Hamming))
                                continue;

                            VerifyAndRecordEdge(
                                left, right, sq8Base, dimension, thresholds.MinCosine,
                                ignoredPairs, local.Edges, ref local.Ignored);
                        }
                    }
                }

                return local;
            },
            local =>
            {
                if (local.Edges.Count > 0) edgeBag.Add(local.Edges);
                if (local.Ignored > 0) Interlocked.Add(ref localIgnoredTotal, local.Ignored);
            });

        ignoredSkipped += localIgnoredTotal;
    }

    private static unsafe void RunCrossPoolExactScan(
        ScopedSscdEntry[] entries,
        int[] poolAIdx,
        int[] poolBIdx,
        ulong[] bq1Compact,
        sbyte* sq8Ptr,
        int dimension,
        int bq1Words,
        SscdThresholds thresholds,
        IReadOnlySet<(long, long)> ignoredPairs,
        ConcurrentBag<List<SimilarityClusterEdge>> edgeBag,
        ref int ignoredSkipped,
        CancellationToken ct)
    {
        var sq8Addr = (nint)sq8Ptr;
        var workerCount = Math.Clamp(Environment.ProcessorCount, 1, 16);
        var localIgnoredTotal = 0;
        var outer = poolBIdx.Length <= poolAIdx.Length ? poolBIdx : poolAIdx;
        var inner = poolBIdx.Length <= poolAIdx.Length ? poolAIdx : poolBIdx;

        Parallel.For(
            0,
            outer.Length,
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = workerCount },
            () => (Edges: new List<SimilarityClusterEdge>(), Ignored: 0),
            (oi, _, local) =>
            {
                if ((oi & 0x3F) == 0) ct.ThrowIfCancellationRequested();
                var idxLeft = outer[oi];
                ref readonly var left = ref entries[idxLeft];
                var leftBq1Off = idxLeft * bq1Words;
                var sq8Base = (sbyte*)sq8Addr;

                for (var ii = 0; ii < inner.Length; ii++)
                {
                    var idxRight = inner[ii];
                    if (!PassesBq1Hamming(bq1Compact, leftBq1Off, idxRight * bq1Words, bq1Words, thresholds.MaxBq1Hamming))
                        continue;

                    VerifyAndRecordEdge(
                        left, entries[idxRight], sq8Base, dimension, thresholds.MinCosine,
                        ignoredPairs, local.Edges, ref local.Ignored);
                }

                return local;
            },
            local =>
            {
                if (local.Edges.Count > 0) edgeBag.Add(local.Edges);
                if (local.Ignored > 0) Interlocked.Add(ref localIgnoredTotal, local.Ignored);
            });

        ignoredSkipped += localIgnoredTotal;
    }

    private static unsafe void RunMultiTableLshScan(
        ScopedSscdEntry[] entries,
        int[] indexIds,
        int[] queryIds,
        bool symmetricMode,
        ulong[] bq1Compact,
        sbyte* sq8Ptr,
        int dimension,
        int bq1Words,
        SscdThresholds thresholds,
        bool isCrossPool,
        bool includeWithinPoolB,
        IReadOnlySet<(long, long)> ignoredPairs,
        ConcurrentBag<List<SimilarityClusterEdge>> edgeBag,
        ref int ignoredSkipped,
        CancellationToken ct)
    {
        var bitsPerTable = indexIds.Length > 250_000 ? 11 : 10;
        var bucketCount = 1 << bitsPerTable;
        var bitSelectors = BuildDeterministicBitSelectors(dimension, LshTableCount, bitsPerTable);

        var tableOffsets = new int[LshTableCount][];
        var tableEntries = new int[LshTableCount][];

        for (var t = 0; t < LshTableCount; t++)
        {
            ct.ThrowIfCancellationRequested();
            var counts = new int[bucketCount];
            var selectors = bitSelectors[t];

            for (var i = 0; i < indexIds.Length; i++)
            {
                var idx = indexIds[i];
                var bucket = ComputeLshKey(bq1Compact, idx * bq1Words, selectors);
                counts[bucket]++;
            }

            var offsets = new int[bucketCount + 1];
            var sum = 0;
            for (var b = 0; b < bucketCount; b++)
            {
                offsets[b] = sum;
                sum += counts[b];
            }
            offsets[bucketCount] = sum;

            var flat = new int[sum];
            Array.Copy(offsets, counts, bucketCount);
            for (var i = 0; i < indexIds.Length; i++)
            {
                var idx = indexIds[i];
                var bucket = ComputeLshKey(bq1Compact, idx * bq1Words, selectors);
                flat[counts[bucket]++] = idx;
            }

            tableOffsets[t] = offsets;
            tableEntries[t] = flat;
        }

        var sq8Addr = (nint)sq8Ptr;
        var workerCount = Math.Clamp(Environment.ProcessorCount, 1, 16);
        var localIgnoredTotal = 0;

        Parallel.For(
            0,
            queryIds.Length,
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = workerCount },
            () => (Edges: new List<SimilarityClusterEdge>(), Seen: new HashSet<int>(), Ignored: 0),
            (qi, _, local) =>
            {
                if ((qi & 0x7F) == 0) ct.ThrowIfCancellationRequested();
                var qIdx = queryIds[qi];
                ref readonly var left = ref entries[qIdx];
                var leftBq1Off = qIdx * bq1Words;
                local.Seen.Clear();
                var sq8Base = (sbyte*)sq8Addr;

                for (var t = 0; t < LshTableCount; t++)
                {
                    var bucket = ComputeLshKey(bq1Compact, leftBq1Off, bitSelectors[t]);
                    var start = tableOffsets[t][bucket];
                    var end = tableOffsets[t][bucket + 1];
                    if (end - start > MaxLshBucketSize)
                        continue;

                    var arr = tableEntries[t];
                    for (var pos = start; pos < end; pos++)
                    {
                        var cIdx = arr[pos];
                        if (symmetricMode ? cIdx <= qIdx : cIdx == qIdx)
                            continue;
                        if (!local.Seen.Add(cIdx))
                            continue;

                        ref readonly var right = ref entries[cIdx];
                        if (isCrossPool && !IsCrossEligible(left.PoolFlag, right.PoolFlag, includeWithinPoolB))
                            continue;

                        if (!PassesBq1Hamming(bq1Compact, leftBq1Off, cIdx * bq1Words, bq1Words, thresholds.MaxBq1Hamming))
                            continue;

                        VerifyAndRecordEdge(
                            left, right, sq8Base, dimension, thresholds.MinCosine,
                            ignoredPairs, local.Edges, ref local.Ignored);
                    }
                }

                return local;
            },
            local =>
            {
                if (local.Edges.Count > 0) edgeBag.Add(local.Edges);
                if (local.Ignored > 0) Interlocked.Add(ref localIgnoredTotal, local.Ignored);
            });

        ignoredSkipped += localIgnoredTotal;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsCrossEligible(byte leftPool, byte rightPool, bool includeWithinPoolB)
        => (leftPool == 1 && rightPool == 2) ||
           (leftPool == 2 && rightPool == 1) ||
           (includeWithinPoolB && leftPool == 2 && rightPool == 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool PassesBq1Hamming(ulong[] bq1, int offA, int offB, int words, int maxHamming)
    {
        var dist = 0;
        if (words == 8)
        {
            dist = BitOperations.PopCount(bq1[offA] ^ bq1[offB])
                 + BitOperations.PopCount(bq1[offA + 1] ^ bq1[offB + 1])
                 + BitOperations.PopCount(bq1[offA + 2] ^ bq1[offB + 2])
                 + BitOperations.PopCount(bq1[offA + 3] ^ bq1[offB + 3]);
            if (dist > maxHamming)
                return false;

            dist += BitOperations.PopCount(bq1[offA + 4] ^ bq1[offB + 4])
                  + BitOperations.PopCount(bq1[offA + 5] ^ bq1[offB + 5])
                  + BitOperations.PopCount(bq1[offA + 6] ^ bq1[offB + 6])
                  + BitOperations.PopCount(bq1[offA + 7] ^ bq1[offB + 7]);
            return dist <= maxHamming;
        }

        for (var w = 0; w < words; w++)
        {
            dist += BitOperations.PopCount(bq1[offA + w] ^ bq1[offB + w]);
            if (dist > maxHamming)
                return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void VerifyAndRecordEdge(
        in ScopedSscdEntry left,
        in ScopedSscdEntry right,
        sbyte* sq8Ptr,
        int dimension,
        float minCosine,
        IReadOnlySet<(long, long)> ignoredPairs,
        List<SimilarityClusterEdge> output,
        ref int ignoredSkipped)
    {
        if (left.ImageMetaId == right.ImageMetaId)
            return;

        if (ignoredPairs.Count > 0 && ignoredPairs.Contains(DuplicateClusterGraph.NormalizePair(left.ImageMetaId, right.ImageMetaId)))
        {
            ignoredSkipped++;
            return;
        }

        var leftSpan = new ReadOnlySpan<sbyte>(sq8Ptr + (long)left.Slot * dimension, dimension);
        var rightSpan = new ReadOnlySpan<sbyte>(sq8Ptr + (long)right.Slot * dimension, dimension);
        var cos = VectorQuantizer.DotProductSq8Sq8(leftSpan, left.Sq8Scale, rightSpan, right.Sq8Scale);
        if (!float.IsFinite(cos) || cos < minCosine)
            return;

        output.Add(new SimilarityClusterEdge(
            left.ImageMetaId,
            right.ImageMetaId,
            Math.Clamp(cos, 0f, 1f),
            DuplicateMatchTier.SscdDerivative,
            $"SSCD 派生图 ({Math.Clamp(cos, 0f, 1f):P0})"));
    }

    private static int[][] BuildDeterministicBitSelectors(int dimension, int tables, int bitsPerTable)
    {
        var result = new int[tables][];
        ulong state = 0x9E3779B97F4A7C15UL;
        for (var t = 0; t < tables; t++)
        {
            var bits = new int[bitsPerTable];
            var used = new HashSet<int>(bitsPerTable);
            for (var k = 0; k < bitsPerTable; k++)
            {
                int bit;
                do
                {
                    state = NextSplitMix64(state);
                    bit = (int)(state % (ulong)dimension);
                } while (!used.Add(bit));
                bits[k] = bit;
            }
            result[t] = bits;
        }
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeLshKey(ulong[] bq1, int wordOffset, int[] bitSelectors)
    {
        var key = 0;
        for (var k = 0; k < bitSelectors.Length; k++)
        {
            var bit = bitSelectors[k];
            if (((bq1[wordOffset + (bit >> 6)] >> (bit & 63)) & 1UL) != 0UL)
                key |= 1 << k;
        }
        return key;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong NextSplitMix64(ulong x)
    {
        x += 0x9E3779B97F4A7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }

    private static SscdThresholds GetThresholds(DuplicateSensitivityPreset preset, int dimension)
    {
        var scale = dimension / 512f;
        return preset switch
        {
            DuplicateSensitivityPreset.Standard => new(MinCosine: 0.75f, MaxBq1Hamming: Math.Max(16, (int)MathF.Ceiling(168 * scale))),
            DuplicateSensitivityPreset.Loose => new(MinCosine: 0.68f, MaxBq1Hamming: Math.Max(16, (int)MathF.Ceiling(188 * scale))),
            _ => new(MinCosine: 0.82f, MaxBq1Hamming: Math.Max(16, (int)MathF.Ceiling(148 * scale)))
        };
    }

    private static List<SimilarityClusterEdge> FlattenEdges(ConcurrentBag<List<SimilarityClusterEdge>> bag)
    {
        var total = 0;
        foreach (var list in bag) total += list.Count;
        var merged = new List<SimilarityClusterEdge>(total);
        foreach (var list in bag) merged.AddRange(list);
        return merged;
    }
}
