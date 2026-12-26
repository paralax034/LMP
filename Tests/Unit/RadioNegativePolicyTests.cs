using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

public static class RadioNegativePolicyTests
{
    private static TrackInfo Track(int id) => new() { Id = id.ToString("D11"), Title = $"synthetic-{id}" };

    [TestMethod(TestCategory.Unit, "Radio negative: one gesture remembers its exact anchor and excludes once", Group = TestGroups.Playlists)]
    public static async Task TestUnifiedRadioNegativeAsync()
    {
        var a = Track(700);
        var bad = Track(702);
        int writes = 0, excludes = 0;
        var memory = RadioDirectionSnapshot.Empty;
        var result = await RadioNegativePolicy.ApplyAsync(() =>
        {
            writes++;
            memory = memory.Remember(a.Id, bad.Id, bad.Title);
            return Task.FromResult(RadioDirectionCommitResult.Saved);
        }, () => { excludes++; return Task.FromResult(true); }).ConfigureAwait(false);
        TestAssert.Equal(RadioNegativeResult.Remembered, result);
        TestAssert.Equal(1, writes);
        TestAssert.Equal(1, excludes);
        TestAssert.Equal(1, memory.Entries.Count);
        TestAssert.True(memory.Blocks(a.Id, bad.Id));

        result = await RadioNegativePolicy.ApplyAsync(() => Task.FromResult(RadioDirectionCommitResult.Saved),
            () => Task.FromResult(false)).ConfigureAwait(false);
        TestAssert.Equal(RadioNegativeResult.Remembered, result); // A later stale occurrence cannot revoke a successful write.
    }

    [TestMethod(TestCategory.Unit, "Radio negative: unavailable lineage is temporary, stale and failed writes differ", Group = TestGroups.Playlists)]
    public static async Task TestUnifiedRadioNegativeFallbackAsync()
    {
        int excludes = 0;
        Task<bool> Exclude() { excludes++; return Task.FromResult(true); }
        TestAssert.Equal(RadioNegativeResult.Temporary, await RadioNegativePolicy.ApplyAsync(null, Exclude).ConfigureAwait(false));
        TestAssert.Equal(1, excludes);
        TestAssert.Equal(RadioNegativeResult.Stale, await RadioNegativePolicy.ApplyAsync(
            () => Task.FromResult(RadioDirectionCommitResult.Stale), Exclude).ConfigureAwait(false));
        TestAssert.Equal(1, excludes); // A stale gesture never falls through to another target.
        TestAssert.Equal(RadioNegativeResult.TemporaryAfterWriteFailure, await RadioNegativePolicy.ApplyAsync(
            () => Task.FromResult(RadioDirectionCommitResult.Failed), Exclude).ConfigureAwait(false));
        TestAssert.Equal(2, excludes);
        TestAssert.Equal(RadioNegativeResult.WriteFailed, await RadioNegativePolicy.ApplyAsync(
            () => Task.FromResult(RadioDirectionCommitResult.Failed), () => Task.FromResult(false)).ConfigureAwait(false));
        TestAssert.Equal(RadioNegativeResult.Stale, await RadioNegativePolicy.ApplyAsync(null,
            () => Task.FromResult(false)).ConfigureAwait(false));
    }

    [TestMethod(TestCategory.Unit, "Radio negative: one undo removes current remembered pairs and exact temporary decision only after success", Group = TestGroups.Playlists)]
    public static async Task TestUnifiedRadioNegativeUndoAsync()
    {
        var a = Track(710);
        var b = Track(711);
        var other = Track(712);
        var bad = Track(713);
        var memory = RadioDirectionSnapshot.Empty.Remember(a.Id, bad.Id, bad.Title)
            .Remember(b.Id, bad.Id, bad.Title).Remember(other.Id, bad.Id, bad.Title);
        int undos = 0;
        bool Undo() { undos++; return true; }
        var result = await RadioNegativePolicy.UndoAsync(() =>
        {
            memory = memory.Forget(a.Id, bad.Id).Forget(b.Id, bad.Id);
            return Task.FromResult(RadioDirectionCommitResult.Saved);
        }, Undo).ConfigureAwait(false);
        TestAssert.Equal(RadioNegativeUndoResult.Restored, result);
        TestAssert.Equal(1, undos);
        TestAssert.True(!memory.Blocks(a.Id, bad.Id) && !memory.Blocks(b.Id, bad.Id) && memory.Blocks(other.Id, bad.Id));
        TestAssert.Equal(RadioNegativeUndoResult.WriteFailed, await RadioNegativePolicy.UndoAsync(
            () => Task.FromResult(RadioDirectionCommitResult.Failed), Undo).ConfigureAwait(false));
        TestAssert.Equal(RadioNegativeUndoResult.Stale, await RadioNegativePolicy.UndoAsync(
            () => Task.FromResult(RadioDirectionCommitResult.Stale), Undo).ConfigureAwait(false));
        TestAssert.Equal(1, undos);
        TestAssert.Equal(RadioNegativeUndoResult.Restored, await RadioNegativePolicy.UndoAsync(null, Undo).ConfigureAwait(false));
        TestAssert.Equal(2, undos);
        TestAssert.Equal(RadioNegativeUndoResult.Restored, await RadioNegativePolicy.UndoAsync(
            () => Task.FromResult(RadioDirectionCommitResult.Saved), () => false).ConfigureAwait(false));
    }

    [TestMethod(TestCategory.Unit, "Radio negative: stale undo row cannot acquire a newly arrived hidden counterpart", Group = TestGroups.Playlists)]
    public static Task TestUnifiedNegativeUndoSnapshotAsync()
    {
        var source = Track(714);
        var bad = Track(715);
        var owner = new RadioOwnerContext("synthetic-owner", true);
        var station = new RadioSession(RadioAnchor.ForTrack(source)) { Owner = owner };
        var temporary = new RadioExcludedTrack(station.StationId, bad, bad.Id, owner, 1);
        var remembered = new RadioDirectionExclusion(station, new TrackRegistry.OwnerScope("synthetic-owner"), bad,
            source.Id, source.Title);
        TestAssert.True(RadioNegativePolicy.MatchesUndoSnapshot(temporary, null, temporary, null));
        TestAssert.True(RadioNegativePolicy.MatchesUndoSnapshot(null, remembered, null, remembered));
        TestAssert.True(RadioNegativePolicy.MatchesUndoSnapshot(temporary, remembered, temporary, remembered));
        TestAssert.True(!RadioNegativePolicy.MatchesUndoSnapshot(temporary, null, temporary, remembered));
        TestAssert.True(!RadioNegativePolicy.MatchesUndoSnapshot(null, remembered, temporary, remembered));
        TestAssert.True(!RadioNegativePolicy.MatchesUndoSnapshot(temporary, remembered, temporary with { Sequence = 2 }, remembered));
        TestAssert.True(!RadioNegativePolicy.MatchesUndoSnapshot(null, null, null, null));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio negative: exact live automatic ticket cannot become manual, stale or another station", Group = TestGroups.Playlists)]
    public static Task TestUnifiedNegativeOccurrenceAsync()
    {
        var anchor = Track(720);
        var automatic = Track(721);
        var manual = Track(722);
        var owner = new RadioOwnerContext("synthetic-owner", true);
        var station = new RadioSession(RadioAnchor.ForTrack(anchor)) { Owner = owner };
        TrackInfo[] queue = [anchor, automatic, manual];
        var rejected = new Dictionary<string, RadioExcludedTrack>();
        var members = new HashSet<TrackInfo>(ReferenceEqualityComparer.Instance) { automatic };
        var ticket = PlaybackEngine.CreateRadioExclusionTicket(station, station, 1, owner, queue, 0, anchor,
            rejected, automatic.Id, members, requireAutomatic: true)!;
        TestAssert.True(ticket != null);
        TestAssert.True(PlaybackEngine.CreateRadioExclusionTicket(station, station, 1, owner, queue, 0, anchor,
            rejected, manual.Id, members, requireAutomatic: true) == null);
        TestAssert.True(PlaybackEngine.CanExcludeRadioTrack(ticket, station, 1, queue, 0, anchor,
            rejected, members, requireAutomatic: true));
        TestAssert.True(!PlaybackEngine.CanExcludeRadioTrack(ticket, station, 1, queue, 0, anchor,
            rejected, [], requireAutomatic: true));
        TestAssert.True(!PlaybackEngine.CanExcludeRadioTrack(ticket, station with { ContinuationToken = "changed" }, 1, queue, 0, anchor,
            rejected, members, requireAutomatic: true));
        TestAssert.True(!PlaybackEngine.CanExcludeRadioTrack(ticket, station, 2, queue, 0, anchor,
            rejected, members, requireAutomatic: true));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio negative: actual temporary-store write failure permits only the still-valid fallback", Group = TestGroups.Playlists)]
    public static async Task TestUnifiedNegativeWriteFailureAsync()
    {
        string folder = Path.Combine(Path.GetTempPath(), "LMP-negative-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string obstruction = Path.Combine(folder, "not-a-directory");
        await File.WriteAllTextAsync(obstruction, "fixture").ConfigureAwait(false);
        var store = new RadioDirectionStore(folder);
        var bad = Track(730);
        var seed = Track(731);
        var proposed = RadioDirectionSnapshot.Empty.Remember(seed.Id, bad.Id, bad.Title);
        try
        {
            int calls = 0;
            var result = await RadioNegativePolicy.ApplyAsync(async () =>
            {
                try
                {
                    await store.WriteAsync(Path.Combine(obstruction, "impossible.bin"), proposed).ConfigureAwait(false);
                    return RadioDirectionCommitResult.Saved;
                }
                catch (IOException) { return RadioDirectionCommitResult.Failed; }
                catch (UnauthorizedAccessException) { return RadioDirectionCommitResult.Failed; }
            }, () => { calls++; return Task.FromResult(true); }).ConfigureAwait(false);
            TestAssert.Equal(RadioNegativeResult.TemporaryAfterWriteFailure, result);
            TestAssert.Equal(1, calls);
            TestAssert.True(!File.Exists(Path.Combine(obstruction, "impossible.bin")));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
