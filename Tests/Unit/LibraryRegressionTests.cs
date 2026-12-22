using LMP.Core.Data;
using LMP.Core.Data.Repositories;
using LMP.Tests.Framework;
using Microsoft.Data.Sqlite;

namespace LMP.Tests.Unit;

public static class LibraryRegressionTests
{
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
