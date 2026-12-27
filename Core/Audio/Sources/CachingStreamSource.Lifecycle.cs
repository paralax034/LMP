namespace LMP.Core.Audio.Sources;

internal sealed partial class CachingStreamSource
{
    // --- Epoch-Based Cancellation ---

    /// <summary>
    /// Defers <see cref="IDisposable.Dispose"/> for the CTS,
    /// preventing <see cref="ObjectDisposedException"/> in concurrent execution paths.
    /// </summary>
    private sealed class DeferredCtsTimerCleanup(CancellationTokenSource cts)
    {
        private Timer? _timer;

        public void Schedule(int delayMs) =>
            _timer = new Timer(static state =>
            {
                var self = (DeferredCtsTimerCleanup)state!;
                try { self._timer?.Dispose(); } catch { }
                try { self.Cts.Dispose(); } catch (ObjectDisposedException) { }
            }, this, delayMs, Timeout.Infinite);

        private CancellationTokenSource Cts => cts;
    }

    private static void DeferDisposeCancellationTokenSource(
        CancellationTokenSource? cts, int delayMs)
    {
        if (cts == null) return;
        new DeferredCtsTimerCleanup(cts).Schedule(delayMs);
    }

    /// <summary>Cancels all downloads for the current epoch and creates a new one.</summary>
    private CancellationToken ResetDownloadEpoch()
    {
        lock (_epochLock)
        {
            if (_disposed) return new CancellationToken(canceled: true);
            var oldCts = _downloadCts;

            _downloadCts = _lifetimeCts != null
                ? CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token)
                : new CancellationTokenSource();

            Interlocked.Increment(ref _downloadEpoch);

            if (oldCts != null)
            {
                ThreadPool.UnsafeQueueUserWorkItem(static state =>
                {
                    try
                    {
                        ((CancellationTokenSource)state!).Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }, oldCts);

                DeferDisposeCancellationTokenSource(oldCts, DeferredEpochDisposeDelayMs);
            }

            return _downloadCts.Token;
        }
    }

    /// <summary>Initializes the first loading epoch.</summary>
    private void InitializeFirstEpoch()
    {
        lock (_epochLock)
        {
            _downloadCts = _lifetimeCts != null
                ? CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token)
                : new CancellationTokenSource();
            _downloadEpoch = 1;
        }
    }

    /// <summary>CancellationToken for the current loading epoch. Thread-safe.</summary>
    private CancellationToken CurrentDownloadToken
    {
        get
        {
            lock (_epochLock)
                return _downloadCts?.Token ?? CancellationToken.None;
        }
    }

    /// <summary>Instantly cancels active stream reads without disposing the source.</summary>
    public void CancelActiveReads() => _readStream?.CancelActiveReads();

    // --- Dispose ---

    /// <summary>Common dispose preamble: unblocking gates, canceling epoch + lifetime.</summary>
    private void BeginDispose()
    {
        // Stop decoder reads before waiting for their ownership of the parser and cache lease.
        _readStream?.Dispose();
        _suspendGate.Set();
        _playbackGate.Set();

        lock (_continuationLock)
        {
            var tcs = _continuationUrlTcs;
            _continuationUrlTcs = null;
            tcs?.TrySetResult(null);
        }

        CancellationTokenSource? downloadCtsToDispose;

        lock (_epochLock)
        {
            downloadCtsToDispose = _downloadCts;
            _downloadCts = null;
        }

        if (downloadCtsToDispose != null)
        {
            try
            {
                downloadCtsToDispose.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            DeferDisposeCancellationTokenSource(downloadCtsToDispose, DeferredEpochDisposeDelayMs);
        }

        try
        {
            _lifetimeCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Common dispose epilogue: releasing all resources.</summary>
    private void DisposeSharedResources()
    {
        try
        {
            _lifetimeCts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        _ramCache.DisposeAll();

        try
        {
            _refreshLock.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        _suspendGate.Set();
        _playbackGate.Set();
    }

    private void FinishDispose()
    {
        try
        {
            try
            {
                try { _parser?.Dispose(); }
                finally { DisposeSharedResources(); }
            }
            finally
            {
                if (_leaseAcquired) _cacheManager.ReleaseLease(_cacheKey);
            }
            _cleanupComplete.TrySetResult();
        }
        catch (Exception ex)
        {
            Log.Error($"[CachingSource] Final cleanup failed: {ex.Message}");
            _cleanupComplete.TrySetException(ex);
            _ = _cleanupComplete.Task.Exception; // Synchronous disposal may have no waiter.
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_epochLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try { BeginDispose(); }
        finally { _resourceUsers.Close(FinishDispose); }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        Dispose();
        try
        {
            await _cleanupComplete.Task.WaitAsync(TimeSpan.FromMilliseconds(DisposeDrainWaitMs)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Do not hold the playback pipeline hostage to slow I/O. The last owner still performs cleanup.
        }
    }
}
