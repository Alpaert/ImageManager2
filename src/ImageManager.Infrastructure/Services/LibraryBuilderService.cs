using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Recognition;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Recognition;
using ImageManager.Infrastructure.Services.Inference;

namespace ImageManager.Infrastructure.Services;

/// <summary>
/// 画师/角色嵌入库构建服务：采用“版本目录＋当前版本指针＋内存快照原子发布”方案。
/// 1. 在独立版本目录构建完整文件集（向量、名称映射、manifest）。
/// 2. 校验文件完整性、维度与数量，预加载到候选内存快照。
/// 3. 通过 current.version 指针文件原子替换发布。
/// 4. 原子切换单例 store 的内存快照及名称映射，查询全程持有独立快照，无锁不降级。
/// 5. 异常或取消时完整保留旧库与旧版本；同一图库同一时刻只允许一个构建发布者。
/// </summary>
public class LibraryBuilderService : ILibraryBuilderService
{
    private static readonly SemaphoreSlim _artistBuildGate = new(1, 1);
    private static readonly SemaphoreSlim _characterBuildGate = new(1, 1);

    private readonly IImageEmbeddingExtractor _embeddingExtractor;
    private readonly IArtistEmbeddingStore _artistStore;
    private readonly ICharacterEmbeddingStore _characterStore;
    private readonly IChineseTagLibrary _chineseLib;
    private readonly IThumbnailCacheService _thumbCache;
    private readonly IKaloscopeArtistService? _kaloscopeArtistService;
    private readonly IRecognitionLibraryRepository? _recognitionLibraryRepo;
    private readonly IImageEmbeddingRepository? _embeddingRepo;
    private readonly WorkspaceStoragePaths? _storagePaths;
    private readonly IRecognitionCalibrationService? _calibrationService;

    public LibraryBuilderService(
        IImageEmbeddingExtractor embeddingExtractor,
        IArtistEmbeddingStore artistStore,
        ICharacterEmbeddingStore characterStore,
        IChineseTagLibrary chineseLib,
        IThumbnailCacheService thumbCache,
        IKaloscopeArtistService? kaloscopeArtistService = null,
        IRecognitionLibraryRepository? recognitionLibraryRepo = null,
        IImageEmbeddingRepository? embeddingRepo = null,
        WorkspaceStoragePaths? storagePaths = null,
        IRecognitionCalibrationService? calibrationService = null)
    {
        _embeddingExtractor = embeddingExtractor ?? throw new ArgumentNullException(nameof(embeddingExtractor));
        _artistStore = artistStore ?? throw new ArgumentNullException(nameof(artistStore));
        _characterStore = characterStore ?? throw new ArgumentNullException(nameof(characterStore));
        _chineseLib = chineseLib ?? throw new ArgumentNullException(nameof(chineseLib));
        _thumbCache = thumbCache ?? throw new ArgumentNullException(nameof(thumbCache));
        _kaloscopeArtistService = kaloscopeArtistService;
        _recognitionLibraryRepo = recognitionLibraryRepo;
        _embeddingRepo = embeddingRepo;
        _storagePaths = storagePaths;
        _calibrationService = calibrationService;
    }

    public Task<LibraryBuildResult> BuildLibraryAsync(
        LibraryBuildRequest request,
        IProgress<LibraryBuildProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(async () =>
        {
            bool isArtist = request.Target == LibraryBuildTarget.Artist;
            var gate = isArtist ? _artistBuildGate : _characterBuildGate;

            // 同一图库同一时间只允许一个发布者
            await gate.WaitAsync(cancellationToken);
            try
            {
                return await BuildLibraryInternalAsync(request, isArtist, progress, cancellationToken);
            }
            finally
            {
                gate.Release();
            }
        }, cancellationToken);
    }

    public Task<LibraryBuildResult> BuildEntriesAsync(
        HybridLibraryBuildRequest request,
        IProgress<LibraryBuildProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(async () =>
        {
            bool isArtist = request.Target == LibraryBuildTarget.Artist;
            var gate = isArtist ? _artistBuildGate : _characterBuildGate;

            await gate.WaitAsync(cancellationToken);
            try
            {
                return await BuildEntriesInternalAsync(request, isArtist, progress, cancellationToken);
            }
            finally
            {
                gate.Release();
            }
        }, cancellationToken);
    }

    public Task RemoveEntryFromStoreAsync(
        LibraryBuildTarget target,
        string entryName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(entryName))
            return Task.CompletedTask;

        return Task.Run(async () =>
        {
            bool isArtist = target == LibraryBuildTarget.Artist;
            var gate = isArtist ? _artistBuildGate : _characterBuildGate;
            await gate.WaitAsync(cancellationToken);
            try
            {
                bool useKaloscope = isArtist && _kaloscopeArtistService != null;
                int targetDim = useKaloscope
                    ? KaloscopeArtistConstants.EmbeddingDim
                    : isArtist && _artistStore.LoadedEmbeddingDim > 0
                        ? _artistStore.LoadedEmbeddingDim
                        : 1024;

                var (tempVectors, tempCounts, tempArtistNames) = InitializeWorkingBuffers(isArtist, targetDim);
                if (!tempVectors.Remove(entryName.Trim()))
                    return;

                tempCounts.Remove(entryName.Trim());
                tempArtistNames.Remove(entryName.Trim());

                var (modelsDir, storeBaseDir) = EnsureStoreDirectories(isArtist);
                PublishSnapshot(
                    isArtist,
                    useKaloscope,
                    targetDim,
                    modelsDir,
                    storeBaseDir,
                    tempVectors,
                    tempCounts,
                    tempArtistNames);
            }
            finally
            {
                gate.Release();
            }
        }, cancellationToken);
    }

    public Task RenameEntryInStoreAsync(
        LibraryBuildTarget target,
        string oldName,
        string newName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(oldName) || string.IsNullOrWhiteSpace(newName) ||
            string.Equals(oldName.Trim(), newName.Trim(), StringComparison.OrdinalIgnoreCase))
            return Task.CompletedTask;

        return Task.Run(async () =>
        {
            bool isArtist = target == LibraryBuildTarget.Artist;
            var gate = isArtist ? _artistBuildGate : _characterBuildGate;
            await gate.WaitAsync(cancellationToken);
            try
            {
                bool useKaloscope = isArtist && _kaloscopeArtistService != null;
                int targetDim = useKaloscope
                    ? KaloscopeArtistConstants.EmbeddingDim
                    : isArtist && _artistStore.LoadedEmbeddingDim > 0
                        ? _artistStore.LoadedEmbeddingDim
                        : 1024;

                var trimmedOld = oldName.Trim();
                var trimmedNew = newName.Trim();
                var (tempVectors, tempCounts, tempArtistNames) = InitializeWorkingBuffers(isArtist, targetDim);
                if (!tempVectors.TryGetValue(trimmedOld, out var vec))
                    return;

                tempVectors.Remove(trimmedOld);
                tempVectors[trimmedNew] = vec;

                if (tempCounts.TryGetValue(trimmedOld, out var cnt))
                {
                    tempCounts.Remove(trimmedOld);
                    tempCounts[trimmedNew] = cnt;
                }

                if (isArtist)
                {
                    tempArtistNames.Remove(trimmedOld);
                    tempArtistNames[trimmedNew] = trimmedNew;
                }

                var (modelsDir, storeBaseDir) = EnsureStoreDirectories(isArtist);
                PublishSnapshot(
                    isArtist,
                    useKaloscope,
                    targetDim,
                    modelsDir,
                    storeBaseDir,
                    tempVectors,
                    tempCounts,
                    tempArtistNames);
            }
            finally
            {
                gate.Release();
            }
        }, cancellationToken);
    }

    private async Task<LibraryBuildResult> BuildLibraryInternalAsync(
        LibraryBuildRequest request,
        bool isArtist,
        IProgress<LibraryBuildProgress>? progress,
        CancellationToken cancellationToken)
    {
        bool useKaloscope = isArtist && _kaloscopeArtistService != null;
        int targetDim = useKaloscope ? KaloscopeArtistConstants.EmbeddingDim : 1024;

        // 1. 检查模型是否已加载；画师目标且已注入 Kaloscope 时使用 Kaloscope 3.0 (256d)
        if (useKaloscope)
        {
            if (!_kaloscopeArtistService!.IsAvailable)
            {
                return new LibraryBuildResult(
                    TotalItems: 0,
                    SkippedCount: 0,
                    BuiltCount: 0,
                    TotalInStore: _artistStore.Count,
                    Completed: false,
                    Cancelled: false,
                    ErrorMessage: "Kaloscope 3.0 模型未找到（请将 kaloscope3_v1_fp16.onnx 放入缓存目录的 models/kaloscope3/ 下）");
            }

            if (!_kaloscopeArtistService.IsModelLoaded)
            {
                try
                {
                    progress?.Report(new LibraryBuildProgress(
                        CurrentIndex: 0,
                        TotalCount: 0,
                        SkippedCount: 0,
                        BuiltCount: 0,
                        FailedCount: 0,
                        CurrentItemName: string.Empty,
                        Stage: "正在自动加载 Kaloscope 3.0 模型..."));

                    await _kaloscopeArtistService.EnsureLoadedAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return new LibraryBuildResult(
                        TotalItems: 0,
                        SkippedCount: 0,
                        BuiltCount: 0,
                        TotalInStore: _artistStore.Count,
                        Completed: false,
                        Cancelled: true);
                }
                catch (Exception loadEx)
                {
                    AppLogger.Warn($"LibraryBuilderService: 自动加载 Kaloscope 3.0 模型失败: {loadEx.Message}");
                    return new LibraryBuildResult(
                        TotalItems: 0,
                        SkippedCount: 0,
                        BuiltCount: 0,
                        TotalInStore: _artistStore.Count,
                        Completed: false,
                        Cancelled: false,
                        ErrorMessage: $"Kaloscope 3.0 模型加载失败: {loadEx.Message}");
                }
            }
        }
        else
        {
            if (!_embeddingExtractor.IsModelLoaded)
            {
                var pixaiModelsDir = Path.Combine(_storagePaths?.PretrainedModelsDirectory ?? Path.Combine(_thumbCache.CacheDirectory, "models"), "pixai");
                try
                {
                    progress?.Report(new LibraryBuildProgress(
                        CurrentIndex: 0,
                        TotalCount: 0,
                        SkippedCount: 0,
                        BuiltCount: 0,
                        FailedCount: 0,
                        CurrentItemName: string.Empty,
                        Stage: "正在自动加载打标模型..."));

                    await _embeddingExtractor.LoadModelAsync(pixaiModelsDir, cancellationToken);
                }
                catch (Exception loadEx)
                {
                    AppLogger.Warn($"LibraryBuilderService: 自动加载打标模型失败: {loadEx.Message}");
                }
            }

            if (!_embeddingExtractor.IsModelLoaded)
            {
                return new LibraryBuildResult(
                    TotalItems: 0,
                    SkippedCount: 0,
                    BuiltCount: 0,
                    TotalInStore: isArtist ? _artistStore.Count : _characterStore.Count,
                    Completed: false,
                    Cancelled: false,
                    ErrorMessage: "打标模型未加载");
            }
        }

        // 2. 检查参考目录
        if (string.IsNullOrWhiteSpace(request.ReferenceDirectory) || !Directory.Exists(request.ReferenceDirectory))
        {
            return new LibraryBuildResult(
                TotalItems: 0,
                SkippedCount: 0,
                BuiltCount: 0,
                TotalInStore: isArtist ? _artistStore.Count : _characterStore.Count,
                Completed: false,
                Cancelled: false,
                ErrorMessage: "参考目录不存在");
        }

        // 3. 扫描子文件夹
        string[] subDirs;
        try
        {
            subDirs = Directory.GetDirectories(request.ReferenceDirectory);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"LibraryBuilderService: 扫描参考目录失败: {ex.Message}");
            return new LibraryBuildResult(
                TotalItems: 0,
                SkippedCount: 0,
                BuiltCount: 0,
                TotalInStore: isArtist ? _artistStore.Count : _characterStore.Count,
                Completed: false,
                Cancelled: false,
                ErrorMessage: ex.Message);
        }

        if (subDirs.Length == 0)
        {
            return new LibraryBuildResult(
                TotalItems: 0,
                SkippedCount: 0,
                BuiltCount: 0,
                TotalInStore: isArtist ? _artistStore.Count : _characterStore.Count,
                Completed: true,
                Cancelled: false,
                ErrorMessage: "未找到子文件夹");
        }

        // 4. 版本目录结构规划与基础数据字典
        var (modelsDir, storeBaseDir) = EnsureStoreDirectories(isArtist);
        var (tempArtists, tempCounts, tempArtistNames) = InitializeWorkingBuffers(isArtist, targetDim);

        // 5. 比对图片数，若现有数量相同且>0则计入 skipped
        var toBuild = new List<(string Name, List<string> Images, int ImageCount)>();
        int skipped = 0;

        foreach (var dir in subDirs)
        {
            var name = Path.GetFileName(dir);
            List<string> images;
            try
            {
                images = Directory.GetFiles(dir)
                    .Where(FileTypeConstants.IsImageFile)
                    .ToList();
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"LibraryBuilderService: 读取目录 {dir} 失败: {ex.Message}");
                continue;
            }

            int currentCount = images.Count;
            int storedCount = tempCounts.GetValueOrDefault(name, -1);

            if (storedCount == currentCount && storedCount > 0)
            {
                skipped++;
                continue;
            }

            toBuild.Add((name, images, currentCount));
        }

        if (toBuild.Count == 0)
        {
            progress?.Report(new LibraryBuildProgress(
                CurrentIndex: subDirs.Length,
                TotalCount: subDirs.Length,
                SkippedCount: skipped,
                BuiltCount: 0,
                FailedCount: 0,
                CurrentItemName: string.Empty,
                Stage: $"全部 {skipped} 个{(isArtist ? "画师" : "角色")}无需更新"));

            return new LibraryBuildResult(
                TotalItems: subDirs.Length,
                SkippedCount: skipped,
                BuiltCount: 0,
                TotalInStore: isArtist ? _artistStore.Count : _characterStore.Count,
                Completed: true,
                Cancelled: false);
        }

        int built = 0;
        int failed = 0;
        int processedDirs = skipped;
        int builtSinceLastPublish = 0;
        int publishedCount = 0;

        void PublishSnapshotCheckpoint()
        {
            PublishSnapshot(
                isArtist,
                useKaloscope,
                targetDim,
                modelsDir,
                storeBaseDir,
                tempArtists,
                tempCounts,
                tempArtistNames);
            publishedCount++;
        }

        try
        {
            foreach (var (name, images, currentCount) in toBuild)
            {
                cancellationToken.ThrowIfCancellationRequested();

                processedDirs++;
                var isRebuild = tempCounts.GetValueOrDefault(name, -1) > 0;
                var actionLabel = isRebuild ? $"重建 {name}" : $"新增 {name}";
                var hint = $"跳过 {skipped} / 处理 {built + failed + 1}/{toBuild.Count}: {actionLabel}";

                progress?.Report(new LibraryBuildProgress(
                    CurrentIndex: processedDirs,
                    TotalCount: subDirs.Length,
                    SkippedCount: skipped,
                    BuiltCount: built,
                    FailedCount: failed,
                    CurrentItemName: name,
                    Stage: $"{hint} ({images.Count}张)"));

                if (images.Count == 0)
                {
                    continue;
                }

                var embeddings = useKaloscope
                    ? await ExtractKaloscopeEmbeddingsWithFallbackAsync(
                        _kaloscopeArtistService!,
                        images,
                        name,
                        request.BatchSize,
                        cancellationToken)
                    : await ExtractEmbeddingsWithFallbackAsync(
                        _embeddingExtractor,
                        images,
                        name,
                        request.BatchSize,
                        cancellationToken);

                float[]? sumEmb = null;
                int valid = 0;
                foreach (var emb in embeddings)
                {
                    if (emb == null || emb.Length != targetDim)
                        continue;

                    if (useKaloscope)
                    {
                        var normalized = new float[targetDim];
                        Array.Copy(emb, normalized, targetDim);
                        EmbeddingMath.Normalize(normalized);
                        sumEmb ??= new float[targetDim];
                        for (int j = 0; j < targetDim; j++) sumEmb[j] += normalized[j];
                    }
                    else
                    {
                        sumEmb ??= new float[emb.Length];
                        for (int j = 0; j < emb.Length; j++) sumEmb[j] += emb[j];
                    }
                    valid++;
                }

                if (sumEmb != null && valid > 0)
                {
                    for (int j = 0; j < sumEmb.Length; j++) sumEmb[j] /= valid;
                    if (useKaloscope)
                    {
                        EmbeddingMath.Normalize(sumEmb);
                    }

                    tempArtists[name] = sumEmb;
                    tempCounts[name] = valid;
                    if (isArtist)
                    {
                        tempArtistNames[name] = name;
                    }
                    built++;
                    builtSinceLastPublish++;

                    if (request.CheckpointInterval > 0 && builtSinceLastPublish >= request.CheckpointInterval)
                    {
                        PublishSnapshotCheckpoint();
                        builtSinceLastPublish = 0;
                    }
                }
                else
                {
                    failed++;
                    AppLogger.Warn($"LibraryBuilderService: 无法为 {name} 提取到有效嵌入向量");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (builtSinceLastPublish > 0 || publishedCount == 0)
            {
                PublishSnapshotCheckpoint();
                builtSinceLastPublish = 0;
            }

            int totalInStore = isArtist ? _artistStore.Count : _characterStore.Count;

            progress?.Report(new LibraryBuildProgress(
                CurrentIndex: subDirs.Length,
                TotalCount: subDirs.Length,
                SkippedCount: skipped,
                BuiltCount: built,
                FailedCount: failed,
                CurrentItemName: string.Empty,
                Stage: $"完成！跳过 {skipped} / 重建+新增 {built} (失败 {failed})，共 {totalInStore} 个{(isArtist ? "画师" : "角色")}"));

            return new LibraryBuildResult(
                TotalItems: subDirs.Length,
                SkippedCount: skipped,
                BuiltCount: built,
                TotalInStore: totalInStore,
                Completed: true,
                Cancelled: false);
        }
        catch (OperationCanceledException)
        {
            if (request.CommitProgressOnCancel && builtSinceLastPublish > 0)
            {
                try
                {
                    AppLogger.Info($"LibraryBuilderService: 构建已取消，正在保存已完成的 {builtSinceLastPublish} 项增量进度...");
                    PublishSnapshotCheckpoint();
                    builtSinceLastPublish = 0;
                }
                catch (Exception saveEx)
                {
                    AppLogger.Warn($"LibraryBuilderService: 取消时保存断点进度失败，保留上一版本: {saveEx.Message}");
                }
            }
            else
            {
                AppLogger.Info("LibraryBuilderService: 构建已被取消，保留原有版本");
            }

            return new LibraryBuildResult(
                TotalItems: subDirs.Length,
                SkippedCount: skipped,
                BuiltCount: built,
                TotalInStore: isArtist ? _artistStore.Count : _characterStore.Count,
                Completed: false,
                Cancelled: true);
        }
        catch (Exception ex)
        {
            if (request.CommitProgressOnCancel && builtSinceLastPublish > 0)
            {
                try
                {
                    AppLogger.Info($"LibraryBuilderService: 构建异常中止，正在保存已完成的 {builtSinceLastPublish} 项增量进度...");
                    PublishSnapshotCheckpoint();
                    builtSinceLastPublish = 0;
                }
                catch (Exception saveEx)
                {
                    AppLogger.Warn($"LibraryBuilderService: 异常时保存断点进度失败: {saveEx.Message}");
                }
            }

            AppLogger.Error($"LibraryBuilderService: 构建发生异常: {ex.Message}，保留已提交版本");
            return new LibraryBuildResult(
                TotalItems: subDirs.Length,
                SkippedCount: skipped,
                BuiltCount: built,
                TotalInStore: isArtist ? _artistStore.Count : _characterStore.Count,
                Completed: false,
                Cancelled: false,
                ErrorMessage: ex.Message);
        }
    }

    private static async Task<List<float[]>> ExtractKaloscopeEmbeddingsWithFallbackAsync(
        IKaloscopeArtistService kaloscopeService,
        List<string> images,
        string itemName,
        int initialBatchSize,
        CancellationToken ct)
    {
        var result = new List<float[]>();
        int batchSize = Math.Clamp(initialBatchSize > 0 ? initialBatchSize : 4, 1, 8);
        int index = 0;

        while (index < images.Count)
        {
            ct.ThrowIfCancellationRequested();

            int actualBatchSize = Math.Min(batchSize, images.Count - index);
            var batch = images.Skip(index).Take(actualBatchSize).ToList();

            try
            {
                var inferResults = await kaloscopeService.InferBatchAsync(batch, ct);
                if (inferResults != null)
                {
                    foreach (var item in inferResults)
                    {
                        if (item?.StyleEmbedding256 is { Length: KaloscopeArtistConstants.EmbeddingDim })
                            result.Add(item.StyleEmbedding256);
                    }
                }

                index += actualBatchSize;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && IsOnnxMemoryException(ex))
            {
                AppLogger.Warn($"Kaloscope artist library batch memory pressure item={itemName} batch={actualBatchSize}: {ex.Message}");
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                if (actualBatchSize > 1)
                {
                    batchSize = Math.Max(1, actualBatchSize / 2);
                    continue;
                }

                try
                {
                    ct.ThrowIfCancellationRequested();
                    var single = await kaloscopeService.InferAsync(batch[0], ct);
                    if (single?.StyleEmbedding256 is { Length: KaloscopeArtistConstants.EmbeddingDim })
                        result.Add(single.StyleEmbedding256);
                }
                catch (Exception singleEx) when (singleEx is not OperationCanceledException)
                {
                    AppLogger.Warn($"Kaloscope artist library skipped image item={itemName} file={Path.GetFileName(batch[0])}: {singleEx.Message}");
                }

                index++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppLogger.Warn($"Kaloscope artist library batch failed item={itemName} batch={actualBatchSize}: {ex.Message}");

                if (actualBatchSize > 1)
                {
                    batchSize = 1;
                    continue;
                }

                try
                {
                    ct.ThrowIfCancellationRequested();
                    var single = await kaloscopeService.InferAsync(batch[0], ct);
                    if (single?.StyleEmbedding256 is { Length: KaloscopeArtistConstants.EmbeddingDim })
                        result.Add(single.StyleEmbedding256);
                }
                catch (Exception singleEx) when (singleEx is not OperationCanceledException)
                {
                    AppLogger.Warn($"Kaloscope artist library skipped image item={itemName} file={Path.GetFileName(batch[0])}: {singleEx.Message}");
                }

                index++;
            }
        }

        return result;
    }

    private static async Task<List<float[]>> ExtractEmbeddingsWithFallbackAsync(
        IImageEmbeddingExtractor extractor,
        List<string> images,
        string itemName,
        int initialBatchSize,
        CancellationToken ct)
    {
        var result = new List<float[]>();
        int batchSize = initialBatchSize > 0 ? initialBatchSize : 8;
        int index = 0;

        while (index < images.Count)
        {
            ct.ThrowIfCancellationRequested();

            var actualBatchSize = Math.Min(batchSize, images.Count - index);
            var batch = images.Skip(index).Take(actualBatchSize).ToList();

            try
            {
                var embs = await extractor.GetEmbeddingsBatchAsync(batch);
                if (embs != null && embs.Count > 0)
                {
                    result.AddRange(embs);
                }
                index += actualBatchSize;
            }
            catch (Exception ex) when (IsOnnxMemoryException(ex))
            {
                AppLogger.Warn($"Embedding library batch memory pressure item={itemName} batch={actualBatchSize}: {ex.Message}");
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                if (actualBatchSize > 1)
                {
                    batchSize = Math.Max(1, actualBatchSize / 2);
                    continue;
                }

                // 单张降级
                try
                {
                    ct.ThrowIfCancellationRequested();
                    var emb = await extractor.GetEmbeddingAsync(batch[0]);
                    if (emb != null)
                    {
                        result.Add(emb);
                    }
                }
                catch (Exception singleEx)
                {
                    AppLogger.Warn($"Embedding library skipped image item={itemName} file={Path.GetFileName(batch[0])}: {singleEx.Message}");
                }
                index++;
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Embedding library batch failed item={itemName} batch={actualBatchSize}: {ex.Message}");

                if (actualBatchSize > 1)
                {
                    batchSize = 1;
                    continue;
                }

                try
                {
                    ct.ThrowIfCancellationRequested();
                    var emb = await extractor.GetEmbeddingAsync(batch[0]);
                    if (emb != null)
                    {
                        result.Add(emb);
                    }
                }
                catch (Exception singleEx)
                {
                    AppLogger.Warn($"Embedding library skipped image item={itemName} file={Path.GetFileName(batch[0])}: {singleEx.Message}");
                }
                index++;
            }
        }

        return result;
    }

    private static bool IsOnnxMemoryException(Exception ex)
    {
        return (ex is Microsoft.ML.OnnxRuntime.OnnxRuntimeException || ex is OutOfMemoryException) &&
               (ex.Message.Contains("Available memory", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("AllocateRawInternal", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("BFCArena", StringComparison.OrdinalIgnoreCase) ||
                ex is OutOfMemoryException);
    }

    private (string ModelsDir, string StoreBaseDir) EnsureStoreDirectories(bool isArtist)
    {
        var modelsDir = Path.Combine(_thumbCache.CacheDirectory, "models");
        var storeBaseDir = Path.Combine(modelsDir, isArtist ? "artist_store" : "character_store");
        Directory.CreateDirectory(storeBaseDir);
        return (modelsDir, storeBaseDir);
    }

    private (Dictionary<string, float[]> Vectors, Dictionary<string, int> Counts, Dictionary<string, string> ArtistNames)
        InitializeWorkingBuffers(bool isArtist, int targetDim)
    {
        var tempVectors = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        var tempCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var tempArtistNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (isArtist)
        {
            var snap = _artistStore.CurrentSnapshot;
            if (snap.EmbeddingDim == targetDim)
            {
                foreach (var (k, v) in snap.Artists)
                {
                    if (v.Length != targetDim)
                        continue;

                    var copy = new float[v.Length];
                    Array.Copy(v, copy, v.Length);
                    tempVectors[k] = copy;
                }
                foreach (var (k, v) in snap.ImageCounts)
                {
                    if (!tempVectors.ContainsKey(k))
                        continue;

                    tempCounts[k] = v;
                    tempArtistNames[k] = _chineseLib.Lookup(k) ?? k;
                }
            }
            else if (snap.Artists.Count > 0)
            {
                AppLogger.Info($"LibraryBuilderService: 检测到旧版 {snap.EmbeddingDim} 维画师库，将全量重建为 {targetDim} 维");
            }
        }
        else
        {
            var snap = _characterStore.CurrentSnapshot;
            foreach (var (k, v) in snap.Characters)
            {
                var copy = new float[v.Length];
                Array.Copy(v, copy, v.Length);
                tempVectors[k] = copy;
            }
            foreach (var (k, v) in snap.ImageCounts)
            {
                if (tempVectors.ContainsKey(k))
                    tempCounts[k] = v;
            }
        }

        return (tempVectors, tempCounts, tempArtistNames);
    }

    private async Task<LibraryBuildResult> BuildEntriesInternalAsync(
        HybridLibraryBuildRequest request,
        bool isArtist,
        IProgress<LibraryBuildProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (_recognitionLibraryRepo == null)
        {
            return new LibraryBuildResult(
                TotalItems: 0,
                SkippedCount: 0,
                BuiltCount: 0,
                TotalInStore: isArtist ? _artistStore.Count : _characterStore.Count,
                Completed: false,
                Cancelled: false,
                ErrorMessage: "识别样本仓库服务不可用");
        }

        bool useKaloscope = isArtist && _kaloscopeArtistService != null;
        int targetDim = useKaloscope ? KaloscopeArtistConstants.EmbeddingDim : 1024;
        string modelKey = useKaloscope ? KaloscopeArtistConstants.ModelKey : "pixai";
        string modelVersion = useKaloscope ? KaloscopeArtistConstants.ModelVersion : "v0.9";

        var allSummaries = await _recognitionLibraryRepo
            .GetEntrySummariesAsync(request.Target, cancellationToken)
            .ConfigureAwait(false);

        List<RecognitionEntrySummary> targets;
        int skipped;
        if (request.EntryIds is { Count: > 0 } entryIds)
        {
            var requestedSet = entryIds.ToHashSet();
            targets = allSummaries
                .Where(s => requestedSet.Contains(s.Id) && s.DedupSampleCount > 0)
                .ToList();
            skipped = 0;
        }
        else
        {
            targets = allSummaries
                .Where(s => s.DedupSampleCount > 0 &&
                            (s.SyncState == RecognitionEntrySyncState.Pending ||
                             s.SyncState == RecognitionEntrySyncState.Changed))
                .ToList();
            skipped = allSummaries.Count(s => s.SyncState == RecognitionEntrySyncState.Synced);
        }

        if (targets.Count == 0)
        {
            int storeCount = isArtist ? _artistStore.Count : _characterStore.Count;
            progress?.Report(new LibraryBuildProgress(
                CurrentIndex: allSummaries.Count,
                TotalCount: allSummaries.Count,
                SkippedCount: skipped,
                BuiltCount: 0,
                FailedCount: 0,
                CurrentItemName: string.Empty,
                Stage: "全部有效条目均已是最新状态"));

            return new LibraryBuildResult(
                TotalItems: targets.Count,
                SkippedCount: skipped,
                BuiltCount: 0,
                TotalInStore: storeCount,
                Completed: true,
                Cancelled: false);
        }

        var (modelsDir, storeBaseDir) = EnsureStoreDirectories(isArtist);
        var (tempVectors, tempCounts, tempArtistNames) = InitializeWorkingBuffers(isArtist, targetDim);

        int built = 0;
        int failed = 0;
        int builtSinceLastPublish = 0;
        var pendingDbMarks = new List<(long EntryId, int SampleCount, string Signature, string ModelVersion)>();

        async Task CommitCheckpointAsync()
        {
            if (builtSinceLastPublish <= 0 && pendingDbMarks.Count == 0)
                return;

            PublishSnapshot(
                isArtist,
                useKaloscope,
                targetDim,
                modelsDir,
                storeBaseDir,
                tempVectors,
                tempCounts,
                tempArtistNames);

            if (pendingDbMarks.Count > 0)
            {
                await _recognitionLibraryRepo
                    .MarkEntriesBuiltAsync(pendingDbMarks, CancellationToken.None)
                    .ConfigureAwait(false);
                pendingDbMarks.Clear();
            }

            builtSinceLastPublish = 0;
        }

        try
        {
            for (int i = 0; i < targets.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var summary = targets[i];
                var detail = await _recognitionLibraryRepo
                    .GetEntryDetailAsync(summary.Id, cancellationToken)
                    .ConfigureAwait(false);

                if (detail == null || detail.ResolvedSamples.Count == 0)
                    continue;

                var paths = detail.ResolvedSamples.Select(s => s.FilePath).ToList();
                var actionLabel = detail.Summary.IsBuilt ? $"更新 {detail.Summary.Name}" : $"新增 {detail.Summary.Name}";
                progress?.Report(new LibraryBuildProgress(
                    CurrentIndex: i + 1,
                    TotalCount: targets.Count,
                    SkippedCount: skipped,
                    BuiltCount: built,
                    FailedCount: failed,
                    CurrentItemName: detail.Summary.Name,
                    Stage: $"处理中 ({i + 1}/{targets.Count}): {actionLabel} ({paths.Count} 张)"));

                var cachedMap = _embeddingRepo != null
                    ? await _embeddingRepo.GetReusableEmbeddingsByPathsAsync(
                        modelKey,
                        modelVersion,
                        paths,
                        cancellationToken).ConfigureAwait(false)
                    : new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);

                var missingPaths = new List<string>();
                var validEmbeddings = new List<float[]>();
                foreach (var p in paths)
                {
                    if (cachedMap.TryGetValue(p, out var cachedVec) && cachedVec.Length == targetDim)
                        validEmbeddings.Add(cachedVec);
                    else
                        missingPaths.Add(p);
                }

                if (missingPaths.Count > 0)
                {
                    var loadError = await EnsureModelLoadedAsync(useKaloscope, progress, cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(loadError))
                    {
                        await CommitCheckpointAsync().ConfigureAwait(false);
                        return new LibraryBuildResult(
                            TotalItems: targets.Count,
                            SkippedCount: skipped,
                            BuiltCount: built,
                            TotalInStore: isArtist ? _artistStore.Count : _characterStore.Count,
                            Completed: false,
                            Cancelled: false,
                            ErrorMessage: loadError);
                    }

                    var extracted = useKaloscope
                        ? await ExtractKaloscopeEmbeddingsWithFallbackAsync(
                            _kaloscopeArtistService!,
                            missingPaths,
                            detail.Summary.Name,
                            request.BatchSize,
                            cancellationToken).ConfigureAwait(false)
                        : await ExtractEmbeddingsWithFallbackAsync(
                            _embeddingExtractor,
                            missingPaths,
                            detail.Summary.Name,
                            request.BatchSize,
                            cancellationToken).ConfigureAwait(false);

                    foreach (var vec in extracted)
                    {
                        if (vec != null && vec.Length == targetDim)
                            validEmbeddings.Add(vec);
                    }
                }

                float[]? sumEmb = null;
                int valid = 0;
                foreach (var emb in validEmbeddings)
                {
                    if (emb.Length != targetDim)
                        continue;

                    var normalized = new float[targetDim];
                    Array.Copy(emb, normalized, targetDim);
                    if (useKaloscope)
                        EmbeddingMath.Normalize(normalized);

                    sumEmb ??= new float[targetDim];
                    for (int j = 0; j < targetDim; j++)
                        sumEmb[j] += normalized[j];
                    valid++;
                }

                if (sumEmb != null && valid > 0)
                {
                    for (int j = 0; j < sumEmb.Length; j++)
                        sumEmb[j] /= valid;
                    if (useKaloscope)
                        EmbeddingMath.Normalize(sumEmb);

                    tempVectors[detail.Summary.Name] = sumEmb;
                    tempCounts[detail.Summary.Name] = valid;
                    if (isArtist)
                        tempArtistNames[detail.Summary.Name] = detail.Summary.Name;

                    pendingDbMarks.Add((detail.Summary.Id, valid, detail.Summary.CurrentSignature, modelVersion));
                    built++;
                    builtSinceLastPublish++;

                    if (request.CheckpointInterval > 0 && builtSinceLastPublish >= request.CheckpointInterval)
                        await CommitCheckpointAsync().ConfigureAwait(false);
                }
                else
                {
                    failed++;
                    AppLogger.Warn($"LibraryBuilderService: 无法为 {detail.Summary.Name} 提取到有效嵌入向量");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            await CommitCheckpointAsync().ConfigureAwait(false);

            int finalCount = isArtist ? _artistStore.Count : _characterStore.Count;
            progress?.Report(new LibraryBuildProgress(
                CurrentIndex: targets.Count,
                TotalCount: targets.Count,
                SkippedCount: skipped,
                BuiltCount: built,
                FailedCount: failed,
                CurrentItemName: string.Empty,
                Stage: $"完成！跳过 {skipped} / 新增+更新 {built} (失败 {failed})，共 {finalCount} 项"));

            return new LibraryBuildResult(
                TotalItems: targets.Count,
                SkippedCount: skipped,
                BuiltCount: built,
                TotalInStore: finalCount,
                Completed: true,
                Cancelled: false);
        }
        catch (OperationCanceledException)
        {
            if (request.CommitProgressOnCancel && builtSinceLastPublish > 0)
            {
                try
                {
                    await CommitCheckpointAsync().ConfigureAwait(false);
                }
                catch (Exception saveEx)
                {
                    AppLogger.Warn($"LibraryBuilderService: 取消时保存断点进度失败: {saveEx.Message}");
                }
            }

            return new LibraryBuildResult(
                TotalItems: targets.Count,
                SkippedCount: skipped,
                BuiltCount: built,
                TotalInStore: isArtist ? _artistStore.Count : _characterStore.Count,
                Completed: false,
                Cancelled: true);
        }
        catch (Exception ex)
        {
            if (request.CommitProgressOnCancel && builtSinceLastPublish > 0)
            {
                try
                {
                    await CommitCheckpointAsync().ConfigureAwait(false);
                }
                catch (Exception saveEx)
                {
                    AppLogger.Warn($"LibraryBuilderService: 异常时保存断点进度失败: {saveEx.Message}");
                }
            }

            AppLogger.Error($"LibraryBuilderService: 混合建库发生异常: {ex.Message}");
            return new LibraryBuildResult(
                TotalItems: targets.Count,
                SkippedCount: skipped,
                BuiltCount: built,
                TotalInStore: isArtist ? _artistStore.Count : _characterStore.Count,
                Completed: false,
                Cancelled: false,
                ErrorMessage: ex.Message);
        }
    }

    private async Task<string?> EnsureModelLoadedAsync(
        bool useKaloscope,
        IProgress<LibraryBuildProgress>? progress,
        CancellationToken ct)
    {
        if (useKaloscope)
        {
            if (!_kaloscopeArtistService!.IsAvailable)
                return "Kaloscope 3.0 模型未找到（请将 kaloscope3_v1_fp16.onnx 放入缓存目录的 models/kaloscope3/ 下）";

            if (!_kaloscopeArtistService.IsModelLoaded)
            {
                progress?.Report(new LibraryBuildProgress(0, 0, 0, 0, 0, string.Empty, "正在按需加载 Kaloscope 3.0 模型..."));
                try
                {
                    await _kaloscopeArtistService.EnsureLoadedAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    return $"Kaloscope 3.0 模型加载失败: {ex.Message}";
                }
            }
            return null;
        }

        if (!_embeddingExtractor.IsModelLoaded)
        {
            var pixaiModelsDir = Path.Combine(_storagePaths?.PretrainedModelsDirectory ?? Path.Combine(_thumbCache.CacheDirectory, "models"), "pixai");
            try
            {
                progress?.Report(new LibraryBuildProgress(0, 0, 0, 0, 0, string.Empty, "正在按需加载 PixAI 模型..."));
                await _embeddingExtractor.LoadModelAsync(pixaiModelsDir, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLogger.Warn($"LibraryBuilderService: 自动加载打标模型失败: {ex.Message}");
            }
        }

        return _embeddingExtractor.IsModelLoaded ? null : "打标模型未加载";
    }

    private void PublishSnapshot(
        bool isArtist,
        bool useKaloscope,
        int targetDim,
        string modelsDir,
        string storeBaseDir,
        Dictionary<string, float[]> tempVectors,
        Dictionary<string, int> tempCounts,
        Dictionary<string, string> tempArtistNames)
    {
        static void CleanupVersionDir(string versionDir)
        {
            try
            {
                if (Directory.Exists(versionDir))
                    Directory.Delete(versionDir, recursive: true);
            }
            catch { }
        }

        var versionId = $"v_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid():N}";
        var versionDir = Path.Combine(storeBaseDir, versionId);
        Directory.CreateDirectory(versionDir);

        var targetFile = isArtist
            ? Path.Combine(versionDir, "artist_embeddings.bin")
            : Path.Combine(versionDir, "character_embeddings.bin");
        var targetNamesFile = isArtist ? Path.Combine(versionDir, "artist_names.txt") : null;
        var manifestFile = Path.Combine(versionDir, "manifest.json");

        try
        {
            IReadOnlyDictionary<string, RecognitionEntryRuntimeProfile> entryProfiles = isArtist
                ? _artistStore.CurrentSnapshot.EntryProfiles
                : _characterStore.CurrentSnapshot.EntryProfiles;
            if (_calibrationService != null)
                entryProfiles = _calibrationService.RebuildFeedbackSnapshotAsync(
                    isArtist ? LibraryBuildTarget.Artist : LibraryBuildTarget.Character,
                    tempVectors, targetDim, isArtist ? 0.62 : 0.35, versionDir, modelsDir).GetAwaiter().GetResult();

            if (isArtist)
            {
                var snapToSave = new ArtistStoreSnapshot(versionId, tempVectors, tempCounts, targetDim, entryProfiles);
                ArtistEmbeddingStore.SaveSnapshotToFile(snapToSave, targetFile);
                var lines = tempArtistNames.Select(kv => $"{kv.Key}={kv.Value}");
                File.WriteAllLines(targetNamesFile!, lines);
            }
            else
            {
                var snapToSave = new CharacterStoreSnapshot(versionId, tempVectors, tempCounts, targetDim, entryProfiles);
                CharacterEmbeddingStore.SaveSnapshotToFile(snapToSave, targetFile);
            }

            object manifestObj = useKaloscope
                ? new
                {
                    VersionId = versionId,
                    Target = "Artist",
                    Count = tempVectors.Count,
                    EmbeddingDim = targetDim,
                    ModelKey = KaloscopeArtistConstants.ModelKey,
                    ModelVersion = KaloscopeArtistConstants.ModelVersion,
                    CreatedAtUtc = DateTime.UtcNow.ToString("o")
                }
                : new
                {
                    VersionId = versionId,
                    Target = isArtist ? "Artist" : "Character",
                    Count = tempVectors.Count,
                    EmbeddingDim = targetDim,
                    CreatedAtUtc = DateTime.UtcNow.ToString("o")
                };
            File.WriteAllText(manifestFile, JsonSerializer.Serialize(manifestObj, new JsonSerializerOptions { WriteIndented = true }));

            if (!File.Exists(targetFile) || new FileInfo(targetFile).Length == 0)
                throw new InvalidDataException("生成向量文件为空或不存在");

            if (isArtist && (!File.Exists(targetNamesFile!) || new FileInfo(targetNamesFile!).Length == 0 && tempVectors.Count > 0))
                throw new InvalidDataException("生成画师名称映射文件异常");

            ArtistStoreSnapshot? candidateArtistSnap = null;
            CharacterStoreSnapshot? candidateCharSnap = null;

            if (isArtist)
            {
                candidateArtistSnap = ArtistEmbeddingStore.LoadSnapshotFromFile(targetFile, versionId);
                if (candidateArtistSnap.Artists.Count != tempVectors.Count || candidateArtistSnap.EmbeddingDim != targetDim)
                    throw new InvalidDataException($"画师快照校验失败: count={candidateArtistSnap.Artists.Count}/{tempVectors.Count} dim={candidateArtistSnap.EmbeddingDim}/{targetDim}");
            }
            else
            {
                candidateCharSnap = CharacterEmbeddingStore.LoadSnapshotFromFile(targetFile, versionId);
                if (candidateCharSnap.Characters.Count != tempVectors.Count || candidateCharSnap.EmbeddingDim != targetDim)
                    throw new InvalidDataException($"角色快照校验失败: count={candidateCharSnap.Characters.Count}/{tempVectors.Count}");
            }

            var pointerFile = Path.Combine(storeBaseDir, "current.version");
            var tempPointer = Path.Combine(storeBaseDir, $"current.version.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tempPointer, versionId);
            File.Move(tempPointer, pointerFile, overwrite: true);

            try
            {
                var legacyBin = isArtist
                    ? Path.Combine(modelsDir, "artist_embeddings.bin")
                    : Path.Combine(modelsDir, "character_embeddings.bin");
                var legacyTmp = $"{legacyBin}.{Guid.NewGuid():N}.tmp";
                File.Copy(targetFile, legacyTmp, overwrite: true);
                File.Move(legacyTmp, legacyBin, overwrite: true);

                if (isArtist && targetNamesFile != null)
                {
                    var legacyNames = Path.Combine(modelsDir, "artist_names.txt");
                    var legacyNamesTmp = $"{legacyNames}.{Guid.NewGuid():N}.tmp";
                    File.Copy(targetNamesFile, legacyNamesTmp, overwrite: true);
                    File.Move(legacyNamesTmp, legacyNames, overwrite: true);
                }
            }
            catch (Exception legacyEx)
            {
                AppLogger.Warn($"同步向后兼容文件警告: {legacyEx.Message}");
            }

            if (isArtist)
            {
                _artistStore.SwapSnapshot(candidateArtistSnap!);
                _chineseLib.ReplaceArtistNames(new Dictionary<string, string>(tempArtistNames, StringComparer.OrdinalIgnoreCase));
            }
            else
            {
                _characterStore.SwapSnapshot(candidateCharSnap!);
            }

            try
            {
                var oldVersionDirs = Directory.GetDirectories(storeBaseDir, "v_*")
                    .Where(d => !string.Equals(d, versionDir, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(d => Directory.GetCreationTimeUtc(d))
                    .Skip(1)
                    .ToList();

                foreach (var oldDir in oldVersionDirs)
                {
                    try { Directory.Delete(oldDir, recursive: true); } catch { }
                }
            }
            catch { }
        }
        catch
        {
            CleanupVersionDir(versionDir);
            throw;
        }
    }
}
