using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog.Duplicates;
using ImageManager.Core.Search;
using ImageManager.Infrastructure.Data;

namespace ImageManager.Infrastructure.Search;

internal sealed class SidecarVectorHeader
{
    public int FormatVersion { get; set; } = 1;
    public string ModelKey { get; set; } = string.Empty;
    public string ModelVersion { get; set; } = string.Empty;
    public int Dimension { get; set; }
    public int TotalSlots { get; set; }
    public int ActiveSlots { get; set; }
    public int TombstoneSlots { get; set; }
    public long SyncedRowCount { get; set; }
    public long SyncedMaxImageMetaId { get; set; }
    public string SyncedMaxUpdatedAt { get; set; } = string.Empty;
    public long SyncedIdChecksum { get; set; }
    public long SyncedStateChecksum { get; set; }
}

internal readonly record struct SidecarSyncFingerprint(
    long RowCount,
    long MaxImageMetaId,
    string MaxUpdatedAt,
    long IdChecksum,
    long StateChecksum)
{
    public bool Matches(SidecarVectorHeader header) =>
        header.SyncedRowCount == RowCount &&
        header.SyncedMaxImageMetaId == MaxImageMetaId &&
        string.Equals(header.SyncedMaxUpdatedAt, MaxUpdatedAt, StringComparison.Ordinal) &&
        header.SyncedIdChecksum == IdChecksum &&
        header.SyncedStateChecksum == StateChecksum;
}

/// <summary>
/// 统一高维向量侧车存储实现：每个模型独立目录存放定长 records.bin + vectors_sq8.bin + vectors_bq1.bin，
/// 检索走零托管堆 mmap 两阶段 SIMD，写入支持增量追加、墓碑标记与自动紧缩，并与 SQLite 无损同步。
/// </summary>
public sealed class SidecarVectorStore : ISidecarVectorStore
{
    private const int CurrentFormatVersion = 1;
    private const int AutoCompactMinimumTombstones = 1000;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _vectorsRoot;
    private readonly SidecarVectorSynchronizer? _synchronizer;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _modelGates = new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;

    public SidecarVectorStore(string vectorsRoot, IDbContextFactory? dbFactory = null)
    {
        if (string.IsNullOrWhiteSpace(vectorsRoot))
            throw new ArgumentException("侧车向量目录不能为空。", nameof(vectorsRoot));

        _vectorsRoot = Path.GetFullPath(vectorsRoot);
        Directory.CreateDirectory(_vectorsRoot);
        _synchronizer = dbFactory is not null ? new SidecarVectorSynchronizer(dbFactory) : null;
    }

    public Task EnsureSyncedFromDatabaseAsync(
        string modelKey,
        string modelVersion,
        int expectedDimension,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_synchronizer is null)
            return Task.CompletedTask;

        return Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var gate = GetGate(modelKey, modelVersion);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _synchronizer.EnsureSyncedLockedAsync(this, modelKey, modelVersion, expectedDimension, ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }, CancellationToken.None);
    }

    public async Task<SidecarVectorSearchResult> SearchTopKAsync(
        string modelKey,
        string modelVersion,
        int expectedDimension,
        ReadOnlyMemory<float> queryEmbedding,
        IReadOnlySet<long>? allowedImageMetaIds,
        int limit,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (limit <= 0 || expectedDimension <= 0 || queryEmbedding.Length != expectedDimension)
            return new SidecarVectorSearchResult([], 0, false);

        var gate = GetGate(modelKey, modelVersion);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dir = GetModelDirectory(modelKey, modelVersion);
            var header = TryReadHeader(dir);
            if (header is null ||
                header.FormatVersion != CurrentFormatVersion ||
                header.Dimension != expectedDimension ||
                header.TotalSlots <= 0 ||
                header.ActiveSlots <= 0)
            {
                return new SidecarVectorSearchResult([], 0, false);
            }

            var recPath = Path.Combine(dir, "records.bin");
            var sq8Path = Path.Combine(dir, "vectors_sq8.bin");
            var bq1Path = Path.Combine(dir, "vectors_bq1.bin");
            if (!File.Exists(recPath) || !File.Exists(sq8Path))
                return new SidecarVectorSearchResult([], 0, false);

            return await Task.Run(() => SidecarVectorSearchEngine.Search(
                recPath,
                sq8Path,
                bq1Path,
                header.TotalSlots,
                header.ActiveSlots,
                header.Dimension,
                queryEmbedding.Span,
                allowedImageMetaIds,
                limit,
                ct), ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    internal async Task<SidecarClusterScanOutput> FindDerivativeDuplicatesAsync(
        string modelKey,
        string modelVersion,
        int expectedDimension,
        DuplicateScopeFilter scopeFilter,
        IReadOnlySet<long>? skipImageIds,
        DuplicateSensitivityPreset sensitivity,
        IReadOnlySet<(long, long)> ignoredPairs,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (expectedDimension <= 0)
            return new SidecarClusterScanOutput([], 0, 0);

        var gate = GetGate(modelKey, modelVersion);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dir = GetModelDirectory(modelKey, modelVersion);
            var header = TryReadHeader(dir);
            if (header is null ||
                header.FormatVersion != CurrentFormatVersion ||
                header.Dimension != expectedDimension ||
                header.TotalSlots <= 0 ||
                header.ActiveSlots <= 0)
            {
                return new SidecarClusterScanOutput([], 0, 0);
            }

            var recPath = Path.Combine(dir, "records.bin");
            var sq8Path = Path.Combine(dir, "vectors_sq8.bin");
            var bq1Path = Path.Combine(dir, "vectors_bq1.bin");
            var totalSlots = header.TotalSlots;
            var dim = header.Dimension;

            return await Task.Run(() => SscdDuplicateClusterer.FindDerivativeDuplicates(
                recPath,
                sq8Path,
                bq1Path,
                totalSlots,
                dim,
                in scopeFilter,
                skipImageIds,
                sensitivity,
                ignoredPairs,
                ct), ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task UpsertBatchAsync(
        string modelKey,
        string modelVersion,
        int expectedDimension,
        IReadOnlyList<SidecarVectorWriteItem> items,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (items.Count == 0)
            return;

        var gate = GetGate(modelKey, modelVersion);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() => UpsertBatchLocked(modelKey, modelVersion, expectedDimension, items, syncFingerprint: null, ct), ct)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task DeleteModelAsync(string modelKey, string modelVersion, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var gate = GetGate(modelKey, modelVersion);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var dir = GetModelDirectory(modelKey, modelVersion);
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[SidecarVectorStore] 删除侧车目录失败 ({modelKey}/{modelVersion}): {ex.Message}");
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task CompactAsync(string modelKey, string modelVersion, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var gate = GetGate(modelKey, modelVersion);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() => CompactLocked(modelKey, modelVersion, ct), ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public Task<IReadOnlyList<SidecarVectorModelStats>> GetModelStatsAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return Task.Run<IReadOnlyList<SidecarVectorModelStats>>(() =>
        {
            var stats = new List<SidecarVectorModelStats>();
            if (!Directory.Exists(_vectorsRoot))
                return stats;

            foreach (var dir in Directory.EnumerateDirectories(_vectorsRoot))
            {
                ct.ThrowIfCancellationRequested();
                var header = TryReadHeader(dir);
                if (header is null
                    || header.FormatVersion != CurrentFormatVersion
                    || string.IsNullOrWhiteSpace(header.ModelKey)
                    || string.IsNullOrWhiteSpace(header.ModelVersion)
                    || header.Dimension <= 0)
                    continue;

                long totalBytes = 0;
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    try { totalBytes += new FileInfo(file).Length; }
                    catch (IOException) { }
                }

                stats.Add(new SidecarVectorModelStats(
                    header.ModelKey,
                    header.ModelVersion,
                    header.Dimension,
                    header.ActiveSlots,
                    header.TombstoneSlots,
                    totalBytes));
            }

            return stats;
        }, ct);
    }

    internal SidecarVectorHeader? ReadHeaderLocked(string modelKey, string modelVersion) =>
        TryReadHeader(GetModelDirectory(modelKey, modelVersion));

    internal void UpsertBatchLocked(
        string modelKey,
        string modelVersion,
        int expectedDimension,
        IReadOnlyList<SidecarVectorWriteItem> items,
        SidecarSyncFingerprint? syncFingerprint,
        CancellationToken ct)
    {
        var dir = GetModelDirectory(modelKey, modelVersion);
        Directory.CreateDirectory(dir);
        var recPath = Path.Combine(dir, "records.bin");
        var sq8Path = Path.Combine(dir, "vectors_sq8.bin");
        var bq1Path = Path.Combine(dir, "vectors_bq1.bin");

        var header = TryReadHeader(dir);
        if (header is null || header.FormatVersion != CurrentFormatVersion || header.Dimension != expectedDimension)
        {
            header = new SidecarVectorHeader
            {
                FormatVersion = CurrentFormatVersion,
                ModelKey = modelKey,
                ModelVersion = modelVersion,
                Dimension = expectedDimension
            };
            DeleteFileQuietly(recPath);
            DeleteFileQuietly(sq8Path);
            DeleteFileQuietly(bq1Path);
        }

        // 建立现有 ImageMetaId → 槽位索引，仅用于本次批量写入后即释放（不常驻堆内存）。
        var existingSlots = LoadActiveSlotLookup(recPath, header.TotalSlots);
        var bq1ByteLen = VectorQuantizer.GetBq1ByteLength(expectedDimension);
        var bq1Words = VectorQuantizer.GetBq1WordCount(expectedDimension);
        var unitBuf = new float[expectedDimension];
        var sq8Buf = new sbyte[expectedDimension];
        var bq1Buf = new ulong[bq1Words];

        using (var recStream = new FileStream(recPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
        using (var sq8Stream = new FileStream(sq8Path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
        using (var bq1Stream = new FileStream(bq1Path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
        {
            recStream.Seek((long)header.TotalSlots * Marshal.SizeOf<SidecarRecord>(), SeekOrigin.Begin);
            sq8Stream.Seek((long)header.TotalSlots * expectedDimension, SeekOrigin.Begin);
            bq1Stream.Seek((long)header.TotalSlots * bq1ByteLen, SeekOrigin.Begin);

            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                if (item.Embedding.Length != expectedDimension)
                    continue;
                if (!VectorQuantizer.TryNormalizeL2(item.Embedding, unitBuf))
                    continue;

                VectorQuantizer.QuantizeSq8(unitBuf, sq8Buf, out var scale);
                VectorQuantizer.QuantizeBq1(unitBuf, bq1Buf);

                if (existingSlots.TryGetValue(item.ImageMetaId, out var oldSlot))
                {
                    MarkTombstone(recStream, oldSlot);
                    header.ActiveSlots = Math.Max(0, header.ActiveSlots - 1);
                    header.TombstoneSlots++;
                }

                var newSlot = header.TotalSlots;
                var record = new SidecarRecord
                {
                    ImageMetaId = item.ImageMetaId,
                    SourceFileSize = item.SourceFileSize,
                    SourceLastWriteTicks = item.SourceLastWriteTicks,
                    Sq8Scale = scale,
                    Flags = SidecarRecord.FlagActive
                };

                recStream.Seek((long)newSlot * Marshal.SizeOf<SidecarRecord>(), SeekOrigin.Begin);
                WriteStruct(recStream, in record);
                sq8Stream.Write(MemoryMarshal.AsBytes(sq8Buf.AsSpan()));
                bq1Stream.Write(MemoryMarshal.AsBytes(bq1Buf.AsSpan()));

                existingSlots[item.ImageMetaId] = newSlot;
                header.TotalSlots++;
                header.ActiveSlots++;
            }
        }

        if (syncFingerprint is { } fp)
            ApplyFingerprint(header, fp);

        WriteHeaderAtomically(dir, header);

        if (header.TombstoneSlots >= AutoCompactMinimumTombstones &&
            header.TombstoneSlots * 5 >= header.TotalSlots)
        {
            CompactLocked(modelKey, modelVersion, ct);
        }
    }

    internal void RebuildFromStreamLocked(
        string modelKey,
        string modelVersion,
        int expectedDimension,
        Action<Action<SidecarVectorWriteItem>> produceItems,
        SidecarSyncFingerprint syncFingerprint,
        CancellationToken ct)
    {
        var dir = GetModelDirectory(modelKey, modelVersion);
        Directory.CreateDirectory(dir);
        var stageDir = Path.Combine(_vectorsRoot, $".stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);

        try
        {
            var recTmp = Path.Combine(stageDir, "records.bin");
            var sq8Tmp = Path.Combine(stageDir, "vectors_sq8.bin");
            var bq1Tmp = Path.Combine(stageDir, "vectors_bq1.bin");

            var bq1Words = VectorQuantizer.GetBq1WordCount(expectedDimension);
            var unitBuf = new float[expectedDimension];
            var sq8Buf = new sbyte[expectedDimension];
            var bq1Buf = new ulong[bq1Words];
            var total = 0;

            using (var recStream = new FileStream(recTmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            using (var sq8Stream = new FileStream(sq8Tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072))
            using (var bq1Stream = new FileStream(bq1Tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            {
                produceItems(item =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (item.Embedding.Length != expectedDimension)
                        return;
                    if (!VectorQuantizer.TryNormalizeL2(item.Embedding, unitBuf))
                        return;

                    VectorQuantizer.QuantizeSq8(unitBuf, sq8Buf, out var scale);
                    VectorQuantizer.QuantizeBq1(unitBuf, bq1Buf);

                    var record = new SidecarRecord
                    {
                        ImageMetaId = item.ImageMetaId,
                        SourceFileSize = item.SourceFileSize,
                        SourceLastWriteTicks = item.SourceLastWriteTicks,
                        Sq8Scale = scale,
                        Flags = SidecarRecord.FlagActive
                    };

                    WriteStruct(recStream, in record);
                    sq8Stream.Write(MemoryMarshal.AsBytes(sq8Buf.AsSpan()));
                    bq1Stream.Write(MemoryMarshal.AsBytes(bq1Buf.AsSpan()));
                    total++;
                });
            }

            var header = new SidecarVectorHeader
            {
                FormatVersion = CurrentFormatVersion,
                ModelKey = modelKey,
                ModelVersion = modelVersion,
                Dimension = expectedDimension,
                TotalSlots = total,
                ActiveSlots = total,
                TombstoneSlots = 0
            };
            ApplyFingerprint(header, syncFingerprint);

            ReplaceFile(recTmp, Path.Combine(dir, "records.bin"));
            ReplaceFile(sq8Tmp, Path.Combine(dir, "vectors_sq8.bin"));
            ReplaceFile(bq1Tmp, Path.Combine(dir, "vectors_bq1.bin"));
            WriteHeaderAtomically(dir, header);
        }
        finally
        {
            TryDeleteDirectoryQuietly(stageDir);
        }
    }

    internal void UpdateSyncFingerprintLocked(string modelKey, string modelVersion, SidecarSyncFingerprint fp)
    {
        var dir = GetModelDirectory(modelKey, modelVersion);
        var header = TryReadHeader(dir);
        if (header is null)
            return;

        ApplyFingerprint(header, fp);
        WriteHeaderAtomically(dir, header);
    }

    private void CompactLocked(string modelKey, string modelVersion, CancellationToken ct)
    {
        var dir = GetModelDirectory(modelKey, modelVersion);
        var header = TryReadHeader(dir);
        if (header is null || header.TombstoneSlots == 0 || header.TotalSlots <= 0)
            return;

        var recSrcPath = Path.Combine(dir, "records.bin");
        var sq8SrcPath = Path.Combine(dir, "vectors_sq8.bin");
        var bq1SrcPath = Path.Combine(dir, "vectors_bq1.bin");
        if (!File.Exists(recSrcPath) || !File.Exists(sq8SrcPath) || !File.Exists(bq1SrcPath))
            return;

        var stageDir = Path.Combine(_vectorsRoot, $".compact-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);
        try
        {
            var recTmp = Path.Combine(stageDir, "records.bin");
            var sq8Tmp = Path.Combine(stageDir, "vectors_sq8.bin");
            var bq1Tmp = Path.Combine(stageDir, "vectors_bq1.bin");

            var recSize = Marshal.SizeOf<SidecarRecord>();
            var sq8Size = header.Dimension;
            var bq1Size = VectorQuantizer.GetBq1ByteLength(header.Dimension);
            var recBytes = new byte[recSize];
            var sq8Bytes = new byte[sq8Size];
            var bq1Bytes = new byte[bq1Size];
            var activeWritten = 0;

            using (var recIn = new FileStream(recSrcPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var sq8In = new FileStream(sq8SrcPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var bq1In = new FileStream(bq1SrcPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var recOut = new FileStream(recTmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            using (var sq8Out = new FileStream(sq8Tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072))
            using (var bq1Out = new FileStream(bq1Tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            {
                for (var slot = 0; slot < header.TotalSlots; slot++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!ReadExact(recIn, recBytes) || !ReadExact(sq8In, sq8Bytes) || !ReadExact(bq1In, bq1Bytes))
                        break;

                    var rec = MemoryMarshal.Read<SidecarRecord>(recBytes);
                    if (rec.Flags != SidecarRecord.FlagActive)
                        continue;

                    recOut.Write(recBytes);
                    sq8Out.Write(sq8Bytes);
                    bq1Out.Write(bq1Bytes);
                    activeWritten++;
                }
            }

            header.TotalSlots = activeWritten;
            header.ActiveSlots = activeWritten;
            header.TombstoneSlots = 0;

            ReplaceFile(recTmp, recSrcPath);
            ReplaceFile(sq8Tmp, sq8SrcPath);
            ReplaceFile(bq1Tmp, bq1SrcPath);
            WriteHeaderAtomically(dir, header);
        }
        finally
        {
            TryDeleteDirectoryQuietly(stageDir);
        }
    }

    private static Dictionary<long, int> LoadActiveSlotLookup(string recPath, int totalSlots)
    {
        var map = new Dictionary<long, int>(Math.Max(16, totalSlots));
        if (totalSlots <= 0 || !File.Exists(recPath))
            return map;

        var recSize = Marshal.SizeOf<SidecarRecord>();
        var buffer = new byte[recSize];
        using var stream = new FileStream(recPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        for (var slot = 0; slot < totalSlots; slot++)
        {
            if (!ReadExact(stream, buffer))
                break;
            var rec = MemoryMarshal.Read<SidecarRecord>(buffer);
            if (rec.Flags == SidecarRecord.FlagActive)
                map[rec.ImageMetaId] = slot;
        }

        return map;
    }

    private static void MarkTombstone(FileStream recStream, int slot)
    {
        var recSize = Marshal.SizeOf<SidecarRecord>();
        var flagsOffset = (long)slot * recSize + recSize - sizeof(uint);
        recStream.Seek(flagsOffset, SeekOrigin.Begin);
        Span<byte> flagBytes = stackalloc byte[sizeof(uint)];
        MemoryMarshal.Write(flagBytes, SidecarRecord.FlagTombstone);
        recStream.Write(flagBytes);
    }

    private static void WriteStruct(FileStream stream, in SidecarRecord record)
    {
        Span<byte> bytes = stackalloc byte[Marshal.SizeOf<SidecarRecord>()];
        MemoryMarshal.Write(bytes, in record);
        stream.Write(bytes);
    }

    private static bool ReadExact(Stream stream, byte[] buffer)
    {
        var readTotal = 0;
        while (readTotal < buffer.Length)
        {
            var read = stream.Read(buffer, readTotal, buffer.Length - readTotal);
            if (read <= 0)
                return false;
            readTotal += read;
        }
        return true;
    }

    private static void ApplyFingerprint(SidecarVectorHeader header, SidecarSyncFingerprint fp)
    {
        header.SyncedRowCount = fp.RowCount;
        header.SyncedMaxImageMetaId = fp.MaxImageMetaId;
        header.SyncedMaxUpdatedAt = fp.MaxUpdatedAt;
        header.SyncedIdChecksum = fp.IdChecksum;
        header.SyncedStateChecksum = fp.StateChecksum;
    }

    private static SidecarVectorHeader? TryReadHeader(string modelDir)
    {
        var headerPath = Path.Combine(modelDir, "header.json");
        if (!File.Exists(headerPath))
            return null;

        try
        {
            var json = File.ReadAllText(headerPath);
            return JsonSerializer.Deserialize<SidecarVectorHeader>(json);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[SidecarVectorStore] 读取 header.json 失败 ({headerPath}): {ex.Message}");
            return null;
        }
    }

    private static void WriteHeaderAtomically(string modelDir, SidecarVectorHeader header)
    {
        var target = Path.Combine(modelDir, "header.json");
        var temp = Path.Combine(modelDir, $"header.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(temp, JsonSerializer.Serialize(header, JsonOptions));
        ReplaceFile(temp, target);
    }

    private static void ReplaceFile(string source, string destination)
    {
        File.Move(source, destination, overwrite: true);
    }

    private string GetModelDirectory(string modelKey, string modelVersion)
    {
        var safeKey = SanitizeSegment(modelKey);
        var safeVer = SanitizeSegment(modelVersion);
        return Path.Combine(_vectorsRoot, $"{safeKey}__{safeVer}");
    }

    private static string SanitizeSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Trim().Select(c => invalid.Contains(c) || c == ' ' ? '_' : c).ToArray();
        return chars.Length == 0 ? "unknown" : new string(chars);
    }

    private SemaphoreSlim GetGate(string modelKey, string modelVersion) =>
        _modelGates.GetOrAdd($"{modelKey}|{modelVersion}", static _ => new SemaphoreSlim(1, 1));

    private static void DeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[SidecarVectorStore] 删除文件失败 ({path}): {ex.Message}");
        }
    }

    private static void TryDeleteDirectoryQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[SidecarVectorStore] 清理临时目录失败 ({path}): {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        foreach (var gate in _modelGates.Values)
            gate.Dispose();
        _modelGates.Clear();
    }
}
