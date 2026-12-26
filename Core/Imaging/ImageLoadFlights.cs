using System.Collections.Concurrent;

namespace LMP.Core.Imaging;

/// <summary>
/// Coordinates one running load per key. A waiter's cancellation never cancels the shared
/// operation, and only its owner removes the exact flight it published.
/// </summary>
internal sealed class ImageLoadFlights<TKey, TResult> where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, Task<TResult>> _pending = [];

    internal Task<TResult> GetOrStartAsync(TKey key, Func<Task<TResult>> load, CancellationToken waiterToken = default)
    {
        if (waiterToken.IsCancellationRequested)
            return Task.FromCanceled<TResult>(waiterToken);

        if (!_pending.TryGetValue(key, out var flight))
        {
            var owner = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            flight = _pending.GetOrAdd(key, owner.Task);
            // Publish the owner before running work, even if the operation completes synchronously.
            if (ReferenceEquals(flight, owner.Task))
                _ = CompleteOwnerAsync(key, owner, load);
        }

        return waiterToken.CanBeCanceled ? flight.WaitAsync(waiterToken) : flight;
    }

    private async Task CompleteOwnerAsync(TKey key, TaskCompletionSource<TResult> owner, Func<Task<TResult>> load)
    {
        var entry = KeyValuePair.Create(key, owner.Task);

        try
        {
            TResult result = await load().ConfigureAwait(false);
            _pending.TryRemove(entry);
            owner.SetResult(result);
        }
        catch (OperationCanceledException ex)
        {
            _pending.TryRemove(entry);
            owner.SetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            _pending.TryRemove(entry);
            owner.SetException(ex);
            // A shared load can fail after every waiter has left. Observe its fault without
            // changing the exception delivered to any remaining waiter.
            _ = owner.Task.Exception;
        }
    }
}
