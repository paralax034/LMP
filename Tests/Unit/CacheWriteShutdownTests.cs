using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using LMP.Core.Audio.Cache;
using LMP.Core.Audio.Interfaces;
using LMP.Core.Audio.Sources;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

/// <summary>Holds the real per-file write gate instead of relying on filesystem timing.</summary>
public static class CacheWriteShutdownTests
{
    [TestMethod(TestCategory.Unit, "Cache write lifetime: held write retains lease; late write rejected", Group = TestGroups.Storage)]
    public static async Task TestBlockedWriteLeaseAsync()
    {
        using var temp = new StreamRefreshResilienceTests.TempCacheManager();
        const string key = "test-lease";
        const string url = "https://offline.invalid/fake";
        var entry = temp.Manager.CreateOrUpdate(key, "test-lease-track", url, 4096,
            AudioFormat.Mp4, AudioCodec.Aac, 128, 4096);
        using var source = new CachingStreamSource(key, "test-lease-track", url, 4096,
            AudioFormat.Mp4, AudioCodec.Aac, 128, temp.Manager, new StreamingConfig());
        temp.Manager.AcquireLease(key);
        LeaseAcquired(source) = true;
        var gate = FileLocks(temp.Manager).GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        var writing = WriteAsync(source, 0);
        bool protectedDuringWrite = false;
        Task replacement = Task.CompletedTask;
        try
        {
            TestAssert.False(writing.IsCompleted, "Fixture must pause before the actual write");
            source.Dispose();
            await source.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            using var cancel = new CancellationTokenSource();
            var cancelled = temp.Manager.RemoveMismatchedStreamWhenIdleAsync(key, url, 8192, cancel.Token).AsTask();
            TestAssert.False(cancelled.IsCompleted, "Conflicting replacement did not wait for the real owner");
            await cancel.CancelAsync().ConfigureAwait(false);
            try
            {
                await cancelled.ConfigureAwait(false);
                TestAssert.True(false, "Cancelled replacement completed");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            replacement = temp.Manager.RemoveMismatchedStreamWhenIdleAsync(key, url, 8192, CancellationToken.None).AsTask();
            TestAssert.False(replacement.IsCompleted);
            await WriteAsync(source, 32).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            try { temp.Manager.RemoveMismatchedStream(key, url, 8192); }
            catch (IOException) { protectedDuringWrite = true; }
        }
        finally
        {
            gate.Release();
            await writing.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        await source.DisposeAsync().ConfigureAwait(false);
        await replacement.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        TestAssert.True(protectedDuringWrite, "Source released its lease while a disk write was pending");
        TestAssert.Equal(16L, entry.DownloadedBytes);
        await WriteAsync(source, 32).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        TestAssert.Equal(16L, entry.DownloadedBytes, "Disposed source admitted another write");
        temp.Manager.RemoveMismatchedStream(key, url, 8192);
    }

    [TestMethod(TestCategory.Unit, "Cache write lifetime: disposal while source is initializing", Group = TestGroups.Storage)]
    public static async Task TestDisposeDuringInitializationAsync()
    {
        using var temp = new StreamRefreshResilienceTests.TempCacheManager();
        using var handler = new PausedHandler();
        using var client = new HttpClient(handler);
        const string key = "test-initializer";
        const string url = "https://offline.invalid/hold";
        using var source = new CachingStreamSource(key, "test-init-track", url, 4096,
            AudioFormat.Mp4, AudioCodec.Aac, 128, temp.Manager, new StreamingConfig(), httpClient: client);
        var initializing = source.InitializeAsync().AsTask();
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        try
        {
            await source.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            TestAssert.False(initializing.IsCompleted, "Fixture must still hold the initializer");
            TestAssert.False(await source.InitializeAsync().ConfigureAwait(false), "A closed source reopened");
            bool retained = false;
            try { temp.Manager.RemoveMismatchedStream(key, url, 8192); }
            catch (IOException) { retained = true; }
            TestAssert.True(retained, "Stalled initializer lost its source lease");
        }
        finally
        {
            handler.Resume.TrySetResult();
            try { TestAssert.False(await initializing.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false)); }
            catch (OperationCanceledException) { }
        }
        await source.DisposeAsync().ConfigureAwait(false);
        temp.Manager.RemoveMismatchedStream(key, url, 8192);
    }

    [TestMethod(TestCategory.Unit, "Cache write lifetime: disposal cancels a decoder with no caller token", Group = TestGroups.Storage)]
    public static async Task TestDisposeDuringFrameReadAsync()
    {
        using var temp = new StreamRefreshResilienceTests.TempCacheManager();
        using var handler = new PausedHandler(observeCancellation: true);
        using var client = new HttpClient(handler);
        const string key = "test-live-read";
        const string url = "https://offline.invalid/hold-read";
        _ = temp.Manager.CreateOrUpdate(key, "test-reader", url, 4096, AudioFormat.Mp4, AudioCodec.Aac, 128, 4096);
        using var source = new CachingStreamSource(key, "test-reader", url, 4096,
            AudioFormat.Mp4, AudioCodec.Aac, 128, temp.Manager, new StreamingConfig(), httpClient: client);
        temp.Manager.AcquireLease(key);
        LeaseAcquired(source) = true;
        var stream = ReadStream(source) = new CachingStreamSource.AsyncCachingReadStream(source);
        Parser(source) = new ReadingParser(stream);
        Initialized(source) = true;
        var reading = source.ReadFrameAsync(CancellationToken.None).AsTask();
        try
        {
            await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            source.Dispose();
            try
            {
                _ = await reading.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                TestAssert.Fail("The decoder must not receive false EOF on shutdown");
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            await source.DisposeAsync().ConfigureAwait(false);
            temp.Manager.RemoveMismatchedStream(key, url, 8192);
            try
            {
                _ = await source.ReadAtAsync(0, new byte[1], CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                TestAssert.Fail("A disposed source admitted a direct read");
            }
            catch (ObjectDisposedException) { }
        }
        finally { handler.Resume.TrySetResult(); }
    }

    [TestMethod(TestCategory.Unit, "Cache write lifetime: disposal while resuming freshness check", Group = TestGroups.Storage)]
    public static async Task TestDisposeDuringFreshnessCheckAsync()
    {
        using var temp = new StreamRefreshResilienceTests.TempCacheManager();
        const string key = "test-resume-freshness";
        const string url = "https://offline.invalid/resource?expire=1";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = temp.Manager.CreateOrUpdate(key, "test-resume", url, 4096, AudioFormat.Mp4, AudioCodec.Aac, 128, 4096);
        using var source = new CachingStreamSource(key, "test-resume", url, 4096,
            AudioFormat.Mp4, AudioCodec.Aac, 128, temp.Manager, new StreamingConfig(),
            urlProvider: (_, _) =>
            {
                entered.TrySetResult();
                return new ValueTask<string?>(resume.Task);
            });
        temp.Manager.AcquireLease(key);
        LeaseAcquired(source) = true;
        var refreshing = source.EnsureStreamFreshnessAsync(CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            await source.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            TestAssert.False(CleanupComplete(source).Task.IsCompleted, "Freshness check lost ownership before its provider returned");
            bool retained = false;
            try { temp.Manager.RemoveMismatchedStream(key, url, 8192); }
            catch (IOException) { retained = true; }
            TestAssert.True(retained);
            await source.EnsureStreamFreshnessAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        finally
        {
            resume.TrySetResult(null);
            await refreshing.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        await CleanupComplete(source).Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        temp.Manager.RemoveMismatchedStream(key, url, 8192);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_cleanupComplete")]
    private static extern ref TaskCompletionSource CleanupComplete(CachingStreamSource source);

    private sealed class ReadingParser(Stream stream) : IContainerParser
    {
        public long DurationMs => 0;
        public AudioCodec Codec => AudioCodec.Aac;
        public byte[]? DecoderConfig => null;
        public int SampleRate => 0;
        public int Channels => 0;
        public async ValueTask<AudioFrame?> ReadNextFrameAsync(CancellationToken ct = default)
        {
            _ = await stream.ReadAsync(new byte[8], ct).ConfigureAwait(false);
            return null;
        }
        public ValueTask<bool> ParseHeadersAsync(CancellationToken ct = default) => ValueTask.FromResult(true);
        public (long BytePosition, long TimestampMs)? FindSeekPosition(long targetMs) => null;
        public void Reset() { }
        public void RequireResync() { }
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_readStream")]
    private static extern ref CachingStreamSource.AsyncCachingReadStream? ReadStream(CachingStreamSource source);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_parser")]
    private static extern ref IContainerParser? Parser(CachingStreamSource source);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_initialized")]
    private static extern ref bool Initialized(CachingStreamSource source);

    private sealed class PausedHandler(bool observeCancellation = false) : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Resume.Task.WaitAsync(observeCancellation ? ct : CancellationToken.None).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        }
    }

    private static Task WriteAsync(CachingStreamSource source, long offset)
    {
        using var block = new CachingStreamSource.RamRangeBlock(offset, ArrayPool<byte>.Shared.Rent(16), 16);
        TestAssert.True(block.TryRetainForDiskWrite(16, out var bytes));
        return WriteTrackedAsync(source, offset, block, bytes);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_fileLocks")]
    private static extern ref ConcurrentDictionary<string, SemaphoreSlim> FileLocks(AudioCacheManager manager);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_leaseAcquired")]
    private static extern ref bool LeaseAcquired(CachingStreamSource source);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "WriteToDiskTrackedAsync")]
    private static extern Task WriteTrackedAsync(CachingStreamSource source, long offset,
        CachingStreamSource.RamRangeBlock block, ReadOnlyMemory<byte> data);
}
