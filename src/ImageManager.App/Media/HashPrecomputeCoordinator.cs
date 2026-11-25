using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Channels;
using ImageManager.App.Services;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.App.Media;

/// <summary>
/// 后台感知哈希预计算、批量写入与内存缓存预热协作者。
/// </summary>
public sealed class HashPrecomputeCoordinator
{
    private readonly IImageMetaRepository _metaRepo;
    private readonly IThumbnailCacheService _thumbCache;
    private readonly IHashService? _hashService;
    private readonly IDispatcher _dispatcher;
    private readonly Action _notifyAutomaticMaintenanceInteraction;
    private readonly Func<CancellationTokenSource, CancellationTokenSource?> _exchangeManualHashCts;
    private readonly Func<IReadOnlyList<string>> _getAllFiles;
    private readonly Action<string> _setBackgroundStatusText;
    private readonly Action<string, CancellationToken, Func<CancellationToken, Task>> _runBackgroundSafe;

    private readonly ConcurrentDictionary<string, string> _phashCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _hashGate = new(1, 1);

    public HashPrecomputeCoordinator(
        IImageMetaRepository metaRepo,
        IThumbnailCacheService thumbCache,
        IHashService? hashService,
        IDispatcher dispatcher,
        Action notifyAutomaticMaintenanceInteraction,
        Func<CancellationTokenSource, CancellationTokenSource?> exchangeManualHashCts,
        Func<IReadOnlyList<string>> getAllFiles,
        Action<string> setBackgroundStatusText,
        Action<string, CancellationToken, Func<CancellationToken, Task>> runBackgroundSafe)
    {
        _metaRepo = metaRepo;
        _thumbCache = thumbCache;
        _hashService = hashService;
        _dispatcher = dispatcher;
        _notifyAutomaticMaintenanceInteraction = notifyAutomaticMaintenanceInteraction;
        _exchangeManualHashCts = exchangeManualHashCts;
        _getAllFiles = getAllFiles;
        _setBackgroundStatusText = setBackgroundStatusText;
        _runBackgroundSafe = runBackgroundSafe;
    }

    public void ClearCache() => _phashCache.Clear();

    /// <summary>
    /// 显式或高优先级哈希预计算入口：替换并取消旧的手动令牌，并与自动维护共用并发门控。
    /// </summary>
    public async Task PrecomputeManualAsync(CancellationToken ct, long? folderId = null, IReadOnlyCollection<string>? paths = null)
    {
        _notifyAutomaticMaintenanceInteraction();
        if (AutoTagRuntimeState.IsRunning)
        {
            AppLogger.Info("HashPrecompute skipped while auto-tagging is running");
            return;
        }

        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linkedCts.Token;
        var oldCts = _exchangeManualHashCts(linkedCts);
        oldCts?.Cancel();
        oldCts?.Dispose();

        if (!await _hashGate.WaitAsync(0, token).ConfigureAwait(false))
        {
            try { await _hashGate.WaitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }

        try
        {
            if (token.IsCancellationRequested) return;
            await PrecomputeCoreAsync(token, folderId, paths).ConfigureAwait(false);
        }
        finally
        {
            _hashGate.Release();
        }
    }

    /// <summary>
    /// 自动维护专用的非抢占式哈希预计算入口；不替换手动哈希取消令牌。
    /// </summary>
    public async Task<bool> TryPrecomputeAutomaticAsync(
        long? folderId,
        IReadOnlyCollection<string> files,
        Action ensureCurrent,
        CancellationToken ct)
    {
        if (!await _hashGate.WaitAsync(0, ct).ConfigureAwait(false))
            return false;

        try
        {
            ensureCurrent();
            if (AutoTagRuntimeState.IsRunning) return false;
            await PrecomputeCoreAsync(ct, folderId, files).ConfigureAwait(false);
            ensureCurrent();
            return true;
        }
        finally
        {
            _hashGate.Release();
        }
    }

    private async Task PrecomputeCoreAsync(CancellationToken ct, long? folderId, IReadOnlyCollection<string>? paths = null)
    {
        if (AutoTagRuntimeState.IsRunning) return;

        var files = (paths ?? _getAllFiles()).ToArray();
        if (files.Length == 0) return;

        var existingSet = await GetHashedPathsWithRetryAsync(files, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var needsHashing = files
            .Where(f => !existingSet.Contains(f))
            .Where(FileTypeConstants.IsImageFile)
            .ToList();
        AppLogger.Memory($"HashPrecompute.Start totalFiles={files.Length} hashed={existingSet.Count} needsHashing={needsHashing.Count}");
        if (needsHashing.Count == 0)
        {
            AppLogger.Memory($"HashPrecompute.End processed=0 totalFiles={files.Length} hashed={existingSet.Count} needsHashing=0");
            return;
        }

        var fileHashCache = await LoadFileHashCacheAsync(needsHashing, ct).ConfigureAwait(false);
        var metaByPath = await EnsureMetadataIndexAsync(needsHashing, folderId, ct).ConfigureAwait(false);

        var channel = Channel.CreateBounded<HashWorkItem>(
            new BoundedChannelOptions(50)
            {
                SingleWriter = false,
                SingleReader = false,
                FullMode = BoundedChannelFullMode.Wait
            });

        const int ioConcurrency = 2;
        var cpuConcurrency = Math.Max(1, Math.Min(4, Environment.ProcessorCount - 1));
        using var cpuSlots = new SemaphoreSlim(cpuConcurrency);
        var upsertBatch = new ConcurrentQueue<ImageHashUpdateItem>();
        var failedBatch = new ConcurrentQueue<ImageHashUpdateItem>();
        var processed = 0;
        var failed = 0;
        var failedLogCount = 0;
        var totalNeed = needsHashing.Count;

        UpdateBackgroundStatus($"正在计算图片指纹... 0/{totalNeed}", ct);

        var consumeTasks = Enumerable.Range(0, cpuConcurrency).Select(_ =>
            RunConsumerAsync(
                channel.Reader, cpuSlots, upsertBatch, totalNeed,
                () => Interlocked.CompareExchange(ref processed, 0, 0),
                count => Interlocked.Add(ref processed, count), ct)).ToList();

        try
        {
            await Parallel.ForEachAsync(
                needsHashing,
                new ParallelOptions { MaxDegreeOfParallelism = ioConcurrency, CancellationToken = ct },
                (path, token) => new ValueTask(ProduceHashInputAsync(
                    path, metaByPath, fileHashCache, channel.Writer, failedBatch,
                    () => Interlocked.Increment(ref failed),
                    () => Interlocked.Increment(ref failedLogCount), token))).ConfigureAwait(false);
        }
        finally
        {
            channel.Writer.TryComplete();
            await Task.WhenAll(consumeTasks).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        await AutoTagRuntimeState.WaitForIdleAsync(ct).ConfigureAwait(false);

        foreach (var batch in DrainQueue(upsertBatch).Chunk(100))
        {
            await AutoTagRuntimeState.WaitForIdleAsync(ct).ConfigureAwait(false);
            var result = await _metaRepo.UpdateHashBatchAsync(batch.ToList()).ConfigureAwait(false);
            Interlocked.Add(ref processed, result.UpdatedCount);
            if (result.StaleCount > 0)
                AppLogger.Info($"HashPrecompute final dropped {result.StaleCount} stale items.");
        }

        foreach (var batch in DrainQueue(failedBatch).Chunk(100))
        {
            await AutoTagRuntimeState.WaitForIdleAsync(ct).ConfigureAwait(false);
            await _metaRepo.UpdateHashBatchAsync(batch.ToList()).ConfigureAwait(false);
        }

        UpdateBackgroundStatus(string.Empty, ct);
        AppLogger.Memory($"HashPrecompute.End processed={processed} failed={failed}");
    }

    private async Task<ConcurrentDictionary<string, string>> LoadFileHashCacheAsync(List<string> needsHashing, CancellationToken ct)
    {
        var fileHashCache = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var dbHashes = await _metaRepo.GetFileHashesByPathsAsync(needsHashing).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            foreach (var kv in dbHashes)
                fileHashCache[kv.Key] = kv.Value;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { AppLogger.Warn($"预加载 FileHash 失败: {ex.Message}"); }

        return fileHashCache;
    }

    private async Task<Dictionary<string, ImageMeta>> EnsureMetadataIndexAsync(
        List<string> needsHashing,
        long? folderId,
        CancellationToken ct)
    {
        var existingMetas = await _metaRepo.GetHashMetadataByPathsAsync(needsHashing).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var metaByPath = existingMetas.ToDictionary(m => m.FilePath, StringComparer.OrdinalIgnoreCase);

        var unindexed = new List<ImageMeta>();
        foreach (var path in needsHashing)
        {
            ct.ThrowIfCancellationRequested();
            if (!metaByPath.ContainsKey(path) && File.Exists(path))
            {
                try
                {
                    var fi = new FileInfo(path);
                    unindexed.Add(new ImageMeta
                    {
                        FilePath = path,
                        FolderId = folderId,
                        FileSize = fi.Length,
                        LastWriteTicks = fi.LastWriteTimeUtc.Ticks,
                        HashStatus = 0
                    });
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { AppLogger.Warn($"Hash precompute file info failed: {path} | {ex.Message}"); }
            }
        }

        if (unindexed.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            await _metaRepo.RegisterNewFilesBatchAsync(unindexed).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var registered = await _metaRepo.GetHashMetadataByPathsAsync(unindexed.Select(u => u.FilePath).ToList()).ConfigureAwait(false);
            foreach (var m in registered)
                metaByPath[m.FilePath] = m;
        }

        return metaByPath;
    }

    private async Task RunConsumerAsync(
        ChannelReader<HashWorkItem> reader,
        SemaphoreSlim cpuSlots,
        ConcurrentQueue<ImageHashUpdateItem> upsertBatch,
        int totalNeed,
        Func<int> getProcessed,
        Action<int> addProcessed,
        CancellationToken ct)
    {
        try
        {
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (reader.TryRead(out var item))
                {
                    await AutoTagRuntimeState.WaitForIdleAsync(ct).ConfigureAwait(false);
                    await cpuSlots.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var phash = _hashService?.ComputePerceptualHash(item.Data);
                        ct.ThrowIfCancellationRequested();
                        var hashSucceeded = !string.IsNullOrEmpty(phash);
                        int? width = null;
                        int? height = null;
                        try
                        {
                            var (dimW, dimH) = _thumbCache.GetDimensions(item.Path);
                            width = dimW;
                            height = dimH;
                        }
                        catch (Exception ex) { AppLogger.Warn($"Read dimensions during hash precompute failed: {item.Path} | {ex.Message}"); }

                        if (hashSucceeded)
                            _phashCache[item.Path] = phash!;

                        upsertBatch.Enqueue(new ImageHashUpdateItem(
                            item.Id, item.Path, item.LastWriteTicks, item.FileSize,
                            item.FileHash, phash, width, height,
                            hashSucceeded ? 1 : -1, item.SourceRevision));

                        if (upsertBatch.Count >= 100)
                        {
                            var batch = DrainQueue(upsertBatch);
                            if (batch.Count > 0)
                            {
                                await AutoTagRuntimeState.WaitForIdleAsync(ct).ConfigureAwait(false);
                                var result = await _metaRepo.UpdateHashBatchAsync(batch).ConfigureAwait(false);
                                addProcessed(result.UpdatedCount);
                                if (result.StaleCount > 0)
                                    AppLogger.Info($"HashPrecompute dropped {result.StaleCount} stale items.");
                            }

                            UpdateBackgroundStatus($"正在计算图片指纹... {getProcessed()}/{totalNeed}", ct);
                            if (MemoryPressureMonitor.Current >= MemoryPressureMonitor.PressureLevel.High)
                            {
                                MemoryPressureMonitor.CompactLoh();
                                AppLogger.Memory("HashPrecompute.PostGC");
                            }
                        }
                    }
                    finally { cpuSlots.Release(); }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLogger.Error($"Hash consumer 异常: {ex.Message}"); }
    }

    private async Task ProduceHashInputAsync(
        string path,
        Dictionary<string, ImageMeta> metaByPath,
        ConcurrentDictionary<string, string> fileHashCache,
        ChannelWriter<HashWorkItem> writer,
        ConcurrentQueue<ImageHashUpdateItem> failedBatch,
        Func<int> incrementFailed,
        Func<int> incrementFailedLogCount,
        CancellationToken token)
    {
        try
        {
            await AutoTagRuntimeState.WaitForIdleAsync(token).ConfigureAwait(false);
            if (!metaByPath.TryGetValue(path, out var metaRecord))
                return;

            var fi = new FileInfo(path);
            string fileHash;
            if (fileHashCache.TryGetValue(path, out var cachedHash))
            {
                fileHash = cachedHash;
            }
            else
            {
                token.ThrowIfCancellationRequested();
                using var fs = File.OpenRead(path);
                fileHash = Convert.ToHexString(MD5.HashData(fs)).ToLowerInvariant();
                token.ThrowIfCancellationRequested();
            }

            var hashInput = _thumbCache.DecodeForHashInput(path, 256);
            if (hashInput == null)
            {
                failedBatch.Enqueue(new ImageHashUpdateItem(
                    metaRecord.Id, path, fi.LastWriteTimeUtc.Ticks, fi.Length,
                    fileHash, null, null, null, -1, metaRecord.SourceRevision));
                incrementFailed();
                if (incrementFailedLogCount() <= 5)
                    AppLogger.Warn($"HashPrecompute decode skipped: {path}");
                return;
            }

            await writer.WriteAsync(
                new HashWorkItem(metaRecord.Id, path, hashInput, fi.Length, fi.LastWriteTimeUtc.Ticks, fileHash, metaRecord.SourceRevision),
                token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            try
            {
                if (metaByPath.TryGetValue(path, out var failedMeta))
                {
                    var fi = new FileInfo(path);
                    failedBatch.Enqueue(new ImageHashUpdateItem(
                        failedMeta.Id, path,
                        fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0,
                        fi.Exists ? fi.Length : 0,
                        null, null, null, null, -1, failedMeta.SourceRevision));
                    incrementFailed();
                }
            }
            catch (Exception failureEx) { AppLogger.Warn($"Record failed hash metadata failed: {path} | {failureEx.Message}"); }

            if (incrementFailedLogCount() <= 5)
                AppLogger.Warn($"Hash producer 文件失败: {path} | {ex.Message}");
        }
    }

    private async Task<HashSet<string>> GetHashedPathsWithRetryAsync(string[] files, CancellationToken ct)
    {
        const int maxRetries = 3;
        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var result = await _metaRepo.GetHashedPathsAsync(files.ToList()).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                _runBackgroundSafe("phash-cache-warmup", ct, async token =>
                {
                    token.ThrowIfCancellationRequested();
                    var hashDict = await _metaRepo.GetPerceptualHashesByPathsAsync(files.ToList()).ConfigureAwait(false);
                    foreach (var kv in hashDict)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!string.IsNullOrEmpty(kv.Value))
                            _phashCache[kv.Key] = kv.Value;
                    }
                });
                return result;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLogger.Warn($"GetHashedPathsAsync 失败 ({attempt}/{maxRetries}): {ex.Message}");
                if (attempt < maxRetries)
                    await Task.Delay(TimeSpan.FromMilliseconds(200 * Math.Pow(2, attempt - 1)), ct).ConfigureAwait(false);
            }
        }

        AppLogger.Error("GetHashedPathsAsync 全部重试失败，跳过本轮哈希预计算");
        return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private void UpdateBackgroundStatus(string statusText, CancellationToken ct) =>
        _ = _dispatcher.InvokeAsync(() =>
        {
            if (!ct.IsCancellationRequested)
                _setBackgroundStatusText(statusText);
        });

    private static List<ImageHashUpdateItem> DrainQueue(ConcurrentQueue<ImageHashUpdateItem> queue)
    {
        var list = new List<ImageHashUpdateItem>();
        while (queue.TryDequeue(out var item))
            list.Add(item);
        return list;
    }

    private readonly record struct HashWorkItem(
        long Id,
        string Path,
        byte[] Data,
        long FileSize,
        long LastWriteTicks,
        string FileHash,
        long SourceRevision);
}
