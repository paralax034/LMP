using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

public static class ImageLoadFlightsTests
{
    [TestMethod(TestCategory.Unit, "Image loads: concurrent callers share an owner; cancelled waiter does not abort others", Group = TestGroups.Storage)]
    public static async Task TestSingleFlightAsync()
    {
        var flights = new ImageLoadFlights<int, int>();
        var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int loads = 0;
        Task<int> Load()
        {
            Interlocked.Increment(ref loads);
            return gate.Task;
        }

        const int count = 16;
        var waiters = new Task<int>[count];
        var joins = new Task[count];
        for (int i = 0; i < count; i++)
        {
            int index = i;
            joins[index] = Task.Run(() => { waiters[index] = flights.GetOrStartAsync(1, Load); });
        }
        await Task.WhenAll(joins).ConfigureAwait(false);
        TestAssert.Equal(1, loads);
        for (int i = 1; i < count; i++)
            TestAssert.True(ReferenceEquals(waiters[0], waiters[i]), "All waiters should share the same owner");

        using var cts = new CancellationTokenSource();
        var recycled = flights.GetOrStartAsync(1, Load, cts.Token);
        cts.Cancel();
        await ((Task)recycled).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        TestAssert.True(recycled.IsCanceled, "Recycled row must stop waiting immediately");
        TestAssert.False(gate.Task.IsCompleted, "Cancelling a waiter must not complete the shared work");
        var late = flights.GetOrStartAsync(1, Load);
        TestAssert.True(ReferenceEquals(waiters[0], late), "Cancelled waiter must not remove the owner");
        TestAssert.Equal(1, loads);

        gate.SetResult(42);
        foreach (var waiter in waiters)
            TestAssert.Equal(42, await waiter.ConfigureAwait(false));
        TestAssert.Equal(42, await late.ConfigureAwait(false));

        // A subsequent synchronous load proves the old completed owner did not remain cached.
        TestAssert.Equal(73, await flights.GetOrStartAsync(1, () => Task.FromResult(73)).ConfigureAwait(false));
    }

    [TestMethod(TestCategory.Unit, "Image loads: synchronous completion/failure cleanup and retry", Group = TestGroups.Storage)]
    public static async Task TestCompletionAndRetryAsync()
    {
        var flights = new ImageLoadFlights<int, int>();
        for (int i = 0; i < 10; i++)
            TestAssert.Equal(i, await flights.GetOrStartAsync(1, () => Task.FromResult(i)).ConfigureAwait(false));

        var failure = flights.GetOrStartAsync(1, () => throw new InvalidOperationException("Synthetic failure"));
        await ((Task)failure).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        TestAssert.True(failure.IsFaulted, "Synchronous throw must fault the waiter, not poison the key");
        TestAssert.Equal(5, await flights.GetOrStartAsync(1, () => Task.FromResult(5)).ConfigureAwait(false));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        int calls = 0;
        var cancelled = flights.GetOrStartAsync(1, () =>
        {
            calls++;
            return Task.FromResult(0);
        }, cts.Token);
        await ((Task)cancelled).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        TestAssert.True(cancelled.IsCanceled, "A waiter already cancelled must not start work");
        TestAssert.Equal(0, calls);

        var failedOwner = flights.GetOrStartAsync(1, () => Task.FromCanceled<int>(cts.Token));
        await ((Task)failedOwner).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        TestAssert.True(failedOwner.IsCanceled, "Owner cancellation should propagate to waiters");
        TestAssert.Equal(6, await flights.GetOrStartAsync(1, () => Task.FromResult(6)).ConfigureAwait(false));

        var abandoned = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var abandonedCts = new CancellationTokenSource();
        var sole = flights.GetOrStartAsync(2, () => abandoned.Task, abandonedCts.Token);
        abandonedCts.Cancel();
        await ((Task)sole).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        TestAssert.True(sole.IsCanceled);
        var second = flights.GetOrStartAsync(2, () => Task.FromResult(-1));
        abandoned.SetException(new InvalidOperationException("Asynchronous failure"));
        await ((Task)second).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        TestAssert.True(second.IsFaulted, "A late waiter must receive the original in-flight failure");
        TestAssert.Equal(7, await flights.GetOrStartAsync(2, () => Task.FromResult(7)).ConfigureAwait(false));
    }
}
