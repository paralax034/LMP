using System.Runtime.CompilerServices;
using LMP.Core.Audio.Parsers;
using LMP.Core.Audio.Sources;
using LMP.Core.Exceptions;
using LMP.Core.Youtube.Exceptions;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

/// <summary>
/// Offline regression tests for circuit breaker exponential half-open backoff,
/// parser fatal error propagation, and error orchestrator deduplication unwrapping.
/// </summary>
public static class ErrorResilienceTests
{
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "OnSourceNetworkFailure")]
    private static extern void CallOnSourceNetworkFailure(CachingStreamSource source);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "OnSourceNetworkSuccess")]
    private static extern void CallOnSourceNetworkSuccess(CachingStreamSource source);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "IsSourceCircuitBreakerOpen")]
    private static extern bool CallIsSourceCircuitBreakerOpen(CachingStreamSource source, out int remainingMs);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "TryAcquireCircuitBreakerGate")]
    private static extern bool CallTryAcquireCircuitBreakerGate(
        CachingStreamSource source, out int remainingMs, out bool isHalfOpenProbe);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ReleaseUnresolvedHalfOpenProbe")]
    private static extern void CallReleaseUnresolvedHalfOpenProbe(CachingStreamSource source);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_circuitBreakerLock")]
    private static extern ref Lock CircuitBreakerLockField(CachingStreamSource source);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_circuitBreakerBackoffMs")]
    private static extern ref int CircuitBreakerBackoffMsField(CachingStreamSource source);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_circuitBreakerOpenedAtTick")]
    private static extern ref long CircuitBreakerOpenedAtTickField(CachingStreamSource source);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_trackId")]
    private static extern ref string TrackIdField(CachingStreamSource source);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "UnwrapException")]
    private static extern Exception CallUnwrapException(PlaybackErrorOrchestrator? instance, Exception ex);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_recentlyShownErrors")]
    private static extern ref Dictionary<string, long> RecentlyShownErrorsField(PlaybackErrorOrchestrator instance);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GetErrorDeduplicationKey")]
    private static extern string CallGetErrorDeduplicationKey(PlaybackErrorOrchestrator? instance, Exception ex);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ShouldDispatchError")]
    private static extern bool CallShouldDispatchError(
        LMP.Core.Playback.PlaybackEngine? instance,
        int currentSession,
        int errorSession,
        string? currentTrackId,
        string? errorTrackId);

    [TestMethod(TestCategory.Unit, "CircuitBreaker: half-open failures double backoff and enforce single probe", Group = TestGroups.Network)]
    public static Task TestCircuitBreakerHalfOpenBackoffAndSingleProbeAsync()
    {
        var src = (CachingStreamSource)RuntimeHelpers.GetUninitializedObject(typeof(CachingStreamSource));
        CircuitBreakerLockField(src) = new Lock();
        TrackIdField(src) = "cb_test";

        // Open breaker at 15 consecutive failures -> initial 2000ms.
        for (int i = 0; i < 15; i++)
            CallOnSourceNetworkFailure(src);

        TestAssert.Equal(2000, CircuitBreakerBackoffMsField(src), "Initial open backoff should be 2000ms");

        int[] expected = [4000, 8000, 16000, 30000, 30000];
        foreach (int exp in expected)
        {
            // Expire backoff window.
            CircuitBreakerOpenedAtTickField(src) = Environment.TickCount64 - 60_000;

            // Read-only check must NOT consume half-open slot.
            TestAssert.False(CallIsSourceCircuitBreakerOpen(src, out _), "Expired breaker should appear ready to probe");

            // First caller acquires the single half-open probe slot.
            TestAssert.True(CallTryAcquireCircuitBreakerGate(src, out _, out bool isProbe), "First probe must enter");
            TestAssert.True(isProbe, "First entry after expiry must be marked half-open probe");

            // Second concurrent caller must be blocked while probe is in flight.
            TestAssert.False(CallTryAcquireCircuitBreakerGate(src, out _, out bool isProbe2), "Second concurrent probe must be blocked");
            TestAssert.False(isProbe2);
            TestAssert.True(CallIsSourceCircuitBreakerOpen(src, out _), "In-flight half-open probe must report open to others");

            // Probe fails -> backoff doubles and caps at 30_000ms.
            CallOnSourceNetworkFailure(src);
            TestAssert.Equal(exp, CircuitBreakerBackoffMsField(src), $"Expected backoff {exp}ms after half-open failure");
        }

        // ReleaseUnresolvedHalfOpenProbe allows a fresh probe without resetting backoff.
        CircuitBreakerOpenedAtTickField(src) = Environment.TickCount64 - 60_000;
        TestAssert.True(CallTryAcquireCircuitBreakerGate(src, out _, out bool p1));
        TestAssert.True(p1);
        CallReleaseUnresolvedHalfOpenProbe(src);
        TestAssert.Equal(30000, CircuitBreakerBackoffMsField(src), "Releasing unresolved probe must preserve backoff");
        TestAssert.True(CallTryAcquireCircuitBreakerGate(src, out _, out bool p2));
        TestAssert.True(p2, "Released slot must allow a subsequent probe");

        // Success resets breaker completely.
        CallOnSourceNetworkSuccess(src);
        TestAssert.Equal(0, CircuitBreakerBackoffMsField(src), "Success must reset backoff to 0");
        TestAssert.False(CallIsSourceCircuitBreakerOpen(src, out _));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Mp4ContainerParser: propagates fatal stream exceptions instead of returning false", Group = TestGroups.Audio)]
    public static async Task TestMp4ParserPropagatesFatalExceptionsAsync()
    {
        var fatal = new ChunkDownloadFatalException(
            "403 budget exhausted", -1, 3, ChunkDownloadFailureReason.Forbidden403, "yt_test", 403);
        using var stream = new ThrowingReadStream(fatal);
        using var parser = new Mp4ContainerParser(stream);

        bool threwFatal = false;
        try
        {
            await parser.ParseHeadersAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ChunkDownloadFatalException)
        {
            threwFatal = true;
        }
        TestAssert.True(threwFatal, "Mp4ContainerParser.ParseHeadersAsync swallowed ChunkDownloadFatalException");

        var unplayable = new VideoUnplayableException("test123", "removed");
        using var stream2 = new ThrowingReadStream(unplayable);
        using var parser2 = new Mp4ContainerParser(stream2);

        bool threwUnplayable = false;
        try
        {
            await parser2.ParseHeadersAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (VideoUnplayableException)
        {
            threwUnplayable = true;
        }
        TestAssert.True(threwUnplayable, "Mp4ContainerParser.ParseHeadersAsync swallowed VideoUnplayableException");
    }

    [TestMethod(TestCategory.Unit, "WebMParser: propagates fatal stream exceptions instead of returning false", Group = TestGroups.Audio)]
    public static async Task TestWebMParserPropagatesFatalExceptionsAsync()
    {
        var fatal = new ChunkDownloadFatalException(
            "403 budget exhausted", -1, 3, ChunkDownloadFailureReason.Forbidden403, "yt_test", 403);
        using var stream = new ThrowingReadStream(fatal);
        using var parser = new WebMParser(stream);

        bool threwFatal = false;
        try
        {
            await parser.ParseHeadersAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ChunkDownloadFatalException)
        {
            threwFatal = true;
        }
        TestAssert.True(threwFatal, "WebMParser.ParseHeadersAsync swallowed ChunkDownloadFatalException");
    }

    [TestMethod(TestCategory.Unit, "PlaybackErrorOrchestrator: unwraps AudioSourceException without masking deeper fatal exception", Group = TestGroups.System)]
    public static Task TestErrorOrchestratorUnwrapsAudioSourceExceptionAsync()
    {
        const string msg = "Failed to initialize audio source: container parsing returned false";
        var plainSource = new AudioSourceException(msg);
        var wrappedPlain = new AudioException(msg, plainSource);

        var u1 = CallUnwrapException(null, wrappedPlain);
        var u2 = CallUnwrapException(null, plainSource);
        TestAssert.Equal(typeof(AudioSourceException), u1.GetType());
        TestAssert.Equal(
            CallGetErrorDeduplicationKey(null, u1),
            CallGetErrorDeduplicationKey(null, u2),
            "Wrapped AudioException(AudioSourceException) must deduplicate with direct AudioSourceException");

        var fatal = new ChunkDownloadFatalException(
            "403 exhausted", -1, 3, ChunkDownloadFailureReason.Forbidden403, "yt_mid", 403);
        var wrappedDeep = new AudioException(msg, new AudioSourceException(msg, fatal));
        var uDeep = CallUnwrapException(null, wrappedDeep);
        TestAssert.Equal(
            typeof(ChunkDownloadFatalException),
            uDeep.GetType(),
            "AudioSourceException must not shadow a deeper ChunkDownloadFatalException");
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "PlaybackErrorOrchestrator: suppresses duplicate toast without suppressing recovery on next track", Group = TestGroups.System)]
    public static Task TestErrorOrchestratorCrossTrackRecoveryAndRaceAsync()
    {
        var orch = (PlaybackErrorOrchestrator)RuntimeHelpers.GetUninitializedObject(typeof(PlaybackErrorOrchestrator));
        RecentlyShownErrorsField(orch) = new Dictionary<string, long>();

        const string timeoutKey = "network_Timeout";

        // Scenario 1: Track A fails twice -> first runs notification + recovery; second suppresses both.
        var (dupA1, skipRecA1) = orch.ClassifyErrorDuplicates("yt_TRACK_A", timeoutKey);
        TestAssert.False(dupA1, "First Track A error must show notification");
        TestAssert.False(skipRecA1, "First Track A error must run recovery");

        var (dupA2, skipRecA2) = orch.ClassifyErrorDuplicates("yt_TRACK_A", timeoutKey);
        TestAssert.True(dupA2, "Second Track A error must suppress notification");
        TestAssert.True(skipRecA2, "Second Track A error must suppress duplicate recovery");

        // Scenario 2: Track B fails with the SAME non-track-scoped key within 10s ->
        // notification is suppressed (no spam), BUT recovery MUST still run for Track B.
        var (dupB1, skipRecB1) = orch.ClassifyErrorDuplicates("yt_TRACK_B", timeoutKey);
        TestAssert.True(dupB1, "Track B within 10s must suppress duplicate notification toast");
        TestAssert.False(skipRecB1, "Track B MUST still run recovery policy");

        var (dupB2, skipRecB2) = orch.ClassifyErrorDuplicates("yt_TRACK_B", timeoutKey);
        TestAssert.True(dupB2, "Second Track B error must suppress notification");
        TestAssert.True(skipRecB2, "Second Track B error must suppress duplicate recovery");

        // Scenario 3: 64 concurrent identical errors on Track C -> exactly 1 recovery runs.
        int recoveries = 0;
        Parallel.For(0, 64, _ =>
        {
            var (_, skipRec) = orch.ClassifyErrorDuplicates("yt_TRACK_C", "ssl_handshake_failure");
            if (!skipRec)
                Interlocked.Increment(ref recoveries);
        });
        TestAssert.Equal(1, recoveries, "Exactly one concurrent recovery must run for Track C");
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "PlaybackEngine: ShouldDispatchError rejects stale session or switched track", Group = TestGroups.System)]
    public static Task TestShouldDispatchErrorRejectsStaleErrorsAsync()
    {
        TestAssert.True(CallShouldDispatchError(null, 5, 5, "yt_A", "yt_A"), "Matching session and track must dispatch");
        TestAssert.False(CallShouldDispatchError(null, 6, 5, "yt_A", "yt_A"), "Stale session must be dropped");
        TestAssert.False(CallShouldDispatchError(null, 5, 5, "yt_B", "yt_A"), "Switched track must be dropped");
        TestAssert.True(CallShouldDispatchError(null, 5, 5, "yt_B", null), "Session-matched error without trackId must dispatch");
        TestAssert.False(CallShouldDispatchError(null, 6, 5, "yt_B", null), "Stale session error without trackId must be dropped");
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Bootstrap: test isolation redirects bootstrap.json and bypass cache folders", Group = TestGroups.Storage)]
    public static Task TestIsolatedPathsRedirectedAsync()
    {
        string? isoFolder = G.FilePath.IsolatedTestDatabaseFolder;
        if (isoFolder is null)
            return Task.CompletedTask;

        TestAssert.True(
            G.FilePath.Bootstrap.StartsWith(isoFolder, StringComparison.OrdinalIgnoreCase),
            $"Bootstrap path escaped test isolation: {G.FilePath.Bootstrap}");
        TestAssert.True(
            G.Folder.NTokenCache.StartsWith(isoFolder, StringComparison.OrdinalIgnoreCase),
            $"NTokenCache escaped test isolation: {G.Folder.NTokenCache}");
        TestAssert.True(
            G.Folder.SigCipherCache.StartsWith(isoFolder, StringComparison.OrdinalIgnoreCase),
            $"SigCipherCache escaped test isolation: {G.Folder.SigCipherCache}");
        return Task.CompletedTask;
    }

    private sealed class ThrowingReadStream(Exception ex) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => 1_000_000;
        public override long Position { get; set; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw ex;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromException<int>(ex);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.FromException<int>(ex);
        public override long Seek(long offset, SeekOrigin origin) => Position = offset;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) { }
    }
}
