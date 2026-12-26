using System.Runtime.CompilerServices;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

public static class CompactSearchMetadataTests
{
    private static TrackInfo Track(int index, string title = "Ordinary") => new()
    {
        Id = $"local_search_fixture_{index}",
        Title = title,
        Author = "Fixture artist"
    };

    [TestMethod(TestCategory.Unit, "Compact search: metadata changes replace exact matches without allocating warmed storage", Group = TestGroups.Storage)]
    public static Task TestSearchTextRefreshAsync()
    {
        var tracks = new TrackInfo[10_000];
        for (int i = 0; i < tracks.Length; i++) tracks[i] = Track(i);
        var first = tracks[1];
        var offscreen = tracks[^1];
        first.Title = "Needle";
        var index = new CompactTrackIndex(tracks.Length);
        index.Load(tracks);
        int[] matches = [];
        int count = index.Filter("needle", ref matches);
        TestAssert.Equal(1, count);
        TestAssert.Equal(1, matches[0]);

        // A provider copy with the same ID is not the indexed instance.
        TestAssert.False(index.InvalidateSearchText(Track(1, "Unrelated copy")));
        first.Title = "Ordinary";
        offscreen.Author = "Needle author";
        TestAssert.True(index.InvalidateSearchText(first));
        TestAssert.True(index.InvalidateSearchText(offscreen));
        TestAssert.True(index.RefreshSearchMatches("needle", ref matches, ref count));
        TestAssert.Equal(1, count);
        TestAssert.Equal(tracks.Length - 1, matches[0]);

        // A metadata change which does not affect membership must not publish a reset.
        offscreen.Author = "NEEDLE artist";
        TestAssert.True(index.InvalidateSearchText(offscreen));
        TestAssert.False(index.RefreshSearchMatches("needle", ref matches, ref count));
        TestAssert.ZeroAlloc(() =>
        {
            index.InvalidateSearchText(offscreen);
            index.RefreshSearchMatches("needle", ref matches, ref count);
        }, warmup: 4, iterations: 16);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Virtual track list: offscreen title/author refreshes unchanged filter and retains visible selection", Group = TestGroups.Storage)]
    public static Task TestVirtualFilterMetadataAsync()
    {
        var controller = (PlaybackController)RuntimeHelpers.GetUninitializedObject(typeof(PlaybackController));
        var factory = new TrackViewModelFactory(null!, null!, controller, null!, null!, new TrackRegistry());
        using var list = new VirtualTrackList(factory) { DispatchCollectionChangedSynchronously = true };
        var first = Track(0, "Needle first");
        var second = Track(1, "Needle second");
        var offscreen = Track(2);
        list.SetTracks([first, second, offscreen]);
        list.ApplyFilter("needle");
        list.SetIndexSelected(0, true);
        list.SetIndexSelected(1, true);
        int resets = 0;
        list.CollectionChanged += (_, _) => resets++;

        // No row VM is materialized; the TrackInfo signal still invalidates the search text.
        first.Title = "Ordinary";
        offscreen.Author = "Needle author";
        list.ApplyFilter("needle");
        TestAssert.Equal(2, list.FilteredCount);
        TestAssert.Equal(1, list.SelectedCount);
        TestAssert.True(list.IsIndexSelected(0));
        TestAssert.True(ReferenceEquals(second, list.GetTrackAt(0)));
        TestAssert.True(ReferenceEquals(offscreen, list.GetTrackAt(1)));
        TestAssert.Equal(1, resets);

        offscreen.Author = "NEEDLE author changed";
        list.ApplyFilter("needle");
        TestAssert.Equal(1, resets);
        TestAssert.Equal(1, list.SelectedCount);

        // A pagination append can consume the dirty search buffer before its queued UI refresh.
        second.Title = "No longer matches";
        second.Author = "Ordinary";
        list.AppendTracks([Track(3, "Needle new")]);
        TestAssert.Equal(2, list.FilteredCount);
        TestAssert.Equal(0, list.SelectedCount);
        TestAssert.Equal(2, resets);

        list.ApplyFilter(string.Empty);
        offscreen.Title = "Fresh metadata";
        list.ApplyFilter("fresh metadata");
        TestAssert.Equal(1, list.FilteredCount);
        TestAssert.True(ReferenceEquals(offscreen, list.GetTrackAt(0)));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Virtual track list: FilterApplied fires only on actual trimmed query changes", Group = TestGroups.Storage)]
    public static Task TestFilterAppliedEventOnlyOnQueryChangeAsync()
    {
        var controller = (PlaybackController)RuntimeHelpers.GetUninitializedObject(typeof(PlaybackController));
        var factory = new TrackViewModelFactory(null!, null!, controller, null!, null!, new TrackRegistry());
        using var list = new VirtualTrackList(factory) { DispatchCollectionChangedSynchronously = true };
        int filterAppliedCount = 0;
        list.FilterApplied += () => filterAppliedCount++;

        list.SetTracks([Track(0, "Alpha"), Track(1, "Beta"), Track(2, "Gamma")]);
        TestAssert.Equal(0, filterAppliedCount);

        list.AppendTracks([Track(3, "Delta")]);
        TestAssert.True(list.RemoveTrack("local_search_fixture_3"));
        TestAssert.Equal(0, filterAppliedCount);

        list.ApplyFilter(string.Empty);
        TestAssert.Equal(0, filterAppliedCount);

        list.ApplyFilter("alpha");
        TestAssert.Equal(1, filterAppliedCount);

        // Unchanged query or trailing whitespace must not trigger a scroll reset.
        list.ApplyFilter("alpha");
        list.ApplyFilter("alpha ");
        TestAssert.Equal(1, filterAppliedCount);

        // Unrelated collection mutations while filtered must not trigger FilterApplied.
        list.AppendTracks([Track(4, "Alpha two")]);
        TestAssert.True(list.RemoveTrack("local_search_fixture_4"));
        TestAssert.Equal(1, filterAppliedCount);

        list.ApplyFilter("beta");
        TestAssert.Equal(2, filterAppliedCount);

        list.ApplyFilter(string.Empty);
        TestAssert.Equal(3, filterAppliedCount);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Virtual search: owner-projected metadata updates offscreen without replacing raw queue identity", Group = TestGroups.Storage)]
    public static Task TestOwnerSearchProjectionAsync()
    {
        string owner = "fixture-A";
        var registry = new TrackRegistry(() => owner, null!);
        var controller = (PlaybackController)RuntimeHelpers.GetUninitializedObject(typeof(PlaybackController));
        var factory = new TrackViewModelFactory(null!, null!, controller, null!, null!, registry);
        using var list = new VirtualTrackList(factory) { DispatchCollectionChangedSynchronously = true };
        var rawA = registry.RegisterOrUpdate(Track(0, "Alpha"));
        list.SetTracks([rawA]);
        list.ApplyFilter("beta");
        TestAssert.Equal(0, list.FilteredCount);

        owner = "fixture-B";
        registry.CaptureOwnerScope();
        TestAssert.True(list.RefreshOwnerProjection());
        TestAssert.Equal(0, list.FilteredCount);
        var currentB = registry.RegisterOrUpdate(Track(0, "Beta"));
        list.ApplyFilter("beta");
        TestAssert.Equal(1, list.FilteredCount);
        TestAssert.True(ReferenceEquals(rawA, list.GetTrackAt(0)), "Raw queue identity must not be replaced by owner projection");
        rawA.Title = "Old owner changed";
        list.ApplyFilter("beta");
        TestAssert.Equal(1, list.FilteredCount);
        currentB.Title = "New owner changed";
        list.ApplyFilter("beta");
        TestAssert.Equal(0, list.FilteredCount);
        list.ApplyFilter("new owner");
        TestAssert.Equal(1, list.FilteredCount);
        TestAssert.True(ReferenceEquals(rawA, list.GetTrackAt(0)));

        owner = "fixture-C";
        registry.CaptureOwnerScope();
        TestAssert.True(list.RefreshOwnerProjection());
        TestAssert.Equal(0, list.FilteredCount);
        // A stale previous-owner edit cannot reinstall B's metadata overlay.
        currentB.Title = "New owner stale";
        list.ApplyFilter("new owner");
        TestAssert.Equal(0, list.FilteredCount);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Compact search: duplicate IDs keep both rows and surviving mapping after removal", Group = TestGroups.Storage)]
    public static Task TestDuplicateSearchRowsAsync()
    {
        var first = Track(0, "Old");
        var duplicate = Track(0, "Other");
        var index = new CompactTrackIndex();
        index.Load([first, duplicate]);
        TestAssert.Equal(2, index.Count);
        int[] matches = [];
        int count = index.Filter("needle", ref matches);
        first.Title = "Needle";
        TestAssert.True(index.InvalidateSearchText(first));
        TestAssert.True(index.RefreshSearchMatches("needle", ref matches, ref count));
        TestAssert.Equal(1, count);
        TestAssert.Equal(0, matches[0]);
        TestAssert.True(index.Remove(first.Id));
        TestAssert.Equal(1, index.Count);
        TestAssert.True(ReferenceEquals(first, index.GetTrack(0)));
        TestAssert.Equal(0, index.FindIndexById(first.Id));
        return Task.CompletedTask;
    }
}