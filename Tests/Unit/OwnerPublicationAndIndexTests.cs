using LMP.Core.Data.Repositories;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

public static class OwnerPublicationAndIndexTests
{
    private static TrackInfo Track(string id, bool liked = false) => new()
    {
        Id = "local_fixture_" + id,
        Title = "Fixture " + id,
        Author = "Synthetic artist",
        IsLiked = liked
    };

    [TestMethod(TestCategory.Unit, "Track registry: a delayed read cannot republish after an A-B-A transition", Group = TestGroups.Storage)]
    public static async Task TestOwnerRoundTripAsync()
    {
        var repository = new DelayedRepository();
        string owner = "fixture-A";
        var registry = new TrackRegistry(() => owner, repository);
        var originalScope = registry.CaptureOwnerScope();
        var stale = Track("shared", liked: true);

        var pending = registry.GetOrLoadAsync(stale.Id);
        TestAssert.Equal("fixture-A", repository.ReadOwners.Single());

        owner = "fixture-B";
        var bScope = registry.CaptureOwnerScope();
        var bTrack = registry.RegisterOrUpdate(Track("shared", liked: true), hasUserContext: true);
        TestAssert.True(ReferenceEquals(bTrack, registry.TryGet(stale.Id)));

        owner = "fixture-A";
        var aScope = registry.CaptureOwnerScope();
        TestAssert.False(ReferenceEquals(aScope, originalScope));
        TestAssert.False(registry.IsOwnerScopeCurrent(bScope));
        TestAssert.Null(registry.TryGet(stale.Id));
        var fresh = registry.RegisterOrUpdate(Track("shared"), hasUserContext: true);
        repository.Single.SetResult(stale);
        TestAssert.Null(await pending);
        TestAssert.True(ReferenceEquals(fresh, registry.TryGet(stale.Id)));
        TestAssert.False(fresh.IsLiked);

        // A late pin update from a detached model cannot replace the current canonical model.
        registry.UpdatePinStatus(bTrack);
        TestAssert.True(ReferenceEquals(fresh, registry.TryGet(stale.Id)));
        TestAssert.False(registry.GetPinnedTracks().Any());
    }

    [TestMethod(TestCategory.Unit, "Track registry: delayed reads revoked by Clear cannot resurrect even under the same owner", Group = TestGroups.Storage)]
    public static async Task TestSameOwnerClearAsync()
    {
        var repository = new DelayedRepository();
        var registry = new TrackRegistry(() => "fixture-A", repository);
        var stale = Track("clear", liked: true);
        var pending = registry.GetOrLoadAsync(stale.Id);
        registry.Clear();

        repository.Single.SetResult(stale);
        TestAssert.Null(await pending);
        registry.UpdatePinStatus(stale);
        TestAssert.Null(registry.TryGet(stale.Id));
        TestAssert.False(registry.GetPinnedTracks().Any());
    }

    [TestMethod(TestCategory.Unit, "Track registry: canceled repository response is not published", Group = TestGroups.Storage)]
    public static async Task TestCanceledReadAsync()
    {
        var repository = new DelayedRepository();
        var registry = new TrackRegistry(() => "fixture-A", repository);
        var stale = Track("canceled", liked: true);
        using var cts = new CancellationTokenSource();
        var pending = registry.GetOrLoadAsync(stale.Id, cts.Token);
        cts.Cancel();
        // The fake deliberately ignores cancellation, as a provider may complete a read already in flight.
        repository.Single.SetResult(stale);
        TestAssert.Null(await pending);
        TestAssert.Null(registry.TryGet(stale.Id));
    }

    [TestMethod(TestCategory.Unit, "Track registry: batch result never mixes owner generations", Group = TestGroups.Storage)]
    public static async Task TestOwnerBatchAsync()
    {
        var repository = new DelayedRepository();
        string owner = "fixture-A";
        var registry = new TrackRegistry(() => owner, repository);
        var cached = registry.RegisterOrUpdate(Track("cached", liked: true), hasUserContext: true);
        var stale = Track("batch", liked: true);
        var pending = registry.PreloadAndReturnAsync([cached.Id, stale.Id]);
        TestAssert.Equal("fixture-A", repository.ReadOwners.Single());

        owner = "fixture-B";
        TestAssert.Null(registry.TryGet(cached.Id));
        registry.CaptureOwnerScope();
        repository.Batch.SetResult([stale]);
        TestAssert.Equal(0, (await pending).Count);
        TestAssert.Null(registry.TryGet(stale.Id));
    }

    [TestMethod(TestCategory.Unit, "Track registry: hydration uses one captured owner and discards a revoked result", Group = TestGroups.Storage)]
    public static async Task TestOwnerHydrationAsync()
    {
        var repository = new DelayedRepository();
        string owner = "fixture-A";
        var registry = new TrackRegistry(() => owner, repository);
        var scope = registry.CaptureOwnerScope();
        var stale = Track("hydration", liked: true);
        var pending = registry.HydrateAsync(scope);
        TestAssert.True(repository.ReadOwners.SequenceEqual(["fixture-A", "fixture-A", "fixture-A"]));
        owner = "fixture-B";
        registry.CaptureOwnerScope();

        repository.Hydration.SetResult([stale]);
        TestAssert.False(await pending);
        TestAssert.Null(registry.TryGet(stale.Id));
    }

    [TestMethod(TestCategory.Unit, "Track registry: repeated reads in the same scope preserve canonical identity and user state", Group = TestGroups.Storage)]
    public static async Task TestCanonicalIdentityAsync()
    {
        var repository = new DelayedRepository();
        var registry = new TrackRegistry(() => "fixture-A", repository);
        var scope = registry.CaptureOwnerScope();
        var track = Track("identity", liked: true);
        var pending = registry.GetOrLoadAsync(track.Id);
        repository.Single.SetResult(track);
        TestAssert.True(ReferenceEquals(track, await pending));
        TestAssert.True(ReferenceEquals(track, await registry.GetOrLoadAsync(track.Id)));
        var fresh = Track("identity");
        fresh.Title = "Updated title";
        TestAssert.True(ReferenceEquals(track, registry.RegisterOrUpdate(fresh)));
        TestAssert.Equal("Updated title", track.Title);
        TestAssert.True(track.IsLiked);
        TestAssert.True(ReferenceEquals(scope, registry.CaptureOwnerScope()));
    }

    [TestMethod(TestCategory.Unit, "Compact track index: shortening and clearing release all obsolete backing references", Group = TestGroups.Storage)]
    public static Task TestIndexReleaseAsync()
    {
        TrackInfo[] items = [Track("a"), Track("b"), Track("c"), Track("d")];
        var index = new CompactTrackIndex();
        index.Load(items);
        index.Load(items, [items[3].Id, "missing", items[1].Id]);
        TestAssert.Equal(2, index.Count);
        TestAssert.True(ReferenceEquals(items[3], index.GetTrack(0)));
        TestAssert.True(ReferenceEquals(items[1], index.GetTrack(1)));
        TestAssert.Equal(-1, index.FindIndexById(items[0].Id));
        // Inspect the previously occupied backing slots: stale strong references must be absent.
        TestAssert.Null(index.GetEntry(2).Track);
        TestAssert.Null(index.GetEntry(3).Track);

        index.Load([]);
        index.Clear();
        for (int i = 0; i < items.Length; i++)
            TestAssert.Null(index.GetEntry(i).Track);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Compact track index: warmed unordered loads do not allocate a redundant lookup", Group = TestGroups.Storage)]
    public static Task TestIndexUnorderedAllocationsAsync()
    {
        TrackInfo[] items = [Track("a"), Track("b"), Track("c")];
        var index = new CompactTrackIndex(items.Length);
        index.Load(items);

        TestAssert.ZeroAlloc(() => index.Load(items), warmup: 8, iterations: 32);
        TestAssert.Equal(items.Length, index.Count);
        for (int i = 0; i < items.Length; i++)
        {
            TestAssert.True(ReferenceEquals(items[i], index.GetTrack(i)));
            TestAssert.Equal(i, index.FindIndexById(items[i].Id));
        }

        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Library pages: changing owner during row read never queries the new owner's memberships", Group = TestGroups.Storage)]
    public static async Task TestLibraryOwnerPageBeforeMembershipAsync()
    {
        string owner = "fixture-A";
        var registry = new TrackRegistry(() => owner, new DelayedRepository());
        var scope = registry.CaptureOwnerScope();
        var rows = new TaskCompletionSource<List<TrackInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale = Track("private", liked: true);
        stale.InPlaylists = ["private-A"];
        var pending = LibraryService.PublishOwnerPageAsync(registry, scope, new(rows.Task),
            (_, _, _) => throw new InvalidOperationException("Stale rows reached membership lookup."), default);
        owner = "fixture-B";
        registry.CaptureOwnerScope();
        rows.SetResult([stale]);
        TestAssert.Equal(0, (await pending).Count);
        TestAssert.Null(registry.TryGet(stale.Id));
        TestAssert.True(stale.InPlaylists.SetEquals(["private-A"]));
    }

    [TestMethod(TestCategory.Unit, "Library pages: late memberships cannot mutate the next owner's canonical track or leak the old list", Group = TestGroups.Storage)]
    public static async Task TestLibraryOwnerPageDuringMembershipAsync()
    {
        string owner = "fixture-A";
        var registry = new TrackRegistry(() => owner, new DelayedRepository());
        var scope = registry.CaptureOwnerScope();
        var stale = Track("shared", liked: true);
        var map = new TaskCompletionSource<Dictionary<string, HashSet<string>>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = LibraryService.PublishOwnerPageAsync(registry, scope, new(new List<TrackInfo> { stale }),
            (_, id, _) => { TestAssert.Equal("fixture-A", id); return map.Task; }, default);
        owner = "fixture-B";
        registry.CaptureOwnerScope();
        var current = registry.RegisterOrUpdate(Track("shared"), hasUserContext: true);
        map.SetResult(new() { [stale.Id] = ["private-A"] });
        TestAssert.Equal(0, (await pending).Count);
        TestAssert.True(ReferenceEquals(current, registry.TryGet(stale.Id)));
        TestAssert.False(current.IsLiked);
        TestAssert.Equal(0, current.InPlaylists.Count);
        TestAssert.Equal(0, stale.InPlaylists.Count);
        TestAssert.False(registry.TryUpdateMemberships(stale, scope, ["late-like-A"], default));
    }

    [TestMethod(TestCategory.Unit, "Library pages: return canonical rows in order and apply only owner-bound memberships", Group = TestGroups.Storage)]
    public static async Task TestLibraryOwnerPageIdentityAsync()
    {
        var registry = new TrackRegistry(() => "fixture-A", new DelayedRepository());
        var scope = registry.CaptureOwnerScope();
        var canonical = registry.RegisterOrUpdate(Track("shared", liked: true), hasUserContext: true);
        canonical.InPlaylists = ["live-A", LibraryService.LikedPlaylistId];
        var fresh = Track("shared");
        var other = Track("other");
        var page = await LibraryService.PublishOwnerPageAsync(registry, scope, new(new List<TrackInfo> { other, fresh }),
            (_, id, _) => { TestAssert.Equal(scope.OwnerId, id); return Task.FromResult(
                new Dictionary<string, HashSet<string>> { [fresh.Id] = ["old-A"], [other.Id] = ["A-list"] }); }, default);
        TestAssert.True(page.Count == 2 && ReferenceEquals(page[0], other) && ReferenceEquals(page[1], canonical));
        TestAssert.True(canonical.IsLiked && canonical.InPlaylists.SetEquals(["live-A", LibraryService.LikedPlaylistId]));
        TestAssert.True(other.InPlaylists.SetEquals(["A-list"]));
    }

    [TestMethod(TestCategory.Unit, "Track registry: a synchronous observer revoking the scope cannot resurrect the old pin", Group = TestGroups.Storage)]
    public static Task TestLibraryOwnerReentrantPublicationAsync()
    {
        string owner = "fixture-A";
        var registry = new TrackRegistry(() => owner, new DelayedRepository());
        var scope = registry.CaptureOwnerScope();
        var canonical = registry.RegisterOrUpdate(Track("shared", liked: true), hasUserContext: true);
        canonical.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(TrackInfo.Title)) return;
            owner = "fixture-B";
            registry.CaptureOwnerScope();
        };
        var update = Track("shared", liked: true);
        update.Title = "Updated title";
        TestAssert.Null(registry.TryPublish(update, scope, default, memberships: ["A-list"]));
        TestAssert.Null(registry.TryGet(update.Id));
        TestAssert.False(registry.GetPinnedTracks().Any());
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Library pages: late same-owner rows preserve optimistic like and unlike without a transient toggle", Group = TestGroups.Storage)]
    public static async Task TestLibraryOwnerPageOptimisticLikesAsync()
    {
        var registry = new TrackRegistry(() => "fixture-A", new DelayedRepository());
        var scope = registry.CaptureOwnerScope();
        foreach (bool newLike in new[] { true, false })
        {
            var row = Track("click-" + newLike, liked: !newLike);
            row.Title = "Fresh descriptive title";
            var map = new TaskCompletionSource<Dictionary<string, HashSet<string>>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = LibraryService.PublishOwnerPageAsync(registry, scope, new(new List<TrackInfo> { row }),
                (_, _, _) => map.Task, default);
            var live = registry.RegisterOrUpdate(Track("click-" + newLike, liked: !newLike), hasUserContext: true);
            live.SetLikedState(newLike);
            live.InPlaylists = ["new-membership"];
            if (newLike) live.AddPlaylistMembership(LibraryService.LikedPlaylistId);
            int likeNotifications = 0;
            live.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(TrackInfo.IsLiked)) likeNotifications++; };
            map.SetResult(new() { [row.Id] = newLike ? ["old-membership"] : ["old-membership", LibraryService.LikedPlaylistId] });
            var result = await pending;
            TestAssert.True(result.Count == 1 && ReferenceEquals(result[0], live));
            TestAssert.Equal(newLike, live.IsLiked);
            TestAssert.Equal(newLike, live.InPlaylists.Contains(LibraryService.LikedPlaylistId));
            TestAssert.True(live.InPlaylists.Contains("new-membership") && !live.InPlaylists.Contains("old-membership"));
            TestAssert.Equal(0, likeNotifications);
            TestAssert.Equal(row.Title, live.Title);
        }
    }

    [TestMethod(TestCategory.Unit, "Library pages: cold metadata-only canonicals still hydrate authentic owner context", Group = TestGroups.Storage)]
    public static async Task TestLibraryOwnerPageColdCanonicalAsync()
    {
        string owner = "fixture-A";
        var registry = new TrackRegistry(() => owner, new DelayedRepository());
        var scope = registry.CaptureOwnerScope();
        var canonical = registry.RegisterOrUpdate(Track("cold"));
        TestAssert.False(canonical.IsLiked);
        var row = Track("cold", liked: true);
        var page = await LibraryService.PublishOwnerPageAsync(registry, scope, new(new List<TrackInfo> { row }),
            (_, id, _) => Task.FromResult(new Dictionary<string, HashSet<string>> { [row.Id] = ["A-list"] }), default);
        TestAssert.True(page.Count == 1 && ReferenceEquals(page[0], canonical));
        TestAssert.True(canonical.IsLiked && canonical.InPlaylists.SetEquals(["A-list", LibraryService.LikedPlaylistId]));

        // Ingesting arbitrary metadata with actual playlist membership does not establish a known unlike.
        var coldBatch = registry.RegisterOrUpdate(Track("cold-batch"));
        TestAssert.True(ReferenceEquals(coldBatch, registry.TryPublishSnapshot(Track("cold-batch"), scope,
            default, ["A-metadata-list"], hasUserContext: false)));
        TestAssert.False(coldBatch.IsLiked);
        var batchRow = Track("cold-batch", liked: true);
        var enriched = registry.TryPublishSnapshot(batchRow, scope, default, ["A-metadata-list"]);
        TestAssert.True(ReferenceEquals(coldBatch, enriched) && coldBatch.IsLiked);
        TestAssert.True(coldBatch.InPlaylists.Contains(LibraryService.LikedPlaylistId));

        owner = "fixture-B";
        var newScope = registry.CaptureOwnerScope();
        var coldB = registry.RegisterOrUpdate(Track("cold"));
        TestAssert.True(ReferenceEquals(coldB, registry.TryPublishSnapshot(Track("cold"), newScope, default, ["B-list"])));
        TestAssert.False(coldB.IsLiked);
        TestAssert.True(coldB.InPlaylists.SetEquals(["B-list"]));
        TestAssert.False(ReferenceEquals(coldB, canonical));
    }

    [TestMethod(TestCategory.Unit, "Library pages: local click marks a previously unknown owner context before any await", Group = TestGroups.Storage)]
    public static async Task TestLibraryOwnerPageColdClickAsync()
    {
        var registry = new TrackRegistry(() => "fixture-A", new DelayedRepository());
        var scope = registry.CaptureOwnerScope();
        foreach (bool decision in new[] { true, false })
        {
            var live = registry.RegisterOrUpdate(Track("cold-click-" + decision));
            var oldRow = Track("cold-click-" + decision, liked: !decision);
            var map = new TaskCompletionSource<Dictionary<string, HashSet<string>>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = LibraryService.PublishOwnerPageAsync(registry, scope, new(new List<TrackInfo> { oldRow }),
                (_, _, _) => map.Task, default);
            TestAssert.True(ReferenceEquals(live, registry.TrySetLikeState(live, scope, decision, default)));
            live.AddPlaylistMembership("live-list");
            int changes = 0;
            live.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(TrackInfo.IsLiked)) changes++; };
            // A second metadata registration also cannot turn an explicit unlike back into a like.
            registry.RegisterOrUpdate(oldRow);
            map.SetResult(new() { [oldRow.Id] = !decision ? ["old-list", LibraryService.LikedPlaylistId] : ["old-list"] });
            var result = await pending;
            TestAssert.True(result.Count == 1 && ReferenceEquals(live, result[0]));
            TestAssert.Equal(decision, live.IsLiked);
            TestAssert.Equal(decision, live.InPlaylists.Contains(LibraryService.LikedPlaylistId));
            TestAssert.True(live.InPlaylists.Contains("live-list") && !live.InPlaylists.Contains("old-list"));
            TestAssert.Equal(0, changes);
        }
    }

    [TestMethod(TestCategory.Unit, "Library pages: synchronous title observers can make a newer local decision before DB context is adopted", Group = TestGroups.Storage)]
    public static async Task TestLibraryOwnerPageReentrantColdClickAsync()
    {
        var registry = new TrackRegistry(() => "fixture-A", new DelayedRepository());
        var scope = registry.CaptureOwnerScope();
        var live = registry.RegisterOrUpdate(Track("cold-reentrant"));
        live.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(TrackInfo.Title)) return;
            TestAssert.True(ReferenceEquals(live, registry.TrySetLikeState(live, scope, true, default)));
            live.AddPlaylistMembership("live-list");
        };
        var row = Track("cold-reentrant");
        row.Title = "Fresh descriptive title";
        var result = await LibraryService.PublishOwnerPageAsync(registry, scope, new(new List<TrackInfo> { row }),
            (_, _, _) => Task.FromResult(new Dictionary<string, HashSet<string>> { [row.Id] = ["old-list"] }), default);
        TestAssert.True(result.Count == 1 && ReferenceEquals(live, result[0]));
        TestAssert.True(live.IsLiked && live.InPlaylists.SetEquals(["live-list", LibraryService.LikedPlaylistId]));
        TestAssert.Equal(row.Title, live.Title);
    }

    [TestMethod(TestCategory.Unit, "Playlist reads: owner transitions invalidate liked rows and ordinary IDs before preload", Group = TestGroups.Storage)]
    public static async Task TestPlaylistReadOwnerTransitionsAsync()
    {
        foreach (bool roundTrip in new[] { false, true })
        {
            string owner = "fixture-A";
            var repository = new DelayedRepository();
            var registry = new TrackRegistry(() => owner, repository);
            var scope = registry.CaptureOwnerScope();
            var stale = Track("cross-owner", liked: true);
            var ids = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pendingIds = PlaylistService.ReadPlaylistIdsAsync(registry, scope, ids.Task, default);
            var pendingLiked = PlaylistService.ReadLikedPlaylistAsync(registry, scope,
                repository.GetLikedAsync(scope.OwnerId), (_, _, _) => throw new InvalidOperationException("Stale owner reached memberships."), default);
            owner = "fixture-B";
            registry.CaptureOwnerScope();
            if (roundTrip)
            {
                owner = "fixture-A";
                registry.CaptureOwnerScope();
            }
            var current = registry.RegisterOrUpdate(Track("cross-owner"), hasUserContext: true);
            ids.SetResult([stale.Id]);
            repository.Hydration.SetResult([stale]);
            TestAssert.Equal(0, (await pendingIds).Count);
            TestAssert.Equal(0, (await pendingLiked).Count);
            TestAssert.True(repository.ReadOwners.SequenceEqual(["fixture-A"]));
            TestAssert.True(ReferenceEquals(current, registry.TryGet(stale.Id)));
            TestAssert.False(current.IsLiked);
            TestAssert.Equal(0, current.InPlaylists.Count);
        }
    }

    [TestMethod(TestCategory.Unit, "Liked playlist: a delayed liked row cannot resurrect or display an explicit unlike", Group = TestGroups.Storage)]
    public static async Task TestLikedPlaylistStaleUnlikeAsync()
    {
        var registry = new TrackRegistry(() => "fixture-A", new DelayedRepository());
        var scope = registry.CaptureOwnerScope();
        var row = Track("like-page", liked: true);
        var live = registry.RegisterOrUpdate(Track("like-page", liked: true), hasUserContext: true);
        live.AddPlaylistMembership(LibraryService.LikedPlaylistId);
        var map = new TaskCompletionSource<Dictionary<string, HashSet<string>>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = PlaylistService.ReadLikedPlaylistAsync(registry, scope, Task.FromResult(new List<TrackInfo> { row }),
            (_, _, _) => map.Task, default);
        TestAssert.True(ReferenceEquals(live, registry.TrySetLikeState(live, scope, false, default)));
        map.SetResult(new() { [row.Id] = [LibraryService.LikedPlaylistId] });
        TestAssert.Equal(0, (await pending).Count);
        TestAssert.False(live.IsLiked);
        TestAssert.False(live.InPlaylists.Contains(LibraryService.LikedPlaylistId));
    }

    [TestMethod(TestCategory.Unit, "Registry: foreign retained models cannot leak owner state, including trusted registration", Group = TestGroups.Storage)]
    public static Task TestDetachedOwnerRegistrationAsync()
    {
        string owner = "fixture-A";
        var registry = new TrackRegistry(() => owner, new DelayedRepository());
        var scope = registry.CaptureOwnerScope();
        var retained = Track("retained", liked: true);
        retained.IsDownloaded = true;
        retained.IsCached = true;
        retained.LocalPath = "fixture-local-path";
        retained.IsDisliked = true;
        retained.EqualizerPresetId = "fixture-eq";
        retained.InPlaylists = ["private-A", LibraryService.LikedPlaylistId];
        registry.RegisterOrUpdate(retained, hasUserContext: true);
        var oldHot = Track("retained-hot", liked: true);
        oldHot.InPlaylists = ["private-A"];
        oldHot.EqualizerPresetId = "fixture-eq-A";
        registry.RegisterOrUpdate(oldHot, hasUserContext: true);
        owner = "fixture-B";
        var b = registry.CaptureOwnerScope();
        var hot = registry.RegisterOrUpdate(Track("retained-hot"));
        hot.EqualizerPresetId = "fixture-eq-B";
        TestAssert.True(ReferenceEquals(hot, registry.RegisterOrUpdate(oldHot, hasUserContext: true)));
        TestAssert.False(hot.IsLiked);
        TestAssert.Equal(0, hot.InPlaylists.Count);
        TestAssert.Equal(TrackInfo.KnownOwnerState.None, hot.GetKnownOwnerState(b));
        TestAssert.Equal("fixture-eq-B", hot.EqualizerPresetId);
        var cold = registry.RegisterOrUpdate(retained, hasUserContext: true);
        TestAssert.False(ReferenceEquals(retained, cold));
        TestAssert.False(cold.IsLiked);
        TestAssert.Equal(0, cold.InPlaylists.Count);
        TestAssert.Equal(TrackInfo.KnownOwnerState.None, cold.GetKnownOwnerState(b));
        TestAssert.True(cold.IsDownloaded && cold.IsCached && cold.IsDisliked);
        TestAssert.Equal(retained.LocalPath, cold.LocalPath);
        TestAssert.Equal(retained.EqualizerPresetId, cold.EqualizerPresetId);
        TestAssert.True(retained.IsLiked && retained.InPlaylists.Contains("private-A"));
        TestAssert.Equal(TrackInfo.KnownOwnerState.All, retained.GetKnownOwnerState(scope));
        // A genuine B snapshot may still establish a known like and memberships.
        var bRow = Track("retained", liked: true);
        bRow.IsDownloaded = true;
        bRow.LocalPath = retained.LocalPath;
        bRow.IsDisliked = true;
        bRow.EqualizerPresetId = retained.EqualizerPresetId;
        TestAssert.True(ReferenceEquals(cold, registry.TryPublishSnapshot(bRow, b, default, ["private-B"])));
        TestAssert.True(cold.IsLiked);
        registry.TrySetLikeState(cold, b, false, default);
        TestAssert.True(ReferenceEquals(cold, registry.RegisterOrUpdate(retained, hasUserContext: true)));
        TestAssert.False(cold.IsLiked);
        TestAssert.True(cold.InPlaylists.SetEquals(["private-B"]));
        // Even trusted page ingestion cannot copy A into B; B membership is independently supplied.
        TestAssert.True(ReferenceEquals(cold, registry.TryPublishSnapshot(retained, b, default)));
        TestAssert.False(cold.IsLiked);
        TestAssert.True(retained.IsLiked && retained.InPlaylists.SetEquals(["private-A", LibraryService.LikedPlaylistId]));
        owner = "fixture-A";
        var nextA = registry.CaptureOwnerScope();
        var freshA = registry.RegisterOrUpdate(retained, hasUserContext: true);
        TestAssert.False(ReferenceEquals(retained, freshA));
        TestAssert.False(freshA.IsLiked);
        TestAssert.Equal(TrackInfo.KnownOwnerState.None, freshA.GetKnownOwnerState(nextA));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Registry: resolve unknown likes from the captured owner, including a missing row", Group = TestGroups.Storage)]
    public static async Task TestResolveLikeStateAsync()
    {
        foreach (bool rowExists in new[] { true, false })
        {
            var repository = new DelayedRepository();
            var registry = new TrackRegistry(() => "fixture-B", repository);
            var scope = registry.CaptureOwnerScope();
            var cold = registry.RegisterOrUpdate(Track("cold-resolve"));
            var incoming = Track("cold-resolve", liked: true);
            var pending = registry.ResolveLikeStateAsync(incoming, scope, default);
            TestAssert.True(repository.ReadOwners.SequenceEqual(["fixture-B"]));
            repository.Single.SetResult(rowExists ? Track("cold-resolve", liked: true) : null);
            TestAssert.True(ReferenceEquals(cold, await pending));
            TestAssert.Equal(rowExists, cold.IsLiked);
            TestAssert.True((cold.GetKnownOwnerState(scope) & TrackInfo.KnownOwnerState.Likes) != 0);
            TestAssert.True(ReferenceEquals(cold, await registry.ResolveLikeStateAsync(incoming, scope, default)));
            TestAssert.Equal(1, repository.ReadOwners.Count);
        }
    }

    [TestMethod(TestCategory.Unit, "Owner likes: accepted outbox decision finishes local persistence after caller cancellation and owner revocation", Group = TestGroups.Storage)]
    public static async Task TestAcceptedLikePersistenceAfterCancellationAsync()
    {
        string owner = "fixture-A";
        var repository = new DelayedRepository();
        var registry = new TrackRegistry(() => owner, repository);
        var scope = registry.CaptureOwnerScope();
        var canonical = registry.RegisterOrUpdate(Track("accepted-like"), hasUserContext: true);
        using var cts = new CancellationTokenSource();
        var upsertStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishUpsert = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new List<(string Owner, string TrackId, bool Liked)>();
        repository.WriteTrack = (track, ct) =>
        {
            TestAssert.False(ct.CanBeCanceled);
            TestAssert.True(ReferenceEquals(canonical, track));
            upsertStarted.SetResult();
            return finishUpsert.Task;
        };
        repository.WriteLike = (id, idOwner, liked, ct) =>
        {
            TestAssert.False(ct.CanBeCanceled);
            writes.Add((idOwner, id, liked));
            return Task.CompletedTask;
        };
        bool outboxAccepted = false;
        TestAssert.True(ReferenceEquals(canonical, registry.TrySetLikeState(canonical, scope, true, cts.Token,
            (_, _) => () => { outboxAccepted = true; cts.Cancel(); }, out var publish, out bool writeRequired)));
        TestAssert.True(writeRequired);
        publish?.Invoke();
        TestAssert.True(outboxAccepted && cts.IsCancellationRequested);
        var pending = LibraryService.PersistAcceptedLikeAsync(repository, canonical, scope, canonical.IsLiked);
        await upsertStarted.Task.ConfigureAwait(false);
        owner = "fixture-B";
        var nextScope = registry.CaptureOwnerScope();
        var nextCanonical = registry.RegisterOrUpdate(Track("accepted-like"), hasUserContext: true);
        finishUpsert.SetResult();
        await pending.ConfigureAwait(false);
        TestAssert.True(writes.SequenceEqual([("fixture-A", canonical.Id, true)]));
        TestAssert.False(nextCanonical.IsLiked);
        TestAssert.Null(registry.TrySetLikeState(nextCanonical, nextScope, true, cts.Token));
        TestAssert.False(nextCanonical.IsLiked);
        TestAssert.Equal(1, writes.Count);
    }

    [TestMethod(TestCategory.Unit, "Deleted playlist membership releases sole strong pin and cannot mutate a new owner", Group = TestGroups.Storage)]
    public static Task TestPlaylistDeletionPinAndOwnerAsync()
    {
        string owner = "fixture-A";
        var registry = new TrackRegistry(() => owner, new DelayedRepository());
        var a = registry.CaptureOwnerScope();
        var sole = Track("sole-membership");
        sole.InPlaylists = ["fixture-list"];
        registry.RegisterOrUpdate(sole, hasUserContext: true);
        TestAssert.True(registry.GetPinnedTracks().Any(t => ReferenceEquals(t, sole)));
        registry.TrySetPlaylistMembership(sole.Id, "fixture-list", false, a, default);
        TestAssert.Equal(0, sole.InPlaylists.Count);
        TestAssert.False(registry.GetPinnedTracks().Any(t => ReferenceEquals(t, sole)));

        owner = "fixture-B";
        registry.CaptureOwnerScope();
        var current = Track("sole-membership");
        current.InPlaylists = ["fixture-list"];
        registry.RegisterOrUpdate(current, hasUserContext: true);
        registry.TrySetPlaylistMembership(current.Id, "fixture-list", false, a, default);
        TestAssert.True(current.InPlaylists.Contains("fixture-list"));
        TestAssert.True(registry.GetPinnedTracks().Any(t => ReferenceEquals(t, current)));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Detached global dislike does not override a newer explicit like", Group = TestGroups.Storage)]
    public static Task TestDetachedDislikeCannotOverrideKnownLikeAsync()
    {
        string owner = "fixture-A";
        var registry = new TrackRegistry(() => owner, new DelayedRepository());
        var stale = Track("dislike");
        stale.IsDisliked = true;
        registry.RegisterOrUpdate(stale, hasUserContext: true);
        owner = "fixture-B";
        var b = registry.CaptureOwnerScope();
        var current = registry.RegisterOrUpdate(Track("dislike"), hasUserContext: true);
        registry.TrySetLikeState(current, b, true, default);
        TestAssert.True(current.IsLiked && !current.IsDisliked);
        TestAssert.True(ReferenceEquals(current, registry.RegisterOrUpdate(stale, hasUserContext: true)));
        TestAssert.True(current.IsLiked && !current.IsDisliked);
        TestAssert.True(ReferenceEquals(current, registry.TryPublishSnapshot(stale, b, default)));
        TestAssert.True(current.IsLiked && !current.IsDisliked);
        TestAssert.True(stale.IsDisliked);
        return Task.CompletedTask;
    }

    // Unconfigured persistence paths fail explicitly.
    [TestMethod(TestCategory.Unit, "Playlist live sync: revoked owner cannot apply a stale empty snapshot or detach a newer generation", Group = TestGroups.Storage)]
    public static Task TestPlaylistLiveSyncOwnerGenerationAsync()
    {
        string ownerId = "fixture-A";
        var registry = new TrackRegistry(() => ownerId, new DelayedRepository());
        var a = registry.CaptureOwnerScope();
        var original = Track("live-original");
        var added = Track("live-added");
        var queue = new List<TrackInfo> { original };
        int current = 0;
        const string playlistId = "liked-shared-id";
        var source = QueueSource.CreatePlaylist(playlistId, "A playlist", [original.Id], 10, a);
        TestAssert.True(PlaybackEngine.CanStartPlaylistQueue(registry, a));
        TestAssert.True(ReferenceEquals(a, source.WithName("Renamed").PlaylistOwner));
        TestAssert.True(ReferenceEquals(a, source.WithUpdatedSnapshot([original.Id, added.Id]).PlaylistOwner));

        ownerId = "fixture-B";
        var b = registry.CaptureOwnerScope();
        TestAssert.False(PlaybackEngine.CanStartPlaylistQueue(registry, a));
        TestAssert.True(PlaybackEngine.CanStartPlaylistQueue(registry, b));
        int startGeneration = 20;
        var revokedStart = PlaybackEngine.TransitionOnStartQueue(ref startGeneration, queue, playlistId, "Stale A",
            analyticsSource: PlaySource.Playlist, playlistOwner: a, ownerCurrent: PlaybackEngine.CanStartPlaylistQueue(registry, a));
        TestAssert.True(revokedStart.Kind == QueueSourceKind.Manual && revokedStart.Id == null && revokedStart.PlaylistOwner == null);
        TestAssert.True(revokedStart.AnalyticsSource == PlaySource.Queue && startGeneration == 21);
        TestAssert.True(ReferenceEquals(original, queue[0]) && current == 0);

        // A revoked service read can return an empty list; admission must not interpret it as deletion.
        var stale = PlaybackEngine.ApplyPlaylistDiffCore(queue, ref current, ref source, playlistId, 10,
            [], [], shuffleEnabled: false, repeatAll: false, stillCurrent: () => registry.IsOwnerScopeCurrent(a));
        TestAssert.False(stale.Applied);
        TestAssert.Equal(1, queue.Count);
        TestAssert.True(ReferenceEquals(original, queue[0]) && current == 0);

        // A new owner's same-ID source is a different generation and cannot be detached by old work.
        var newer = QueueSource.CreatePlaylist(playlistId, "B playlist", [original.Id], 11, b);
        TestAssert.False(PlaybackEngine.CanDetachPlaylistSource(newer, playlistId, 10));
        TestAssert.True(PlaybackEngine.CanDetachPlaylistSource(newer, playlistId, 11));

        ownerId = "fixture-A";
        var returned = registry.CaptureOwnerScope();
        TestAssert.False(ReferenceEquals(a, returned));
        TestAssert.False(PlaybackEngine.CanStartPlaylistQueue(registry, a));
        TestAssert.True(PlaybackEngine.CanStartPlaylistQueue(registry, returned));

        source = QueueSource.CreatePlaylist(playlistId, "New A playlist", [original.Id], 12, returned);
        var accepted = PlaybackEngine.ApplyPlaylistDiffCore(queue, ref current, ref source, playlistId, 12,
            [original.Id, added.Id], [added], shuffleEnabled: false, repeatAll: false,
            stillCurrent: () => registry.IsOwnerScopeCurrent(returned));
        TestAssert.True(accepted.Applied && accepted.QueueMutated);
        TestAssert.True(ReferenceEquals(returned, source.PlaylistOwner));
        TestAssert.True(queue.SequenceEqual([original, added]) && current == 0);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Inbound likes: an A cloud snapshot never reaches B or a second A generation", Group = TestGroups.Storage)]
    public static async Task TestInboundLikesOwnerRevocationAsync()
    {
        foreach (bool returnToA in new[] { false, true })
        {
            string owner = "fixture-A";
            var repository = new DelayedRepository();
            var registry = new TrackRegistry(() => owner, repository);
            var scope = registry.CaptureOwnerScope();
            long revision = registry.AcceptedLikeRevision;
            var remote = Track("cloud", liked: true);
            var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            repository.ReadLikeIds = (id, _) =>
            {
                TestAssert.Equal("fixture-A", id);
                readStarted.SetResult();
                return resume.Task;
            };
            var pending = PlaylistSyncService.ApplyFetchedLikesAsync(registry, repository, scope, revision, [remote], () => null, default);
            await readStarted.Task.ConfigureAwait(false);
            owner = "fixture-B";
            registry.CaptureOwnerScope();
            if (returnToA)
            {
                owner = "fixture-A";
                registry.CaptureOwnerScope();
            }
            var current = registry.RegisterOrUpdate(Track("cloud"), hasUserContext: true);
            resume.SetResult([]);
            TestAssert.False(await pending.ConfigureAwait(false));
            TestAssert.False(current.IsLiked);
            TestAssert.True(ReferenceEquals(current, registry.TryGet(current.Id)));
        }
    }

    [TestMethod(TestCategory.Unit, "Inbound likes: stale revision is rejected, and a queued unlike wins after cloud persistence", Group = TestGroups.Storage)]
    public static async Task TestInboundLikesLocalDecisionWinsAsync()
    {
        var repository = new DelayedRepository();
        var registry = new TrackRegistry(() => "fixture-A", repository);
        var scope = registry.CaptureOwnerScope();
        var current = registry.RegisterOrUpdate(Track("local-click", liked: true), hasUserContext: true);
        long oldRevision = registry.AcceptedLikeRevision;
        TestAssert.True(registry.TrySetLikeState(current, scope, false, default) != null);
        TestAssert.False(await PlaylistSyncService.ApplyFetchedLikesAsync(registry, repository, scope, oldRevision,
            [Track("local-click", liked: true)], () => throw new InvalidOperationException("Stale cloud request read overrides"), default).ConfigureAwait(false));
        long revision = registry.AcceptedLikeRevision;
        var batchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new List<bool>();
        repository.ReadLikeIds = (_, _) => Task.FromResult<List<string>>([]);
        repository.WriteBatch = (_, _) => Task.CompletedTask;
        repository.WriteLikeBatch = async (ids, owner, _) =>
        {
            TestAssert.True(ids.SequenceEqual([current.Id]));
            TestAssert.Equal(scope.OwnerId, owner);
            writes.Add(true);
            batchStarted.SetResult();
            await releaseBatch.Task.ConfigureAwait(false);
        };
        repository.WriteTrack = (_, _) => Task.CompletedTask;
        repository.WriteLike = (_, owner, liked, _) =>
        {
            TestAssert.Equal(scope.OwnerId, owner);
            writes.Add(liked);
            return Task.CompletedTask;
        };
        var incoming = PlaylistSyncService.ApplyFetchedLikesAsync(registry, repository, scope, revision,
            [Track("local-click", liked: true)], () => null, default);
        await batchStarted.Task.ConfigureAwait(false);
        async Task UnlikeAsync()
        {
            await registry.LikeWriteGate.WaitAsync().ConfigureAwait(false);
            try
            {
                var accepted = registry.TrySetLikeState(current, scope, false, default, null, out _, out bool writeRequired);
                TestAssert.True(ReferenceEquals(accepted, current) && writeRequired);
                await LibraryService.PersistAcceptedLikeAsync(repository, current, scope, false).ConfigureAwait(false);
            }
            finally
            {
                registry.LikeWriteGate.Release();
            }
        }
        var unlike = UnlikeAsync();
        TestAssert.False(unlike.IsCompleted);
        releaseBatch.SetResult();
        TestAssert.True(await incoming.ConfigureAwait(false));
        await unlike.ConfigureAwait(false);
        TestAssert.True(writes.SequenceEqual([true, false]));
        TestAssert.False(current.IsLiked);
    }

    [TestMethod(TestCategory.Unit, "Playlist sync: preview is valid only for its exact local/cloud target and owner generation", Group = TestGroups.Storage)]
    public static Task TestPlaylistPreviewIdentityAsync()
    {
        string owner = "fixture-A";
        var registry = new TrackRegistry(() => owner, new DelayedRepository());
        var scope = registry.CaptureOwnerScope();
        var playlist = new Playlist { Id = "localA", OwnerId = owner, YoutubeId = "cloudA" };
        var preview = new PlaylistSyncPreview
        {
            LocalName = "local",
            CloudName = "cloud",
            LocalPlaylistId = playlist.Id,
            YoutubePlaylistId = playlist.YoutubeId,
            SourceOwnerScope = scope
        };
        TestAssert.True(PlaylistSyncService.IsPreviewTargetCurrent(registry, playlist, preview, scope, default));
        playlist.YoutubeId = "cloudB";
        TestAssert.False(PlaylistSyncService.IsPreviewTargetCurrent(registry, playlist, preview, scope, default));
        playlist.YoutubeId = "cloudA";
        playlist.Id = "localB";
        TestAssert.False(PlaylistSyncService.IsPreviewTargetCurrent(registry, playlist, preview, scope, default));
        playlist.Id = "localA";
        owner = "fixture-B";
        registry.CaptureOwnerScope();
        owner = "fixture-A";
        var next = registry.CaptureOwnerScope();
        TestAssert.False(PlaylistSyncService.IsPreviewTargetCurrent(registry, playlist, preview, next, default));
        return Task.CompletedTask;
    }

    private sealed class DelayedRepository : ITrackRepository
    {
        public readonly TaskCompletionSource<TrackInfo?> Single = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<List<TrackInfo>> Batch = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<List<TrackInfo>> Hydration = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<string> ReadOwners = [];

        public Task<TrackInfo?> GetByIdAsync(string id, string ownerId, CancellationToken ct = default)
        {
            ReadOwners.Add(ownerId);
            return Single.Task;
        }

        public Task<List<TrackInfo>> GetByIdsAsync(IEnumerable<string> ids, string ownerId, CancellationToken ct = default)
        {
            ReadOwners.Add(ownerId);
            return Batch.Task;
        }

        public Task<List<TrackInfo>> GetLikedAsync(string ownerId, int limit = 100, int offset = 0, CancellationToken ct = default)
        {
            ReadOwners.Add(ownerId);
            return Hydration.Task;
        }

        public Task<List<TrackInfo>> GetDownloadedAsync(string ownerId, int limit = 100, int offset = 0, CancellationToken ct = default)
        {
            ReadOwners.Add(ownerId);
            return Task.FromResult<List<TrackInfo>>([]);
        }

        public Task<List<TrackInfo>> GetRecentlyPlayedAsync(string ownerId, int limit = 50, CancellationToken ct = default)
        {
            ReadOwners.Add(ownerId);
            return Task.FromResult<List<TrackInfo>>([]);
        }

        public Task<List<TrackInfo>> GetAllAsync(string ownerId, int limit = 10000, int offset = 0, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<List<TrackInfo>> SearchAsync(string query, string ownerId, int limit = 50, int offset = 0, CancellationToken ct = default) => throw new NotSupportedException();
        public Func<string, CancellationToken, Task<List<string>>>? ReadLikeIds;
        public Task<List<string>> GetLikedTrackIdsAsync(string ownerId, int limit = 10000, int offset = 0, CancellationToken ct = default) => ReadLikeIds?.Invoke(ownerId, ct) ?? throw new NotSupportedException();
        public Task<long> GetLikedTotalDurationTicksAsync(string ownerId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<List<TrackInfo>> GetLocalTracksAsync(string ownerId, string[] cacheCandidates, Predicate<TrackInfo> include, string? query = null, int limit = 1000, int offset = 0, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> CountAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> CountLikedAsync(string ownerId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> CountLocalAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Func<TrackInfo, CancellationToken, Task>? WriteTrack;
        public Func<string, string, bool, CancellationToken, Task>? WriteLike;
        public Task UpsertAsync(TrackInfo track, CancellationToken ct = default) => WriteTrack?.Invoke(track, ct) ?? throw new NotSupportedException();
        public Func<IEnumerable<TrackInfo>, CancellationToken, Task>? WriteBatch;
        public Task UpsertBatchAsync(IEnumerable<TrackInfo> tracks, CancellationToken ct = default) => WriteBatch?.Invoke(tracks, ct) ?? throw new NotSupportedException();
        public Task DeleteAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetLikedAsync(string id, string ownerId, bool liked, DateTime? likedAt = null, CancellationToken ct = default) => WriteLike?.Invoke(id, ownerId, liked, ct) ?? throw new NotSupportedException();
        public Func<IReadOnlyList<string>, string, CancellationToken, Task>? WriteLikeBatch;
        public Task SetLikedBatchAsync(IReadOnlyList<string> trackIds, string ownerId, bool preserveOrder = true, CancellationToken ct = default) => WriteLikeBatch?.Invoke(trackIds, ownerId, ct) ?? throw new NotSupportedException();
        public Task SetDownloadedAsync(string id, bool downloaded, string? localPath, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ClearAllDownloadsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task SaveNormalizationMetadataAsync( string id, float integratedLufs, int source, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetEqualizerPresetAsync( string id, string? presetId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task AddToHistoryAsync(string trackId, string ownerId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ClearHistoryAsync(string ownerId, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
