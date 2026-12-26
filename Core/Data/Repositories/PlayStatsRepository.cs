using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;

namespace LMP.Core.Data.Repositories;

/// <summary>
/// Raw ADO.NET SQLite repository for <c>PlaySessions</c> and <c>TrackStats</c>.
/// Native AOT compatible with zero reflection and deterministic transaction scopes.
/// </summary>
public sealed class PlayStatsRepository : IPlayStatsRepository
{
    private static readonly string[] ParameterNames500 = GenerateParameterNames(500);

    // .NET char.IsWhiteSpace characters; SQLite's default trim removes only ASCII spaces.
    // These are also the characters trimmed by YoutubeIdHelper.ExtractRawIdSpan.
    private const string RadioWhitespace = "\u0009\u000a\u000b\u000c\u000d\u0020\u0085\u00a0\u1680" +
        "\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200a\u2028\u2029\u202f\u205f\u3000";

    private const string OwnerMatchUnqualifiedSql =
        "((@isGuest = 1 AND (OwnerId = '' OR OwnerId = 'guest')) OR (@isGuest = 0 AND OwnerId = @ownerId))";

    private const string OwnerMatchPsSql =
        "((@isGuest = 1 AND (ps.OwnerId = '' OR ps.OwnerId = 'guest')) OR (@isGuest = 0 AND ps.OwnerId = @ownerId))";

    private const string OwnerMatchTsSql =
        "((@isGuest = 1 AND (ts.OwnerId = '' OR ts.OwnerId = 'guest')) OR (@isGuest = 0 AND ts.OwnerId = @ownerId))";

    private const string TrackStatsColumnsSql = """
        OwnerId, TrackId, TotalPlayedMs, ValidPlayCount, ManualPlayCount,
        AutoEarlySkipCount, ConsecutiveEarlySkips, TotalSeekBacks,
        FirstPlayedUtcMs, LastPlayedUtcMs, LastCompletedUtcMs,
        LastSkippedUtcMs, LastUnlikedUtcMs, IsExcludedFromStats
        """;

    private const string PlaySessionColumnsSql = """
        Id, OwnerId, TrackId, StartedAtUnixMs, EndedAtUnixMs, LocalOffsetMinutes,
        PlayedMs, DurationMs, MaxPositionMs, SeekBackCount,
        StartReason, EndReason, Outcome, Source, SourceId, PlaybackMedium, Flags
        """;

    private readonly ISqliteConnectionFactory _factory;

    public PlayStatsRepository(ISqliteConnectionFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _factory = factory;
    }

    private const int SessionWriteAttempts = 6;
    private const int SessionCommandTimeoutSeconds = 1;
    private static readonly TimeSpan SessionRetryDelay = TimeSpan.FromMilliseconds(200);

    #region Write

    /// <inheritdoc />
    public async Task RecordSessionAsync(
        TrackInfo trackSnapshot,
        PlaySessionRecord session,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(trackSnapshot);
        ArgumentNullException.ThrowIfNull(session);

        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var busy = await TryRecordSessionAsync(trackSnapshot, session, ct).ConfigureAwait(false);
            if (busy is null)
                return;

            if (attempt >= SessionWriteAttempts)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(busy);

            await Task.Delay(SessionRetryDelay, ct).ConfigureAwait(false);
        }
    }

    // A retry is only returned if no transaction started or rollback completed successfully.
    private async Task<SqliteException?> TryRecordSessionAsync(
        TrackInfo trackSnapshot,
        PlaySessionRecord session,
        CancellationToken ct)
    {
        SqliteConnection connection;
        try
        {
            connection = await _factory.OpenConnectionAsync(ct, SessionCommandTimeoutSeconds).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.IsTransientLockError())
        {
            return ex;
        }

        await using var openConnection = connection;
        SqliteTransaction transaction;
        try
        {
            transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.IsTransientLockError())
        {
            return ex;
        }

        await using var openTransaction = transaction;
        string normalizedOwnerId = NormalizeOwnerIdForWrite(session.OwnerId);
        long endedAtUnixMs = Math.Max(session.StartedAtUnixMs, session.EndedAtUnixMs);

        try
        {
            await EnsureTrackRowExistsAsync(connection, transaction, trackSnapshot, ct).ConfigureAwait(false);

            await using (var cmdSession = connection.CreateCommand())
            {
                cmdSession.Transaction = transaction;
                cmdSession.CommandText = """
                    INSERT INTO PlaySessions (
                        OwnerId, TrackId, StartedAtUnixMs, EndedAtUnixMs, LocalOffsetMinutes,
                        PlayedMs, DurationMs, MaxPositionMs, SeekBackCount,
                        StartReason, EndReason, Outcome, Source, SourceId, PlaybackMedium, Flags
                    )
                    VALUES (
                        @ownerId, @trackId, @startedAt, @endedAt, @localOffsetMinutes,
                        @playedMs, @durationMs, @maxPositionMs, @seekBackCount,
                        @startReason, @endReason, @outcome, @source, @sourceId, @playbackMedium, @flags
                    );
                    """;

                AddParameter(cmdSession, "@ownerId", normalizedOwnerId);
                AddParameter(cmdSession, "@trackId", session.TrackId);
                AddParameter(cmdSession, "@startedAt", session.StartedAtUnixMs);
                AddParameter(cmdSession, "@endedAt", endedAtUnixMs);
                AddParameter(cmdSession, "@localOffsetMinutes", session.LocalOffsetMinutes);
                AddParameter(cmdSession, "@playedMs", session.PlayedMs);
                AddParameter(cmdSession, "@durationMs", session.DurationMs);
                AddParameter(cmdSession, "@maxPositionMs", session.MaxPositionMs);
                AddParameter(cmdSession, "@seekBackCount", session.SeekBackCount);
                AddParameter(cmdSession, "@startReason", (int)session.StartReason);
                AddParameter(cmdSession, "@endReason", (int)session.EndReason);
                AddParameter(cmdSession, "@outcome", (int)session.Outcome);
                AddParameter(cmdSession, "@source", (int)session.Source);
                AddParameter(cmdSession, "@sourceId",
                    string.IsNullOrEmpty(session.SourceId) ? DBNull.Value : session.SourceId);
                AddParameter(cmdSession, "@playbackMedium", (int)session.PlaybackMedium);
                AddParameter(cmdSession, "@flags", (int)session.Flags);

                await cmdSession.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            var stats = await LoadAccumulatorAsync(connection, transaction, normalizedOwnerId, session.TrackId, ct)
                .ConfigureAwait(false);
            stats.Apply(session.StartedAtUnixMs, endedAtUnixMs, session.PlayedMs, session.SeekBackCount,
                session.StartReason, session.Outcome, session.Source, session.Flags);
            await SaveAccumulatorsAsync(connection, transaction, normalizedOwnerId, [stats], ct).ConfigureAwait(false);

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            if (ex is SqliteException sqlite && sqlite.IsTransientLockError())
                return sqlite;

            throw;
        }
    }

    /// <inheritdoc />
    public async Task SetTrackExcludedAsync(
        string ownerId,
        string trackId,
        bool excluded,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(trackId))
            return;

        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO TrackStats (OwnerId, TrackId, IsExcludedFromStats)
            VALUES (@ownerId, @trackId, @excluded)
            ON CONFLICT(OwnerId, TrackId) DO UPDATE SET
                IsExcludedFromStats = excluded.IsExcludedFromStats;
            """;

        AddParameter(cmd, "@ownerId", NormalizeOwnerIdForWrite(ownerId));
        AddParameter(cmd, "@trackId", trackId);
        AddParameter(cmd, "@excluded", excluded ? 1 : 0);

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> DeleteSessionsInRangeAsync(
        string ownerId,
        long fromUtcMs,
        long toUtcMs,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(ct).ConfigureAwait(false);

        try
        {
            int deleted;
            await using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = $"""
                    DELETE FROM PlaySessions
                    WHERE {OwnerMatchUnqualifiedSql}
                      AND StartedAtUnixMs >= @fromUtcMs
                      AND StartedAtUnixMs <= @toUtcMs;
                    """;
                BindOwnerParameters(cmd, ownerId);
                AddParameter(cmd, "@fromUtcMs", fromUtcMs);
                AddParameter(cmd, "@toUtcMs", toUtcMs);
                deleted = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await RebuildTrackStatsCoreAsync(connection, transaction, ownerId, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return deleted;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<int> DeleteTrackHistoryAsync(string ownerId, string trackId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(trackId))
            return 0;

        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(ct).ConfigureAwait(false);

        try
        {
            int deleted;
            await using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = $"""
                    DELETE FROM PlaySessions
                    WHERE TrackId = @trackId
                      AND {OwnerMatchUnqualifiedSql};
                    """;
                AddParameter(cmd, "@trackId", trackId);
                BindOwnerParameters(cmd, ownerId);
                deleted = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await RebuildTrackStatsCoreAsync(connection, transaction, ownerId, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return deleted;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<int> ClearOwnerStatsAsync(string ownerId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(ct).ConfigureAwait(false);

        try
        {
            int deleted;
            await using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = $"""
                    DELETE FROM PlaySessions
                    WHERE {OwnerMatchUnqualifiedSql};
                    """;
                BindOwnerParameters(cmd, ownerId);
                deleted = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await RebuildTrackStatsCoreAsync(connection, transaction, ownerId, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return deleted;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task RebuildTrackStatsAsync(string ownerId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(ct).ConfigureAwait(false);

        try
        {
            await RebuildTrackStatsCoreAsync(connection, transaction, ownerId, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task RebuildTrackStatsCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string ownerId,
        CancellationToken ct)
    {
        string normalizedOwnerId = NormalizeOwnerIdForWrite(ownerId);

        // 1. Preserve exclusions and like timestamps before wiping TrackStats for this owner
        var preserved = new Dictionary<string, PreservedTrackMeta>(StringComparer.Ordinal);
        await using (var cmdPreserved = connection.CreateCommand())
        {
            cmdPreserved.Transaction = transaction;
            cmdPreserved.CommandText = $"""
                SELECT TrackId, IsExcludedFromStats, LastUnlikedUtcMs, LastLikedUtcMs
                FROM TrackStats
                WHERE {OwnerMatchUnqualifiedSql}
                  AND (IsExcludedFromStats != 0 OR LastUnlikedUtcMs IS NOT NULL OR LastLikedUtcMs IS NOT NULL);
                """;
            BindOwnerParameters(cmdPreserved, ownerId);

            await using var reader = await cmdPreserved.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                string trackId = reader.GetString(0);
                bool isExcluded = reader.GetInt32(1) != 0;
                long? lastUnliked = reader.IsDBNull(2) ? null : reader.GetInt64(2);
                long? lastLiked = reader.IsDBNull(3) ? null : reader.GetInt64(3);

                if (preserved.TryGetValue(trackId, out var existing))
                {
                    bool mergedExcluded = existing.IsExcluded || isExcluded;
                    preserved[trackId] = new PreservedTrackMeta(
                        mergedExcluded,
                        LatestTimestamp(existing.LastUnlikedUtcMs, lastUnliked),
                        LatestTimestamp(existing.LastLikedUtcMs, lastLiked));
                }
                else
                {
                    preserved[trackId] = new PreservedTrackMeta(isExcluded, lastUnliked, lastLiked);
                }
            }
        }

        // 2. Replay all remaining PlaySessions in strict chronological order
        var rebuilt = new Dictionary<string, TrackStatsAccumulator>(StringComparer.Ordinal);
        await using (var cmdSessions = connection.CreateCommand())
        {
            cmdSessions.Transaction = transaction;
            cmdSessions.CommandText = $"""
                SELECT TrackId, StartedAtUnixMs, EndedAtUnixMs, PlayedMs, SeekBackCount,
                       StartReason, Outcome, Source, Flags
                FROM PlaySessions
                WHERE {OwnerMatchUnqualifiedSql}
                ORDER BY StartedAtUnixMs ASC, Id ASC;
                """;
            BindOwnerParameters(cmdSessions, ownerId);

            await using var reader = await cmdSessions.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                string trackId = reader.GetString(0);
                long startedAt = reader.GetInt64(1);
                long endedAt = reader.GetInt64(2);
                long playedMs = reader.GetInt64(3);
                int seekBacks = reader.GetInt32(4);
                var startReason = (PlayStartReason)reader.GetInt32(5);
                var outcome = (PlayOutcome)reader.GetInt32(6);
                var source = (PlaySource)reader.GetInt32(7);
                var flags = (PlaySessionFlags)reader.GetInt32(8);

                if (!rebuilt.TryGetValue(trackId, out var acc))
                {
                    acc = new TrackStatsAccumulator(trackId);
                    if (preserved.TryGetValue(trackId, out var metadata))
                        acc.LastLikedUtcMs = metadata.LastLikedUtcMs;
                    rebuilt[trackId] = acc;
                }

                acc.Apply(startedAt, endedAt, playedMs, seekBacks, startReason, outcome, source, flags);
            }
        }

        // 3. Reattach preserved metadata (including tracks with 0 remaining sessions)
        foreach (var pair in preserved)
        {
            if (!rebuilt.TryGetValue(pair.Key, out var acc))
            {
                acc = new TrackStatsAccumulator(pair.Key);
                rebuilt[pair.Key] = acc;
            }

            acc.IsExcludedFromStats = pair.Value.IsExcluded;
            acc.LastUnlikedUtcMs = pair.Value.LastUnlikedUtcMs;
            acc.LastLikedUtcMs = pair.Value.LastLikedUtcMs;
        }

        // 4. Replace TrackStats rows for this owner
        await using (var cmdDelete = connection.CreateCommand())
        {
            cmdDelete.Transaction = transaction;
            cmdDelete.CommandText = $"""
                DELETE FROM TrackStats
                WHERE {OwnerMatchUnqualifiedSql};
                """;
            BindOwnerParameters(cmdDelete, ownerId);
            await cmdDelete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await SaveAccumulatorsAsync(connection, transaction, normalizedOwnerId, rebuilt.Values, ct)
            .ConfigureAwait(false);
    }

    private static async Task<TrackStatsAccumulator> LoadAccumulatorAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string ownerId,
        string trackId,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            SELECT {TrackStatsColumnsSql}, LastLikedUtcMs
            FROM TrackStats
            WHERE OwnerId = @ownerId AND TrackId = @trackId;
            """;
        AddParameter(cmd, "@ownerId", ownerId);
        AddParameter(cmd, "@trackId", trackId);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            return new TrackStatsAccumulator(trackId);

        var stats = ReadTrackStats(reader);
        return new TrackStatsAccumulator(stats, reader.IsDBNull(14) ? null : reader.GetInt64(14));
    }

    private static async Task SaveAccumulatorsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string ownerId,
        IReadOnlyCollection<TrackStatsAccumulator> stats,
        CancellationToken ct)
    {
        if (stats.Count == 0)
            return;

        await using var cmdInsert = connection.CreateCommand();
        cmdInsert.Transaction = transaction;
        cmdInsert.CommandText = """
            INSERT OR REPLACE INTO TrackStats (
                OwnerId, TrackId, TotalPlayedMs, ValidPlayCount, ManualPlayCount,
                AutoEarlySkipCount, ConsecutiveEarlySkips, TotalSeekBacks,
                FirstPlayedUtcMs, LastPlayedUtcMs, LastCompletedUtcMs,
                LastSkippedUtcMs, LastUnlikedUtcMs, LastLikedUtcMs, IsExcludedFromStats
            )
            VALUES (
                @ownerId, @trackId, @totalPlayedMs, @validPlayCount, @manualPlayCount,
                @autoEarlySkipCount, @consecutiveEarlySkips, @totalSeekBacks,
                @firstPlayedUtcMs, @lastPlayedUtcMs, @lastCompletedUtcMs,
                @lastSkippedUtcMs, @lastUnlikedUtcMs, @lastLikedUtcMs, @isExcluded
            );
            """;

        AddParameter(cmdInsert, "@ownerId", ownerId);
        var pTrackId = AddParameter(cmdInsert, "@trackId", null);
        var pTotalPlayed = AddParameter(cmdInsert, "@totalPlayedMs", null);
        var pValid = AddParameter(cmdInsert, "@validPlayCount", null);
        var pManual = AddParameter(cmdInsert, "@manualPlayCount", null);
        var pAutoSkip = AddParameter(cmdInsert, "@autoEarlySkipCount", null);
        var pConsecSkip = AddParameter(cmdInsert, "@consecutiveEarlySkips", null);
        var pSeekBacks = AddParameter(cmdInsert, "@totalSeekBacks", null);
        var pFirstPlayed = AddParameter(cmdInsert, "@firstPlayedUtcMs", null);
        var pLastPlayed = AddParameter(cmdInsert, "@lastPlayedUtcMs", null);
        var pLastCompleted = AddParameter(cmdInsert, "@lastCompletedUtcMs", null);
        var pLastSkipped = AddParameter(cmdInsert, "@lastSkippedUtcMs", null);
        var pLastUnliked = AddParameter(cmdInsert, "@lastUnlikedUtcMs", null);
        var pLastLiked = AddParameter(cmdInsert, "@lastLikedUtcMs", null);
        var pIsExcluded = AddParameter(cmdInsert, "@isExcluded", null);


        foreach (var acc in stats)
        {
            pTrackId.Value = acc.TrackId;
            pTotalPlayed.Value = acc.TotalPlayedMs;
            pValid.Value = acc.ValidPlayCount;
            pManual.Value = acc.ManualPlayCount;
            pAutoSkip.Value = acc.AutoEarlySkipCount;
            pConsecSkip.Value = acc.ConsecutiveEarlySkips;
            pSeekBacks.Value = acc.TotalSeekBacks;
            pFirstPlayed.Value = acc.FirstPlayedUtcMs;
            pLastPlayed.Value = acc.LastPlayedUtcMs;
            pLastCompleted.Value = acc.LastCompletedUtcMs.HasValue ? acc.LastCompletedUtcMs.Value : DBNull.Value;
            pLastSkipped.Value = acc.LastSkippedUtcMs.HasValue ? acc.LastSkippedUtcMs.Value : DBNull.Value;
            pLastUnliked.Value = acc.LastUnlikedUtcMs.HasValue ? acc.LastUnlikedUtcMs.Value : DBNull.Value;
            pLastLiked.Value = acc.LastLikedUtcMs.HasValue ? acc.LastLikedUtcMs.Value : DBNull.Value;
            pIsExcluded.Value = acc.IsExcludedFromStats ? 1 : 0;

            await cmdInsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task EnsureTrackRowExistsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        TrackInfo track,
        CancellationToken ct)
    {
        var nowStr = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT OR IGNORE INTO Tracks (
                Id, Title, Author, ChannelId, Url, DurationTicks, ThumbnailUrl,
                IsOfficialArtist, IsMusic, IsDisliked, IsDownloaded, LocalPath,
                PreferredContainer, PreferredBitrate, RadioSeedId, IntegratedLufs,
                IntegratedLufsSource, EqualizerPresetId, CreatedAt, UpdatedAt
            )
            VALUES (
                @id, @title, @author, @channelId, @url, @durationTicks, @thumbnailUrl,
                @isOfficialArtist, @isMusic, @isDisliked, @isDownloaded, @localPath,
                @preferredContainer, @preferredBitrate, @radioSeedId, @integratedLufs,
                @integratedLufsSource, @equalizerPresetId, @createdAt, @updatedAt
            );
            """;

        string? preferredContainer = track.PreferredFormat is { } fmt && fmt != AudioFormat.Unknown
            ? fmt.ToContainerName()
            : null;

        AddParameter(cmd, "@id", track.Id);
        AddParameter(cmd, "@title", track.Title ?? string.Empty);
        AddParameter(cmd, "@author", track.Author ?? string.Empty);
        AddParameter(cmd, "@channelId", (object?)track.ChannelId ?? DBNull.Value);
        AddParameter(cmd, "@url", track.Url ?? string.Empty);
        AddParameter(cmd, "@durationTicks", track.Duration.Ticks);
        AddParameter(cmd, "@thumbnailUrl", track.ThumbnailUrl ?? string.Empty);
        AddParameter(cmd, "@isOfficialArtist", track.IsOfficialArtist ? 1 : 0);
        AddParameter(cmd, "@isMusic", track.IsMusic ? 1 : 0);
        AddParameter(cmd, "@isDisliked", track.IsDisliked ? 1 : 0);
        AddParameter(cmd, "@isDownloaded", track.IsDownloaded ? 1 : 0);
        AddParameter(cmd, "@localPath", (object?)track.LocalPath ?? DBNull.Value);
        AddParameter(cmd, "@preferredContainer", (object?)preferredContainer ?? DBNull.Value);
        AddParameter(cmd, "@preferredBitrate", track.PreferredBitrate);
        AddParameter(cmd, "@radioSeedId", (object?)track.RadioSeedId ?? DBNull.Value);
        AddParameter(cmd, "@integratedLufs",
            float.IsFinite(track.IntegratedLufs) ? track.IntegratedLufs : DBNull.Value);
        AddParameter(cmd, "@integratedLufsSource", (int)track.IntegratedLufsSource);
        AddParameter(cmd, "@equalizerPresetId", (object?)track.EqualizerPresetId ?? DBNull.Value);
        AddParameter(cmd, "@createdAt", nowStr);
        AddParameter(cmd, "@updatedAt", nowStr);

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    #endregion

    #region Read

    /// <inheritdoc />
    public async Task<TrackStatsRecord?> GetTrackStatsAsync(
        string ownerId,
        string trackId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(trackId))
            return null;

        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT {TrackStatsColumnsSql}
            FROM TrackStats
            WHERE TrackId = @trackId
              AND {OwnerMatchUnqualifiedSql}
            LIMIT 1;
            """;

        AddParameter(cmd, "@trackId", trackId);
        BindOwnerParameters(cmd, ownerId);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadTrackStats(reader) : null;
    }

    /// <inheritdoc />
    public async Task<Dictionary<string, TrackStatsRecord>> GetTrackStatsBatchAsync(
        string ownerId,
        IEnumerable<string> trackIds,
        CancellationToken ct = default)
    {
        var idList = trackIds as IList<string> ?? [.. trackIds];
        if (idList.Count == 0)
            return new Dictionary<string, TrackStatsRecord>(StringComparer.Ordinal);

        var result = new Dictionary<string, TrackStatsRecord>(idList.Count, StringComparer.Ordinal);

        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        const int chunkSize = 500;
        for (int i = 0; i < idList.Count; i += chunkSize)
        {
            int count = Math.Min(chunkSize, idList.Count - i);
            await using var cmd = connection.CreateCommand();

            var paramNames = new string[count];
            for (int j = 0; j < count; j++)
            {
                string paramName = ParameterNames500[j];
                paramNames[j] = paramName;
                AddParameter(cmd, paramName, idList[i + j]);
            }

            cmd.CommandText = $"""
                SELECT {TrackStatsColumnsSql}
                FROM TrackStats
                WHERE TrackId IN ({string.Join(',', paramNames)})
                  AND {OwnerMatchUnqualifiedSql};
                """;
            BindOwnerParameters(cmd, ownerId);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var record = ReadTrackStats(reader);
                result[record.TrackId] = record;
            }
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<List<TrackStatsRecord>> GetAllTrackStatsAsync(string ownerId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT {TrackStatsColumnsSql}
            FROM TrackStats
            WHERE {OwnerMatchUnqualifiedSql};
            """;
        BindOwnerParameters(cmd, ownerId);

        var result = new List<TrackStatsRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(ReadTrackStats(reader));
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<List<PlaySessionRecord>> GetRecentSessionsAsync(
        string ownerId,
        int limit = 200,
        CancellationToken ct = default)
    {
        if (limit <= 0)
            return [];

        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT {PlaySessionColumnsSql}
            FROM PlaySessions
            WHERE {OwnerMatchUnqualifiedSql}
            ORDER BY StartedAtUnixMs DESC, Id DESC
            LIMIT @limit;
            """;

        BindOwnerParameters(cmd, ownerId);
        AddParameter(cmd, "@limit", limit);

        var result = new List<PlaySessionRecord>(Math.Clamp(limit, 0, 256));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(ReadPlaySession(reader));
        }

        return result;
    }

    /// <inheritdoc />
    public Task<List<PeriodTrackAggregate>> GetPeriodTrackAggregatesAsync(
        string ownerId,
        long fromUtcMs,
        long toUtcMs,
        bool includeExcluded = false,
        CancellationToken ct = default) =>
        ReadPeriodTrackAggregatesAsync(ownerId, fromUtcMs, toUtcMs, includeExcluded, null, ct);

    /// <inheritdoc />
    public Task<List<PeriodTrackAggregate>> GetTopRadioSeedsAsync(
        string ownerId, long fromUtcMs, long toUtcMs, int limit, CancellationToken ct = default) =>
        limit <= 0 ? Task.FromResult(new List<PeriodTrackAggregate>()) :
            ReadPeriodTrackAggregatesAsync(ownerId, fromUtcMs, toUtcMs, false, limit, ct);

    // Keep the existing period aggregates and exclusion semantics. Apply the radio-specific
    // eligibility, ordering and limit at the database boundary instead of materializing a shelf's
    // entire listening history into managed TrackInfo metadata first.
    private async Task<List<PeriodTrackAggregate>> ReadPeriodTrackAggregatesAsync(
        string ownerId, long fromUtcMs, long toUtcMs, bool includeExcluded, int? radioLimit, CancellationToken ct)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT
                ps.TrackId,
                COALESCE(t.Title, ''),
                COALESCE(t.Author, ''),
                t.ChannelId,
                COALESCE(t.ThumbnailUrl, ''),
                COALESCE(t.DurationTicks, 0),
                COALESCE(SUM(ps.PlayedMs), 0),
                COUNT(*),
                COALESCE(SUM(CASE WHEN ps.Outcome = {(int)PlayOutcome.Completed} THEN 1 ELSE 0 END), 0) AS CompletedCount,
                COALESCE(SUM(CASE
                    WHEN ps.Outcome = {(int)PlayOutcome.Completed}
                        AND ps.StartReason = {(int)PlayStartReason.ManualClick} THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(ps.SeekBackCount), 0),
                COALESCE(MAX(ps.EndedAtUnixMs), 0) AS LastPlayedUtcMs,
                EXISTS(
                    SELECT 1 FROM TrackStats ts
                    WHERE ts.TrackId = ps.TrackId
                      AND {OwnerMatchTsSql}
                      AND ts.IsExcludedFromStats = 1
                )
            FROM PlaySessions ps
            LEFT JOIN Tracks t ON t.Id = ps.TrackId
            WHERE {OwnerMatchPsSql}
              AND ps.StartedAtUnixMs >= @fromUtcMs
              AND ps.StartedAtUnixMs <= @toUtcMs
              AND (@includeExcluded = 1 OR NOT EXISTS (
                    SELECT 1 FROM TrackStats ts
                    WHERE ts.TrackId = ps.TrackId
                      AND {OwnerMatchTsSql}
                      AND ts.IsExcludedFromStats = 1
                  ))
            GROUP BY ps.TrackId
            """;

        // Native predicates mirror RadioAnchor.IsUsableSeedId and IsNullOrWhiteSpace.
        // No managed SQLite function: filters must not marshal the full history to .NET.
        // Valid IDs are ASCII (with optional legacy trailing whitespace), so BINARY ordering
        // preserves the ordinal tie-break independently of language and OS.
        cmd.CommandText += radioLimit == null ? "\nORDER BY SUM(ps.PlayedMs) DESC;" : """

            HAVING CompletedCount > 0
                AND trim(t.Title, @radioWhitespace) <> ''
                AND substr(ps.TrackId, 1, 3) COLLATE BINARY = 'yt_'
                AND substr(ps.TrackId, 1, 6) COLLATE BINARY <> 'yt_pl_'
                AND instr(ps.TrackId, char(0)) = 0
                AND length(rtrim(ps.TrackId, @radioWhitespace)) = 14
                AND substr(rtrim(ps.TrackId, @radioWhitespace), 4) NOT GLOB '*[^0-9A-Za-z_-]*'
            ORDER BY CompletedCount DESC, LastPlayedUtcMs DESC, ps.TrackId COLLATE BINARY
            LIMIT @radioLimit;
            """;

        BindOwnerParameters(cmd, ownerId);
        AddParameter(cmd, "@fromUtcMs", fromUtcMs);
        AddParameter(cmd, "@toUtcMs", toUtcMs);
        AddParameter(cmd, "@includeExcluded", includeExcluded ? 1 : 0);
        if (radioLimit is { } limit)
        {
            AddParameter(cmd, "@radioLimit", limit);
            AddParameter(cmd, "@radioWhitespace", RadioWhitespace);
        }

        var result = radioLimit is { } capacity
            ? new List<PeriodTrackAggregate>(Math.Min(capacity, 256)) : new List<PeriodTrackAggregate>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(new PeriodTrackAggregate(
                TrackId: reader.GetString(0),
                Title: reader.GetString(1),
                Author: reader.GetString(2),
                ChannelId: reader.IsDBNull(3) ? null : reader.GetString(3),
                ThumbnailUrl: reader.GetString(4),
                DurationTicks: reader.GetInt64(5),
                TotalPlayedMs: reader.GetInt64(6),
                SessionCount: reader.GetInt32(7),
                CompletedCount: reader.GetInt32(8),
                ManualPlayCount: reader.GetInt32(9),
                SeekBackCount: reader.GetInt32(10),
                LastPlayedUtcMs: reader.GetInt64(11),
                IsExcludedFromStats: reader.GetInt32(12) != 0));
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<List<HourlyListeningBucket>> GetHourlyDistributionAsync(
        string ownerId,
        long fromUtcMs,
        long toUtcMs,
        bool includeExcluded = false,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT
                CAST(strftime(
                    '%H',
                    (ps.StartedAtUnixMs / 1000) + (ps.LocalOffsetMinutes * 60),
                    'unixepoch') AS INTEGER) AS LocalHour,
                COALESCE(SUM(ps.PlayedMs), 0),
                COUNT(*),
                COALESCE(SUM(CASE WHEN ps.Outcome = {(int)PlayOutcome.Completed} THEN 1 ELSE 0 END), 0)
            FROM PlaySessions ps
            WHERE {OwnerMatchPsSql}
              AND ps.StartedAtUnixMs >= @fromUtcMs
              AND ps.StartedAtUnixMs <= @toUtcMs
              AND (@includeExcluded = 1 OR NOT EXISTS (
                    SELECT 1 FROM TrackStats ts
                    WHERE ts.TrackId = ps.TrackId
                      AND {OwnerMatchTsSql}
                      AND ts.IsExcludedFromStats = 1
                  ))
            GROUP BY LocalHour
            ORDER BY LocalHour ASC;
            """;

        BindOwnerParameters(cmd, ownerId);
        AddParameter(cmd, "@fromUtcMs", fromUtcMs);
        AddParameter(cmd, "@toUtcMs", toUtcMs);
        AddParameter(cmd, "@includeExcluded", includeExcluded ? 1 : 0);

        var result = new List<HourlyListeningBucket>(24);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(new HourlyListeningBucket(
                LocalHour: reader.GetInt32(0),
                TotalPlayedMs: reader.GetInt64(1),
                SessionCount: reader.GetInt32(2),
                CompletedCount: reader.GetInt32(3)));
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<List<DailyListeningBucket>> GetDailyActivityAsync(
        string ownerId,
        long fromUtcMs,
        long toUtcMs,
        bool includeExcluded = false,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT
                strftime(
                    '%Y-%m-%d',
                    (ps.StartedAtUnixMs / 1000) + (ps.LocalOffsetMinutes * 60),
                    'unixepoch') AS LocalDate,
                COALESCE(SUM(ps.PlayedMs), 0),
                COUNT(*),
                COALESCE(SUM(CASE WHEN ps.Outcome = {(int)PlayOutcome.Completed} THEN 1 ELSE 0 END), 0)
            FROM PlaySessions ps
            WHERE {OwnerMatchPsSql}
              AND ps.StartedAtUnixMs >= @fromUtcMs
              AND ps.StartedAtUnixMs <= @toUtcMs
              AND (@includeExcluded = 1 OR NOT EXISTS (
                    SELECT 1 FROM TrackStats ts
                    WHERE ts.TrackId = ps.TrackId
                      AND {OwnerMatchTsSql}
                      AND ts.IsExcludedFromStats = 1
                  ))
            GROUP BY LocalDate
            ORDER BY LocalDate ASC;
            """;

        BindOwnerParameters(cmd, ownerId);
        AddParameter(cmd, "@fromUtcMs", fromUtcMs);
        AddParameter(cmd, "@toUtcMs", toUtcMs);
        AddParameter(cmd, "@includeExcluded", includeExcluded ? 1 : 0);

        var result = new List<DailyListeningBucket>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(new DailyListeningBucket(
                LocalDate: reader.GetString(0),
                TotalPlayedMs: reader.GetInt64(1),
                SessionCount: reader.GetInt32(2),
                CompletedCount: reader.GetInt32(3)));
        }

        return result;
    }

    #endregion

    #region Helpers

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsGuest(string? ownerId) => string.IsNullOrEmpty(ownerId) || ownerId == "guest";

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string NormalizeOwnerIdForWrite(string? ownerId) => IsGuest(ownerId) ? string.Empty : ownerId!;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindOwnerParameters(DbCommand cmd, string? ownerId)
    {
        bool guest = IsGuest(ownerId);
        AddParameter(cmd, "@isGuest", guest ? 1 : 0);
        AddParameter(cmd, "@ownerId", ownerId ?? string.Empty);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static DbParameter AddParameter(DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
        return p;
    }

    private static string[] GenerateParameterNames(int count)
    {
        var names = new string[count];
        for (int i = 0; i < count; i++)
            names[i] = $"@p{i}";
        return names;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TrackStatsRecord ReadTrackStats(DbDataReader reader) => new()
    {
        OwnerId = reader.GetString(0),
        TrackId = reader.GetString(1),
        TotalPlayedMs = reader.GetInt64(2),
        ValidPlayCount = reader.GetInt32(3),
        ManualPlayCount = reader.GetInt32(4),
        AutoEarlySkipCount = reader.GetInt32(5),
        ConsecutiveEarlySkips = reader.GetInt32(6),
        TotalSeekBacks = reader.GetInt32(7),
        FirstPlayedUtcMs = reader.GetInt64(8),
        LastPlayedUtcMs = reader.GetInt64(9),
        LastCompletedUtcMs = reader.IsDBNull(10) ? null : reader.GetInt64(10),
        LastSkippedUtcMs = reader.IsDBNull(11) ? null : reader.GetInt64(11),
        LastUnlikedUtcMs = reader.IsDBNull(12) ? null : reader.GetInt64(12),
        IsExcludedFromStats = reader.GetInt32(13) != 0
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static PlaySessionRecord ReadPlaySession(DbDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        OwnerId = reader.GetString(1),
        TrackId = reader.GetString(2),
        StartedAtUnixMs = reader.GetInt64(3),
        EndedAtUnixMs = reader.GetInt64(4),
        LocalOffsetMinutes = reader.GetInt32(5),
        PlayedMs = reader.GetInt64(6),
        DurationMs = reader.GetInt64(7),
        MaxPositionMs = reader.GetInt64(8),
        SeekBackCount = reader.GetInt32(9),
        StartReason = (PlayStartReason)reader.GetInt32(10),
        EndReason = (PlayEndReason)reader.GetInt32(11),
        Outcome = (PlayOutcome)reader.GetInt32(12),
        Source = (PlaySource)reader.GetInt32(13),
        SourceId = reader.IsDBNull(14) ? null : reader.GetString(14),
        PlaybackMedium = (PlaybackMedium)reader.GetInt32(15),
        Flags = (PlaySessionFlags)reader.GetInt32(16)
    };

    private static long? LatestTimestamp(long? a, long? b) =>
        a.HasValue && b.HasValue ? Math.Max(a.Value, b.Value) : a ?? b;

    private readonly record struct PreservedTrackMeta(bool IsExcluded, long? LastUnlikedUtcMs, long? LastLikedUtcMs);

    private sealed class TrackStatsAccumulator(string trackId)
    {
        public string TrackId { get; } = trackId;
        public long TotalPlayedMs { get; private set; }
        public int ValidPlayCount { get; private set; }
        public int ManualPlayCount { get; private set; }
        public int AutoEarlySkipCount { get; private set; }
        public int ConsecutiveEarlySkips { get; private set; }
        public int TotalSeekBacks { get; private set; }
        public long FirstPlayedUtcMs { get; private set; }
        public long LastPlayedUtcMs { get; private set; }
        public long? LastCompletedUtcMs { get; private set; }
        public long? LastSkippedUtcMs { get; private set; }
        public long? LastUnlikedUtcMs { get; set; }
        public long? LastLikedUtcMs { get; set; }
        public bool IsExcludedFromStats { get; set; }

        public TrackStatsAccumulator(TrackStatsRecord stats, long? lastLikedUtcMs) : this(stats.TrackId)
        {
            TotalPlayedMs = stats.TotalPlayedMs;
            ValidPlayCount = stats.ValidPlayCount;
            ManualPlayCount = stats.ManualPlayCount;
            AutoEarlySkipCount = stats.AutoEarlySkipCount;
            ConsecutiveEarlySkips = stats.ConsecutiveEarlySkips;
            TotalSeekBacks = stats.TotalSeekBacks;
            FirstPlayedUtcMs = stats.FirstPlayedUtcMs;
            LastPlayedUtcMs = stats.LastPlayedUtcMs;
            LastCompletedUtcMs = stats.LastCompletedUtcMs;
            LastSkippedUtcMs = stats.LastSkippedUtcMs;
            LastUnlikedUtcMs = stats.LastUnlikedUtcMs;
            LastLikedUtcMs = lastLikedUtcMs;
            IsExcludedFromStats = stats.IsExcludedFromStats;
        }

        public void Apply(
            long startedAt,
            long endedAt,
            long playedMs,
            int seekBacks,
            PlayStartReason startReason,
            PlayOutcome outcome,
            PlaySource source,
            PlaySessionFlags flags)
        {
            TotalPlayedMs += playedMs;
            TotalSeekBacks += seekBacks;

            if (FirstPlayedUtcMs == 0 || startedAt < FirstPlayedUtcMs)
                FirstPlayedUtcMs = startedAt;

            if (endedAt > LastPlayedUtcMs)
                LastPlayedUtcMs = endedAt;

            bool isCompleted = PlaySessionClassifier.IsValidPlay(outcome);
            bool isAutoEarlySkip = PlaySessionClassifier.IsAutoEarlySkip(outcome, startReason, source, flags);
            bool affectsStreak = !LastLikedUtcMs.HasValue || endedAt > LastLikedUtcMs.Value;

            if (isCompleted)
            {
                ValidPlayCount++;
                if (PlaySessionClassifier.IsManualValidPlay(outcome, startReason))
                    ManualPlayCount++;

                if (affectsStreak)
                    ConsecutiveEarlySkips = 0;
                if (!LastCompletedUtcMs.HasValue || endedAt > LastCompletedUtcMs.Value)
                    LastCompletedUtcMs = endedAt;
            }
            else if (isAutoEarlySkip)
            {
                AutoEarlySkipCount++;
                if (affectsStreak)
                    ConsecutiveEarlySkips++;
            }

            if (PlaySessionClassifier.IsSkipOutcome(outcome))
            {
                if (!LastSkippedUtcMs.HasValue || endedAt > LastSkippedUtcMs.Value)
                    LastSkippedUtcMs = endedAt;
            }
        }
    }

    #endregion
}