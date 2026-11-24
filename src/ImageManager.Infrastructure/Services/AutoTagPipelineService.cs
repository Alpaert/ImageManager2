using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Imaging;


namespace ImageManager.Infrastructure.Services;

public readonly record struct AutoTagPipelineProgress(
    string Phase, int Processed, int Total, string StatusText);

public readonly record struct FolderTagActionResult(
    string Action,   // "Start" / "Resume" / "NewFiles" / "Blocked" / "Busy" / "Retry"
    string Message,  // User-facing message
    bool CanProceed);

public class AutoTagPipelineService : IDisposable
{
    private const string EmbeddingModelKey = "pixai";
    private const string EmbeddingModelVersion = "v0.9";
    private readonly IImageMetaRepository _metaRepo;
    private readonly IEnsembleTagService _tagService;
    private readonly IAutoTagStateRepository _stateRepo;
    private readonly IImageEmbeddingRepository _embeddingRepo;
    private readonly SscdEmbeddingService? _sscd;
    private readonly SscdIndexWriter? _sscdWriter;
    private readonly ICharacterTagSuppressionRepository _suppressionRepo;
    private readonly IKaloscopeArtistService? _kaloscopeService;
    private readonly IArtistEmbeddingStore? _artistStore;
    private readonly IChineseTagLibrary? _chineseLib;
    private readonly IArtistTagSuppressionRepository? _artistSuppressionRepo;
    private KaloscopeAutoTagOptions _kaloscopeOptions = new();
    private double _confidenceThreshold = 0.35;
    private int _maxTagsPerImage = 20;
    public event Action<AutoTagPipelineProgress>? ProgressChanged;

    // ==================== 鍐呭瓨璇婃柇璁℃暟鍣?====================
    private static int _pipelineRunCount;

    public AutoTagPipelineService(
        IImageMetaRepository metaRepo,
        IEnsembleTagService tagService,
        IAutoTagStateRepository stateRepo,
        IImageEmbeddingRepository embeddingRepo,
        ICharacterTagSuppressionRepository suppressionRepo,
        SscdEmbeddingService? sscd = null, SscdIndexWriter? sscdWriter = null,
        IKaloscopeArtistService? kaloscopeService = null,
        IArtistEmbeddingStore? artistStore = null,
        IChineseTagLibrary? chineseLib = null,
        IArtistTagSuppressionRepository? artistSuppressionRepo = null)
    {
        _metaRepo = metaRepo;
        _tagService = tagService;
        _stateRepo = stateRepo;
        _embeddingRepo = embeddingRepo;
        _suppressionRepo = suppressionRepo;
        _sscd = sscd;
        _sscdWriter = sscdWriter;
        _kaloscopeService = kaloscopeService;
        _artistStore = artistStore;
        _chineseLib = chineseLib;
        _artistSuppressionRepo = artistSuppressionRepo;
    }

    public void Configure(double confidenceThreshold, int maxTagsPerImage)
    {
        _confidenceThreshold = confidenceThreshold;
        _maxTagsPerImage = maxTagsPerImage;
    }

    public void ConfigureKaloscope(KaloscopeAutoTagOptions options)
    {
        _kaloscopeOptions = options ?? new KaloscopeAutoTagOptions();
        _kaloscopeService?.ConfigureGpuMemLimitMb(_kaloscopeOptions.GpuMemLimitMb);
    }

    // ==================== Situation Assessment ====================

    public async Task<FolderTagActionResult> DetermineActionAsync(long folderId, long folderFileCount)
    {
        var state = await _stateRepo.GetStateAsync(folderId);

        if (state == null)
            return new FolderTagActionResult("Start", "\u5f00\u59cb\u5bf9\u6587\u4ef6\u5939\u8fdb\u884c\u81ea\u52a8\u6253\u6807\uff1f", true);

        return state.Status switch
        {
            "Processing" => new FolderTagActionResult("Recover",
                $"\u68c0\u6d4b\u5230\u4e0a\u6b21\u6253\u6807\u4e2d\u65ad\uff08\u5df2\u5b8c\u6210 {state.Processed}/{state.TotalFiles}\uff09\u3002\n\u662f\u5426\u6e05\u7406\u5e76\u91cd\u65b0\u6253\u6807\uff1f", true),

            "Done" when state.LastFileCount == folderFileCount => new FolderTagActionResult("ReTag",
                "\u6b64\u6587\u4ef6\u5939\u5df2\u5b8c\u6210\u6253\u6807\u3002\n\u662f\u5426\u5220\u9664\u6240\u6709\u81ea\u52a8\u6807\u7b7e\u5e76\u91cd\u65b0\u6253\u6807\uff1f\n\uff08\u624b\u52a8\u6807\u7b7e\u4e0d\u53d7\u5f71\u54cd\uff09", true),

            "Done" when state.LastFileCount < folderFileCount => new FolderTagActionResult("NewFiles",
                $"\u6b64\u6587\u4ef6\u5939\u5df2\u6253\u6807\uff0c\u4f46\u68c0\u6d4b\u5230 {folderFileCount - state.LastFileCount} \u5f20\u65b0\u56fe\u7247\u3002\u662f\u5426\u4ec5\u5bf9\u65b0\u56fe\u7247\u6253\u6807\uff1f", true),

            "Done" => new FolderTagActionResult("Blocked",
                "\u6b64\u6587\u4ef6\u5939\u5df2\u5b8c\u6210\u6253\u6807\uff0c\u65e0\u9700\u91cd\u590d\u3002", false),

            "AwaitingReview" => new FolderTagActionResult("Resume",
                "\u6b64\u6587\u4ef6\u5939\u63a8\u7406\u5df2\u5b8c\u6210\uff0c\u662f\u5426\u76f4\u63a5\u786e\u8ba4\u6807\u7b7e\uff1f\uff08\u4e0d\u4f1a\u91cd\u65b0\u63a8\u7406\uff09\n\u9009\u62e9\"\u5426\"\u53ef\u91cd\u65b0\u6253\u6807", true),

            "Failed" => new FolderTagActionResult("Retry",
                $"\u4e0a\u6b21\u6253\u6807\u5931\u8d25\u3002\u9519\u8bef\uff1a{state.ErrorMsg ?? "\u672a\u77e5"}\n\u662f\u5426\u91cd\u65b0\u6253\u6807\uff1f", true),

            _ => new FolderTagActionResult("Start", "\u5f00\u59cb\u5bf9\u6587\u4ef6\u5939\u8fdb\u884c\u81ea\u52a8\u6253\u6807\uff1f", true)
        };
    }

    // ==================== Inference ====================

    /// <returns>List of file paths that were actually processed (for post-pipeline refresh).</returns>
    public async Task<List<string>> RunInferenceAsync(long folderId, List<(long Id, string FilePath)> metas, string action,
        CancellationToken ct = default, IEnsembleTagService? tagService = null)
    {
        using var autoTagRun = AutoTagRuntimeState.Enter();
        var activeTagService = tagService ?? _tagService;
        var sscdEnabled = _sscd?.IsAvailable == true && _sscdWriter != null;
        var validSscdIds = new HashSet<long>();
        if (sscdEnabled)
        {
            try { validSscdIds = await _sscdWriter!.GetValidIdsAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                sscdEnabled = false;
                AppLogger.Warn($"Unable to read SSCD coverage during tagging: {ex.Message}");
            }
        }

        var kaloscopeEnabled = _kaloscopeOptions.Enabled && _kaloscopeService?.IsAvailable == true;
        var validKaloscopeIds = new HashSet<long>();
        if (kaloscopeEnabled && metas.Count > 0)
        {
            try
            {
                validKaloscopeIds = await _embeddingRepo.GetValidKaloscopeImageIdsAsync(
                    metas.Select(m => m.Id).ToArray(), KaloscopeArtistConstants.ModelVersion, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                kaloscopeEnabled = false;
                AppLogger.Warn($"Unable to read Kaloscope coverage during tagging: {ex.Message}");
            }
        }

        bool hasState = folderId > 0;
        int runId = Interlocked.Increment(ref _pipelineRunCount);
        int total = metas.Count;
        var runWatch = Stopwatch.StartNew();

        // Memory diagnostics: pipeline start.
        double commitStart = MemoryPressureMonitor.CommitChargeMB;
        double fragStart = MemoryPressureMonitor.FragmentationScore;
        AppLogger.Memory($"Pipeline#{runId}.Start total={total} action={action} " +
            $"commit={commitStart:F0}MB frag={fragStart:F1}");

        if (hasState)
        {
            var state = new AutoTagState
            {
                FolderId = folderId, Status = "Processing",
                TotalFiles = metas.Count, Processed = 0,
                LastFileCount = metas.Count, StartedAt = DateTime.UtcNow
            };
            await _stateRepo.UpsertStateAsync(state);
        }

        var sourceMetadata = (await _metaRepo.GetHashMetadataByPathsAsync(
            metas.Select(item => item.FilePath).ToArray())).ToDictionary(item => item.Id);

        var channel = Channel.CreateBounded<(long ImageId, string FilePath, List<TagPrediction> Predictions, float[]? Embedding, SystemRating Rating, SscdIndexWrite? Sscd, KaloscopePendingWrite? Kaloscope, long SourceRevision)>(
            new BoundedChannelOptions(16) { SingleWriter = true, SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait });

        int processed = 0;
        int kaloscopeWorked = 0;
        var errors = new ConcurrentQueue<string>();
        long totalInferenceTicks = 0;
        long totalFlushTicks = 0;
        long totalSuppressionTicks = 0;
        long totalAutoTagsTicks = 0;
        long totalRatingTicks = 0;
        long totalStatusTicks = 0;
        long totalEmbeddingTicks = 0;

        var producerTask = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < metas.Count; i++)
                {
                    if (ct.IsCancellationRequested) break;

                    // Check memory pressure every 10 images.
                    if (i > 0 && i % 10 == 0)
                    {
                        var level = MemoryPressureMonitor.Current;

                        if (level == MemoryPressureMonitor.PressureLevel.Critical)
                        {
                            AppLogger.Memory($"Pipeline#{runId} Critical pressure at {i}/{total}, emergency cleanup");
                            MemoryPressureMonitor.EmergencyCleanup();
                            await Task.Delay(200, ct);
                        }
                        else if (level == MemoryPressureMonitor.PressureLevel.High)
                        {
                            AppLogger.Memory($"Pipeline#{runId} High pressure at {i}/{total}, triggering LOH compact");
                            MemoryPressureMonitor.CompactLoh();
                        }

                        // Log memory and throughput every 50 images
                        if (i % 50 == 0)
                        {
                            var secondsPer10 = i > 0 ? runWatch.Elapsed.TotalSeconds / i * 10.0 : 0;
                            AppLogger.Memory($"Pipeline#{runId} progress {i}/{total} " +
                                $"level={level} commit={MemoryPressureMonitor.CommitChargeMB:F0}MB " +
                                $"frag={MemoryPressureMonitor.FragmentationScore:F1} " +
                                $"secPer10={secondsPer10:F1}");
                        }
                    }

                    var meta = metas[i];
                    if (!sourceMetadata.TryGetValue(meta.Id, out var capturedSource)) continue;
                    try
                    {
                        List<TagPrediction> predictions;
                        float[]? embedding = null;
                        var rating = SystemRating.Unknown;
                        SscdIndexWrite? sscdWrite = null;
                        KaloscopePendingWrite? kaloscopeWrite = null;
                        var inferSw = Stopwatch.StartNew();
                        if (activeTagService is IEnsembleTagService ensemble)
                        {
                            var (result, pendingSscd) = await PredictWithOptionalSscdAsync(
                                ensemble, meta.Id, meta.FilePath, sscdEnabled && !validSscdIds.Contains(meta.Id), ct);
                            sscdWrite = pendingSscd;
                            predictions = result.MergedTags;
                            embedding = result.Embedding;
                            rating = result.Rating;
                        }
                        else
                        {
                            predictions = await activeTagService.PredictAsync(meta.FilePath, ct);
                        }

                        if (kaloscopeEnabled && !validKaloscopeIds.Contains(meta.Id))
                        {
                            kaloscopeWrite = await TryInferKaloscopeAsync(
                                meta.Id,
                                meta.FilePath,
                                capturedSource.FileSize,
                                capturedSource.LastWriteTicks,
                                capturedSource.FileHash,
                                capturedSource.SourceRevision,
                                ct);
                            if (kaloscopeWrite is not null)
                                Interlocked.Exchange(ref kaloscopeWorked, 1);
                        }
                        inferSw.Stop();
                        Interlocked.Add(ref totalInferenceTicks, inferSw.ElapsedTicks);

                        var filtered = predictions
                            .Where(p => p.Confidence >= _confidenceThreshold)
                            .Take(_maxTagsPerImage)
                            .ToList();
                        await channel.Writer.WriteAsync((meta.Id, meta.FilePath, filtered, embedding, rating, sscdWrite, kaloscopeWrite, capturedSource.SourceRevision), ct);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (OutOfMemoryException ex)
                    {
                        AppLogger.Error($"Pipeline#{runId} OOM at {i}/{total}: {ex.Message}");
                        MemoryPressureMonitor.EmergencyCleanup();
                        errors.Enqueue($"{Path.GetFileName(meta.FilePath)}: \u5185\u5b58\u4e0d\u8db3");
                        continue;
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue($"{Path.GetFileName(meta.FilePath)}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex) { AppLogger.Error($"Producer failed: {ex.Message}"); }
            finally { channel.Writer.Complete(); }
        });

        // Consumer: batch persist tags + ratings + embeddings + status
        var processedPaths = new List<string>();
        var consumerTask = Task.Run(async () =>
        {
            var completed = 0;
            const int BatchChunkSize = 32;
            var chunkBuffer = new List<(long ImageId, string FilePath, List<TagPrediction> Predictions, float[]? Embedding, SystemRating Rating, SscdIndexWrite? Sscd, KaloscopePendingWrite? Kaloscope, long SourceRevision)>(BatchChunkSize);

            async Task FlushChunkAsync(List<(long ImageId, string FilePath, List<TagPrediction> Predictions, float[]? Embedding, SystemRating Rating, SscdIndexWrite? Sscd, KaloscopePendingWrite? Kaloscope, long SourceRevision)> buffer, CancellationToken flushCt)
            {
                if (buffer.Count == 0) return;
                var flushSw = Stopwatch.StartNew();

                // 1. 批量查询抑制标签
                var imageIdsWithTags = buffer
                    .Where(x => x.Predictions.Count > 0)
                    .Select(x => x.ImageId)
                    .Distinct()
                    .ToList();

                Dictionary<long, HashSet<string>> suppressedMap;
                var swStep = Stopwatch.StartNew();
                if (imageIdsWithTags.Count > 0)
                {
                    suppressedMap = await _suppressionRepo.GetSuppressedTagsAsync(imageIdsWithTags);
                }
                else
                {
                    suppressedMap = new Dictionary<long, HashSet<string>>();
                }
                swStep.Stop();
                totalSuppressionTicks += swStep.ElapsedTicks;

                // 2. 组装并批量写入自动标签
                var publications = new List<AutoTagPublication>(buffer.Count);
                foreach (var item in buffer)
                {
                    suppressedMap.TryGetValue(item.ImageId, out var suppressed);
                    suppressed ??= [];
                    var tagNames = item.Predictions
                        .Where(p => !IsSuppressedCharacterPrediction(p, suppressed))
                        .Select(p => p.ChineseName ?? p.TagName).ToArray();
                    int? rating = item.Rating is >= SystemRating.General and <= SystemRating.Explicit
                        ? (int)item.Rating : null;
                    publications.Add(new(item.ImageId, item.SourceRevision, tagNames, rating, 1));
                }
                swStep.Restart();
                var published = await _metaRepo.PublishAutoTagResultsAsync(publications, flushCt);
                if (published != publications.Count)
                    AppLogger.Info($"AutoTag dropped {publications.Count - published} stale source results.");
                swStep.Stop();
                totalAutoTagsTicks += swStep.ElapsedTicks;

                // Embedding writers independently check the same captured source revision.
                var embeddingBatch = new List<ImageEmbeddingWrite>();
                foreach (var item in buffer)
                {
                    if (item.Embedding is { Length: > 0 })
                    {
                        embeddingBatch.Add(new(item.ImageId, null, item.Embedding, item.SourceRevision));
                    }
                }

                if (embeddingBatch.Count > 0)
                {
                    swStep.Restart();
                    await FlushEmbeddingBufferAsync(embeddingBatch);
                    swStep.Stop();
                    totalEmbeddingTicks += swStep.ElapsedTicks;
                }
                if (_sscdWriter is not null)
                {
                    var sscdBatch = buffer.Where(item => item.Sscd is not null).Select(item => item.Sscd!).ToArray();
                    if (sscdBatch.Length > 0)
                    {
                        try { await _sscdWriter.WriteAsync(sscdBatch, flushCt); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            AppLogger.Warn($"SSCD vectors can be backfilled later: {ex.Message}");
                        }
                    }
                }

                var kaloscopeBatch = buffer.Where(item => item.Kaloscope is not null).Select(item => item.Kaloscope!).ToList();
                if (kaloscopeBatch.Count > 0)
                {
                    await PersistKaloscopeWritesAsync(kaloscopeBatch, flushCt);
                }


                buffer.Clear();
                flushSw.Stop();
                totalFlushTicks += flushSw.ElapsedTicks;
            }

            try
            {
                await foreach (var item in channel.Reader.ReadAllAsync(ct))
                {
                    try
                    {
                        chunkBuffer.Add(item);
                        processedPaths.Add(item.FilePath);
                        completed++;
                        Interlocked.Increment(ref processed);

                        if (chunkBuffer.Count >= BatchChunkSize)
                        {
                            await FlushChunkAsync(chunkBuffer, ct);
                        }

                        if (completed % 10 == 0 || completed == metas.Count)
                        {
                            if (hasState)
                            {
                                await _stateRepo.UpsertStateAsync(new AutoTagState
                                {
                                    FolderId = folderId, Status = "Processing",
                                    TotalFiles = metas.Count, Processed = processed,
                                    LastFileCount = metas.Count
                                });
                            }
                            ProgressChanged?.Invoke(new AutoTagPipelineProgress(
                                "Inference", processed, metas.Count,
                                $"正在推理图片标签... {processed}/{metas.Count}"));
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Error($"Consumer save failed: {ex.Message}");
                        errors.Enqueue($"consumer: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                ProgressChanged?.Invoke(new AutoTagPipelineProgress(
                    "Stopped", processed, metas.Count,
                    $"推理已停止 ({processed}/{metas.Count})"));
            }

            // Flush remaining buffer
            try
            {
                if (chunkBuffer.Count > 0)
                {
                    await FlushChunkAsync(chunkBuffer, CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error($"Consumer final flush failed: {ex.Message}");
                errors.Enqueue($"consumer: {ex.Message}");
            }

            if (!errors.IsEmpty)
            {
                var msg = string.Join("\n", errors.Take(5));
                if (errors.Count > 5) msg += $"\n... \u53ca\u5176\u4ed6 {errors.Count - 5} \u4e2a\u9519\u8bef";
                AppLogger.Error($"Pipeline#{runId} errors={errors.Count}: {msg.Replace('\n', '|')}");
                ProgressChanged?.Invoke(new AutoTagPipelineProgress(
                    "Error", errors.Count, metas.Count, msg));
            }
        });

        try
        {
            await Task.WhenAll(producerTask, consumerTask);
        }
        finally
        {
            if (Volatile.Read(ref kaloscopeWorked) != 0 && _kaloscopeOptions.AutoReleaseSessionOnIdle)
                _kaloscopeService?.ReleaseSession();
        }

        var timingSummary = $"纯模型推理累加: {TimeSpan.FromTicks(totalInferenceTicks).TotalSeconds:F2}s | DB批量写入累加: {TimeSpan.FromTicks(totalFlushTicks).TotalSeconds:F2}s (抑制: {TimeSpan.FromTicks(totalSuppressionTicks).TotalMilliseconds:F0}ms, 标签: {TimeSpan.FromTicks(totalAutoTagsTicks).TotalMilliseconds:F0}ms, 评级: {TimeSpan.FromTicks(totalRatingTicks).TotalMilliseconds:F0}ms, 向量: {TimeSpan.FromTicks(totalEmbeddingTicks).TotalMilliseconds:F0}ms, 状态: {TimeSpan.FromTicks(totalStatusTicks).TotalMilliseconds:F0}ms)";
        Console.WriteLine($"  [耗时拆解] {timingSummary}");
        AppLogger.Info($"Pipeline#{runId} {timingSummary}");

        int finished = Volatile.Read(ref processed);
        // Memory diagnostics: pipeline end.
        double commitEnd = MemoryPressureMonitor.CommitChargeMB;
        double fragEnd = MemoryPressureMonitor.FragmentationScore;
        double memDelta = commitEnd - commitStart;
        var secondsPer10End = finished > 0 ? runWatch.Elapsed.TotalSeconds / finished * 10.0 : 0;
        AppLogger.Memory($"Pipeline#{runId}.End processed={finished}/{total} errors={errors.Count} " +
            $"commit={commitStart:F0}->{commitEnd:F0}MB (delta={memDelta:+0;-0}MB) " +
            $"frag={fragStart:F1}->{fragEnd:F1} secPer10={secondsPer10End:F1}");

        if (hasState)
        {
            var status = finished >= metas.Count ? "AwaitingReview" : "Processing";
            await _stateRepo.UpsertStateAsync(new AutoTagState
            {
                FolderId = folderId, Status = status,
                TotalFiles = metas.Count, Processed = finished,
                LastFileCount = metas.Count,
                CompletedAt = finished >= metas.Count ? DateTime.UtcNow : null
            });
        }

        return processedPaths;
    }

    internal async Task<EnsembleResult> PredictSingleWithSscdAsync(
        IEnsembleTagService ensemble, long id, string path, CancellationToken ct)
    {
        EnsembleResult result;
        if (_sscd?.IsAvailable == true && _sscdWriter is not null && id > 0)
        {
            using var tagRun = AutoTagRuntimeState.Enter();
            var includeSscd = true;
            try
            {
                var cached = await _embeddingRepo.GetValidSearchEmbeddingsByPathsAsync(
                    SscdEmbeddingService.ModelKey, SscdEmbeddingService.ModelVersion, [path], ct);
                includeSscd = !cached.Any(row => RegionSearchService.IsUsableVector(row.Embedding, SscdEmbeddingService.Dimension)
                    && RegionSearchService.MatchesFileState(path, row.SourceFileSize, row.SourceLastWriteTicks));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                includeSscd = false;
                AppLogger.Warn($"Unable to read SSCD coverage during tagging: {ex.Message}");
            }

            var (ensResult, pending) = await PredictWithOptionalSscdAsync(ensemble, id, path, includeSscd, ct);
            result = ensResult;
            if (pending is not null)
            {
                try { await _sscdWriter.WriteAsync([pending], ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppLogger.Warn($"SSCD vector can be backfilled later: {ex.Message}");
                }
            }
        }
        else
        {
            result = await ensemble.PredictWithSourcesAsync(path, ct);
        }

        if (id > 0 && _kaloscopeOptions.Enabled && _kaloscopeService?.IsAvailable == true)
        {
            try
            {
                var validIds = await _embeddingRepo.GetValidKaloscopeImageIdsAsync(
                    [id], KaloscopeArtistConstants.ModelVersion, ct);
                if (!validIds.Contains(id))
                {
                    var meta = await _metaRepo.GetByPathAsync(path, ct);
                    if (meta is { Id: > 0 })
                    {
                        var kaloscopeWrite = await TryInferKaloscopeAsync(
                            meta.Id, path, meta.FileSize, meta.LastWriteTicks, meta.FileHash, meta.SourceRevision, ct);
                        if (kaloscopeWrite is not null)
                            await PersistKaloscopeWritesAsync([kaloscopeWrite], ct);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppLogger.Warn($"Kaloscope artist inference skipped for {Path.GetFileName(path)}: {ex.Message}");
            }
        }

        return result;
    }

    private sealed record KaloscopePendingWrite(
        long ImageMetaId,
        string? FileHash,
        long SourceFileSize,
        long SourceLastWriteTicks,
        long SourceRevision,
        KaloscopeInferenceResult Inference);

    private async Task<KaloscopePendingWrite?> TryInferKaloscopeAsync(
        long imageId,
        string filePath,
        long expectedSize,
        long expectedTicks,
        string? fileHash,
        long sourceRevision,
        CancellationToken ct)
    {
        if (_kaloscopeService is not { IsAvailable: true } kaloscope)
            return null;
        if (MemoryPressureMonitor.Current >= MemoryPressureMonitor.PressureLevel.Critical)
            return null;

        try
        {
            if (!RegionSearchService.MatchesFileState(filePath, expectedSize, expectedTicks))
                return null;

            var inference = await kaloscope.InferAsync(filePath, ct);
            if (inference is null || !RegionSearchService.MatchesFileState(filePath, expectedSize, expectedTicks))
                return null;

            return new KaloscopePendingWrite(
                imageId, fileHash, expectedSize, expectedTicks, sourceRevision, inference);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (OutOfMemoryException ex)
        {
            AppLogger.Warn($"Kaloscope skipped under memory pressure (can backfill later): {ex.Message}");
            MemoryPressureMonitor.CompactLoh();
            return null;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Kaloscope skipped for {Path.GetFileName(filePath)}: {ex.Message}");
            return null;
        }
    }

    private async Task PersistKaloscopeWritesAsync(IReadOnlyList<KaloscopePendingWrite> writes, CancellationToken ct)
    {
        if (writes.Count == 0)
            return;

        try
        {
            var searchBatch = writes.Select(k => new SearchEmbeddingWrite(
                k.ImageMetaId,
                k.SourceFileSize,
                k.SourceLastWriteTicks,
                k.Inference.StyleEmbedding256,
                k.SourceRevision)).ToArray();
            await _embeddingRepo.UpsertSearchBatchAsync(
                searchBatch, KaloscopeArtistConstants.ModelKey, KaloscopeArtistConstants.ModelVersion);

            var predBatch = writes.Select(k => new ArtistPredictionWrite(
                k.ImageMetaId,
                k.Inference.Top1ClassId,
                k.Inference.Top1Prob,
                k.FileHash,
                k.SourceFileSize,
                k.SourceLastWriteTicks,
                k.SourceRevision)).ToArray();
            await _embeddingRepo.UpsertArtistPredictionBatchAsync(
                predBatch, KaloscopeArtistConstants.ModelVersion, ct);

            var suppressedMap = _artistSuppressionRepo != null
                ? await _artistSuppressionRepo.GetSuppressedTagsAsync(writes.Select(w => w.ImageMetaId)).ConfigureAwait(false)
                : null;

            var tagBatch = writes.Select(k =>
            {
                var (tagName, tagSource) = KaloscopeArtistResolver.Resolve(
                    k.Inference.StyleEmbedding256,
                    k.Inference.Top1ClassId,
                    k.Inference.Top1Prob,
                    _artistStore,
                    _kaloscopeService,
                    _chineseLib,
                    _kaloscopeOptions.ArtistSimilarityThreshold,
                    _kaloscopeOptions.ArtistMarginThreshold,
                    _kaloscopeOptions.EnableBuiltInFallback,
                    _kaloscopeOptions.BuiltInProbThreshold);
                if (!string.IsNullOrWhiteSpace(tagName) &&
                    suppressedMap != null &&
                    suppressedMap.TryGetValue(k.ImageMetaId, out var suppressedSet) &&
                    suppressedSet.Contains(tagName.Trim()))
                {
                    tagName = null;
                    tagSource = null;
                }
                return new KaloscopeTagReplacement(k.ImageMetaId, k.SourceRevision, tagName, tagSource);
            }).ToArray();
            await _embeddingRepo.ReplaceKaloscopeArtistTagsAsync(tagBatch, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLogger.Warn($"Kaloscope artist vectors/tags can be backfilled later: {ex.Message}");
        }
    }

    private async Task<(EnsembleResult Result, SscdIndexWrite? Write)> PredictWithOptionalSscdAsync(
        IEnsembleTagService ensemble, long id, string path, bool includeSscd, CancellationToken ct)
    {
        if (!includeSscd || _sscd?.IsAvailable != true ||
            (ensemble is not EnsembleTagService && ensemble is not SingleModelTagService))
            return (await ensemble.PredictWithSourcesAsync(path, ct), null);

        var source = await TryOpenSscdSourceAsync(id, path, ct);
        using var sourceLock = source?.Stream;
        using var bitmap = source is null ? null : InferenceImageLoader.DecodeForInference(path);
        if (bitmap is null || source is null)
            return (await ensemble.PredictWithSourcesAsync(path, ct), null);

        var result = ensemble is EnsembleTagService dual
            ? await dual.PredictWithSourcesAsync(bitmap, Path.GetFileName(path), ct)
            : await ((SingleModelTagService)ensemble).PredictWithSourcesAsync(bitmap, ct);
        if (!RegionSearchService.MatchesFileState(path, source.Size, source.Ticks))
            return (result, null);

        try
        {
            var vector = await _sscd.EncodeAsync(bitmap, ct);
            return (result, new SscdIndexWrite(id, path, source.Size, source.Ticks, vector, source.Hash, source.SourceRevision));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLogger.Warn($"SSCD vector can be backfilled later: {ex.Message}");
            return (result, null);
        }
    }

    private sealed record SscdTagSource(FileStream Stream, long Size, long Ticks, string? Hash, long SourceRevision);

    private async Task<SscdTagSource?> TryOpenSscdSourceAsync(long id, string path, CancellationToken ct)
    {
        FileStream? stream = null;
        try
        {
            var state = await _sscdWriter!.GetSourceAsync(id, ct);
            if (state is not { } row || !string.Equals(row.FilePath, path, StringComparison.OrdinalIgnoreCase))
                return null;
            stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != row.FileSize || File.GetLastWriteTimeUtc(path).Ticks != row.LastWriteTicks)
                return null;
            var source = new SscdTagSource(stream, row.FileSize, row.LastWriteTicks, row.FileHash, row.SourceRevision);
            stream = null;
            return source;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLogger.Warn($"SSCD source will be backfilled later: {ex.Message}");
            return null;
        }
        finally { stream?.Dispose(); }
    }

    private async Task FlushEmbeddingBufferAsync(List<ImageEmbeddingWrite> buffer)
    {
        if (buffer.Count == 0) return;

        try
        {
            await _embeddingRepo.UpsertBatchAsync(buffer, EmbeddingModelKey, EmbeddingModelVersion);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Embedding batch save failed count={buffer.Count}: {ex.Message}");
        }
        finally
        {
            buffer.Clear();
        }
    }

    private static bool IsSuppressedCharacterPrediction(TagPrediction prediction, HashSet<string> suppressed)
    {
        if (suppressed.Count == 0 ||
            prediction.SourceModels?.Contains("character_embedding", StringComparer.OrdinalIgnoreCase) != true)
            return false;

        var name = prediction.ChineseName ?? prediction.TagName;
        return suppressed.Contains(name);
    }

    public void Dispose() => ProgressChanged = null;
}
