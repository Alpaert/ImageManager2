using Dapper;
using ImageManager.Core.Models;
using ImageManager.Core.Search;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Recognition;

public sealed record CharacterImageTagReplacement(
    long ImageMetaId,
    long SourceRevision,
    IReadOnlyList<string> MatchedTagNames);

public sealed record SingleEntryArtistRevokeItem(
    long ImageMetaId,
    long SourceRevision,
    string? FallbackBuiltInTagName);

public sealed record SingleEntryTagAddItem(
    long ImageMetaId,
    long SourceRevision);

/// <summary>
/// Safe delta tag synchronization for custom character and single-entry calibration updates.
/// Strictly restricts deletions to system-generated recognition sources (<c>CharacterEmbedding</c> /
/// <c>KaloscopeArtist</c>), never removing user-authored (<c>Source IS NULL</c>) or PixAI built-in tags.
/// </summary>
public sealed class CharacterEmbeddingTagSyncRepository
{
    public const string CharacterEmbeddingSource = "CharacterEmbedding";

    private readonly IDbContextFactory _dbFactory;
    private readonly ICharacterTagSuppressionRepository _characterSuppressionRepo;
    private readonly IArtistTagSuppressionRepository? _artistSuppressionRepo;
    private readonly ITagBitmapCache? _tagBitmapCache;

    public CharacterEmbeddingTagSyncRepository(
        IDbContextFactory dbFactory,
        ICharacterTagSuppressionRepository characterSuppressionRepo,
        IArtistTagSuppressionRepository? artistSuppressionRepo = null,
        ITagBitmapCache? tagBitmapCache = null)
    {
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
        _characterSuppressionRepo = characterSuppressionRepo ?? throw new ArgumentNullException(nameof(characterSuppressionRepo));
        _artistSuppressionRepo = artistSuppressionRepo;
        _tagBitmapCache = tagBitmapCache;
    }

    /// <summary>
    /// Replaces <c>Source = 'CharacterEmbedding'</c> tags for a batch of images with fresh matches.
    /// Images with an empty <see cref="CharacterImageTagReplacement.MatchedTagNames"/> have stale
    /// <c>CharacterEmbedding</c> tags cleanly revoked without touching manual or PixAI built-in tags.
    /// </summary>
    public async Task<(int WrittenCount, int RevokedCount)> ReplaceCharacterEmbeddingTagsBatchAsync(
        IReadOnlyList<CharacterImageTagReplacement> replacements,
        CancellationToken ct = default)
    {
        if (replacements == null || replacements.Count == 0)
            return (0, 0);

        var deduped = replacements
            .Where(r => r.ImageMetaId > 0)
            .GroupBy(r => r.ImageMetaId)
            .Select(g => g.Last())
            .ToList();
        if (deduped.Count == 0)
            return (0, 0);

        var suppressedByImage = await _characterSuppressionRepo
            .GetSuppressedTagsAsync(deduped.Select(d => d.ImageMetaId))
            .ConfigureAwait(false);

        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory, ct).ConfigureAwait(false);
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction(deferred: false);

        var validRevisions = await LoadValidRevisionsAsync(conn, txn, deduped.Select(d => d.ImageMetaId), ct)
            .ConfigureAwait(false);

        var validItems = deduped
            .Where(item => validRevisions.TryGetValue(item.ImageMetaId, out var curRev) && curRev == item.SourceRevision)
            .ToList();
        if (validItems.Count == 0)
        {
            txn.Commit();
            return (0, 0);
        }

        // Load existing CharacterEmbedding tags for these images so we only mutate actual deltas.
        var existingByImage = new Dictionary<long, HashSet<string>>();
        foreach (var chunk in validItems.Select(x => x.ImageMetaId).Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            var rows = await conn.QueryAsync<(long ImageMetaId, string TagName)>(new CommandDefinition("""
                SELECT it.ImageMetaId, t.Name AS TagName
                FROM ImageTag it
                INNER JOIN Tag t ON t.Id = it.TagId
                WHERE it.Source = @Source
                  AND it.ImageMetaId IN @Ids
                """,
                new { Source = CharacterEmbeddingSource, Ids = chunk },
                txn,
                cancellationToken: ct)).ConfigureAwait(false);

            foreach (var (imageId, tagName) in rows)
            {
                if (!existingByImage.TryGetValue(imageId, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    existingByImage[imageId] = set;
                }
                set.Add(tagName.Trim());
            }
        }

        var changedImageIds = new List<long>();
        var toInsert = new List<(long ImageMetaId, string TagName)>();
        var distinctNewTagNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in validItems)
        {
            suppressedByImage.TryGetValue(item.ImageMetaId, out var suppressed);

            var targetSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (item.MatchedTagNames is { Count: > 0 })
            {
                foreach (var rawTag in item.MatchedTagNames)
                {
                    if (string.IsNullOrWhiteSpace(rawTag))
                        continue;
                    var trimmed = rawTag.Trim();
                    if (suppressed != null && suppressed.Contains(trimmed))
                        continue;
                    targetSet.Add(trimmed);
                }
            }

            existingByImage.TryGetValue(item.ImageMetaId, out var existingSet);
            existingSet ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (existingSet.SetEquals(targetSet))
                continue;

            changedImageIds.Add(item.ImageMetaId);
            foreach (var tag in targetSet)
            {
                toInsert.Add((item.ImageMetaId, tag));
                distinctNewTagNames.Add(tag);
            }
        }

        if (changedImageIds.Count == 0)
        {
            txn.Commit();
            return (0, 0);
        }

        int revoked = 0;
        foreach (var chunk in changedImageIds.Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            revoked += await conn.ExecuteAsync(new CommandDefinition("""
                DELETE FROM ImageTag
                WHERE Source = @Source
                  AND ImageMetaId IN @Ids
                """,
                new { Source = CharacterEmbeddingSource, Ids = chunk },
                txn,
                cancellationToken: ct)).ConfigureAwait(false);
        }

        int written = 0;
        if (toInsert.Count > 0)
        {
            var tagIdByName = await ResolveOrCreateTagIdsAsync(conn, txn, distinctNewTagNames, ct).ConfigureAwait(false);
            written = InsertImageTags(conn, txn, toInsert, tagIdByName, CharacterEmbeddingSource, ct);
        }

        txn.Commit();
        _tagBitmapCache?.InvalidateAll();
        return (written, revoked);
    }

    /// <summary>
    /// Synchronizes only the specified character entry's <c>CharacterEmbedding</c> tags across
    /// the given revoke and add lists. Manual tags and other character entries are untouched.
    /// </summary>
    public async Task<(int RevokedCount, int AddedCount)> SyncSingleCharacterEntryTagsAsync(
        string entryTagName,
        IReadOnlyList<(long ImageMetaId, long SourceRevision)> toRevoke,
        IReadOnlyList<SingleEntryTagAddItem> toAdd,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(entryTagName) || (toRevoke.Count == 0 && toAdd.Count == 0))
            return (0, 0);

        var trimmedTag = entryTagName.Trim();
        var suppressedMap = toAdd.Count > 0
            ? await _characterSuppressionRepo.GetSuppressedTagsAsync(toAdd.Select(x => x.ImageMetaId)).ConfigureAwait(false)
            : new Dictionary<long, HashSet<string>>();

        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory, ct).ConfigureAwait(false);
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction(deferred: false);

        var allIds = toRevoke.Select(r => r.ImageMetaId).Concat(toAdd.Select(a => a.ImageMetaId)).Distinct().ToList();
        var validRevisions = await LoadValidRevisionsAsync(conn, txn, allIds, ct).ConfigureAwait(false);

        int revoked = 0;
        var validRevokeIds = toRevoke
            .Where(r => validRevisions.TryGetValue(r.ImageMetaId, out var cur) && cur == r.SourceRevision)
            .Select(r => r.ImageMetaId)
            .Distinct()
            .ToList();

        if (validRevokeIds.Count > 0)
        {
            var tagIds = (await conn.QueryAsync<long>(new CommandDefinition(
                "SELECT Id FROM Tag WHERE Name = @TagName COLLATE NOCASE",
                new { TagName = trimmedTag },
                txn,
                cancellationToken: ct)).ConfigureAwait(false)).ToList();

            if (tagIds.Count > 0)
            {
                foreach (var chunk in validRevokeIds.Chunk(500))
                {
                    ct.ThrowIfCancellationRequested();
                    revoked += await conn.ExecuteAsync(new CommandDefinition("""
                        DELETE FROM ImageTag
                        WHERE Source = @Source
                          AND TagId IN @TagIds
                          AND ImageMetaId IN @Ids
                        """,
                        new { Source = CharacterEmbeddingSource, TagIds = tagIds, Ids = chunk },
                        txn,
                        cancellationToken: ct)).ConfigureAwait(false);
                }
            }
        }

        int added = 0;
        var validAdds = new List<(long ImageMetaId, string TagName)>();
        foreach (var item in toAdd)
        {
            if (!validRevisions.TryGetValue(item.ImageMetaId, out var cur) || cur != item.SourceRevision)
                continue;
            if (suppressedMap.TryGetValue(item.ImageMetaId, out var sup) && sup.Contains(trimmedTag))
                continue;
            validAdds.Add((item.ImageMetaId, trimmedTag));
        }

        if (validAdds.Count > 0)
        {
            var tagIdByName = await ResolveOrCreateTagIdsAsync(
                conn,
                txn,
                new HashSet<string>(StringComparer.Ordinal) { trimmedTag },
                ct).ConfigureAwait(false);
            added = InsertImageTags(conn, txn, validAdds, tagIdByName, CharacterEmbeddingSource, ct);
        }

        txn.Commit();
        if (revoked > 0 || added > 0)
            _tagBitmapCache?.InvalidateAll();

        return (revoked, added);
    }

    /// <summary>
    /// Synchronizes only the specified artist entry's <c>KaloscopeArtist</c> tags, optionally restoring
    /// <c>KaloscopeBuiltInArtist</c> fallback tags for revoked images.
    /// </summary>
    public async Task<(int RevokedCount, int AddedCount, int FallbackAddedCount)> SyncSingleArtistEntryTagsAsync(
        string localizedEntryTagName,
        IReadOnlyList<SingleEntryArtistRevokeItem> toRevoke,
        IReadOnlyList<SingleEntryTagAddItem> toAdd,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(localizedEntryTagName) || (toRevoke.Count == 0 && toAdd.Count == 0))
            return (0, 0, 0);

        var trimmedTag = localizedEntryTagName.Trim();
        var allIds = toRevoke.Select(r => r.ImageMetaId).Concat(toAdd.Select(a => a.ImageMetaId)).Distinct().ToList();
        var suppressedMap = _artistSuppressionRepo != null && allIds.Count > 0
            ? await _artistSuppressionRepo.GetSuppressedTagsAsync(allIds).ConfigureAwait(false)
            : new Dictionary<long, HashSet<string>>();

        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory, ct).ConfigureAwait(false);
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction(deferred: false);

        var validRevisions = await LoadValidRevisionsAsync(conn, txn, allIds, ct).ConfigureAwait(false);

        int revoked = 0;
        int fallbackAdded = 0;

        var validRevokes = toRevoke
            .Where(r => validRevisions.TryGetValue(r.ImageMetaId, out var cur) && cur == r.SourceRevision)
            .GroupBy(r => r.ImageMetaId)
            .Select(g => g.Last())
            .ToList();

        if (validRevokes.Count > 0)
        {
            var entryTagIds = (await conn.QueryAsync<long>(new CommandDefinition(
                "SELECT Id FROM Tag WHERE Name = @TagName COLLATE NOCASE",
                new { TagName = trimmedTag },
                txn,
                cancellationToken: ct)).ConfigureAwait(false)).ToList();

            if (entryTagIds.Count > 0)
            {
                foreach (var chunk in validRevokes.Select(x => x.ImageMetaId).Chunk(500))
                {
                    ct.ThrowIfCancellationRequested();
                    revoked += await conn.ExecuteAsync(new CommandDefinition("""
                        DELETE FROM ImageTag
                        WHERE Source = @Source
                          AND TagId IN @TagIds
                          AND ImageMetaId IN @Ids
                        """,
                        new
                        {
                            Source = KaloscopeArtistConstants.SelfTrainedTagSource,
                            TagIds = entryTagIds,
                            Ids = chunk
                        },
                        txn,
                        cancellationToken: ct)).ConfigureAwait(false);
                }
            }

            var fallbackInserts = new List<(long ImageMetaId, string TagName)>();
            var fallbackTagNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in validRevokes)
            {
                if (string.IsNullOrWhiteSpace(r.FallbackBuiltInTagName))
                    continue;
                var fb = r.FallbackBuiltInTagName.Trim();
                if (suppressedMap.TryGetValue(r.ImageMetaId, out var sup) && sup.Contains(fb))
                    continue;
                fallbackInserts.Add((r.ImageMetaId, fb));
                fallbackTagNames.Add(fb);
            }

            if (fallbackInserts.Count > 0)
            {
                var fbTagIds = await ResolveOrCreateTagIdsAsync(conn, txn, fallbackTagNames, ct).ConfigureAwait(false);
                fallbackAdded = InsertImageTags(
                    conn,
                    txn,
                    fallbackInserts,
                    fbTagIds,
                    KaloscopeArtistConstants.BuiltInTagSource,
                    ct);
            }
        }

        int added = 0;
        var validAddIds = new List<long>();
        foreach (var item in toAdd)
        {
            if (!validRevisions.TryGetValue(item.ImageMetaId, out var cur) || cur != item.SourceRevision)
                continue;
            if (suppressedMap.TryGetValue(item.ImageMetaId, out var sup) && sup.Contains(trimmedTag))
                continue;
            validAddIds.Add(item.ImageMetaId);
        }

        if (validAddIds.Count > 0)
        {
            var distinctAddIds = validAddIds.Distinct().ToList();
            // Clear any previous Kaloscope auto artist tag on newly won images before setting this artist.
            foreach (var chunk in distinctAddIds.Chunk(500))
            {
                ct.ThrowIfCancellationRequested();
                await conn.ExecuteAsync(new CommandDefinition("""
                    DELETE FROM ImageTag
                    WHERE Source IN (@SelfSource, @BuiltInSource)
                      AND ImageMetaId IN @Ids
                    """,
                    new
                    {
                        SelfSource = KaloscopeArtistConstants.SelfTrainedTagSource,
                        BuiltInSource = KaloscopeArtistConstants.BuiltInTagSource,
                        Ids = chunk
                    },
                    txn,
                    cancellationToken: ct)).ConfigureAwait(false);
            }

            var addTagIds = await ResolveOrCreateTagIdsAsync(
                conn,
                txn,
                new HashSet<string>(StringComparer.Ordinal) { trimmedTag },
                ct).ConfigureAwait(false);
            added = InsertImageTags(
                conn,
                txn,
                distinctAddIds.Select(id => (id, trimmedTag)).ToList(),
                addTagIds,
                KaloscopeArtistConstants.SelfTrainedTagSource,
                ct);
        }

        txn.Commit();
        if (revoked > 0 || added > 0 || fallbackAdded > 0)
            _tagBitmapCache?.InvalidateAll();

        return (revoked, added, fallbackAdded);
    }

    private static async Task<Dictionary<long, long>> LoadValidRevisionsAsync(
        SqliteConnection conn,
        SqliteTransaction txn,
        IEnumerable<long> imageIds,
        CancellationToken ct)
    {
        var result = new Dictionary<long, long>();
        foreach (var chunk in imageIds.Distinct().Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            var rows = await conn.QueryAsync<(long Id, long SourceRevision)>(new CommandDefinition(
                "SELECT Id, SourceRevision FROM ImageMeta WHERE Id IN @Ids",
                new { Ids = chunk },
                txn,
                cancellationToken: ct)).ConfigureAwait(false);

            foreach (var (id, rev) in rows)
                result[id] = rev;
        }
        return result;
    }

    private static async Task<Dictionary<string, long>> ResolveOrCreateTagIdsAsync(
        SqliteConnection conn,
        SqliteTransaction txn,
        HashSet<string> distinctTagNames,
        CancellationToken ct)
    {
        var tagIdByName = new Dictionary<string, long>(distinctTagNames.Count, StringComparer.OrdinalIgnoreCase);
        if (distinctTagNames.Count == 0)
            return tagIdByName;

        using (var insertCmd = conn.CreateCommand())
        {
            insertCmd.Transaction = txn;
            insertCmd.CommandText = "INSERT OR IGNORE INTO Tag (Name) VALUES ($name);";
            var nameParam = insertCmd.CreateParameter();
            nameParam.ParameterName = "$name";
            insertCmd.Parameters.Add(nameParam);
            insertCmd.Prepare();

            foreach (var tagName in distinctTagNames)
            {
                ct.ThrowIfCancellationRequested();
                nameParam.Value = tagName;
                insertCmd.ExecuteNonQuery();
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

    private static int InsertImageTags(
        SqliteConnection conn,
        SqliteTransaction txn,
        IReadOnlyList<(long ImageMetaId, string TagName)> rows,
        Dictionary<string, long> tagIdByName,
        string source,
        CancellationToken ct)
    {
        int written = 0;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = txn;
        cmd.CommandText = """
            INSERT OR IGNORE INTO ImageTag (ImageMetaId, TagId, Source)
            VALUES ($imageMetaId, $tagId, $source);
            """;
        var imgParam = cmd.CreateParameter();
        imgParam.ParameterName = "$imageMetaId";
        var tagParam = cmd.CreateParameter();
        tagParam.ParameterName = "$tagId";
        var srcParam = cmd.CreateParameter();
        srcParam.ParameterName = "$source";
        cmd.Parameters.Add(imgParam);
        cmd.Parameters.Add(tagParam);
        cmd.Parameters.Add(srcParam);
        cmd.Prepare();

        foreach (var (imageId, tagName) in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (!tagIdByName.TryGetValue(tagName, out var tagId))
                continue;
            imgParam.Value = imageId;
            tagParam.Value = tagId;
            srcParam.Value = source;
            written += cmd.ExecuteNonQuery();
        }

        return written;
    }
}
