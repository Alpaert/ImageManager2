using Dapper;
using ImageManager.Common.Constants;
using ImageManager.Common.Helpers;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Helpers;

namespace ImageManager.Infrastructure.Services;

/// <summary>Rebinds an existing media identity without moving files or merging identities.</summary>
public sealed class MediaRelinkService(IDbContextFactory factory,
    IThumbnailCacheService? thumbnailCache = null, IHashDataVersionTracker? versionTracker = null,
    ISimilarImageService? similarImageService = null) : IMediaRelinkService
{
    public Task<MediaRelinkResult> RelinkAsync(MediaRelinkRequest request, CancellationToken cancellationToken = default)
        => Task.Run(async () =>
        {
            var path = Path.GetFullPath(request.NewPath);
            if (!FileTypeConstants.IsMediaFile(path))
                throw new VirtualFolderOperationException(VirtualFolderError.InvalidMedia, "请选择受支持的媒体文件。");
            // Open, rather than File.Exists alone, so access denial is not reported as deletion.
            using (var probe = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                _ = probe.Length;
            var info = new FileInfo(path);
            MediaRelinkResult result;
            using (var lease = await MetadataWriteCoordinator.EnterAsync(factory, cancellationToken).ConfigureAwait(false))
            using (var connection = factory.CreateConnection())
            using (var tx = connection.BeginTransaction(deferred: false))
            {
                var media = await connection.QuerySingleOrDefaultAsync<ImageMeta>(new CommandDefinition(
                    "SELECT * FROM ImageMeta WHERE Id=@Id", new { Id = request.ImageMetaId }, tx, cancellationToken: cancellationToken));
                if (media is null || !string.Equals(media.FilePath, request.ExpectedOldPath, StringComparison.OrdinalIgnoreCase))
                    throw new VirtualFolderOperationException(VirtualFolderError.ScopeChanged, "媒体位置已发生变化，请刷新后重新定位。");
                var conflict = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
                    "SELECT Id FROM ImageMeta WHERE FilePath=@path COLLATE NOCASE AND Id<>@Id LIMIT 1",
                    new { path, media.Id }, tx, cancellationToken: cancellationToken));
                if (conflict.HasValue)
                    throw new VirtualFolderOperationException(VirtualFolderError.IdentityConflict, "该文件已被另一条媒体记录收录。原分类已保留，请选择正确的文件。");
                if (!string.Equals(media.FilePath, path, StringComparison.OrdinalIgnoreCase) && File.Exists(media.FilePath))
                    throw new VirtualFolderOperationException(VirtualFolderError.ScopeChanged, "原文件已恢复，请刷新后再操作。");
                info.Refresh();
                if (!info.Exists)
                    throw new VirtualFolderOperationException(VirtualFolderError.InvalidMedia, "所选文件已不可用。");
                var managedFolders = await connection.QueryAsync<FolderInfo>(new CommandDefinition(
                    "SELECT * FROM Folder", transaction: tx, cancellationToken: cancellationToken));
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE ImageMeta SET FilePath=@path, SourceRevision=SourceRevision+1,
                        FolderId=@physicalFolderId,
                        FileSize=@size, LastWriteTicks=@ticks, UpdatedAt=@now,
                        FileHash=NULL, PerceptualHash=NULL, HashStatus=0, AutoTagStatus=0,
                        Width=0, Height=0, Duration=NULL, ThumbnailTimestamp=NULL
                    WHERE Id=@Id;
                    DELETE FROM ImageEmbedding WHERE ImageMetaId=@Id;
                    """, new { path, physicalFolderId = ManagedFolderResolver.Resolve(path, managedFolders), size = info.Length,
                        ticks = info.LastWriteTimeUtc.Ticks, now = DateTime.UtcNow, media.Id }, tx, cancellationToken: cancellationToken));
                cancellationToken.ThrowIfCancellationRequested();
                tx.Commit();
                result = new(media.Id, media.FilePath, path, true);
            }
            versionTracker?.IncrementVersion();
            similarImageService?.InvalidateVectorSnapshots();
            foreach (var invalidatePath in new[] { result.OldPath, result.NewPath }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try { thumbnailCache?.InvalidateThumbnail(invalidatePath); }
                catch (Exception ex) { AppLogger.Warn($"重新定位后的缩略图失效通知失败 {invalidatePath}: {ex.Message}"); }
            }
            return result;
        }, cancellationToken);
}
