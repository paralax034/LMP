using System.Globalization;
using System.Net.Http.Headers;
using LMP.Core.Exceptions;
using LMP.Core.Youtube.Exceptions;
using LMP.Core.Youtube.Utils;

namespace LMP.Core.Audio.Sources;

internal sealed partial class CachingStreamSource
{
    // --- Refresh Outcome & Decision Table ---

    /// <summary>
    /// Outcome of a single stream URL refresh attempt.
    /// </summary>
    /// <remarks>
    /// Exposed to the test assembly along with <see cref="RangeRetryAction"/> and <see cref="RefreshDecision"/>:
    /// private refresh methods are invoked via <c>UnsafeAccessor</c> with a strongly-typed signature, bypassing reflection.
    /// </remarks>
    internal enum RefreshOutcome
    {
        /// <summary>A new compatible URL with a fresh expiration time or new n-token was received and applied.</summary>
        NewUrl,

        /// <summary>
        /// The provider returned the same URL or a URL with the former n-token and an expired lifetime (stale session cache).
        /// </summary>
        SameUrl,

        /// <summary>URL not acquired: provider missing, returned <c>null</c>, threw an exception, or variant is incompatible.</summary>
        NoUrl,

        /// <summary>
        /// HTTP 403 occurred on a URL bound to a different external IP (VPN/network node change), and the new URL is already
        /// bound to the current IP. The CDN rejected the address, not the client: budget is not consumed (once per budget window).
        /// </summary>
        EgressChanged
    }

    /// <summary>
    /// Action to perform on the range request after refresh.
    /// </summary>
    internal enum RangeRetryAction
    {
        /// <summary>Retry the request immediately with a full set of network retries.</summary>
        RetryNow,

        /// <summary>Retry the request after backoff: the provider is currently serving the same URL.</summary>
        RetryAfterBackoff,

        /// <summary>Hand over control to the network recovery loop: URL cannot be acquired right now.</summary>
        DeferToNetworkRecovery
    }

    /// <summary>
    /// Decision based on the refresh outcome.
    /// </summary>
    /// <param name="SpendsBudget">Whether the attempt consumes one unit from the unified budget.</param>
    /// <param name="Action">Action to take for the range request.</param>
    internal readonly record struct RefreshDecision(bool SpendsBudget, RangeRetryAction Action);

    /// <summary>
    /// Unified refresh decision matrix. Following HTTP 403, any attempt consumes budget except external IP changes;
    /// proactive TTL refresh does not consume budget.
    /// </summary>
    /// <param name="outcome">Outcome of the refresh attempt.</param>
    /// <param name="forbiddenDriven">Refresh was triggered by an HTTP 403 from the CDN.</param>
    /// <returns>Decision for budget consumption and range retry action.</returns>
    private static RefreshDecision DecideRefresh(RefreshOutcome outcome, bool forbiddenDriven) => outcome switch
    {
        RefreshOutcome.NewUrl => new(forbiddenDriven, RangeRetryAction.RetryNow),
        RefreshOutcome.EgressChanged => new(false, RangeRetryAction.RetryNow),
        RefreshOutcome.SameUrl => new(forbiddenDriven, RangeRetryAction.RetryAfterBackoff),
        _ => new(forbiddenDriven, RangeRetryAction.DeferToNetworkRecovery)
    };

    // --- URL Freshness Check ---

    /// <summary>
    /// Proactively checks the stream URL expiration time and refreshes it if necessary before reading starts.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task EnsureStreamFreshnessAsync(CancellationToken ct)
    {
        using var owner = _resourceUsers.Enter();
        if (!owner.IsHeld || _disposed || IsFullyBuffered) return;

        // Empty URL (partial cache bootstrap): continuation URL is fetched via single-flight EnsureUrlAvailableAsync.
        // TTL refresh here would trigger a concurrent request to InnerTube and invalidate the session cache required by acquisition.
        if (string.IsNullOrWhiteSpace(_currentUrl))
            return;

        if (UrlEx.IsUrlExpiredOrExpiringSoon(_currentUrl, TimeSpan.FromMinutes(5)))
        {
            Log.Info($"[CachingSource] [{_trackId}] URL expiring soon on resume. Executing proactive refresh...");
            try
            {
                await CoordinatedRefreshAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn($"[CachingSource] [{_trackId}] Proactive refresh on resume failed: {ex.Message}");
            }
        }
    }

    // --- URL Refresh ---

    /// <summary>
    /// Requests a new URL via <see cref="_urlProvider"/>, applies it, and classifies the result.
    /// A URL for a different variant (itag/clen) is rejected: mixing bytes from different containers
    /// in a single cache entry irreversibly corrupts the partial cache.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see cref="RefreshOutcome.NewUrl"/>, <see cref="RefreshOutcome.SameUrl"/>, or <see cref="RefreshOutcome.NoUrl"/>.</returns>
    private async Task<RefreshOutcome> RefreshUrlAsync(CancellationToken ct)
    {
        if (_urlProvider == null)
        {
            Log.Warn($"[CachingSource] [{_trackId}] URL refresh skipped: source has no URL provider");
            return RefreshOutcome.NoUrl;
        }

        string? newUrl;
        try
        {
            newUrl = await RequestUrlAsync(StreamUrlRequestKind.Refresh, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is VideoUnplayableException or StreamUnavailableException)
        {
            Log.Warn($"[CachingSource] [{_trackId}] URL refresh terminally unavailable: {ex.Message}");
            RecordPermanentTerminal(ex);
            return RefreshOutcome.NoUrl;
        }
        catch (Exception ex)
        {
            Log.Warn($"[CachingSource] [{_trackId}] URL refresh failed: {ex.Message}");
            return RefreshOutcome.NoUrl;
        }

        if (string.IsNullOrEmpty(newUrl))
            return RefreshOutcome.NoUrl;

        if (!IsUrlVariantCompatible(newUrl, out string? rejectReason))
        {
            Log.Warn($"[CachingSource] [{_trackId}] Refreshed URL rejected: variant mismatch ({rejectReason})");
            return RefreshOutcome.NoUrl;
        }

        string urlBefore;
        lock (_epochLock)
        {
            if (_disposed) return RefreshOutcome.NoUrl;
            urlBefore = _urlState.Url;
            if (!string.Equals(urlBefore, newUrl, StringComparison.Ordinal))
                _urlState = new UrlSnapshot(newUrl, _urlState.Generation + 1);
        }

        if (string.Equals(urlBefore, newUrl, StringComparison.Ordinal))
            return RefreshOutcome.SameUrl;

        // Same n-token with an expired lifetime: session cache returned an old manifest, effectively the same dead URL.
        string? nTokenBefore = UrlEx.TryGetQueryParameterValue(urlBefore, "n");
        string? nTokenAfter = UrlEx.TryGetQueryParameterValue(newUrl, "n");
        bool hasValidNewExpire = UrlEx.TryGetExpireUtc(newUrl, out var expAfter)
            && expAfter > DateTime.UtcNow.AddMinutes(5);
        bool nTokenChanged = !string.IsNullOrEmpty(nTokenAfter)
            && !string.Equals(nTokenBefore, nTokenAfter, StringComparison.Ordinal);

        return !hasValidNewExpire && !nTokenChanged && !string.IsNullOrEmpty(nTokenBefore)
            ? RefreshOutcome.SameUrl
            : RefreshOutcome.NewUrl;
    }

    // --- Forbidden Refresh Budget ---

    /// <summary>
    /// Throws a terminal exception if the unified refresh budget is exhausted after an HTTP 403.
    /// </summary>
    /// <exception cref="ChunkDownloadFatalException">Budget exhausted without a single successful CDN response.</exception>
    private void ThrowIfForbiddenRefreshBudgetExhausted()
    {
        if (Volatile.Read(ref _consecutive403Count) > 0
            && Volatile.Read(ref _forbiddenRefreshBudgetSpent) >= MaxForbiddenRefreshBudget)
        {
            throw CreateForbiddenBudgetExhaustedException();
        }
    }

    /// <summary>
    /// Consumes one unit of the unified budget and remembers the outcome for fatal diagnostics.
    /// </summary>
    /// <param name="outcome">The outcome that consumed the budget.</param>
    /// <returns>Remaining budget after consumption.</returns>
    private int SpendForbiddenRefreshBudget(RefreshOutcome outcome)
    {
        Volatile.Write(ref _lastBudgetRefreshOutcome, (int)outcome);
        return Interlocked.Increment(ref _forbiddenRefreshBudgetSpent);
    }

    /// <summary>
    /// Restores the unified refresh budget after a successful CDN response.
    /// </summary>
    private void ResetForbiddenRefreshBudget()
    {
        Volatile.Write(ref _forbiddenRefreshBudgetSpent, 0);
        Volatile.Write(ref _egressRefreshUsed, 0);
    }

    /// <summary>
    /// Backoff before retrying the range request while the provider returns the same URL: 1s, 2s, 4s as budget is consumed.
    /// </summary>
    private int GetSameUrlBackoffMs() =>
        1000 << Math.Clamp(Volatile.Read(ref _forbiddenRefreshBudgetSpent) - 1, 0, 2);

    /// <summary>
    /// Coordinates stream URL refresh upon receiving HTTP 403 or detecting an expired TTL.
    /// Budget consumption is determined by the <see cref="DecideRefresh"/> decision matrix.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Outcome of the URL refresh attempt.</returns>
    /// <exception cref="ChunkDownloadFatalException">
    /// Thrown after HTTP 403 if the unified refresh budget is exhausted.
    /// </exception>
    private async Task<RefreshOutcome> CoordinatedRefreshAsync(CancellationToken ct)
    {
        // Exhausted budget or terminal stream refusal: further URL requests only burn InnerTube quota.
        ThrowIfTerminalOrBudgetExhausted();

        if (_disposed)
            return RefreshOutcome.NoUrl;

        bool isInitiator;
        try
        {
            isInitiator = await _refreshLock.WaitAsync(0, ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return RefreshOutcome.NoUrl;
        }

        if (!isInitiator)
            return await WaitForConcurrentRefreshAsync(ct).ConfigureAwait(false);

        RefreshOutcome completedOutcome = RefreshOutcome.NoUrl;
        try
        {
            // Refresh takes time (QuickJS + BotGuard ~3-5 sec).
            // Use a lifetime token with a generous timeout so that canceling an individual Range/Seek
            // does not abort URL retrieval at 99% progress.
            using var refreshCts = CancellationTokenSource.CreateLinkedTokenSource(
                _lifetimeCts?.Token ?? CancellationToken.None);
            refreshCts.CancelAfter(TimeSpan.FromSeconds(20));

            completedOutcome = await ExecuteRefreshAsync(refreshCts.Token).ConfigureAwait(false);
            return completedOutcome;
        }
        finally
        {
            _lastCompletedRefreshOutcome = completedOutcome;
            try { _refreshLock.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// Awaits completion of a concurrent refresh initiated by another caller
    /// and returns its result. Only the initiator consumes budget.
    /// </summary>
    private async Task<RefreshOutcome> WaitForConcurrentRefreshAsync(CancellationToken ct)
    {
        Log.Debug($"[CachingSource] [{_trackId}] Waiting for concurrent URL refresh...");

        RefreshOutcome initiatorOutcome;
        try
        {
            await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                initiatorOutcome = _lastCompletedRefreshOutcome;
            }
            finally
            {
                _refreshLock.Release();
            }
        }
        catch (ObjectDisposedException)
        {
            return RefreshOutcome.NoUrl;
        }

        ThrowIfTerminalOrBudgetExhausted();

        // Keep the waiter's independently cancellable post-refresh window.
        if (!await ct.DelayNoThrowAsync(_config.PostRefreshDelayMs, continueOnCapturedContext: false).ConfigureAwait(false))
            return RefreshOutcome.NoUrl;

        // Report the initiator's actual outcome rather than inferring success from a stale non-empty URL.
        bool concurrentRefreshSucceeded = initiatorOutcome is RefreshOutcome.NewUrl or RefreshOutcome.EgressChanged
                                       && !string.IsNullOrWhiteSpace(_currentUrl)
                                       && Volatile.Read(ref _consecutive403Count) == 0;

        Log.Debug($"[CachingSource] [{_trackId}] Concurrent refresh result: " +
                $"{(concurrentRefreshSucceeded ? "success" : "failed")} (initiator={initiatorOutcome})");

        if (concurrentRefreshSucceeded)
            return initiatorOutcome;

        return initiatorOutcome == RefreshOutcome.SameUrl
            ? RefreshOutcome.SameUrl
            : RefreshOutcome.NoUrl;
    }

    /// <summary>
    /// Executes the actual URL refresh (initiator path only) and applies the decision matrix result to the budget.
    /// </summary>
    private async Task<RefreshOutcome> ExecuteRefreshAsync(CancellationToken ct)
    {
        // Cooldown: protection against refresh storms during concurrent 403s.
        long lastRefreshTick = Volatile.Read(ref _lastRefreshTick);
        if (lastRefreshTick != 0)
        {
            long elapsedMs = Environment.TickCount64 - lastRefreshTick;
            if (elapsedMs < _config.RefreshCooldownMs)
            {
                int waitMs = _config.RefreshCooldownMs - (int)elapsedMs;
                Log.Debug($"[CachingSource] [{_trackId}] Refresh cooldown: waiting {waitMs}ms");
                if (!await ct.DelayNoThrowAsync(waitMs, continueOnCapturedContext: false).ConfigureAwait(false))
                    return RefreshOutcome.NoUrl;
            }
        }

        // Cause is recorded before the request: a new URL resets the 403 counter.
        bool forbiddenDriven = Volatile.Read(ref _consecutive403Count) > 0;
        string urlBeforeRefresh = _currentUrl;
        Log.Info($"[CachingSource] [{_trackId}] Executing URL refresh ({(forbiddenDriven ? "HTTP 403" : "TTL")}).");

        RefreshOutcome outcome = await RefreshUrlAsync(ct).ConfigureAwait(false);
        Volatile.Write(ref _lastRefreshTick, Environment.TickCount64);

        if (Volatile.Read(ref _permanentTerminalException) is { } terminal)
            throw terminal;

        // A URL issued for a different external IP (VPN/network node switch) is rejected by CDN for any client.
        // One such refresh is free per budget window, and only if the new URL is already bound to the current IP,
        // otherwise node toggling would infinite-loop the source.
        if (outcome == RefreshOutcome.NewUrl
            && forbiddenDriven
            && !StreamUrlEgressGuard.Shared.IsBoundToCurrentEgress(urlBeforeRefresh)
            && StreamUrlEgressGuard.Shared.IsBoundToCurrentEgress(_currentUrl)
            && Interlocked.Exchange(ref _egressRefreshUsed, 1) == 0)
        {
            outcome = RefreshOutcome.EgressChanged;
        }

        int spent = DecideRefresh(outcome, forbiddenDriven).SpendsBudget
            ? SpendForbiddenRefreshBudget(outcome)
            : Volatile.Read(ref _forbiddenRefreshBudgetSpent);

        switch (outcome)
        {
            case RefreshOutcome.NewUrl:
            case RefreshOutcome.EgressChanged:
                {
                    Volatile.Write(ref _consecutive403Count, 0);
                    Log.Info($"[CachingSource] [{_trackId}] URL refresh: {outcome}, " +
                             $"refresh budget {spent}/{MaxForbiddenRefreshBudget} (resets only after a successful range response)");
                    break;
                }

            case RefreshOutcome.SameUrl:
                Log.Warn($"[CachingSource] [{_trackId}] URL refresh: SameUrl (same URL or unchanged n-token with expired TTL, " +
                         $"likely stale session cache), refresh budget {spent}/{MaxForbiddenRefreshBudget}");
                break;

            default:
                Log.Warn($"[CachingSource] [{_trackId}] URL refresh: NoUrl (provider unavailable or network down), " +
                         $"refresh budget {spent}/{MaxForbiddenRefreshBudget}");
                return outcome;
        }

        // Short delay: give CDN time to "digest" the new URL.
        _ = await ct.DelayNoThrowAsync(_config.PostRefreshDelayMs, continueOnCapturedContext: false).ConfigureAwait(false);
        return outcome;
    }

    // --- EnsureUrlAvailable ---

    /// <summary>
    /// Ensures a valid continuation URL exists before initiating a network download.
    /// Implements a single-flight model: if the URL already exists, returns immediately;
    /// if not, either waits for an external attach or initiates an independent acquire.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>true</c> if the URL is available; <c>false</c> if acquisition failed.</returns>
    private async Task<bool> EnsureUrlAvailableAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _permanentTerminalException) is { } existingTerminal)
            throw existingTerminal;

        if (!string.IsNullOrWhiteSpace(_currentUrl))
            return true;

        Log.Debug($"[CachingSource] [{_trackId}] EnsureUrlAvailable: no URL yet, " +
                $"hasProvider={_urlProvider != null}");

        Task<string?> waitTask;
        bool isInitiator = false;

        lock (_continuationLock)
        {
            if (!string.IsNullOrWhiteSpace(_currentUrl))
                return true;

            if (_continuationUrlTcs != null)
            {
                waitTask = _continuationUrlTcs.Task;
            }
            else
            {
                var tcs = new TaskCompletionSource<string?>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                _continuationUrlTcs = tcs;
                waitTask = tcs.Task;
                isInitiator = true;
            }
        }

        // Bind shared acquisition to source lifetime so an epoch reset on one reader does not abort other readers.
        if (isInitiator && _urlProvider != null)
            _ = ResolveContinuationUrlSingleFlightAsync(_lifetimeCts?.Token ?? CancellationToken.None);

        try
        {
            await waitTask.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return !string.IsNullOrWhiteSpace(_currentUrl);
        }

        if (Volatile.Read(ref _permanentTerminalException) is { } terminal)
            throw terminal;

        Log.Info($"[CachingSource] [{_trackId}] EnsureUrlAvailable resolved: " +
                $"hasUrl={!string.IsNullOrWhiteSpace(_currentUrl)}");

        if (string.IsNullOrWhiteSpace(_currentUrl))
        {
            Log.Warn($"[CachingSource] [{_trackId}] URL acquirer returned null. " +
                    $"Delaying to prevent retry storm...");
            _ = await ct.DelayNoThrowAsync(1500, continueOnCapturedContext: false).ConfigureAwait(false);
        }

        return !string.IsNullOrWhiteSpace(_currentUrl);
    }

    /// <summary>
    /// Single-flight resolution of the continuation URL via <see cref="_urlProvider"/>.
    /// The result is delivered via <see cref="_continuationUrlTcs"/>.
    /// </summary>
    private async Task ResolveContinuationUrlSingleFlightAsync(CancellationToken ct)
    {
        string? resolvedUrl = null;

        try
        {
            Log.Debug($"[CachingSource] [{_trackId}] Acquiring continuation URL (single-flight)...");
            resolvedUrl = await RequestUrlAsync(StreamUrlRequestKind.Acquire, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is VideoUnplayableException or StreamUnavailableException)
        {
            Log.Warn($"[CachingSource] [{_trackId}] Continuation URL terminally unavailable: {ex.Message}");
            RecordPermanentTerminal(ex);
        }
        catch (Exception ex)
        {
            Log.Warn($"[CachingSource] [{_trackId}] Continuation URL resolution failed: {ex.Message}");
        }

        TaskCompletionSource<string?>? tcs;

        lock (_continuationLock)
        {
            tcs = _continuationUrlTcs;
            _continuationUrlTcs = null;

            if (_disposed) resolvedUrl = null;
            if (!string.IsNullOrEmpty(resolvedUrl) && string.IsNullOrWhiteSpace(_urlState.Url))
            {
                if (IsUrlVariantCompatible(resolvedUrl, out string? rejectReason))
                {
                    bool attached = false;
                    lock (_epochLock)
                    {
                        if (_disposed)
                        {
                            resolvedUrl = null;
                        }
                        else if (string.IsNullOrWhiteSpace(_urlState.Url))
                        {
                            _urlState = new UrlSnapshot(resolvedUrl, _urlState.Generation + 1);
                            attached = true;
                        }
                    }

                    if (attached)
                    {
                        _cacheEntry?.OriginalUrl = resolvedUrl!;
                        Log.Info($"[CachingSource] [{_trackId}] Continuation URL resolved via single-flight");
                    }
                }
                else
                {
                    Log.Warn($"[CachingSource] [{_trackId}] Continuation URL rejected: variant mismatch ({rejectReason})");
                    resolvedUrl = null;
                }
            }
        }

        tcs?.TrySetResult(resolvedUrl);
    }

    // --- Variant Guard & 403 Budget ---

    /// <summary>
    /// Validates that the candidate URL targets the exact same byte stream as source:
    /// matching <c>itag</c> and <c>clen</c> (comparison is performed only if the parameter is known on both sides).
    /// </summary>
    /// <param name="candidateUrl">New URL from a refresher, acquirer, or external attach.</param>
    /// <param name="rejectReason">Rejection reason for diagnostics; <c>null</c> if the URL is compatible.</param>
    /// <returns><c>true</c> if the URL can be safely applied without corrupting the cache byte layout.</returns>
    private bool IsUrlVariantCompatible(string candidateUrl, out string? rejectReason)
    {
        rejectReason = null;

        string? referenceUrl = !string.IsNullOrWhiteSpace(_currentUrl)
            ? _currentUrl
            : _cacheEntry?.OriginalUrl;

        string? candidateItag = UrlEx.TryGetQueryParameterValue(candidateUrl, "itag");
        string? referenceItag = string.IsNullOrWhiteSpace(referenceUrl)
            ? null
            : UrlEx.TryGetQueryParameterValue(referenceUrl, "itag");

        if (candidateItag is not null && referenceItag is not null
            && !string.Equals(candidateItag, referenceItag, StringComparison.Ordinal))
        {
            rejectReason = $"itag {candidateItag} != {referenceItag}";
            return false;
        }

        if (!TryParseClen(candidateUrl, out long candidateClen))
            return true;

        long referenceClen = TryParseClen(referenceUrl, out long urlClen)
            ? urlClen
            : _cacheEntry?.TotalSize ?? 0;

        if (referenceClen > 0 && candidateClen != referenceClen)
        {
            rejectReason = $"clen {candidateClen} != {referenceClen}";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Extracts a positive <c>clen</c> parameter (total stream size) from a stream URL.
    /// </summary>
    /// <param name="url">Stream URL; can be <c>null</c>.</param>
    /// <param name="clen">Stream size in bytes; <c>0</c> if the parameter is missing or invalid.</param>
    /// <returns><c>true</c> if the parameter is present and greater than zero.</returns>
    private static bool TryParseClen(string? url, out long clen)
    {
        clen = 0;
        if (string.IsNullOrWhiteSpace(url)) return false;

        string? raw = UrlEx.TryGetQueryParameterValue(url, "clen");
        return raw is not null
            && long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out clen)
            && clen > 0;
    }

    /// <summary>
    /// Records a terminal download failure so background preload stops immediately
    /// and subsequent range requests fail fast without sending dead HTTP requests.
    /// </summary>
    private void RecordPermanentFatal(ChunkDownloadFatalException fatal)
    {
        if (fatal.Reason is ChunkDownloadFailureReason.UmpFormat or ChunkDownloadFailureReason.Forbidden403)
            Interlocked.CompareExchange(ref _permanentFatalException, fatal, null);
    }

    private void RecordPermanentTerminal(Exception ex) =>
        Interlocked.CompareExchange(ref _permanentTerminalException, ex, null);

    private void ThrowIfTerminalOrBudgetExhausted()
    {
        if (Volatile.Read(ref _permanentTerminalException) is { } terminal)
            throw terminal;

        ThrowIfForbiddenRefreshBudgetExhausted();
    }

    private ChunkDownloadFatalException CreateForbiddenBudgetExhaustedException()
    {
        int spent = Volatile.Read(ref _forbiddenRefreshBudgetSpent);
        RefreshOutcome last = (RefreshOutcome)Volatile.Read(ref _lastBudgetRefreshOutcome);
        string cause = last switch
        {
            RefreshOutcome.NewUrl => "CDN rejected freshly issued stream URLs",
            RefreshOutcome.SameUrl => "provider kept returning the same or stale stream URL",
            _ => "provider returned no stream URL"
        };

        Log.Error($"[CachingSource] [{_trackId}] HTTP 403 persists, refresh budget exhausted " +
                  $"({spent}/{MaxForbiddenRefreshBudget}, last outcome: {last}): {cause}. Escalating to fatal.");

        var fatal = new ChunkDownloadFatalException(
            message: $"Stream URL refresh budget exhausted after HTTP 403 ({spent}/{MaxForbiddenRefreshBudget}): {cause}",
            chunkIndex: -1,
            consecutiveFailures: Volatile.Read(ref _consecutive403Count),
            reason: ChunkDownloadFailureReason.Forbidden403,
            trackId: _trackId,
            httpStatusCode: 403);

        RecordPermanentFatal(fatal);
        return fatal;
    }

    // --- 403 Diagnostics ---

    private void RecordForbiddenResponse(int logicalIndex, HttpResponseMessage response)
    {
        SessionCacheStore.Invalidate(_trackId);
        // Neither the signed request URL nor an untrusted, possibly endless response body belongs in logs.
        Log.Warn($"[CachingSource] HTTP 403 at range {logicalIndex}, consecutive={Volatile.Read(ref _consecutive403Count)}, " +
                 $"body length={response.Content.Headers.ContentLength?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}");
    }

    // --- HTTP Request Building ---

    /// <summary>
    /// Builds an HTTP range request considering the host type (YouTube vs generic CDN).
    /// </summary>
    private static HttpRequestMessage CreateRangeRequest(string baseUrl, long start, long end, int rn)
    {
        bool isYouTube = baseUrl.Contains(
            "googlevideo.com/videoplayback", StringComparison.Ordinal);

        if (isYouTube)
        {
            string url = BuildYouTubeRangeUrl(baseUrl, rn);
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(start, end);
            SharedHttpClient.ApplyUserAgentFromUrl(request, url);
            return request;
        }

        var genericRequest = new HttpRequestMessage(HttpMethod.Get, baseUrl);
        genericRequest.Headers.Range = new RangeHeaderValue(start, end);
        genericRequest.Headers.TryAddWithoutValidation("User-Agent", YoutubeClientUtils.UaWebRemix);
        return genericRequest;
    }

    /// <summary>
    /// Appends YouTube-specific <c>rn</c> and <c>rbuf</c> parameters to the URL.
    /// Uses a single-allocation fast path when neither parameter is already present.
    /// </summary>
    internal static string BuildYouTubeRangeUrl(string baseUrl, int rn)
    {
        var span = baseUrl.AsSpan();
        if (span.Contains('?')
            && !span.Contains("rn=".AsSpan(), StringComparison.Ordinal)
            && !span.Contains("rbuf=".AsSpan(), StringComparison.Ordinal))
        {
            Span<char> rnBuf = stackalloc char[12];
            if (rn.TryFormat(rnBuf, out int rnLen, provider: CultureInfo.InvariantCulture))
            {
                const string suffixPrefix = "&rn=";
                const string suffixTail = "&rbuf=0";
                int totalLen = baseUrl.Length + suffixPrefix.Length + rnLen + suffixTail.Length;
                return string.Create(totalLen, (baseUrl, rn), static (dest, state) =>
                {
                    var (src, rnVal) = state;
                    int pos = 0;
                    src.AsSpan().CopyTo(dest);
                    pos += src.Length;
                    "&rn=".AsSpan().CopyTo(dest[pos..]);
                    pos += 4;
                    rnVal.TryFormat(dest[pos..], out int written, provider: CultureInfo.InvariantCulture);
                    pos += written;
                    "&rbuf=0".AsSpan().CopyTo(dest[pos..]);
                });
            }
        }

        string url = UrlEx.SetQueryParameter(baseUrl, "rn", rn.ToString(CultureInfo.InvariantCulture));
        url = UrlEx.SetQueryParameter(url, "rbuf", "0");
        return url;
    }
}