using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LMP.Core.Youtube.Exceptions;
using LMP.Core.Youtube.Utils;

namespace LMP.Core.Youtube;

/// <summary>
/// Delegating HTTP request handler for YouTube API integration.
/// Configures authorization headers, cookies, and request contexts.
/// </summary>
internal partial class YoutubeHttpHandler(HttpClient http, CookieAuthService? authService, bool disposeClient = false)
    : ClientDelegatingHandler(http, disposeClient)
{
    public const string FallbackMusicClientVersion = "1.20261214.01.00";
    public const string FallbackWebClientVersion = "2.20260126.01.00";

    private static volatile string _musicClientVersion = FallbackMusicClientVersion;
    private static volatile string _webClientVersion = FallbackWebClientVersion;

    /// <summary>YouTube Music client version.</summary>
    public static string MusicClientVersion
    {
        get => _musicClientVersion;
        set => _musicClientVersion = string.IsNullOrWhiteSpace(value) ? FallbackMusicClientVersion : value;
    }

    /// <summary>YouTube Music client ID.</summary>
    public const string MusicClientName = "67";

    /// <summary>YouTube Web client ID.</summary>
    public const string WebClientName = "1";

    /// <summary>YouTube TVHTML5 client ID.</summary>
    public const string TvClientName = "7";

    /// <summary>YouTube TVHTML5 client version.</summary>
    public const string TvClientVersion = "5.20260707";

    /// <summary>API format version for the X-Goog-Api-Format-Version header.</summary>
    public const string ApiFormatVersion = "1";

    /// <summary>YouTube Web client version.</summary>
    public static string WebClientVersion
    {
        get => _webClientVersion;
        set => _webClientVersion = string.IsNullOrWhiteSpace(value) ? FallbackWebClientVersion : value;
    }

    /// <summary>Origin header for YouTube Music.</summary>
    public const string MusicOrigin = "https://music.youtube.com";

    /// <summary>Origin header for main YouTube.</summary>
    public const string YoutubeOrigin = "https://www.youtube.com";

    /// <summary>Invariant language locale for all InnerTube API service requests.</summary>
    public const string InvariantHl = "en";

    /// <summary>Invariant ISO region code for all InnerTube API service requests.</summary>
    public const string InvariantGl = "US";

    /// <summary>Invariant language header to prevent localization of API responses.</summary>
    public const string InvariantAcceptLanguage = "en-US,en;q=0.9";

    /// <summary>Number of retry attempts for regular API requests (Search, Browse, Playlists).</summary>
    private const int DefaultMaxAttempts = 3;

    /// <summary>Number of player request (/player) retry attempts per client before switching to a fallback client.</summary>
    private const int PlayerMaxAttempts = 2;

    /// <summary>Base step for linear backoff (ms) between retries on network failure.</summary>
    private const int RetryBackoffBaseMs = 1_000;

    /// <summary>Delay (ms) before retrying a request after refreshing session cookies on HTTP 401.</summary>
    private const int UnauthorizedCookieRetryDelayMs = 200;

    /// <summary>Base delay (ms) on receiving HTTP 429 Too Many Requests.</summary>
    private const int RateLimitBaseDelayMs = 2_000;

    /// <summary>Delay step increment (ms) on consecutive HTTP 429 responses.</summary>
    private const int RateLimitStepDelayMs = 1_000;

    /// <summary>Maximum server response timeout for regular InnerTube API requests.</summary>
    private static readonly TimeSpan DefaultAttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Accelerated response timeout for player requests (/player) that have a client fallback.</summary>
    private static readonly TimeSpan PlayerAttemptTimeout = TimeSpan.FromSeconds(7);

    /// <summary>Options key for passing Visitor Data in a request.</summary>
    public static readonly HttpRequestOptionsKey<string> VisitorDataKey = new("VisitorData");

    /// <summary>Options key indicating a player request context.</summary>
    public static readonly HttpRequestOptionsKey<bool> IsPlayerContext = new("IsPlayerContext");

    /// <summary>Options key indicating a mobile or TV client (without SAPISIDHASH authorization).</summary>
    public static readonly HttpRequestOptionsKey<bool> IsMobileClient = new("IsMobileClient");

    /// <summary>Returns the current system language locale.</summary>
    public static string GetHl() => LocalizationService.Instance.CurrentLanguageCode ?? "en";

    /// <summary>Returns the two-letter ISO region code of the system.</summary>
    public static string GetGl()
    {
        try { return RegionInfo.CurrentRegion.TwoLetterISORegionName ?? "US"; }
        catch { return "US"; }
    }

    /// <summary>
    /// Generates the SAPISIDHASH authorization header using Span and stackalloc to minimize allocations.
    /// </summary>
    internal static string? GetAuthHeader(string? sapisid, string origin)
    {
        if (string.IsNullOrWhiteSpace(sapisid)) return null;

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Span<char> timestampChars = stackalloc char[20];
        if (!timestamp.TryFormat(timestampChars, out int tsLen, provider: CultureInfo.InvariantCulture))
            return null;

        var activeTimestamp = timestampChars[..tsLen];

        int totalHeaderLen = 12 + tsLen + 1 + 40;
        Span<char> headerChars = stackalloc char[totalHeaderLen];
        int pos = 0;
        AppendAuthScheme(headerChars, ref pos, "SAPISIDHASH", activeTimestamp, sapisid.AsSpan(), origin.AsSpan());
        return new string(headerChars[..pos]);
    }

    /// <summary>
    /// Generates combined SAPISIDHASH / SAPISID1PHASH / SAPISID3PHASH authorization header
    /// sharing one Unix timestamp, required by YouTube Music personalized endpoints.
    /// </summary>
    internal static string? GetCombinedAuthHeader(
        string? sapisid,
        string? sapisid1p,
        string? sapisid3p,
        string origin)
    {
        bool hasDefault = !string.IsNullOrWhiteSpace(sapisid);
        bool has1p = !string.IsNullOrWhiteSpace(sapisid1p);
        bool has3p = !string.IsNullOrWhiteSpace(sapisid3p);
        if (!hasDefault && !has1p && !has3p) return null;

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Span<char> timestampChars = stackalloc char[20];
        if (!timestamp.TryFormat(timestampChars, out int tsLen, provider: CultureInfo.InvariantCulture))
            return null;

        var activeTimestamp = timestampChars[..tsLen];

        int maxLen = 0;
        if (hasDefault) maxLen += 12 + tsLen + 1 + 40;
        if (has1p) maxLen += 15 + tsLen + 1 + 40;
        if (has3p) maxLen += 15 + tsLen + 1 + 40;

        Span<char> headerChars = stackalloc char[maxLen];
        int pos = 0;

        if (hasDefault)
            AppendAuthScheme(headerChars, ref pos, "SAPISIDHASH", activeTimestamp, sapisid!.AsSpan(), origin.AsSpan());
        if (has1p)
            AppendAuthScheme(headerChars, ref pos, "SAPISID1PHASH", activeTimestamp, sapisid1p!.AsSpan(), origin.AsSpan());
        if (has3p)
            AppendAuthScheme(headerChars, ref pos, "SAPISID3PHASH", activeTimestamp, sapisid3p!.AsSpan(), origin.AsSpan());

        return new string(headerChars[..pos]);
    }

    private static void AppendAuthScheme(
        Span<char> dest,
        ref int pos,
        ReadOnlySpan<char> scheme,
        ReadOnlySpan<char> timestamp,
        ReadOnlySpan<char> secret,
        ReadOnlySpan<char> origin)
    {
        if (pos > 0) dest[pos++] = ' ';
        scheme.CopyTo(dest[pos..]);
        pos += scheme.Length;
        dest[pos++] = ' ';
        timestamp.CopyTo(dest[pos..]);
        pos += timestamp.Length;
        dest[pos++] = '_';
        WriteSapiSha1Hex(timestamp, secret, origin, dest.Slice(pos, 40));
        pos += 40;
    }

    private static void WriteSapiSha1Hex(
        ReadOnlySpan<char> timestamp,
        ReadOnlySpan<char> secret,
        ReadOnlySpan<char> origin,
        Span<char> hexOut)
    {
        int payloadLen = timestamp.Length + 1 + secret.Length + 1 + origin.Length;
        Span<char> payloadChars = payloadLen <= 256
            ? stackalloc char[payloadLen]
            : new char[payloadLen];

        int p = 0;
        timestamp.CopyTo(payloadChars[p..]);
        p += timestamp.Length;
        payloadChars[p++] = ' ';
        secret.CopyTo(payloadChars[p..]);
        p += secret.Length;
        payloadChars[p++] = ' ';
        origin.CopyTo(payloadChars[p..]);

        int utf8Len = Encoding.UTF8.GetByteCount(payloadChars);
        Span<byte> utf8Bytes = utf8Len <= 512
            ? stackalloc byte[utf8Len]
            : new byte[utf8Len];
        Encoding.UTF8.GetBytes(payloadChars, utf8Bytes);

        Span<byte> hash = stackalloc byte[20];
        SHA1.HashData(utf8Bytes, hash);

        ReadOnlySpan<byte> hexDigits = "0123456789abcdef"u8;
        int idx = 0;
        for (int i = 0; i < hash.Length; i++)
        {
            byte b = hash[i];
            hexOut[idx++] = (char)hexDigits[b >> 4];
            hexOut[idx++] = (char)hexDigits[b & 0xF];
        }
    }

    /// <summary>
    /// Configures headers, cookies, and security options for the outgoing request.
    /// </summary>
    private HttpRequestMessage HandleRequest(HttpRequestMessage request)
    {
        if (request.RequestUri is null) return request;

        var hostSpan = request.RequestUri.Host.AsSpan();
        bool isMusic = hostSpan.Equals("music.youtube.com".AsSpan(), StringComparison.OrdinalIgnoreCase);
        bool isPlayerRequest = request.Options.TryGetValue(IsPlayerContext, out var p) && p;
        bool isMobileClient = request.Options.TryGetValue(IsMobileClient, out var m) && m;

        bool isYoutubeDomain = hostSpan.EndsWith("youtube.com".AsSpan(), StringComparison.OrdinalIgnoreCase);
        bool isYoutubeApi = isYoutubeDomain && request.RequestUri.AbsolutePath.AsSpan().StartsWith("/youtubei/v1/".AsSpan(), StringComparison.Ordinal);

        if (!request.Headers.Contains("User-Agent"))
        {
            request.Headers.Add("User-Agent", YoutubeClientUtils.UaWeb);
        }

        // If the calling controller hasn't set a specific Accept-Language,
        // set the header based on the user's current system culture.
        if (!request.Headers.Contains("Accept-Language"))
        {
            var hl = GetHl();
            var gl = GetGl();
            request.Headers.Add("Accept-Language", $"{hl}-{gl},{hl};q=0.9,en-US;q=0.8,en;q=0.7");
        }

        if (isYoutubeDomain && !isMobileClient && authService is { IsAuthenticated: true })
        {
            var cookieHeader = authService.GetCookieHeader();
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                if (request.Headers.Contains("Cookie"))
                    request.Headers.Remove("Cookie");
                request.Headers.Add("Cookie", cookieHeader);
            }
        }

        // YouTube Music headers — for NON-player requests only
        if (isMusic && !isPlayerRequest)
        {
            request.Headers.Remove("X-YouTube-Client-Name");
            request.Headers.Remove("X-YouTube-Client-Version");
            request.Headers.Remove("Referer");
            request.Headers.Remove("Origin");
            request.Headers.Remove("X-Goog-AuthUser");
            request.Headers.Remove("X-Youtube-Bootstrap-Logged-In");

            request.Headers.Add("Referer", MusicOrigin);
            request.Headers.Add("X-YouTube-Client-Name", MusicClientName);
            request.Headers.Add("X-YouTube-Client-Version", MusicClientVersion);
            request.Headers.Add("X-Goog-Api-Format-Version", "1");
            request.Headers.Add("Origin", MusicOrigin);

            if (authService?.IsAuthenticated == true)
            {
                var authUser = string.IsNullOrEmpty(authService.State.AuthUser) ? AuthState.DefaultAuthUser : authService.State.AuthUser;
                request.Headers.Add("X-Goog-AuthUser", authUser);
                request.Headers.Add("X-Youtube-Bootstrap-Logged-In", "true");
            }
        }
        else if (!isPlayerRequest && request.Method == HttpMethod.Post)
        {
            if (!request.Headers.Contains("Origin"))
                request.Headers.Add("Origin", YoutubeOrigin);
        }

        if (request.Options.TryGetValue(VisitorDataKey, out var visitorData) && !string.IsNullOrEmpty(visitorData))
        {
            if (request.Headers.Contains("X-Goog-Visitor-Id"))
                request.Headers.Remove("X-Goog-Visitor-Id");
            request.Headers.Add("X-Goog-Visitor-Id", visitorData);
        }

        if (request.Method == HttpMethod.Post &&
               isYoutubeApi &&
               !isMobileClient &&
               authService?.IsAuthenticated == true)
        {
            var origin = isMusic ? MusicOrigin : YoutubeOrigin;
            var sapisid = authService.GetCookieValue("SAPISID");

            if (!string.IsNullOrWhiteSpace(sapisid))
            {
                var authHeader = isMusic
                    ? GetCombinedAuthHeader(
                        sapisid,
                        authService.GetCookieValue("__Secure-1PAPISID"),
                        authService.GetCookieValue("__Secure-3PAPISID"),
                        origin)
                    : GetAuthHeader(sapisid, origin);

                if (!string.IsNullOrWhiteSpace(authHeader))
                {
                    if (request.Headers.Contains("Authorization"))
                        request.Headers.Remove("Authorization");
                    request.Headers.TryAddWithoutValidation("Authorization", authHeader);

                    if (request.Headers.Contains("Origin"))
                        request.Headers.Remove("Origin");
                    request.Headers.Add("Origin", origin);

                    if (request.Headers.Contains("X-Origin"))
                        request.Headers.Remove("X-Origin");
                    request.Headers.Add("X-Origin", origin);

                    if (request.Headers.Contains("X-Goog-AuthUser"))
                        request.Headers.Remove("X-Goog-AuthUser");

                    var authUser = string.IsNullOrEmpty(authService.State.AuthUser) ? AuthState.DefaultAuthUser : authService.State.AuthUser;
                    request.Headers.Add("X-Goog-AuthUser", authUser);
                }
            }
        }

        return request;
    }

    /// <inheritdoc/>
    [System.Diagnostics.DebuggerHidden]
    protected override async Task<HttpResponseMessage> SendAsync(
       HttpRequestMessage request,
       CancellationToken cancellationToken)
    {
        long? cookieGeneration = authService?.SessionGeneration;
        Exception? lastException = null;
        bool isPlayerReq = request.Options.TryGetValue(IsPlayerContext, out var p) && p;
        int maxAttempts = isPlayerReq ? PlayerMaxAttempts : DefaultMaxAttempts;
        TimeSpan attemptTimeout = isPlayerReq ? PlayerAttemptTimeout : DefaultAttemptTimeout;

        cancellationToken.ThrowIfCancellationRequested();
        byte[]? body = request.Content is { } content
            ? await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false)
            : null;

        for (var i = 0; i < maxAttempts; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var requestClone = CloneRequest(request, body);
            var processedRequest = HandleRequest(requestClone);

            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attemptCts.CancelAfter(attemptTimeout);

            try
            {
                var response = await SendPreparedAsync(processedRequest, attemptCts.Token).ConfigureAwait(false);

                int delay;
                try
                {
                    bool cookiesUpdated = false;
                    if (authService != null && response.Headers.TryGetValues("Set-Cookie", out var newCookies))
                        authService.UpdateCookies(newCookies, cookieGeneration, out cookiesUpdated);

                    if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                    {
                        Log.Warn($"[YouTube] 401 Unauthorized (Attempt {i + 1}).");
                        if (!cookiesUpdated) return response;
                        delay = UnauthorizedCookieRetryDelayMs;
                    }
                    else if ((int)response.StatusCode == 429)
                    {
                        Log.Warn("[YouTube] 429 Too Many Requests. Waiting...");
                        delay = RateLimitBaseDelayMs + i * RateLimitStepDelayMs;
                    }
                    else
                    {
                        return response;
                    }
                }
                catch
                {
                    response.Dispose();
                    throw;
                }

                // A failed attempt owns its response until it is discarded, even if backoff is cancelled.
                response.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
                if (i + 1 < maxAttempts
                    && !await cancellationToken.DelayNoThrowAsync(delay, continueOnCapturedContext: false).ConfigureAwait(false))
                    cancellationToken.ThrowIfCancellationRequested();
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw;

                lastException = ex;

                if (i < maxAttempts - 1)
                {
                    Log.Warn($"[YouTube] Network error: {ex.Message}. Retrying {i + 1}...");
                    if (!await cancellationToken.DelayNoThrowAsync(RetryBackoffBaseMs * (i + 1), continueOnCapturedContext: false).ConfigureAwait(false))
                        cancellationToken.ThrowIfCancellationRequested();
                    continue;
                }

                // Last attempt exhausted — classify the network error
                var networkEx = YoutubeNetworkException.TryClassify(ex, cancellationToken);
                if (networkEx is not null)
                {
                    Log.Warn($"[YouTube] Network failure after retries: {networkEx.ErrorType} — {ex.Message}");
                    throw networkEx;
                }

                throw;
            }
        }

        // 3 iterations completed without return (all were 401 with cookie refresh / 429)
        if (lastException is not null)
        {
            var networkEx = YoutubeNetworkException.TryClassify(lastException, cancellationToken);
            if (networkEx is not null)
                throw networkEx;
        }

        throw new YoutubeExplodeException("Failed to execute request after multiple attempts.");
    }

    /// <summary>
    /// Clones an HTTP request for safe resending on network failures.
    /// </summary>
    private static HttpRequestMessage CloneRequest(HttpRequestMessage request, byte[]? body)
    {
        var clone = new HttpRequestMessage(request.Method, request.RequestUri)
        {
            Version = request.Version,
            VersionPolicy = request.VersionPolicy
        };

        foreach (var header in request.Headers)
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);

        foreach (var option in request.Options)
            clone.Options.Set(new HttpRequestOptionsKey<object>(option.Key)!, option.Value);

        if (body is not null && request.Content is not null)
        {
            clone.Content = new ByteArrayContent(body);
            foreach (var header in request.Content.Headers)
                clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return clone;
    }
}