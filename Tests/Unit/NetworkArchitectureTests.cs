using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using LMP.Core.Audio.Helpers;
using LMP.Core.Youtube.Exceptions;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

/// <summary>Deterministic local tests for network ownership and safe error semantics; no requests are sent.</summary>
public static class NetworkArchitectureTests
{
    [TestMethod(TestCategory.Unit, "Network architecture: publish a complete immutable client generation", Group = TestGroups.Network)]
    public static Task TestClientClusterPublicationAsync()
    {
        using var manager = new NetworkManager(null, InternetProfile.Medium, publishGlobals: false);
        var before = manager.CurrentClients;
        NetworkManager.ClientCluster? observed = null;
        manager.NetworkRebuilt += () => observed = manager.CurrentClients;

        manager.RebuildAll("offline cluster-publication fixture", force: true);
        var after = manager.CurrentClients;
        TestAssert.False(ReferenceEquals(before, after));
        TestAssert.True(ReferenceEquals(after, observed), "Notification must see the published generation");
        TestAssert.True(ReferenceEquals(after.Audio, manager.AudioClient));
        TestAssert.True(ReferenceEquals(after.Api, manager.ApiClient));
        TestAssert.True(ReferenceEquals(after.Image, manager.ImageClient));
        TestAssert.True(ReferenceEquals(after.Probe, manager.ProbeClient));
        TestAssert.True(ReferenceEquals(after.Update, manager.UpdateClient));

        HttpClient[] previous = [before.Audio, before.Api, before.Image, before.Probe, before.Update];
        HttpClient[] current = [after.Audio, after.Api, after.Image, after.Probe, after.Update];
        for (int i = 0; i < current.Length; i++)
        {
            TestAssert.False(ReferenceEquals(previous[i], current[i]));
            // No traffic: just verify that the old cluster's grace period remains in force.
            previous[i].CancelPendingRequests();
        }

        manager.Dispose();
        manager.RebuildAll("offline closed-cluster fixture", force: true);
        TestAssert.True(ReferenceEquals(after, manager.CurrentClients));
        foreach (var client in current)
        {
            bool disposed = false;
            try { client.CancelPendingRequests(); }
            catch (ObjectDisposedException) { disposed = true; }
            TestAssert.True(disposed, "Shutdown must release every current client");
        }
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Network errors: explicit timeout is not user cancellation or TLS failure", Group = TestGroups.Network)]
    public static Task TestTypedTimeoutAndCancellationAsync()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var timeout = new TaskCanceledException("Synthetic internal timeout",
            new TimeoutException("Synthetic timed deadline"), cancelled.Token);
        TestAssert.True(NetworkErrorHelper.IsTimeoutFailure(timeout));
        TestAssert.False(CancellationHelper.IsUserCancellation(timeout));
        TestAssert.False(NetworkErrorHelper.IsCancellationLike(timeout));
        TestAssert.False(NetworkErrorHelper.IsSslOrTlsHandshakeFailure(timeout));
        TestAssert.Equal("timeout", NetworkErrorHelper.DescribeTransportFailure(timeout));
        // Explicit caller cancellation still wins when the caller provides its own token.
        TestAssert.True(CancellationHelper.IsCancellationOrTokenCancelled(timeout, cancelled.Token));

        var userCancellation = new OperationCanceledException("Synthetic cancellation",
            new IOException("Synthetic abort"), cancelled.Token);
        TestAssert.True(CancellationHelper.IsUserCancellation(userCancellation));
        TestAssert.False(NetworkErrorHelper.IsTimeoutFailure(userCancellation));
        TestAssert.False(NetworkErrorHelper.IsSslOrTlsHandshakeFailure(userCancellation));

        TestAssert.True(NetworkErrorHelper.IsTimeoutFailure(new SocketException((int)SocketError.TimedOut)));
        TestAssert.False(NetworkErrorHelper.IsSslOrTlsHandshakeFailure(new TimeoutException()));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Network errors: TLS needs typed evidence, not transport failures or message keywords", Group = TestGroups.Network)]
    public static Task TestTypedTlsClassificationAsync()
    {
        var tls = new HttpRequestException("Synthetic secure transport failure",
            new AuthenticationException("Synthetic handshake abort"));
        TestAssert.True(NetworkErrorHelper.IsSslOrTlsHandshakeFailure(tls));
        TestAssert.True(NetworkErrorHelper.IsSslOrTlsHandshakeFailure(
            new HttpRequestException(HttpRequestError.SecureConnectionError, "Synthetic typed secure failure")));
        TestAssert.True(NetworkErrorHelper.IsSslOrTlsHandshakeFailure(
            new WebException("Synthetic trust failure", WebExceptionStatus.TrustFailure)));
        TestAssert.True(NetworkErrorHelper.IsSslOrTlsHandshakeFailure(
            new AggregateException(new IOException("Unrelated"), tls)));
        TestAssert.False(NetworkErrorHelper.IsSslOrTlsHandshakeFailure(
            new SocketException((int)SocketError.ConnectionReset)));
        TestAssert.False(NetworkErrorHelper.IsSslOrTlsHandshakeFailure(
            new SocketException((int)SocketError.ConnectionRefused)));
        TestAssert.False(NetworkErrorHelper.IsSslOrTlsHandshakeFailure(
            new IOException("SSL/TLS token or authentication words in a synthetic untyped message")));
        TestAssert.False(NetworkErrorHelper.IsSslOrTlsHandshakeFailure(
            new YoutubeNetworkException("Synthetic typed timeout", NetworkErrorType.Timeout, tls)));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Network diagnostics: never emit exception messages or private URL data", Group = TestGroups.Network)]
    public static Task TestTransportDiagnosticRedactionAsync()
    {
        const string privateData = "synthetic-private-value";
        var socket = new HttpRequestException(privateData, new SocketException((int)SocketError.ConnectionReset));
        var http = new HttpRequestException(privateData, null, HttpStatusCode.BadRequest);
        var tls = new HttpRequestException(privateData, new AuthenticationException(privateData));
        Exception[] errors =
        [
            new InvalidOperationException(privateData),
            new IOException("https://offline.invalid/path?secret=" + privateData),
            http, tls, socket, new TimeoutException(privateData),
            new HttpRequestException(HttpRequestError.NameResolutionError, privateData)
        ];

        foreach (var error in errors)
        {
            string diagnostic = NetworkErrorHelper.DescribeTransportFailure(error);
            TestAssert.False(diagnostic.Contains(privateData, StringComparison.Ordinal));
            TestAssert.False(diagnostic.Contains("offline.invalid", StringComparison.Ordinal));
        }

        TestAssert.Equal("http/400", NetworkErrorHelper.DescribeTransportFailure(http));
        TestAssert.Equal("tls/handshake", NetworkErrorHelper.DescribeTransportFailure(tls));
        TestAssert.True(NetworkErrorHelper.DescribeTransportFailure(socket).StartsWith("socket/ConnectionReset", StringComparison.Ordinal));
        return Task.CompletedTask;
    }
}
