using Dapper;
using ImageManager.Core.Catalog;
using ImageManager.Core.Search;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Helpers;
using Microsoft.Data.Sqlite;

namespace ImageManager.Infrastructure.Search;

/// <summary>
/// 基于 SQLite 覆盖索引的轻量整型范围解析器：
/// - 物理目录（已纳管根目录 + 递归）优先走 idx_imagemeta_folderid_id(FolderId, Id) 覆盖索引，零磁盘扫盘、零路径拷贝；
/// - 非递归或未独立纳管子目录走 idx_imagemeta_filepath_nocase 索引前缀过滤；
/// - 虚拟合集直接走 VirtualFolderMember 递归 CTE 生成压缩位图（百万图仅约 130 KB）；
/// - 支持全图库（含/排除归档）与多目标自由混选（物理 + 虚拟合集自动父子去重并集 OrMany）。
/// </summary>
public sealed class DatabaseSearchScopeResolver(IDbContextFactory dbFactory) : ISearchScopeResolver
{
    private const int PathHydrationChunkSize = 500;
    private readonly IDbContextFactory _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));

    public Task<SearchIdScope> ResolveIdScopeAsync(
        BrowseLocation? location,
        bool recursive,
        CancellationToken ct = default)
    {
        if (location is null)
            return Task.FromResult(SearchIdScope.Unrestricted);

        return Task.Run(() => ResolveIdScopeCoreAsync(location, recursive, ct), CancellationToken.None);
    }

    private async Task<SearchIdScope> ResolveIdScopeCoreAsync(
        BrowseLocation? location,
        bool recursive,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (location is null)
            return SearchIdScope.Unrestricted;

        using var conn = _dbFactory.CreateConnection();
        if (location.Kind == BrowseLocationKind.Virtual && location.VirtualFolderId is { } virtualId)
            return SearchIdScope.FromBitmap(await ResolveVirtualBitmapAsync(conn, virtualId, recursive, ct).ConfigureAwait(false));

        if (location.PhysicalPath is { Length: > 0 } physicalPath)
            return SearchIdScope.FromBitmap(await ResolvePhysicalBitmapAsync(conn, physicalPath, recursive, ct).ConfigureAwait(false));

        return SearchIdScope.Empty;
    }

    public Task<SearchIdScope> ResolveSelectionAsync(
        SearchScopeSelection selection,
        BrowseLocation? currentLocation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        return Task.Run(() => ResolveSelectionCoreAsync(selection, currentLocation, ct), CancellationToken.None);
    }

    private async Task<SearchIdScope> ResolveSelectionCoreAsync(
        SearchScopeSelection selection,
        BrowseLocation? currentLocation,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        switch (selection.Mode)
        {
            case SearchScopeMode.CurrentDirect:
                return await ResolveIdScopeCoreAsync(currentLocation, recursive: false, ct).ConfigureAwait(false);

            case SearchScopeMode.CurrentRecursive:
                return await ResolveIdScopeCoreAsync(currentLocation, recursive: true, ct).ConfigureAwait(false);

            case SearchScopeMode.AllLibrary:
                return await ResolveAllLibraryScopeAsync(selection.IncludeArchivedFolders, ct).ConfigureAwait(false);

            case SearchScopeMode.Custom:
                return await ResolveCustomTargetsScopeAsync(selection.EffectiveCustomTargets, ct).ConfigureAwait(false);

            default:
                return SearchIdScope.Empty;
        }
    }

    public Task<Dictionary<long, string>> GetPathsByIdsAsync(
        IReadOnlyCollection<long> imageMetaIds,
        CancellationToken ct = default)
    {
        if (imageMetaIds.Count == 0)
            return Task.FromResult(new Dictionary<long, string>());

        var distinctIds = imageMetaIds.Distinct().ToArray();
        return Task.Run(() => GetPathsByIdsCoreAsync(distinctIds, ct), CancellationToken.None);
    }

    private async Task<Dictionary<long, string>> GetPathsByIdsCoreAsync(
        long[] distinctIds,
        CancellationToken ct)
    {
        var result = new Dictionary<long, string>(distinctIds.Length);
        using var conn = _dbFactory.CreateConnection();
        foreach (var chunk in distinctIds.Chunk(PathHydrationChunkSize))
        {
            ct.ThrowIfCancellationRequested();
            var rows = await conn.QueryAsync<(long Id, string FilePath)>(
                new CommandDefinition(
                    "SELECT Id, FilePath FROM ImageMeta WHERE Id IN @Ids",
                    new { Ids = chunk },
                    cancellationToken: ct)).ConfigureAwait(false);
            foreach (var row in rows)
                result[row.Id] = row.FilePath;
        }

        return result;
    }

    public Task<long?> GetImageIdByPathAsync(string filePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return Task.FromResult<long?>(null);

        return Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            using var conn = _dbFactory.CreateConnection();
            return await conn.QueryFirstOrDefaultAsync<long?>(
                new CommandDefinition(
                    "SELECT Id FROM ImageMeta WHERE FilePath = @Path COLLATE NOCASE LIMIT 1",
                    new { Path = Path.GetFullPath(filePath) },
                    cancellationToken: ct)).ConfigureAwait(false);
        }, CancellationToken.None);
    }

    private async Task<SearchIdScope> ResolveAllLibraryScopeAsync(bool includeArchived, CancellationToken ct)
    {
        using var conn = _dbFactory.CreateConnection();
        var archivedCount = includeArchived
            ? 0
            : await conn.ExecuteScalarAsync<int>(
                new CommandDefinition("SELECT COUNT(*) FROM Folder WHERE IsArchived <> 0", cancellationToken: ct))
                .ConfigureAwait(false);

        if (includeArchived || archivedCount == 0)
        {
            var totalCount = await conn.ExecuteScalarAsync<int>(
                new CommandDefinition("SELECT COUNT(*) FROM ImageMeta", cancellationToken: ct))
                .ConfigureAwait(false);
            return new SearchIdScope(IsUnrestricted: true, AllowedImageMetaIds: null, AllowedBitmap: null, EstimatedCandidateCount: totalCount);
        }

        var activeFolderIds = (await conn.QueryAsync<long>(
            new CommandDefinition("SELECT Id FROM Folder WHERE IsArchived = 0 ORDER BY Id", cancellationToken: ct))
            .ConfigureAwait(false)).AsList();

        var bitmaps = new List<CompressedIdBitmap>(activeFolderIds.Count + 1);
        foreach (var folderId in activeFolderIds)
        {
            ct.ThrowIfCancellationRequested();
            var bmp = await StreamSortedIdsAsync(
                conn,
                "SELECT Id FROM ImageMeta WHERE FolderId = $fid ORDER BY Id",
                cmd =>
                {
                    var p = cmd.CreateParameter();
                    p.ParameterName = "$fid";
                    p.Value = folderId;
                    cmd.Parameters.Add(p);
                },
                ct).ConfigureAwait(false);
            if (!bmp.IsEmpty)
                bitmaps.Add(bmp);
        }

        // 保留未归属具体 FolderId 的历史记录（不属于任何已归档目录）。
        var unassigned = await StreamSortedIdsAsync(
            conn,
            "SELECT Id FROM ImageMeta WHERE FolderId IS NULL ORDER BY Id",
            static _ => { },
            ct).ConfigureAwait(false);
        if (!unassigned.IsEmpty)
            bitmaps.Add(unassigned);

        return SearchIdScope.FromBitmap(CompressedIdBitmap.OrMany(bitmaps));
    }

    private async Task<SearchIdScope> ResolveCustomTargetsScopeAsync(
        IReadOnlyList<SearchScopeTarget> targets,
        CancellationToken ct)
    {
        var normalized = SearchScopeSelection.NormalizeCustomTargets(targets);
        if (normalized.Count == 0)
            return SearchIdScope.Empty;

        using var conn = _dbFactory.CreateConnection();
        var bitmaps = new List<CompressedIdBitmap>(normalized.Count);
        foreach (var target in normalized)
        {
            ct.ThrowIfCancellationRequested();
            CompressedIdBitmap bmp;
            if (target.Kind == BrowseLocationKind.Virtual && target.VirtualFolderId is { } virtualId)
                bmp = await ResolveVirtualBitmapAsync(conn, virtualId, target.Recursive, ct).ConfigureAwait(false);
            else if (target.Kind == BrowseLocationKind.Physical && !string.IsNullOrWhiteSpace(target.PhysicalPath))
                bmp = await ResolvePhysicalBitmapAsync(conn, target.PhysicalPath!, target.Recursive, ct).ConfigureAwait(false);
            else
                continue;

            if (!bmp.IsEmpty)
                bitmaps.Add(bmp);
        }

        return SearchIdScope.FromBitmap(CompressedIdBitmap.OrMany(bitmaps));
    }

    private static async Task<CompressedIdBitmap> ResolvePhysicalBitmapAsync(
        SqliteConnection conn,
        string folderPath,
        bool recursive,
        CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(folderPath);
        var trimmedRoot = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedPrefix = SqlPathHelper.NormalizeFolderPath(fullPath);
        var prefixLike = SqlPathHelper.GetFolderLikePattern(normalizedPrefix);

        if (recursive)
        {
            var matchedFolders = (await conn.QueryAsync<(long Id, string Path)>(
                new CommandDefinition(
                    """
                    SELECT Id, Path FROM Folder
                    WHERE rtrim(rtrim(Path, '\'), '/') = @Trimmed COLLATE NOCASE
                       OR Path LIKE @PrefixLike ESCAPE '\' COLLATE NOCASE
                    """,
                    new { Trimmed = trimmedRoot, PrefixLike = prefixLike },
                    cancellationToken: ct)).ConfigureAwait(false)).AsList();

            var hasExactRoot = matchedFolders.Any(f => string.Equals(
                f.Path.TrimEnd('\\', '/'),
                trimmedRoot,
                StringComparison.OrdinalIgnoreCase));

            if (hasExactRoot && matchedFolders.Count > 0)
            {
                var bitmaps = new List<CompressedIdBitmap>(matchedFolders.Count + 1);
                foreach (var folder in matchedFolders)
                {
                    ct.ThrowIfCancellationRequested();
                    var bmp = await StreamSortedIdsAsync(
                        conn,
                        "SELECT Id FROM ImageMeta WHERE FolderId = $fid ORDER BY Id",
                        cmd =>
                        {
                            var p = cmd.CreateParameter();
                            p.ParameterName = "$fid";
                            p.Value = folder.Id;
                            cmd.Parameters.Add(p);
                        },
                        ct).ConfigureAwait(false);
                    if (!bmp.IsEmpty)
                        bitmaps.Add(bmp);
                }

                // 兼容历史库中极少数 FolderId IS NULL 的记录，确保 100% 召回不漏图。
                var unassigned = await StreamSortedIdsAsync(
                    conn,
                    "SELECT Id FROM ImageMeta WHERE FolderId IS NULL AND FilePath LIKE $like ESCAPE '\\' COLLATE NOCASE ORDER BY Id",
                    cmd =>
                    {
                        var p = cmd.CreateParameter();
                        p.ParameterName = "$like";
                        p.Value = prefixLike;
                        cmd.Parameters.Add(p);
                    },
                    ct).ConfigureAwait(false);
                if (!unassigned.IsEmpty)
                    bitmaps.Add(unassigned);

                return CompressedIdBitmap.OrMany(bitmaps);
            }
        }

        // 非递归目录或未单独纳管的物理子目录：使用统一路径边界谓词直出有序 ID 位图。
        var (predicate, _) = SqlPathHelper.CreateFolderPredicate("FilePath", fullPath, recursive);
        var sql = $"SELECT Id FROM ImageMeta WHERE {predicate} ORDER BY Id";
        return await StreamSortedIdsAsync(
            conn,
            sql,
            cmd =>
            {
                var pLike = cmd.CreateParameter();
                pLike.ParameterName = "@ScopeLike";
                pLike.Value = prefixLike;
                cmd.Parameters.Add(pLike);

                if (!recursive)
                {
                    var pPrefix = cmd.CreateParameter();
                    pPrefix.ParameterName = "@ScopePrefix";
                    pPrefix.Value = normalizedPrefix;
                    cmd.Parameters.Add(pPrefix);
                }
            },
            ct).ConfigureAwait(false);
    }

    private static async Task<CompressedIdBitmap> ResolveVirtualBitmapAsync(
        SqliteConnection conn,
        long virtualFolderId,
        bool recursive,
        CancellationToken ct)
    {
        var sql = recursive
            ? """
              WITH RECURSIVE SubFolders(Id) AS (
                  SELECT $rootId
                  UNION ALL
                  SELECT vf.Id
                  FROM VirtualFolder vf
                  INNER JOIN SubFolders sf ON vf.ParentId = sf.Id
              )
              SELECT DISTINCT vfm.ImageMetaId
              FROM VirtualFolderMember vfm
              INNER JOIN SubFolders sf ON sf.Id = vfm.VirtualFolderId
              ORDER BY vfm.ImageMetaId
              """
            : """
              SELECT ImageMetaId
              FROM VirtualFolderMember
              WHERE VirtualFolderId = $rootId
              ORDER BY ImageMetaId
              """;

        return await StreamSortedIdsAsync(
            conn,
            sql,
            cmd =>
            {
                var p = cmd.CreateParameter();
                p.ParameterName = "$rootId";
                p.Value = virtualFolderId;
                cmd.Parameters.Add(p);
            },
            ct).ConfigureAwait(false);
    }

    private static async Task<CompressedIdBitmap> StreamSortedIdsAsync(
        SqliteConnection conn,
        string sql,
        Action<SqliteCommand> bindParameters,
        CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        bindParameters(cmd);
        using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return CompressedIdBitmap.FromSortedIds(ReadSortedIds(reader, ct));
    }

    private static IEnumerable<long> ReadSortedIds(SqliteDataReader reader, CancellationToken ct)
    {
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            yield return reader.GetInt64(0);
        }
    }
}
