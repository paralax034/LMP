using LMP.Core.Data;
using LMP.Core.Data.Repositories;
using LMP.Tests.Framework;
using Microsoft.Data.Sqlite;

namespace LMP.Tests.Unit;

/// <summary>
/// Unit tests for Phase 1 listening analytics (#37):
/// <see cref="PlaySessionClassifier"/>, SQLite v7 -> v8 migration and safety backup gating,
/// and <see cref="PlayStatsRepository"/> / artist folding invariants against isolated temporary databases.
/// </summary>
public static class PlayStatsTests
{
    [TestMethod(TestCategory.Unit,
        "PlaySessionClassifier: Drop, Short Track, Seek-End, PositiveAction, Prev, Burst, Live, AppExit",
        Group = TestGroups.Storage, Order = 44)]
    public static Task TestPlaySessionClassifierRulesAsync()
    {
        // 1. Persistence drop rules
        TestAssert.False(PlaySessionClassifier.ShouldPersist(
            startedAtUnixMs: 0,
            playedMs: 60_000,
            isIncognito: false));
        TestAssert.False(PlaySessionClassifier.ShouldPersist(
            startedAtUnixMs: 1_000,
            playedMs: 60_000,
            isIncognito: true));
        TestAssert.False(PlaySessionClassifier.ShouldPersist(
            startedAtUnixMs: 1_000,
            playedMs: 2_999,
            isIncognito: false));
        TestAssert.True(PlaySessionClassifier.ShouldPersist(
            startedAtUnixMs: 1_000,
            playedMs: 3_000,
            isIncognito: false));

        // 2. Short tracks (< 30s)
        // < 5s track requires PlayedMs >= DurationMs
        TestAssert.False(PlaySessionClassifier.IsCompleted(playedMs: 3_999, durationMs: 4_000));
        TestAssert.True(PlaySessionClassifier.IsCompleted(playedMs: 4_000, durationMs: 4_000));

        // 6s track: 80% = 4800ms, but floor is 5000ms
        TestAssert.False(PlaySessionClassifier.IsCompleted(playedMs: 4_900, durationMs: 6_000));
        TestAssert.True(PlaySessionClassifier.IsCompleted(playedMs: 5_000, durationMs: 6_000));

        // 20s track: 80% = 16000ms
        TestAssert.False(PlaySessionClassifier.IsCompleted(playedMs: 15_999, durationMs: 20_000));
        TestAssert.True(PlaySessionClassifier.IsCompleted(playedMs: 16_000, durationMs: 20_000));

        // 3. Long tracks (>= 30s) capped at 240s, and seek-to-last-5s NaturalEnd must NOT be Completed
        TestAssert.Equal(PlayOutcome.SkippedEarly,
            PlaySessionClassifier.Classify(
                playedMs: 5_000, durationMs: 180_000,
                PlayEndReason.NaturalEnd, PlaySessionFlags.None));
        TestAssert.Equal(PlayOutcome.Completed,
            PlaySessionClassifier.Classify(
                playedMs: 90_000, durationMs: 180_000,
                PlayEndReason.UserNext, PlaySessionFlags.None));
        TestAssert.False(PlaySessionClassifier.IsCompleted(playedMs: 239_999, durationMs: 600_000));
        TestAssert.True(PlaySessionClassifier.IsCompleted(playedMs: 240_000, durationMs: 600_000));

        // 4. Like at 12s (HadPositiveAction) -> Interrupted (not skip)
        var likedOutcome = PlaySessionClassifier.Classify(
            playedMs: 12_000,
            durationMs: 180_000,
            PlayEndReason.UserNext,
            PlaySessionFlags.HadPositiveAction);
        TestAssert.Equal(PlayOutcome.Interrupted, likedOutcome);
        TestAssert.False(PlaySessionClassifier.IsAutoEarlySkip(
            likedOutcome, PlayStartReason.AutoNext, PlaySource.Playlist, PlaySessionFlags.HadPositiveAction));

        // 5. UserPrev at 10s -> Interrupted (not penalized)
        TestAssert.Equal(PlayOutcome.Interrupted,
            PlaySessionClassifier.Classify(
                playedMs: 10_000, durationMs: 180_000,
                PlayEndReason.UserPrev, PlaySessionFlags.None));

        // 6. Burst navigation prevents AutoEarlySkip penalty even when outcome is SkippedEarly
        var burstOutcome = PlaySessionClassifier.Classify(
            playedMs: 8_000,
            durationMs: 180_000,
            PlayEndReason.UserNext,
            PlaySessionFlags.WasBurstNavigation);
        TestAssert.Equal(PlayOutcome.SkippedEarly, burstOutcome);
        TestAssert.False(PlaySessionClassifier.IsAutoEarlySkip(
            burstOutcome, PlayStartReason.AutoNext, PlaySource.Playlist, PlaySessionFlags.WasBurstNavigation));
        TestAssert.True(PlaySessionClassifier.IsAutoEarlySkip(
            PlayOutcome.SkippedEarly, PlayStartReason.AutoNext, PlaySource.Playlist, PlaySessionFlags.None));
        TestAssert.False(PlaySessionClassifier.IsAutoEarlySkip(
            PlayOutcome.SkippedEarly, PlayStartReason.AutoNext, PlaySource.Search, PlaySessionFlags.None));

        // 7. Live stream (DurationMs == 0): threshold is 30s
        TestAssert.Equal(PlayOutcome.SkippedMid,
            PlaySessionClassifier.Classify(
                playedMs: 29_999, durationMs: 0,
                PlayEndReason.UserNext, PlaySessionFlags.IsLiveStream));
        TestAssert.Equal(PlayOutcome.Completed,
            PlaySessionClassifier.Classify(
                playedMs: 30_000, durationMs: 0,
                PlayEndReason.UserStop, PlaySessionFlags.IsLiveStream));

        // 8. AppExit before and after Completed threshold
        TestAssert.Equal(PlayOutcome.Interrupted,
            PlaySessionClassifier.Classify(
                playedMs: 15_000, durationMs: 180_000,
                PlayEndReason.AppExit, PlaySessionFlags.None));
        TestAssert.Equal(PlayOutcome.Completed,
            PlaySessionClassifier.Classify(
                playedMs: 95_000, durationMs: 180_000,
                PlayEndReason.AppExit, PlaySessionFlags.None));

        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "PlaySessionClassifier: continuous completion threshold",
        Group = TestGroups.Storage, Order = 50)]
    public static Task TestCompletionThresholdAsync()
    {
        (long DurationMs, long ThresholdMs)[] cases =
        [
            (29_999, 23_999),
            (30_000, 24_000),
            (47_999, 24_000),
            (48_000, 24_000),
            (49_000, 24_500),
            (180_000, 90_000),
            (3_600_000, 240_000)
        ];

        foreach (var (duration, threshold) in cases)
        {
            TestAssert.False(PlaySessionClassifier.IsCompleted(threshold - 1, duration));
            TestAssert.True(PlaySessionClassifier.IsCompleted(threshold, duration));
        }

        TestAssert.Equal(PlayOutcome.SkippedEarly, PlaySessionClassifier.Classify(
            20_000, 29_999, PlayEndReason.UserNext, PlaySessionFlags.None));
        TestAssert.Equal(PlayOutcome.SkippedEarly, PlaySessionClassifier.Classify(
            20_000, 30_000, PlayEndReason.UserNext, PlaySessionFlags.None));
        TestAssert.Equal(PlayOutcome.SkippedMid, PlaySessionClassifier.Classify(
            23_999, 30_000, PlayEndReason.UserNext, PlaySessionFlags.None));
        TestAssert.Equal(PlayOutcome.Completed, PlaySessionClassifier.Classify(
            24_000, 30_000, PlayEndReason.UserNext, PlaySessionFlags.None));

        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit,
        "SQLite Schema v7 -> v8 Migration & Backup Only Before Upgrade",
        Group = TestGroups.Storage, Order = 45)]
    public static async Task TestSchemaV7ToV8MigrationAndBackupGatingAsync()
    {
        string scratch = CreateScratchDirectory();
        string dbPath = Path.Combine(scratch, "upgrade.db");

        try
        {
            var factory = new LowMemorySqliteConnectionFactory(dbPath);

            // Seed a legacy v7 database without PlaySessions or TrackStats
            await using (var conn = factory.CreateConnection())
            {
                await conn.OpenAsync();
                await ExecuteAsync(conn, """
                    CREATE TABLE "Tracks" (
                        "Id" TEXT NOT NULL PRIMARY KEY,
                        "Title" TEXT NOT NULL,
                        "Author" TEXT NOT NULL,
                        "ChannelId" TEXT NULL,
                        "Url" TEXT NOT NULL,
                        "DurationTicks" INTEGER NOT NULL,
                        "ThumbnailUrl" TEXT NOT NULL,
                        "IsOfficialArtist" INTEGER NOT NULL,
                        "IsMusic" INTEGER NOT NULL,
                        "IsDisliked" INTEGER NOT NULL,
                        "IsDownloaded" INTEGER NOT NULL,
                        "LocalPath" TEXT NULL,
                        "PreferredContainer" TEXT NULL,
                        "PreferredBitrate" INTEGER NOT NULL,
                        "RadioSeedId" TEXT NULL,
                        "IntegratedLufs" REAL NULL,
                        "IntegratedLufsSource" INTEGER NOT NULL DEFAULT 0,
                        "EqualizerPresetId" TEXT NULL,
                        "CreatedAt" TEXT NOT NULL,
                        "UpdatedAt" TEXT NOT NULL
                    );
                    PRAGMA user_version = 7;
                    """);
            }

            int backupCalls = 0;
            bool safetyBackupCreated = false;
            DatabaseExtensions.MigrateExistingDatabase(
                factory,
                dbPath,
                fastMode: false,
                ref safetyBackupCreated,
                backupAction: (src, dst) =>
                {
                    backupCalls++;
                    DatabaseExtensions.CreateConsistentBackup(src, dst);
                });

            TestAssert.Equal(1, backupCalls, "Safety backup must execute exactly once before v7 -> v8 upgrade");
            TestAssert.True(safetyBackupCreated);
            TestAssert.True(File.Exists(dbPath + ".bak"), "Consistent backup file must exist after schema upgrade");

            // Verify version and v8 tables/indexes exist
            await using (var conn = await factory.OpenConnectionAsync())
            {
                TestAssert.Equal(DatabaseExtensions.CurrentDbVersion, await conn.GetDatabaseVersionAsync());
                TestAssert.Equal(2L, await ScalarInt64Async(conn,
                    "SELECT count(*) FROM sqlite_master WHERE type = 'table' " +
                        "AND name IN ('PlaySessions', 'TrackStats');"));
                TestAssert.Equal(2L, await ScalarInt64Async(conn,
                    "SELECT count(*) FROM sqlite_master WHERE type = 'index' " +
                        "AND name IN ('IX_PlaySessions_OwnerId_StartedAtUnixMs', " +
                        "'IX_PlaySessions_OwnerId_TrackId_StartedAtUnixMs');"));
            }

            // Second non-fast launch on already up-to-date v8 database MUST NOT run backup
            int secondLaunchBackupCalls = 0;
            bool secondBackupFlag = false;
            DatabaseExtensions.MigrateExistingDatabase(
                factory,
                dbPath,
                fastMode: false,
                ref secondBackupFlag,
                backupAction: (_, _) => secondLaunchBackupCalls++);

            TestAssert.Equal(0, secondLaunchBackupCalls,
                "Up-to-date database must skip CreateConsistentBackup on normal startup");
            TestAssert.False(secondBackupFlag);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(scratch);
        }
    }

    [TestMethod(TestCategory.Unit,
        "PlayStatsRepository: Isolation, Unknown Track, Unlike Rehab, Rebuild, Offsets, Cyrillic Artists",
        Group = TestGroups.Storage, Order = 46)]
    public static async Task TestPlayStatsRepositoryEndToEndAsync()
    {
        string scratch = CreateScratchDirectory();
        string dbPath = Path.Combine(scratch, "playstats.db");

        try
        {
            var factory = new LowMemorySqliteConnectionFactory(dbPath);
            await using (var conn = await factory.OpenConnectionAsync())
            {
                await conn.ApplySchemaMigrationAsync(DatabaseExtensions.CurrentDbVersion);
            }

            var repo = new PlayStatsRepository(factory);
            var tracks = new TrackRepository(factory);

            var trackUnknown = new TrackInfo
            {
                Id = "yt_unknown0001",
                Title = "Звезда по имени Солнце",
                Author = "Кино",
                Url = "https://www.youtube.com/watch?v=unknown0001",
                Duration = TimeSpan.FromMinutes(3)
            };

            var trackTopic = new TrackInfo
            {
                Id = "yt_topic000002",
                Title = "Группа крови",
                Author = "КИНО - Topic",
                Url = "https://www.youtube.com/watch?v=topic000002",
                Duration = TimeSpan.FromMinutes(4)
            };

            // 1. Unknown track is auto-inserted into Tracks via INSERT OR IGNORE + OwnerId isolation (guest '' vs
            // 'guest' vs 'userA')
            // 23:00 UTC
            long t1Start = new DateTimeOffset(2025, 3, 10, 23, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            long t1End = t1Start + 120_000;

            await repo.RecordSessionAsync(trackUnknown, new PlaySessionRecord
            {
                OwnerId = "guest",
                TrackId = trackUnknown.Id,
                StartedAtUnixMs = t1Start,
                EndedAtUnixMs = t1End,
                LocalOffsetMinutes = 180, // UTC+3 -> local 02:00 on 2025-03-11
                PlayedMs = 120_000,
                DurationMs = 180_000,
                MaxPositionMs = 120_000,
                SeekBackCount = 1,
                StartReason = PlayStartReason.ManualClick,
                EndReason = PlayEndReason.NaturalEnd,
                Outcome = PlayOutcome.Completed,
                Source = PlaySource.Playlist,
                SourceId = "pl_1",
                PlaybackMedium = PlaybackMedium.Network,
                Flags = PlaySessionFlags.None
            });

            // Verify track was inserted into Tracks
            await using (var conn = await factory.OpenConnectionAsync())
            {
                TestAssert.Equal(1L, await ScalarInt64Async(conn,
                    $"SELECT count(*) FROM Tracks WHERE Id = '{trackUnknown.Id}';"));
            }

            // Guest lookup using "" matches record written with "guest", while "userA" sees nothing
            var guestStats = await repo.GetTrackStatsAsync(string.Empty, trackUnknown.Id);
            TestAssert.NotNull(guestStats);
            TestAssert.Equal(1, guestStats.ValidPlayCount);
            TestAssert.Equal(1, guestStats.ManualPlayCount);
            TestAssert.Equal(120_000L, guestStats.TotalPlayedMs);
            TestAssert.Equal(1, guestStats.TotalSeekBacks);
            TestAssert.Null(await repo.GetTrackStatsAsync("userA", trackUnknown.Id));

            // 2. Same UTC timestamp with UTC-5 offset -> local 18:00 on 2025-03-10
            long t2Start = t1Start;
            long t2End = t2Start + 150_000;
            await repo.RecordSessionAsync(trackTopic, new PlaySessionRecord
            {
                OwnerId = string.Empty,
                TrackId = trackTopic.Id,
                StartedAtUnixMs = t2Start,
                EndedAtUnixMs = t2End,
                LocalOffsetMinutes = -300, // UTC-5 -> local 18:00 on 2025-03-10
                PlayedMs = 150_000,
                DurationMs = 240_000,
                MaxPositionMs = 150_000,
                StartReason = PlayStartReason.AutoNext,
                EndReason = PlayEndReason.NaturalEnd,
                Outcome = PlayOutcome.Completed,
                Source = PlaySource.Playlist,
                PlaybackMedium = PlaybackMedium.DiskCache,
                Flags = PlaySessionFlags.None
            });

            var hourly = await repo.GetHourlyDistributionAsync("guest", t1Start - 1_000, t1End + 1_000);
            TestAssert.Equal(2, hourly.Count);
            TestAssert.Equal(2, hourly[0].LocalHour);
            TestAssert.Equal(120_000L, hourly[0].TotalPlayedMs);
            TestAssert.Equal(18, hourly[1].LocalHour);
            TestAssert.Equal(150_000L, hourly[1].TotalPlayedMs);

            var daily = await repo.GetDailyActivityAsync("guest", t1Start - 1_000, t1End + 1_000);
            TestAssert.Equal(2, daily.Count);
            TestAssert.Equal("2025-03-10", daily[0].LocalDate);
            TestAssert.Equal("2025-03-11", daily[1].LocalDate);

            // 3. C# Cyrillic artist grouping ("Кино" + "КИНО - Topic")
            var aggregates = await repo.GetPeriodTrackAggregatesAsync("guest", t1Start - 1_000, t2End + 1_000);
            var topArtists = PlaySessionClassifier.AggregateArtists(aggregates, limit: 10);
            TestAssert.Equal(1, topArtists.Count,
                "Cyrillic artists 'Кино' and 'КИНО - Topic' must fold into one artist");
            TestAssert.Equal(270_000L, topArtists[0].TotalPlayedMs);
            TestAssert.Equal(2, topArtists[0].UniqueTrackCount);
            TestAssert.Equal(2, topArtists[0].CompletedCount);

            // 4. AutoEarlySkips + Unlike + Rehabilitation via re-like and via Completed
            long t3Start = t2End + 10_000;
            await tracks.SetLikedAsync(trackUnknown.Id, "userA", true, AtUtc(t3Start - 1_000));
            await repo.RecordSessionAsync(trackUnknown, new PlaySessionRecord
            {
                OwnerId = "userA",
                TrackId = trackUnknown.Id,
                StartedAtUnixMs = t3Start,
                EndedAtUnixMs = t3Start + 8_000,
                LocalOffsetMinutes = 0,
                PlayedMs = 8_000,
                DurationMs = 180_000,
                MaxPositionMs = 8_000,
                StartReason = PlayStartReason.AutoNext,
                EndReason = PlayEndReason.UserNext,
                Outcome = PlayOutcome.SkippedEarly,
                Source = PlaySource.Playlist,
                PlaybackMedium = PlaybackMedium.Network,
                Flags = PlaySessionFlags.None
            });

            long t4Start = t3Start + 20_000;
            await repo.RecordSessionAsync(trackUnknown, new PlaySessionRecord
            {
                OwnerId = "userA",
                TrackId = trackUnknown.Id,
                StartedAtUnixMs = t4Start,
                EndedAtUnixMs = t4Start + 9_000,
                LocalOffsetMinutes = 0,
                PlayedMs = 9_000,
                DurationMs = 180_000,
                MaxPositionMs = 9_000,
                StartReason = PlayStartReason.AutoNext,
                EndReason = PlayEndReason.UserNext,
                Outcome = PlayOutcome.SkippedEarly,
                Source = PlaySource.Playlist,
                PlaybackMedium = PlaybackMedium.Network,
                Flags = PlaySessionFlags.None
            });

            long unlikeTs = t4Start + 30_000;
            await tracks.SetLikedAsync(trackUnknown.Id, "userA", false, AtUtc(unlikeTs));

            var userAStats = await repo.GetTrackStatsAsync("userA", trackUnknown.Id);
            TestAssert.NotNull(userAStats);
            TestAssert.Equal(2, userAStats.AutoEarlySkipCount);
            TestAssert.Equal(2, userAStats.ConsecutiveEarlySkips);
            TestAssert.Equal(unlikeTs, userAStats.LastUnlikedUtcMs);

            // Re-like rehabilitates LastUnlikedUtcMs and ConsecutiveEarlySkips
            await tracks.SetLikedAsync(trackUnknown.Id, "userA", true, AtUtc(unlikeTs + 5_000));
            userAStats = await repo.GetTrackStatsAsync("userA", trackUnknown.Id);
            TestAssert.NotNull(userAStats);
            TestAssert.False(userAStats.LastUnlikedUtcMs.HasValue);
            TestAssert.Equal(0, userAStats.ConsecutiveEarlySkips);

            // Add another early skip, then rehabilitate via Completed play
            long t5Start = unlikeTs + 10_000;
            await repo.RecordSessionAsync(trackUnknown, new PlaySessionRecord
            {
                OwnerId = "userA",
                TrackId = trackUnknown.Id,
                StartedAtUnixMs = t5Start,
                EndedAtUnixMs = t5Start + 7_000,
                LocalOffsetMinutes = 0,
                PlayedMs = 7_000,
                DurationMs = 180_000,
                MaxPositionMs = 7_000,
                StartReason = PlayStartReason.AutoNext,
                EndReason = PlayEndReason.UserNext,
                Outcome = PlayOutcome.SkippedEarly,
                Source = PlaySource.Playlist,
                PlaybackMedium = PlaybackMedium.Network,
                Flags = PlaySessionFlags.None
            });
            await tracks.SetLikedAsync(trackUnknown.Id, "userA", true, AtUtc(t5Start + 10_000));
            userAStats = await repo.GetTrackStatsAsync("userA", trackUnknown.Id);
            TestAssert.Equal(1, userAStats!.ConsecutiveEarlySkips, "Duplicate likes must not reset the streak");

            long t6Start = t5Start + 20_000;
            await repo.RecordSessionAsync(trackUnknown, new PlaySessionRecord
            {
                OwnerId = "userA",
                TrackId = trackUnknown.Id,
                StartedAtUnixMs = t6Start,
                EndedAtUnixMs = t6Start + 100_000,
                LocalOffsetMinutes = 0,
                PlayedMs = 100_000,
                DurationMs = 180_000,
                MaxPositionMs = 100_000,
                StartReason = PlayStartReason.ManualClick,
                EndReason = PlayEndReason.NaturalEnd,
                Outcome = PlayOutcome.Completed,
                Source = PlaySource.Playlist,
                PlaybackMedium = PlaybackMedium.Network,
                Flags = PlaySessionFlags.None
            });
            userAStats = await repo.GetTrackStatsAsync("userA", trackUnknown.Id);
            TestAssert.Equal(0, userAStats!.ConsecutiveEarlySkips);
            TestAssert.Equal(1, userAStats.ValidPlayCount);

            // 5. DeleteSessionsInRangeAsync + RebuildTrackStatsAsync preserving IsExcludedFromStats and
            // LastUnlikedUtcMs
            long preservedUnlikeTs = t6Start + 200_000;
            await repo.SetTrackExcludedAsync("userA", trackUnknown.Id, excluded: true);
            await tracks.SetLikedAsync(trackUnknown.Id, "userA", false, AtUtc(preservedUnlikeTs));

            // Excluded track is hidden from period aggregates by default
            var excludedFiltered = await repo.GetPeriodTrackAggregatesAsync(
                "userA", t3Start - 1_000, t6Start + 200_000);
            TestAssert.Equal(0, excludedFiltered.Count);

            var beforeRebuild = await repo.GetTrackStatsAsync("userA", trackUnknown.Id);
            await repo.RebuildTrackStatsAsync("userA");
            var afterRebuild = await repo.GetTrackStatsAsync("userA", trackUnknown.Id);
            TestAssert.Equal(beforeRebuild, afterRebuild, "Incremental and rebuilt projections must match");

            // Delete the final Completed session (t6Start); remaining are 3 AutoEarlySkips (t3, t4, t5)
            int deleted = await repo.DeleteSessionsInRangeAsync("userA", t6Start, t6Start + 1_000);
            TestAssert.Equal(1, deleted);

            var rebuilt = await repo.GetTrackStatsAsync("userA", trackUnknown.Id);
            TestAssert.NotNull(rebuilt);
            TestAssert.True(rebuilt.IsExcludedFromStats, "RebuildTrackStatsAsync must preserve IsExcludedFromStats");
            TestAssert.Equal(preservedUnlikeTs, rebuilt.LastUnlikedUtcMs,
                "RebuildTrackStatsAsync must preserve LastUnlikedUtcMs");
            TestAssert.Equal(0, rebuilt.ValidPlayCount);
            TestAssert.Equal(3, rebuilt.AutoEarlySkipCount);
            TestAssert.Equal(1, rebuilt.ConsecutiveEarlySkips, "Rebuilding must not revive skips before the last like");
            TestAssert.Equal(24_000L, rebuilt.TotalPlayedMs);

            await repo.RebuildTrackStatsAsync("userA");
            var rebuiltAgain = await repo.GetTrackStatsAsync("userA", trackUnknown.Id);
            TestAssert.NotNull(rebuiltAgain);
            TestAssert.Equal(1, rebuiltAgain.ConsecutiveEarlySkips, "The like boundary must survive repeated rebuilds");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(scratch);
        }
    }

    [TestMethod(TestCategory.Unit, "TrackRepository: rollback single and batch likes on stats failure",
        Group = TestGroups.Storage, Order = 47)]
    public static async Task TestLikeRollbackAsync()
    {
        string scratch = CreateScratchDirectory();
        try
        {
            var factory = new LowMemorySqliteConnectionFactory(Path.Combine(scratch, "likes.db"));
            await using var connection = await factory.OpenConnectionAsync();
            await connection.ApplySchemaMigrationAsync(DatabaseExtensions.CurrentDbVersion);
            await ExecuteAsync(connection, """
                CREATE TRIGGER RejectTrackStats BEFORE INSERT ON TrackStats
                WHEN NEW.TrackId = 'yt_like_rollback'
                BEGIN
                    SELECT RAISE(ABORT, 'Test stats write failure');
                END;
                """);

            var tracks = new TrackRepository(factory);
            const string id = "yt_like_rollback";
            await tracks.UpsertAsync(new TrackInfo { Id = id });
            bool rejected = false;
            try
            {
                await tracks.SetLikedAsync(id, "userA", true);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                rejected = true;
            }

            TestAssert.True(rejected, "The trigger must reject the statistics write");
            TestAssert.Equal(0L, await ScalarInt64Async(connection, "SELECT COUNT(*) FROM LikedTracks;"));
            TestAssert.Equal(0L, await ScalarInt64Async(connection, "SELECT COUNT(*) FROM TrackStats;"));

            const string firstId = "yt_like_before_failure";
            await tracks.UpsertAsync(new TrackInfo { Id = firstId });
            rejected = false;
            try
            {
                await tracks.SetLikedBatchAsync([firstId, id], "userA");
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                rejected = true;
            }

            TestAssert.True(rejected, "A failed batch must roll back earlier writes");
            TestAssert.Equal(0L, await ScalarInt64Async(connection, "SELECT COUNT(*) FROM LikedTracks;"));
            TestAssert.Equal(0L, await ScalarInt64Async(connection, "SELECT COUNT(*) FROM TrackStats;"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(scratch);
        }
    }

    [TestMethod(TestCategory.Unit, "TrackRepository: cloud re-like updates stats only on transition",
        Group = TestGroups.Storage, Order = 48)]
    public static async Task TestBatchLikeTransitionAsync()
    {
        string scratch = CreateScratchDirectory();
        try
        {
            var factory = new LowMemorySqliteConnectionFactory(Path.Combine(scratch, "batch-likes.db"));
            await using var conn = await factory.OpenConnectionAsync();
            await conn.ApplySchemaMigrationAsync(DatabaseExtensions.CurrentDbVersion);
            var tracks = new TrackRepository(factory);
            var stats = new PlayStatsRepository(factory);
            const string id = "yt_batch_like";
            const string second = "yt_batch_second";
            await tracks.UpsertAsync(new TrackInfo { Id = id });
            await tracks.UpsertAsync(new TrackInfo { Id = second });
            await tracks.SetLikedAsync(id, "userA", true, AtUtc(100));
            await tracks.SetLikedAsync(id, "userA", false, AtUtc(200));
            await ExecuteAsync(conn, """
                UPDATE TrackStats SET AutoEarlySkipCount = 2, ConsecutiveEarlySkips = 2
                WHERE OwnerId = 'userA' AND TrackId = 'yt_batch_like';
                """);

            await tracks.SetLikedBatchAsync([id], "userA");
            var reliked = await stats.GetTrackStatsAsync("userA", id);
            TestAssert.NotNull(reliked);
            TestAssert.False(reliked.LastUnlikedUtcMs.HasValue);
            TestAssert.Equal(2, reliked.AutoEarlySkipCount);
            TestAssert.Equal(0, reliked.ConsecutiveEarlySkips);
            const string likedAtSql = """
                SELECT LastLikedUtcMs FROM TrackStats WHERE OwnerId = 'userA' AND TrackId = 'yt_batch_like';
                """;
            long lastLiked = await ScalarInt64Async(conn, likedAtSql);
            TestAssert.True(lastLiked > 200);

            await ExecuteAsync(conn, """
                UPDATE TrackStats SET ConsecutiveEarlySkips = 1
                WHERE OwnerId = 'userA' AND TrackId = 'yt_batch_like';
                """);
            await tracks.SetLikedBatchAsync([second, id], "userA");
            var existing = await stats.GetTrackStatsAsync("userA", id);
            TestAssert.NotNull(existing);
            TestAssert.Equal(1, existing.ConsecutiveEarlySkips);
            TestAssert.Equal(lastLiked, await ScalarInt64Async(conn, likedAtSql));
            var ordered = await tracks.GetLikedTrackIdsAsync("userA");
            TestAssert.Equal(2, ordered.Count);
            TestAssert.Equal(second, ordered[0]);
            TestAssert.Equal(id, ordered[1]);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(scratch);
        }
    }

    [TestMethod(TestCategory.Unit, "PlayStatsRepository: busy writer retries without duplicate session",
        Group = TestGroups.Storage, Order = 49)]
    public static async Task TestSessionWriteRetriesOnBusyAsync()
    {
        string scratch = CreateScratchDirectory();
        try
        {
            var factory = new LowMemorySqliteConnectionFactory(Path.Combine(scratch, "busy.db"));
            await using var locker = await factory.OpenConnectionAsync();
            await locker.ApplySchemaMigrationAsync(DatabaseExtensions.CurrentDbVersion);
            await ExecuteAsync(locker, "PRAGMA journal_mode = WAL;");
            using var hold = locker.BeginTransaction(deferred: false);

            var stats = new PlayStatsRepository(factory);
            var track = new TrackInfo { Id = "yt_busy" };
            var session = new PlaySessionRecord
            {
                OwnerId = "userA",
                TrackId = track.Id,
                StartedAtUnixMs = 10_000,
                EndedAtUnixMs = 25_000,
                PlayedMs = 15_000,
                DurationMs = 90_000,
                Outcome = PlayOutcome.Interrupted,
                EndReason = PlayEndReason.AppExit
            };

            // Microsoft.Data.Sqlite completes the first busy attempt synchronously. The retry delay yields.
            Task pending = stats.RecordSessionAsync(track, session);
            if (pending.IsCompleted)
                await pending;
            TestAssert.False(pending.IsCompleted, "A session blocked by a writer must wait and retry");
            hold.Rollback();
            await pending.WaitAsync(TimeSpan.FromSeconds(10));

            var sessions = await stats.GetRecentSessionsAsync("userA");
            TestAssert.Equal(1, sessions.Count);
            TestAssert.Equal(track.Id, sessions[0].TrackId);
            TestAssert.Equal(PlayEndReason.AppExit, sessions[0].EndReason);
            var recorded = await stats.GetTrackStatsAsync("userA", track.Id);
            TestAssert.NotNull(recorded);
            TestAssert.Equal(15_000L, recorded.TotalPlayedMs, "The retry must not double-count the projection");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(scratch);
        }
    }

    [TestMethod(TestCategory.Unit, "Radio: bounded top-20 SQL projection matches full history ranking", Group = TestGroups.Storage)]
    public static async Task TestRadioTopSeedsAsync()
    {
        string scratch = CreateScratchDirectory();
        try
        {
            var factory = new LowMemorySqliteConnectionFactory(Path.Combine(scratch, "radio-seeds.db"));
            await using var db = await factory.OpenConnectionAsync();
            await db.ApplySchemaMigrationAsync(DatabaseExtensions.CurrentDbVersion);
            // Synthetic IDs and metadata only. Include excluded, malformed, whitespace-only and
            // interrupted rows; day/week/month windows and ordinal tie-breaks are significant.
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            const long day = 86_400_000;
            await ExecuteAsync(db, $"""
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i < 10000)
                INSERT INTO Tracks (Id, Title, Author, Url, DurationTicks, ThumbnailUrl, IsOfficialArtist,
                    IsMusic, IsDisliked, IsDownloaded, PreferredBitrate, CreatedAt, UpdatedAt)
                SELECT CASE i%41 WHEN 0 THEN printf('local_%011d', i)
                        WHEN 1 THEN printf('yt_bad/%06d', i)
                        WHEN 2 THEN printf('yt_pl_%08d', i)
                        WHEN 3 THEN printf('yt_%010d', i)
                        WHEN 4 THEN printf('yt_%011d', i) || char(8195)
                        WHEN 5 THEN printf('yt_%010d_', i)
                        WHEN 6 THEN printf('yt_%010d-', i)
                        WHEN 7 THEN printf('yt_%010d', i) || char(1046)
                        WHEN 8 THEN printf('YT_%011d', i)
                        ELSE printf('yt_%011d', i) END,
                    CASE i%37 WHEN 0 THEN char(9,160,8195) ELSE printf('Track %d', i) END,
                    'Synthetic', '', 0, '', 0, 1, 0, 0, 0, '', ''
                FROM n;

                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i < 4)
                INSERT INTO PlaySessions (OwnerId, TrackId, StartedAtUnixMs, EndedAtUnixMs, LocalOffsetMinutes,
                    PlayedMs, DurationMs, MaxPositionMs, StartReason, EndReason, Outcome, Source, PlaybackMedium)
                SELECT CASE WHEN length(t.Id)%7=0 AND n.i=4 THEN 'other'
                            WHEN n.i=1 THEN '' ELSE 'guest' END, t.Id,
                    {now} - ((t.rowid*7+n.i) % 31)*{day} - 10,
                    {now} - ((t.rowid*7+n.i) % 31)*{day},
                    0, n.i*1000, 200000, n.i*1000, 0, 0,
                    CASE WHEN (t.rowid+n.i)%5=0 THEN {(int)PlayOutcome.Interrupted} ELSE {(int)PlayOutcome.Completed} END,
                    0, 0 FROM Tracks t CROSS JOIN n;

                INSERT INTO TrackStats (OwnerId, TrackId, IsExcludedFromStats)
                SELECT 'guest', Id, 1 FROM Tracks WHERE rowid%17=0;
                """);

            var repository = new PlayStatsRepository(factory);
            var auth = new CookieAuthService();
            using var analytics = new ListeningAnalyticsService(repository, auth);
            foreach (int days in new[] { 1, 7, 30 })
            {
                long from = now - days * day;
                var baseline = await repository.GetPeriodTrackAggregatesAsync("guest", from, now);
                ListeningAnalyticsService.RankRadioCandidates(baseline);
                var expected = baseline.Take(20).ToArray();
                var completeProjection = await repository.GetTopRadioSeedsAsync("guest", from, now, baseline.Count + 1);
                TestAssert.True(baseline.SequenceEqual(completeProjection), $"All candidate IDs and tie-breaks match ({days}d)");
                var actual = await analytics.GetRadioCandidatesAsync(from, now, CancellationToken.None);
                TestAssert.Equal(20, actual.Count, $"Only the requested top-20 should be materialized ({days}d)");
                TestAssert.True(expected.SequenceEqual(actual), $"Ranking or eligibility changed ({days}d)");

                // Warm both paths first; report the old unbounded projection versus the bounded
                // path without making unstable timing/allocation thresholds part of unit correctness.
                var beforeWatch = System.Diagnostics.Stopwatch.StartNew();
                long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
                for (int i = 0; i < 3; i++)
                {
                    var all = await repository.GetPeriodTrackAggregatesAsync("guest", from, now);
                    ListeningAnalyticsService.RankRadioCandidates(all);
                    TestAssert.True(expected.SequenceEqual(all.Take(20)));
                }
                long beforeBytes = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
                beforeWatch.Stop();

                var afterWatch = System.Diagnostics.Stopwatch.StartNew();
                long allocatedAfter = GC.GetTotalAllocatedBytes(precise: true);
                for (int i = 0; i < 3; i++)
                    TestAssert.True(expected.SequenceEqual(await analytics.GetRadioCandidatesAsync(from, now, CancellationToken.None)));
                long afterBytes = GC.GetTotalAllocatedBytes(precise: true) - allocatedAfter;
                afterWatch.Stop();
                Console.WriteLine($"Radio seed projection {days}d: {baseline.Count} eligible, 3 warm runs; " +
                    $"full {beforeWatch.Elapsed.TotalMilliseconds:F1} ms, {beforeBytes / 1024.0:F1} KiB; " +
                    $"top-20 {afterWatch.Elapsed.TotalMilliseconds:F1} ms, {afterBytes / 1024.0:F1} KiB");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(scratch);
        }
    }

    private static DateTime AtUtc(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;

    private static string CreateScratchDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "LMP-playstats-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarInt64Async(SqliteConnection connection, string sql)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        var result = await cmd.ExecuteScalarAsync();
        return Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }
}