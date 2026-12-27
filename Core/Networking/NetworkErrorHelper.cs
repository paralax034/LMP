using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using LMP.Core.Audio.Helpers;
using LMP.Core.Youtube.Exceptions;

namespace LMP.Core.Networking;

/// <summary>
/// Helper for analyzing and classifying network and cancellation exceptions.
/// Shared between audio pipelines, HTTP handlers, and UI error orchestrators.
/// </summary>
public static class NetworkErrorHelper
{
    /// <summary>
    /// Returns only typed transport metadata, never arbitrary exception text (which may contain private data).
    /// </summary>
    public static string DescribeTransportFailure(Exception? exception)
    {
        if (exception is null) return "none";

        SocketException? socketEx = null;
        HttpRequestException? httpEx = null;
        IOException? ioEx = null;

        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case SocketException se:
                    socketEx = se;
                    break;
                case HttpRequestException he:
                    httpEx ??= he;
                    break;
                case IOException io:
                    ioEx ??= io;
                    break;
            }
        }

        if (socketEx is not null)
            return $"socket/{socketEx.SocketErrorCode} ({(int)socketEx.SocketErrorCode})";
        if (httpEx is { StatusCode: { } status })
            return $"http/{(int)status}";
        if (IsTimeoutFailure(exception))
            return "timeout";
        if (IsSslOrTlsHandshakeFailure(exception))
            return "tls/handshake";
        if (httpEx is not null)
            return $"http/{httpEx.HttpRequestError}";
        if (ioEx is not null)
            return $"io/{ioEx.GetType().Name}";

        return exception.GetType().Name;
    }

    /// <summary>Recognizes explicit timeout evidence without guessing from exception messages.</summary>
    internal static bool IsTimeoutFailure(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is YoutubeNetworkException typed)
            {
                if (typed.IsTimeout) return true;
            }
            else if (current is TimeoutException
                or SocketException { SocketErrorCode: SocketError.TimedOut }
                or WebException { Status: WebExceptionStatus.Timeout })
            {
                return true;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                    if (IsTimeoutFailure(inner)) return true;

                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Checks for token-backed cancellation without misclassifying an explicit timeout.
    /// The caller token, when known, should be checked separately.
    /// </summary>
    public static bool IsCancellationLike(Exception? exception) =>
        CancellationHelper.IsUserCancellation(exception);

    /// <summary>
    /// Checks for an actual TLS/SSL failure reported by a typed exception.
    /// A generic timeout, reset, or connection refusal does not establish a handshake failure.
    /// </summary>
    public static bool IsSslOrTlsHandshakeFailure(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is YoutubeNetworkException typed)
                return typed.IsSslFailure;

            if (current is AuthenticationException
                or HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
                or WebException { Status: WebExceptionStatus.SecureChannelFailure or WebExceptionStatus.TrustFailure })
            {
                return true;
            }

            if (current is TimeoutException
                or SocketException { SocketErrorCode: SocketError.TimedOut }
                or WebException { Status: WebExceptionStatus.Timeout })
            {
                return false;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                    if (IsSslOrTlsHandshakeFailure(inner)) return true;

                return false;
            }
        }

        return false;
    }
}
