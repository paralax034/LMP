using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LMP.Core.Audio.Normalization;
using LMP.Core.Youtube.Utils;
using Microsoft.Data.Sqlite;

namespace LMP.Core.Data.Repositories;

/// <summary>
/// Implementation of the track management repository in SQLite storage.
/// Operates via asynchronous ADO.NET commands (Microsoft.Data.Sqlite) without blocking calling threads.
/// </summary>
internal sealed partial class TrackRepository : ITrackRepository
{
    private static readonly string[] ParameterNames500 = GenerateParameterNames(500);
    private static readonly string QueryChunk500 = $"SELECT {TrackColumnsSelect} FROM Tracks t WHERE t.Id IN ({string.Join(',', ParameterNames500)});";

    private readonly ISqliteConnectionFactory _factory;

    private const string TrackColumnsSelect = """
        t.Id, t.Title, t.Author, t.ChannelId, t.Url, t.DurationTicks, t.ThumbnailUrl,
        t.IsOfficialArtist, t.IsMusic, t.IsDisliked, t.IsDownloaded, t.LocalPath,
        t.PreferredContainer, t.PreferredBitrate, t.RadioSeedId, t.IntegratedLufs,
        t.IntegratedLufsSource, t.EqualizerPresetId, t.CreatedAt, t.UpdatedAt
        """;

    private const string LocalTrackPredicate = "(t.Id GLOB 'local_*' OR t.IsDownloaded = 1)";

    private const string OwnerMatchUnqualifiedSql =
        "((@isGuest = 1 AND (OwnerId = '' OR OwnerId = 'guest')) OR (@isGuest = 0 AND OwnerId = @ownerId))";

    private const string LikedOwnerMatchSql =
        "((@isGuest = 1 AND (lt.OwnerId = '' OR lt.OwnerId = 'guest')) OR (@isGuest = 0 AND lt.OwnerId = @ownerId))";

    private const string RecentOwnerMatchSql =
        "((@isGuest = 1 AND (r.OwnerId = '' OR r.OwnerId = 'guest')) OR (@isGuest = 0 AND r.OwnerId = @ownerId))";

    /// <summary>
    /// Initializes a new instance of the track repository based on pure SQLite connections.
    /// </summary>
    /// <param name="factory">Factory for native SQLite connections with memory control.</param>
    public TrackRepository(ISqliteConnectionFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _factory = factory;
    }

    #region Read

    /// <inheritdoc />
    public async Task<TrackInfo?> GetByIdAsync(string id, string ownerId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        TrackInfo? track = null;

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = $"SELECT {TrackColumnsSelect} FROM Tracks t WHERE t.Id = @id LIMIT 1;";
            AddParameter(cmd, "@id", id);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                track = ReadTrackInfo(reader);
            }
        }

        if (track is null) return null;

        track.IsLiked = await CheckIsLikedAsync(connection, id, ownerId, ct).ConfigureAwait(false);
        return track;
    }

    /// <inheritdoc />
    public async Task<List<TrackInfo>> GetByIdsAsync(IEnumerable<string> ids, string ownerId, CancellationToken ct = default)
    {
        var idList = ids as IList<string> ?? [.. ids];
        if (idList.Count == 0) return [];

        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        var entities = new Dictionary<string, TrackInfo>(idList.Count, StringComparer.Ordinal);

        // Batch fetching in chunks of 500 to prevent exceeding SQLite host parameters limits
        const int chunkSize = 500;
        for (int i = 0; i < idList.Count; i += chunkSize)
        {
            int count = Math.Min(chunkSize, idList.Count - i);
            await using var cmd = connection.CreateCommand();

            if (count == chunkSize)
            {
                cmd.CommandText = QueryChunk500;
                for (int j = 0; j < chunkSize; j++)
                {
                    AddParameter(cmd, ParameterNames500[j], idList[i + j]);
                }
            }
            else
            {
                var paramNames = new string[count];
                for (int j = 0; j < count; j++)
                {
                    var paramName = ParameterNames500[j];
                    paramNames[j] = paramName;
                    AddParameter(cmd, paramName, idList[i + j]);
                }

                cmd.CommandText = $"SELECT {TrackColumnsSelect} FROM Tracks t WHERE t.Id IN ({string.Join(',', paramNames)});";
            }

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var track = ReadTrackInfo(reader);
                entities[track.Id] = track;
            }
        }

        var likedTrackIds = await GetLikedTrackIdsSubsetAsync(connection, entities.Keys, ownerId, ct).ConfigureAwait(false);

        var result = new List<TrackInfo>(idList.Count);
        for (int i = 0; i < idList.Count; i++)
        {
            var id = idList[i];
            if (entities.TryGetValue(id, out var model))
            {
                model.IsLiked = likedTrackIds.Contains(id);
                result.Add(model);
            }
        }

        return result;
    }

    /// <inheritdoc />
    public Task<List<TrackInfo>> SearchAsync(string query, string ownerId, int limit = 50, int offset = 0, CancellationToken ct = default) =>
        string.IsNullOrWhiteSpace(query)
            ? Task.FromResult<List<TrackInfo>>([])
            : QuerySearchAsync(query, ownerId, limit, offset, null, null, ct);

    private async Task<List<TrackInfo>> QuerySearchAsync(string? query, string ownerId, int limit, int offset,
        string[]? cacheCandidates, Predicate<TrackInfo>? include, CancellationToken ct)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        string where = string.Empty;
        if (cacheCandidates != null)
        {
            where = LocalTrackPredicate;
            if (cacheCandidates.Length > 0)
            {
                where = $"({where} OR t.Id IN (SELECT value FROM json_each(@cacheIds)))";
                AddParameter(cmd, "@cacheIds", JsonSerializer.Serialize(cacheCandidates, AppJsonContext.Default.StringArray));
            }
        }
        bool hasQuery = !string.IsNullOrWhiteSpace(query);
        if (hasQuery)
        {
            const string textMatch = """
                (t.Title LIKE @pattern OR t.Author LIKE @pattern
                 OR t.Title LIKE @patternLower OR t.Author LIKE @patternLower
                 OR t.Title LIKE @patternUpper OR t.Author LIKE @patternUpper
                 OR t.Title LIKE @patternTitle OR t.Author LIKE @patternTitle)
                """;
            where = where.Length == 0 ? textMatch : $"{where} AND {textMatch}";
            string lower = query!.ToLowerInvariant();
            AddParameter(cmd, "@pattern", $"%{query}%");
            AddParameter(cmd, "@patternLower", $"%{lower}%");
            AddParameter(cmd, "@patternUpper", $"%{query.ToUpperInvariant()}%");
            AddParameter(cmd, "@patternTitle", $"%{CultureInfo.InvariantCulture.TextInfo.ToTitleCase(lower)}%");
        }

        cmd.CommandText = $"""
            SELECT {TrackColumnsSelect} FROM Tracks t WHERE {where}
            ORDER BY {(hasQuery ? "t.Title" : "t.UpdatedAt DESC")}, t.Id LIMIT @limit OFFSET @offset;
            """;
        return await ExecutePagedTrackQueryAsync(connection, cmd, ownerId, limit, offset, ct, include).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<List<TrackInfo>> GetLikedAsync(string ownerId, int limit = 100, int offset = 0, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        var models = new List<TrackInfo>(limit);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT {TrackColumnsSelect}
            FROM LikedTracks lt
            INNER JOIN Tracks t ON lt.TrackId = t.Id
            WHERE {LikedOwnerMatchSql}
            ORDER BY lt.LikedAt DESC
            LIMIT @limit OFFSET @offset;
            """;

        BindOwnerParameters(cmd, ownerId);
        AddParameter(cmd, "@limit", limit);
        AddParameter(cmd, "@offset", offset);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var model = ReadTrackInfo(reader);
            model.IsLiked = true;
            models.Add(model);
        }

        return models;
    }

    /// <inheritdoc />
    public async Task<List<string>> GetLikedTrackIdsAsync(string ownerId, int limit = 10000, int offset = 0, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        var result = new List<string>(Math.Min(limit, 256));

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT lt.TrackId
            FROM LikedTracks lt
            WHERE {LikedOwnerMatchSql}
            ORDER BY lt.LikedAt DESC
            LIMIT @limit OFFSET @offset;
            """;

        BindOwnerParameters(cmd, ownerId);
        AddParameter(cmd, "@limit", limit);
        AddParameter(cmd, "@offset", offset);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<long> GetLikedTotalDurationTicksAsync(string ownerId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT COALESCE(SUM(t.DurationTicks), 0)
            FROM LikedTracks lt
            INNER JOIN Tracks t ON lt.TrackId = t.Id
            WHERE {LikedOwnerMatchSql};
            """;

        BindOwnerParameters(cmd, ownerId);

        var scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt64(scalar);
    }

    /// <inheritdoc />
    public Task<List<TrackInfo>> GetDownloadedAsync(string ownerId, int limit = 100, int offset = 0, CancellationToken ct = default) =>
        QueryPagedTracksAsync("t.IsDownloaded = 1", ownerId, limit, offset, ct);

    /// <inheritdoc />
    public async Task<List<TrackInfo>> GetRecentlyPlayedAsync(string ownerId, int limit = 50, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        int initialCapacity = Math.Clamp(limit, 0, 100);
        var models = new List<TrackInfo>(initialCapacity);
        var trackIds = new List<string>(initialCapacity);

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT {TrackColumnsSelect}
                FROM RecentlyPlayed r
                INNER JOIN Tracks t ON r.TrackId = t.Id
                WHERE {RecentOwnerMatchSql}
                ORDER BY r.PlayedAt DESC
                LIMIT @limit;
                """;

            BindOwnerParameters(cmd, ownerId);
            AddParameter(cmd, "@limit", limit);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var track = ReadTrackInfo(reader);
                models.Add(track);
                trackIds.Add(track.Id);
            }
        }

        if (models.Count > 0)
        {
            var likedTrackIds = await GetLikedTrackIdsSubsetAsync(connection, trackIds, ownerId, ct).ConfigureAwait(false);
            for (int i = 0; i < models.Count; i++)
            {
                models[i].IsLiked = likedTrackIds.Contains(models[i].Id);
            }
        }

        return models;
    }

    /// <inheritdoc />
    public async Task<int> CountAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Tracks;";
        var scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(scalar);
    }

    /// <inheritdoc />
    public async Task<int> CountLikedAsync(string ownerId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT COUNT(*) FROM LikedTracks
            WHERE {OwnerMatchUnqualifiedSql};
            """;

        BindOwnerParameters(cmd, ownerId);

        var scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(scalar);
    }

    /// <inheritdoc />
    public async Task<int> CountLocalAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Tracks WHERE Id LIKE 'local_%' OR IsDownloaded = 1;";
        var scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(scalar);
    }

    #endregion

    #region Write

    /// <inheritdoc />
    public async Task UpsertAsync(TrackInfo track, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = GetUpsertSql();
        BindUpsertParameters(cmd, track, DateTime.UtcNow);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task UpsertBatchAsync(IEnumerable<TrackInfo> tracks, CancellationToken ct = default)
    {
        var trackList = tracks as IList<TrackInfo> ?? [.. tracks];
        if (trackList.Count == 0) return;

        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        try
        {
            var now = DateTime.UtcNow;

            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = GetUpsertSql();
            var slots = CreateUpsertParameters(cmd);

            for (int i = 0; i < trackList.Count; i++)
            {
                UpdateUpsertParameters(slots, trackList[i], now);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await transaction.RollbackAsync(ct).ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM Tracks WHERE Id = @id;";
        AddParameter(cmd, "@id", id);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SetLikedAsync(
        string id, string ownerId, bool liked, DateTime? likedAt = null, CancellationToken ct = default)
    {
        var changedAt = likedAt ?? DateTime.UtcNow;
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        if (liked)
        {
            await AddLikeAsync(cmd, ownerId, id, changedAt, changedAt, refreshOrder: false, ct).ConfigureAwait(false);
        }
        else
        {
            cmd.CommandText = $"""
                DELETE FROM LikedTracks
                WHERE TrackId = @id AND {OwnerMatchUnqualifiedSql};
                """;
            AddParameter(cmd, "@id", id);
            BindOwnerParameters(cmd, ownerId);
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 0)
                await WriteLikeStatsAsync(cmd, ownerId, id, liked: false, changedAt, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task AddLikeAsync(
        SqliteCommand cmd,
        string ownerId,
        string id,
        DateTime likedAt,
        DateTime changedAt,
        bool refreshOrder,
        CancellationToken ct)
    {
        var timestamp = likedAt.ToString("o", CultureInfo.InvariantCulture);
        string writeOwner = IsGuest(ownerId) ? string.Empty : ownerId;
        cmd.Parameters.Clear();
        cmd.CommandText = $"""
            INSERT INTO LikedTracks (OwnerId, TrackId, LikedAt)
            SELECT @writeOwner, @id, @likedAt
            WHERE NOT EXISTS (
                SELECT 1 FROM LikedTracks WHERE TrackId = @id AND {OwnerMatchUnqualifiedSql}
            );
            """;
        AddParameter(cmd, "@writeOwner", writeOwner);
        AddParameter(cmd, "@id", id);
        AddParameter(cmd, "@likedAt", timestamp);
        BindOwnerParameters(cmd, ownerId);
        if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 0)
        {
            await WriteLikeStatsAsync(cmd, ownerId, id, liked: true, changedAt, ct).ConfigureAwait(false);
        }
        else if (refreshOrder)
        {
            cmd.Parameters.Clear();
            cmd.CommandText = $"""
                UPDATE LikedTracks SET LikedAt = @likedAt
                WHERE TrackId = @id AND {OwnerMatchUnqualifiedSql};
                """;
            AddParameter(cmd, "@id", id);
            AddParameter(cmd, "@likedAt", timestamp);
            BindOwnerParameters(cmd, ownerId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task WriteLikeStatsAsync(
        SqliteCommand cmd,
        string ownerId,
        string id,
        bool liked,
        DateTime changedAt,
        CancellationToken ct)
    {
        cmd.Parameters.Clear();
        cmd.CommandText = liked
            ? """
                INSERT INTO TrackStats (OwnerId, TrackId, LastLikedUtcMs)
                VALUES (@ownerId, @id, @utcMs)
                ON CONFLICT(OwnerId, TrackId) DO UPDATE SET
                    LastLikedUtcMs = excluded.LastLikedUtcMs,
                    LastUnlikedUtcMs = NULL,
                    ConsecutiveEarlySkips = 0;
                """
            : """
                INSERT INTO TrackStats (OwnerId, TrackId, LastUnlikedUtcMs)
                VALUES (@ownerId, @id, @utcMs)
                ON CONFLICT(OwnerId, TrackId) DO UPDATE SET
                    LastUnlikedUtcMs = excluded.LastUnlikedUtcMs;
                """;
        AddParameter(cmd, "@ownerId", IsGuest(ownerId) ? string.Empty : ownerId);
        AddParameter(cmd, "@id", id);
        AddParameter(cmd, "@utcMs", new DateTimeOffset(changedAt).ToUnixTimeMilliseconds());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SetLikedBatchAsync(
        IReadOnlyList<string> trackIds,
        string ownerId,
        bool preserveOrder = true,
        CancellationToken ct = default)
    {
        if (trackIds.Count == 0) return;

        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;

            var baseTime = DateTime.UtcNow;
            for (int i = 0; i < trackIds.Count; i++)
            {
                var likedAt = preserveOrder ? baseTime.AddSeconds(-i) : baseTime;
                await AddLikeAsync(cmd, ownerId, trackIds[i], likedAt, baseTime, refreshOrder: true, ct)
                    .ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await transaction.RollbackAsync(ct).ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task SetDownloadedAsync(string id, bool downloaded, string? localPath, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE Tracks
            SET IsDownloaded = @downloaded,
                LocalPath = @localPath,
                UpdatedAt = @updatedAt
            WHERE Id = @id;
            """;

        AddParameter(cmd, "@downloaded", downloaded ? 1 : 0);
        AddParameter(cmd, "@localPath", (object?)localPath ?? DBNull.Value);
        AddParameter(cmd, "@updatedAt", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        AddParameter(cmd, "@id", id);

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ClearAllDownloadsAsync(CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE Tracks
            SET IsDownloaded = 0,
                LocalPath = NULL,
                UpdatedAt = @updatedAt
            WHERE IsDownloaded = 1;
            """;

        AddParameter(cmd, "@updatedAt", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SaveNormalizationMetadataAsync(
        string id,
        float integratedLufs,
        int source,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE Tracks
            SET IntegratedLufs = @lufs,
                IntegratedLufsSource = @source,
                UpdatedAt = @updatedAt
            WHERE Id = @id;
            """;

        AddParameter(cmd, "@lufs", integratedLufs);
        AddParameter(cmd, "@source", source);
        AddParameter(cmd, "@updatedAt", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        AddParameter(cmd, "@id", id);

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SetEqualizerPresetAsync(
        string id,
        string? presetId,
        CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE Tracks
            SET EqualizerPresetId = @presetId,
                UpdatedAt = @updatedAt
            WHERE Id = @id;
            """;

        AddParameter(cmd, "@presetId", string.IsNullOrEmpty(presetId) ? DBNull.Value : presetId);
        AddParameter(cmd, "@updatedAt", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        AddParameter(cmd, "@id", id);

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    #endregion

    #region History

    /// <inheritdoc />
    public async Task AddToHistoryAsync(string trackId, string ownerId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        try
        {
            var nowStr = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);

            // 1. Delete duplicate
            await using (var cmdDel = connection.CreateCommand())
            {
                cmdDel.Transaction = transaction;
                cmdDel.CommandText = $"""
                    DELETE FROM RecentlyPlayed
                    WHERE TrackId = @trackId
                      AND {OwnerMatchUnqualifiedSql};
                    """;
                AddParameter(cmdDel, "@trackId", trackId);
                BindOwnerParameters(cmdDel, ownerId);
                await cmdDel.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // 2. Insert new record
            await using (var cmdIns = connection.CreateCommand())
            {
                cmdIns.Transaction = transaction;
                cmdIns.CommandText = """
                    INSERT INTO RecentlyPlayed (TrackId, OwnerId, PlayedAt)
                    VALUES (@trackId, @ownerId, @playedAt);
                    """;
                AddParameter(cmdIns, "@trackId", trackId);
                AddParameter(cmdIns, "@ownerId", ownerId ?? string.Empty);
                AddParameter(cmdIns, "@playedAt", nowStr);
                await cmdIns.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // 3. Batch cleanup of old records exceeding the limit of 100
            await using (var cmdPrune = connection.CreateCommand())
            {
                cmdPrune.Transaction = transaction;
                cmdPrune.CommandText = $"""
                    DELETE FROM RecentlyPlayed
                    WHERE Id IN (
                        SELECT Id FROM RecentlyPlayed
                        WHERE {OwnerMatchUnqualifiedSql}
                        ORDER BY PlayedAt DESC
                        LIMIT -1 OFFSET 100
                    );
                    """;
                BindOwnerParameters(cmdPrune, ownerId);
                await cmdPrune.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await transaction.RollbackAsync(ct).ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task ClearHistoryAsync(string ownerId, CancellationToken ct = default)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            DELETE FROM RecentlyPlayed
            WHERE {OwnerMatchUnqualifiedSql};
            """;
        BindOwnerParameters(cmd, ownerId);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<List<TrackInfo>> GetAllAsync(string ownerId, int limit = 10000, int offset = 0, CancellationToken ct = default) =>
        QueryPagedTracksAsync(string.Empty, ownerId, limit, offset, ct);

    /// <inheritdoc />
    public Task<List<TrackInfo>> GetLocalTracksAsync(string ownerId, string[] cacheCandidates, Predicate<TrackInfo> include,
        string? query = null, int limit = 1000, int offset = 0, CancellationToken ct = default) =>
        QuerySearchAsync(query, ownerId, limit, offset, cacheCandidates, include, ct);

    private async Task<List<TrackInfo>> QueryPagedTracksAsync(
        string whereClause,
        string ownerId,
        int limit,
        int offset,
        CancellationToken ct)
    {
        await using var connection = await _factory.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = string.IsNullOrEmpty(whereClause)
            ? $"SELECT {TrackColumnsSelect} FROM Tracks t ORDER BY t.UpdatedAt DESC LIMIT @limit OFFSET @offset;"
            : $"SELECT {TrackColumnsSelect} FROM Tracks t WHERE {whereClause} ORDER BY t.UpdatedAt DESC LIMIT @limit OFFSET @offset;";

        return await ExecutePagedTrackQueryAsync(connection, cmd, ownerId, limit, offset, ct).ConfigureAwait(false);
    }

    private static async Task<List<TrackInfo>> ExecutePagedTrackQueryAsync(
        DbConnection connection,
        DbCommand cmd,
        string ownerId,
        int limit,
        int offset,
        CancellationToken ct,
        Predicate<TrackInfo>? include = null)
    {
        // With a live index, accept rows in order and stop reading as soon as the requested page is full.
        AddParameter(cmd, "@limit", include == null ? limit : -1);
        AddParameter(cmd, "@offset", include == null ? offset : 0);

        int initialCapacity = Math.Clamp(limit, 0, 256);
        var models = new List<TrackInfo>(initialCapacity);
        var trackIds = new List<string>(initialCapacity);

        await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while ((include == null || limit < 0 || models.Count < limit) && await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var track = ReadTrackInfo(reader);
                if (include != null)
                {
                    if (!include(track)) continue;
                    if (offset > 0) { offset--; continue; }
                }

                models.Add(track);
                trackIds.Add(track.Id);
            }
        }

        if (models.Count > 0)
        {
            var likedTrackIds = await GetLikedTrackIdsSubsetAsync(connection, trackIds, ownerId, ct).ConfigureAwait(false);
            for (int i = 0; i < models.Count; i++)
            {
                models[i].IsLiked = likedTrackIds.Contains(models[i].Id);
            }
        }

        return models;
    }

    #endregion

    private static AudioFormat? ParsePreferredFormat(string? container)
    {
        var format = YoutubeIdHelper.MapContainerToFormat(container);
        return format == AudioFormat.Unknown ? null : format;
    }

    private static string? PersistPreferredFormat(AudioFormat? format)
    {
        return format is { } value && value != AudioFormat.Unknown
            ? value.ToContainerName()
            : null;
    }

    #region Helpers

    /// <summary>
    /// Helper predicate to identify a guest or empty session eligible for merging into a single profile.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsGuest(string ownerId) => string.IsNullOrEmpty(ownerId) || ownerId == "guest";

    private static string[] GenerateParameterNames(int count)
    {
        var names = new string[count];
        for (int i = 0; i < count; i++)
            names[i] = $"@p{i}";
        return names;
    }

    /// <summary>
    /// Reads the <see cref="TrackInfo"/> track model directly from an active <see cref="DbDataReader"/>.
    /// </summary>
    /// <param name="reader">An instance of an open SQLite reader.</param>
    /// <param name="isLiked">Initial state of the liked flag.</param>
    /// <returns>An instance of the <see cref="TrackInfo"/> model.</returns>
    /// <remarks>
    /// Provides direct mapping by column indexes without reflection or intermediate allocations.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TrackInfo ReadTrackInfo(DbDataReader reader, bool isLiked = false)
    {
        var id = reader.GetString(0);
        var title = reader.GetString(1);
        var author = reader.GetString(2);
        var channelId = reader.IsDBNull(3) ? null : reader.GetString(3);
        var url = reader.GetString(4);
        var durationTicks = reader.GetInt64(5);
        var thumbnailUrl = reader.GetString(6);
        var isOfficialArtist = reader.GetInt32(7) != 0;
        var isMusic = reader.GetInt32(8) != 0;
        var isDisliked = reader.GetInt32(9) != 0;
        var isDownloaded = reader.GetInt32(10) != 0;
        var localPath = reader.IsDBNull(11) ? null : reader.GetString(11);
        var preferredContainer = reader.IsDBNull(12) ? null : reader.GetString(12);
        var preferredBitrate = reader.GetInt32(13);
        var radioSeedId = reader.IsDBNull(14) ? null : reader.GetString(14);
        float integratedLufs = reader.IsDBNull(15) ? float.NaN : Convert.ToSingle(reader.GetValue(15), CultureInfo.InvariantCulture);
        var integratedLufsSource = reader.GetInt32(16);
        var equalizerPresetId = reader.IsDBNull(17) ? null : reader.GetString(17);

        return new TrackInfo
        {
            Id = id,
            Title = title,
            Author = author,
            ChannelId = channelId,
            Url = url,
            Duration = TimeSpan.FromTicks(durationTicks),
            ThumbnailUrl = thumbnailUrl,
            IsOfficialArtist = isOfficialArtist,
            IsMusic = isMusic,
            IsDisliked = isDisliked,
            IsDownloaded = isDownloaded,
            LocalPath = localPath,
            PreferredFormat = ParsePreferredFormat(preferredContainer),
            PreferredBitrate = preferredBitrate,
            RadioSeedId = radioSeedId,
            IntegratedLufs = integratedLufs,
            IntegratedLufsSource = (LoudnessSource)integratedLufsSource,
            EqualizerPresetId = equalizerPresetId,
            IsLiked = isLiked
        };
    }

    /// <summary>
    /// Checks if a track is marked as liked for the current owner.
    /// </summary>
    private static async Task<bool> CheckIsLikedAsync(DbConnection connection, string trackId, string ownerId, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT 1 FROM LikedTracks
            WHERE TrackId = @id
              AND {OwnerMatchUnqualifiedSql}
            LIMIT 1;
            """;

        AddParameter(cmd, "@id", trackId);
        BindOwnerParameters(cmd, ownerId);

        var scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return scalar is not null && scalar != DBNull.Value;
    }

    /// <summary>
    /// Batch fetches identifiers of liked tracks for the provided set of IDs.
    /// </summary>
    private static async Task<HashSet<string>> GetLikedTrackIdsSubsetAsync(
        DbConnection connection,
        IEnumerable<string> trackIds,
        string ownerId,
        CancellationToken ct)
    {
        var likedSet = new HashSet<string>(StringComparer.Ordinal);
        var idList = trackIds as IList<string> ?? [.. trackIds];
        if (idList.Count == 0) return likedSet;

        // A bounded JSON bind avoids rebuilding SQL and allocating a parameter per track.
        const int chunkSize = 500;
        var ids = new List<string>(Math.Min(chunkSize, idList.Count));
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT TrackId FROM LikedTracks
            WHERE TrackId IN (SELECT value FROM json_each(@ids))
              AND {OwnerMatchUnqualifiedSql};
            """;
        BindOwnerParameters(cmd, ownerId);
        var batch = AddParameter(cmd, "@ids", string.Empty);

        for (int i = 0; i < idList.Count; i += chunkSize)
        {
            ct.ThrowIfCancellationRequested();
            ids.Clear();
            int count = Math.Min(chunkSize, idList.Count - i);
            for (int j = 0; j < count; j++)
                ids.Add(idList[i + j]);
            batch.Value = JsonSerializer.Serialize(ids, AppJsonContext.Default.ListString);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                likedSet.Add(reader.GetString(0));
            }
        }

        return likedSet;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindOwnerParameters(DbCommand cmd, string? ownerId)
    {
        bool guest = IsGuest(ownerId ?? string.Empty);
        AddParameter(cmd, "@isGuest", guest ? 1 : 0);
        AddParameter(cmd, "@ownerId", ownerId ?? string.Empty);
    }

    /// <summary>
    /// Adds a strongly typed parameter to the SQLite command.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static DbParameter AddParameter(DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
        return p;
    }

    /// <summary>
    /// Returns an atomic SQL query for inserting or updating a track.
    /// </summary>
    private static string GetUpsertSql() => """
        INSERT INTO Tracks (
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
        )
        ON CONFLICT(Id) DO UPDATE SET
            Title = excluded.Title,
            Author = excluded.Author,
            ChannelId = excluded.ChannelId,
            Url = excluded.Url,
            DurationTicks = CASE WHEN excluded.DurationTicks > 0 THEN excluded.DurationTicks ELSE Tracks.DurationTicks END,
            ThumbnailUrl = excluded.ThumbnailUrl,
            IsOfficialArtist = CASE WHEN excluded.IsOfficialArtist = 1 THEN 1 ELSE Tracks.IsOfficialArtist END,
            IsMusic = CASE WHEN excluded.IsMusic = 1 THEN 1 ELSE Tracks.IsMusic END,
            IsDisliked = excluded.IsDisliked,
            IsDownloaded = excluded.IsDownloaded,
            LocalPath = excluded.LocalPath,
            PreferredContainer = CASE WHEN excluded.PreferredContainer IS NOT NULL THEN excluded.PreferredContainer ELSE Tracks.PreferredContainer END,
            PreferredBitrate = CASE WHEN excluded.PreferredBitrate > 0 THEN excluded.PreferredBitrate ELSE Tracks.PreferredBitrate END,
            RadioSeedId = excluded.RadioSeedId,
            IntegratedLufs = CASE WHEN excluded.IntegratedLufs IS NOT NULL THEN excluded.IntegratedLufs ELSE Tracks.IntegratedLufs END,
            IntegratedLufsSource = CASE WHEN excluded.IntegratedLufs IS NOT NULL THEN excluded.IntegratedLufsSource ELSE Tracks.IntegratedLufsSource END,
            EqualizerPresetId = CASE WHEN excluded.EqualizerPresetId IS NOT NULL THEN excluded.EqualizerPresetId ELSE Tracks.EqualizerPresetId END,
            UpdatedAt = excluded.UpdatedAt;
        """;

    private readonly record struct UpsertParameterSlots(
        DbParameter Id,
        DbParameter Title,
        DbParameter Author,
        DbParameter ChannelId,
        DbParameter Url,
        DbParameter DurationTicks,
        DbParameter ThumbnailUrl,
        DbParameter IsOfficialArtist,
        DbParameter IsMusic,
        DbParameter IsDisliked,
        DbParameter IsDownloaded,
        DbParameter LocalPath,
        DbParameter PreferredContainer,
        DbParameter PreferredBitrate,
        DbParameter RadioSeedId,
        DbParameter IntegratedLufs,
        DbParameter IntegratedLufsSource,
        DbParameter EqualizerPresetId,
        DbParameter CreatedAt,
        DbParameter UpdatedAt);

    private static UpsertParameterSlots CreateUpsertParameters(DbCommand cmd) => new(
        AddParameter(cmd, "@id", null),
        AddParameter(cmd, "@title", null),
        AddParameter(cmd, "@author", null),
        AddParameter(cmd, "@channelId", null),
        AddParameter(cmd, "@url", null),
        AddParameter(cmd, "@durationTicks", null),
        AddParameter(cmd, "@thumbnailUrl", null),
        AddParameter(cmd, "@isOfficialArtist", null),
        AddParameter(cmd, "@isMusic", null),
        AddParameter(cmd, "@isDisliked", null),
        AddParameter(cmd, "@isDownloaded", null),
        AddParameter(cmd, "@localPath", null),
        AddParameter(cmd, "@preferredContainer", null),
        AddParameter(cmd, "@preferredBitrate", null),
        AddParameter(cmd, "@radioSeedId", null),
        AddParameter(cmd, "@integratedLufs", null),
        AddParameter(cmd, "@integratedLufsSource", null),
        AddParameter(cmd, "@equalizerPresetId", null),
        AddParameter(cmd, "@createdAt", null),
        AddParameter(cmd, "@updatedAt", null));

    private static void UpdateUpsertParameters(in UpsertParameterSlots slots, TrackInfo track, DateTime now)
    {
        var nowStr = now.ToString("o", CultureInfo.InvariantCulture);

        slots.Id.Value = track.Id;
        slots.Title.Value = track.Title ?? string.Empty;
        slots.Author.Value = track.Author ?? string.Empty;
        slots.ChannelId.Value = (object?)track.ChannelId ?? DBNull.Value;
        slots.Url.Value = track.Url ?? string.Empty;
        slots.DurationTicks.Value = track.Duration.Ticks;
        slots.ThumbnailUrl.Value = track.ThumbnailUrl ?? string.Empty;
        slots.IsOfficialArtist.Value = track.IsOfficialArtist ? 1 : 0;
        slots.IsMusic.Value = track.IsMusic ? 1 : 0;
        slots.IsDisliked.Value = track.IsDisliked ? 1 : 0;
        slots.IsDownloaded.Value = track.IsDownloaded ? 1 : 0;
        slots.LocalPath.Value = (object?)track.LocalPath ?? DBNull.Value;
        slots.PreferredContainer.Value = (object?)PersistPreferredFormat(track.PreferredFormat) ?? DBNull.Value;
        slots.PreferredBitrate.Value = track.PreferredBitrate;
        slots.RadioSeedId.Value = (object?)track.RadioSeedId ?? DBNull.Value;
        slots.IntegratedLufs.Value = float.IsNaN(track.IntegratedLufs) || !float.IsFinite(track.IntegratedLufs)
            ? DBNull.Value
            : track.IntegratedLufs;
        slots.IntegratedLufsSource.Value = (int)track.IntegratedLufsSource;
        slots.EqualizerPresetId.Value = (object?)track.EqualizerPresetId ?? DBNull.Value;
        slots.CreatedAt.Value = nowStr;
        slots.UpdatedAt.Value = nowStr;
    }

    /// <summary>
    /// Binds track model values to the Upsert query parameters.
    /// </summary>
    private static void BindUpsertParameters(DbCommand cmd, TrackInfo track, DateTime now)
    {
        var slots = CreateUpsertParameters(cmd);
        UpdateUpsertParameters(slots, track, now);
    }

    #endregion
}