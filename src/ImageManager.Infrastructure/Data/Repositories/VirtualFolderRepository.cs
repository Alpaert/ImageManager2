using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using ImageManager.Common.Constants;
using ImageManager.Core.Catalog;
using ImageManager.Core.Models;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data.Helpers;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Data.Repositories;

/// <summary>Virtual membership is independent of physical folder ownership and file contents.</summary>
public sealed class VirtualFolderRepository(IDbContextFactory factory) : IVirtualFolderRepository
{
    private const string Scope = """
        WITH RECURSIVE scope(Id) AS (
            SELECT Id FROM VirtualFolder WHERE Id=@Root
            UNION SELECT f.Id FROM VirtualFolder f JOIN scope s ON f.ParentId=s.Id WHERE @Recursive=1
        )
        """;

    private Task<T> Read<T>(Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<T>> action,
        CancellationToken ct) => Task.Run(async () =>
    {
        ct.ThrowIfCancellationRequested();
        using var connection = factory.CreateConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        var value = await action(connection, transaction, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        transaction.Commit();
        return value;
    }, ct);

    private Task<T> Write<T>(Func<SqliteConnection, SqliteTransaction, CancellationToken, Task<T>> action,
        CancellationToken ct) => Task.Run(async () =>
    {
        using var lease = await MetadataWriteCoordinator.EnterAsync(factory, ct).ConfigureAwait(false);
        using var connection = factory.CreateConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        var value = await action(connection, transaction, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        transaction.Commit();
        return value;
    }, ct);

    private static CommandDefinition Cmd(string sql, object? args, SqliteTransaction tx, CancellationToken ct)
        => new(sql, args, tx, cancellationToken: ct);

    private static async Task RequireFolder(SqliteConnection c, SqliteTransaction tx, long id, CancellationToken ct)
    {
        if (await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM VirtualFolder WHERE Id=@id", new { id }, tx, ct)) != 1)
            throw new VirtualFolderOperationException(VirtualFolderError.FolderNotFound, "合集已不存在，请刷新后重试。");
    }

    private static string Name(string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name.Any(ch => char.IsControl(ch) || ch is '/' or '\\'))
            throw new VirtualFolderOperationException(VirtualFolderError.InvalidName, "文件夹名称不能为空，也不能包含路径分隔符或控制字符。");
        return name;
    }

    private static IReadOnlyList<VirtualFolderInfo> OrderTree(IEnumerable<VirtualFolderInfo> folders)
    {
        var byParent = folders.ToLookup(f => f.ParentId ?? 0);
        IEnumerable<VirtualFolderInfo> Children(long parent) => byParent[parent]
            .OrderBy(f => f.SortOrder).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.Id);
        var pending = new Stack<VirtualFolderInfo>(Children(0).Reverse());
        var visited = new HashSet<long>();
        var result = new List<VirtualFolderInfo>();
        while (pending.TryPop(out var item))
        {
            if (!visited.Add(item.Id)) continue;
            result.Add(item);
            foreach (var child in Children(item.Id).Reverse()) pending.Push(child);
        }
        return result;
    }

    public Task<IReadOnlyList<VirtualFolderInfo>> GetChildrenAsync(long? parentId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<VirtualFolderInfo>>(async (c, tx, ct) =>
        {
            if (parentId is { } id) await RequireFolder(c, tx, id, ct);
            return (await c.QueryAsync<VirtualFolderInfo>(Cmd(
                "SELECT f.*, EXISTS(SELECT 1 FROM VirtualFolder child WHERE child.ParentId=f.Id) AS HasChildren FROM VirtualFolder f WHERE f.ParentId IS @parentId ORDER BY f.SortOrder, f.Name COLLATE NOCASE, f.Id",
                new { parentId }, tx, ct))).ToArray();
        }, cancellationToken);

    public Task<VirtualFolderInfo?> GetByIdAsync(long folderId, CancellationToken cancellationToken = default)
        => Read((c, tx, ct) => c.QuerySingleOrDefaultAsync<VirtualFolderInfo>(Cmd(
            "SELECT * FROM VirtualFolder WHERE Id=@folderId", new { folderId }, tx, ct)), cancellationToken);

    public Task<IReadOnlyList<VirtualFolderInfo>> GetAncestorsAsync(long folderId, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<VirtualFolderInfo>>(async (c, tx, ct) =>
        {
            await RequireFolder(c, tx, folderId, ct);
            var map = (await c.QueryAsync<VirtualFolderInfo>(Cmd("""
                WITH RECURSIVE ancestors(Id) AS (
                    SELECT Id FROM VirtualFolder WHERE Id=@folderId
                    UNION SELECT f.ParentId FROM VirtualFolder f JOIN ancestors a ON a.Id=f.Id WHERE f.ParentId IS NOT NULL
                ) SELECT f.* FROM VirtualFolder f JOIN ancestors a ON a.Id=f.Id
                """, new { folderId }, tx, ct))).ToDictionary(f => f.Id);
            return Ancestors(folderId, map);
        }, cancellationToken);

    private static IReadOnlyList<VirtualFolderInfo> Ancestors(long id, IReadOnlyDictionary<long, VirtualFolderInfo> map)
    {
        var result = new List<VirtualFolderInfo>();
        var visited = new HashSet<long>();
        while (map.TryGetValue(id, out var item) && visited.Add(id))
        {
            result.Add(item);
            if (item.ParentId is not { } parent) break;
            id = parent;
        }
        result.Reverse();
        return result;
    }

    public Task<IReadOnlyList<VirtualFolderMatch>> FindByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<VirtualFolderMatch>>(async (c, tx, ct) =>
        {
            var all = (await c.QueryAsync<VirtualFolderInfo>(Cmd("SELECT * FROM VirtualFolder", null, tx, ct))).ToArray();
            var paths = new Dictionary<long, FolderPath>();
            var result = new List<VirtualFolderMatch>();
            prefix = prefix.Trim();
            // Literal matching avoids LIKE wildcard semantics for user-supplied names.
            foreach (var folder in OrderTree(all))
            {
                ct.ThrowIfCancellationRequested();
                var path = new FolderPath(folder, folder.ParentId is { } parent ? paths.GetValueOrDefault(parent) : null);
                paths[folder.Id] = path;
                if (folder.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    result.Add(new(folder.Id, folder.Name, path));
            }
            return result;
        }, cancellationToken);

    public Task<IReadOnlyList<VirtualFolderMatch>> SearchByKeywordAsync(
        string keyword, int maxResults = 50, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<VirtualFolderMatch>>(async (c, tx, ct) =>
        {
            var trimmed = keyword?.Trim() ?? string.Empty;
            var tokens = SidebarSearchMatcher.SplitTokens(trimmed);
            if (tokens.Length == 0 || maxResults <= 0)
                return Array.Empty<VirtualFolderMatch>();

            var all = (await c.QueryAsync<VirtualFolderInfo>(Cmd("SELECT * FROM VirtualFolder", null, tx, ct))).ToArray();
            var paths = new Dictionary<long, FolderPath>(all.Length);
            var fullPathText = new Dictionary<long, string>(all.Length);
            var ranked = new List<(VirtualFolderMatch Match, int Rank, int Depth, string FullPath)>();

            // Literal substring & ancestor-path matching avoids SQL LIKE wildcard semantics.
            foreach (var folder in OrderTree(all))
            {
                ct.ThrowIfCancellationRequested();
                var parentPath = folder.ParentId is { } parent ? paths.GetValueOrDefault(parent) : null;
                var path = new FolderPath(folder, parentPath);
                paths[folder.Id] = path;

                var fullText = folder.ParentId is { } parentId && fullPathText.TryGetValue(parentId, out var parentText)
                    ? $"{parentText} / {folder.Name}"
                    : folder.Name;
                fullPathText[folder.Id] = fullText;

                var rank = SidebarSearchMatcher.EvaluateRank(
                    folder.Name,
                    alias: null,
                    fullText,
                    trimmed,
                    tokens,
                    allowSingleTokenPathMatch: true);
                if (rank >= 0)
                    ranked.Add((new VirtualFolderMatch(folder.Id, folder.Name, path), rank, path.Count - 1, fullText));
            }

            return ranked
                .OrderBy(item => item.Rank)
                .ThenBy(item => item.Depth)
                .ThenBy(item => item.Match.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.FullPath, StringComparer.OrdinalIgnoreCase)
                .Take(maxResults)
                .Select(item => item.Match)
                .ToArray();
        }, cancellationToken);

    // Prefix search may match every node of a deep tree. Share ancestor chains instead
    // of copying an O(depth) array for every hit; materialize only paths the UI visits.
    private sealed class FolderPath(VirtualFolderInfo folder, FolderPath? parent) : IReadOnlyList<VirtualFolderInfo>
    {
        private VirtualFolderInfo[]? _items;
        private readonly VirtualFolderInfo _folder = folder;
        private readonly FolderPath? _parent = parent;
        public int Count { get; } = (parent?.Count ?? 0) + 1;
        private VirtualFolderInfo[] Items
        {
            get
            {
                if (_items is { } items) return items;
                var result = new VirtualFolderInfo[Count];
                var index = Count;
                for (FolderPath? path = this; path is not null; path = path._parent)
                    result[--index] = path._folder;
                return _items = result;
            }
        }
        public VirtualFolderInfo this[int index] => Items[index];
        public IEnumerator<VirtualFolderInfo> GetEnumerator() => ((IEnumerable<VirtualFolderInfo>)Items).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public Task<VirtualFolderInfo> CreateAsync(long? parentId, string name, CancellationToken cancellationToken = default)
        => Write(async (c, tx, ct) =>
        {
            name = Name(name);
            if (parentId is { } parent) await RequireFolder(c, tx, parent, ct);
            try
            {
                var id = await c.ExecuteScalarAsync<long>(Cmd("""
                    INSERT INTO VirtualFolder(ParentId,Name,SortOrder)
                    SELECT @parentId,@name,COALESCE(MAX(SortOrder),-1)+1 FROM VirtualFolder WHERE ParentId IS @parentId;
                    SELECT last_insert_rowid();
                    """, new { parentId, name }, tx, ct));
                return await c.QuerySingleAsync<VirtualFolderInfo>(Cmd("SELECT * FROM VirtualFolder WHERE Id=@id", new { id }, tx, ct));
            }
            catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 2067)
            { throw new VirtualFolderOperationException(VirtualFolderError.DuplicateName, "同级已存在这个名称的合集。"); }
        }, cancellationToken);

    public Task RenameAsync(long folderId, string name, CancellationToken cancellationToken = default)
        => Write(async (c, tx, ct) =>
        {
            name = Name(name);
            await RequireFolder(c, tx, folderId, ct);
            try { return await c.ExecuteAsync(Cmd("UPDATE VirtualFolder SET Name=@name WHERE Id=@folderId", new { name, folderId }, tx, ct)); }
            catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 2067)
            { throw new VirtualFolderOperationException(VirtualFolderError.DuplicateName, "同级已存在这个名称的合集。"); }
        }, cancellationToken);

    public Task SetLastPageIndexAsync(long folderId, int pageIndex, CancellationToken cancellationToken = default)
        => Write((c, tx, ct) => c.ExecuteAsync(Cmd("UPDATE VirtualFolder SET LastPageIndex=@page WHERE Id=@folderId",
            new { page = Math.Max(0, pageIndex), folderId }, tx, ct)), cancellationToken);

    public Task<IReadOnlyList<VirtualMediaEntry>> GetMembersAsync(long folderId, bool recursive, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<VirtualMediaEntry>>(async (c, tx, ct) =>
        {
            await RequireFolder(c, tx, folderId, ct);
            var args = new { Root = folderId, Recursive = recursive ? 1 : 0 };
            var media = await c.QueryAsync<ImageMeta>(Cmd(Scope + """
                SELECT im.* FROM ImageMeta im WHERE EXISTS (
                    SELECT 1 FROM VirtualFolderMember m JOIN scope s ON s.Id=m.VirtualFolderId WHERE m.ImageMetaId=im.Id
                ) ORDER BY im.Id
                """, args, tx, ct));
            var members = await c.QueryAsync<VirtualFolderMembership>(Cmd(Scope +
                "SELECT m.VirtualFolderId,m.ImageMetaId FROM VirtualFolderMember m JOIN scope s ON s.Id=m.VirtualFolderId", args, tx, ct));
            var all = await c.QueryAsync<VirtualFolderInfo>(Cmd("SELECT * FROM VirtualFolder", null, tx, ct));
            var order = OrderTree(all).Select((f, i) => (f.Id, i)).ToDictionary(x => x.Id, x => x.i);
            var groups = members.ToLookup(m => m.ImageMetaId, m => m.VirtualFolderId);
            return media.Select(m =>
            {
                var memberships = groups[m.Id].OrderBy(id => id == folderId ? -1 : order[id]).ToArray();
                var groupOrder = memberships[0] == folderId ? -1 : order[memberships[0]];
                return new VirtualMediaEntry(m, memberships, groupOrder);
            }).ToArray();
        }, cancellationToken);

    public Task<IReadOnlyList<VirtualFolderMembership>> GetMembershipsAsync(long rootFolderId, bool recursive,
        IReadOnlyCollection<long> mediaIds, CancellationToken cancellationToken = default)
        => Read<IReadOnlyList<VirtualFolderMembership>>(async (c, tx, ct) =>
        {
            await RequireFolder(c, tx, rootFolderId, ct);
            var result = new List<VirtualFolderMembership>();
            foreach (var batch in mediaIds.Distinct().Chunk(400))
                result.AddRange(await c.QueryAsync<VirtualFolderMembership>(Cmd(Scope + """
                    SELECT m.VirtualFolderId,m.ImageMetaId FROM VirtualFolderMember m JOIN scope s ON s.Id=m.VirtualFolderId
                    WHERE m.ImageMetaId IN @Ids
                    """, new { Root = rootFolderId, Recursive = recursive ? 1 : 0, Ids = batch }, tx, ct)));
            return result;
        }, cancellationToken);

    public Task<VirtualFolderAddResult> AddMembersAsync(long folderId, IReadOnlyCollection<MediaReference> media,
        CancellationToken cancellationToken = default) => Write(async (c, tx, ct) =>
    {
        await RequireFolder(c, tx, folderId, ct);
        if (media.Count == 0) throw new VirtualFolderOperationException(VirtualFolderError.InvalidMedia, "请选择要添加的媒体。");
        var ids = new HashSet<long>();
        var added = 0;
        var managedFolders = (await c.QueryAsync<FolderInfo>(Cmd("SELECT * FROM Folder", null, tx, ct))).ToArray();
        foreach (var reference in media)
        {
            ct.ThrowIfCancellationRequested();
            var existing = reference.ImageMetaId is { } id
                ? await c.QuerySingleOrDefaultAsync<ImageMeta>(Cmd("SELECT * FROM ImageMeta WHERE Id=@id", new { id }, tx, ct))
                : await c.QuerySingleOrDefaultAsync<ImageMeta>(Cmd("SELECT * FROM ImageMeta WHERE FilePath=@path COLLATE NOCASE",
                    new { path = Path.GetFullPath(reference.FilePath) }, tx, ct));
            if (reference.ImageMetaId.HasValue && existing is null)
                throw new VirtualFolderOperationException(VirtualFolderError.InvalidMedia, "选中的媒体记录已失效，请重新选择。");
            var path = existing?.FilePath ?? Path.GetFullPath(reference.FilePath);
            var info = new FileInfo(path);
            if (!info.Exists || !FileTypeConstants.IsMediaFile(path))
                throw new VirtualFolderOperationException(VirtualFolderError.InvalidMedia, $"媒体不可用：{path}");
            long mediaId;
            if (existing is null)
                mediaId = await c.ExecuteScalarAsync<long>(Cmd("""
                    INSERT INTO ImageMeta(FilePath,FileSize,LastWriteTicks,FolderId)
                    VALUES(@path,@size,@ticks,@physicalFolderId);
                    SELECT last_insert_rowid();
                    """, new { path, size = info.Length, ticks = info.LastWriteTimeUtc.Ticks,
                        physicalFolderId = ManagedFolderResolver.Resolve(path, managedFolders) }, tx, ct));
            else mediaId = existing.Id;
            if (!ids.Add(mediaId)) continue;
            added += await c.ExecuteAsync(Cmd("""
                INSERT INTO VirtualFolderMember(VirtualFolderId,ImageMetaId) VALUES(@folderId,@mediaId)
                ON CONFLICT(VirtualFolderId,ImageMetaId) DO NOTHING
                """, new { folderId, mediaId }, tx, ct));
        }
        return new VirtualFolderAddResult(ids.Count, added, ids.Count - added, ids.ToArray());
    }, cancellationToken);

    public Task<int> RemoveMembersAsync(long rootFolderId, bool recursive,
        IReadOnlyCollection<VirtualFolderMembership> memberships, CancellationToken cancellationToken = default)
        => Write(async (c, tx, ct) =>
        {
            await RequireFolder(c, tx, rootFolderId, ct);
            var scope = (await c.QueryAsync<long>(Cmd(Scope + "SELECT Id FROM scope",
                new { Root = rootFolderId, Recursive = recursive ? 1 : 0 }, tx, ct))).ToHashSet();
            if (memberships.Any(m => !scope.Contains(m.VirtualFolderId)))
                throw new VirtualFolderOperationException(VirtualFolderError.ScopeChanged, "分类范围已变化，请重新选择要移除的归属。");
            var removed = 0;
            foreach (var member in memberships.Distinct())
                removed += await c.ExecuteAsync(Cmd("DELETE FROM VirtualFolderMember WHERE VirtualFolderId=@VirtualFolderId AND ImageMetaId=@ImageMetaId", member, tx, ct));
            return removed;
        }, cancellationToken);

    private static async Task<VirtualFolderDeletePlan> DeletePlan(SqliteConnection c, SqliteTransaction tx, long id, CancellationToken ct)
    {
        await RequireFolder(c, tx, id, ct);
        var args = new { Root = id, Recursive = 1 };
        var folders = (await c.QueryAsync<VirtualFolderInfo>(Cmd(Scope + "SELECT f.* FROM VirtualFolder f JOIN scope s ON s.Id=f.Id ORDER BY f.Id", args, tx, ct))).ToArray();
        var members = (await c.QueryAsync<VirtualFolderMembership>(Cmd(Scope + "SELECT m.VirtualFolderId,m.ImageMetaId FROM VirtualFolderMember m JOIN scope s ON s.Id=m.VirtualFolderId ORDER BY m.VirtualFolderId,m.ImageMetaId", args, tx, ct))).ToArray();
        var serialized = JsonSerializer.Serialize(new { Folders = folders.Select(f => new { f.Id, f.ParentId, f.Name }), Members = members });
        var token = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serialized)));
        return new(id, folders.Length - 1, members.Length, members.Select(m => m.ImageMetaId).Distinct().Count(), token);
    }

    public Task<VirtualFolderDeletePlan> PreviewDeleteAsync(long folderId, CancellationToken cancellationToken = default)
        => Read((c, tx, ct) => DeletePlan(c, tx, folderId, ct), cancellationToken);

    public Task DeleteSubtreeAsync(long folderId, string expectedSnapshotToken, CancellationToken cancellationToken = default)
        => Write(async (c, tx, ct) =>
        {
            var plan = await DeletePlan(c, tx, folderId, ct);
            if (!string.Equals(plan.SnapshotToken, expectedSnapshotToken, StringComparison.Ordinal))
                throw new VirtualFolderOperationException(VirtualFolderError.ScopeChanged, "分类或成员发生了变化，请查看最新范围后重新确认删除。");
            // Delete leaves first to avoid SQLite's recursive trigger depth limit on deep trees.
            var ids = (await c.QueryAsync<long>(Cmd(Scope + "SELECT Id FROM scope", new { Root = folderId, Recursive = 1 }, tx, ct))).ToHashSet();
            var folders = OrderTree(await c.QueryAsync<VirtualFolderInfo>(Cmd("SELECT * FROM VirtualFolder", null, tx, ct)));
            foreach (var folder in folders.Reverse().Where(f => ids.Contains(f.Id)))
                await c.ExecuteAsync(Cmd("DELETE FROM VirtualFolder WHERE Id=@Id", new { folder.Id }, tx, ct));
            return true;
        }, cancellationToken);
}
