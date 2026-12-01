using System.Diagnostics;
using Dapper;
using ImageManager.Common.Helpers;
using ImageManager.Core.Catalog.Duplicates;
using ImageManager.Core.Search;
using ImageManager.Core.Services;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Services;

namespace ImageManager.Infrastructure.Catalog.Duplicates;

/// <summary>
/// 重复副本事务安全处置服务：
/// 1) 隔离模式严禁缺省目录，必须在执行前校验用户手动设置的隔离路径；
/// 2) 全部 I/O 与 SQLite 写事务统一在后台线程分批（每批 50 组）执行，避免大批量清理卡死 UI 线程；
/// 3) 先在同一写事务内无损合并元数据，再安全移入隔离目录/系统回收站，最后仅针对磁盘已成功处置的记录清理数据库；
/// 4) 中途取消时在组边界安全停止，并确保当前批次已移出文件的数据库记录完成一致性清理。
/// </summary>
public sealed class DuplicateDisposalService
{
    internal const int BatchChunkSize = 50;
    private const int SqliteInSliceSize = 400;
    private const long ProgressReportIntervalMs = 150;

    private readonly IDbContextFactory _dbFactory;
    private readonly IThumbnailCacheService _thumbCache;
    private readonly IHashDataVersionTracker? _versionTracker;
    private readonly ITagBitmapCache? _tagBitmapCache;
    private readonly IRecycleBinOperator _recycleBin;

    public DuplicateDisposalService(
        IDbContextFactory dbFactory,
        IThumbnailCacheService thumbCache,
        IHashDataVersionTracker? versionTracker = null,
        ITagBitmapCache? tagBitmapCache = null)
        : this(dbFactory, thumbCache, versionTracker, tagBitmapCache, WindowsRecycleBinOperator.Instance)
    {
    }

    internal DuplicateDisposalService(
        IDbContextFactory dbFactory,
        IThumbnailCacheService thumbCache,
        IHashDataVersionTracker? versionTracker,
        ITagBitmapCache? tagBitmapCache,
        IRecycleBinOperator recycleBin)
    {
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
        _thumbCache = thumbCache ?? throw new ArgumentNullException(nameof(thumbCache));
        _versionTracker = versionTracker;
        _tagBitmapCache = tagBitmapCache;
        _recycleBin = recycleBin ?? WindowsRecycleBinOperator.Instance;
    }

    private sealed class DisposalRowDto
    {
        public long Id { get; set; }
        public string FilePath { get; set; } = string.Empty;
        public long FileSize { get; set; }
        public int? PersonalRating { get; set; }
        public int SystemRating { get; set; }
        public int AutoTagStatus { get; set; }
    }

    private sealed record PreparedGroup(
        DuplicateGroupDecision Decision,
        DisposalRowDto? KeepRow,
        List<DisposalRowDto> ValidDisposes);

    public async Task<DuplicateDisposalResult> ExecuteDisposalAsync(
        DuplicateDisposalPlan plan,
        IProgress<DuplicateDisposalProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Decisions.Count == 0)
            return EmptyResult();

        string? fullQuarantineDir = null;
        if (plan.DisposalMode == DuplicateDisposalMode.MoveToQuarantine)
        {
            if (string.IsNullOrWhiteSpace(plan.QuarantineDirectory))
                throw new InvalidOperationException("尚未设置隔离文件夹，请先手动选择隔离目录后再执行清理。");

            fullQuarantineDir = Path.GetFullPath(plan.QuarantineDirectory.Trim());
        }

        // 将全部 SQLite 查询/写事务与磁盘文件移动放到后台线程执行，彻底避免同步 SQLite/File.Move 阻塞 UI 线程
        return await Task.Run(
            () => ExecuteDisposalCoreAsync(plan, fullQuarantineDir, progress, ct),
            CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<DuplicateDisposalResult> ExecuteDisposalCoreAsync(
        DuplicateDisposalPlan plan,
        string? fullQuarantineDir,
        IProgress<DuplicateDisposalProgress>? progress,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var totalGroups = plan.Decisions.Count;
        var totalPlannedFiles = plan.Decisions.Sum(d => d.DisposeImageIds.Count);
        AppLogger.Info(
            $"[DuplicateDisposal] 开始批量清理 mode={plan.DisposalMode} groups={totalGroups} plannedFiles={totalPlannedFiles} mergeMetadata={plan.MergeMetadata}");

        if (fullQuarantineDir is not null)
            Directory.CreateDirectory(fullQuarantineDir);

        var disposedCount = 0;
        var failedCount = 0;
        var skippedCount = 0;
        long reclaimedBytes = 0;
        var mergedTagCount = 0;
        var mergedVfCount = 0;
        var upgradedRatingCount = 0;
        var disposedPaths = new List<string>();
        var keptPathsWithMerged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<DuplicateDisposalError>();
        var handledDisposeIds = new HashSet<long>();
        var cancelled = false;
        var processedGroups = 0;
        long lastProgressMs = -ProgressReportIntervalMs;

        void ReportProgressThrottled(string message, bool force = false)
        {
            if (progress is null) return;
            var now = sw.ElapsedMilliseconds;
            if (!force && now - lastProgressMs < ProgressReportIntervalMs)
                return;
            lastProgressMs = now;
            progress.Report(new DuplicateDisposalProgress(processedGroups, totalGroups, disposedCount, message));
        }

        ReportProgressThrottled($"正在准备清理 {totalGroups} 组（共 {totalPlannedFiles} 张副本）…", force: true);

        for (var chunkStart = 0; chunkStart < totalGroups; chunkStart += BatchChunkSize)
        {
            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            var chunkEnd = Math.Min(chunkStart + BatchChunkSize, totalGroups);
            var chunkCount = chunkEnd - chunkStart;

            // 1) 单次分片查询本批涉及的全部 ImageMeta 记录
            var chunkIdSet = new HashSet<long>(chunkCount * 3);
            for (var i = chunkStart; i < chunkEnd; i++)
            {
                var decision = plan.Decisions[i];
                if (decision.KeepImageId > 0)
                    chunkIdSet.Add(decision.KeepImageId);
                foreach (var id in decision.DisposeImageIds)
                {
                    if (id > 0 && id != decision.KeepImageId)
                        chunkIdSet.Add(id);
                }
            }

            Dictionary<long, DisposalRowDto> rowMap;
            try
            {
                rowMap = await LoadRowsByIdsAsync(chunkIdSet, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                break;
            }

            // 2) 校验本批各组保留图与待清理副本的磁盘有效性
            var preparedGroups = new List<PreparedGroup>(chunkCount);
            for (var i = chunkStart; i < chunkEnd; i++)
            {
                var decision = plan.Decisions[i];
                var targetDisposeIds = decision.DisposeImageIds
                    .Where(id => id > 0 && (decision.KeepImageId <= 0 || id != decision.KeepImageId))
                    .Distinct()
                    .ToArray();

                if (targetDisposeIds.Length == 0)
                {
                    skippedCount++;
                    processedGroups++;
                    continue;
                }

                DisposalRowDto? keepRow = null;
                string? keepFullPath = null;
                if (decision.KeepImageId > 0)
                {
                    if (!rowMap.TryGetValue(decision.KeepImageId, out keepRow) || !File.Exists(keepRow.FilePath))
                    {
                        skippedCount += targetDisposeIds.Length;
                        processedGroups++;
                        errors.Add(new DuplicateDisposalError(
                            decision.KeepImageId,
                            keepRow?.FilePath ?? $"#{decision.KeepImageId}",
                            "保留目标文件已不存在，已跳过该组以防误删。"));
                        continue;
                    }

                    keepFullPath = Path.GetFullPath(keepRow.FilePath);
                }

                var validDisposes = new List<DisposalRowDto>(targetDisposeIds.Length);
                foreach (var disposeId in targetDisposeIds)
                {
                    if (!handledDisposeIds.Add(disposeId))
                    {
                        skippedCount++;
                        continue;
                    }

                    if (!rowMap.TryGetValue(disposeId, out var dRow) || !File.Exists(dRow.FilePath))
                    {
                        skippedCount++;
                        continue;
                    }

                    if (keepFullPath is not null &&
                        string.Equals(Path.GetFullPath(dRow.FilePath), keepFullPath, StringComparison.OrdinalIgnoreCase))
                    {
                        skippedCount++;
                        continue;
                    }

                    validDisposes.Add(dRow);
                }

                if (validDisposes.Count == 0)
                {
                    processedGroups++;
                    continue;
                }

                preparedGroups.Add(new PreparedGroup(decision, keepRow, validDisposes));
            }

            if (preparedGroups.Count == 0)
                continue;

            // 3) Step A: 单事务批量完成本批无损元数据合并（仅对有保留主图的组执行；整组全删跳过合并）
            if (plan.MergeMetadata)
            {
                var mergeTargets = preparedGroups.Where(g => g.KeepRow is not null).ToList();
                if (mergeTargets.Count > 0)
                {
                    try
                    {
                        var mergeStats = await MergeChunkMetadataAsync(mergeTargets, keptPathsWithMerged, ct).ConfigureAwait(false);
                        mergedTagCount += mergeStats.MergedTags;
                        mergedVfCount += mergeStats.MergedVirtualFolders;
                        upgradedRatingCount += mergeStats.UpgradedRating;
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled = true;
                        break;
                    }
                }
            }

            // 4) Step B: 逐组安全执行磁盘处置（移至隔离目录 或 送入系统回收站），在组边界响应取消请求
            var chunkSucceededIds = new List<long>(preparedGroups.Count * 2);
            foreach (var group in preparedGroups)
            {
                if (ct.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                ReportProgressThrottled(
                    $"正在清理第 {processedGroups + 1}/{totalGroups} 组（已处置 {disposedCount} 张）…");

                foreach (var dRow in group.ValidDisposes)
                {
                    var fileSize = TryResolveSize(dRow.FilePath, dRow.FileSize);

                    bool ok;
                    string? err;
                    if (plan.DisposalMode == DuplicateDisposalMode.MoveToQuarantine)
                        ok = TryMoveToQuarantine(dRow.FilePath, fullQuarantineDir!, out err);
                    else
                        ok = _recycleBin.TrySendToRecycleBin(dRow.FilePath, out err);

                    if (ok)
                    {
                        _thumbCache.InvalidateThumbnail(dRow.FilePath);
                        chunkSucceededIds.Add(dRow.Id);
                        disposedPaths.Add(dRow.FilePath);
                        disposedCount++;
                        reclaimedBytes += fileSize;
                    }
                    else
                    {
                        failedCount++;
                        errors.Add(new DuplicateDisposalError(dRow.Id, dRow.FilePath, err ?? "文件处置失败"));
                        AppLogger.Warn($"[DuplicateDisposal] 处置副本失败 ({dRow.FilePath}): {err}");
                    }
                }

                processedGroups++;
            }

            // 5) Step C: 单事务批量清理本批已成功处置副本的数据库记录（不受取消影响，保证磁盘与 DB 一致）
            if (chunkSucceededIds.Count > 0)
            {
                await DeleteDisposedMetadataAsync(chunkSucceededIds).ConfigureAwait(false);
            }

            if (cancelled)
                break;
        }

        if (disposedCount > 0 || mergedTagCount > 0)
        {
            _versionTracker?.IncrementVersion();
            _tagBitmapCache?.InvalidateAll();
        }

        AppLogger.Info(
            $"[DuplicateDisposal] 批量清理结束 mode={plan.DisposalMode} groups={totalGroups} disposed={disposedCount} failed={failedCount} skipped={skippedCount} reclaimedBytes={reclaimedBytes} mergedTags={mergedTagCount} mergedVf={mergedVfCount} cancelled={cancelled} elapsedMs={sw.ElapsedMilliseconds}");

        ReportProgressThrottled(
            cancelled ? $"已停止清理（已完成 {disposedCount} 张）" : $"清理完成：共处置 {disposedCount} 张副本",
            force: true);

        return new DuplicateDisposalResult(
            disposedCount,
            failedCount,
            skippedCount,
            reclaimedBytes,
            mergedTagCount,
            mergedVfCount,
            upgradedRatingCount,
            disposedPaths,
            keptPathsWithMerged.ToList(),
            errors,
            cancelled);
    }

    private async Task<Dictionary<long, DisposalRowDto>> LoadRowsByIdsAsync(
        HashSet<long> idSet,
        CancellationToken ct)
    {
        var result = new Dictionary<long, DisposalRowDto>(idSet.Count);
        if (idSet.Count == 0)
            return result;

        var allIds = idSet.ToArray();
        using var conn = _dbFactory.CreateConnection();
        for (var offset = 0; offset < allIds.Length; offset += SqliteInSliceSize)
        {
            ct.ThrowIfCancellationRequested();
            var sliceLen = Math.Min(SqliteInSliceSize, allIds.Length - offset);
            var slice = new long[sliceLen];
            Array.Copy(allIds, offset, slice, 0, sliceLen);

            var rows = await conn.QueryAsync<DisposalRowDto>(new CommandDefinition(
                """
                SELECT Id, FilePath, FileSize, PersonalRating, SystemRating, AutoTagStatus
                FROM ImageMeta
                WHERE Id IN @Ids
                """,
                new { Ids = slice },
                cancellationToken: ct)).ConfigureAwait(false);

            foreach (var row in rows)
                result[row.Id] = row;
        }

        return result;
    }

    private async Task<(int MergedTags, int MergedVirtualFolders, int UpgradedRating)> MergeChunkMetadataAsync(
        List<PreparedGroup> groups,
        HashSet<string> keptPathsWithMerged,
        CancellationToken ct)
    {
        var totalTags = 0;
        var totalVf = 0;
        var totalRating = 0;

        using var lease = await MetadataWriteCoordinator.EnterAsync(_dbFactory, ct).ConfigureAwait(false);
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction(deferred: false);

        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            if (group.KeepRow is null)
                continue;
            var stats = await MergeSingleGroupMetadataAsync(conn, txn, group.KeepRow, group.ValidDisposes, ct).ConfigureAwait(false);
            totalTags += stats.MergedTags;
            totalVf += stats.MergedVirtualFolders;
            totalRating += stats.UpgradedRating;
            if (stats.MergedTags > 0 || stats.MergedVirtualFolders > 0 || stats.UpgradedRating > 0)
                keptPathsWithMerged.Add(group.KeepRow.FilePath);
        }

        txn.Commit();
        return (totalTags, totalVf, totalRating);
    }

    private static async Task<(int MergedTags, int MergedVirtualFolders, int UpgradedRating)> MergeSingleGroupMetadataAsync(
        Microsoft.Data.Sqlite.SqliteConnection conn,
        Microsoft.Data.Sqlite.SqliteTransaction txn,
        DisposalRowDto keepRow,
        List<DisposalRowDto> disposedRows,
        CancellationToken ct)
    {
        var disposeIds = disposedRows.Select(r => r.Id).ToArray();
        var carryAutoTags = keepRow.AutoTagStatus == 0 && disposedRows.Any(r => r.AutoTagStatus == 1);

        var keepTagSources = (await conn.QueryAsync<(long TagId, string? Source)>(new CommandDefinition(
            "SELECT TagId, Source FROM ImageTag WHERE ImageMetaId = @KeepId",
            new { KeepId = keepRow.Id },
            txn,
            cancellationToken: ct)).ConfigureAwait(false))
            .ToDictionary(r => r.TagId, r => r.Source);

        var disposeTags = new List<(long TagId, string? Source)>();
        for (var offset = 0; offset < disposeIds.Length; offset += SqliteInSliceSize)
        {
            var slice = SliceArray(disposeIds, offset, SqliteInSliceSize);
            var rows = await conn.QueryAsync<(long TagId, string? Source)>(new CommandDefinition(
                "SELECT TagId, Source FROM ImageTag WHERE ImageMetaId IN @Ids",
                new { Ids = slice },
                txn,
                cancellationToken: ct)).ConfigureAwait(false);
            disposeTags.AddRange(rows);
        }

        // 同一 TagId 出现多条来源时优先 manual(null) > AutoTagConfirmed > AutoTag
        var bestSourceByTag = new Dictionary<long, string?>();
        foreach (var (tagId, source) in disposeTags)
        {
            var isManualOrConfirmed = source is null || string.Equals(source, "AutoTagConfirmed", StringComparison.OrdinalIgnoreCase);
            if (!isManualOrConfirmed && !carryAutoTags)
                continue;

            if (!bestSourceByTag.TryGetValue(tagId, out var prev) || GetTagSourcePriority(source) > GetTagSourcePriority(prev))
                bestSourceByTag[tagId] = source;
        }

        var mergedTags = 0;
        foreach (var (tagId, source) in bestSourceByTag)
        {
            if (!keepTagSources.TryGetValue(tagId, out var existingSource))
            {
                var inserted = await conn.ExecuteAsync(new CommandDefinition(
                    "INSERT OR IGNORE INTO ImageTag (ImageMetaId, TagId, Source) VALUES (@KeepId, @TagId, @Source)",
                    new { KeepId = keepRow.Id, TagId = tagId, Source = source },
                    txn,
                    cancellationToken: ct)).ConfigureAwait(false);
                if (inserted > 0)
                {
                    mergedTags++;
                    keepTagSources[tagId] = source;
                }
            }
            else if (GetTagSourcePriority(source) > GetTagSourcePriority(existingSource))
            {
                await conn.ExecuteAsync(new CommandDefinition(
                    "UPDATE ImageTag SET Source = @Source WHERE ImageMetaId = @KeepId AND TagId = @TagId",
                    new { KeepId = keepRow.Id, TagId = tagId, Source = source },
                    txn,
                    cancellationToken: ct)).ConfigureAwait(false);
                keepTagSources[tagId] = source;
            }
        }

        // 合并最高个人评分，以及当保留图未打标时顺带补全系统分级与打标状态
        var maxPersonalRating = keepRow.PersonalRating;
        var upgradedRating = 0;
        foreach (var d in disposedRows)
        {
            if (d.PersonalRating is { } r && (!maxPersonalRating.HasValue || r > maxPersonalRating.Value))
                maxPersonalRating = r;
        }

        var targetSystemRating = keepRow.SystemRating;
        if (targetSystemRating < 0)
        {
            var inherited = disposedRows.FirstOrDefault(d => d.SystemRating >= 0);
            if (inherited is not null)
                targetSystemRating = inherited.SystemRating;
        }

        var targetAutoTagStatus = carryAutoTags ? 1 : keepRow.AutoTagStatus;
        if (maxPersonalRating != keepRow.PersonalRating ||
            targetSystemRating != keepRow.SystemRating ||
            targetAutoTagStatus != keepRow.AutoTagStatus)
        {
            if (maxPersonalRating != keepRow.PersonalRating)
                upgradedRating = 1;

            await conn.ExecuteAsync(new CommandDefinition(
                """
                UPDATE ImageMeta
                SET PersonalRating = @PersonalRating,
                    SystemRating = @SystemRating,
                    AutoTagStatus = @AutoTagStatus,
                    UpdatedAt = @Now
                WHERE Id = @KeepId
                """,
                new
                {
                    KeepId = keepRow.Id,
                    PersonalRating = maxPersonalRating,
                    SystemRating = targetSystemRating,
                    AutoTagStatus = targetAutoTagStatus,
                    Now = DateTime.UtcNow
                },
                txn,
                cancellationToken: ct)).ConfigureAwait(false);

            keepRow.PersonalRating = maxPersonalRating;
            keepRow.SystemRating = targetSystemRating;
            keepRow.AutoTagStatus = targetAutoTagStatus;
        }

        // 无损迁移所有虚拟合集归属与自定义识别样本库直接链接
        var mergedVf = 0;
        for (var offset = 0; offset < disposeIds.Length; offset += SqliteInSliceSize)
        {
            var slice = SliceArray(disposeIds, offset, SqliteInSliceSize);
            mergedVf += await conn.ExecuteAsync(new CommandDefinition(
                """
                INSERT OR IGNORE INTO VirtualFolderMember (VirtualFolderId, ImageMetaId)
                SELECT DISTINCT VirtualFolderId, @KeepId
                FROM VirtualFolderMember
                WHERE ImageMetaId IN @DisposeIds
                """,
                new { KeepId = keepRow.Id, DisposeIds = slice },
                txn,
                cancellationToken: ct)).ConfigureAwait(false);

            await conn.ExecuteAsync(new CommandDefinition(
                """
                INSERT OR IGNORE INTO RecognitionLibraryImageLink (EntryId, ImageMetaId)
                SELECT DISTINCT EntryId, @KeepId
                FROM RecognitionLibraryImageLink
                WHERE ImageMetaId IN @DisposeIds
                """,
                new { KeepId = keepRow.Id, DisposeIds = slice },
                txn,
                cancellationToken: ct)).ConfigureAwait(false);
        }

        return (mergedTags, mergedVf, upgradedRating);
    }

    private async Task DeleteDisposedMetadataAsync(List<long> disposedIds)
    {
        // 磁盘文件已安全移出/送入回收站，数据库同步清理不受用户中途取消影响
        var idArray = disposedIds.ToArray();
        using var lease = await MetadataWriteCoordinator.EnterAsync(_dbFactory, CancellationToken.None).ConfigureAwait(false);
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction(deferred: false);

        for (var offset = 0; offset < idArray.Length; offset += SqliteInSliceSize)
        {
            var slice = SliceArray(idArray, offset, SqliteInSliceSize);

            // 先移除已处置副本的 VirtualFolderMember（已无损迁移至保留图，避免触发 ON DELETE RESTRICT）
            await conn.ExecuteAsync(
                "DELETE FROM VirtualFolderMember WHERE ImageMetaId IN @Ids",
                new { Ids = slice },
                txn).ConfigureAwait(false);

            await conn.ExecuteAsync(
                "DELETE FROM ImageMeta WHERE Id IN @Ids",
                new { Ids = slice },
                txn).ConfigureAwait(false);
        }

        txn.Commit();
    }

    private static long[] SliceArray(long[] source, int offset, int maxLen)
    {
        var len = Math.Min(maxLen, source.Length - offset);
        if (offset == 0 && len == source.Length)
            return source;
        var slice = new long[len];
        Array.Copy(source, offset, slice, 0, len);
        return slice;
    }

    private static bool TryMoveToQuarantine(string sourcePath, string fullQuarantineDir, out string? error)
    {
        try
        {
            var srcDir = Path.GetDirectoryName(Path.GetFullPath(sourcePath))?.TrimEnd('\\', '/') ?? string.Empty;
            var dstDir = fullQuarantineDir.TrimEnd('\\', '/');
            if (string.Equals(srcDir, dstDir, StringComparison.OrdinalIgnoreCase))
            {
                error = "源文件已在隔离目录内。";
                return false;
            }

            var targetPath = PathHelper.GetNonConflictingPath(Path.Combine(fullQuarantineDir, Path.GetFileName(sourcePath)));
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    File.Move(sourcePath, targetPath);
                    error = null;
                    return true;
                }
                catch (IOException) when (attempt < 4)
                {
                    Thread.Sleep(35);
                }
            }

            File.Move(sourcePath, targetPath);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static long TryResolveSize(string path, long dbSize)
    {
        if (dbSize > 0) return dbSize;
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    private static int GetTagSourcePriority(string? source)
    {
        if (source is null) return 3;
        if (string.Equals(source, "AutoTagConfirmed", StringComparison.OrdinalIgnoreCase)) return 2;
        return 1;
    }

    private static DuplicateDisposalResult EmptyResult() => new(0, 0, 0, 0, 0, 0, 0, [], [], []);
}
