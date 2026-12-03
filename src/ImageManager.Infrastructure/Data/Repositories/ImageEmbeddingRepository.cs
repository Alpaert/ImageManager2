using Dapper;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data.Helpers;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Data.Repositories;

public sealed class ImageEmbeddingRepository : IImageEmbeddingRepository
{
    private readonly IDbContextFactory _dbFactory;
    private readonly ICharacterTagSuppressionRepository _suppressionRepo;
    private readonly IArtistTagSuppressionRepository? _artistSuppressionRepo;

    public ImageEmbeddingRepository(
        IDbContextFactory dbFactory,
        ICharacterTagSuppressionRepository suppressionRepo,
        IArtistTagSuppressionRepository? artistSuppressionRepo = null)
    {
        _dbFactory = dbFactory;
        _suppressionRepo = suppressionRepo;
        _artistSuppressionRepo = artistSuppressionRepo;
    }

    public async Task UpsertBatchAsync(
        IReadOnlyList<ImageEmbeddingWrite> embeddings,
        string modelKey,
        string modelVersion)
    {
        if (embeddings.Count == 0) return;

        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction();
        var now = DateTime.UtcNow;

        foreach (var item in embeddings)
        {
            if (item.Embedding.Length == 0)
                continue;

            await conn.ExecuteAsync(@"
                INSERT INTO ImageEmbedding
                    (ImageMetaId, ModelKey, ModelVersion, EmbeddingDim, EmbeddingBlob, FileHash, UpdatedAt)
                SELECT Id, @ModelKey, @ModelVersion, @EmbeddingDim, @EmbeddingBlob, @FileHash, @UpdatedAt
                FROM ImageMeta WHERE Id=@ImageMetaId AND SourceRevision=@SourceRevision
                ON CONFLICT(ImageMetaId, ModelKey, ModelVersion) DO UPDATE SET
                    EmbeddingDim = excluded.EmbeddingDim,
                    EmbeddingBlob = excluded.EmbeddingBlob,
                    FileHash = excluded.FileHash,
                    UpdatedAt = excluded.UpdatedAt",
                new
                {
                    item.ImageMetaId,
                    item.SourceRevision,
                    ModelKey = modelKey,
                    ModelVersion = modelVersion,
                    EmbeddingDim = item.Embedding.Length,
                    EmbeddingBlob = ToBytes(item.Embedding),
                    item.FileHash,
                    UpdatedAt = now
                },
                txn);
        }

        txn.Commit();
    }

    public Task UpsertAsync(
        long imageMetaId,
        string? fileHash,
        float[] embedding,
        string modelKey,
        string modelVersion,
        long sourceRevision = 0)
    {
        return UpsertBatchAsync(
            new[] { new ImageEmbeddingWrite(imageMetaId, fileHash, embedding, sourceRevision) },
            modelKey,
            modelVersion);
    }

    public async Task UpsertSearchBatchAsync(
        IReadOnlyList<SearchEmbeddingWrite> embeddings,
        string modelKey,
        string modelVersion)
    {
        if (embeddings.Count == 0) return;

        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction();
        var now = DateTime.UtcNow;

        foreach (var item in embeddings)
        {
            if (item.Embedding.Length == 0)
                continue;

            await conn.ExecuteAsync(@"
                INSERT INTO ImageEmbedding
                    (ImageMetaId, ModelKey, ModelVersion, EmbeddingDim, EmbeddingBlob,
                     SourceFileSize, SourceLastWriteTicks, UpdatedAt)
                SELECT Id, @ModelKey, @ModelVersion, @EmbeddingDim, @EmbeddingBlob,
                       @SourceFileSize, @SourceLastWriteTicks, @UpdatedAt
                FROM ImageMeta WHERE Id=@ImageMetaId AND SourceRevision=@SourceRevision
                    AND FileSize=@SourceFileSize AND LastWriteTicks=@SourceLastWriteTicks
                ON CONFLICT(ImageMetaId, ModelKey, ModelVersion) DO UPDATE SET
                    EmbeddingDim = excluded.EmbeddingDim,
                    EmbeddingBlob = excluded.EmbeddingBlob,
                    SourceFileSize = excluded.SourceFileSize,
                    SourceLastWriteTicks = excluded.SourceLastWriteTicks,
                    UpdatedAt = excluded.UpdatedAt",
                new
                {
                    item.ImageMetaId,
                    item.SourceRevision,
                    ModelKey = modelKey,
                    ModelVersion = modelVersion,
                    EmbeddingDim = item.Embedding.Length,
                    EmbeddingBlob = ToBytes(item.Embedding),
                    item.SourceFileSize,
                    item.SourceLastWriteTicks,
                    UpdatedAt = now
                },
                txn);
        }

        txn.Commit();
    }

    public async Task<List<ImageEmbeddingRecord>> GetValidSearchEmbeddingsByPathsAsync(
        string modelKey,
        string modelVersion,
        IReadOnlyCollection<string> filePaths,
        CancellationToken ct = default)
    {
        if (filePaths.Count == 0)
            return [];

        var distinctPaths = filePaths
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinctPaths.Count == 0)
            return [];

        using var conn = _dbFactory.CreateConnection();
        var result = new List<ImageEmbeddingRecord>();
        foreach (var chunk in distinctPaths.Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            // Drive the lookup from the candidate paths. A model-first join
            // scans that model's whole index again for every 500 paths.
            var command = new CommandDefinition(@"
                SELECT ie.ImageMetaId, im.FilePath, ie.FileHash, ie.EmbeddingDim, ie.EmbeddingBlob,
                       ie.SourceFileSize, ie.SourceLastWriteTicks, im.SourceRevision
                FROM ImageMeta im
                CROSS JOIN ImageEmbedding ie ON ie.ImageMetaId = im.Id
                WHERE ie.ModelKey = @ModelKey
                  AND ie.ModelVersion = @ModelVersion
                  AND ie.SourceFileSize = im.FileSize
                  AND ie.SourceLastWriteTicks = im.LastWriteTicks
                  AND (@ModelKey <> 'sscd' OR ie.FileHash IS im.FileHash COLLATE NOCASE)
                  AND im.FilePath COLLATE NOCASE IN @FilePaths",
                new { ModelKey = modelKey, ModelVersion = modelVersion, FilePaths = chunk },
                cancellationToken: ct);
            var rows = await conn.QueryAsync<(
                long ImageMetaId,
                string FilePath,
                string? FileHash,
                int EmbeddingDim,
                byte[] EmbeddingBlob,
                long SourceFileSize,
                long SourceLastWriteTicks,
                long SourceRevision)>(command);

            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                var embedding = FromBytes(row.EmbeddingBlob, row.EmbeddingDim);
                if (embedding.Length > 0)
                    result.Add(new ImageEmbeddingRecord(row.ImageMetaId, row.FilePath, row.FileHash, embedding,
                        row.SourceFileSize, row.SourceLastWriteTicks, row.SourceRevision));
            }
        }

        return result;
    }

    public async Task<List<SearchIndexCandidate>> GetSearchIndexCandidatesAsync(VectorIndexScope scope)
    {
        using var conn = _dbFactory.CreateConnection();
        var sql = @"
            SELECT Id AS ImageMetaId, FilePath, FileSize, LastWriteTicks, SourceRevision
            FROM ImageMeta
            WHERE FilePath IS NOT NULL";
        object parameters = new { };
        if (!scope.IsAll)
        {
            var (predicate, paramObj) = SqlPathHelper.CreateFolderPredicate("FilePath", scope.FolderPath!, scope.IncludeSubfolders);
            sql += $" AND {predicate}";
            parameters = paramObj;
        }
        sql += " ORDER BY Id";
        var rows = await conn.QueryAsync<SearchIndexCandidate>(sql, parameters);
        return rows.ToList();
    }

    public Task<List<ImageEmbeddingRecord>> GetReusablePixaiEmbeddingsByPathsAsync(
        IReadOnlyCollection<string> paths, CancellationToken ct = default) =>
        ReadPixaiSearchEmbeddingsAsync(paths, checkFileState: true, ct);

    internal Task<List<ImageEmbeddingRecord>> GetPixaiSearchEmbeddingsByPathsAsync(
        IReadOnlyCollection<string> paths, CancellationToken ct) =>
        ReadPixaiSearchEmbeddingsAsync(paths, checkFileState: false, ct);

    private async Task<List<ImageEmbeddingRecord>> ReadPixaiSearchEmbeddingsAsync(
        IReadOnlyCollection<string> paths, bool checkFileState, CancellationToken ct)
    {
        var result = new List<ImageEmbeddingRecord>();
        using var conn = _dbFactory.CreateConnection();
        foreach (var chunk in paths.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            // Keep the same path-first lookup for legacy PixAI vectors.
            var rows = await conn.QueryAsync<PixaiSearchRow>(new CommandDefinition("""
                SELECT im.Id AS ImageMetaId, im.FilePath, im.FileHash, im.FileSize, im.LastWriteTicks,
                       ie.EmbeddingBlob, im.SourceRevision
                FROM ImageMeta im
                CROSS JOIN ImageEmbedding ie ON ie.ImageMetaId = im.Id
                WHERE ie.ModelKey = 'pixai' AND ie.ModelVersion = 'v0.9'
                  AND ie.EmbeddingDim = 1024 AND length(ie.EmbeddingBlob) = 4096
                  AND im.FilePath COLLATE NOCASE IN @Paths
                  AND (ie.FileHash IS NULL OR ie.FileHash = im.FileHash COLLATE NOCASE)
                  AND ((ie.SourceFileSize IS NULL AND ie.SourceLastWriteTicks IS NULL)
                       OR (ie.SourceFileSize = im.FileSize AND ie.SourceLastWriteTicks = im.LastWriteTicks))
                """, new { Paths = chunk }, cancellationToken: ct));
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                // Older PixAI rows may lack a fingerprint. Their current file must
                // match ImageMeta, but that cannot certify the historical encoding.
                if (checkFileState && !MatchesSearchFileState(row.FilePath, row.FileSize, row.LastWriteTicks))
                    continue;

                result.Add(new ImageEmbeddingRecord(row.ImageMetaId, row.FilePath, row.FileHash,
                    FromBytes(row.EmbeddingBlob, 1024), row.FileSize, row.LastWriteTicks, row.SourceRevision));
            }
        }
        return result;
    }

    internal static bool MatchesSearchFileState(string path, long length, long ticks)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists && file.Length == length && file.LastWriteTimeUtc.Ticks == ticks;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private sealed record PixaiSearchRow(
        long ImageMetaId, string FilePath, string? FileHash, long FileSize,
        long LastWriteTicks, byte[] EmbeddingBlob, long SourceRevision);

    public async Task<int> GetValidSearchEmbeddingCountAsync(
        string modelKey,
        string modelVersion)
    {
        using var conn = _dbFactory.CreateConnection();
        return await conn.ExecuteScalarAsync<int>(@"
            SELECT COUNT(*)
            FROM ImageEmbedding ie
            INNER JOIN ImageMeta im ON im.Id = ie.ImageMetaId
            WHERE ie.ModelKey = @ModelKey
              AND ie.ModelVersion = @ModelVersion
              AND ie.SourceFileSize = im.FileSize
              AND ie.SourceLastWriteTicks = im.LastWriteTicks",
            new { ModelKey = modelKey, ModelVersion = modelVersion });
    }

    public async Task<HashSet<long>> GetValidSearchEmbeddingIdsAsync(
        string modelKey,
        string modelVersion)
    {
        using var conn = _dbFactory.CreateConnection();
        var rows = await conn.QueryAsync<long>(@"
            SELECT ie.ImageMetaId
            FROM ImageEmbedding ie
            INNER JOIN ImageMeta im ON im.Id = ie.ImageMetaId
            WHERE ie.ModelKey = @ModelKey
              AND ie.ModelVersion = @ModelVersion
              AND ie.SourceFileSize = im.FileSize
              AND ie.SourceLastWriteTicks = im.LastWriteTicks",
            new { ModelKey = modelKey, ModelVersion = modelVersion });
        return rows.ToHashSet();
    }

    public async Task DeleteModelAsync(string modelKey, string modelVersion)
    {
        using var conn = _dbFactory.CreateConnection();
        await conn.ExecuteAsync(@"
            DELETE FROM ImageEmbedding
            WHERE ModelKey = @ModelKey AND ModelVersion = @ModelVersion",
            new { ModelKey = modelKey, ModelVersion = modelVersion });
    }

    public async Task DeleteModelForImagesAsync(
        string modelKey,
        string modelVersion,
        IReadOnlyCollection<long> imageMetaIds)
    {
        if (imageMetaIds.Count == 0)
            return;

        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction();
        foreach (var chunk in imageMetaIds.Chunk(500))
        {
            await conn.ExecuteAsync(@"
                DELETE FROM ImageEmbedding
                WHERE ModelKey = @ModelKey
                  AND ModelVersion = @ModelVersion
                  AND ImageMetaId IN @ImageMetaIds",
                new { ModelKey = modelKey, ModelVersion = modelVersion, ImageMetaIds = chunk },
                txn);
        }
        txn.Commit();
    }

    public async Task<List<ImageEmbeddingRecord>> GetByFolderPrefixAsync(
        string folderPath,
        string modelKey,
        string modelVersion)
    {
        using var conn = _dbFactory.CreateConnection();
        var normalized = SqlPathHelper.NormalizeFolderPath(folderPath);
        var prefix = SqlPathHelper.GetFolderLikePattern(normalized);
        var rows = await conn.QueryAsync<(long ImageMetaId, string FilePath, string? FileHash, int EmbeddingDim, byte[] EmbeddingBlob, long SourceRevision)>(@"
            SELECT ie.ImageMetaId, im.FilePath, ie.FileHash, ie.EmbeddingDim, ie.EmbeddingBlob, im.SourceRevision
            FROM ImageEmbedding ie
            INNER JOIN ImageMeta im ON im.Id = ie.ImageMetaId
            WHERE ie.ModelKey = @ModelKey
              AND ie.ModelVersion = @ModelVersion
              AND (im.FilePath = @Root OR im.FilePath LIKE @Prefix ESCAPE '\' COLLATE NOCASE)",
            new
            {
                ModelKey = modelKey,
                ModelVersion = modelVersion,
                Root = folderPath,
                Prefix = prefix
            });

        var result = new List<ImageEmbeddingRecord>();
        foreach (var row in rows)
        {
            var embedding = FromBytes(row.EmbeddingBlob, row.EmbeddingDim);
            if (embedding.Length > 0)
                result.Add(new ImageEmbeddingRecord(row.ImageMetaId, row.FilePath, row.FileHash, embedding, SourceRevision: row.SourceRevision));
        }

        return result;
    }

    public async Task<int> AddCharacterEmbeddingTagsAsync(
        IReadOnlyList<(long ImageMetaId, string TagName, long SourceRevision)> matches,
        string source)
    {
        if (matches.Count == 0) return 0;

        var suppressedByImage = await _suppressionRepo.GetSuppressedTagsAsync(
            matches.Select(m => m.ImageMetaId)).ConfigureAwait(false);

        var validMatches = new List<(long ImageMetaId, string TagName, long SourceRevision)>(matches.Count);
        var distinctTagNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (imageMetaId, tagName, sourceRevision) in matches)
        {
            if (string.IsNullOrWhiteSpace(tagName))
                continue;

            var trimmed = tagName.Trim();
            if (suppressedByImage.TryGetValue(imageMetaId, out var suppressed) &&
                suppressed.Contains(trimmed))
                continue;

            validMatches.Add((imageMetaId, trimmed, sourceRevision));
            distinctTagNames.Add(trimmed);
        }

        if (validMatches.Count == 0)
            return 0;

        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory, CancellationToken.None).ConfigureAwait(false);
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction(deferred: false);

        var tagIdByName = await ResolveOrCreateTagIdsAsync(
            conn, txn, distinctTagNames, CancellationToken.None).ConfigureAwait(false);

        using var insertCmd = conn.CreateCommand();
        insertCmd.Transaction = txn;
        insertCmd.CommandText = """
            INSERT OR IGNORE INTO ImageTag (ImageMetaId, TagId, Source)
            SELECT Id, $tagId, $source FROM ImageMeta
            WHERE Id = $imageMetaId AND SourceRevision = $sourceRevision;
            """;
        var imgParam = insertCmd.CreateParameter();
        imgParam.ParameterName = "$imageMetaId";
        var tagParam = insertCmd.CreateParameter();
        tagParam.ParameterName = "$tagId";
        var srcParam = insertCmd.CreateParameter();
        srcParam.ParameterName = "$source";
        var revParam = insertCmd.CreateParameter();
        revParam.ParameterName = "$sourceRevision";
        insertCmd.Parameters.Add(imgParam);
        insertCmd.Parameters.Add(tagParam);
        insertCmd.Parameters.Add(srcParam);
        insertCmd.Parameters.Add(revParam);
        insertCmd.Prepare();

        var inserted = 0;
        foreach (var (imageMetaId, tagName, sourceRevision) in validMatches)
        {
            if (!tagIdByName.TryGetValue(tagName, out var tagId))
                continue;

            imgParam.Value = imageMetaId;
            tagParam.Value = tagId;
            srcParam.Value = source;
            revParam.Value = sourceRevision;
            inserted += insertCmd.ExecuteNonQuery();
        }

        txn.Commit();
        return inserted;
    }

    public async Task<List<KaloscopeCandidateRecord>> GetKaloscopeCandidatesAsync(
        string? folderPath,
        bool recursive,
        string modelVersion,
        CancellationToken ct = default)
    {
        using var conn = _dbFactory.CreateConnection();
        var parameters = new DynamicParameters();
        parameters.Add("ModelKey", KaloscopeArtistConstants.ModelKey);
        parameters.Add("ModelVersion", modelVersion);

        var sql = """
            SELECT
                im.Id AS ImageMetaId,
                im.FilePath,
                im.FileSize,
                im.LastWriteTicks,
                im.FileHash,
                im.SourceRevision,
                ie.EmbeddingDim,
                ie.EmbeddingBlob,
                ie.SourceFileSize AS EmbSourceFileSize,
                ie.SourceLastWriteTicks AS EmbSourceLastWriteTicks,
                iap.Top1ClassId,
                iap.Top1Prob,
                iap.SourceFileSize AS PredSourceFileSize,
                iap.SourceLastWriteTicks AS PredSourceLastWriteTicks
            FROM ImageMeta im
            LEFT JOIN Folder f ON f.Id = im.FolderId
            LEFT JOIN ImageEmbedding ie
                ON ie.ImageMetaId = im.Id
               AND ie.ModelKey = @ModelKey
               AND ie.ModelVersion = @ModelVersion
            LEFT JOIN ImageArtistPrediction iap
                ON iap.ImageMetaId = im.Id
               AND iap.ModelVersion = @ModelVersion
            WHERE im.FilePath IS NOT NULL
            """;

        if (string.IsNullOrWhiteSpace(folderPath))
        {
            sql += " AND COALESCE(f.IsArchived, 0) = 0";
        }
        else
        {
            var (predicate, paramObj) = SqlPathHelper.CreateFolderPredicate("im.FilePath", folderPath, recursive);
            sql += $" AND {predicate}";
            parameters.AddDynamicParams(paramObj);
        }

        sql += " ORDER BY im.Id";

        await using var reader = await conn.ExecuteReaderAsync(
            new CommandDefinition(sql, parameters, cancellationToken: ct)).ConfigureAwait(false);

        const int expectedDim = KaloscopeArtistConstants.EmbeddingDim;
        const int expectedBlobBytes = expectedDim * sizeof(float);
        var blobBuffer = new byte[expectedBlobBytes];
        var result = new List<KaloscopeCandidateRecord>();

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();

            var imageMetaId = reader.GetInt64(0);
            var filePath = reader.GetString(1);
            var fileSize = reader.IsDBNull(2) ? 0L : reader.GetInt64(2);
            var lastWriteTicks = reader.IsDBNull(3) ? 0L : reader.GetInt64(3);
            var fileHash = reader.IsDBNull(4) ? null : reader.GetString(4);
            var sourceRevision = reader.IsDBNull(5) ? 0L : reader.GetInt64(5);
            long? embeddingDim = reader.IsDBNull(6) ? null : reader.GetInt64(6);
            long? embSourceFileSize = reader.IsDBNull(8) ? null : reader.GetInt64(8);
            long? embSourceLastWriteTicks = reader.IsDBNull(9) ? null : reader.GetInt64(9);

            bool hasValidEmbedding = false;
            float[]? cachedEmbedding = null;
            if (embeddingDim == expectedDim &&
                embSourceFileSize == fileSize &&
                embSourceLastWriteTicks == lastWriteTicks &&
                !reader.IsDBNull(7))
            {
                using var blobStream = reader.GetStream(7);
                if (blobStream.Length == expectedBlobBytes)
                {
                    blobStream.ReadExactly(blobBuffer);
                    cachedEmbedding = new float[expectedDim];
                    Buffer.BlockCopy(blobBuffer, 0, cachedEmbedding, 0, expectedBlobBytes);
                    hasValidEmbedding = true;
                }
            }

            long? top1ClassIdRaw = reader.IsDBNull(10) ? null : reader.GetInt64(10);
            double? top1ProbRaw = reader.IsDBNull(11) ? null : reader.GetDouble(11);
            long? predSourceFileSize = reader.IsDBNull(12) ? null : reader.GetInt64(12);
            long? predSourceLastWriteTicks = reader.IsDBNull(13) ? null : reader.GetInt64(13);

            bool hasValidPrediction =
                top1ClassIdRaw.HasValue &&
                top1ProbRaw.HasValue &&
                predSourceFileSize == fileSize &&
                predSourceLastWriteTicks == lastWriteTicks;

            int? cachedTop1ClassId = hasValidPrediction ? (int)top1ClassIdRaw!.Value : null;
            float? cachedTop1Prob = hasValidPrediction ? (float)top1ProbRaw!.Value : null;

            result.Add(new KaloscopeCandidateRecord(
                imageMetaId,
                filePath,
                fileSize,
                lastWriteTicks,
                fileHash,
                sourceRevision,
                cachedEmbedding,
                hasValidEmbedding,
                cachedTop1ClassId,
                cachedTop1Prob,
                hasValidPrediction));
        }

        return result;
    }

    public async Task<HashSet<long>> GetValidKaloscopeImageIdsAsync(
        IReadOnlyCollection<long> imageMetaIds,
        string modelVersion,
        CancellationToken ct = default)
    {
        var result = new HashSet<long>();
        if (imageMetaIds == null || imageMetaIds.Count == 0)
            return result;

        const int expectedDim = KaloscopeArtistConstants.EmbeddingDim;
        const int expectedBlobBytes = expectedDim * sizeof(float);

        using var conn = _dbFactory.CreateConnection();
        foreach (var chunk in imageMetaIds.Distinct().Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            var ids = await conn.QueryAsync<long>(new CommandDefinition("""
                SELECT im.Id
                FROM ImageMeta im
                INNER JOIN ImageEmbedding ie
                    ON ie.ImageMetaId = im.Id
                   AND ie.ModelKey = @ModelKey
                   AND ie.ModelVersion = @ModelVersion
                   AND ie.EmbeddingDim = @EmbeddingDim
                   AND length(ie.EmbeddingBlob) = @EmbeddingBytes
                   AND ie.SourceFileSize = im.FileSize
                   AND ie.SourceLastWriteTicks = im.LastWriteTicks
                INNER JOIN ImageArtistPrediction iap
                    ON iap.ImageMetaId = im.Id
                   AND iap.ModelVersion = @ModelVersion
                   AND iap.SourceFileSize = im.FileSize
                   AND iap.SourceLastWriteTicks = im.LastWriteTicks
                WHERE im.Id IN @ImageMetaIds
                """,
                new
                {
                    ModelKey = KaloscopeArtistConstants.ModelKey,
                    ModelVersion = modelVersion,
                    EmbeddingDim = expectedDim,
                    EmbeddingBytes = expectedBlobBytes,
                    ImageMetaIds = chunk
                },
                cancellationToken: ct)).ConfigureAwait(false);

            foreach (var id in ids)
                result.Add(id);
        }

        return result;
    }

    public async Task UpsertArtistPredictionBatchAsync(
        IReadOnlyList<ArtistPredictionWrite> predictions,
        string modelVersion,
        CancellationToken ct = default)
    {
        if (predictions == null || predictions.Count == 0)
            return;

        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory, ct).ConfigureAwait(false);
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction(deferred: false);
        var now = DateTime.UtcNow;

        foreach (var item in predictions)
        {
            ct.ThrowIfCancellationRequested();
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO ImageArtistPrediction
                    (ImageMetaId, ModelVersion, Top1ClassId, Top1Prob, FileHash,
                     SourceFileSize, SourceLastWriteTicks, UpdatedAt)
                SELECT Id, @ModelVersion, @Top1ClassId, @Top1Prob, @FileHash,
                       @SourceFileSize, @SourceLastWriteTicks, @UpdatedAt
                FROM ImageMeta
                WHERE Id = @ImageMetaId
                  AND SourceRevision = @SourceRevision
                  AND FileSize = @SourceFileSize
                  AND LastWriteTicks = @SourceLastWriteTicks
                ON CONFLICT(ImageMetaId, ModelVersion) DO UPDATE SET
                    Top1ClassId = excluded.Top1ClassId,
                    Top1Prob = excluded.Top1Prob,
                    FileHash = excluded.FileHash,
                    SourceFileSize = excluded.SourceFileSize,
                    SourceLastWriteTicks = excluded.SourceLastWriteTicks,
                    UpdatedAt = excluded.UpdatedAt
                """,
                new
                {
                    item.ImageMetaId,
                    item.SourceRevision,
                    ModelVersion = modelVersion,
                    item.Top1ClassId,
                    item.Top1Prob,
                    item.FileHash,
                    item.SourceFileSize,
                    item.SourceLastWriteTicks,
                    UpdatedAt = now
                },
                txn,
                cancellationToken: ct)).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        txn.Commit();
    }

    public async Task<Dictionary<long, List<(string TagName, string TagSource)>>> GetExistingKaloscopeArtistTagsAsync(
        CancellationToken ct = default)
    {
        var result = new Dictionary<long, List<(string TagName, string TagSource)>>();
        using var conn = _dbFactory.CreateConnection();
        const string sql = $"""
            SELECT it.ImageMetaId, t.Name AS TagName, it.Source AS TagSource
            FROM ImageTag it
            INNER JOIN Tag t ON t.Id = it.TagId
            WHERE it.Source IN ('{KaloscopeArtistConstants.SelfTrainedTagSource}', '{KaloscopeArtistConstants.BuiltInTagSource}')
            """;

        await using var reader = await conn.ExecuteReaderAsync(
            new CommandDefinition(sql, cancellationToken: ct)).ConfigureAwait(false);

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var imageMetaId = reader.GetInt64(0);
            var tagName = reader.GetString(1);
            var tagSource = reader.GetString(2);
            if (!result.TryGetValue(imageMetaId, out var list))
            {
                list = new List<(string TagName, string TagSource)>(1);
                result[imageMetaId] = list;
            }

            list.Add((tagName, tagSource));
        }

        return result;
    }

    public async Task<int> ReplaceKaloscopeArtistTagsAsync(
        IReadOnlyList<KaloscopeTagReplacement> replacements,
        CancellationToken ct = default)
    {
        if (replacements == null || replacements.Count == 0)
            return 0;

        var dedupedMap = new Dictionary<long, KaloscopeTagReplacement>(replacements.Count);
        foreach (var item in replacements)
            dedupedMap[item.ImageMetaId] = item;
        var deduped = dedupedMap.Values.ToList();

        Dictionary<long, HashSet<string>>? suppressedByImage = null;
        if (_artistSuppressionRepo != null)
        {
            var insertCandidateIds = deduped
                .Where(item => !string.IsNullOrWhiteSpace(item.TagName) &&
                               item.TagSource is KaloscopeArtistConstants.SelfTrainedTagSource or KaloscopeArtistConstants.BuiltInTagSource)
                .Select(item => item.ImageMetaId)
                .ToList();
            if (insertCandidateIds.Count > 0)
            {
                suppressedByImage = await _artistSuppressionRepo
                    .GetSuppressedTagsAsync(insertCandidateIds)
                    .ConfigureAwait(false);
            }
        }

        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory, ct).ConfigureAwait(false);
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction(deferred: false);

        var validRevisions = new Dictionary<long, long>(deduped.Count);
        foreach (var chunk in deduped.Select(x => x.ImageMetaId).Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            var revRows = await conn.QueryAsync<(long Id, long SourceRevision)>(new CommandDefinition(
                "SELECT Id, SourceRevision FROM ImageMeta WHERE Id IN @Ids",
                new { Ids = chunk },
                txn,
                cancellationToken: ct)).ConfigureAwait(false);

            foreach (var (id, rev) in revRows)
                validRevisions[id] = rev;
        }

        var validItems = deduped
            .Where(item => validRevisions.TryGetValue(item.ImageMetaId, out var curRev) && curRev == item.SourceRevision)
            .ToList();

        if (validItems.Count == 0)
        {
            ct.ThrowIfCancellationRequested();
            txn.Commit();
            return 0;
        }

        foreach (var chunk in validItems.Select(x => x.ImageMetaId).Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            await conn.ExecuteAsync(new CommandDefinition("""
                DELETE FROM ImageTag
                WHERE Source IN (@SelfTrainedSource, @BuiltInSource)
                  AND ImageMetaId IN @Ids
                """,
                new
                {
                    SelfTrainedSource = KaloscopeArtistConstants.SelfTrainedTagSource,
                    BuiltInSource = KaloscopeArtistConstants.BuiltInTagSource,
                    Ids = chunk
                },
                txn,
                cancellationToken: ct)).ConfigureAwait(false);
        }

        var toInsert = new List<(long ImageMetaId, string TagName, string TagSource)>();
        var distinctTagNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in validItems)
        {
            if (string.IsNullOrWhiteSpace(item.TagName) ||
                item.TagSource is not (KaloscopeArtistConstants.SelfTrainedTagSource or KaloscopeArtistConstants.BuiltInTagSource))
                continue;

            var trimmed = item.TagName.Trim();
            if (suppressedByImage != null &&
                suppressedByImage.TryGetValue(item.ImageMetaId, out var suppressedSet) &&
                suppressedSet.Contains(trimmed))
                continue;

            toInsert.Add((item.ImageMetaId, trimmed, item.TagSource));
            distinctTagNames.Add(trimmed);
        }

        int written = 0;
        if (toInsert.Count > 0)
        {
            var tagIdByName = await ResolveOrCreateTagIdsAsync(conn, txn, distinctTagNames, ct).ConfigureAwait(false);

            using var insertCmd = conn.CreateCommand();
            insertCmd.Transaction = txn;
            insertCmd.CommandText = """
                INSERT OR IGNORE INTO ImageTag (ImageMetaId, TagId, Source)
                VALUES ($imageMetaId, $tagId, $source);
                """;
            var imgParam = insertCmd.CreateParameter();
            imgParam.ParameterName = "$imageMetaId";
            var tagParam = insertCmd.CreateParameter();
            tagParam.ParameterName = "$tagId";
            var srcParam = insertCmd.CreateParameter();
            srcParam.ParameterName = "$source";
            insertCmd.Parameters.Add(imgParam);
            insertCmd.Parameters.Add(tagParam);
            insertCmd.Parameters.Add(srcParam);
            insertCmd.Prepare();

            foreach (var (imageMetaId, tagName, tagSource) in toInsert)
            {
                ct.ThrowIfCancellationRequested();
                if (!tagIdByName.TryGetValue(tagName, out var tagId))
                    continue;

                imgParam.Value = imageMetaId;
                tagParam.Value = tagId;
                srcParam.Value = tagSource;
                written += insertCmd.ExecuteNonQuery();
            }
        }

        ct.ThrowIfCancellationRequested();
        txn.Commit();
        return written;
    }

    private static async Task<Dictionary<string, long>> ResolveOrCreateTagIdsAsync(
        SqliteConnection conn,
        SqliteTransaction txn,
        HashSet<string> distinctTagNames,
        CancellationToken ct)
    {
        var tagIdByName = new Dictionary<string, long>(distinctTagNames.Count, StringComparer.Ordinal);
        if (distinctTagNames.Count == 0)
            return tagIdByName;

        using (var insertTagCmd = conn.CreateCommand())
        {
            insertTagCmd.Transaction = txn;
            insertTagCmd.CommandText = "INSERT OR IGNORE INTO Tag (Name) VALUES ($name);";
            var nameParam = insertTagCmd.CreateParameter();
            nameParam.ParameterName = "$name";
            insertTagCmd.Parameters.Add(nameParam);
            insertTagCmd.Prepare();

            foreach (var tagName in distinctTagNames)
            {
                ct.ThrowIfCancellationRequested();
                nameParam.Value = tagName;
                insertTagCmd.ExecuteNonQuery();
            }
        }

        foreach (var chunk in distinctTagNames.Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            var rows = await conn.QueryAsync<(long Id, string Name)>(new CommandDefinition(
                "SELECT Id, Name FROM Tag WHERE Name IN @Names",
                new { Names = chunk },
                txn,
                cancellationToken: ct)).ConfigureAwait(false);

            foreach (var (id, name) in rows)
                tagIdByName[name] = id;
        }

        return tagIdByName;
    }

    public async Task<Dictionary<string, float[]>> GetReusableEmbeddingsByPathsAsync(
        string modelKey,
        string modelVersion,
        IReadOnlyCollection<string> filePaths,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        if (filePaths == null || filePaths.Count == 0)
            return result;

        var distinctPaths = filePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinctPaths.Count == 0)
            return result;

        using var conn = _dbFactory.CreateConnection();
        foreach (var chunk in distinctPaths.Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            var rows = await conn.QueryAsync<ReusableEmbeddingRow>(new CommandDefinition("""
                SELECT im.FilePath,
                       ie.EmbeddingDim,
                       ie.EmbeddingBlob,
                       ie.SourceFileSize,
                       ie.SourceLastWriteTicks,
                       im.FileSize AS MetaFileSize,
                       im.LastWriteTicks AS MetaLastWriteTicks
                FROM ImageMeta im
                INNER JOIN ImageEmbedding ie ON ie.ImageMetaId = im.Id
                WHERE ie.ModelKey = @ModelKey
                  AND ie.ModelVersion = @ModelVersion
                  AND im.FilePath COLLATE NOCASE IN @Paths
                """,
                new { ModelKey = modelKey, ModelVersion = modelVersion, Paths = chunk },
                cancellationToken: ct)).ConfigureAwait(false);

            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                if (result.ContainsKey(row.FilePath))
                    continue;

                long expectedSize = row.SourceFileSize ?? row.MetaFileSize;
                long expectedTicks = row.SourceLastWriteTicks ?? row.MetaLastWriteTicks;
                if (expectedSize <= 0 || !MatchesSearchFileState(row.FilePath, expectedSize, expectedTicks))
                    continue;

                var embedding = FromBytes(row.EmbeddingBlob, row.EmbeddingDim);
                if (embedding.Length == row.EmbeddingDim && embedding.Length > 0)
                    result[row.FilePath] = embedding;
            }
        }

        return result;
    }

    public async Task<List<ImageEmbeddingRecord>> GetAllByModelAsync(
        string modelKey,
        string modelVersion,
        CancellationToken ct = default)
    {
        using var conn = _dbFactory.CreateConnection();
        var rows = await conn.QueryAsync<(long ImageMetaId, string FilePath, string? FileHash, int EmbeddingDim, byte[] EmbeddingBlob, long SourceFileSize, long SourceLastWriteTicks, long SourceRevision)>(new CommandDefinition("""
            SELECT ie.ImageMetaId,
                   im.FilePath,
                   ie.FileHash,
                   ie.EmbeddingDim,
                   ie.EmbeddingBlob,
                   COALESCE(ie.SourceFileSize, im.FileSize) AS SourceFileSize,
                   COALESCE(ie.SourceLastWriteTicks, im.LastWriteTicks) AS SourceLastWriteTicks,
                   im.SourceRevision
            FROM ImageEmbedding ie
            INNER JOIN ImageMeta im ON im.Id = ie.ImageMetaId
            LEFT JOIN Folder f ON f.Id = im.FolderId
            WHERE ie.ModelKey = @ModelKey
              AND ie.ModelVersion = @ModelVersion
              AND im.FilePath IS NOT NULL
              AND COALESCE(f.IsArchived, 0) = 0
            ORDER BY ie.ImageMetaId
            """,
            new { ModelKey = modelKey, ModelVersion = modelVersion },
            cancellationToken: ct)).ConfigureAwait(false);

        var result = new List<ImageEmbeddingRecord>();
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            var embedding = FromBytes(row.EmbeddingBlob, row.EmbeddingDim);
            if (embedding.Length > 0)
            {
                result.Add(new ImageEmbeddingRecord(
                    row.ImageMetaId,
                    row.FilePath,
                    row.FileHash,
                    embedding,
                    row.SourceFileSize,
                    row.SourceLastWriteTicks,
                    row.SourceRevision));
            }
        }

        return result;
    }

    public Task<Dictionary<string, int>> GetTagHitCountsBySourceAsync(
        IReadOnlyCollection<string> sources,
        CancellationToken ct = default)
    {
        if (sources == null || sources.Count == 0)
            return Task.FromResult(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));

        var validSources = sources.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToArray();
        if (validSources.Length == 0)
            return Task.FromResult(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));

        return Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            bool allKaloscope = validSources.All(s =>
                s is KaloscopeArtistConstants.SelfTrainedTagSource or KaloscopeArtistConstants.BuiltInTagSource);
            bool isCharacterOnly = validSources.Length == 1 &&
                string.Equals(validSources[0], "CharacterEmbedding", StringComparison.Ordinal);

            string sql;
            object? param = null;
            if (allKaloscope)
            {
                sql = $"""
                    SELECT t.Name, COUNT(DISTINCT it.ImageMetaId) AS HitCount
                    FROM ImageTag it
                    INNER JOIN Tag t ON t.Id = it.TagId
                    WHERE it.Source IN ('{KaloscopeArtistConstants.SelfTrainedTagSource}', '{KaloscopeArtistConstants.BuiltInTagSource}')
                      AND it.Source IN @Sources
                    GROUP BY t.Name
                    """;
                param = new { Sources = validSources };
            }
            else if (isCharacterOnly)
            {
                sql = """
                    SELECT t.Name, COUNT(DISTINCT it.ImageMetaId) AS HitCount
                    FROM ImageTag it
                    INNER JOIN Tag t ON t.Id = it.TagId
                    WHERE it.Source = 'CharacterEmbedding'
                    GROUP BY t.Name
                    """;
            }
            else
            {
                sql = """
                    SELECT t.Name, COUNT(DISTINCT it.ImageMetaId) AS HitCount
                    FROM ImageTag it
                    INNER JOIN Tag t ON t.Id = it.TagId
                    WHERE it.Source IN @Sources
                    GROUP BY t.Name
                    """;
                param = new { Sources = validSources };
            }

            using var conn = _dbFactory.CreateConnection();
            var rows = await conn.QueryAsync<(string Name, int HitCount)>(new CommandDefinition(
                sql,
                param,
                cancellationToken: ct)).ConfigureAwait(false);

            foreach (var row in rows)
            {
                if (string.IsNullOrWhiteSpace(row.Name))
                    continue;
                result[row.Name] = result.GetValueOrDefault(row.Name) + row.HitCount;
            }

            return result;
        }, CancellationToken.None);
    }

    public Task<int> DeleteTagsByNameAndSourcesAsync(
        string tagName,
        IReadOnlyCollection<string> sources,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tagName) || sources == null || sources.Count == 0)
            return Task.FromResult(0);

        var trimmed = tagName.Trim();
        var validSources = sources.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToArray();
        if (validSources.Length == 0)
            return Task.FromResult(0);

        return Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory, ct).ConfigureAwait(false);
            using var conn = _dbFactory.CreateConnection();
            using var txn = conn.BeginTransaction(deferred: false);

            var deleted = await conn.ExecuteAsync(new CommandDefinition("""
                DELETE FROM ImageTag
                WHERE TagId IN (SELECT Id FROM Tag WHERE Name = @TagName COLLATE NOCASE)
                  AND Source IN @Sources
                """,
                new { TagName = trimmed, Sources = validSources },
                txn,
                cancellationToken: ct)).ConfigureAwait(false);

            txn.Commit();
            return deleted;
        }, CancellationToken.None);
    }

    private sealed class ReusableEmbeddingRow
    {
        public string FilePath { get; set; } = string.Empty;
        public int EmbeddingDim { get; set; }
        public byte[] EmbeddingBlob { get; set; } = Array.Empty<byte>();
        public long? SourceFileSize { get; set; }
        public long? SourceLastWriteTicks { get; set; }
        public long MetaFileSize { get; set; }
        public long MetaLastWriteTicks { get; set; }
    }

    private static byte[] ToBytes(float[] values)
    {
        var bytes = new byte[values.Length * sizeof(float)];
        Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static float[] FromBytes(byte[] bytes, int dim)
    {
        if (bytes.Length != dim * sizeof(float))
            return Array.Empty<float>();

        var values = new float[dim];
        Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
        return values;
    }

    private static string EscapeLike(string value) => SqlPathHelper.EscapeLikePattern(value);
}
