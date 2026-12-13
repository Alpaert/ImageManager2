using Dapper;
using ImageManager.Core.Models;
using ImageManager.Core.Services;

namespace ImageManager.Infrastructure.Data.Repositories;

public sealed class ArtistTagSuppressionRepository : IArtistTagSuppressionRepository
{
    private readonly IDbContextFactory _dbFactory;

    public ArtistTagSuppressionRepository(IDbContextFactory dbFactory)
    {
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
    }

    public Task SuppressAsync(long imageMetaId, IEnumerable<string> tagNames)
    {
        var rows = tagNames
            .Select(t => t.Trim())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(t => (imageMetaId, t))
            .ToList();
        return SuppressBatchAsync(rows);
    }

    public Task SuppressBatchAsync(IReadOnlyList<(long ImageMetaId, string TagName)> suppressions)
    {
        if (suppressions == null || suppressions.Count == 0)
            return Task.CompletedTask;

        var normalized = Normalize(suppressions).ToList();
        if (normalized.Count == 0)
            return Task.CompletedTask;

        return Task.Run(async () =>
        {
            using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory).ConfigureAwait(false);
            using var conn = _dbFactory.CreateConnection();
            using var txn = conn.BeginTransaction(deferred: false);

            using var cmd = conn.CreateCommand();
            cmd.Transaction = txn;
            cmd.CommandText = """
                INSERT OR IGNORE INTO SuppressedArtistTag (ImageMetaId, TagName)
                VALUES ($imageMetaId, $tagName);
                """;
            var imgParam = cmd.CreateParameter();
            imgParam.ParameterName = "$imageMetaId";
            var tagParam = cmd.CreateParameter();
            tagParam.ParameterName = "$tagName";
            cmd.Parameters.Add(imgParam);
            cmd.Parameters.Add(tagParam);
            cmd.Prepare();

            foreach (var (imageMetaId, tagName) in normalized)
            {
                imgParam.Value = imageMetaId;
                tagParam.Value = tagName;
                cmd.ExecuteNonQuery();
            }

            txn.Commit();
        });
    }

    public Task UnsuppressAsync(long imageMetaId, IEnumerable<string> tagNames)
    {
        var rows = tagNames
            .Select(t => t.Trim())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(t => (imageMetaId, t))
            .ToList();
        return UnsuppressBatchAsync(rows);
    }

    public Task UnsuppressBatchAsync(IReadOnlyList<(long ImageMetaId, string TagName)> suppressions)
    {
        if (suppressions == null || suppressions.Count == 0)
            return Task.CompletedTask;

        var normalized = Normalize(suppressions).ToList();
        if (normalized.Count == 0)
            return Task.CompletedTask;

        return Task.Run(async () =>
        {
            using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory).ConfigureAwait(false);
            using var conn = _dbFactory.CreateConnection();
            using var txn = conn.BeginTransaction(deferred: false);

            using var cmd = conn.CreateCommand();
            cmd.Transaction = txn;
            cmd.CommandText = """
                DELETE FROM SuppressedArtistTag
                WHERE ImageMetaId = $imageMetaId
                  AND TagName = $tagName COLLATE NOCASE;
                """;
            var imgParam = cmd.CreateParameter();
            imgParam.ParameterName = "$imageMetaId";
            var tagParam = cmd.CreateParameter();
            tagParam.ParameterName = "$tagName";
            cmd.Parameters.Add(imgParam);
            cmd.Parameters.Add(tagParam);
            cmd.Prepare();

            foreach (var (imageMetaId, tagName) in normalized)
            {
                imgParam.Value = imageMetaId;
                tagParam.Value = tagName;
                cmd.ExecuteNonQuery();
            }

            txn.Commit();
        });
    }

    public async Task<HashSet<string>> GetSuppressedTagsAsync(long imageMetaId)
    {
        using var conn = _dbFactory.CreateConnection();
        var tags = await conn.QueryAsync<string>(
            "SELECT TagName FROM SuppressedArtistTag WHERE ImageMetaId = @ImageMetaId",
            new { ImageMetaId = imageMetaId }).ConfigureAwait(false);
        return tags.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<Dictionary<long, HashSet<string>>> GetSuppressedTagsAsync(IEnumerable<long> imageMetaIds)
    {
        var ids = imageMetaIds.Distinct().ToList();
        var result = new Dictionary<long, HashSet<string>>();
        if (ids.Count == 0)
            return result;

        using var conn = _dbFactory.CreateConnection();
        foreach (var chunk in ids.Chunk(900))
        {
            var rows = await conn.QueryAsync<(long ImageMetaId, string TagName)>("""
                SELECT ImageMetaId, TagName
                FROM SuppressedArtistTag
                WHERE ImageMetaId IN @Ids
                """,
                new { Ids = chunk }).ConfigureAwait(false);

            foreach (var (imageMetaId, tagName) in rows)
                AddEntry(result, imageMetaId, tagName);
        }

        return result;
    }

    public async Task<Dictionary<long, HashSet<string>>> GetAllSuppressedTagsAsync(CancellationToken ct = default)
    {
        var result = new Dictionary<long, HashSet<string>>();
        using var conn = _dbFactory.CreateConnection();

        await using var reader = await conn.ExecuteReaderAsync(
            new CommandDefinition(
                "SELECT ImageMetaId, TagName FROM SuppressedArtistTag",
                cancellationToken: ct)).ConfigureAwait(false);

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var imageMetaId = reader.GetInt64(0);
            var tagName = reader.GetString(1);
            AddEntry(result, imageMetaId, tagName);
        }

        return result;
    }

    public Task<Dictionary<long, HashSet<string>>> GetKaloscopeSourcedTagsAsync(IEnumerable<long> imageMetaIds)
    {
        var ids = imageMetaIds.Where(id => id > 0).Distinct().ToArray();
        if (ids.Length == 0)
            return Task.FromResult(new Dictionary<long, HashSet<string>>());

        return Task.Run(async () =>
        {
            var result = new Dictionary<long, HashSet<string>>();
            using var conn = _dbFactory.CreateConnection();
            foreach (var chunk in ids.Chunk(500))
            {
                var rows = await conn.QueryAsync<(long ImageMetaId, string TagName)>(new CommandDefinition($"""
                    SELECT it.ImageMetaId, t.Name AS TagName
                    FROM ImageTag it
                    INNER JOIN Tag t ON t.Id = it.TagId
                    WHERE it.ImageMetaId IN @Ids
                      AND it.Source IN ('{KaloscopeArtistConstants.SelfTrainedTagSource}', '{KaloscopeArtistConstants.BuiltInTagSource}')
                    """,
                    new { Ids = chunk })).ConfigureAwait(false);

                foreach (var (imageMetaId, tagName) in rows)
                    AddEntry(result, imageMetaId, tagName);
            }

            return result;
        });
    }

    public Task RenameTagAsync(string oldName, string newName)
    {
        var trimmedOld = oldName?.Trim();
        var trimmedNew = newName?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedOld) ||
            string.IsNullOrWhiteSpace(trimmedNew) ||
            string.Equals(trimmedOld, trimmedNew, StringComparison.Ordinal))
            return Task.CompletedTask;

        return Task.Run(async () =>
        {
            using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory).ConfigureAwait(false);
            using var conn = _dbFactory.CreateConnection();
            using var txn = conn.BeginTransaction(deferred: false);

            if (string.Equals(trimmedOld, trimmedNew, StringComparison.OrdinalIgnoreCase))
            {
                await conn.ExecuteAsync("""
                    UPDATE SuppressedArtistTag
                    SET TagName = @NewName
                    WHERE TagName = @OldName COLLATE NOCASE
                    """,
                    new { OldName = trimmedOld, NewName = trimmedNew },
                    txn).ConfigureAwait(false);
            }
            else
            {
                await conn.ExecuteAsync("""
                    INSERT OR IGNORE INTO SuppressedArtistTag (ImageMetaId, TagName, CreatedAt, ExcludeFromNegativeCache)
                    SELECT ImageMetaId, @NewName, CreatedAt, ExcludeFromNegativeCache
                    FROM SuppressedArtistTag
                    WHERE TagName = @OldName COLLATE NOCASE;

                    DELETE FROM SuppressedArtistTag
                    WHERE TagName = @OldName COLLATE NOCASE;
                    """,
                    new { OldName = trimmedOld, NewName = trimmedNew },
                    txn).ConfigureAwait(false);
            }

            txn.Commit();
        });
    }

    private static void AddEntry(Dictionary<long, HashSet<string>> map, long imageMetaId, string tagName)
    {
        if (!map.TryGetValue(imageMetaId, out var tags))
        {
            tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            map[imageMetaId] = tags;
        }
        tags.Add(tagName);
    }

    private static IEnumerable<(long ImageMetaId, string TagName)> Normalize(
        IEnumerable<(long ImageMetaId, string TagName)> rows)
    {
        return rows
            .Where(r => r.ImageMetaId > 0 && !string.IsNullOrWhiteSpace(r.TagName))
            .Select(r => (r.ImageMetaId, r.TagName.Trim()))
            .Distinct();
    }
}
