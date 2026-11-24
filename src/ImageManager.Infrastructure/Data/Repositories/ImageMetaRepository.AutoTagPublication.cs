using Dapper;
using ImageManager.Core.Models;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Data.Repositories;

public partial class ImageMetaRepository
{
    public async Task<int> PublishAutoTagResultsAsync(IReadOnlyList<AutoTagPublication> items,
        CancellationToken cancellationToken = default)
    {
        if (items.Count == 0) return 0;
        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory, cancellationToken);
        using var connection = _dbFactory.CreateConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        var published = 0;
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.SystemRating is < 0 or > 3)
                throw new ArgumentOutOfRangeException(nameof(items), "System rating must be between 0 and 3.");
            // The guarded write and all tag mutations share a write transaction: relink cannot
            // change the source between validation and publication, including same-path relink.
            var matched = await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE ImageMeta SET SystemRating=COALESCE(@SystemRating,SystemRating),
                    AutoTagStatus=COALESCE(@AutoTagStatus,AutoTagStatus), UpdatedAt=@Now
                WHERE Id=@ImageMetaId AND SourceRevision=@SourceRevision
                """, new { item.SystemRating, item.AutoTagStatus, item.ImageMetaId,
                    item.SourceRevision, Now = DateTime.UtcNow }, transaction, cancellationToken: cancellationToken));
            if (matched == 0) continue;

            foreach (var tagName in item.TagNames.Where(name => !string.IsNullOrWhiteSpace(name))
                         .Select(name => name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var tagId = await GetPublicationTagIdAsync(connection, transaction, tagName, cancellationToken);
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT OR IGNORE INTO ImageTag(ImageMetaId,TagId,Source)
                    VALUES(@ImageMetaId,@tagId,'AutoTag')
                    """, new { item.ImageMetaId, tagId }, transaction, cancellationToken: cancellationToken));
            }

            foreach (var translation in item.ConfirmedTranslations ?? [])
            {
                if (string.IsNullOrWhiteSpace(translation.TagName)) continue;
                var tagId = await GetPublicationTagIdAsync(connection, transaction, translation.TagName.Trim(), cancellationToken);
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE ImageTag SET Source='AutoTagConfirmed' WHERE ImageMetaId=@ImageMetaId AND TagId=@tagId;
                    INSERT OR IGNORE INTO ImageTag(ImageMetaId,TagId,Source) VALUES(@ImageMetaId,@tagId,'AutoTagConfirmed');
                    DELETE FROM ImageTag WHERE ImageMetaId=@ImageMetaId AND Source='AutoTag' AND TagId<>@tagId
                        AND TagId IN (SELECT Id FROM Tag WHERE Name=@EnglishName COLLATE NOCASE);
                    """, new { item.ImageMetaId, tagId, EnglishName = translation.EnglishName.Trim() },
                    transaction, cancellationToken: cancellationToken));
            }
            published++;
        }
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return published;
    }

    private static async Task<long> GetPublicationTagIdAsync(SqliteConnection connection,
        SqliteTransaction transaction, string name, CancellationToken cancellationToken)
        => await connection.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT OR IGNORE INTO Tag(Name) VALUES(@name);
            SELECT Id FROM Tag WHERE Name=@name;
            """, new { name }, transaction, cancellationToken: cancellationToken));
}
