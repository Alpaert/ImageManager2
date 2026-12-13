using Dapper;
using ImageManager.Core.Services;

namespace ImageManager.Infrastructure.Data.Repositories;

public sealed class CharacterTagSuppressionRepository : ICharacterTagSuppressionRepository
{
    private readonly IDbContextFactory _dbFactory;

    public CharacterTagSuppressionRepository(IDbContextFactory dbFactory)
    {
        _dbFactory = dbFactory;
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
        if (suppressions.Count == 0) return Task.CompletedTask;
        var normalized = Normalize(suppressions).ToArray();
        if (normalized.Length == 0) return Task.CompletedTask;

        return Task.Run(async () =>
        {
            using var conn = _dbFactory.CreateConnection();
            using var txn = conn.BeginTransaction();
            foreach (var (imageMetaId, tagName) in normalized)
            {
                await conn.ExecuteAsync(@"
                    INSERT OR IGNORE INTO SuppressedCharacterTag (ImageMetaId, TagName)
                    VALUES (@ImageMetaId, @TagName)",
                    new { ImageMetaId = imageMetaId, TagName = tagName },
                    txn).ConfigureAwait(false);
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
        if (suppressions.Count == 0) return Task.CompletedTask;
        var normalized = Normalize(suppressions).ToArray();
        if (normalized.Length == 0) return Task.CompletedTask;

        return Task.Run(async () =>
        {
            using var conn = _dbFactory.CreateConnection();
            using var txn = conn.BeginTransaction();
            foreach (var (imageMetaId, tagName) in normalized)
            {
                await conn.ExecuteAsync(@"
                    DELETE FROM SuppressedCharacterTag
                    WHERE ImageMetaId = @ImageMetaId
                      AND TagName = @TagName COLLATE NOCASE",
                    new { ImageMetaId = imageMetaId, TagName = tagName },
                    txn).ConfigureAwait(false);
            }
            txn.Commit();
        });
    }

    public async Task<HashSet<string>> GetSuppressedTagsAsync(long imageMetaId)
    {
        using var conn = _dbFactory.CreateConnection();
        var tags = await conn.QueryAsync<string>(
            "SELECT TagName FROM SuppressedCharacterTag WHERE ImageMetaId = @ImageMetaId",
            new { ImageMetaId = imageMetaId });
        return tags.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<Dictionary<long, HashSet<string>>> GetSuppressedTagsAsync(IEnumerable<long> imageMetaIds)
    {
        var ids = imageMetaIds.Distinct().ToList();
        var result = new Dictionary<long, HashSet<string>>();
        if (ids.Count == 0) return result;

        using var conn = _dbFactory.CreateConnection();
        foreach (var chunk in ids.Chunk(900))
        {
            var rows = await conn.QueryAsync<(long ImageMetaId, string TagName)>(@"
                SELECT ImageMetaId, TagName
                FROM SuppressedCharacterTag
                WHERE ImageMetaId IN @Ids",
                new { Ids = chunk });

            foreach (var (imageMetaId, tagName) in rows)
            {
                if (!result.TryGetValue(imageMetaId, out var tags))
                {
                    tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    result[imageMetaId] = tags;
                }
                tags.Add(tagName);
            }
        }

        return result;
    }

    public Task RenameTagAsync(string oldName, string newName, CancellationToken ct = default)
    {
        var trimmedOld = oldName?.Trim();
        var trimmedNew = newName?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedOld) ||
            string.IsNullOrWhiteSpace(trimmedNew) ||
            string.Equals(trimmedOld, trimmedNew, StringComparison.Ordinal))
            return Task.CompletedTask;

        return Task.Run(async () =>
        {
            using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory, ct).ConfigureAwait(false);
            using var conn = _dbFactory.CreateConnection();
            using var txn = conn.BeginTransaction(deferred: false);

            if (string.Equals(trimmedOld, trimmedNew, StringComparison.OrdinalIgnoreCase))
            {
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE SuppressedCharacterTag
                    SET TagName = @NewName
                    WHERE TagName = @OldName COLLATE NOCASE
                    """,
                    new { OldName = trimmedOld, NewName = trimmedNew },
                    txn,
                    cancellationToken: ct)).ConfigureAwait(false);
            }
            else
            {
                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT OR IGNORE INTO SuppressedCharacterTag (ImageMetaId, TagName, CreatedAt, ExcludeFromNegativeCache)
                    SELECT ImageMetaId, @NewName, CreatedAt, ExcludeFromNegativeCache
                    FROM SuppressedCharacterTag
                    WHERE TagName = @OldName COLLATE NOCASE;

                    DELETE FROM SuppressedCharacterTag
                    WHERE TagName = @OldName COLLATE NOCASE;
                    """,
                    new { OldName = trimmedOld, NewName = trimmedNew },
                    txn,
                    cancellationToken: ct)).ConfigureAwait(false);
            }

            txn.Commit();
        }, ct);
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
