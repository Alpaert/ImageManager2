using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Dapper;
using ImageManager.Common.Helpers;
using ImageManager.Core.Search;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Services;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Search;

/// <summary>
/// 颜色（32 维）与氛围（51 维）低维特征定长二进制侧车库（{root}/sig_{key}__{ver}/）：
/// 全维值位于 [0, 1]，使用 ushort 定点量化（精度 < 1.5e-5，颜色 64 B/张、氛围 102 B/张），
/// 检索时通过瞬态只读 mmap + stackalloc 零堆分配并行执行原汁原味的卡方距离/加权 L2 打分。
/// </summary>
internal sealed class SignatureSidecarStore : IDisposable
{
    public const int FormatVersion = 1;
    private const int StreamBatchSize = 2000;
    private const string HeaderFileName = "header.json";
    private const string RecordsFileName = "records.bin";
    private const string VectorsFileName = "vectors_u16.bin";
    private const float InvUShortMax = 1f / ushort.MaxValue;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly string _rootDirectory;
    private readonly IDbContextFactory _dbFactory;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public SignatureSidecarStore(string rootDirectory, IDbContextFactory dbFactory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _rootDirectory = rootDirectory;
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
    }

    public async Task EnsureSyncedAsync(
        LightweightSignatureKind kind,
        string modelKey,
        string modelVersion,
        int expectedDimension,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var gate = GetGate(modelKey, modelVersion);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var watch = Stopwatch.StartNew();
            var dirPath = GetModelDirectory(modelKey, modelVersion);
            using var conn = _dbFactory.CreateConnection();
            var fingerprint = await ReadFingerprintAsync(conn, modelKey, modelVersion, expectedDimension, ct)
                .ConfigureAwait(false);

            var existing = ReadHeaderLocked(dirPath);
            if (existing is not null &&
                existing.FormatVersion == FormatVersion &&
                existing.Dimension == expectedDimension &&
                fingerprint.Matches(existing))
            {
                return;
            }

            var written = RebuildFromDatabaseLocked(conn, dirPath, modelKey, modelVersion, expectedDimension, fingerprint, ct);
            AppLogger.Info(
                $"[SignatureSidecar] Synced kind={kind} model={modelKey}/{modelVersion} " +
                $"dim={expectedDimension} rows={written} ms={watch.ElapsedMilliseconds}");
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<SignatureSidecarSearchResult> SearchTopKAsync(
        LightweightSignatureKind kind,
        string modelKey,
        string modelVersion,
        ReadOnlyMemory<float> queryVector,
        IReadOnlySet<long>? allowedImageIds,
        int limit,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (limit <= 0 || queryVector.Length == 0)
            return new SignatureSidecarSearchResult([], 0, 0);

        var gate = GetGate(modelKey, modelVersion);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dirPath = GetModelDirectory(modelKey, modelVersion);
            var header = ReadHeaderLocked(dirPath);
            if (header is null || header.ActiveCount <= 0 || header.Dimension != queryVector.Length)
                return new SignatureSidecarSearchResult([], 0, 0);

            var recordsPath = Path.Combine(dirPath, RecordsFileName);
            var vectorsPath = Path.Combine(dirPath, VectorsFileName);
            if (!File.Exists(recordsPath) || !File.Exists(vectorsPath))
                return new SignatureSidecarSearchResult([], 0, 0);

            var queryCopy = queryVector.ToArray();
            var activeCount = header.ActiveCount;
            var dim = header.Dimension;
            return await Task.Run(
                () => ExecuteParallelScan(
                    kind,
                    recordsPath,
                    vectorsPath,
                    activeCount,
                    dim,
                    queryCopy,
                    allowedImageIds,
                    limit,
                    ct),
                ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task DeleteModelAsync(string modelKey, string modelVersion, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var gate = GetGate(modelKey, modelVersion);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dirPath = GetModelDirectory(modelKey, modelVersion);
            if (Directory.Exists(dirPath))
                Directory.Delete(dirPath, recursive: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[SignatureSidecar] Failed to delete model {modelKey}/{modelVersion}: {ex.Message}");
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<LightweightSidecarStats>> GetStatsAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!Directory.Exists(_rootDirectory))
            return [];

        var results = new List<LightweightSidecarStats>();
        foreach (var dir in Directory.EnumerateDirectories(_rootDirectory, "sig_*"))
        {
            ct.ThrowIfCancellationRequested();
            var header = ReadHeaderLocked(dir);
            if (header is null)
                continue;

            long bytes = 0;
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                try { bytes += new FileInfo(file).Length; }
                catch (IOException) { }
            }

            results.Add(new LightweightSidecarStats(
                $"{header.ModelKey}/{header.ModelVersion}",
                header.ActiveCount,
                bytes,
                dir));
        }

        return await Task.FromResult(results).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var gate in _gates.Values)
            gate.Dispose();
        _gates.Clear();
    }

    private static unsafe SignatureSidecarSearchResult ExecuteParallelScan(
        LightweightSignatureKind kind,
        string recordsPath,
        string vectorsPath,
        int activeCount,
        int dim,
        float[] queryVector,
        IReadOnlySet<long>? allowedImageIds,
        int limit,
        CancellationToken ct)
    {
        var expectedRecBytes = (long)activeCount * Unsafe.SizeOf<SignatureRecord>();
        var expectedVecBytes = (long)activeCount * dim * sizeof(ushort);
        var recLen = new FileInfo(recordsPath).Length;
        var vecLen = new FileInfo(vectorsPath).Length;
        if (recLen < expectedRecBytes || vecLen < expectedVecBytes)
            return new SignatureSidecarSearchResult([], 0, 0);

        using var recStream = new FileStream(recordsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var vecStream = new FileStream(vectorsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var recMmf = MemoryMappedFile.CreateFromFile(recStream, null, expectedRecBytes, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
        using var vecMmf = MemoryMappedFile.CreateFromFile(vecStream, null, expectedVecBytes, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
        using var recAccessor = recMmf.CreateViewAccessor(0, expectedRecBytes, MemoryMappedFileAccess.Read);
        using var vecAccessor = vecMmf.CreateViewAccessor(0, expectedVecBytes, MemoryMappedFileAccess.Read);

        byte* recRaw = null;
        byte* vecRaw = null;
        recAccessor.SafeMemoryMappedViewHandle.AcquirePointer(ref recRaw);
        vecAccessor.SafeMemoryMappedViewHandle.AcquirePointer(ref vecRaw);
        try
        {
            var recBaseAddr = (nint)(recRaw + recAccessor.PointerOffset);
            var vecBaseAddr = (nint)(vecRaw + vecAccessor.PointerOffset);

            var workerCount = Math.Clamp(Environment.ProcessorCount, 1, 16);
            var chunkSize = Math.Max(4096, (activeCount + workerCount - 1) / workerCount);
            var partitionCount = (activeCount + chunkSize - 1) / chunkSize;
            var partials = new ConcurrentBag<List<SignatureSidecarMatch>>();
            var evaluatedTotal = 0;

            Parallel.For(
                0,
                partitionCount,
                new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = workerCount },
                partIndex =>
                {
                    var start = partIndex * chunkSize;
                    var end = Math.Min(activeCount, start + chunkSize);
                    var heap = new PriorityQueue<SignatureSidecarMatch, float>(Math.Min(limit + 1, 1024));
                    var localEvaluated = 0;
                    var records = (SignatureRecord*)recBaseAddr;
                    var vectors = (ushort*)vecBaseAddr;
                    Span<float> candidateBuf = dim <= 128 ? stackalloc float[dim] : new float[dim];
                    ReadOnlySpan<float> querySpan = queryVector;

                    for (var slot = start; slot < end; slot++)
                    {
                        if ((slot & 0x3FF) == 0)
                            ct.ThrowIfCancellationRequested();

                        ref readonly var rec = ref records[slot];
                        if (allowedImageIds is not null && !allowedImageIds.Contains(rec.ImageMetaId))
                            continue;

                        localEvaluated++;

                        var vecPtr = vectors + (long)slot * dim;
                        for (var d = 0; d < dim; d++)
                            candidateBuf[d] = vecPtr[d] * InvUShortMax;

                        var score = kind == LightweightSignatureKind.Color
                            ? ImageSignatureService.ColorScore(querySpan, candidateBuf)
                            : ImageSignatureService.AtmosphereScore(querySpan, candidateBuf);

                        if (!float.IsFinite(score))
                            continue;

                        var match = new SignatureSidecarMatch(
                            rec.ImageMetaId, score, rec.SourceFileSize, rec.SourceLastWriteTicks);
                        if (heap.Count < limit)
                        {
                            heap.Enqueue(match, score);
                        }
                        else if (heap.TryPeek(out _, out var minScore) && score > minScore)
                        {
                            heap.Dequeue();
                            heap.Enqueue(match, score);
                        }
                    }

                    Interlocked.Add(ref evaluatedTotal, localEvaluated);

                    if (heap.Count > 0)
                    {
                        var list = new List<SignatureSidecarMatch>(heap.Count);
                        while (heap.TryDequeue(out var item, out _))
                            list.Add(item);
                        partials.Add(list);
                    }
                });

            var merged = new PriorityQueue<SignatureSidecarMatch, float>(Math.Min(limit + 1, 1024));
            foreach (var list in partials)
            {
                foreach (var item in list)
                {
                    if (merged.Count < limit)
                    {
                        merged.Enqueue(item, item.Score);
                    }
                    else if (merged.TryPeek(out _, out var minScore) && item.Score > minScore)
                    {
                        merged.Dequeue();
                        merged.Enqueue(item, item.Score);
                    }
                }
            }

            var finalMatches = new List<SignatureSidecarMatch>(merged.Count);
            while (merged.TryDequeue(out var item, out _))
                finalMatches.Add(item);
            finalMatches.Sort(static (left, right) =>
            {
                var cmp = right.Score.CompareTo(left.Score);
                return cmp != 0 ? cmp : left.ImageMetaId.CompareTo(right.ImageMetaId);
            });

            return new SignatureSidecarSearchResult(finalMatches, evaluatedTotal, activeCount);
        }
        finally
        {
            if (vecRaw != null)
                vecAccessor.SafeMemoryMappedViewHandle.ReleasePointer();
            if (recRaw != null)
                recAccessor.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    private int RebuildFromDatabaseLocked(
        SqliteConnection conn,
        string dirPath,
        string modelKey,
        string modelVersion,
        int expectedDimension,
        SignatureSyncFingerprint fingerprint,
        CancellationToken ct)
    {
        Directory.CreateDirectory(dirPath);
        var stageDir = Path.Combine(dirPath, $".stage_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);

        try
        {
            var stageRecPath = Path.Combine(stageDir, RecordsFileName);
            var stageVecPath = Path.Combine(stageDir, VectorsFileName);
            var stageHeaderPath = Path.Combine(stageDir, HeaderFileName);

            var recSize = Unsafe.SizeOf<SignatureRecord>();
            var vecByteSize = expectedDimension * sizeof(ushort);
            var blobBytes = expectedDimension * sizeof(float);
            var recBuf = new byte[recSize];
            var floatBuf = new float[expectedDimension];
            var u16Buf = new ushort[expectedDimension];
            var vecBytes = new byte[vecByteSize];
            var written = 0;

            using (var recStream = new FileStream(stageRecPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            using (var vecStream = new FileStream(stageVecPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                long lastId = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var rows = conn.Query<(long ImageMetaId, byte[] Blob, long FileSize, long LastWriteTicks)>(
                        """
                        SELECT ie.ImageMetaId, ie.EmbeddingBlob, im.FileSize, im.LastWriteTicks
                        FROM ImageEmbedding ie
                        INNER JOIN ImageMeta im ON im.Id = ie.ImageMetaId
                        WHERE ie.ModelKey = @ModelKey
                          AND ie.ModelVersion = @ModelVersion
                          AND ie.EmbeddingDim = @Dim
                          AND length(ie.EmbeddingBlob) = @BlobBytes
                          AND ie.SourceFileSize = im.FileSize
                          AND ie.SourceLastWriteTicks = im.LastWriteTicks
                          AND ie.ImageMetaId > @AfterId
                        ORDER BY ie.ImageMetaId
                        LIMIT @Limit
                        """,
                        new
                        {
                            ModelKey = modelKey,
                            ModelVersion = modelVersion,
                            Dim = expectedDimension,
                            BlobBytes = blobBytes,
                            AfterId = lastId,
                            Limit = StreamBatchSize
                        }).AsList();

                    if (rows.Count == 0)
                        break;

                    foreach (var row in rows)
                    {
                        lastId = row.ImageMetaId;
                        if (row.Blob is null || row.Blob.Length != blobBytes)
                            continue;

                        Buffer.BlockCopy(row.Blob, 0, floatBuf, 0, blobBytes);
                        for (var d = 0; d < expectedDimension; d++)
                        {
                            var clamped = Math.Clamp(floatBuf[d], 0f, 1f);
                            u16Buf[d] = (ushort)Math.Clamp((int)MathF.Round(clamped * ushort.MaxValue), 0, ushort.MaxValue);
                        }

                        var record = new SignatureRecord(row.ImageMetaId, row.FileSize, row.LastWriteTicks);
                        MemoryMarshal.Write(recBuf, in record);
                        recStream.Write(recBuf);

                        Buffer.BlockCopy(u16Buf, 0, vecBytes, 0, vecByteSize);
                        vecStream.Write(vecBytes);
                        written++;
                    }
                }

                recStream.Flush(flushToDisk: false);
                vecStream.Flush(flushToDisk: false);
            }

            var header = new SignatureHeader
            {
                FormatVersion = FormatVersion,
                ModelKey = modelKey,
                ModelVersion = modelVersion,
                Dimension = expectedDimension,
                ActiveCount = written,
                SyncedRowCount = fingerprint.RowCount,
                SyncedMaxId = fingerprint.MaxId,
                SyncedMaxUpdatedAt = fingerprint.MaxUpdatedAt,
                SyncedIdChecksum = fingerprint.IdChecksum,
                SyncedStateChecksum = fingerprint.StateChecksum
            };
            File.WriteAllText(stageHeaderPath, JsonSerializer.Serialize(header, JsonOptions));

            File.Move(stageRecPath, Path.Combine(dirPath, RecordsFileName), overwrite: true);
            File.Move(stageVecPath, Path.Combine(dirPath, VectorsFileName), overwrite: true);
            File.Move(stageHeaderPath, Path.Combine(dirPath, HeaderFileName), overwrite: true);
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
                AppLogger.Warn($"[SignatureSidecar] Failed to clean staging directory {stageDir}: {ex.Message}");
            }
        }
    }

    private static async Task<SignatureSyncFingerprint> ReadFingerprintAsync(
        SqliteConnection conn,
        string modelKey,
        string modelVersion,
        int expectedDimension,
        CancellationToken ct)
    {
        const string sql = """
            SELECT
                COUNT(*) AS RowCount,
                COALESCE(MAX(ie.ImageMetaId), 0) AS MaxId,
                COALESCE(MAX(ie.UpdatedAt), '') AS MaxUpdatedAt,
                COALESCE(SUM(ie.ImageMetaId % 1000003), 0) AS IdChecksum,
                COALESCE(SUM(ABS(COALESCE(im.FileSize, 0) + COALESCE(im.LastWriteTicks, 0)) % 1000003), 0) AS StateChecksum
            FROM ImageEmbedding ie
            INNER JOIN ImageMeta im ON im.Id = ie.ImageMetaId
            WHERE ie.ModelKey = @ModelKey
              AND ie.ModelVersion = @ModelVersion
              AND ie.EmbeddingDim = @Dim
              AND length(ie.EmbeddingBlob) = @BlobBytes
              AND ie.SourceFileSize = im.FileSize
              AND ie.SourceLastWriteTicks = im.LastWriteTicks
            """;

        var row = await conn.QuerySingleAsync<(long RowCount, long MaxId, string MaxUpdatedAt, long IdSum, long StateSum)>(
            new CommandDefinition(
                sql,
                new
                {
                    ModelKey = modelKey,
                    ModelVersion = modelVersion,
                    Dim = expectedDimension,
                    BlobBytes = expectedDimension * sizeof(float)
                },
                cancellationToken: ct)).ConfigureAwait(false);
        return new SignatureSyncFingerprint(row.RowCount, row.MaxId, row.MaxUpdatedAt ?? string.Empty, row.IdSum, row.StateSum);
    }

    private static SignatureHeader? ReadHeaderLocked(string dirPath)
    {
        var path = Path.Combine(dirPath, HeaderFileName);
        if (!File.Exists(path))
            return null;

        try
        {
            return JsonSerializer.Deserialize<SignatureHeader>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[SignatureSidecar] Failed to read header {path}: {ex.Message}");
            return null;
        }
    }

    private SemaphoreSlim GetGate(string modelKey, string modelVersion)
        => _gates.GetOrAdd($"{modelKey}__{modelVersion}", static _ => new SemaphoreSlim(1, 1));

    private string GetModelDirectory(string modelKey, string modelVersion)
        => Path.Combine(_rootDirectory, $"sig_{SanitizeSegment(modelKey)}__{SanitizeSegment(modelVersion)}");

    private static string SanitizeSegment(string value)
    {
        var chars = value.Trim().ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (!char.IsLetterOrDigit(c) && c is not ('-' or '_' or '.'))
                chars[i] = '_';
        }
        return new string(chars);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private readonly struct SignatureRecord(long imageMetaId, long sourceFileSize, long sourceLastWriteTicks)
    {
        public readonly long ImageMetaId = imageMetaId;
        public readonly long SourceFileSize = sourceFileSize;
        public readonly long SourceLastWriteTicks = sourceLastWriteTicks;
    }

    private readonly record struct SignatureSyncFingerprint(
        long RowCount,
        long MaxId,
        string MaxUpdatedAt,
        long IdChecksum,
        long StateChecksum)
    {
        public bool Matches(SignatureHeader header)
            => header.SyncedRowCount == RowCount &&
               header.SyncedMaxId == MaxId &&
               string.Equals(header.SyncedMaxUpdatedAt, MaxUpdatedAt, StringComparison.Ordinal) &&
               header.SyncedIdChecksum == IdChecksum &&
               header.SyncedStateChecksum == StateChecksum;
    }

    private sealed class SignatureHeader
    {
        public int FormatVersion { get; set; }
        public string ModelKey { get; set; } = string.Empty;
        public string ModelVersion { get; set; } = string.Empty;
        public int Dimension { get; set; }
        public int ActiveCount { get; set; }
        public long SyncedRowCount { get; set; }
        public long SyncedMaxId { get; set; }
        public string SyncedMaxUpdatedAt { get; set; } = string.Empty;
        public long SyncedIdChecksum { get; set; }
        public long SyncedStateChecksum { get; set; }
    }
}
