using System.Net;
using System.Runtime.CompilerServices;
using LMP.Core.Youtube.Bridge.PoToken;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

/// <summary>Local lifecycle fixtures; the transport never connects or returns remote data.</summary>
public static class LocalReviewRegressionTests
{
    [TestMethod(TestCategory.Unit, "Local review: disposal stops an abandoned shared request", Group = TestGroups.System)]
    public static Task TestSharedShutdownAsync() => VerifyShutdownAsync(shared: true);

    [TestMethod(TestCategory.Unit, "Local review: disposal stops a direct pending request", Group = TestGroups.System)]
    public static Task TestDirectShutdownAsync() => VerifyShutdownAsync(shared: false);

    private static async Task VerifyShutdownAsync(bool shared)
    {
        using var transport = new PendingHandler();
        using var http = new HttpClient(transport) { Timeout = Timeout.InfiniteTimeSpan };
        using var service = new BotGuardService(http);
        using var cancel = new CancellationTokenSource();
        var pending = shared ? service.MintForVideoAsync("offline-fixture", cancel.Token)
            : service.GenerateAsync("offline-fixture");
        try
        {
            await transport.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            if (shared)
            {
                await cancel.CancelAsync().ConfigureAwait(false);
                try { await pending.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); TestAssert.Fail("Waiter did not cancel"); }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
                TestAssert.False(transport.Cancelled.Task.IsCompleted, "One waiter cancelled shared work");
            }
            service.Dispose();
            service.Dispose();
            await transport.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            // The synthetic transport deliberately still holds the operation even after observing cancellation.
            _ = GetServiceGate(service).AvailableWaitHandle;
            TestAssert.True(await service.GenerateAsync("closed").ConfigureAwait(false) is null);
            TestAssert.Equal(1, transport.Calls);
        }
        finally
        {
            transport.Resume.TrySetResult();
            try { await pending.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            await transport.Finished.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }

        TestAssert.True(SpinWait.SpinUntil(() =>
        {
            try { _ = GetServiceGate(service).AvailableWaitHandle; return false; }
            catch (ObjectDisposedException) { return true; }
        }, TimeSpan.FromSeconds(2)), "The final owner did not release its gate");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_lock")]
    private static extern ref SemaphoreSlim GetServiceGate(BotGuardService service);

    [TestMethod(TestCategory.Unit, "Queue lookahead: local and offline tracks never qualify for network work", Group = TestGroups.System)]
    public static Task TestOfflineLookaheadAsync()
    {
        TestAssert.False(PlaybackEngine.IsNetworkLookaheadCandidate(null));
        TestAssert.False(PlaybackEngine.IsNetworkLookaheadCandidate(new TrackInfo { Id = "local_fixture" }));
        TestAssert.False(PlaybackEngine.IsNetworkLookaheadCandidate(new TrackInfo { Id = "a", IsCached = true }));
        TestAssert.False(PlaybackEngine.IsNetworkLookaheadCandidate(new TrackInfo { Id = "b", IsDownloaded = true }));
        TestAssert.False(PlaybackEngine.IsNetworkLookaheadCandidate(new TrackInfo { Id = "c", LocalPath = "fixture.wav" }));
        TestAssert.True(PlaybackEngine.IsNetworkLookaheadCandidate(new TrackInfo { Id = "remote-fixture" }));
        TestAssert.Equal(-1, PlaybackEngine.GetLookaheadIndex(0, 1, RepeatMode.All, false));
        TestAssert.Equal(-1, PlaybackEngine.GetLookaheadIndex(0, 3, RepeatMode.One, false));
        TestAssert.Equal(-1, PlaybackEngine.GetLookaheadIndex(2, 3, RepeatMode.All, true));
        TestAssert.Equal(-1, PlaybackEngine.GetLookaheadIndex(2, 3, RepeatMode.None, false));
        TestAssert.Equal(0, PlaybackEngine.GetLookaheadIndex(2, 3, RepeatMode.All, false));
        TestAssert.Equal(2, PlaybackEngine.GetLookaheadIndex(1, 3, RepeatMode.All, true));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Queue lookahead: recheck candidate after a delayed removal, reorder, or download", Group = TestGroups.System)]
    public static async Task TestDelayedLookaheadAsync()
    {
        static async Task<int> SimulateAsync(Action<List<TrackInfo>, TrackInfo> mutate)
        {
            var candidate = new TrackInfo { Id = "candidate" };
            List<TrackInfo> queue = [new() { Id = "current" }, candidate, new() { Id = "other" }];
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int work = 0;
            async Task CheckAfterDelayAsync()
            {
                await resume.Task.ConfigureAwait(false);
                if (PlaybackEngine.IsCurrentNetworkLookahead(queue, 0, RepeatMode.None, false, candidate))
                    Interlocked.Increment(ref work);
            }

            var waiting = CheckAfterDelayAsync();
            mutate(queue, candidate);
            resume.SetResult();
            await waiting.ConfigureAwait(false);
            return work;
        }

        TestAssert.Equal(1, await SimulateAsync((_, _) => { }).ConfigureAwait(false));
        TestAssert.Equal(0, await SimulateAsync((q, _) => q.RemoveAt(1)).ConfigureAwait(false));
        TestAssert.Equal(0, await SimulateAsync((q, _) => (q[1], q[2]) = (q[2], q[1])).ConfigureAwait(false));
        TestAssert.Equal(0, await SimulateAsync((q, t) => q[1] = new TrackInfo { Id = t.Id }).ConfigureAwait(false));
        TestAssert.Equal(0, await SimulateAsync((_, t) => t.IsDownloaded = true).ConfigureAwait(false));
    }

    private sealed class PendingHandler : HttpMessageHandler
    {
        public int Calls;
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            using var registration = ct.Register(() => Cancelled.TrySetResult());
            Entered.TrySetResult();
            try
            {
                await Resume.Task.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            finally { Finished.TrySetResult(); }
        }
    }
}
