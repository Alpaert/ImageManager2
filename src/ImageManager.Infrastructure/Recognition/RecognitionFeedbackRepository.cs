using System.Globalization;
using Dapper;
using ImageManager.Core.Models;
using ImageManager.Core.Recognition;
using ImageManager.Infrastructure.Data;
using ImageManager.Infrastructure.Data.Repositories;

namespace ImageManager.Infrastructure.Recognition;

/// <summary>
/// SQLite repository for per-entry calibration configs and suppressed negative-sample management.
/// Kept separate from the frozen <see cref="RecognitionLibraryRepository"/> per AGENTS.md rules.
/// </summary>
public sealed class RecognitionFeedbackRepository : IRecognitionFeedbackRepository
{
    private readonly IDbContextFactory _dbFactory;

    public RecognitionFeedbackRepository(IDbContextFactory dbFactory)
    {
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
    }

    public async Task<RecognitionEntryFeedbackConfig?> GetEntryConfigAsync(long entryId, CancellationToken ct = default)
    {
        using var conn = _dbFactory.CreateConnection();
        var row = await conn.QueryFirstOrDefaultAsync<FeedbackConfigRow>(new CommandDefinition("""
            SELECT e.Id AS EntryId,
                   e.Target,
                   e.Name AS EntryName,
                   c.CustomThreshold,
                   COALESCE(c.NegativeCacheEnabled, 0) AS NegativeCacheEnabled,
                   COALESCE(c.NegativeMarginDelta, 0.03) AS NegativeMarginDelta,
                   c.GrayZoneUpperBound,
                   c.PositiveLeakGuardThreshold,
                   c.SuggestedThreshold,
                   c.PositiveLooP05,
                   c.PositiveLooP10,
                   c.PositiveLooMedian,
                   c.PositiveLooP80,
                   COALESCE(c.CachedNegativeCount, 0) AS CachedNegativeCount,
                   COALESCE(c.ExcludedLeakCount, 0) AS ExcludedLeakCount,
                   c.UpdatedAt
            FROM RecognitionLibraryEntry e
            LEFT JOIN RecognitionEntryFeedbackConfig c ON c.EntryId = e.Id
            WHERE e.Id = @EntryId
            """,
            new { EntryId = entryId },
            cancellationToken: ct)).ConfigureAwait(false);

        return row == null ? null : MapConfig(row);
    }

    public async Task<Dictionary<long, RecognitionEntryFeedbackConfig>> GetConfigsByTargetAsync(
        LibraryBuildTarget target,
        CancellationToken ct = default)
    {
        using var conn = _dbFactory.CreateConnection();
        var rows = await conn.QueryAsync<FeedbackConfigRow>(new CommandDefinition("""
            SELECT e.Id AS EntryId,
                   e.Target,
                   e.Name AS EntryName,
                   c.CustomThreshold,
                   COALESCE(c.NegativeCacheEnabled, 0) AS NegativeCacheEnabled,
                   COALESCE(c.NegativeMarginDelta, 0.03) AS NegativeMarginDelta,
                   c.GrayZoneUpperBound,
                   c.PositiveLeakGuardThreshold,
                   c.SuggestedThreshold,
                   c.PositiveLooP05,
                   c.PositiveLooP10,
                   c.PositiveLooMedian,
                   c.PositiveLooP80,
                   COALESCE(c.CachedNegativeCount, 0) AS CachedNegativeCount,
                   COALESCE(c.ExcludedLeakCount, 0) AS ExcludedLeakCount,
                   c.UpdatedAt
            FROM RecognitionLibraryEntry e
            LEFT JOIN RecognitionEntryFeedbackConfig c ON c.EntryId = e.Id
            WHERE e.Target = @Target
            """,
            new { Target = ToTargetDbValue(target) },
            cancellationToken: ct)).ConfigureAwait(false);

        var result = new Dictionary<long, RecognitionEntryFeedbackConfig>();
        foreach (var row in rows)
            result[row.EntryId] = MapConfig(row);
        return result;
    }

    public async Task<Dictionary<long, RecognitionEntryFeedbackSummary>> GetEntryFeedbackSummariesAsync(
        LibraryBuildTarget target,
        CancellationToken ct = default)
    {
        var tableName = GetSuppressionTableName(target);
        using var conn = _dbFactory.CreateConnection();

        var sql = $"""
            SELECT e.Id AS EntryId,
                   c.CustomThreshold,
                   COALESCE(c.NegativeCacheEnabled, 0) AS NegativeCacheEnabled,
                   COALESCE(c.CachedNegativeCount, 0) AS CachedNegativeCount,
                   (
                       SELECT COUNT(*)
                       FROM {tableName} s
                       INNER JOIN ImageMeta im ON im.Id = s.ImageMetaId
                       WHERE s.TagName = e.Name COLLATE NOCASE
                   ) AS SuppressedCount
            FROM RecognitionLibraryEntry e
            LEFT JOIN RecognitionEntryFeedbackConfig c ON c.EntryId = e.Id
            WHERE e.Target = @Target
            """;

        var rows = await conn.QueryAsync<FeedbackSummaryRow>(new CommandDefinition(
            sql,
            new { Target = ToTargetDbValue(target) },
            cancellationToken: ct)).ConfigureAwait(false);

        var result = new Dictionary<long, RecognitionEntryFeedbackSummary>();
        foreach (var r in rows)
        {
            result[r.EntryId] = new RecognitionEntryFeedbackSummary(
                r.EntryId,
                r.CustomThreshold,
                r.NegativeCacheEnabled != 0,
                r.SuppressedCount,
                r.CachedNegativeCount);
        }
        return result;
    }

    public async Task UpsertEntryConfigAsync(RecognitionEntryFeedbackConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory, ct).ConfigureAwait(false);
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction(deferred: false);

        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO RecognitionEntryFeedbackConfig (
                EntryId,
                CustomThreshold,
                NegativeCacheEnabled,
                NegativeMarginDelta,
                GrayZoneUpperBound,
                PositiveLeakGuardThreshold,
                SuggestedThreshold,
                PositiveLooP05,
                PositiveLooP10,
                PositiveLooMedian,
                PositiveLooP80,
                CachedNegativeCount,
                ExcludedLeakCount,
                UpdatedAt
            )
            VALUES (
                @EntryId,
                @CustomThreshold,
                @NegativeCacheEnabled,
                @NegativeMarginDelta,
                @GrayZoneUpperBound,
                @PositiveLeakGuardThreshold,
                @SuggestedThreshold,
                @PositiveLooP05,
                @PositiveLooP10,
                @PositiveLooMedian,
                @PositiveLooP80,
                @CachedNegativeCount,
                @ExcludedLeakCount,
                @UpdatedAt
            )
            ON CONFLICT(EntryId) DO UPDATE SET
                CustomThreshold            = excluded.CustomThreshold,
                NegativeCacheEnabled       = excluded.NegativeCacheEnabled,
                NegativeMarginDelta        = excluded.NegativeMarginDelta,
                GrayZoneUpperBound         = excluded.GrayZoneUpperBound,
                PositiveLeakGuardThreshold = excluded.PositiveLeakGuardThreshold,
                SuggestedThreshold         = excluded.SuggestedThreshold,
                PositiveLooP05             = excluded.PositiveLooP05,
                PositiveLooP10             = excluded.PositiveLooP10,
                PositiveLooMedian          = excluded.PositiveLooMedian,
                PositiveLooP80             = excluded.PositiveLooP80,
                CachedNegativeCount        = excluded.CachedNegativeCount,
                ExcludedLeakCount          = excluded.ExcludedLeakCount,
                UpdatedAt                  = excluded.UpdatedAt
            """,
            new
            {
                config.EntryId,
                config.CustomThreshold,
                NegativeCacheEnabled = config.NegativeCacheEnabled ? 1 : 0,
                NegativeMarginDelta = Math.Clamp(
                    config.NegativeMarginDelta,
                    RecognitionEntryFeedbackConfig.MinNegativeMarginDelta,
                    RecognitionEntryFeedbackConfig.MaxNegativeMarginDelta),
                config.GrayZoneUpperBound,
                config.PositiveLeakGuardThreshold,
                config.SuggestedThreshold,
                config.PositiveLooP05,
                config.PositiveLooP10,
                config.PositiveLooMedian,
                config.PositiveLooP80,
                config.CachedNegativeCount,
                config.ExcludedLeakCount,
                UpdatedAt = now
            },
            txn,
            cancellationToken: ct)).ConfigureAwait(false);

        txn.Commit();
    }

    public async Task<List<SuppressedSampleRecord>> GetSuppressedSamplesForEntryAsync(
        LibraryBuildTarget target,
        string entryName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(entryName))
            return [];

        var tableName = GetSuppressionTableName(target);
        using var conn = _dbFactory.CreateConnection();
        var sql = $"""
            SELECT s.ImageMetaId,
                   im.FilePath,
                   s.TagName,
                   s.CreatedAt,
                   COALESCE(s.ExcludeFromNegativeCache, 0) AS ExcludeFromNegativeCache
            FROM {tableName} s
            INNER JOIN ImageMeta im ON im.Id = s.ImageMetaId
            WHERE s.TagName = @EntryName COLLATE NOCASE
              AND im.FilePath IS NOT NULL
            ORDER BY s.CreatedAt DESC, s.ImageMetaId DESC
            """;

        var rows = await conn.QueryAsync<SuppressedSampleRow>(new CommandDefinition(
            sql,
            new { EntryName = entryName.Trim() },
            cancellationToken: ct)).ConfigureAwait(false);

        return rows.Select(MapSuppressedRow).ToList();
    }

    public async Task<Dictionary<string, List<SuppressedSampleRecord>>> GetSuppressedSamplesByTargetAsync(
        LibraryBuildTarget target,
        CancellationToken ct = default)
    {
        var tableName = GetSuppressionTableName(target);
        using var conn = _dbFactory.CreateConnection();
        var sql = $"""
            SELECT s.ImageMetaId,
                   im.FilePath,
                   s.TagName,
                   s.CreatedAt,
                   COALESCE(s.ExcludeFromNegativeCache, 0) AS ExcludeFromNegativeCache
            FROM {tableName} s
            INNER JOIN ImageMeta im ON im.Id = s.ImageMetaId
            INNER JOIN RecognitionLibraryEntry e
                ON e.Target = @Target
               AND e.Name = s.TagName COLLATE NOCASE
            WHERE im.FilePath IS NOT NULL
            ORDER BY s.TagName COLLATE NOCASE, s.ImageMetaId
            """;

        var rows = await conn.QueryAsync<SuppressedSampleRow>(new CommandDefinition(
            sql,
            new { Target = ToTargetDbValue(target) },
            cancellationToken: ct)).ConfigureAwait(false);

        var result = new Dictionary<string, List<SuppressedSampleRecord>>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var mapped = MapSuppressedRow(row);
            if (!result.TryGetValue(mapped.TagName, out var list))
            {
                list = new List<SuppressedSampleRecord>();
                result[mapped.TagName] = list;
            }
            list.Add(mapped);
        }
        return result;
    }

    public async Task SetExcludeFromNegativeCacheAsync(
        LibraryBuildTarget target,
        string entryName,
        IReadOnlyCollection<long> imageMetaIds,
        bool excluded,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(entryName) || imageMetaIds == null || imageMetaIds.Count == 0)
            return;

        var tableName = GetSuppressionTableName(target);
        var trimmed = entryName.Trim();

        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory, ct).ConfigureAwait(false);
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction(deferred: false);

        foreach (var chunk in imageMetaIds.Distinct().Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            await conn.ExecuteAsync(new CommandDefinition($"""
                UPDATE {tableName}
                SET ExcludeFromNegativeCache = @Excluded
                WHERE TagName = @EntryName COLLATE NOCASE
                  AND ImageMetaId IN @Ids
                """,
                new { Excluded = excluded ? 1 : 0, EntryName = trimmed, Ids = chunk },
                txn,
                cancellationToken: ct)).ConfigureAwait(false);
        }

        txn.Commit();
    }

    public async Task UnsuppressSamplesAsync(
        LibraryBuildTarget target,
        string entryName,
        IReadOnlyCollection<long> imageMetaIds,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(entryName) || imageMetaIds == null || imageMetaIds.Count == 0)
            return;

        var tableName = GetSuppressionTableName(target);
        var trimmed = entryName.Trim();

        using var writer = await MetadataWriteCoordinator.EnterAsync(_dbFactory, ct).ConfigureAwait(false);
        using var conn = _dbFactory.CreateConnection();
        using var txn = conn.BeginTransaction(deferred: false);

        foreach (var chunk in imageMetaIds.Distinct().Chunk(500))
        {
            ct.ThrowIfCancellationRequested();
            await conn.ExecuteAsync(new CommandDefinition($"""
                DELETE FROM {tableName}
                WHERE TagName = @EntryName COLLATE NOCASE
                  AND ImageMetaId IN @Ids
                """,
                new { EntryName = trimmed, Ids = chunk },
                txn,
                cancellationToken: ct)).ConfigureAwait(false);
        }

        txn.Commit();
    }

    private static string GetSuppressionTableName(LibraryBuildTarget target) => target switch
    {
        LibraryBuildTarget.Artist => "SuppressedArtistTag",
        LibraryBuildTarget.Character => "SuppressedCharacterTag",
        _ => throw new ArgumentOutOfRangeException(nameof(target), target, null)
    };

    private static string ToTargetDbValue(LibraryBuildTarget target) => target switch
    {
        LibraryBuildTarget.Artist => "Artist",
        LibraryBuildTarget.Character => "Character",
        _ => throw new ArgumentOutOfRangeException(nameof(target), target, null)
    };

    private static RecognitionEntryFeedbackConfig MapConfig(FeedbackConfigRow row)
    {
        var target = string.Equals(row.Target, "Artist", StringComparison.OrdinalIgnoreCase)
            ? LibraryBuildTarget.Artist
            : LibraryBuildTarget.Character;

        var updatedAt = ParseUtc(row.UpdatedAt);
        return new RecognitionEntryFeedbackConfig(
            EntryId: row.EntryId,
            Target: target,
            EntryName: row.EntryName,
            CustomThreshold: row.CustomThreshold,
            NegativeCacheEnabled: row.NegativeCacheEnabled != 0,
            NegativeMarginDelta: Math.Clamp(
                row.NegativeMarginDelta,
                RecognitionEntryFeedbackConfig.MinNegativeMarginDelta,
                RecognitionEntryFeedbackConfig.MaxNegativeMarginDelta),
            GrayZoneUpperBound: row.GrayZoneUpperBound,
            PositiveLeakGuardThreshold: row.PositiveLeakGuardThreshold,
            SuggestedThreshold: row.SuggestedThreshold,
            PositiveLooP05: row.PositiveLooP05,
            PositiveLooP10: row.PositiveLooP10,
            PositiveLooMedian: row.PositiveLooMedian,
            PositiveLooP80: row.PositiveLooP80,
            CachedNegativeCount: row.CachedNegativeCount,
            ExcludedLeakCount: row.ExcludedLeakCount,
            UpdatedAtUtc: updatedAt);
    }

    private static SuppressedSampleRecord MapSuppressedRow(SuppressedSampleRow row) =>
        new(row.ImageMetaId,
            row.FilePath,
            row.TagName,
            ParseUtc(row.CreatedAt),
            row.ExcludeFromNegativeCache != 0);

    private static DateTime ParseUtc(string? text)
    {
        if (!string.IsNullOrWhiteSpace(text) &&
            DateTime.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dt))
        {
            return dt;
        }
        return DateTime.UtcNow;
    }

    private sealed class FeedbackConfigRow
    {
        public long EntryId { get; set; }
        public string Target { get; set; } = string.Empty;
        public string EntryName { get; set; } = string.Empty;
        public double? CustomThreshold { get; set; }
        public int NegativeCacheEnabled { get; set; }
        public double NegativeMarginDelta { get; set; }
        public double? GrayZoneUpperBound { get; set; }
        public double? PositiveLeakGuardThreshold { get; set; }
        public double? SuggestedThreshold { get; set; }
        public double? PositiveLooP05 { get; set; }
        public double? PositiveLooP10 { get; set; }
        public double? PositiveLooMedian { get; set; }
        public double? PositiveLooP80 { get; set; }
        public int CachedNegativeCount { get; set; }
        public int ExcludedLeakCount { get; set; }
        public string? UpdatedAt { get; set; }
    }

    private sealed class FeedbackSummaryRow
    {
        public long EntryId { get; set; }
        public double? CustomThreshold { get; set; }
        public int NegativeCacheEnabled { get; set; }
        public int CachedNegativeCount { get; set; }
        public int SuppressedCount { get; set; }
    }

    private sealed class SuppressedSampleRow
    {
        public long ImageMetaId { get; set; }
        public string FilePath { get; set; } = string.Empty;
        public string TagName { get; set; } = string.Empty;
        public string? CreatedAt { get; set; }
        public int ExcludeFromNegativeCache { get; set; }
    }
}
