using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

public static class RadioDirectionMemoryTests
{
    private static TrackInfo Track(int id) => new() { Id = id.ToString("D11"), Title = $"synthetic-{id}" };

    [TestMethod(TestCategory.Unit, "Radio direction: exact key and track decisions are idempotent and independently reversible", Group = TestGroups.Playlists)]
    public static Task TestRadioDirectionExactDecisionsAsync()
    {
        var a = Track(400);
        var b = Track(401);
        var bad = Track(402);
        var other = Track(403);
        var first = RadioDirectionSnapshot.Empty.Remember(a.Id, bad.Id, bad.Title);
        TestAssert.Equal(1, first.Entries.Count);
        TestAssert.True(ReferenceEquals(first, first.Remember(a.Id, bad.Id, bad.Title)));
        var second = first.Remember(b.Id, bad.Id, bad.Title).Remember(a.Id, other.Id, other.Title);
        TestAssert.True(second.Blocks(a.Id, bad.Id) && second.Blocks(b.Id, bad.Id));
        TestAssert.True(!first.Blocks(b.Id, bad.Id));
        var forgotten = second.Forget(a.Id, bad.Id);
        TestAssert.True(!forgotten.Blocks(a.Id, bad.Id) && forgotten.Blocks(b.Id, bad.Id));
        TestAssert.True(forgotten.Blocks(a.Id, other.Id));
        TestAssert.True(ReferenceEquals(forgotten, forgotten.Forget(a.Id, bad.Id)));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio direction: unreadable preferences remain intact", Group = TestGroups.Playlists)]
    public static async Task TestRadioDirectionUnreadableStoreAsync()
    {
        string folder = Path.Combine(Path.GetTempPath(), "LMP-direction-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new RadioDirectionStore(folder);
            string path = Path.Combine(folder, "guest.bin");
            foreach (byte[] invalid in new byte[][] { [1], [2, 0, 0, 0, 0, 0, 0, 0] })
            {
                await File.WriteAllBytesAsync(path, invalid).ConfigureAwait(false);
                TestAssert.True(await store.ReadAsync(path, default).ConfigureAwait(false) == null);
                TestAssert.True((await File.ReadAllBytesAsync(path).ConfigureAwait(false)).SequenceEqual(invalid));
            }
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            bool observedCancellation = false;
            try { await store.ReadAsync(path, cancelled.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { observedCancellation = true; }
            TestAssert.True(observedCancellation);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [TestMethod(TestCategory.Unit, "Radio direction: atomic store isolates accounts and guest across restart", Group = TestGroups.Playlists)]
    public static async Task TestRadioDirectionStoreAsync()
    {
        string folder = Path.Combine(Path.GetTempPath(), "LMP-direction-tests-" + Guid.NewGuid().ToString("N"));
        var store = new RadioDirectionStore(folder);
        var a = new RadioOwnerContext("synthetic-gaia-A", true);
        var b = new RadioOwnerContext("synthetic-gaia-B", true);
        var guest = new RadioOwnerContext("guest", false);
        string pathA = store.GetPath(a, a.ProfileId)!;
        string pathB = store.GetPath(b, b.ProfileId)!;
        string pathGuest = store.GetPath(guest, null)!;
        TestAssert.True(pathA != pathB && pathA != pathGuest && pathB != pathGuest && !pathA.Contains(a.ProfileId!, StringComparison.Ordinal));
        TestAssert.True(store.GetPath(new("temporary@example.invalid", true), null) == null);
        TestAssert.True(store.GetPath(new("guest", true), null) == null);
        TestAssert.True(store.GetPath(new(a.ProfileId, false), a.ProfileId) == null);
        var seed = Track(600);
        var bad = Track(601);
        try
        {
            var snapshot = RadioDirectionSnapshot.Empty.Remember(seed.Id, bad.Id, bad.Title);
            await store.WriteAsync(pathA, snapshot).ConfigureAwait(false);
            var restarted = new RadioDirectionStore(folder);
            TestAssert.True((await restarted.ReadAsync(pathA, default).ConfigureAwait(false))?.Blocks(seed.Id, bad.Id) == true);
            TestAssert.True(ReferenceEquals(RadioDirectionSnapshot.Empty, await restarted.ReadAsync(pathB, default).ConfigureAwait(false)));
            TestAssert.True(ReferenceEquals(RadioDirectionSnapshot.Empty, await restarted.ReadAsync(pathGuest, default).ConfigureAwait(false)));
            await restarted.WriteAsync(pathA, snapshot.Forget(seed.Id, bad.Id)).ConfigureAwait(false);
            TestAssert.True((await store.ReadAsync(pathA, default).ConfigureAwait(false))?.Blocks(seed.Id, bad.Id) == false);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }
}
