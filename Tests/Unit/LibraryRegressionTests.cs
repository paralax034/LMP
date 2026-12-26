using LMP.Core.Audio.Cache;
using LMP.Core.Audio.Interfaces;
using LMP.Core.Audio.Sources;
using LMP.Core.Data;
using LMP.Core.Data.Repositories;
using LMP.Core.Youtube.Music;
using LMP.Tests.Framework;
using Microsoft.Data.Sqlite;

namespace LMP.Tests.Unit;

public static class LibraryRegressionTests
{
    [TestMethod(TestCategory.Unit, "Radio styles: actual occurrence, playback qualification and stale generations", Group = TestGroups.Storage)]
    public static Task RadioStyleAttributionAsync()
    {
        TestAssert.True(YtmRadioFilterCatalog.TryGetKnown("pY", out var hits));
        TestAssert.True(YtmRadioFilterCatalog.TryGetKnown("mX", out var chill));
        var owner = new RadioOwnerContext("123", true);
        var scope = new TrackRegistry.OwnerScope("123");
        var seed = new TrackInfo { Id = "seed" };
        var current = new TrackInfo { Id = "old" };
        var row = new TrackInfo { Id = "auto" };
        var manual = new TrackInfo { Id = "manual" };
        TrackInfo[] queue = [seed, current, row, manual];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { current, row };
        var original = new RadioSession(RadioAnchor.ForTrack(seed)) { Owner = owner };
        var station = original with { ActiveFilters = [hits] };
        var a = new RadioStyleAttribution();
        a.Commit(original, scope, "123", true, true, null);
        TestAssert.True(a.Capture(original, queue, automatic, row) == null);
        a.Commit(station, scope, "123", true, true, current.Id);
        TestAssert.True(a.Capture(station, queue, automatic, seed) == null);
        TestAssert.True(a.Capture(station, queue, automatic, current) == null);
        TestAssert.True(a.Capture(station, queue, automatic, manual) == null);
        TestAssert.True(a.Capture(station, [.. queue, new TrackInfo { Id = row.Id }], automatic, row) == null);
        var play = a.Capture(station, queue, automatic, row)!;
        TestAssert.True(play != null);
        var info = new PlaybackEngine.PlaybackSessionCompletedInfo(
            14, "123", new TrackInfo { Id = "auto" }, 100, 100_100, 0, 100_000, 180_000, 170_000, 0,
            PlayStartReason.AutoNext, PlayEndReason.UserNext, PlaySource.Radio, null, PlaybackMedium.DiskCache, false)
            { StylePlay = play };
        static bool Qualified(PlaybackEngine.PlaybackSessionCompletedInfo session, bool matched = true, bool incognito = false) =>
            PlaySessionClassifier.ShouldPersist(session.StartedAtUnixMs, session.PlayedMs, incognito) &&
            PlaybackSessionTracker.QualifiedStylePlay(session, PlaySessionClassifier.Classify(session.PlayedMs,
                session.DurationMs, session.EndReason, PlaySessionFlags.None), matched, incognito) != null;
        TestAssert.True(Qualified(info));
        // Normal auto-next advances the index before event dispatch; it does not remove the finished row.
        var next = new TrackInfo { Id = "next" };
        automatic.Add(next);
        TestAssert.True(a.Capture(station, [.. queue, next], automatic, next) != null);
        TestAssert.True(a.StillAdmitted(play!, station, [.. queue, next], automatic));
        // Same-occurrence continuations may qualify after an initial short play. An unrelated restore may not.
        TestAssert.True(!Qualified(info with { PlayedMs = 4_000, EndReason = PlayEndReason.NaturalEnd }));
        TestAssert.True(Qualified(info with { SessionToken = 15, StartReason = PlayStartReason.Repeat }));
        TestAssert.True(Qualified(info with { SessionToken = 16, StartReason = PlayStartReason.Restored }));
        TestAssert.True(!Qualified(info with { StylePlay = null }));
        TestAssert.True(!Qualified(info with { Track = manual }));
        // A search or library action can select the same ID while the station remains attached.
        TestAssert.True(!Qualified(info with { Source = PlaySource.Search }));
        TestAssert.True(!Qualified(info with { Source = PlaySource.Playlist }));
        TestAssert.True(!Qualified(info with { OwnerId = "456" }));
        TestAssert.True(!Qualified(info, matched: false));
        TestAssert.True(!Qualified(info, incognito: true));
        TestAssert.True(!Qualified(info with { PlayedMs = 1_000 }));
        TestAssert.True(!Qualified(info with { PlayedMs = 4_000, MaxPositionMs = 180_000 }));
        TestAssert.True(!Qualified(info with { PlayedMs = 4_000, EndReason = PlayEndReason.LongPause }));
        TestAssert.True(!Qualified(info with { EndReason = PlayEndReason.Error }));
        automatic.Remove(row);
        TestAssert.True(!a.StillAdmitted(play!, station, queue, automatic));
        automatic.Add(row);
        // A failed/empty candidate page never commits a prospective selection.
        TestAssert.True(!PlaybackEngine.ApplyRadioTail([.. queue], 1, QueueSource.EmptyManual, automatic,
            [], [], append: false, reset: false, strictReplace: true));
        TestAssert.True(a.StillAdmitted(play!, station, queue, automatic));
        var changed = station with { ActiveFilters = [hits, chill] };
        a.Commit(changed, scope, "123", true, true, row.Id);
        TestAssert.True(!a.StillAdmitted(play!, changed, queue, automatic));
        TestAssert.True(a.Capture(changed, queue, automatic, row) == null);
        a.Commit(original, scope, "123", true, true, row.Id);
        a.Commit(station, scope, "123", true, true, row.Id);
        TestAssert.True(!a.StillAdmitted(play!, station, queue, automatic));
        TestAssert.True(a.Capture(station, queue, automatic, row) == null);
        a.Commit(changed, scope, "123", true, false, null);
        TestAssert.True(a.Capture(changed, queue, automatic, row) == null);
        a.Commit(station, scope, "", true, true, null);
        TestAssert.True(a.Capture(station, queue, automatic, row) == null);
        a.Commit(station, new TrackRegistry.OwnerScope("123"), "123", true, true, null);
        TestAssert.True(a.Capture(station, queue, automatic, row) == null);
        a.Clear();
        TestAssert.True(!a.StillAdmitted(play!, station, queue, automatic));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio styles: v9 click isolation, station participation and atomic retries", Group = TestGroups.Storage)]
    public static Task RadioStyleHistoryAsync() => WithDatabaseAsync(async factory =>
    {
        await using var db = await factory.OpenConnectionAsync();
        using var ddl = db.CreateCommand();
        ddl.CommandText = """
            DROP TABLE RadioStyleListening;
            INSERT INTO RadioStyleUsage VALUES ('guest','pY',NULL,99,999999);
            PRAGMA user_version=9;
            """;
        await ddl.ExecuteNonQueryAsync();
        bool backupCreated = false;
        DatabaseExtensions.MigrateExistingDatabase(factory, db.DataSource, fastMode: true, ref backupCreated);
        TestAssert.Equal(DatabaseExtensions.CurrentDbVersion, await db.GetDatabaseVersionAsync());
        var history = new RadioStyleHistory(factory);
        var guest = new RadioOwnerContext("guest", false);
        var scope = new TrackRegistry.OwnerScope("guest");
        var anchor = RadioAnchor.ForTrack(new TrackInfo { Id = "seed" });
        var row = new TrackInfo { Id = "auto" };
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { row };
        var station = new RadioSession(anchor) { Owner = guest };
        var admission = new RadioStyleAttribution();
        var notifications = 0;
        history.Changed += _ => Interlocked.Increment(ref notifications);
        TestAssert.True(YtmRadioFilterCatalog.TryGetKnown("pY", out var hits));
        TestAssert.True(YtmRadioFilterCatalog.TryGetKnown("mX", out var chill));
        RadioStyleSelection? Apply(params YtmFilterToken[] filters)
        {
            var next = station with { ActiveFilters = filters };
            admission.Commit(next, scope, null, false, true, null);
            return admission.Capture(next, [row], automatic, row)?.Selection;
        }
        var a = Apply(hits)!;
        _ = Apply();
        a = Apply(hits)!;
        TestAssert.True((await history.ReadAsync(guest)).Length == 0);
        TestAssert.Equal(0, notifications);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            history.RecordListeningAsync(a, 200, static () => true))));
        TestAssert.Equal(1, notifications);
        var both = Apply(hits, chill)!;
        ddl.CommandText = """
            CREATE TRIGGER FailCombo BEFORE INSERT ON RadioStyleListening WHEN NEW.Codes='mX,pY'
            BEGIN SELECT RAISE(ABORT,'synthetic injected failure'); END;
            """;
        await ddl.ExecuteNonQueryAsync();
        try { await history.RecordListeningAsync(both, 300, static () => true); }
        catch (SqliteException) { }
        TestAssert.Equal(1, (await history.ReadAsync(guest)).Length);
        TestAssert.Equal(1, notifications);
        ddl.CommandText = "DROP TRIGGER FailCombo";
        await ddl.ExecuteNonQueryAsync();
        int guards = 0;
        await history.RecordListeningAsync(both, 301, () => ++guards == 1);
        TestAssert.Equal(1, (await history.ReadAsync(guest)).Length);
        await history.RecordListeningAsync(both, 400, static () => true);
        await history.RecordListeningAsync(Apply(chill, hits)!, 500, static () => true);
        _ = Apply();
        await history.RecordListeningAsync(Apply(hits)!, 600, static () => true);
        TestAssert.Equal(2, notifications);
        var firstStation = await history.ReadAsync(guest);
        TestAssert.True(firstStation.All(r => r.Stations == 1));
        TestAssert.Equal(200L, firstStation.Single(r => r.Codes == "pY").LastUsed);
        TestAssert.Equal(400L, firstStation.Single(r => r.Codes == "mX,pY").LastUsed);
        station = new RadioSession(anchor) { Owner = guest };
        await history.RecordListeningAsync(Apply(chill, hits)!, 700, static () => true);
        TestAssert.Equal(3, notifications);
        var other = new RadioOwnerContext("123", true);
        var accountStation = new RadioSession(anchor) { Owner = other, ActiveFilters = [hits] };
        admission.Commit(accountStation, new TrackRegistry.OwnerScope("123"), "123", true, true, null);
        var account = admission.Capture(accountStation, [row], automatic, row)!;
        await history.RecordListeningAsync(account.Selection, 800, static () => true);
        await db.ApplySchemaMigrationAsync(DatabaseExtensions.CurrentDbVersion);
        var reopened = new RadioStyleHistory(factory);
        var rows = await reopened.ReadAsync(guest);
        TestAssert.Equal(3, rows.Length);
        TestAssert.True(rows.All(r => r.Stations == 2 && r.LastUsed == 700));
        TestAssert.True(rows.Select(r => r.Codes).ToHashSet().SetEquals(["pY", "mX", "mX,pY"]));
        TestAssert.Equal(1L, (await reopened.ReadAsync(other)).Single().Stations);
        ddl.CommandText = "SELECT Uses FROM RadioStyleUsage WHERE OwnerId='guest' AND Codes='pY' AND LastUsed=999999";
        TestAssert.Equal(99L, (long)(await ddl.ExecuteScalarAsync())!);
    });

    [TestMethod(TestCategory.Unit, "Import: local copy, profile isolation, merge and retry", Group = TestGroups.Storage)]
    public static Task ImportIdentityAsync() => WithDatabaseAsync(async factory =>
    {
        var playlists = new PlaylistRepository(factory);
        var tracks = new TrackRepository(factory);
        foreach (string id in new[] { "yt_one", "yt_two" })
            await tracks.UpsertAsync(new TrackInfo { Id = id });

        var original = Incoming("Original", "yt_one");
        original.OwnerId = "A";
        await playlists.SaveImportedAsync(original, [("yt_one", "original-entry")]);
        var copy = PlaylistSyncService.PrepareNewImport(Incoming("Provider", "yt_two"), "A", "Copy");
        await playlists.SaveImportedAsync(copy, [("yt_two", "must-not-be-saved")]);
        var second = PlaylistSyncService.PrepareNewImport(Incoming("Provider", "yt_two"), "B", null);
        await playlists.SaveImportedAsync(second, [("yt_two", "second-entry")]);

        var a = (await playlists.GetByIdAsync(original.Id, "A"))!;
        var b = (await playlists.GetByIdAsync(second.Id, "B"))!;
        var detached = (await playlists.GetByIdAsync(copy.Id, "A"))!;
        TestAssert.Equal("Original", a.Name);
        TestAssert.Equal("remote", a.YoutubeId!);
        TestAssert.True(a.TrackIds.SequenceEqual(["yt_one"]));
        TestAssert.True(a.Id != b.Id && a.Id != detached.Id && b.Id != detached.Id);
        TestAssert.Equal(PlaylistSyncMode.TwoWaySync, b.SyncMode);
        TestAssert.Equal("remote", b.YoutubeId!);
        TestAssert.True(detached.YoutubeId == null && detached.IsEditable);
        TestAssert.Equal(PlaylistSyncMode.LocalOnly, detached.SyncMode);
        TestAssert.True(detached.TrackIds.SequenceEqual(["yt_two"]));
        TestAssert.Equal("original-entry", (await playlists.GetSetVideoIdsAsync(a.Id, ["yt_one"]))["yt_one"]!);
        TestAssert.True((await playlists.GetSetVideoIdsAsync(copy.Id, ["yt_two"]))["yt_two"] == null);
        TestAssert.Equal("second-entry", (await playlists.GetSetVideoIdsAsync(b.Id, ["yt_two"]))["yt_two"]!);
        TestAssert.Equal(2, (await playlists.GetAllAsync("A")).Count);
        TestAssert.Equal(1, (await playlists.GetAllAsync("B")).Count);

        var collision = Incoming("Do not overwrite", "yt_two");
        collision.OwnerId = "B";
        await ExpectConflictAsync(() => playlists.SaveImportedAsync(collision, [("yt_two", "bad")]));
        await ExpectConflictAsync(() => playlists.UpsertAsync(collision));
        await ExpectConflictAsync(() => playlists.SaveImportedAsync(
            PlaylistSyncService.PrepareNewImport(Incoming("Retry", "yt_one"), "B", null), null));
        TestAssert.Equal(1, (await playlists.GetAllAsync("B")).Count);
        a = (await playlists.GetByIdAsync(a.Id, "A"))!;
        TestAssert.True(a.TrackIds.SequenceEqual(["yt_one"]));
        TestAssert.Equal("Original", a.Name);

        a.TrackIds = ["yt_two", "yt_one", "yt_two"];
        await playlists.SaveImportedAsync(a, [("yt_two", "new-entry")]);
        a = (await playlists.GetByIdAsync(a.Id, "A"))!;
        TestAssert.True(a.TrackIds.SequenceEqual(["yt_one", "yt_two"]));
        TestAssert.Equal("new-entry", (await playlists.GetSetVideoIdsAsync(a.Id, ["yt_two"]))["yt_two"]!);
    });

    [TestMethod(TestCategory.Unit, "Import: metadata and membership roll back on FK failure", Group = TestGroups.Storage)]
    public static Task ImportRollbackAsync() => WithDatabaseAsync(async factory =>
    {
        var playlists = new PlaylistRepository(factory);
        await new TrackRepository(factory).UpsertAsync(new TrackInfo { Id = "yt_valid" });
        var item = PlaylistSyncService.PrepareNewImport(Incoming("New", "yt_valid", "yt_missing"), "A", null);
        bool failed = false;
        try { await playlists.SaveImportedAsync(item, [("yt_valid", "entry")]); }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19) { failed = true; }
        TestAssert.True(failed);
        TestAssert.True(await playlists.GetByIdAsync(item.Id, "A") == null);
        TestAssert.Equal(0, (await playlists.GetTrackIdsAsync(item.Id, "A")).Count);

        var existing = Incoming("Preserve me", "yt_valid");
        existing.OwnerId = "A";
        await playlists.SaveImportedAsync(existing, [("yt_valid", "original-entry")]);
        existing.Name = "Must roll back";
        existing.TrackIds.Add("yt_missing");
        failed = false;
        try { await playlists.SaveImportedAsync(existing, [("yt_valid", "must-not-commit")]); }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19) { failed = true; }
        TestAssert.True(failed);
        var original = (await playlists.GetByIdAsync(existing.Id, "A"))!;
        TestAssert.Equal("Preserve me", original.Name);
        TestAssert.True(original.TrackIds.SequenceEqual(["yt_valid"]));
        TestAssert.Equal("original-entry", (await playlists.GetSetVideoIdsAsync(existing.Id, ["yt_valid"]))["yt_valid"]!);
    });

    [TestMethod(TestCategory.Unit, "Playlist Play: saved shuffle controls start without excluding the first track", Group = TestGroups.Storage)]
    public static Task PlaylistStartAsync()
    {
        TrackInfo[] tracks = [new() { Id = "yt_first" }, new() { Id = "yt_last" }];
        TestAssert.True(ReferenceEquals(tracks[0], PlaybackController.SelectPlaylistStart(tracks, null, false, new Pick(1))));
        TestAssert.True(ReferenceEquals(tracks[0], PlaybackController.SelectPlaylistStart(tracks, null, true, new Pick(0))));
        TestAssert.True(ReferenceEquals(tracks[1], PlaybackController.SelectPlaylistStart(tracks, null, true, new Pick(1))));
        TestAssert.True(ReferenceEquals(tracks[1], PlaybackController.SelectPlaylistStart(tracks, tracks[1], false, new Pick(0))));
        return Task.CompletedTask;
    }

    private sealed class Pick(int index) : Random
    {
        public override int Next(int maxValue)
        {
            TestAssert.Equal(2, maxValue);
            return index;
        }
    }

    [TestMethod(TestCategory.Unit, "Local search: streamed metadata never displaces a local result", Group = TestGroups.Storage)]
    public static Task LocalSearchAsync() => WithDatabaseAsync(async factory =>
    {
        var tracks = new TrackRepository(factory);
        Task<List<TrackInfo>> Find(string? query = null, int limit = 1000, int offset = 0) =>
            tracks.GetLocalTracksAsync("guest", [], static _ => true, query, limit, offset);
        await tracks.UpsertAsync(new TrackInfo { Id = "yt_only", Title = "A Summer", Author = "Target" });
        TestAssert.True((await Find(limit: 1)).Count == 0);
        TestAssert.Equal(0, (await Find("Summer")).Count);
        await tracks.UpsertAsync(new TrackInfo { Id = "yt_download", Title = "B Summer", Author = "Target", IsDownloaded = true });
        await tracks.UpsertAsync(new TrackInfo { Id = "local_file", Title = "C Summer", Author = "Other" });
        TestAssert.True((await Find(limit: 1)).Count != 0);
        var blank = await Find();
        TestAssert.True(blank.Select(t => t.Id).ToHashSet().SetEquals(["yt_download", "local_file"]));
        var limited = await Find("Summer", limit: 1);
        TestAssert.Equal("yt_download", limited.Single().Id);
        TestAssert.Equal("local_file", (await Find("Summer", limit: 1, offset: 1)).Single().Id);
        TestAssert.Equal("yt_download", (await Find("Target")).Single().Id);
        TestAssert.Equal(3, (await tracks.SearchAsync("Summer", "guest")).Count);
        TestAssert.Equal(0, (await Find("No such title")).Count);
    });

    [TestMethod(TestCategory.Unit, "Local search: only complete playable cache survives filtering, paging and eviction", Group = TestGroups.Storage)]
    public static Task FullyCachedLocalSearchAsync() => WithDatabaseAsync(async factory =>
    {
        var tracks = new TrackRepository(factory);
        var directory = Directory.CreateTempSubdirectory("LMP-local-search-cache-");
        try
        {
            await using var cache = new AudioCacheManager(directory.FullName, 32);
            byte[] audio = new byte[64 * 1024];
            WebMParserTests.BuildSyntheticWebM(out _, out _).CopyTo(audio, 0);
            Task<List<TrackInfo>> Find(string? query = null, int limit = 100, int offset = 0, bool remember = true) =>
                LibraryService.FindLocalTracksAsync(tracks, cache, "guest", remember, query, limit, offset);
            TrackInfo Track(string id, string title) => new() { Id = id, Title = title, Author = "Field", Duration = TimeSpan.FromSeconds(4) };
            async Task<AudioCacheEntry> Write(string id, bool full)
            {
                string key = AudioSourceFactory.BuildCacheKey(id, AudioFormat.WebM, 128);
                var entry = cache.CreateOrUpdate(key, id, "https://example.invalid/audio", audio.Length, AudioFormat.WebM, AudioCodec.Opus, 128);
                if (full) await cache.WriteRangeAsync(key, 0, audio);
                else
                {
                    await cache.WriteRangeAsync(key, 0, audio.AsMemory(0, 2048));
                    await cache.WriteRangeAsync(key, audio.Length - 2048, audio.AsMemory(audio.Length - 2048));
                }
                return entry;
            }

            var full = Track("yt_cached", "E full");
            await tracks.UpsertAsync(full);
            var usable = await Write(full.Id, full: true);
            TestAssert.True(cache.IsFullyCached(usable.CacheKey));
            var initiallyFound = await Find("Field");
            TestAssert.Equal(1, initiallyFound.Count, $"Full cache: playback=eligible, local search returned {initiallyFound.Count}");
            TestAssert.True(initiallyFound.Single().IsCached && !initiallyFound.Single().IsDownloaded);
            using (var source = new LocalFileSource(cache.GetCachePath(usable), usable.TotalSize, full.Id, cache, usable.CacheKey))
            {
                TestAssert.True(await source.InitializeAsync(), "Cache-only source must open without a network provider");
                TestAssert.True(await source.ReadFrameAsync() is { } frame && !frame.Data.IsEmpty, "A real frame must be readable offline");
            }

            await tracks.UpsertAsync(Track("yt_only", "A online"));
            await tracks.UpsertAsync(Track("yt_partial", "B partial"));
            await Write("yt_partial", full: false);
            await tracks.UpsertAsync(Track("yt_missing", "C missing"));
            var missing = await Write("yt_missing", full: true);
            File.Delete(cache.GetCachePath(missing));
            await tracks.UpsertAsync(Track("yt_truncated", "D truncated"));
            var truncated = await Write("yt_truncated", full: true);
            await using (var file = new FileStream(cache.GetCachePath(truncated), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                file.SetLength(4096);
            var implausible = Track("yt_implausible", "D wrong duration");
            implausible.Duration = TimeSpan.FromMinutes(10);
            await tracks.UpsertAsync(implausible);
            await Write(implausible.Id, full: true);
            var mismatched = Track("yt_mismatch", "D incompatible preference");
            mismatched.PreferredFormat = AudioFormat.Mp4;
            mismatched.PreferredBitrate = 128;
            await tracks.UpsertAsync(mismatched);
            await Write(mismatched.Id, full: true);

            await tracks.UpsertAsync(Track("yt_raw", "F raw legacy ID"));
            await Write("raw", full: true);
            var downloaded = Track("yt_downloaded", "G download");
            string filePath = Path.Combine(directory.FullName, "download.webm");
            await File.WriteAllBytesAsync(filePath, audio);
            downloaded.MarkAsDownloaded(filePath);
            await tracks.UpsertAsync(downloaded);
            var local = Track("local_file", "H file");
            local.LocalPath = filePath;
            await tracks.UpsertAsync(local);
            string[] expected = [full.Id, "yt_raw", downloaded.Id, local.Id];
            var blank = await Find();
            TestAssert.True(blank.Select(t => t.Id).ToHashSet().SetEquals(expected), "Blank search must have exactly the playable/owned tracks");
            TestAssert.True((await Find("FIELD")).Select(t => t.Id).SequenceEqual(expected), "Text search must apply the same filter before ordering");
            TestAssert.Equal(full.Id, (await Find("Field", 1)).Single().Id);
            TestAssert.Equal("yt_raw", (await Find("Field", 1, 1)).Single().Id);
            TestAssert.Equal(blank[1].Id, (await Find(null, 1, 1)).Single().Id);
            TestAssert.True((await Find("incompatible", remember: false)).Any(t => t.Id == mismatched.Id));
            TestAssert.Equal(0, (await Find("partial")).Count);
            TestAssert.Equal(0, (await Find("missing")).Count);
            TestAssert.Equal(0, (await Find("truncated")).Count);
            cache.RemoveTrackCache(full.Id);
            TestAssert.Equal(0, (await Find("E full")).Count, "Eviction must drop the result without a DB write");
        }
        finally { directory.Delete(recursive: true); }
    });

    [TestMethod(TestCategory.Unit, "Import: guest aliases and rebinding cannot duplicate a cloud link", Group = TestGroups.Playlists)]
    public static Task ImportBindingAsync() => WithDatabaseAsync(async factory =>
    {
        var playlists = new PlaylistRepository(factory);
        var legacy = Incoming("Legacy");
        legacy.OwnerId = string.Empty;
        await playlists.SaveImportedAsync(legacy, null);
        var guest = PlaylistSyncService.PrepareNewImport(Incoming("Another"), "guest", null);
        bool guestRejected = await IsConflictAsync(() => playlists.SaveImportedAsync(guest, null));

        var local = new Playlist { OwnerId = "guest", Name = "Independent" };
        await playlists.SaveImportedAsync(local, null);
        local.YoutubeId = legacy.YoutubeId;
        bool rebindRejected = await IsConflictAsync(() => playlists.SaveImportedAsync(local, null));
        TestAssert.True(guestRejected && rebindRejected, $"Guest alias rejected: {guestRejected}; existing rebind rejected: {rebindRejected}");
        TestAssert.True((await playlists.GetByIdAsync(local.Id, "guest"))!.YoutubeId == null);
        TestAssert.Equal(2, (await playlists.GetAllAsync("guest")).Count);

        // Updating an already-bound legacy row must not require migrating existing duplicate bindings.
        var oldDuplicate = Incoming("Old duplicate");
        oldDuplicate.Id = "legacy-second";
        await playlists.UpsertAsync(oldDuplicate);
        legacy.Name = "Updated old row";
        await playlists.SaveImportedAsync(legacy, null);
        TestAssert.Equal(legacy.Name, (await playlists.GetByIdAsync(legacy.Id, "guest"))!.Name);
    });

    [TestMethod(TestCategory.Unit, "Playlist reads: owner-scoped rows, paging, counts and guest aliases", Group = TestGroups.Playlists)]
    public static Task TestPlaylistOwnerScopedReadsAsync() => WithDatabaseAsync(async factory =>
    {
        var repo = new PlaylistRepository(factory);
        var tracks = new TrackRepository(factory);
        string[] aIds = ["yt_s06", "yt_s07", "yt_s08", "yt_s09", "yt_s10", "yt_s11"];
        foreach (string id in aIds.Concat(["yt_s13", "yt_s16", "yt_s17"]))
            await tracks.UpsertAsync(new TrackInfo { Id = id });

        async Task Add(string id, string owner, params string[] members) =>
            await repo.SaveImportedAsync(new Playlist { Id = id, Name = id, OwnerId = owner, TrackIds = [.. members] }, null);
        await Add("a-list", "A", aIds);
        await Add("b-list", "B", "yt_s13");
        await Add("legacy-list", string.Empty, "yt_s16");
        await Add("guest-list", "guest", "yt_s17");

        async Task CheckReads(string id, string owner, params string[] expected)
        {
            TestAssert.True((await repo.GetTrackIdsAsync(id, owner)).SequenceEqual(expected));
            TestAssert.True((await repo.GetTrackIdsAsync(id, owner, 2)).SequenceEqual(expected.Take(2)));
            TestAssert.Equal(expected.Length, await repo.GetTrackCountAsync(id, owner));
        }

        await CheckReads("a-list", "A", aIds);
        TestAssert.True((await repo.GetTrackIdsAsync("a-list", "A", 2, 1)).SequenceEqual(["yt_s07", "yt_s08"]));
        await CheckReads("b-list", "A");
        await CheckReads("a-list", "B");
        await CheckReads("b-list", "B", "yt_s13");
        await CheckReads("legacy-list", "guest", "yt_s16");
        await CheckReads("guest-list", string.Empty, "yt_s17");
        await CheckReads("legacy-list", "A");
        await CheckReads("a-list", "guest");
    });

    private static Playlist Incoming(string name, params string[] tracks) => new()
    {
        Id = "yt_remote", Name = name, YoutubeId = "remote", SyncMode = PlaylistSyncMode.TwoWaySync,
        Ownership = PlaylistOwnership.Mine, TrackIds = [.. tracks]
    };

    private static async Task ExpectConflictAsync(Func<Task> action) =>
        TestAssert.True(await IsConflictAsync(action), "The repository must reject a conflicting import, not report success");

    private static async Task<bool> IsConflictAsync(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidOperationException) { return true; }
        return false;
    }

    private static async Task WithDatabaseAsync(Func<LowMemorySqliteConnectionFactory, Task> test)
    {
        var scratch = Directory.CreateTempSubdirectory("LMP-library-test-");
        var factory = new LowMemorySqliteConnectionFactory(Path.Combine(scratch.FullName, "library.db"));
        try
        {
            await using var connection = await factory.OpenConnectionAsync();
            await connection.ApplySchemaMigrationAsync(DatabaseExtensions.CurrentDbVersion);
            await test(factory);
        }
        finally
        {
            using var pool = factory.CreateConnection();
            SqliteConnection.ClearPool(pool);
            scratch.Delete(recursive: true);
        }
    }
}
