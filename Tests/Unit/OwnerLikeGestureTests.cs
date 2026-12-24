using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

public static class OwnerLikeGestureTests
{
    private static TrackInfo Track(string id, bool liked = false) => new()
    {
        Id = "local_owner_like_" + id,
        Title = id,
        IsLiked = liked
    };

    [TestMethod(TestCategory.Unit, "Owner likes: in-flight batch cannot write a second DB/outbox entry after A-B or A-B-A", Group = TestGroups.Storage)]
    public static async Task TestOwnerLikeBatchRevocationAsync()
    {
        foreach (bool returnToOriginalOwner in new[] { false, true })
        {
            object capturedGeneration = new();
            object currentGeneration = capturedGeneration;
            string currentOwner = "fixture-A";
            var first = Track("first");
            var second = Track("second");
            var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var localWrites = new List<(string Owner, string TrackId, bool Target)>();
            var outboxWrites = new List<(string Owner, string TrackId, bool Target)>();

            var operation = PlaybackController.ApplyOwnerLikeGestureAsync([first, second],
                () => ReferenceEquals(currentGeneration, capturedGeneration),
                track => ValueTask.FromResult<TrackInfo?>(track),
                async (track, target) =>
                {
                    track.IsLiked = target;
                    localWrites.Add(("fixture-A", track.Id, target));
                    outboxWrites.Add(("fixture-A", track.Id, target));
                    if (ReferenceEquals(track, first))
                    {
                        admitted.TrySetResult();
                        await release.Task.ConfigureAwait(false);
                    }
                    return true;
                },
                (_, _, _) => { });

            await admitted.Task.ConfigureAwait(false);
            currentOwner = "fixture-B";
            currentGeneration = new object();
            if (returnToOriginalOwner)
            {
                currentOwner = "fixture-A";
                currentGeneration = new object();
            }
            release.TrySetResult();
            await operation.ConfigureAwait(false);

            TestAssert.Equal(returnToOriginalOwner ? "fixture-A" : "fixture-B", currentOwner);
            TestAssert.True(localWrites.SequenceEqual([("fixture-A", first.Id, true)]));
            TestAssert.True(outboxWrites.SequenceEqual(localWrites));
            TestAssert.True(first.IsLiked);
            TestAssert.False(second.IsLiked);
        }
    }

    [TestMethod(TestCategory.Unit, "Owner likes: multi-select uses canonical explicit target and never flips an already correct item", Group = TestGroups.Storage)]
    public static async Task TestOwnerLikeExplicitDesiredStateAsync()
    {
        var rawA = Track("a", liked: false);
        var rawB = Track("b", liked: true);
        var canonicalA = Track("a", liked: true);
        var canonicalB = Track("b", liked: false);
        var committed = new List<(string TrackId, bool Target)>();
        ValueTask<TrackInfo?> Resolve(TrackInfo raw) =>
            ValueTask.FromResult<TrackInfo?>(raw.Id == canonicalA.Id ? canonicalA : canonicalB);
        Task<bool> Commit(TrackInfo canonical, bool liked)
        {
            canonical.IsLiked = liked;
            committed.Add((canonical.Id, liked));
            return Task.FromResult(true);
        }

        await PlaybackController.ApplyOwnerLikeGestureAsync([rawA, rawB], () => true, Resolve, Commit, (_, _, _) => { });
        TestAssert.True(canonicalA.IsLiked && canonicalB.IsLiked);
        TestAssert.True(committed.SequenceEqual([(canonicalB.Id, true)]));
        committed.Clear();

        await PlaybackController.ApplyOwnerLikeGestureAsync([rawA, rawB], () => true, Resolve, Commit, (_, _, _) => { });
        TestAssert.False(canonicalA.IsLiked || canonicalB.IsLiked);
        TestAssert.True(committed.SequenceEqual([(canonicalA.Id, false), (canonicalB.Id, false)]));
    }

    [TestMethod(TestCategory.Unit, "Owner likes: synchronous accepted order is true-false and idempotent no-op needs neither cloud nor DB write", Group = TestGroups.Storage)]
    public static Task TestOwnerLikeAcceptanceOrderAsync()
    {
        var registry = new TrackRegistry();
        var scope = registry.CaptureOwnerScope();
        var canonical = registry.RegisterOrUpdate(Track("ordered"), hasUserContext: true);
        var accepted = new List<(bool Previous, bool Target)>();
        var published = new List<bool>();
        Action? Admit(TrackInfo actual, bool previous)
        {
            bool target = actual.IsLiked;
            accepted.Add((previous, target));
            return () => published.Add(target);
        }

        TestAssert.True(ReferenceEquals(canonical, registry.TrySetLikeState(canonical, scope, true, default, Admit,
            out var firstPublish, out bool firstWrite)));
        TestAssert.True(ReferenceEquals(canonical, registry.TrySetLikeState(canonical, scope, false, default, Admit,
            out var secondPublish, out bool secondWrite)));
        TestAssert.True(ReferenceEquals(canonical, registry.TrySetLikeState(canonical, scope, false, default, Admit,
            out var noOpPublish, out bool noOpWrite)));
        TestAssert.True(firstWrite && secondWrite && !noOpWrite);
        TestAssert.True(noOpPublish == null);
        TestAssert.True(accepted.SequenceEqual([(false, true), (true, false)]));
        // Even reversed side-effect delivery cannot reverse the already accepted mutation order.
        secondPublish?.Invoke();
        firstPublish?.Invoke();
        TestAssert.True(published.SequenceEqual([false, true]));
        TestAssert.True(accepted.SequenceEqual([(false, true), (true, false)]));
        TestAssert.False(canonical.IsLiked);
        return Task.CompletedTask;
    }
}