using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using LMP.Core.Audio.Backends;
using LMP.Core.Audio.Helpers;
using LMP.Core.Audio.Interfaces;
using LMP.Core.Audio.Sources;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

/// <summary>Deterministic resource-ownership failures, using a local dummy thread and synthetic fixtures only.</summary>
public static class AudioLifecycleRegressionTests
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_playbackThread")]
    private static extern ref Thread? RenderThread(WinAudioBackend backend);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "StopPlaybackThread")]
    private static extern void StopRenderThread(WinAudioBackend backend);

    [TestMethod(TestCategory.Unit, "Audio lifetime: a timed-out render owner is retained", Group = TestGroups.Audio)]
    [SupportedOSPlatform("windows")]
    public static Task TestTimedOutRenderOwnerAsync()
    {
        if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
        using var backend = new WinAudioBackend();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var owner = new Thread(() =>
        {
            entered.Set();
            release.Wait();
        }) { IsBackground = true };
        RenderThread(backend) = owner;
        owner.Start();
        try
        {
            TestAssert.True(entered.Wait(TimeSpan.FromSeconds(2)), "Dummy owner did not start");
            try { StopRenderThread(backend); }
            catch (TimeoutException) { }
            TestAssert.True(ReferenceEquals(owner, RenderThread(backend)),
                "Stop discarded a live render owner after Join timed out");
        }
        finally
        {
            release.Set();
            TestAssert.True(owner.Join(TimeSpan.FromSeconds(2)), "Fixture owner did not exit");
        }
        StopRenderThread(backend);
        TestAssert.True(RenderThread(backend) is null, "Stopped owner remains registered");
        return Task.CompletedTask;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "StartPlaybackThreadAndWaitInit")]
    private static extern void StartRenderThread(WinAudioBackend backend,
        Action<TaskCompletionSource<Exception?>> body, int timeoutMs);

    [TestMethod(TestCategory.Unit, "Audio lifetime: startup handshake is bounded and retains its single owner", Group = TestGroups.Audio)]
    [SupportedOSPlatform("windows")]
    public static Task TestRenderStartupTimeoutAsync()
    {
        if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
        using var backend = new WinAudioBackend();
        using var release = new ManualResetEventSlim();
        int successorStarts = 0;
        try
        {
            try
            {
                StartRenderThread(backend, ready =>
                {
                    release.Wait();
                    ready.TrySetResult(null);
                }, 50);
                TestAssert.Fail("Unsignalled readiness did not time out");
            }
            catch (TimeoutException) { }
            var owner = RenderThread(backend);
            TestAssert.True(owner is { IsAlive: true }, "Timed-out initialization lost its owner");
            try
            {
                StartRenderThread(backend, ready =>
                {
                    Interlocked.Increment(ref successorStarts);
                    ready.TrySetResult(null);
                }, 100);
                TestAssert.Fail("Restart admitted while the old render owner was live");
            }
            catch (InvalidOperationException) { }
            TestAssert.Equal(0, successorStarts);
            TestAssert.True(ReferenceEquals(owner, RenderThread(backend)));
        }
        finally
        {
            release.Set();
            StopRenderThread(backend);
        }
        StartRenderThread(backend, ready =>
        {
            Interlocked.Increment(ref successorStarts);
            ready.TrySetResult(null);
        }, 2000);
        StopRenderThread(backend);
        TestAssert.Equal(1, successorStarts);
        return Task.CompletedTask;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_parser")]
    private static extern ref IContainerParser? Parser(LocalFileSource source);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_fileStream")]
    private static extern ref FileStream? Stream(LocalFileSource source);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_leaseAcquired")]
    private static extern ref bool OwnsLease(LocalFileSource source);

    [TestMethod(TestCategory.Unit, "Audio lifetime: throwing local parser cannot leak file and cache lease", Group = TestGroups.Audio)]
    public static async Task TestLocalCleanupFailureAsync()
    {
        using var temp = new StreamRefreshResilienceTests.TempCacheManager();
        const string key = "test-audio-lifetime";
        const string fakeUrl = "";
        _ = temp.Manager.CreateOrUpdate(key, "test-track", fakeUrl, 4,
            AudioFormat.Mp4, AudioCodec.Aac, 128, 4096);
        string path = Path.GetTempFileName();
        try
        {
            using var source = new LocalFileSource(path, cacheManager: temp.Manager, cacheKey: key);
            using var stream = File.OpenRead(path);
            Stream(source) = stream;
            Parser(source) = new ThrowingParser();
            temp.Manager.AcquireLease(key);
            OwnsLease(source) = true;
            try
            {
                try { await source.DisposeAsync().ConfigureAwait(false); TestAssert.Fail("Fixture parser fault was lost"); }
                catch (InvalidOperationException ex) when (ex.Message == "fixture parser dispose") { }
                TestAssert.False(stream.CanRead, "Parser fault prevented file close");
                temp.Manager.RemoveMismatchedStream(key, fakeUrl, 8);
            }
            finally
            {
                if (OwnsLease(source))
                    temp.Manager.ReleaseLease(key);
            }
        }
        finally { File.Delete(path); }
    }

    [TestMethod(TestCategory.Unit, "Audio lifetime: throwing source cannot prevent decoder and ring cleanup", Group = TestGroups.Audio)]
    public static async Task TestPipelineCleanupFailureAsync()
    {
        using var backend = new NullAudioBackend();
        var source = new BlockingAudioSource(48000, 2) { DisposeFailure = new InvalidOperationException("fixture source dispose") };
        var decoder = new ConstantDecoder(48000, 2, 960, 960, 0.1f);
        using var ring = new LockFreeRingBuffer<float>(4096, 2);
        var pipeline = AudioPipelineTestHarness.Create(source, decoder, backend, ring);
        try { await pipeline.DisposeAsync().ConfigureAwait(false); TestAssert.Fail("Fixture source fault was lost"); }
        catch (InvalidOperationException ex) when (ex.Message == "fixture source dispose") { }
        TestAssert.True(decoder.Disposed, "Source fault prevented decoder close");
        TestAssert.Equal(0, ring.Write(new float[2]), "Source fault prevented ring release");
    }

    [TestMethod(TestCategory.Unit, "Audio lifetime: decoder disposal failure cannot leak owned buffers", Group = TestGroups.Audio)]
    public static async Task TestDecoderCleanupFailureAsync()
    {
        using var backend = new NullAudioBackend();
        var source = new BlockingAudioSource(48000, 2);
        var decoder = new ConstantDecoder(48000, 2, 960, 960, 0.1f)
        {
            DisposeFailure = new InvalidOperationException("fixture decoder dispose")
        };
        using var ring = new LockFreeRingBuffer<float>(4096, 2);
        var pipeline = AudioPipelineTestHarness.Create(source, decoder, backend, ring);
        try { await pipeline.DisposeAsync().ConfigureAwait(false); TestAssert.Fail("Fixture decoder fault was lost"); }
        catch (InvalidOperationException ex) when (ex.Message == "fixture decoder dispose") { }
        TestAssert.Equal(0, ring.Write(new float[2]), "Decoder fault prevented ring release");
    }

    private sealed class ThrowingParser : IContainerParser
    {
        public long DurationMs => 0;
        public AudioCodec Codec => AudioCodec.Aac;
        public byte[]? DecoderConfig => null;
        public int SampleRate => 48000;
        public int Channels => 2;
        public ValueTask<bool> ParseHeadersAsync(CancellationToken ct = default) => ValueTask.FromResult(true);
        public ValueTask<AudioFrame?> ReadNextFrameAsync(CancellationToken ct = default) => ValueTask.FromResult<AudioFrame?>(null);
        public (long BytePosition, long TimestampMs)? FindSeekPosition(long targetMs) => null;
        public void Reset() { }
        public void RequireResync() { }
        public void Dispose() => throw new InvalidOperationException("fixture parser dispose");
        public ValueTask DisposeAsync() => ValueTask.FromException(new InvalidOperationException("fixture parser dispose"));
    }
}