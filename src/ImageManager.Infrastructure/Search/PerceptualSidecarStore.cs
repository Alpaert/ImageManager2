using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Dapper;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog.Duplicates;
using ImageManager.Core.Search;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Services;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Search;

/// <summary>
/// 感知相似定长二进制侧车库（{root}/perceptual_v1/）：
/// - records.bin：48 B/槽（ImageMetaId, FileSize, LastWriteTicks, aHash, dHash, pHash），100 万张仅 48 MB；
/// - histograms.bin：128 B/槽（64 维 ushort 定点直方图），与 records.bin 分离存放；
/// 检索时以瞬态只读 mmap 多核扫 records.bin，先算 3-Hash 汉明上界短路，仅对极少数未淘汰候选读取 histograms.bin。
/// </summary>
internal sealed class PerceptualSidecarStore : IDisposable
{
    public const int FormatVersion = 1;
    public const int HistogramBins = 64;
    private const int StreamBatchSize = 2000;
    private const string SubDirectoryName = "perceptual_v1";
    private const string HeaderFileName = "header.json";
    private const string RecordsFileName = "records.bin";
    private const string HistogramsFileName = "histograms.bin";
    private const float InvUShortMax = 1f / ushort.MaxValue;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly string _dirPath;
    private readonly IDbContextFactory _dbFactory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    public PerceptualSidecarStore(string rootDirectory, IDbContextFactory dbFactory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _dirPath = Path.Combine(rootDirectory, SubDirectoryName);
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
    }

    public async Task EnsureSyncedAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var watch = Stopwatch.StartNew();
            using var conn = _dbFactory.CreateConnection();
            var fingerprint = await ReadFingerprintAsync(conn, ct).ConfigureAwait(false);
            var existing = ReadHeaderLocked();
            if (existing is not null &&
                existing.FormatVersion == FormatVersion &&
                existing.HistogramBins == HistogramBins &&
                fingerprint.Matches(existing))
            {
                return;
            }

            var writtenCount = RebuildFromDatabaseLocked(conn, fingerprint, ct);
            AppLogger.Info(
                $"[PerceptualSidecar] Synced records={writtenCount} dbRows={fingerprint.RowCount} ms={watch.ElapsedMilliseconds}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<PerceptualSidecarSearchResult> SearchTopKAsync(
        ulong averageHash,
        ulong differenceHash,
        ulong perceptualHash,
        ReadOnlyMemory<double> histogram,
        IReadOnlySet<long>? allowedImageIds,
        int limit,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (limit <= 0 || histogram.Length != HistogramBins)
            return new PerceptualSidecarSearchResult([], 0, 0, 0);

        var queryHist = QuantizeHistogram(histogram.Span);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var header = ReadHeaderLocked();
            if (header is null || header.ActiveCount <= 0)
                return new PerceptualSidecarSearchResult([], 0, 0, 0);

            var recordsPath = Path.Combine(_dirPath, RecordsFileName);
            var histPath = Path.Combine(_dirPath, HistogramsFileName);
            if (!File.Exists(recordsPath) || !File.Exists(histPath))
                return new PerceptualSidecarSearchResult([], 0, 0, 0);

            var activeCount = header.ActiveCount;
            return await Task.Run(
                () => ExecuteParallelScan(
                    recordsPath,
                    histPath,
                    activeCount,
                    averageHash,
                    differenceHash,
                    perceptualHash,
                    queryHist,
                    allowedImageIds,
                    limit,
                    ct),
                ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LightweightSidecarStats?> GetStatsAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var header = ReadHeaderLocked();
            if (header is null)
                return null;

            long bytes = 0;
            if (Directory.Exists(_dirPath))
            {
                foreach (var file in Directory.EnumerateFiles(_dirPath))
                {
                    try { bytes += new FileInfo(file).Length; }
                    catch (IOException) { }
                }
            }

            return new LightweightSidecarStats("perceptual", header.ActiveCount, bytes, _dirPath);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<SidecarClusterScanOutput> FindNearDuplicatesAsync(
        DuplicateScopeFilter scopeFilter,
        IReadOnlySet<long>? skipImageIds,
        DuplicateSensitivityPreset sensitivity,
        IReadOnlySet<(long, long)> ignoredPairs,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var header = ReadHeaderLocked();
            if (header is null || header.ActiveCount <= 0)
                return new SidecarClusterScanOutput([], 0, 0);

            var recordsPath = Path.Combine(_dirPath, RecordsFileName);
            var histPath = Path.Combine(_dirPath, HistogramsFileName);
            var activeCount = header.ActiveCount;

            return await Task.Run(() => PerceptualDuplicateClusterer.FindNearDuplicates(
                recordsPath,
                histPath,
                activeCount,
                in scopeFilter,
                skipImageIds,
                sensitivity,
                ignoredPairs,
                ct), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _gate.Dispose();
    }

    private static unsafe PerceptualSidecarSearchResult ExecuteParallelScan(
        string recordsPath,
        string histPath,
        int activeCount,
        ulong baseAvg,
        ulong baseDiff,
        ulong basePerc,
        ushort[] queryHist,
        IReadOnlySet<long>? allowedImageIds,
        int limit,
        CancellationToken ct)
    {
        var expectedRecBytes = (long)activeCount * Unsafe.SizeOf<PerceptualRecord>();
        var expectedHistBytes = (long)activeCount * HistogramBins * sizeof(ushort);
        var recLen = new FileInfo(recordsPath).Length;
        var histLen = new FileInfo(histPath).Length;
        if (recLen < expectedRecBytes || histLen < expectedHistBytes)
            return new PerceptualSidecarSearchResult([], 0, 0, 0);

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
            var recBase = (PerceptualRecord*)(recRaw + recAccessor.PointerOffset);
            var histBase = (ushort*)(histRaw + histAccessor.PointerOffset);
            var recBaseAddr = (nint)recBase;
            var histBaseAddr = (nint)histBase;

            var workerCount = Math.Clamp(Environment.ProcessorCount, 1, 16);
            var chunkSize = Math.Max(4096, (activeCount + workerCount - 1) / workerCount);
            var partitionCount = (activeCount + chunkSize - 1) / chunkSize;
            var partials = new ConcurrentBag<List<PerceptualSidecarMatch>>();
            var evaluatedTotal = 0;
            var histEvaluatedTotal = 0;

            Parallel.For(
                0,
                partitionCount,
                new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = workerCount },
                partIndex =>
                {
                    var start = partIndex * chunkSize;
                    var end = Math.Min(activeCount, start + chunkSize);
                    var heap = new PriorityQueue<PerceptualSidecarMatch, PerceptualHeapKey>(
                        Math.Min(limit + 1, 1024), PerceptualHeapKeyComparer.Instance);
                    var localEvaluated = 0;
                    var localHistEvaluated = 0;
                    var records = (PerceptualRecord*)recBaseAddr;
                    var histograms = (ushort*)histBaseAddr;

                    for (var slot = start; slot < end; slot++)
                    {
                        if ((slot & 0x3FF) == 0)
                            ct.ThrowIfCancellationRequested();

                        ref readonly var rec = ref records[slot];
                        if (allowedImageIds is not null && !allowedImageIds.Contains(rec.ImageMetaId))
                            continue;

                        localEvaluated++;

                        var aDist = BitOperations.PopCount(baseAvg ^ rec.AverageHash);
                        var dDist = BitOperations.PopCount(baseDiff ^ rec.DifferenceHash);
                        var pDist = BitOperations.PopCount(basePerc ^ rec.PerceptualHash);

                        var votes = 0;
                        if (aDist <= SimilarImageScorer.AThreshold) votes++;
                        if (dDist <= SimilarImageScorer.DThreshold) votes++;
                        if (pDist <= SimilarImageScorer.PThreshold) votes++;

                        var hashBaseScore =
                            0.15f * (1f - Math.Clamp(aDist / 64f, 0f, 1f)) +
                            0.30f * (1f - Math.Clamp(dDist / 64f, 0f, 1f)) +
                            0.40f * (1f - Math.Clamp(pDist / 64f, 0f, 1f));
                        var maxPossibleScore = hashBaseScore + 0.15f;
                        var canBeStrict = votes >= 2;

                        // 一级 3-Hash 汉明上界短路：不满足阈值或绝无可能进入当前 Top-K 堆时，零直方图 I/O 直接淘汰。
                        if (!canBeStrict && maxPossibleScore < SimilarImageScorer.PerceptualFallbackThreshold)
                            continue;

                        if (heap.Count >= limit && heap.TryPeek(out _, out var worst))
                        {
                            if (worst.IsStrict && !canBeStrict)
                                continue;
                            if (worst.IsStrict == canBeStrict && maxPossibleScore <= worst.Score)
                                continue;
                        }

                        localHistEvaluated++;
                        var candHist = histograms + (long)slot * HistogramBins;
                        var intersectionUnits = 0;
                        for (var b = 0; b < HistogramBins; b++)
                        {
                            var q = queryHist[b];
                            var c = candHist[b];
                            intersectionUnits += q < c ? q : c;
                        }

                        var histSim = intersectionUnits * InvUShortMax;
                        var isStrict = canBeStrict && histSim >= (float)SimilarImageScorer.HistogramThreshold;
                        var score = hashBaseScore + 0.15f * Math.Clamp(histSim, 0f, 1f);
                        if (!isStrict && score < SimilarImageScorer.PerceptualFallbackThreshold)
                            continue;

                        var key = new PerceptualHeapKey(isStrict, score);
                        var match = new PerceptualSidecarMatch(rec.ImageMetaId, score, isStrict, rec.FileSize, rec.LastWriteTicks);
                        if (heap.Count < limit)
                        {
                            heap.Enqueue(match, key);
                        }
                        else if (heap.TryPeek(out _, out var currentWorst) &&
                                 PerceptualHeapKeyComparer.Instance.Compare(key, currentWorst) > 0)
                        {
                            heap.Dequeue();
                            heap.Enqueue(match, key);
                        }
                    }

                    Interlocked.Add(ref evaluatedTotal, localEvaluated);
                    Interlocked.Add(ref histEvaluatedTotal, localHistEvaluated);

                    if (heap.Count > 0)
                    {
                        var list = new List<PerceptualSidecarMatch>(heap.Count);
                        while (heap.TryDequeue(out var item, out _))
                            list.Add(item);
                        partials.Add(list);
                    }
                });

            var merged = new PriorityQueue<PerceptualSidecarMatch, PerceptualHeapKey>(
                Math.Min(limit + 1, 1024), PerceptualHeapKeyComparer.Instance);
            foreach (var list in partials)
            {
                foreach (var item in list)
                {
                    var key = new PerceptualHeapKey(item.IsStrict, item.Score);
                    if (merged.Count < limit)
                    {
                        merged.Enqueue(item, key);
                    }
                    else if (merged.TryPeek(out _, out var worst) &&
                             PerceptualHeapKeyComparer.Instance.Compare(key, worst) > 0)
                    {
                        merged.Dequeue();
                        merged.Enqueue(item, key);
                    }
                }
            }

            var finalMatches = new List<PerceptualSidecarMatch>(merged.Count);
            while (merged.TryDequeue(out var m, out _))
                finalMatches.Add(m);
            finalMatches.Sort(static (left, right) =>
            {
                var strictCmp = right.IsStrict.CompareTo(left.IsStrict);
                if (strictCmp != 0)
                    return strictCmp;
                var scoreCmp = right.Score.CompareTo(left.Score);
                if (scoreCmp != 0)
                    return scoreCmp;
                return left.ImageMetaId.CompareTo(right.ImageMetaId);
            });

            return new PerceptualSidecarSearchResult(finalMatches, evaluatedTotal, histEvaluatedTotal, activeCount);
        }
        finally
        {
            if (histRaw != null)
                histAccessor.SafeMemoryMappedViewHandle.ReleasePointer();
            if (recRaw != null)
                recAccessor.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    private int RebuildFromDatabaseLocked(
        SqliteConnection conn,
        PerceptualSyncFingerprint fingerprint,
        CancellationToken ct)
    {
        Directory.CreateDirectory(_dirPath);
        var stageDir = Path.Combine(_dirPath, $".stage_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);

        try
        {
            var stageRecPath = Path.Combine(stageDir, RecordsFileName);
            var stageHistPath = Path.Combine(stageDir, HistogramsFileName);
            var stageHeaderPath = Path.Combine(stageDir, HeaderFileName);

            var recSize = Unsafe.SizeOf<PerceptualRecord>();
            var histByteSize = HistogramBins * sizeof(ushort);
            var recBuf = new byte[recSize];
            var histU16 = new ushort[HistogramBins];
            var histBytes = new byte[histByteSize];
            var written = 0;

            using (var recStream = new FileStream(stageRecPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            using (var histStream = new FileStream(stageHistPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                long lastId = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var rows = conn.Query<(long Id, long FileSize, long LastWriteTicks, string PerceptualHash)>(
                        """
                        SELECT Id, FileSize, LastWriteTicks, PerceptualHash
                        FROM ImageMeta
                        WHERE HashStatus = 1
                          AND PerceptualHash IS NOT NULL
                          AND length(PerceptualHash) > 0
                          AND Id > @AfterId
                        ORDER BY Id
                        LIMIT @Limit
                        """,
                        new { AfterId = lastId, Limit = StreamBatchSize }).AsList();

                    if (rows.Count == 0)
                        break;

                    foreach (var row in rows)
                    {
                        lastId = row.Id;
                        if (!SimilarImageScorer.TryParsePerceptualHash(row.PerceptualHash, out var parsed) ||
                            parsed.Histogram.Length != HistogramBins)
                        {
                            continue;
                        }

                        var record = new PerceptualRecord(
                            row.Id,
                            row.FileSize,
                            row.LastWriteTicks,
                            parsed.Average,
                            parsed.Difference,
                            parsed.Perceptual);
                        MemoryMarshal.Write(recBuf, in record);
                        recStream.Write(recBuf);

                        QuantizeHistogramInto(parsed.Histogram, histU16);
                        Buffer.BlockCopy(histU16, 0, histBytes, 0, histByteSize);
                        histStream.Write(histBytes);
                        written++;
                    }
                }

                recStream.Flush(flushToDisk: false);
                histStream.Flush(flushToDisk: false);
            }

            var header = new PerceptualHeader
            {
                FormatVersion = FormatVersion,
                HistogramBins = HistogramBins,
                ActiveCount = written,
                SyncedRowCount = fingerprint.RowCount,
                SyncedMaxId = fingerprint.MaxId,
                SyncedMaxUpdatedAt = fingerprint.MaxUpdatedAt,
                SyncedIdChecksum = fingerprint.IdChecksum,
                SyncedStateChecksum = fingerprint.StateChecksum
            };
            File.WriteAllText(stageHeaderPath, JsonSerializer.Serialize(header, JsonOptions));

            File.Move(stageRecPath, Path.Combine(_dirPath, RecordsFileName), overwrite: true);
            File.Move(stageHistPath, Path.Combine(_dirPath, HistogramsFileName), overwrite: true);
            File.Move(stageHeaderPath, Path.Combine(_dirPath, HeaderFileName), overwrite: true);
            return written;
        }
        finally
        {
            try
            {
                if (Directory.Exists(stageDir))
                    Directory.Delete(stageDir, recursive: true);
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"[PerceptualSidecar] Failed to clean staging directory {stageDir}: {ex.Message}");
            }
        }
    }

    private static async Task<PerceptualSyncFingerprint> ReadFingerprintAsync(SqliteConnection conn, CancellationToken ct)
    {
        const string sql = """
            SELECT
                COUNT(*) AS RowCount,
                COALESCE(MAX(Id), 0) AS MaxId,
                COALESCE(MAX(UpdatedAt), '') AS MaxUpdatedAt,
                COALESCE(SUM(Id % 1000003), 0) AS IdChecksum,
                COALESCE(SUM(ABS(
                    COALESCE(FileSize, 0) +
                    COALESCE(LastWriteTicks, 0) +
                    COALESCE(SourceRevision, 0) +
                    length(PerceptualHash) +
                    unicode(substr(PerceptualHash, 1, 1)) * 31 +
                    unicode(substr(PerceptualHash, 66, 1)) * 17 +
                    unicode(substr(PerceptualHash, 131, 1)) * 13 +
                    unicode(substr(PerceptualHash, 196, 1)) * 7
                ) % 1000003), 0) AS StateChecksum
            FROM ImageMeta
            WHERE HashStatus = 1
              AND PerceptualHash IS NOT NULL
              AND length(PerceptualHash) > 0
            """;

        var row = await conn.QuerySingleAsync<(long RowCount, long MaxId, string MaxUpdatedAt, long IdSum, long StateSum)>(
            new CommandDefinition(sql, cancellationToken: ct)).ConfigureAwait(false);
        return new PerceptualSyncFingerprint(row.RowCount, row.MaxId, row.MaxUpdatedAt ?? string.Empty, row.IdSum, row.StateSum);
    }

    private PerceptualHeader? ReadHeaderLocked()
    {
        var path = Path.Combine(_dirPath, HeaderFileName);
        if (!File.Exists(path))
            return null;

        try
        {
            return JsonSerializer.Deserialize<PerceptualHeader>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[PerceptualSidecar] Failed to read header {path}: {ex.Message}");
            return null;
        }
    }

    internal static ushort[] QuantizeHistogram(ReadOnlySpan<double> histogram)
    {
        var result = new ushort[histogram.Length];
        QuantizeHistogramInto(histogram, result);
        return result;
    }

    private static void QuantizeHistogramInto(ReadOnlySpan<double> source, Span<ushort> destination)
    {
        for (var i = 0; i < source.Length; i++)
        {
            var clamped = Math.Clamp(source[i], 0.0, 1.0);
            destination[i] = (ushort)Math.Clamp((int)Math.Round(clamped * ushort.MaxValue), 0, ushort.MaxValue);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal readonly struct PerceptualRecord(
        long imageMetaId,
        long fileSize,
        long lastWriteTicks,
        ulong averageHash,
        ulong differenceHash,
        ulong perceptualHash)
    {
        public readonly long ImageMetaId = imageMetaId;
        public readonly long FileSize = fileSize;
        public readonly long LastWriteTicks = lastWriteTicks;
        public readonly ulong AverageHash = averageHash;
        public readonly ulong DifferenceHash = differenceHash;
        public readonly ulong PerceptualHash = perceptualHash;
    }

    private readonly record struct PerceptualHeapKey(bool IsStrict, float Score);

    private sealed class PerceptualHeapKeyComparer : IComparer<PerceptualHeapKey>
    {
        public static PerceptualHeapKeyComparer Instance { get; } = new();

        public int Compare(PerceptualHeapKey x, PerceptualHeapKey y)
        {
            var strictCmp = x.IsStrict.CompareTo(y.IsStrict);
            return strictCmp != 0 ? strictCmp : x.Score.CompareTo(y.Score);
        }
    }

    private readonly record struct PerceptualSyncFingerprint(
        long RowCount,
        long MaxId,
        string MaxUpdatedAt,
        long IdChecksum,
        long StateChecksum)
    {
        public bool Matches(PerceptualHeader header)
            => header.SyncedRowCount == RowCount &&
               header.SyncedMaxId == MaxId &&
               string.Equals(header.SyncedMaxUpdatedAt, MaxUpdatedAt, StringComparison.Ordinal) &&
               header.SyncedIdChecksum == IdChecksum &&
               header.SyncedStateChecksum == StateChecksum;
    }

    private sealed class PerceptualHeader
    {
        public int FormatVersion { get; set; }
        public int HistogramBins { get; set; }
        public int ActiveCount { get; set; }
        public long SyncedRowCount { get; set; }
        public long SyncedMaxId { get; set; }
        public string SyncedMaxUpdatedAt { get; set; } = string.Empty;
        public long SyncedIdChecksum { get; set; }
        public long SyncedStateChecksum { get; set; }
    }
}
