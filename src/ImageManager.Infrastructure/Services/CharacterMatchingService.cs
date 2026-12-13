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
using ImageManager.Infrastructure.Recognition;

namespace ImageManager.Infrastructure.Services;

/// <summary>
/// 后台角色比对服务：扫描指定目录下图片，查询已有向量并在后台批量比对角色库，将匹配结果写入标签。
/// </summary>
public class CharacterMatchingService : ICharacterMatchingService
{
    private static readonly long ProgressIntervalTicks = Stopwatch.Frequency * 150 / 1000;

    private readonly IImageMetaRepository _metaRepo;
    private readonly IImageEmbeddingRepository _embeddingRepo;
    private readonly CharacterEmbeddingStore _characterStore;
    private readonly CharacterEmbeddingTagSyncRepository? _tagSyncRepo;

    public CharacterMatchingService(
        IImageMetaRepository metaRepo,
        IImageEmbeddingRepository embeddingRepo,
        CharacterEmbeddingStore characterStore,
        CharacterEmbeddingTagSyncRepository? tagSyncRepo = null)
    {
        _metaRepo = metaRepo ?? throw new ArgumentNullException(nameof(metaRepo));
        _embeddingRepo = embeddingRepo ?? throw new ArgumentNullException(nameof(embeddingRepo));
        _characterStore = characterStore ?? throw new ArgumentNullException(nameof(characterStore));
        _tagSyncRepo = tagSyncRepo;
    }

    public Task<CharacterMatchResult> MatchCharactersAsync(
        CharacterMatchRequest request,
        IProgress<CharacterMatchProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(async () =>
        {
            bool isGlobalRematch = string.IsNullOrWhiteSpace(request.FolderPath);
            if (!isGlobalRematch && !Directory.Exists(request.FolderPath))
            {
                return new CharacterMatchResult(
                    TotalImages: 0,
                    WithEmbeddings: 0,
                    MissingEmbeddings: 0,
                    MatchedCount: 0,
                    WrittenTagsCount: 0,
                    Completed: true,
                    Cancelled: false);
            }

            // 若角色库为空，返回错误结果
            if (_characterStore.Count == 0)
            {
                return new CharacterMatchResult(
                    TotalImages: 0,
                    WithEmbeddings: 0,
                    MissingEmbeddings: 0,
                    MatchedCount: 0,
                    WrittenTagsCount: 0,
                    Completed: false,
                    Cancelled: false,
                    ErrorMessage: "角色 Embedding 库为空，请先构建角色库");
            }

            int totalImages;
            List<ImageEmbeddingRecord> embeddings;
            if (isGlobalRematch)
            {
                embeddings = await _embeddingRepo.GetAllByModelAsync("pixai", "v0.9", cancellationToken);
                totalImages = embeddings.Count;
            }
            else
            {
                // 1. 递归或非递归扫描 request.FolderPath 下图片文件
                var searchOption = request.Recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                List<string> imageFiles;
                try
                {
                    imageFiles = Directory.EnumerateFiles(request.FolderPath!, "*.*", searchOption)
                        .Where(FileTypeConstants.IsImageFile)
                        .ToList();
                }
                catch (Exception ex)
                {
                    AppLogger.Warn($"CharacterMatchingService: 扫描目录失败: {ex.Message}");
                    return new CharacterMatchResult(
                        TotalImages: 0,
                        WithEmbeddings: 0,
                        MissingEmbeddings: 0,
                        MatchedCount: 0,
                        WrittenTagsCount: 0,
                        Completed: false,
                        Cancelled: false,
                        ErrorMessage: ex.Message);
                }

                totalImages = imageFiles.Count;
                if (totalImages == 0)
                {
                    return new CharacterMatchResult(
                        TotalImages: 0,
                        WithEmbeddings: 0,
                        MissingEmbeddings: 0,
                        MatchedCount: 0,
                        WrittenTagsCount: 0,
                        Completed: true,
                        Cancelled: false);
                }

                // 3. 查询已有 embedding 并过滤出匹配的图片
                var allEmbeddings = await _embeddingRepo.GetByFolderPrefixAsync(request.FolderPath!, "pixai", "v0.9");
                var imageFileSet = new HashSet<string>(imageFiles, StringComparer.OrdinalIgnoreCase);
                embeddings = allEmbeddings.Where(e => imageFileSet.Contains(e.FilePath)).ToList();
            }

            // 4. 计算 missing 数量
            int withEmbeddings = embeddings.Count;
            int missing = Math.Max(0, totalImages - withEmbeddings);

            if (embeddings.Count == 0)
            {
                progress?.Report(new CharacterMatchProgress(
                    ProcessedCount: 0,
                    TotalCount: totalImages,
                    MatchedCount: 0,
                    MissingVectorCount: missing,
                    WrittenTagsCount: 0,
                    Stage: "未找到任何已有 Embedding 向量"));

                return new CharacterMatchResult(
                    TotalImages: totalImages,
                    WithEmbeddings: 0,
                    MissingEmbeddings: missing,
                    MatchedCount: 0,
                    WrittenTagsCount: 0,
                    Completed: true,
                    Cancelled: false);
            }

            // 5. 分批比对与写入（同步清理已失效的 CharacterEmbedding 自动标签，保留手动标签）
            int batchSize = request.BatchSize > 0 ? request.BatchSize : 1000;
            int matchedCount = 0;
            int writtenTags = 0;
            int processedCount = 0;
            var pendingLegacy = new List<(long ImageMetaId, string TagName, long SourceRevision)>();
            var pendingReplacements = new List<CharacterImageTagReplacement>();
            long lastReportTicks = 0;

            progress?.Report(new CharacterMatchProgress(
                ProcessedCount: 0,
                TotalCount: totalImages,
                MatchedCount: 0,
                MissingVectorCount: missing,
                WrittenTagsCount: 0,
                Stage: "开始比对角色..."));
            lastReportTicks = Stopwatch.GetTimestamp();

            try
            {
                for (int i = 0; i < embeddings.Count; i++)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return new CharacterMatchResult(
                            TotalImages: totalImages,
                            WithEmbeddings: withEmbeddings,
                            MissingEmbeddings: missing,
                            MatchedCount: matchedCount,
                            WrittenTagsCount: writtenTags,
                            Completed: false,
                            Cancelled: true);
                    }

                    var item = embeddings[i];
                    var matches = _characterStore.SearchTop(item.Embedding, request.MatchThreshold, request.MaxMatchesPerImage);
                    if (matches.Count > 0)
                        matchedCount++;

                    if (_tagSyncRepo != null)
                    {
                        var matchedNames = matches.Count > 0
                            ? matches.Select(m => m.CharacterName).ToArray()
                            : Array.Empty<string>();
                        pendingReplacements.Add(new CharacterImageTagReplacement(
                            item.ImageMetaId,
                            item.SourceRevision,
                            matchedNames));
                    }
                    else if (matches.Count > 0)
                    {
                        foreach (var match in matches)
                            pendingLegacy.Add((item.ImageMetaId, match.CharacterName, item.SourceRevision));
                    }

                    processedCount++;

                    // 批满时提交数据库写入
                    int pendingCount = _tagSyncRepo != null ? pendingReplacements.Count : pendingLegacy.Count;
                    if (pendingCount >= batchSize)
                    {
                        if (_tagSyncRepo != null)
                        {
                            var (written, _) = await _tagSyncRepo
                                .ReplaceCharacterEmbeddingTagsBatchAsync(pendingReplacements, cancellationToken)
                                .ConfigureAwait(false);
                            writtenTags += written;
                            pendingReplacements.Clear();
                        }
                        else
                        {
                            var written = await _embeddingRepo.AddCharacterEmbeddingTagsAsync(pendingLegacy, "CharacterEmbedding");
                            writtenTags += written;
                            pendingLegacy.Clear();
                        }

                        lastReportTicks = Stopwatch.GetTimestamp();
                        progress?.Report(new CharacterMatchProgress(
                            ProcessedCount: processedCount,
                            TotalCount: totalImages,
                            MatchedCount: matchedCount,
                            MissingVectorCount: missing,
                            WrittenTagsCount: writtenTags,
                            Stage: $"已刷新角色标签批次 ({processedCount}/{withEmbeddings})"));
                    }
                    else
                    {
                        var now = Stopwatch.GetTimestamp();
                        if (now - lastReportTicks >= ProgressIntervalTicks || processedCount == embeddings.Count)
                        {
                            lastReportTicks = now;
                            progress?.Report(new CharacterMatchProgress(
                                ProcessedCount: processedCount,
                                TotalCount: totalImages,
                                MatchedCount: matchedCount,
                                MissingVectorCount: missing,
                                WrittenTagsCount: writtenTags,
                                Stage: $"正在比对角色 ({processedCount}/{withEmbeddings})"));
                        }
                    }
                }

                // 提交剩余待写入标签
                if ((_tagSyncRepo != null && pendingReplacements.Count > 0) ||
                    (_tagSyncRepo == null && pendingLegacy.Count > 0))
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return new CharacterMatchResult(
                            TotalImages: totalImages,
                            WithEmbeddings: withEmbeddings,
                            MissingEmbeddings: missing,
                            MatchedCount: matchedCount,
                            WrittenTagsCount: writtenTags,
                            Completed: false,
                            Cancelled: true);
                    }

                    if (_tagSyncRepo != null)
                    {
                        var (written, _) = await _tagSyncRepo
                            .ReplaceCharacterEmbeddingTagsBatchAsync(pendingReplacements, cancellationToken)
                            .ConfigureAwait(false);
                        writtenTags += written;
                        pendingReplacements.Clear();
                    }
                    else
                    {
                        var written = await _embeddingRepo.AddCharacterEmbeddingTagsAsync(pendingLegacy, "CharacterEmbedding");
                        writtenTags += written;
                        pendingLegacy.Clear();
                    }
                }

                progress?.Report(new CharacterMatchProgress(
                    ProcessedCount: processedCount,
                    TotalCount: totalImages,
                    MatchedCount: matchedCount,
                    MissingVectorCount: missing,
                    WrittenTagsCount: writtenTags,
                    Stage: "角色比对完成"));

                return new CharacterMatchResult(
                    TotalImages: totalImages,
                    WithEmbeddings: withEmbeddings,
                    MissingEmbeddings: missing,
                    MatchedCount: matchedCount,
                    WrittenTagsCount: writtenTags,
                    Completed: true,
                    Cancelled: false);
            }
            catch (OperationCanceledException)
            {
                return new CharacterMatchResult(
                    TotalImages: totalImages,
                    WithEmbeddings: withEmbeddings,
                    MissingEmbeddings: missing,
                    MatchedCount: matchedCount,
                    WrittenTagsCount: writtenTags,
                    Completed: false,
                    Cancelled: true);
            }
            catch (Exception ex)
            {
                AppLogger.Error($"CharacterMatchingService: 比对发生异常: {ex.Message}");
                return new CharacterMatchResult(
                    TotalImages: totalImages,
                    WithEmbeddings: withEmbeddings,
                    MissingEmbeddings: missing,
                    MatchedCount: matchedCount,
                    WrittenTagsCount: writtenTags,
                    Completed: false,
                    Cancelled: false,
                    ErrorMessage: ex.Message);
            }
        }, cancellationToken);
    }
}
