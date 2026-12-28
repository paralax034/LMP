using System.Runtime.CompilerServices;
using LMP.Core.Audio.Cache;
using LMP.Core.Data;
using LMP.Core.Data.Repositories;
using LMP.Core.Youtube.Playlists;
using LMP.Core.Youtube.Search;
using LMP.Tests.Framework;
using LMP.UI.Dialogs;
using Microsoft.Data.Sqlite;

namespace LMP.Tests.Unit;

/// <summary>Offline regression coverage for batch dialog changes and local metadata reads.</summary>
public static class LocalSurfacePerformanceTests
{
    [TestMethod(TestCategory.Unit, "Sync selection: one summary for a bulk choice, manual exceptions survive", Group = TestGroups.Playlists)]
    public static Task TestBulkTemplatePublishesOneSummaryAsync()
    {
        var input = Enumerable.Range(0, 40)
            .Select(i => new PlaylistSearchResult(new PlaylistId($"fixture_{i}"), $"List {i}", null, []))
            .ToArray();
        var conflicts = input.Where((_, i) => i % 2 == 0).Select(x => x.Title).ToHashSet(StringComparer.Ordinal);
        using var vm = new SyncSelectionViewModel(input, conflicts);

        string initialSummary = vm.SelectedSummary;
        int summaries = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.SelectedSummary)) summaries++;
        };
        vm.SelectedNewTemplate = vm.NewTemplates[1];
        TestAssert.Equal(vm.SelectedSummary == initialSummary ? 0 : 1, summaries,
            "A bulk change must publish only the final summary, and only if its text changed");
        TestAssert.True(vm.Items.Take(20).All(x => x.SelectedAction == MergeAction.Merge));
        TestAssert.True(vm.Items.Skip(20).All(x => x.SelectedAction == MergeAction.Skip));
        TestAssert.True(ReferenceEquals(vm.NewTemplates[1], vm.Items[20].SelectedOption));

        vm.Items[20].SelectDuplicate();
        List<SyncDecision>? result = null;
        vm.OnResult = decisions => result = decisions;
        vm.ConfirmCommand.Execute(null);
        var chosen = TestAssert.NotNull(result);
        TestAssert.Equal(21, chosen.Count);
        TestAssert.True(chosen[1].Playlist == input[1] && chosen[1].Action == MergeAction.Import);
        for (int i = 20; i < vm.Items.Count; i++)
            vm.Items[i].SelectDuplicate();
        TestAssert.True(ReferenceEquals(vm.NewTemplates[0], vm.SelectedNewTemplate));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Add to playlist: checked order and only newly checked memberships", Group = TestGroups.Playlists)]
    public static Task TestAddDialogPreservesMembershipAndOrderAsync()
    {
        var track = new TrackInfo { Id = "local_fixture", Title = "Fixture" };
        track.AddPlaylistMembership("existing");
        using var vm = new AddToPlaylistDialogViewModel(track,
        [
            new() { Id = "last", Name = "Zebra" },
            new() { Id = "existing", Name = "Prior" },
            new() { Id = "first", Name = "Alpha" },
            new() { Id = LibraryService.LikedPlaylistId, Name = "System" }
        ]);
        TestAssert.True(vm.FilteredPlaylists.Select(x => x.PlaylistId)
            .SequenceEqual(["existing", "first", "last"]));
        var selected = vm.FilteredPlaylists[1];
        selected.IsChecked = true;
        vm.FilterQuery = "  ZE  ";
        ApplyAddDialogFilter(vm);
        TestAssert.True(vm.FilteredPlaylists.Select(x => x.PlaylistId).SequenceEqual(["last"]));
        vm.FilterQuery = "";
        ApplyAddDialogFilter(vm);
        TestAssert.True(ReferenceEquals(selected, vm.FilteredPlaylists[0]));
        TestAssert.True(vm.FilteredPlaylists.Select(x => x.PlaylistId)
            .SequenceEqual(["first", "existing", "last"]));
        List<string>? result = null;
        vm.OnResult = chosen => result = chosen;
        vm.ConfirmCommand.Execute(null);
        TestAssert.True(TestAssert.NotNull(result).SequenceEqual(["first"]));
        return Task.CompletedTask;
    }

    // The bound dispatcher timer is exercised in the headless UI probe. Run its work directly
    // here so this regression is deterministic without a UI dispatcher or clock sleeps.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ApplyFilter")]
    private static extern void ApplyAddDialogFilter(AddToPlaylistDialogViewModel vm);

    [TestMethod(TestCategory.Unit, "Playlist cover picker: lazy once, default mosaic, no artwork", Group = TestGroups.Playlists)]
    public static Task TestCoverPickerLifecycleAsync()
    {
        // These metadata-only transitions must never need transport or scan a real image cache.
        // Neither service is called: selecting a cover item (which would render a preview) is not part of this test.
        var network = (NetworkManager)RuntimeHelpers.GetUninitializedObject(typeof(NetworkManager));
        var colors = (DominantColorService)RuntimeHelpers.GetUninitializedObject(typeof(DominantColorService));
        var missingRoot = Path.Combine(Path.GetTempPath(), $"lmp-cover-{Guid.NewGuid():N}");
        var coverPath = Path.Combine(missingRoot, "cover.png");
        TrackInfo[] rows =
        [
            new() { Id = "local_art_a", Title = "Alpha", ThumbnailUrl = coverPath },
            new() { Id = "local_art_b", Title = "Same artwork", ThumbnailUrl = coverPath },
            new() { Id = "local_art_c", Title = "No artwork" }
        ];

        PlaylistEditorViewModel Editor(string? cover, IReadOnlyList<TrackInfo> tracks) =>
            new(name: "Fixture", thumbnailUrl: cover, playlistTracks: tracks,
                isForEdit: true, networkManager: network, dominantColorService: colors);

        using var existing = Editor(coverPath, rows);
        TestAssert.True(existing.HasTracksCoverOption && existing.IsCoverModeUrl);
        TestAssert.Null(existing.CoverPicker);
        existing.SetCoverModeFromTracks();
        var picker = TestAssert.NotNull(existing.CoverPicker);
        TestAssert.True(picker.TrackCovers.Select(x => x.TrackId).SequenceEqual([rows[0].Id]));
        existing.SetCoverModeUrl();
        existing.SetCoverModeFromTracks();
        TestAssert.True(ReferenceEquals(picker, existing.CoverPicker));

        using var defaultMosaic = Editor(null, rows);
        TestAssert.True(defaultMosaic.IsCoverModeFromTracks && defaultMosaic.CoverPicker != null);
        using var noArt = Editor(null, [rows[2]]);
        TestAssert.True(!noArt.HasTracksCoverOption && noArt.IsCoverModeUrl);
        TestAssert.Null(noArt.CoverPicker);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Storage usage: top-level metadata includes extensionless files and ignores nested files", Group = TestGroups.Storage)]
    public static Task TestDownloadDirectoryStatsAsync()
    {
        var root = Directory.CreateTempSubdirectory("LMP-surface-stats-");
        try
        {
            using (var file = File.Create(Path.Combine(root.FullName, "plain")))
                file.SetLength(1024 * 1024 - 1);
            File.WriteAllBytes(Path.Combine(root.FullName, "small.data"), [0]);
            File.WriteAllBytes(Path.Combine(root.CreateSubdirectory("sub").FullName, "ignore"), [0]);
            TestAssert.Equal((2, 1), AudioCacheManager.GetDownloadsStats(root.FullName));
            TestAssert.Equal((0, 0), AudioCacheManager.GetDownloadsStats(Path.Combine(root.FullName, "absent")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Local search: bounded likes batches preserve page order and owner aliases", Group = TestGroups.Storage)]
    public static async Task TestPagedSearchLikesAsync()
    {
        var root = Directory.CreateTempSubdirectory("LMP-surface-search-");
        var factory = new LowMemorySqliteConnectionFactory(Path.Combine(root.FullName, "fixture.sqlite"));
        var repo = new TrackRepository(factory);
        try
        {
            await using var control = await factory.OpenConnectionAsync().ConfigureAwait(false);
            await control.ApplySchemaMigrationAsync(DatabaseExtensions.CurrentDbVersion).ConfigureAwait(false);
            var tracks = Enumerable.Range(0, 525).Select(i => new TrackInfo
            {
                Id = i == 511 ? "local_composer_\"quoted\"" : $"local_{i:D3}",
                Title = $"Fixture {i:D3}"
            }).ToArray();
            await repo.UpsertBatchAsync(tracks).ConfigureAwait(false);
            await using var command = control.CreateCommand();
            command.CommandText = """
                INSERT INTO LikedTracks (OwnerId,TrackId,LikedAt)
                SELECT CASE (CAST(substr(Title,9) AS INTEGER) % 3)
                    WHEN 0 THEN 'guest' WHEN 1 THEN '' ELSE 'owner-x' END,
                    Id,'2026-01-01' FROM Tracks;
                """;
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);

            foreach (string owner in new[] { "owner-x", "guest", "" })
            {
                var page = await repo.GetLocalTracksAsync(owner, [], static _ => true, "Fixture", 510, 3).ConfigureAwait(false);
                TestAssert.Equal(510, page.Count);
                for (int i = 0; i < page.Count; i++)
                {
                    int original = i + 3;
                    TestAssert.Equal(tracks[original].Id, page[i].Id);
                    TestAssert.Equal(owner == "owner-x" ? original % 3 == 2 : original % 3 != 2, page[i].IsLiked);
                }
            }
        }
        finally
        {
            using var pooled = factory.CreateConnection();
            SqliteConnection.ClearPool(pooled);
            root.Delete(recursive: true);
        }
    }
}
