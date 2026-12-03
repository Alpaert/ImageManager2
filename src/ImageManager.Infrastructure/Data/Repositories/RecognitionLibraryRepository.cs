using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using ImageManager.Common.Constants;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data.Helpers;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Data.Repositories;

public sealed class RecognitionLibraryRepository : IRecognitionLibraryRepository
{
    private readonly IDbContextFactory _dbFactory;
    private readonly IImageEmbeddingRepository _embeddingRepo;

    public RecognitionLibraryRepository(
        IDbContextFactory dbFactory,
        IImageEmbeddingRepository embeddingRepo)
    {
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
        _embeddingRepo = embeddingRepo ?? throw new ArgumentNullException(nameof(embeddingRepo));
    }

    public Task SyncExistingStoreEntriesAsync(
        LibraryBuildTarget target,
        IReadOnlyDictionary<string, int> storeCounts,
        string? modelVersion,
        CancellationToken ct = default)
    {
        if (storeCounts == null || storeCounts.Count == 0)
            return Task.CompletedTask;

        var targetStr = ToDbTarget(target);
        return WriteAsync(async (conn, txn, token) =>
        {
            var existingNames = (await conn.QueryAsync<string>(Cmd(
                "SELECT Name FROM RecognitionLibraryEntry WHERE Target = @Target",
                new { Target = targetStr }, txn, token)).ConfigureAwait(false))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var nowUtc = DateTime.UtcNow.ToString("o");
            foreach (var (rawName, count) in storeCounts)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(rawName))
                    continue;

                var name = rawName.Trim();
                if (existingNames.Contains(name))
                    continue;

                await conn.ExecuteAsync(Cmd("""
                    INSERT OR IGNORE INTO RecognitionLibraryEntry
                        (Target, Name, IsBuilt, BuiltSampleCount, BuiltSignature, BuiltModelVersion, BuiltAtUtc, CreatedAt, UpdatedAt)
                    VALUES
                        (@Target, @Name, 1, @BuiltSampleCount, NULL, @ModelVersion, @NowUtc, @NowUtc, @NowUtc)
                    """,
                    new
                    {
                        Target = targetStr,
                        Name = name,
                        BuiltSampleCount = count,
                        ModelVersion = modelVersion,
                        NowUtc = nowUtc
                    },
                    txn, token)).ConfigureAwait(false);
                existingNames.Add(name);
            }

            return 0;
        }, ct);
    }

    public async Task<IReadOnlyList<RecognitionEntrySummary>> GetEntrySummariesAsync(
        LibraryBuildTarget target,
        CancellationToken ct = default)
    {
        var hitSources = target == LibraryBuildTarget.Artist
            ? new[] { KaloscopeArtistConstants.SelfTrainedTagSource, KaloscopeArtistConstants.BuiltInTagSource }
            : new[] { "CharacterEmbedding" };

        var hitCountsTask = _embeddingRepo.GetTagHitCountsBySourceAsync(hitSources, ct);
        var snapshotData = await LoadTargetSnapshotDataAsync(target, entryIdFilter: null, ct).ConfigureAwait(false);
        var hitCounts = await hitCountsTask.ConfigureAwait(false);

        return await Task.Run(() =>
        {
            var list = new List<RecognitionEntrySummary>(snapshotData.Entries.Count);
            foreach (var row in snapshotData.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var resolved = ResolveEntry(row, snapshotData, hitCounts);
                list.Add(resolved.Summary);
            }
            return (IReadOnlyList<RecognitionEntrySummary>)list;
        }, ct).ConfigureAwait(false);
    }

    public async Task<RecognitionEntryDetail?> GetEntryDetailAsync(
        long entryId,
        CancellationToken ct = default)
    {
        var metaRow = await ReadAsync(async (conn, txn, token) =>
            await conn.QuerySingleOrDefaultAsync<EntryDbRow>(Cmd(
                "SELECT * FROM RecognitionLibraryEntry WHERE Id = @Id",
                new { Id = entryId }, txn, token)).ConfigureAwait(false), ct).ConfigureAwait(false);

        if (metaRow == null)
            return null;

        var target = FromDbTarget(metaRow.Target);
        var hitSources = target == LibraryBuildTarget.Artist
            ? new[] { KaloscopeArtistConstants.SelfTrainedTagSource, KaloscopeArtistConstants.BuiltInTagSource }
            : new[] { "CharacterEmbedding" };

        var hitCountsTask = _embeddingRepo.GetTagHitCountsBySourceAsync(hitSources, ct);
        var snapshotData = await LoadTargetSnapshotDataAsync(target, entryIdFilter: entryId, ct).ConfigureAwait(false);
        var hitCounts = await hitCountsTask.ConfigureAwait(false);

        var entry = snapshotData.Entries.FirstOrDefault(e => e.Id == entryId);
        if (entry == null)
            return null;

        return await Task.Run(() => ResolveEntry(entry, snapshotData, hitCounts), ct).ConfigureAwait(false);
    }

    public Task<RecognitionEntrySummary> CreateEntryAsync(
        LibraryBuildTarget target,
        string name,
        CancellationToken ct = default)
    {
        var normalizedName = ValidateEntryName(name);
        var targetStr = ToDbTarget(target);

        return WriteAsync(async (conn, txn, token) =>
        {
            var existing = await conn.QuerySingleOrDefaultAsync<EntryDbRow>(Cmd("""
                SELECT * FROM RecognitionLibraryEntry
                WHERE Target = @Target AND Name = @Name COLLATE NOCASE
                """,
                new { Target = targetStr, Name = normalizedName }, txn, token)).ConfigureAwait(false);

            if (existing != null)
                throw new InvalidOperationException($"条目「{existing.Name}」已存在");

            var nowUtc = DateTime.UtcNow.ToString("o");
            var id = await conn.ExecuteScalarAsync<long>(Cmd("""
                INSERT INTO RecognitionLibraryEntry
                    (Target, Name, IsBuilt, BuiltSampleCount, CreatedAt, UpdatedAt)
                VALUES
                    (@Target, @Name, 0, 0, @NowUtc, @NowUtc);
                SELECT last_insert_rowid();
                """,
                new { Target = targetStr, Name = normalizedName, NowUtc = nowUtc }, txn, token)).ConfigureAwait(false);

            return new RecognitionEntrySummary(
                Id: id,
                Target: target,
                Name: normalizedName,
                IsBuilt: false,
                BuiltSampleCount: 0,
                BuiltSignature: null,
                BuiltModelVersion: null,
                BuiltAtUtc: null,
                FolderCount: 0,
                FolderImageCount: 0,
                DirectLinkCount: 0,
                CollectionCount: 0,
                CollectionImageCount: 0,
                DedupSampleCount: 0,
                CurrentSignature: ComputeSignature(Array.Empty<(string, long, long)>()),
                SyncState: RecognitionEntrySyncState.Empty,
                MatchedTagCount: 0);
        }, ct);
    }

    public async Task<RecognitionEntrySummary> RenameEntryAsync(
        long entryId,
        string newName,
        CancellationToken ct = default)
    {
        var normalizedName = ValidateEntryName(newName);

        await WriteAsync(async (conn, txn, token) =>
        {
            var row = await conn.QuerySingleOrDefaultAsync<EntryDbRow>(Cmd(
                "SELECT * FROM RecognitionLibraryEntry WHERE Id = @Id",
                new { Id = entryId }, txn, token)).ConfigureAwait(false)
                ?? throw new InvalidOperationException("条目不存在");

            var conflict = await conn.ExecuteScalarAsync<long?>(Cmd("""
                SELECT Id FROM RecognitionLibraryEntry
                WHERE Target = @Target AND Name = @Name COLLATE NOCASE AND Id <> @Id
                """,
                new { row.Target, Name = normalizedName, Id = entryId }, txn, token)).ConfigureAwait(false);

            if (conflict.HasValue)
                throw new InvalidOperationException($"已存在名为「{normalizedName}」的条目");

            await conn.ExecuteAsync(Cmd("""
                UPDATE RecognitionLibraryEntry
                SET Name = @Name, UpdatedAt = @NowUtc
                WHERE Id = @Id
                """,
                new { Id = entryId, Name = normalizedName, NowUtc = DateTime.UtcNow.ToString("o") },
                txn, token)).ConfigureAwait(false);

            return 0;
        }, ct).ConfigureAwait(false);

        var detail = await GetEntryDetailAsync(entryId, ct).ConfigureAwait(false);
        return detail?.Summary ?? throw new InvalidOperationException("条目不存在");
    }

    public Task DeleteEntryAsync(long entryId, CancellationToken ct = default)
        => WriteAsync(async (conn, txn, token) =>
        {
            await conn.ExecuteAsync(Cmd(
                "DELETE FROM RecognitionLibraryEntry WHERE Id = @Id",
                new { Id = entryId }, txn, token)).ConfigureAwait(false);
            return 0;
        }, ct);

    public Task<RecognitionFolderBinding> BindFolderAsync(
        long entryId,
        string folderPath,
        bool includeSubdirs = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            throw new ArgumentException("文件夹路径不能为空", nameof(folderPath));

        var fullPath = NormalizeDirectoryPath(folderPath);
        return WriteAsync(async (conn, txn, token) =>
        {
            await RequireEntryAsync(conn, txn, entryId, token).ConfigureAwait(false);

            var existing = await conn.QuerySingleOrDefaultAsync<FolderDbRow>(Cmd("""
                SELECT * FROM RecognitionLibraryFolder
                WHERE EntryId = @EntryId AND FolderPath = @FolderPath COLLATE NOCASE
                """,
                new { EntryId = entryId, FolderPath = fullPath }, txn, token)).ConfigureAwait(false);

            if (existing != null)
            {
                if ((existing.IncludeSubdirs != 0) != includeSubdirs)
                {
                    await conn.ExecuteAsync(Cmd(
                        "UPDATE RecognitionLibraryFolder SET IncludeSubdirs = @Inc WHERE Id = @Id",
                        new { Id = existing.Id, Inc = includeSubdirs ? 1 : 0 }, txn, token)).ConfigureAwait(false);
                }

                return new RecognitionFolderBinding(existing.Id, entryId, existing.FolderPath, includeSubdirs);
            }

            var id = await conn.ExecuteScalarAsync<long>(Cmd("""
                INSERT INTO RecognitionLibraryFolder (EntryId, FolderPath, IncludeSubdirs, CreatedAt)
                VALUES (@EntryId, @FolderPath, @Inc, @NowUtc);
                SELECT last_insert_rowid();
                """,
                new
                {
                    EntryId = entryId,
                    FolderPath = fullPath,
                    Inc = includeSubdirs ? 1 : 0,
                    NowUtc = DateTime.UtcNow.ToString("o")
                }, txn, token)).ConfigureAwait(false);

            await TouchEntryUpdatedAtAsync(conn, txn, entryId, token).ConfigureAwait(false);
            return new RecognitionFolderBinding(id, entryId, fullPath, includeSubdirs);
        }, ct);
    }

    public Task UpdateFolderIncludeSubdirsAsync(
        long folderBindingId,
        bool includeSubdirs,
        CancellationToken ct = default)
        => WriteAsync(async (conn, txn, token) =>
        {
            var entryId = await conn.ExecuteScalarAsync<long?>(Cmd(
                "SELECT EntryId FROM RecognitionLibraryFolder WHERE Id = @Id",
                new { Id = folderBindingId }, txn, token)).ConfigureAwait(false);

            if (!entryId.HasValue)
                return 0;

            await conn.ExecuteAsync(Cmd(
                "UPDATE RecognitionLibraryFolder SET IncludeSubdirs = @Inc WHERE Id = @Id",
                new { Id = folderBindingId, Inc = includeSubdirs ? 1 : 0 }, txn, token)).ConfigureAwait(false);

            await TouchEntryUpdatedAtAsync(conn, txn, entryId.Value, token).ConfigureAwait(false);
            return 1;
        }, ct);

    public Task UnbindFolderAsync(long folderBindingId, CancellationToken ct = default)
        => WriteAsync(async (conn, txn, token) =>
        {
            var entryId = await conn.ExecuteScalarAsync<long?>(Cmd(
                "SELECT EntryId FROM RecognitionLibraryFolder WHERE Id = @Id",
                new { Id = folderBindingId }, txn, token)).ConfigureAwait(false);

            await conn.ExecuteAsync(Cmd(
                "DELETE FROM RecognitionLibraryFolder WHERE Id = @Id",
                new { Id = folderBindingId }, txn, token)).ConfigureAwait(false);

            if (entryId.HasValue)
                await TouchEntryUpdatedAtAsync(conn, txn, entryId.Value, token).ConfigureAwait(false);
            return 0;
        }, ct);

    public async Task<int> ImportRootFoldersAsEntriesAsync(
        LibraryBuildTarget target,
        string rootDirectory,
        bool includeSubdirs = false,
        CancellationToken ct = default)
    {
        var subDirs = await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
                throw new DirectoryNotFoundException($"参考根目录不存在: {rootDirectory}");
            return Directory.GetDirectories(rootDirectory);
        }, CancellationToken.None).ConfigureAwait(false);
        if (subDirs.Length == 0)
            return 0;

        var targetStr = ToDbTarget(target);
        return await WriteAsync(async (conn, txn, token) =>
        {
            var nowUtc = DateTime.UtcNow.ToString("o");
            var existingEntries = (await conn.QueryAsync<EntryDbRow>(Cmd(
                "SELECT * FROM RecognitionLibraryEntry WHERE Target = @Target",
                new { Target = targetStr }, txn, token)).ConfigureAwait(false))
                .ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);

            int boundCount = 0;
            foreach (var dir in subDirs)
            {
                token.ThrowIfCancellationRequested();
                var dirName = Path.GetFileName(dir);
                if (string.IsNullOrWhiteSpace(dirName))
                    continue;

                if (!existingEntries.TryGetValue(dirName, out var entry))
                {
                    var newId = await conn.ExecuteScalarAsync<long>(Cmd("""
                        INSERT INTO RecognitionLibraryEntry
                            (Target, Name, IsBuilt, BuiltSampleCount, CreatedAt, UpdatedAt)
                        VALUES
                            (@Target, @Name, 0, 0, @NowUtc, @NowUtc);
                        SELECT last_insert_rowid();
                        """,
                        new { Target = targetStr, Name = dirName, NowUtc = nowUtc }, txn, token)).ConfigureAwait(false);

                    entry = new EntryDbRow
                    {
                        Id = newId,
                        Target = targetStr,
                        Name = dirName
                    };
                    existingEntries[dirName] = entry;
                }

                var normalizedDir = NormalizeDirectoryPath(dir);
                var inserted = await conn.ExecuteAsync(Cmd("""
                    INSERT OR IGNORE INTO RecognitionLibraryFolder
                        (EntryId, FolderPath, IncludeSubdirs, CreatedAt)
                    VALUES
                        (@EntryId, @FolderPath, @Inc, @NowUtc)
                    """,
                    new
                    {
                        EntryId = entry.Id,
                        FolderPath = normalizedDir,
                        Inc = includeSubdirs ? 1 : 0,
                        NowUtc = nowUtc
                    }, txn, token)).ConfigureAwait(false);

                if (inserted > 0)
                    await TouchEntryUpdatedAtAsync(conn, txn, entry.Id, token).ConfigureAwait(false);

                boundCount++;
            }

            return boundCount;
        }, ct);
    }

    public Task<RecognitionLinkAddResult> AddDirectImageLinksAsync(
        long entryId,
        IReadOnlyCollection<MediaReference> media,
        CancellationToken ct = default)
    {
        if (media == null || media.Count == 0)
            throw new ArgumentException("请选择要链接的图片", nameof(media));

        return WriteAsync(async (conn, txn, token) =>
        {
            var entry = await RequireEntryAsync(conn, txn, entryId, token).ConfigureAwait(false);
            var managedFolders = (await conn.QueryAsync<FolderInfo>(Cmd(
                "SELECT * FROM Folder", null, txn, token)).ConfigureAwait(false)).ToArray();

            var seenMediaIds = new HashSet<long>();
            int added = 0;
            var nowUtc = DateTime.UtcNow.ToString("o");

            foreach (var reference in media)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(reference.FilePath) ||
                    !FileTypeConstants.IsImageFile(reference.FilePath))
                    continue;

                var existing = reference.ImageMetaId is { } id
                    ? await conn.QuerySingleOrDefaultAsync<ImageMeta>(Cmd(
                        "SELECT * FROM ImageMeta WHERE Id = @Id", new { Id = id }, txn, token)).ConfigureAwait(false)
                    : await conn.QuerySingleOrDefaultAsync<ImageMeta>(Cmd(
                        "SELECT * FROM ImageMeta WHERE FilePath = @Path COLLATE NOCASE",
                        new { Path = Path.GetFullPath(reference.FilePath) }, txn, token)).ConfigureAwait(false);

                var path = existing?.FilePath ?? Path.GetFullPath(reference.FilePath);
                var info = new FileInfo(path);
                if (!info.Exists || !FileTypeConstants.IsImageFile(path))
                    continue;

                long mediaId;
                if (existing == null)
                {
                    mediaId = await conn.ExecuteScalarAsync<long>(Cmd("""
                        INSERT INTO ImageMeta (FilePath, FileSize, LastWriteTicks, FolderId)
                        VALUES (@Path, @Size, @Ticks, @FolderId);
                        SELECT last_insert_rowid();
                        """,
                        new
                        {
                            Path = path,
                            Size = info.Length,
                            Ticks = info.LastWriteTimeUtc.Ticks,
                            FolderId = ManagedFolderResolver.Resolve(path, managedFolders)
                        }, txn, token)).ConfigureAwait(false);
                }
                else
                {
                    mediaId = existing.Id;
                }

                if (!seenMediaIds.Add(mediaId))
                    continue;

                added += await conn.ExecuteAsync(Cmd("""
                    INSERT INTO RecognitionLibraryImageLink (EntryId, ImageMetaId, CreatedAt)
                    VALUES (@EntryId, @ImageMetaId, @NowUtc)
                    ON CONFLICT(EntryId, ImageMetaId) DO NOTHING
                    """,
                    new { EntryId = entryId, ImageMetaId = mediaId, NowUtc = nowUtc }, txn, token)).ConfigureAwait(false);
            }

            if (added > 0)
                await TouchEntryUpdatedAtAsync(conn, txn, entryId, token).ConfigureAwait(false);

            return new RecognitionLinkAddResult(
                EntryId: entry.Id,
                EntryName: entry.Name,
                RequestedCount: seenMediaIds.Count,
                AddedCount: added,
                DuplicateCount: Math.Max(0, seenMediaIds.Count - added));
        }, ct);
    }

    public Task RemoveDirectImageLinkAsync(
        long entryId,
        long imageMetaId,
        CancellationToken ct = default)
        => WriteAsync(async (conn, txn, token) =>
        {
            var removed = await conn.ExecuteAsync(Cmd("""
                DELETE FROM RecognitionLibraryImageLink
                WHERE EntryId = @EntryId AND ImageMetaId = @ImageMetaId
                """,
                new { EntryId = entryId, ImageMetaId = imageMetaId }, txn, token)).ConfigureAwait(false);

            if (removed > 0)
                await TouchEntryUpdatedAtAsync(conn, txn, entryId, token).ConfigureAwait(false);
            return removed;
        }, ct);

    public Task BindCollectionAsync(
        long entryId,
        long virtualFolderId,
        bool includeSubdirs = true,
        CancellationToken ct = default)
        => WriteAsync(async (conn, txn, token) =>
        {
            await RequireEntryAsync(conn, txn, entryId, token).ConfigureAwait(false);
            var exists = await conn.ExecuteScalarAsync<int>(Cmd(
                "SELECT COUNT(*) FROM VirtualFolder WHERE Id = @Id",
                new { Id = virtualFolderId }, txn, token)).ConfigureAwait(false);
            if (exists != 1)
                throw new InvalidOperationException("所选合集已不存在");

            await conn.ExecuteAsync(Cmd("""
                INSERT INTO RecognitionLibraryCollectionLink (EntryId, VirtualFolderId, IncludeSubdirs, CreatedAt)
                VALUES (@EntryId, @VirtualFolderId, @Inc, @NowUtc)
                ON CONFLICT(EntryId, VirtualFolderId) DO UPDATE SET IncludeSubdirs = excluded.IncludeSubdirs
                """,
                new
                {
                    EntryId = entryId,
                    VirtualFolderId = virtualFolderId,
                    Inc = includeSubdirs ? 1 : 0,
                    NowUtc = DateTime.UtcNow.ToString("o")
                }, txn, token)).ConfigureAwait(false);

            await TouchEntryUpdatedAtAsync(conn, txn, entryId, token).ConfigureAwait(false);
            return 0;
        }, ct);

    public Task UnbindCollectionAsync(
        long entryId,
        long virtualFolderId,
        CancellationToken ct = default)
        => WriteAsync(async (conn, txn, token) =>
        {
            var removed = await conn.ExecuteAsync(Cmd("""
                DELETE FROM RecognitionLibraryCollectionLink
                WHERE EntryId = @EntryId AND VirtualFolderId = @VirtualFolderId
                """,
                new { EntryId = entryId, VirtualFolderId = virtualFolderId }, txn, token)).ConfigureAwait(false);

            if (removed > 0)
                await TouchEntryUpdatedAtAsync(conn, txn, entryId, token).ConfigureAwait(false);
            return removed;
        }, ct);

    public Task<int> ConvertCollectionToDirectLinksAsync(
        long entryId,
        long virtualFolderId,
        bool includeSubdirs = true,
        CancellationToken ct = default)
        => WriteAsync(async (conn, txn, token) =>
        {
            await RequireEntryAsync(conn, txn, entryId, token).ConfigureAwait(false);

            var members = (await conn.QueryAsync<(long ImageMetaId, string FilePath)>(Cmd("""
                WITH RECURSIVE scope(Id) AS (
                    SELECT Id FROM VirtualFolder WHERE Id = @Root
                    UNION ALL
                    SELECT vf.Id FROM VirtualFolder vf JOIN scope s ON vf.ParentId = s.Id
                    WHERE @Recursive = 1
                )
                SELECT DISTINCT im.Id AS ImageMetaId, im.FilePath
                FROM VirtualFolderMember vfm
                INNER JOIN scope s ON s.Id = vfm.VirtualFolderId
                INNER JOIN ImageMeta im ON im.Id = vfm.ImageMetaId
                WHERE im.FilePath IS NOT NULL
                """,
                new { Root = virtualFolderId, Recursive = includeSubdirs ? 1 : 0 }, txn, token)).ConfigureAwait(false)).ToList();

            var nowUtc = DateTime.UtcNow.ToString("o");
            int added = 0;
            foreach (var member in members)
            {
                token.ThrowIfCancellationRequested();
                if (!FileTypeConstants.IsImageFile(member.FilePath) || !File.Exists(member.FilePath))
                    continue;

                added += await conn.ExecuteAsync(Cmd("""
                    INSERT INTO RecognitionLibraryImageLink (EntryId, ImageMetaId, CreatedAt)
                    VALUES (@EntryId, @ImageMetaId, @NowUtc)
                    ON CONFLICT(EntryId, ImageMetaId) DO NOTHING
                    """,
                    new { EntryId = entryId, member.ImageMetaId, NowUtc = nowUtc }, txn, token)).ConfigureAwait(false);
            }

            await conn.ExecuteAsync(Cmd("""
                DELETE FROM RecognitionLibraryCollectionLink
                WHERE EntryId = @EntryId AND VirtualFolderId = @VirtualFolderId
                """,
                new { EntryId = entryId, VirtualFolderId = virtualFolderId }, txn, token)).ConfigureAwait(false);

            await TouchEntryUpdatedAtAsync(conn, txn, entryId, token).ConfigureAwait(false);
            return added;
        }, ct);

    public Task<IReadOnlyList<RecognitionVirtualFolderOption>> GetAvailableCollectionsAsync(
        CancellationToken ct = default)
        => ReadAsync<IReadOnlyList<RecognitionVirtualFolderOption>>(async (conn, txn, token) =>
        {
            var folders = (await conn.QueryAsync<VirtualFolderInfo>(Cmd(
                "SELECT Id, ParentId, Name, SortOrder, LastPageIndex FROM VirtualFolder",
                null, txn, token)).ConfigureAwait(false)).ToList();

            if (folders.Count == 0)
                return Array.Empty<RecognitionVirtualFolderOption>();

            var memberPairs = (await conn.QueryAsync<(long VirtualFolderId, long ImageMetaId, string FilePath)>(Cmd("""
                SELECT vfm.VirtualFolderId, vfm.ImageMetaId, im.FilePath
                FROM VirtualFolderMember vfm
                INNER JOIN ImageMeta im ON im.Id = vfm.ImageMetaId
                WHERE im.FilePath IS NOT NULL
                """, null, txn, token)).ConfigureAwait(false)).ToList();

            var byId = folders.ToDictionary(f => f.Id);
            var childrenByParent = folders.Where(f => f.ParentId.HasValue)
                .ToLookup(f => f.ParentId!.Value, f => f.Id);
            var directMembers = new Dictionary<long, HashSet<long>>();
            foreach (var (vfId, mediaId, path) in memberPairs)
            {
                if (!FileTypeConstants.IsImageFile(path))
                    continue;
                if (!directMembers.TryGetValue(vfId, out var set))
                {
                    set = new HashSet<long>();
                    directMembers[vfId] = set;
                }
                set.Add(mediaId);
            }

            var pathCache = new Dictionary<long, string>();
            string GetFullPath(long id)
            {
                if (pathCache.TryGetValue(id, out var cached))
                    return cached;

                var names = new List<string>();
                var visited = new HashSet<long>();
                long? cur = id;
                while (cur.HasValue && byId.TryGetValue(cur.Value, out var node) && visited.Add(cur.Value))
                {
                    names.Add(node.Name);
                    cur = node.ParentId;
                }
                names.Reverse();
                var full = string.Join(" / ", names);
                pathCache[id] = full;
                return full;
            }

            int CountSubtreeImages(long rootId)
            {
                var ids = new HashSet<long>();
                var stack = new Stack<long>();
                var visitedFolders = new HashSet<long>();
                stack.Push(rootId);
                while (stack.TryPop(out var cur))
                {
                    if (!visitedFolders.Add(cur))
                        continue;
                    if (directMembers.TryGetValue(cur, out var set))
                        ids.UnionWith(set);
                    foreach (var childId in childrenByParent[cur])
                        stack.Push(childId);
                }
                return ids.Count;
            }

            return folders
                .Select(f => new RecognitionVirtualFolderOption(
                    f.Id,
                    f.Name,
                    GetFullPath(f.Id),
                    CountSubtreeImages(f.Id)))
                .OrderBy(o => o.FullPath, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }, ct);

    public Task MarkEntriesBuiltAsync(
        IReadOnlyList<(long EntryId, int SampleCount, string Signature, string ModelVersion)> updates,
        CancellationToken ct = default)
    {
        if (updates == null || updates.Count == 0)
            return Task.CompletedTask;

        return WriteAsync(async (conn, txn, token) =>
        {
            var nowUtc = DateTime.UtcNow.ToString("o");
            foreach (var (entryId, sampleCount, signature, modelVersion) in updates)
            {
                token.ThrowIfCancellationRequested();
                await conn.ExecuteAsync(Cmd("""
                    UPDATE RecognitionLibraryEntry
                    SET IsBuilt = 1,
                        BuiltSampleCount = @SampleCount,
                        BuiltSignature = @Signature,
                        BuiltModelVersion = @ModelVersion,
                        BuiltAtUtc = @NowUtc,
                        UpdatedAt = @NowUtc
                    WHERE Id = @EntryId
                    """,
                    new
                    {
                        EntryId = entryId,
                        SampleCount = sampleCount,
                        Signature = signature,
                        ModelVersion = modelVersion,
                        NowUtc = nowUtc
                    }, txn, token)).ConfigureAwait(false);
            }

            return 0;
        }, ct);
    }

    private async Task<TargetSnapshotData> LoadTargetSnapshotDataAsync(
        LibraryBuildTarget target,
        long? entryIdFilter,
        CancellationToken ct)
    {
        var targetStr = ToDbTarget(target);
        return await ReadAsync(async (conn, txn, token) =>
        {
            var entries = entryIdFilter.HasValue
                ? (await conn.QueryAsync<EntryDbRow>(Cmd(
                    "SELECT * FROM RecognitionLibraryEntry WHERE Id = @EntryId",
                    new { EntryId = entryIdFilter.Value }, txn, token)).ConfigureAwait(false)).ToList()
                : (await conn.QueryAsync<EntryDbRow>(Cmd(
                    "SELECT * FROM RecognitionLibraryEntry WHERE Target = @Target ORDER BY IsBuilt DESC, Name COLLATE NOCASE",
                    new { Target = targetStr }, txn, token)).ConfigureAwait(false)).ToList();

            if (entries.Count == 0)
                return new TargetSnapshotData(entries, [], [], [], [], new Dictionary<long, VirtualFolderInfo>());

            var entryIds = entries.Select(e => e.Id).ToArray();
            var folders = new List<FolderDbRow>();
            var directLinks = new List<DirectLinkDbRow>();
            var collectionLinks = new List<CollectionLinkDbRow>();

            foreach (var chunk in entryIds.Chunk(500))
            {
                folders.AddRange(await conn.QueryAsync<FolderDbRow>(Cmd(
                    "SELECT * FROM RecognitionLibraryFolder WHERE EntryId IN @Ids ORDER BY Id",
                    new { Ids = chunk }, txn, token)).ConfigureAwait(false));

                directLinks.AddRange(await conn.QueryAsync<DirectLinkDbRow>(Cmd("""
                    SELECT l.EntryId, l.ImageMetaId, im.FilePath
                    FROM RecognitionLibraryImageLink l
                    INNER JOIN ImageMeta im ON im.Id = l.ImageMetaId
                    WHERE l.EntryId IN @Ids
                    ORDER BY l.CreatedAt DESC, l.ImageMetaId
                    """, new { Ids = chunk }, txn, token)).ConfigureAwait(false));

                collectionLinks.AddRange(await conn.QueryAsync<CollectionLinkDbRow>(Cmd("""
                    SELECT cl.EntryId, cl.VirtualFolderId, vf.Name AS CollectionName, cl.IncludeSubdirs
                    FROM RecognitionLibraryCollectionLink cl
                    INNER JOIN VirtualFolder vf ON vf.Id = cl.VirtualFolderId
                    WHERE cl.EntryId IN @Ids
                    ORDER BY vf.Name COLLATE NOCASE
                    """, new { Ids = chunk }, txn, token)).ConfigureAwait(false));
            }

            var allVfs = collectionLinks.Count > 0
                ? (await conn.QueryAsync<VirtualFolderInfo>(Cmd(
                    "SELECT Id, ParentId, Name, SortOrder, LastPageIndex FROM VirtualFolder",
                    null, txn, token)).ConfigureAwait(false)).ToDictionary(v => v.Id)
                : new Dictionary<long, VirtualFolderInfo>();

            var vfMembers = collectionLinks.Count > 0
                ? (await conn.QueryAsync<(long VirtualFolderId, long ImageMetaId, string FilePath)>(Cmd("""
                    SELECT vfm.VirtualFolderId, vfm.ImageMetaId, im.FilePath
                    FROM VirtualFolderMember vfm
                    INNER JOIN ImageMeta im ON im.Id = vfm.ImageMetaId
                    WHERE im.FilePath IS NOT NULL
                    ORDER BY vfm.ImageMetaId
                    """, null, txn, token)).ConfigureAwait(false)).ToList()
                : new List<(long VirtualFolderId, long ImageMetaId, string FilePath)>();

            return new TargetSnapshotData(entries, folders, directLinks, collectionLinks, vfMembers, allVfs);
        }, ct).ConfigureAwait(false);
    }

    private static RecognitionEntryDetail ResolveEntry(
        EntryDbRow entryRow,
        TargetSnapshotData data,
        IReadOnlyDictionary<string, int> hitCounts)
    {
        var target = FromDbTarget(entryRow.Target);
        var entryFolders = data.Folders.Where(f => f.EntryId == entryRow.Id).ToList();
        var entryLinks = data.DirectLinks.Where(l => l.EntryId == entryRow.Id).ToList();
        var entryCollections = data.Collections.Where(c => c.EntryId == entryRow.Id).ToList();

        // Key: normalized full path -> (Sample, Length, LastWriteTicks)
        var dedupMap = new Dictionary<string, (RecognitionResolvedSample Sample, long FileSize, long Ticks)>(StringComparer.OrdinalIgnoreCase);

        void TryAddCandidate(string rawPath, long? mediaId, RecognitionSampleSourceKind kind, string label)
        {
            if (string.IsNullOrWhiteSpace(rawPath) || !FileTypeConstants.IsImageFile(rawPath))
                return;

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(rawPath);
            }
            catch
            {
                return;
            }

            if (dedupMap.TryGetValue(fullPath, out var existing))
            {
                // Priority: DirectLink > Folder > Collection (so direct links stay unlinkable in preview)
                if ((int)kind == (int)RecognitionSampleSourceKind.DirectLink &&
                    existing.Sample.SourceKind != RecognitionSampleSourceKind.DirectLink)
                {
                    dedupMap[fullPath] = (
                        new RecognitionResolvedSample(fullPath, mediaId ?? existing.Sample.ImageMetaId, kind, label),
                        existing.FileSize,
                        existing.Ticks);
                }
                return;
            }

            try
            {
                var info = new FileInfo(fullPath);
                if (!info.Exists)
                    return;

                dedupMap[fullPath] = (
                    new RecognitionResolvedSample(fullPath, mediaId, kind, label),
                    info.Length,
                    info.LastWriteTimeUtc.Ticks);
            }
            catch
            {
                // Skip unreadable files
            }
        }

        // 1. Direct links
        var directLinkItems = new List<RecognitionDirectLinkItem>(entryLinks.Count);
        foreach (var link in entryLinks)
        {
            bool exists = false;
            try { exists = !string.IsNullOrWhiteSpace(link.FilePath) && File.Exists(link.FilePath); } catch { }
            directLinkItems.Add(new RecognitionDirectLinkItem(entryRow.Id, link.ImageMetaId, link.FilePath, exists));
            if (exists)
                TryAddCandidate(link.FilePath, link.ImageMetaId, RecognitionSampleSourceKind.DirectLink, "直链");
        }

        // 2. Local folders
        var folderBindings = new List<RecognitionFolderBinding>(entryFolders.Count);
        int folderRawCount = 0;
        foreach (var f in entryFolders)
        {
            bool inc = f.IncludeSubdirs != 0;
            folderBindings.Add(new RecognitionFolderBinding(f.Id, f.EntryId, f.FolderPath, inc));
            if (!Directory.Exists(f.FolderPath))
                continue;

            try
            {
                var option = inc ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                foreach (var file in Directory.EnumerateFiles(f.FolderPath, "*.*", option))
                {
                    if (!FileTypeConstants.IsImageFile(file))
                        continue;
                    folderRawCount++;
                    TryAddCandidate(file, null, RecognitionSampleSourceKind.Folder, "文件夹");
                }
            }
            catch
            {
                // Ignore directory enumeration failure
            }
        }

        // 3. Bound VirtualFolder collections
        var collectionBindings = new List<RecognitionCollectionBinding>(entryCollections.Count);
        int collectionRawCount = 0;
        if (entryCollections.Count > 0)
        {
            var childrenByParent = data.AllVirtualFolders.Values
                .Where(v => v.ParentId.HasValue)
                .ToLookup(v => v.ParentId!.Value, v => v.Id);

            string BuildColPath(long id)
            {
                var parts = new List<string>();
                var visited = new HashSet<long>();
                long? cur = id;
                while (cur.HasValue && data.AllVirtualFolders.TryGetValue(cur.Value, out var node) && visited.Add(cur.Value))
                {
                    parts.Add(node.Name);
                    cur = node.ParentId;
                }
                parts.Reverse();
                return string.Join(" / ", parts);
            }

            foreach (var col in entryCollections)
            {
                bool inc = col.IncludeSubdirs != 0;
                var scopeIds = new HashSet<long> { col.VirtualFolderId };
                if (inc)
                {
                    var stack = new Stack<long>();
                    stack.Push(col.VirtualFolderId);
                    while (stack.TryPop(out var cur))
                    {
                        foreach (var childId in childrenByParent[cur])
                        {
                            if (scopeIds.Add(childId))
                                stack.Push(childId);
                        }
                    }
                }

                var seenInCollection = new HashSet<long>();
                foreach (var (vfId, mediaId, filePath) in data.VirtualMembers)
                {
                    if (!scopeIds.Contains(vfId) || !FileTypeConstants.IsImageFile(filePath))
                        continue;
                    if (!seenInCollection.Add(mediaId))
                        continue;
                    collectionRawCount++;
                    TryAddCandidate(filePath, mediaId, RecognitionSampleSourceKind.Collection, $"合集:{col.CollectionName}");
                }

                collectionBindings.Add(new RecognitionCollectionBinding(
                    EntryId: entryRow.Id,
                    VirtualFolderId: col.VirtualFolderId,
                    CollectionName: col.CollectionName,
                    CollectionPath: BuildColPath(col.VirtualFolderId),
                    IncludeSubdirs: inc,
                    CurrentImageCount: seenInCollection.Count));
            }
        }

        var resolvedList = dedupMap.Values
            .Select(v => v.Sample)
            .OrderBy(s => s.SourceKind)
            .ThenBy(s => s.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sigInputs = dedupMap
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => (kv.Key, kv.Value.FileSize, kv.Value.Ticks))
            .ToList();
        var currentSig = ComputeSignature(sigInputs);

        bool isBuilt = entryRow.IsBuilt != 0;
        int dedupCount = resolvedList.Count;
        RecognitionEntrySyncState syncState;
        if (dedupCount == 0)
        {
            // Legacy store entry imported before explicit source links were recorded stays Synced until edited.
            syncState = isBuilt &&
                        entryRow.BuiltSignature == null &&
                        folderBindings.Count == 0 &&
                        collectionBindings.Count == 0 &&
                        directLinkItems.Count == 0
                ? RecognitionEntrySyncState.Synced
                : RecognitionEntrySyncState.Empty;
        }
        else if (!isBuilt)
        {
            syncState = RecognitionEntrySyncState.Pending;
        }
        else if (!string.Equals(entryRow.BuiltSignature, currentSig, StringComparison.Ordinal))
        {
            syncState = RecognitionEntrySyncState.Changed;
        }
        else
        {
            syncState = RecognitionEntrySyncState.Synced;
        }

        DateTime? builtAtUtc = DateTime.TryParse(
            entryRow.BuiltAtUtc,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsedDt)
            ? parsedDt
            : null;

        int matchedCount = hitCounts.GetValueOrDefault(entryRow.Name, 0);

        var summary = new RecognitionEntrySummary(
            Id: entryRow.Id,
            Target: target,
            Name: entryRow.Name,
            IsBuilt: isBuilt,
            BuiltSampleCount: entryRow.BuiltSampleCount,
            BuiltSignature: entryRow.BuiltSignature,
            BuiltModelVersion: entryRow.BuiltModelVersion,
            BuiltAtUtc: builtAtUtc,
            FolderCount: folderBindings.Count,
            FolderImageCount: folderRawCount,
            DirectLinkCount: directLinkItems.Count,
            CollectionCount: collectionBindings.Count,
            CollectionImageCount: collectionRawCount,
            DedupSampleCount: dedupCount,
            CurrentSignature: currentSig,
            SyncState: syncState,
            MatchedTagCount: matchedCount);

        return new RecognitionEntryDetail(summary, folderBindings, collectionBindings, directLinkItems, resolvedList);
    }

    internal static string ComputeSignature(
        IReadOnlyList<(string Path, long FileSize, long LastWriteTicks)> files)
    {
        using var sha = SHA256.Create();
        var sb = new StringBuilder();
        foreach (var (path, size, ticks) in files)
        {
            sb.Append(path.ToLowerInvariant())
              .Append('|').Append(size)
              .Append('|').Append(ticks)
              .Append('\n');
        }
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(bytes);
    }

    private static async Task<EntryDbRow> RequireEntryAsync(
        SqliteConnection conn,
        SqliteTransaction txn,
        long entryId,
        CancellationToken ct)
    {
        return await conn.QuerySingleOrDefaultAsync<EntryDbRow>(Cmd(
            "SELECT * FROM RecognitionLibraryEntry WHERE Id = @Id",
            new { Id = entryId }, txn, ct)).ConfigureAwait(false)
            ?? throw new InvalidOperationException("识别库条目不存在");
    }

    private static Task TouchEntryUpdatedAtAsync(
        SqliteConnection conn,
        SqliteTransaction txn,
        long entryId,
        CancellationToken ct)
        => conn.ExecuteAsync(Cmd(
            "UPDATE RecognitionLibraryEntry SET UpdatedAt = @NowUtc WHERE Id = @Id",
            new { Id = entryId, NowUtc = DateTime.UtcNow.ToString("o") }, txn, ct));

    private static string ValidateEntryName(string name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            throw new ArgumentException("条目名称不能为空", nameof(name));
        return trimmed;
    }

    private static string NormalizeDirectoryPath(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));

    private static string ToDbTarget(LibraryBuildTarget target)
        => target == LibraryBuildTarget.Artist ? "Artist" : "Character";

    private static LibraryBuildTarget FromDbTarget(string target)
        => string.Equals(target, "Artist", StringComparison.OrdinalIgnoreCase)
            ? LibraryBuildTarget.Artist
            : LibraryBuildTarget.Character;

    private static CommandDefinition Cmd(string sql, object? args, SqliteTransaction txn, CancellationToken ct)
        => new(sql, args, txn, cancellationToken: ct);

    private Task<T> ReadAsync<T>(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<T>> action,
        CancellationToken ct) => Task.Run(async () =>
    {
        ct.ThrowIfCancellationRequested();
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction(deferred: true);
        var res = await action(conn, txn, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        txn.Commit();
        return res;
    }, ct);

    private Task<T> WriteAsync<T>(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<T>> action,
        CancellationToken ct) => Task.Run(async () =>
    {
        using var lease = await MetadataWriteCoordinator.EnterAsync(_dbFactory, ct).ConfigureAwait(false);
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction(deferred: false);
        var res = await action(conn, txn, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        txn.Commit();
        return res;
    }, ct);

    private sealed class EntryDbRow
    {
        public long Id { get; set; }
        public string Target { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public int IsBuilt { get; set; }
        public int BuiltSampleCount { get; set; }
        public string? BuiltSignature { get; set; }
        public string? BuiltModelVersion { get; set; }
        public string? BuiltAtUtc { get; set; }
    }

    private sealed class FolderDbRow
    {
        public long Id { get; set; }
        public long EntryId { get; set; }
        public string FolderPath { get; set; } = string.Empty;
        public int IncludeSubdirs { get; set; }
    }

    private sealed class DirectLinkDbRow
    {
        public long EntryId { get; set; }
        public long ImageMetaId { get; set; }
        public string FilePath { get; set; } = string.Empty;
    }

    private sealed class CollectionLinkDbRow
    {
        public long EntryId { get; set; }
        public long VirtualFolderId { get; set; }
        public string CollectionName { get; set; } = string.Empty;
        public int IncludeSubdirs { get; set; }
    }

    private sealed record TargetSnapshotData(
        List<EntryDbRow> Entries,
        List<FolderDbRow> Folders,
        List<DirectLinkDbRow> DirectLinks,
        List<CollectionLinkDbRow> Collections,
        List<(long VirtualFolderId, long ImageMetaId, string FilePath)> VirtualMembers,
        Dictionary<long, VirtualFolderInfo> AllVirtualFolders);
}
