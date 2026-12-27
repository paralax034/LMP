using System.Net;
using LMP.Core.Youtube.Bridge.Common;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

/// <summary>Offline ownership checks with no native handles, remote services, or user data.</summary>
public static class RequestOwnershipTests
{
    [TestMethod(TestCategory.Unit, "Resource ownership: metadata without script fails before preprocessing", Group = TestGroups.System)]
    public static Task TestMissingScriptCacheAsync()
    {
        // Model metadata-only cache state without creating or touching the actual player cache.
        var metadata = new PlayerContext("offline-metadata", string.Empty, preprocessedJs: null, sts: "synthetic");
        int invocations = 0;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                _ = metadata.GetOrPrepareScript(() =>
                {
                    invocations++;
                    throw new InvalidOperationException("Unexpected parser invocation");
                });
                TestAssert.Fail("Incomplete cache was accepted");
            }
            catch (InvalidOperationException ex)
            {
                TestAssert.True(ex.Message.Contains("script source is unavailable", StringComparison.Ordinal));
            }
        }
        TestAssert.Equal(0, invocations);
        var cachedText = new PlayerContext("offline-text", string.Empty, preprocessedJs: "synthetic-text", sts: "synthetic");
        TestAssert.Equal("synthetic-text", cachedText.GetOrPrepareScript(() => throw new InvalidOperationException()));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Resource ownership: discarded HTTP response is disposed", Group = TestGroups.Network)]
    public static async Task TestDiscardedResponseAsync()
    {
        using var rejected = new TrackingContent();
        using var accepted = new TrackingContent();
        using var payload = new TrackingContent();
        using var transport = new ScriptedHandler(call => new HttpResponseMessage(
            call == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK)
        {
            Content = call == 1 ? rejected : accepted
        });
        using var inner = new HttpClient(transport);
        using var client = new HttpClient(new YoutubeHttpHandler(inner, null));
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://offline.invalid/metadata") { Content = payload };
        payload.Headers.TryAddWithoutValidation("X-Test-Payload", "fixed");
        transport.CheckBody = true;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        TestAssert.Equal(2, transport.Calls);
        TestAssert.Equal(2, transport.SeenBodies.Count);
        foreach (var sentBody in transport.SeenBodies)
        {
            try
            {
                await sentBody.ReadAsStreamAsync().ConfigureAwait(false);
                TestAssert.True(false, "Temporary request body survived its attempt");
            }
            catch (ObjectDisposedException) { }
        }
        TestAssert.True(rejected.WasDisposed, "Discarded response was not disposed");
        TestAssert.False(payload.WasDisposed, "The caller owns the original request body");
        TestAssert.False(accepted.WasDisposed, "The caller owns the returned response");
        TestAssert.Equal(1, payload.Reads, "A single-use request body must be buffered only once");
        response.Dispose();
        TestAssert.True(accepted.WasDisposed);
    }

    [TestMethod(TestCategory.Unit, "Resource ownership: cancelled HTTP backoff releases response", Group = TestGroups.Network)]
    public static async Task TestCancelledBackoffAsync()
    {
        using var body = new TrackingContent();
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var transport = new ScriptedHandler(_ =>
        {
            entered.SetResult();
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = body };
        });
        using var inner = new HttpClient(transport);
        using var client = new HttpClient(new YoutubeHttpHandler(inner, null));
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://offline.invalid/list");
        var sending = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        await cancel.CancelAsync().ConfigureAwait(false);
        try
        {
            using var unexpected = await sending.ConfigureAwait(false);
            TestAssert.True(false, "Cancelled request returned a response");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        TestAssert.Equal(1, transport.Calls);
        TestAssert.True(body.WasDisposed, "Cancellation during backoff orphaned the response");
    }

    [TestMethod(TestCategory.Unit, "Resource ownership: shutdown drains pending initializer", Group = TestGroups.System)]
    public static async Task TestDeferredInitializerCleanupAsync()
    {
        var pending = new PausedInitializer();
        using var service = new JsDecryptionService(pending);
        using var cancel = new CancellationTokenSource();
        var init = service.EnsureInitializedAsync(cancel.Token).AsTask();
        await pending.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var queued = service.EnsureInitializedAsync().AsTask();
        service.Dispose();
        await cancel.CancelAsync().ConfigureAwait(false);
        try
        {
            await init.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            TestAssert.True(false, "Cancelled initialization returned success");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        try
        {
            await queued.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            TestAssert.True(false, "Queued initialization entered a closed service");
        }
        catch (ObjectDisposedException) { }
        TestAssert.Equal(1, pending.Calls);
        TestAssert.False(service.IsInitialized);
    }

    [TestMethod(TestCategory.Unit, "Resource ownership: exactly one cleanup after the last operation", Group = TestGroups.System)]
    public static Task TestLifetimeClosesOnceAsync()
    {
        var scope = new OperationLifetime();
        int releases = 0;
        TestAssert.True(scope.TryEnter());
        TestAssert.True(scope.TryEnter());
        scope.Close(() => releases++);
        scope.Close(() => releases++);
        TestAssert.False(scope.TryEnter());
        scope.Exit();
        TestAssert.Equal(0, releases);
        scope.Exit();
        TestAssert.Equal(1, releases);
        scope.Close(() => releases++);
        TestAssert.Equal(1, releases);
        return Task.CompletedTask;
    }

    internal sealed class TrackingContent : HttpContent
    {
        public int Reads { get; private set; }
        public bool WasDisposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            Reads++;
            stream.WriteByte(42);
            return Task.CompletedTask;
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 1;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            WasDisposed |= disposing;
            base.Dispose(disposing);
        }
    }

    private sealed class ScriptedHandler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public bool CheckBody { get; set; }
        public List<HttpContent> SeenBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (CheckBody)
            {
                var content = request.Content!;
                var bytes = await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                TestAssert.Equal(1, bytes.Length);
                TestAssert.Equal((byte)42, bytes[0]);
                TestAssert.True(content.Headers.TryGetValues("X-Test-Payload", out var headers)
                    && headers.Contains("fixed"));
                SeenBodies.Add(content);
            }
            return respond(++Calls);
        }
    }

    private sealed class PausedInitializer() : PlayerContextManager(static () => throw new InvalidOperationException("No network"))
    {
        public int Calls { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<PlayerContext> GetOrLoadAsync(CancellationToken ct = default)
        {
            Calls++;
            Entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            throw new InvalidOperationException("Test initializer was not cancelled");
        }
    }
}
