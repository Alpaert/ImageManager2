using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.Infrastructure.Services;

/// <summary>
/// Standalone Kaloscope 3.0 artist vector backfilling and dual-track matching service.
/// Supports cached-only rematch (zero GPU), incremental compute+match, and full recompute+match.
/// </summary>
public sealed class ArtistMatchingService : IArtistMatchingService
{
    private const int CachedTagFlushSize = 2000;
    private const int ComputeFlushSize = 32;
    private static readonly long ProgressIntervalTicks = Stopwatch.Frequency * 150 / 1000;
    private const string MissingModelMessage =
        "未找到 Kaloscope 3.0 模型文件，请将 kaloscope3_v1_fp16.onnx 放入缓存目录的 models/kaloscope3/ 下";

    private readonly IImageEmbeddingRepository _embeddingRepo;
    private readonly IKaloscopeArtistService _kaloscopeService;
    private readonly IArtistEmbeddingStore _artistStore;
    private readonly IChineseTagLibrary _chineseLib;
    private readonly IArtistTagSuppressionRepository? _artistSuppressionRepo;

    public ArtistMatchingService(
        IImageEmbeddingRepository embeddingRepo,
        IKaloscopeArtistService kaloscopeService,
        IArtistEmbeddingStore artistStore,
        IChineseTagLibrary chineseLib,
        IArtistTagSuppressionRepository? artistSuppressionRepo = null)
    {
        _embeddingRepo = embeddingRepo ?? throw new ArgumentNullException(nameof(embeddingRepo));
        _kaloscopeService = kaloscopeService ?? throw new ArgumentNullException(nameof(kaloscopeService));
        _artistStore = artistStore ?? throw new ArgumentNullException(nameof(artistStore));
        _chineseLib = chineseLib ?? throw new ArgumentNullException(nameof(chineseLib));
        _artistSuppressionRepo = artistSuppressionRepo;
    }

    /// <inheritdoc />
    public Task<ArtistMatchResult> MatchArtistsAsync(
        ArtistMatchRequest request,
        IProgress<ArtistMatchProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return Task.Run(async () =>
        {
            int totalImages = 0;
            int processedCount = 0;
            int computedCount = 0;
            int cachedHitCount = 0;
            int missingCacheCount = 0;
            int matchedSelfTrainedCount = 0;
            int matchedBuiltInCount = 0;
            int writtenTagsCount = 0;
            int failedCount = 0;
            bool didGpuWork = false;
            long lastReportTicks = 0;

            void ReportIfDue(string stage, bool force = false)
            {
                if (progress == null)
                    return;

                var now = Stopwatch.GetTimestamp();
                if (!force && now - lastReportTicks < ProgressIntervalTicks)
                    return;

                lastReportTicks = now;
                progress.Report(new ArtistMatchProgress(
                    ProcessedCount: processedCount,
                    TotalCount: totalImages,
                    ComputedCount: computedCount,
                    CachedHitCount: cachedHitCount,
                    MatchedSelfTrainedCount: matchedSelfTrainedCount,
                    MatchedBuiltInCount: matchedBuiltInCount,
                    MissingCacheCount: missingCacheCount,
                    WrittenTagsCount: writtenTagsCount,
                    Stage: stage));
            }

            void Report(string stage) => ReportIfDue(stage, force: true);

            ArtistMatchResult MakeResult(bool completed, bool cancelled, string? errorMessage = null)
                => new(
                    TotalImages: totalImages,
                    ComputedCount: computedCount,
                    CachedHitCount: cachedHitCount,
                    MissingCacheCount: missingCacheCount,
                    MatchedSelfTrainedCount: matchedSelfTrainedCount,
                    MatchedBuiltInCount: matchedBuiltInCount,
                    WrittenTagsCount: writtenTagsCount,
                    FailedCount: failedCount,
                    Completed: completed,
                    Cancelled: cancelled,
                    ErrorMessage: errorMessage);

            try
            {
                if (cancellationToken.IsCancellationRequested)
                    return MakeResult(completed: false, cancelled: true);

                Report("正在查询待匹配图片...");

                var rawCandidates = await _embeddingRepo.GetKaloscopeCandidatesAsync(
                    request.FolderPath,
                    request.Recursive,
                    KaloscopeArtistConstants.ModelVersion,
                    cancellationToken).ConfigureAwait(false);

                var candidates = rawCandidates
                    .Where(c => !string.IsNullOrWhiteSpace(c.FilePath) && FileTypeConstants.IsImageFile(c.FilePath))
                    .ToList();

                totalImages = candidates.Count;
                if (totalImages == 0)
                {
                    Report("未找到可处理的图片");
                    return MakeResult(completed: true, cancelled: false);
                }

                var cachedCandidates = new List<KaloscopeCandidateRecord>();
                var toCompute = new List<KaloscopeCandidateRecord>();
                var pendingCachedTags = new List<KaloscopeTagReplacement>(CachedTagFlushSize);
                var pendingEmbeddings = new List<SearchEmbeddingWrite>(ComputeFlushSize);
                var pendingPredictions = new List<ArtistPredictionWrite>(ComputeFlushSize);
                var pendingTags = new List<KaloscopeTagReplacement>(ComputeFlushSize);

                async Task FlushPendingWritesAsync(CancellationToken flushCt)
                {
                    if (pendingCachedTags.Count > 0)
                    {
                        flushCt.ThrowIfCancellationRequested();
                        writtenTagsCount += await _embeddingRepo.ReplaceKaloscopeArtistTagsAsync(
                            pendingCachedTags,
                            flushCt).ConfigureAwait(false);
                        pendingCachedTags.Clear();
                    }

                    if (pendingEmbeddings.Count > 0)
                    {
                        flushCt.ThrowIfCancellationRequested();
                        await _embeddingRepo.UpsertSearchBatchAsync(
                            pendingEmbeddings,
                            KaloscopeArtistConstants.ModelKey,
                            KaloscopeArtistConstants.ModelVersion).ConfigureAwait(false);
                        pendingEmbeddings.Clear();
                    }

                    if (pendingPredictions.Count > 0)
                    {
                        flushCt.ThrowIfCancellationRequested();
                        await _embeddingRepo.UpsertArtistPredictionBatchAsync(
                            pendingPredictions,
                            KaloscopeArtistConstants.ModelVersion,
                            flushCt).ConfigureAwait(false);
                        pendingPredictions.Clear();
                    }

                    if (pendingTags.Count > 0)
                    {
                        flushCt.ThrowIfCancellationRequested();
                        writtenTagsCount += await _embeddingRepo.ReplaceKaloscopeArtistTagsAsync(
                            pendingTags,
                            flushCt).ConfigureAwait(false);
                        pendingTags.Clear();
                    }
                }

                try
                {
                    switch (request.ComputeMode)
                    {
                        case ArtistMatchComputeMode.RematchCachedOnly:
                            foreach (var candidate in candidates)
                            {
                                if (candidate.HasValidEmbedding || candidate.HasValidPrediction)
                                {
                                    cachedCandidates.Add(candidate);
                                }
                                else
                                {
                                    missingCacheCount++;
                                    processedCount++;
                                }
                            }
                            break;

                        case ArtistMatchComputeMode.ComputeMissingAndMatch:
                            foreach (var candidate in candidates)
                            {
                                if (candidate.HasValidEmbedding && candidate.HasValidPrediction)
                                    cachedCandidates.Add(candidate);
                                else
                                    toCompute.Add(candidate);
                            }
                            break;

                        case ArtistMatchComputeMode.RecomputeAllAndMatch:
                            toCompute.AddRange(candidates);
                            break;

                        default:
                            throw new ArgumentOutOfRangeException(nameof(request.ComputeMode), request.ComputeMode, null);
                    }

                    if (toCompute.Count > 0 && !_kaloscopeService.IsAvailable)
                    {
                        return MakeResult(completed: false, cancelled: false, errorMessage: MissingModelMessage);
                    }

                    Dictionary<long, HashSet<string>>? suppressedArtists = null;
                    if (_artistSuppressionRepo != null && (cachedCandidates.Count > 0 || toCompute.Count > 0))
                    {
                        suppressedArtists = await _artistSuppressionRepo
                            .GetAllSuppressedTagsAsync(cancellationToken)
                            .ConfigureAwait(false);
                    }

                    // Phase 1: Cached rematch (zero GPU)
                    if (cachedCandidates.Count > 0)
                    {
                        Report($"正在从缓存重算画师标签 ({cachedCandidates.Count}张)...");
                        var existingTags = await _embeddingRepo
                            .GetExistingKaloscopeArtistTagsAsync(cancellationToken)
                            .ConfigureAwait(false);

                        foreach (var candidate in cachedCandidates)
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            var cachedStyle = candidate.HasValidEmbedding &&
                                candidate.CachedEmbedding is { Length: KaloscopeArtistConstants.EmbeddingDim }
                                    ? candidate.CachedEmbedding
                                    : null;

                            int? top1ClassId = candidate.HasValidPrediction ? candidate.CachedTop1ClassId : null;
                            float? top1Prob = candidate.HasValidPrediction ? candidate.CachedTop1Prob : null;

                            var (tagName, tagSource) = ResolveTag(cachedStyle, top1ClassId, top1Prob, request);
                            (tagName, tagSource) = ApplyArtistSuppression(
                                suppressedArtists, candidate.ImageMetaId, tagName, tagSource);

                            cachedHitCount++;
                            if (tagSource == KaloscopeArtistConstants.SelfTrainedTagSource)
                                matchedSelfTrainedCount++;
                            else if (tagSource == KaloscopeArtistConstants.BuiltInTagSource)
                                matchedBuiltInCount++;

                            if (!IsArtistTagUnchanged(existingTags, candidate.ImageMetaId, tagName, tagSource))
                            {
                                pendingCachedTags.Add(new KaloscopeTagReplacement(
                                    candidate.ImageMetaId,
                                    candidate.SourceRevision,
                                    tagName,
                                    tagSource));
                            }

                            processedCount++;

                            if (pendingCachedTags.Count >= CachedTagFlushSize)
                            {
                                await FlushPendingWritesAsync(cancellationToken).ConfigureAwait(false);
                                Report($"已重算缓存画师标签 ({processedCount}/{totalImages})");
                            }
                            else
                            {
                                ReportIfDue($"正在重算缓存画师标签 ({processedCount}/{totalImages})");
                            }
                        }

                        if (pendingCachedTags.Count > 0)
                        {
                            await FlushPendingWritesAsync(cancellationToken).ConfigureAwait(false);
                        }

                        Report($"缓存重算完成 ({processedCount}/{totalImages})");
                    }

                    // Phase 2: GPU computation + persistence + matching
                    if (toCompute.Count > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        Report("正在加载 Kaloscope 3.0 模型...");
                        _kaloscopeService.ConfigureGpuMemLimitMb(request.GpuMemLimitMb);
                        didGpuWork = true;
                        await _kaloscopeService.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

                        int baseBatchSize = Math.Clamp(request.BatchSize, 1, 8);
                        int index = 0;
                        while (index < toCompute.Count)
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            int effectiveBatch = baseBatchSize;
                            if (MemoryPressureMonitor.Current == MemoryPressureMonitor.PressureLevel.Critical)
                            {
                                MemoryPressureMonitor.EmergencyCleanup();
                                effectiveBatch = 1;
                            }

                            int chunkCount = Math.Min(effectiveBatch, toCompute.Count - index);
                            var validChunk = new List<KaloscopeCandidateRecord>(chunkCount);
                            var chunkPaths = new List<string>(chunkCount);

                            for (int j = 0; j < chunkCount; j++)
                            {
                                var candidate = toCompute[index + j];
                                if (!MatchesDiskFileState(candidate.FilePath, candidate.FileSize, candidate.LastWriteTicks))
                                {
                                    failedCount++;
                                    processedCount++;
                                    continue;
                                }

                                validChunk.Add(candidate);
                                chunkPaths.Add(candidate.FilePath);
                            }

                            index += chunkCount;

                            if (validChunk.Count > 0)
                            {
                                var inferResults = await _kaloscopeService.InferBatchAsync(
                                    chunkPaths,
                                    cancellationToken).ConfigureAwait(false);

                                for (int k = 0; k < validChunk.Count; k++)
                                {
                                    var candidate = validChunk[k];
                                    var infer = k < inferResults.Count ? inferResults[k] : null;
                                    processedCount++;

                                    if (infer == null ||
                                        infer.StyleEmbedding256 == null ||
                                        infer.StyleEmbedding256.Length != KaloscopeArtistConstants.EmbeddingDim)
                                    {
                                        failedCount++;
                                        continue;
                                    }

                                    if (!MatchesDiskFileState(candidate.FilePath, candidate.FileSize, candidate.LastWriteTicks))
                                    {
                                        failedCount++;
                                        continue;
                                    }

                                    computedCount++;
                                    pendingEmbeddings.Add(new SearchEmbeddingWrite(
                                        candidate.ImageMetaId,
                                        candidate.FileSize,
                                        candidate.LastWriteTicks,
                                        infer.StyleEmbedding256,
                                        candidate.SourceRevision));

                                    pendingPredictions.Add(new ArtistPredictionWrite(
                                        candidate.ImageMetaId,
                                        infer.Top1ClassId,
                                        infer.Top1Prob,
                                        candidate.FileHash,
                                        candidate.FileSize,
                                        candidate.LastWriteTicks,
                                        candidate.SourceRevision));

                                    var (tagName, tagSource) = ResolveTag(
                                        infer.StyleEmbedding256,
                                        infer.Top1ClassId,
                                        infer.Top1Prob,
                                        request);
                                    (tagName, tagSource) = ApplyArtistSuppression(
                                        suppressedArtists, candidate.ImageMetaId, tagName, tagSource);

                                    if (tagSource == KaloscopeArtistConstants.SelfTrainedTagSource)
                                        matchedSelfTrainedCount++;
                                    else if (tagSource == KaloscopeArtistConstants.BuiltInTagSource)
                                        matchedBuiltInCount++;

                                    pendingTags.Add(new KaloscopeTagReplacement(
                                        candidate.ImageMetaId,
                                        candidate.SourceRevision,
                                        tagName,
                                        tagSource));
                                }
                            }

                            bool flushed = false;
                            if (pendingEmbeddings.Count >= ComputeFlushSize)
                            {
                                await FlushPendingWritesAsync(cancellationToken).ConfigureAwait(false);
                                flushed = true;
                            }

                            ReportIfDue($"正在识别画师 ({processedCount}/{totalImages})", force: flushed);
                        }

                        await FlushPendingWritesAsync(cancellationToken).ConfigureAwait(false);
                    }

                    Report("画师识别完成");
                    return MakeResult(completed: true, cancelled: false);
                }
                catch (OperationCanceledException)
                {
                    try
                    {
                        await FlushPendingWritesAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception flushEx)
                    {
                        AppLogger.Warn($"ArtistMatchingService: 取消前保存已完成进度失败: {flushEx.Message}");
                    }

                    Report("画师识别已取消");
                    return MakeResult(completed: false, cancelled: true);
                }
                catch (Exception ex)
                {
                    try
                    {
                        await FlushPendingWritesAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception flushEx)
                    {
                        AppLogger.Warn($"ArtistMatchingService: 异常退出前保存已完成进度失败: {flushEx.Message}");
                    }

                    AppLogger.Error($"ArtistMatchingService: 画师识别异常: {ex.Message}");
                    return MakeResult(completed: false, cancelled: false, errorMessage: ex.Message);
                }
            }
            catch (OperationCanceledException)
            {
                Report("画师识别已取消");
                return MakeResult(completed: false, cancelled: true);
            }
            catch (Exception ex)
            {
                AppLogger.Error($"ArtistMatchingService: 画师识别异常: {ex.Message}");
                return MakeResult(completed: false, cancelled: false, errorMessage: ex.Message);
            }
            finally
            {
                if (request.AutoReleaseSessionAfterRun && didGpuWork)
                {
                    try
                    {
                        _kaloscopeService.ReleaseSession();
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn($"ArtistMatchingService: 释放 Kaloscope 会话失败: {ex.Message}");
                    }
                }
            }
        });
    }

    private static bool IsArtistTagUnchanged(
        IReadOnlyDictionary<long, List<(string TagName, string TagSource)>> existingTags,
        long imageMetaId,
        string? tagName,
        string? tagSource)
    {
        var targetName = string.IsNullOrWhiteSpace(tagName) ? null : tagName.Trim();
        var targetSource = targetName != null &&
            tagSource is KaloscopeArtistConstants.SelfTrainedTagSource or KaloscopeArtistConstants.BuiltInTagSource
            ? tagSource
            : null;
        if (targetSource == null)
            targetName = null;

        if (!existingTags.TryGetValue(imageMetaId, out var current) || current.Count == 0)
            return targetName == null;

        if (current.Count != 1)
            return false;

        return targetName != null &&
            string.Equals(current[0].TagName, targetName, StringComparison.Ordinal) &&
            string.Equals(current[0].TagSource, targetSource, StringComparison.Ordinal);
    }

    private static (string? TagName, string? TagSource) ApplyArtistSuppression(
        IReadOnlyDictionary<long, HashSet<string>>? suppressedArtists,
        long imageMetaId,
        string? tagName,
        string? tagSource)
    {
        if (string.IsNullOrWhiteSpace(tagName) ||
            suppressedArtists == null ||
            !suppressedArtists.TryGetValue(imageMetaId, out var suppressedSet))
        {
            return (tagName, tagSource);
        }

        return suppressedSet.Contains(tagName.Trim())
            ? (null, null)
            : (tagName, tagSource);
    }

    private (string? TagName, string? TagSource) ResolveTag(
        float[]? styleEmbedding,
        int? top1ClassId,
        float? top1Prob,
        ArtistMatchRequest request)
    {
        return KaloscopeArtistResolver.Resolve(
            styleEmbedding is { Length: KaloscopeArtistConstants.EmbeddingDim }
                ? styleEmbedding
                : ReadOnlySpan<float>.Empty,
            top1ClassId,
            top1Prob,
            _artistStore,
            _kaloscopeService,
            _chineseLib,
            request.SimilarityThreshold,
            request.MarginThreshold,
            request.EnableBuiltInFallback,
            request.BuiltInProbThreshold);
    }

    private static bool MatchesDiskFileState(string filePath, long expectedSize, long expectedLastWriteTicks)
    {
        try
        {
            var info = new FileInfo(filePath);
            return info.Exists &&
                   info.Length == expectedSize &&
                   info.LastWriteTimeUtc.Ticks == expectedLastWriteTicks;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
