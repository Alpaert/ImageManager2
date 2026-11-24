using Dapper;
using ImageManager.Common.Constants;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Data.Repositories;

public partial class ImageMetaRepository
{
    public Task<Dictionary<string, int?>> GetPersonalRatingsByPathsAsync(
        IReadOnlyCollection<string> filePaths, CancellationToken cancellationToken = default)
        => Task.Run(async () =>
        {
            var result = filePaths.Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(path => path, _ => (int?)null, StringComparer.OrdinalIgnoreCase);
            cancellationToken.ThrowIfCancellationRequested();
            using var connection = _dbFactory.CreateConnection();
            foreach (var batch in result.Keys.ToArray().Chunk(400))
            {
                var rows = await connection.QueryAsync<(string FilePath, int? PersonalRating)>(
                    new CommandDefinition("SELECT FilePath, PersonalRating FROM ImageMeta WHERE FilePath COLLATE NOCASE IN @Paths",
                        new { Paths = batch }, cancellationToken: cancellationToken));
                foreach (var row in rows) result[row.FilePath] = row.PersonalRating;
            }
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }, cancellationToken);

    public Task SetPersonalRatingAsync(string filePath, int? rating, CancellationToken cancellationToken = default)
        => WritePersonalRatingsAsync(new[] { filePath }, rating, onlyUnrated: false, cancellationToken);

    public Task SetUnratedPersonalRatingsAsync(IReadOnlyCollection<string> filePaths, int rating,
        CancellationToken cancellationToken = default)
        => WritePersonalRatingsAsync(filePaths, rating, onlyUnrated: true, cancellationToken);

    private Task WritePersonalRatingsAsync(IReadOnlyCollection<string> filePaths, int? rating,
        bool onlyUnrated, CancellationToken cancellationToken)
        => Task.Run(async () =>
        {
            if (rating is < 1 or > 5 || (onlyUnrated && rating is null))
                throw new ArgumentOutOfRangeException(nameof(rating), "评分应为 1～5 分。");
            var paths = filePaths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (paths.Length == 0) throw new ArgumentException("请选择要评分的媒体。", nameof(filePaths));
            using var connection = _dbFactory.CreateConnection();
            // BeginTransaction acquires the SQLite write reservation before checking the batch.
            using var transaction = connection.BeginTransaction(deferred: false);
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = new FileInfo(path);
                if (!file.Exists || FileTypeConstants.GetFileType(path) is null)
                    throw new FileNotFoundException("评分目标已失效，请重新选择媒体。", path);
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO ImageMeta (FilePath, FileSize, LastWriteTicks, FolderId)
                    SELECT @Path, @Size, @Ticks,
                        (SELECT Id FROM Folder WHERE Path = @Directory COLLATE NOCASE LIMIT 1)
                    WHERE NOT EXISTS (SELECT 1 FROM ImageMeta WHERE FilePath = @Path COLLATE NOCASE)
                    """, new { Path = path, Size = file.Length, Ticks = file.LastWriteTimeUtc.Ticks,
                        Directory = file.DirectoryName }, transaction, cancellationToken: cancellationToken));
                var count = await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE ImageMeta SET PersonalRating = @Rating, UpdatedAt = @UpdatedAt
                    WHERE FilePath = @Path COLLATE NOCASE AND (@OnlyUnrated = 0 OR PersonalRating IS NULL)
                    """, new { Path = path, Rating = rating, OnlyUnrated = onlyUnrated ? 1 : 0,
                        UpdatedAt = DateTime.UtcNow }, transaction, cancellationToken: cancellationToken));
                if (count != 1)
                    throw new InvalidOperationException("所选媒体已有评分或记录已失效，本次批量评分未保存。请重新选择。");
            }
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
        }, cancellationToken);
}
