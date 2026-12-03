using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Hashing;
using ImageManager.Infrastructure.Imaging;
using ImageManager.Infrastructure.Search;

namespace ImageManager.Infrastructure.Services;

public sealed class VectorIndexService : IVectorIndexService
{
    private const int SemanticBatchSize = 16;

    private readonly IImageEmbeddingRepository _repository;
    private readonly IImageMetaRepository _metaRepository;
    private readonly ISemanticEmbeddingService _semanticEmbedding;
    private readonly ISimilarImageService _similarImageService;
    private readonly SscdEmbeddingService? _sscd;
    private readonly SscdIndexWriter? _sscdWriter;
    private readonly ISidecarVectorStore? _sidecarStore;
    private readonly ILightweightFeatureSidecarStore? _lightweightSidecarStore;
    private readonly object _stateLock = new();
    private CancellationTokenSource? _runCancellation;
    private volatile bool _paused;
    private int _running;

    public VectorIndexService(
        IImageEmbeddingRepository repository,
        IImageMetaRepository metaRepository,
        ISemanticEmbeddingService semanticEmbedding,
        ISimilarImageService similarImageService,
        SscdEmbeddingService? sscd = null,
        SscdIndexWriter? sscdWriter = null,
        ISidecarVectorStore? sidecarStore = null,
        ILightweightFeatureSidecarStore? lightweightSidecarStore = null)
    {
        _repository = repository;
        _metaRepository = metaRepository;
        _semanticEmbedding = semanticEmbedding;
        _similarImageService = similarImageService;
        _sscd = sscd;
        _sscdWriter = sscdWriter;
        _sidecarStore = sidecarStore;
        _lightweightSidecarStore = lightweightSidecarStore;
    }

    public bool IsRunning => Volatile.Read(ref _running) != 0;

    internal Func<CancellationToken, Task>? SscdValidatorOverride { get; set; }
    internal Func<SkiaSharp.SKBitmap, CancellationToken, Task<float[]>>? SscdEncoderOverride { get; set; }

    public Task<IReadOnlyList<VectorIndexStatus>> GetStatusesAsync(VectorIndexScope scope)
        => Task.Run(() => GetStatusesCoreAsync(scope));

    private async Task<IReadOnlyList<VectorIndexStatus>> GetStatusesCoreAsync(VectorIndexScope scope)
    {
        var candidates = await GetImageCandidatesAsync(scope).ConfigureAwait(false);
        var candidateIds = candidates.Select(item => item.ImageMetaId).ToHashSet();
        var statuses = new List<VectorIndexStatus>(4);
        foreach (var kind in new[] { VectorIndexKind.Semantic, VectorIndexKind.Atmosphere, VectorIndexKind.Color, VectorIndexKind.Sscd })
        {
            var (modelKey, modelVersion) = ResolveModel(kind);
            var validIds = kind == VectorIndexKind.Sscd && _sscdWriter is not null
                ? await _sscdWriter.GetValidIdsAsync().ConfigureAwait(false)
                : await _repository.GetValidSearchEmbeddingIdsAsync(modelKey, modelVersion).ConfigureAwait(false);
            var indexed = kind == VectorIndexKind.Sscd
                ? candidates.Count(item => validIds.Contains(item.ImageMetaId) &&
                    RegionSearchService.MatchesFileState(item.FilePath, item.FileSize, item.LastWriteTicks))
                : validIds.Count(candidateIds.Contains);
            statuses.Add(new VectorIndexStatus(kind, candidates.Count, indexed, candidates.Count - indexed));
        }
        return statuses;
    }

    public async Task<VectorIndexStatus> GetStatusAsync(VectorIndexKind kind, VectorIndexScope scope)
    {
        var statuses = await GetStatusesAsync(scope).ConfigureAwait(false);
        return statuses.First(status => status.Kind == kind);
    }

    public async Task BuildAsync(
        VectorIndexKind kind,
        bool rebuild,
        VectorIndexScope scope,
        IProgress<VectorIndexProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            throw new InvalidOperationException("已有向量索引任务正在运行");

        CancellationToken token;
        lock (_stateLock)
        {
            _runCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _paused = false;
            token = _runCancellation.Token;
        }

        try
        {
            await Task.Run(() => BuildCoreAsync(kind, rebuild, scope, progress, token), CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (_stateLock)
            {
                _runCancellation?.Dispose();
                _runCancellation = null;
                _paused = false;
            }
            Interlocked.Exchange(ref _running, 0);
        }
    }

    private async Task BuildCoreAsync(
        VectorIndexKind kind,
        bool rebuild,
        VectorIndexScope scope,
        IProgress<VectorIndexProgress>? progress,
        CancellationToken token)
    {
        var (modelKey, modelVersion) = ResolveModel(kind);
        try
        {
            token.ThrowIfCancellationRequested();
            if (kind == VectorIndexKind.Sscd)
            {
                await BuildSscdAsync(rebuild, scope, progress, token).ConfigureAwait(false);
                return;
            }

            if (kind == VectorIndexKind.Semantic)
                _semanticEmbedding.ValidateModelFiles();
            var candidates = await GetImageCandidatesAsync(scope, token).ConfigureAwait(false);
            if (rebuild)
            {
                var candidateIds = candidates.Select(item => item.ImageMetaId).ToArray();
                if (scope.IsAll)
                {
                    await _repository.DeleteModelAsync(modelKey, modelVersion).ConfigureAwait(false);
                    if (kind == VectorIndexKind.Semantic && _sidecarStore is not null)
                        await _sidecarStore.DeleteModelAsync(modelKey, modelVersion, token).ConfigureAwait(false);
                    else if ((kind is VectorIndexKind.Color or VectorIndexKind.Atmosphere) && _lightweightSidecarStore is not null)
                        await _lightweightSidecarStore.DeleteSignatureModelAsync(modelKey, modelVersion, token).ConfigureAwait(false);
                }
                else
                    await _repository.DeleteModelForImagesAsync(modelKey, modelVersion, candidateIds).ConfigureAwait(false);

                if (kind == VectorIndexKind.Semantic)
                    await DeleteLegacySemanticVectorsAsync(scope, candidateIds).ConfigureAwait(false);
            }
            var validIds = rebuild
                ? []
                : await _repository.GetValidSearchEmbeddingIdsAsync(modelKey, modelVersion).ConfigureAwait(false);
            var pending = candidates.Where(item => !validIds.Contains(item.ImageMetaId)).ToList();
            var skipped = candidates.Count - pending.Count;

            if (kind == VectorIndexKind.Semantic)
            {
                await BuildSemanticBatchAsync(candidates.Count, pending, skipped, modelKey, modelVersion, progress, token).ConfigureAwait(false);
                return;
            }

            var processed = 0;
            var generated = 0;
            var failed = 0;
            var batch = new List<SearchEmbeddingWrite>(64);

            Report(progress, kind, candidates.Count, processed, generated, skipped, failed, null, null);
            foreach (var candidate in pending)
            {
                token.ThrowIfCancellationRequested();
                await WaitWhilePausedAsync(token).ConfigureAwait(false);
                try
                {
                    var vector = await GenerateAsync(kind, candidate.FilePath, token).ConfigureAwait(false);
                    if (vector.Length == 0)
                    {
                        failed++;
                    }
                    else
                    {
                        batch.Add(new SearchEmbeddingWrite(
                            candidate.ImageMetaId,
                            candidate.FileSize,
                            candidate.LastWriteTicks,
                            vector, candidate.SourceRevision));
                        generated++;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failed++;
                    AppLogger.Warn($"Vector index failed kind={kind} file={candidate.FilePath}: {ex.Message}");
                    Report(progress, kind, candidates.Count, processed, generated, skipped, failed, candidate.FilePath, ex.Message);
                }

                processed++;
                if (batch.Count >= 64)
                    await FlushAsync(batch, modelKey, modelVersion).ConfigureAwait(false);
                Report(progress, kind, candidates.Count, processed, generated, skipped, failed, candidate.FilePath, null);
            }

            await FlushAsync(batch, modelKey, modelVersion).ConfigureAwait(false);
            Report(progress, kind, candidates.Count, processed, generated, skipped, failed, null, null);
        }
        finally
        {
            try
            {
                if (kind != VectorIndexKind.Sscd)
                    _similarImageService.InvalidateVectorSnapshots();
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Failed to invalidate vector snapshots after build: {ex.Message}");
            }

            if (kind == VectorIndexKind.Semantic)
            {
                try
                {
                    _semanticEmbedding.ReleaseModel();
                }
                catch (Exception ex)
                {
                    AppLogger.Warn($"Failed to release Qwen3-VL embedding worker: {ex.Message}");
                }
            }
        }
    }

    private async Task BuildSscdAsync(
        bool rebuild, VectorIndexScope scope, IProgress<VectorIndexProgress>? progress, CancellationToken ct)
    {
        var hasCustomSscd = SscdValidatorOverride is not null && SscdEncoderOverride is not null;
        if (_sscdWriter is null || (!hasCustomSscd && (_sscd is null || !_sscd.IsAvailable)))
            throw new InvalidOperationException("SSCD 模型不可用，请先安装模型。");

        await AutoTagRuntimeState.WaitForIdleAsync(ct).ConfigureAwait(false);
        if (SscdValidatorOverride is not null)
            await SscdValidatorOverride(ct).ConfigureAwait(false);
        else
            await _sscd!.ValidateModelAsync(ct).ConfigureAwait(false);

        const VectorIndexKind kind = VectorIndexKind.Sscd;
        const int batchSize = 8;
        const int skipReportStride = 64;
        var candidates = await GetImageCandidatesAsync(scope, ct).ConfigureAwait(false);
        var validIds = rebuild ? [] : await _sscdWriter.GetValidIdsAsync(ct).ConfigureAwait(false);
        var batch = new List<SscdIndexWrite>(batchSize);
        var processed = 0;
        var written = 0;
        var skipped = 0;
        var failed = 0;

        Report(progress, kind, candidates.Count, processed, written, skipped, failed, null, null);
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            await WaitWhilePausedAsync(ct).ConfigureAwait(false);
            await AutoTagRuntimeState.WaitForIdleAsync(ct).ConfigureAwait(false);
            string? error = null;
            var wasSkipped = false;
            try
            {
                if (!RegionSearchService.MatchesFileState(candidate.FilePath, candidate.FileSize, candidate.LastWriteTicks))
                    throw new IOException("源图片状态已变化，请先更新图库元数据。");

                if (validIds.Contains(candidate.ImageMetaId))
                {
                    skipped++;
                    wasSkipped = true;
                }
                else
                {
                    var state = await _sscdWriter.GetSourceAsync(candidate.ImageMetaId, ct).ConfigureAwait(false);
                    if (state is not { } current || current.FileSize != candidate.FileSize ||
                        current.LastWriteTicks != candidate.LastWriteTicks ||
                        !string.Equals(current.FilePath, candidate.FilePath, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("图库中的源图片状态已变化。");

                    using var source = File.Open(candidate.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (source.Length != candidate.FileSize ||
                        !RegionSearchService.MatchesFileState(candidate.FilePath, candidate.FileSize, candidate.LastWriteTicks))
                        throw new IOException("源图片在编码前发生变化。");
                    using var bitmap = InferenceImageLoader.DecodeForInference(candidate.FilePath)
                        ?? throw new InvalidDataException("无法解码图片。");
                    var vector = SscdEncoderOverride is not null
                        ? await SscdEncoderOverride(bitmap, ct).ConfigureAwait(false)
                        : await _sscd!.EncodeAsync(bitmap, ct).ConfigureAwait(false);
                    if (!RegionSearchService.IsUsableVector(vector, SscdEmbeddingService.Dimension))
                        throw new InvalidDataException("无法提取有效的 SSCD 向量。");
                    if (!RegionSearchService.MatchesFileState(candidate.FilePath, candidate.FileSize, candidate.LastWriteTicks))
                        throw new IOException("源图片在编码期间发生变化。");

                    batch.Add(new SscdIndexWrite(
                        candidate.ImageMetaId, candidate.FilePath, candidate.FileSize, candidate.LastWriteTicks,
                        vector, current.FileHash, current.SourceRevision));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                error = ex.Message;
                AppLogger.Warn($"SSCD index failed file={candidate.FilePath}: {error}");
            }

            if (wasSkipped)
            {
                if (skipped % skipReportStride == 0)
                    Report(progress, kind, candidates.Count, processed, written, skipped, failed, candidate.FilePath, null);
                continue;
            }

            processed++;
            if (batch.Count >= batchSize)
                await FlushSscdAsync().ConfigureAwait(false);
            Report(progress, kind, candidates.Count, processed, written, skipped, failed, candidate.FilePath, error);
        }
        await FlushSscdAsync().ConfigureAwait(false);
        Report(progress, kind, candidates.Count, processed, written, skipped, failed, null, null);

        async Task FlushSscdAsync()
        {
            if (batch.Count == 0)
                return;
            var committed = await _sscdWriter.WriteAsync(batch, rebuild, ct).ConfigureAwait(false);
            written += committed;
            failed += batch.Count - committed;
            batch.Clear();
        }
    }

    public async Task RepairHashesAsync(
        VectorIndexScope scope,
        IProgress<HashRepairProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            throw new InvalidOperationException("已有向量索引或图片指纹任务正在运行");

        CancellationToken token;
        lock (_stateLock)
        {
            _runCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _paused = false;
            token = _runCancellation.Token;
        }

        try
        {
            await Task.Run(() => RepairHashesCoreAsync(scope, progress, token), CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (_stateLock)
            {
                _runCancellation?.Dispose();
                _runCancellation = null;
                _paused = false;
            }
            Interlocked.Exchange(ref _running, 0);
        }
    }

    private async Task RepairHashesCoreAsync(
        VectorIndexScope scope,
        IProgress<HashRepairProgress>? progress,
        CancellationToken token)
    {
        var batch = new List<ImageMeta>(64);
        try
        {
            token.ThrowIfCancellationRequested();
            var files = await EnumerateImageFilesAsync(scope, token).ConfigureAwait(false);
            if (files.Count == 0)
            {
                progress?.Report(new HashRepairProgress(0, 0, 0, 0, 0, null, null));
                return;
            }

            var metadata = await _metaRepository.GetHashMetadataByPathsAsync(files).ConfigureAwait(false);
            var metadataMap = metadata.ToDictionary(item => item.FilePath, StringComparer.OrdinalIgnoreCase);
            var pending = new List<string>();
            foreach (var path in files)
            {
                token.ThrowIfCancellationRequested();
                if (!metadataMap.TryGetValue(path, out var meta) || !IsUsableHash(meta, path))
                    pending.Add(path);
            }

            var processed = 0;
            var generated = 0;
            var skipped = files.Count - pending.Count;
            var failed = 0;
            progress?.Report(new HashRepairProgress(files.Count, 0, 0, skipped, 0, null, null));
            foreach (var path in pending)
            {
                token.ThrowIfCancellationRequested();
                await WaitWhilePausedAsync(token).ConfigureAwait(false);
                try
                {
                    var info = new FileInfo(path);
                    await using var stream = new FileStream(
                        path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
                    var hashBytes = await System.Security.Cryptography.MD5.HashDataAsync(stream, token).ConfigureAwait(false);
                    var fileHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
                    var perceptualHash = HashService.ComputeCombinedPerceptualHashFromFile(path);
                    var dimensions = ThumbnailGenerator.GetDimensions(path);
                    metadataMap.TryGetValue(path, out var existing);
                    batch.Add(new ImageMeta
                    {
                        Id = existing?.Id ?? 0,
                        SourceRevision = existing?.SourceRevision ?? 0,
                        FilePath = path,
                        FileHash = fileHash,
                        PerceptualHash = perceptualHash,
                        Width = dimensions.Width,
                        Height = dimensions.Height,
                        FileSize = info.Length,
                        LastWriteTicks = info.LastWriteTimeUtc.Ticks,
                        FolderId = existing?.FolderId,
                        HashStatus = string.IsNullOrEmpty(perceptualHash) ? -1 : 1
                    });
                    if (string.IsNullOrEmpty(perceptualHash)) failed++; else generated++;
                    if (batch.Count >= 64)
                    {
                        await _metaRepository.BulkUpsertAsync(batch).ConfigureAwait(false);
                        batch.Clear();
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    failed++;
                    AppLogger.Warn($"Hash repair failed file={path}: {ex.Message}");
                    progress?.Report(new HashRepairProgress(files.Count, processed, generated, skipped, failed, path, ex.Message));
                }
                processed++;
                progress?.Report(new HashRepairProgress(files.Count, processed, generated, skipped, failed, path, null));
            }
            if (batch.Count > 0)
                await _metaRepository.BulkUpsertAsync(batch).ConfigureAwait(false);
            batch.Clear();
            progress?.Report(new HashRepairProgress(files.Count, processed, generated, skipped, failed, null, null));
        }
        catch (OperationCanceledException)
        {
            if (batch.Count > 0)
                await _metaRepository.BulkUpsertAsync(batch).ConfigureAwait(false);
            throw;
        }
    }

    public void Pause()
    {
        if (IsRunning)
            _paused = true;
    }

    public void Resume() => _paused = false;

    public void Cancel()
    {
        lock (_stateLock)
            _runCancellation?.Cancel();
    }

    private async Task<List<SearchIndexCandidate>> GetImageCandidatesAsync(VectorIndexScope scope, CancellationToken ct = default)
    {
        var candidates = await _repository.GetSearchIndexCandidatesAsync(scope).ConfigureAwait(false);
        var images = new List<SearchIndexCandidate>(candidates.Count);
        foreach (var item in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (FileTypeConstants.IsImageFile(item.FilePath) && File.Exists(item.FilePath))
                images.Add(item);
        }
        if (scope.IsAll || scope.IncludeSubfolders)
            return images;

        var root = Path.GetFullPath(scope.FolderPath!)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return images
            .Where(item => string.Equals(
                Path.GetDirectoryName(Path.GetFullPath(item.FilePath))?.TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar),
                root,
                StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private async Task<List<string>> EnumerateImageFilesAsync(VectorIndexScope scope, CancellationToken ct)
    {
        if (scope.IsAll)
        {
            var indexed = await _repository.GetSearchIndexCandidatesAsync(scope).ConfigureAwait(false);
            var results = new List<string>(indexed.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in indexed)
            {
                ct.ThrowIfCancellationRequested();
                if (FileTypeConstants.IsImageFile(item.FilePath) &&
                    seen.Add(item.FilePath) &&
                    File.Exists(item.FilePath))
                {
                    results.Add(item.FilePath);
                }
            }
            return results;
        }

        var roots = new[] { Path.GetFullPath(scope.FolderPath!) };
        var files = new List<string>();
        foreach (var root in roots)
        {
            var option = scope.IsAll || scope.IncludeSubfolders ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            try
            {
                var enumerationOptions = new EnumerationOptions
                {
                    RecurseSubdirectories = option == SearchOption.AllDirectories,
                    IgnoreInaccessible = true,
                    ReturnSpecialDirectories = false
                };
                foreach (var file in Directory.EnumerateFiles(root, "*.*", enumerationOptions))
                {
                    ct.ThrowIfCancellationRequested();
                    if (FileTypeConstants.IsImageFile(file)) files.Add(file);
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }
        return files.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsUsableHash(ImageMeta meta, string path)
    {
        if (meta.HashStatus != 1 || string.IsNullOrWhiteSpace(meta.PerceptualHash) || meta.PerceptualHash.Split('|').Length < 4)
            return false;
        try
        {
            var info = new FileInfo(path);
            return info.Length == meta.FileSize && info.LastWriteTimeUtc.Ticks == meta.LastWriteTicks;
        }
        catch { return false; }
    }

    private async Task BuildSemanticBatchAsync(
        int totalCandidates,
        IReadOnlyList<SearchIndexCandidate> pending,
        int skipped,
        string modelKey,
        string modelVersion,
        IProgress<VectorIndexProgress>? progress,
        CancellationToken ct)
    {
        var processed = 0;
        var generated = 0;
        var failed = 0;
        var writes = new List<SearchEmbeddingWrite>(SemanticBatchSize);

        Report(progress, VectorIndexKind.Semantic, totalCandidates, processed, generated, skipped, failed, null, null);
        for (var offset = 0; offset < pending.Count; offset += SemanticBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            await WaitWhilePausedAsync(ct);
            await AutoTagRuntimeState.WaitForIdleAsync(ct);

            var count = Math.Min(SemanticBatchSize, pending.Count - offset);
            var chunk = new List<SearchIndexCandidate>(count);
            var paths = new string[count];
            for (var i = 0; i < count; i++)
            {
                var item = pending[offset + i];
                chunk.Add(item);
                paths[i] = item.FilePath;
            }

            IReadOnlyList<float[]?> vectors;
            try
            {
                vectors = await _semanticEmbedding.GetImageEmbeddingsBatchAsync(paths, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed += count;
                processed += count;
                AppLogger.Warn($"Semantic batch embedding failed count={count} first={paths[0]}: {ex.Message}");
                Report(progress, VectorIndexKind.Semantic, totalCandidates, processed, generated, skipped, failed, paths[0], ex.Message);
                continue;
            }

            for (var i = 0; i < chunk.Count; i++)
            {
                var candidate = chunk[i];
                var vector = i < vectors.Count ? vectors[i] : null;
                if (vector is { Length: > 0 })
                {
                    writes.Add(new SearchEmbeddingWrite(
                        candidate.ImageMetaId,
                        candidate.FileSize,
                        candidate.LastWriteTicks,
                        vector,
                        candidate.SourceRevision));
                    generated++;
                }
                else
                {
                    failed++;
                }
                processed++;
            }

            await FlushAsync(writes, modelKey, modelVersion);
            Report(progress, VectorIndexKind.Semantic, totalCandidates, processed, generated, skipped, failed, chunk[^1].FilePath, null);
        }

        Report(progress, VectorIndexKind.Semantic, totalCandidates, processed, generated, skipped, failed, null, null);
    }

    private async Task DeleteLegacySemanticVectorsAsync(VectorIndexScope scope, long[] candidateIds)
    {
        if (scope.IsAll)
        {
            await _repository.DeleteModelAsync(
                Qwen3VlEmbeddingService.LegacyChineseClipModelKey,
                Qwen3VlEmbeddingService.LegacyChineseClipModelVersion);
        }
        else if (candidateIds.Length > 0)
        {
            await _repository.DeleteModelForImagesAsync(
                Qwen3VlEmbeddingService.LegacyChineseClipModelKey,
                Qwen3VlEmbeddingService.LegacyChineseClipModelVersion,
                candidateIds);
        }
    }

    private async Task<float[]> GenerateAsync(VectorIndexKind kind, string path, CancellationToken ct)
    {
        return kind switch
        {
            VectorIndexKind.Semantic => await _semanticEmbedding.GetImageEmbeddingAsync(path, ct),
            VectorIndexKind.Atmosphere => await Task.Run(() => ImageSignatureService.ComputeAtmosphere(path), ct),
            VectorIndexKind.Color => await Task.Run(() => ImageSignatureService.ComputeColor(path), ct),
            _ => []
        };
    }

    private async Task FlushAsync(List<SearchEmbeddingWrite> batch, string modelKey, string modelVersion)
    {
        if (batch.Count == 0)
            return;
        await _repository.UpsertSearchBatchAsync(batch, modelKey, modelVersion);
        batch.Clear();
    }

    private async Task WaitWhilePausedAsync(CancellationToken ct)
    {
        while (_paused)
            await Task.Delay(100, ct);
    }

    private void Report(
        IProgress<VectorIndexProgress>? progress,
        VectorIndexKind kind,
        int total,
        int processed,
        int generated,
        int skipped,
        int failed,
        string? currentFile,
        string? error)
    {
        progress?.Report(new VectorIndexProgress(
            kind, total, processed, generated, skipped, failed,
            currentFile, _paused, error));
    }

    private (string ModelKey, string ModelVersion) ResolveModel(VectorIndexKind kind) => kind switch
    {
        VectorIndexKind.Semantic => (_semanticEmbedding.ModelKey, _semanticEmbedding.ModelVersion),
        _ => GetModel(kind)
    };

    public static (string ModelKey, string ModelVersion) GetModel(VectorIndexKind kind) => kind switch
    {
        VectorIndexKind.Sscd => (SscdEmbeddingService.ModelKey, SscdEmbeddingService.ModelVersion),
        VectorIndexKind.Semantic => (Qwen3VlEmbeddingService.DefaultModelKey, Qwen3VlEmbeddingService.DefaultModelVersion),
        VectorIndexKind.Atmosphere => (ImageSignatureService.AtmosphereModelKey, ImageSignatureService.ModelVersion),
        VectorIndexKind.Color => (ImageSignatureService.ColorModelKey, ImageSignatureService.ModelVersion),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
