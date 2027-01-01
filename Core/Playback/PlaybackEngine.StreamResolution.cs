using LMP.Core.Audio.Cache;
using LMP.Core.Audio.Normalization;

namespace LMP.Core.Playback;

public sealed partial class PlaybackEngine
{
    private sealed record PrimedContinuationEntry(
        string TrackId,
        AudioFormat Format,
        long ContentLength,
        string Url,
        long TimestampTicks);

    private readonly record struct ContinuationKey(string TrackId, int Session, StreamSelectionHint? Variant, long ContentLength);

    private sealed record TrackTimestamp(string TrackId, long Tick);

    private volatile TrackTimestamp? _lastSoftRefresh;
    private PrimedContinuationEntry? _lastPrimedContinuation;
    private int _automaticQualityRecoverySession = -1;

    /// <summary>Lifetime of the excluded client list after a CDN 403 (ms).</summary>
    private const long CdnForbiddenClientsTtlMs = 10 * 60 * 1000;

    /// <summary>
    /// Thread-safe per-track tracker of InnerTube clients (<c>c</c> stream URL parameter)
    /// whose URLs were rejected by CDN with HTTP 403.
    /// </summary>
    internal sealed class CdnForbiddenClientTracker
    {
        private readonly Lock _lock = new();
        private readonly long _ttlMs;
        private readonly Func<long> _clockMs;
        private readonly List<string> _clients = new(4);
        private string? _trackId;
        private long _lastTick;

        public CdnForbiddenClientTracker(long ttlMs = CdnForbiddenClientsTtlMs, Func<long>? clockMs = null)
        {
            _ttlMs = ttlMs;
            _clockMs = clockMs ?? (() => Environment.TickCount64);
        }

        private bool IsCurrentLocked(string trackId) =>
            string.Equals(_trackId, trackId, StringComparison.Ordinal)
            && (_clockMs() - _lastTick) < _ttlMs;

        public string[] GetSnapshot(string trackId)
        {
            lock (_lock)
            {
                return IsCurrentLocked(trackId) ? _clients.ToArray() : [];
            }
        }

        public void Clear(string trackId)
        {
            lock (_lock)
            {
                if (string.Equals(_trackId, trackId, StringComparison.Ordinal))
                {
                    _clients.Clear();
                    _trackId = null;
                    _lastTick = 0;
                }
            }
        }

        public string[] Register(string trackId, string? clientName)
        {
            lock (_lock)
            {
                if (!IsCurrentLocked(trackId))
                {
                    _clients.Clear();
                    _trackId = trackId;
                }

                _lastTick = _clockMs();

                if (!string.IsNullOrWhiteSpace(clientName)
                    && !_clients.Exists(c => string.Equals(c, clientName, StringComparison.OrdinalIgnoreCase)))
                {
                    _clients.Add(clientName);
                }

                return _clients.ToArray();
            }
        }
    }

    private readonly CdnForbiddenClientTracker _cdnForbiddenClients = new();
    private volatile TrackTimestamp? _lastGuestVisitorRotation;
    private const long GuestVisitorRotationCooldownMs = 10 * 60_000;

    #region Stream Resolution

    /// <summary>
    /// Determines whether playback resolution should open the user's downloaded local file (Path 0).
    /// </summary>
    internal static bool ShouldUseLocalDownload(TrackInfo track, bool bypassLocalDownload) =>
        !bypassLocalDownload
        && track.IsDownloaded
        && !string.IsNullOrEmpty(track.LocalPath)
        && File.Exists(track.LocalPath);

    private static ResolvedStreamDescriptor? TryResolveLocalDownload(TrackInfo track, StreamSelectionHint requested)
    {
        if (!ShouldUseLocalDownload(track, bypassLocalDownload: false) || track.LocalPath is not { } path)
            return null;

        var format = AudioSourceFactory.DetectFormat(path);
        if (format == AudioFormat.Unknown) format = AudioFormat.WebM;
        if (requested.HasFormat && requested.Format != format)
            return null;

        long length = new FileInfo(path).Length;
        int bitrate = track.Duration.TotalSeconds > 0
            ? Math.Max((int)(length * 8 / track.Duration.TotalSeconds / 1000), 32)
            : 128;
        if (requested.HasBitrate && AudioConstants.NormalizeBitrate(requested.BitrateKbps) != AudioConstants.NormalizeBitrate(bitrate))
            return null;

        return new ResolvedStreamDescriptor
        {
            TrackId = track.Id, Url = path, Format = format, Codec = AudioSourceFactory.GetCodecForFormat(format),
            BitrateKbps = bitrate, ContentLengthBytes = length, Origin = StreamSource.DiskCacheFull
        };
    }

    private async Task<ResolvedStreamDescriptor> ResolveStreamAsync(
        TrackInfo track,
        CancellationToken ct,
        TimeSpan? seekPosition = null,
        bool bypassLocalDownload = false)
    {
        var requested = StreamSelectionHint.FromTrack(track, _library.Settings.RememberTrackFormat);

        Log.Debug(
            $"[PlaybackEngine] ResolveStreamAsync start: track={track.Id}, seek={seekPosition?.TotalMilliseconds ?? 0}ms, requestedFormat={requested.Format?.ToContainerName() ?? "-"}, requestedBitrate={requested.BitrateKbps}");

        // --- Path 0: Downloaded local files (Downloads folder) ---
        if (!bypassLocalDownload && TryResolveLocalDownload(track, requested) is { } localDownload)
        {
            Log.Info($"[PlaybackEngine] ResolveStreamAsync LOCAL DOWNLOAD -> {localDownload}");
            TryEnrichIntegratedLufsFromLocalSources(track);
            return localDownload;
        }

        // --- Path 1: Complete file compatible with the user's current stream selection ---
        if (FindCompleteCacheForPlayback(AudioSourceFactory.GlobalCache, track, requested) is { } entry)
        {
            TrackNormalizationHydrator.HydrateNormalization(track, entry);
            TryEnrichIntegratedLufsFromLocalSources(track);
            var descriptor = new ResolvedStreamDescriptor
            {
                TrackId = track.Id,
                Url = "",
                Format = entry.Format,
                Codec = entry.Codec,
                BitrateKbps = entry.Bitrate,
                ContentLengthBytes = entry.TotalSize,
                Origin = StreamSource.DiskCacheFull
            };

            Log.Info($"[PlaybackEngine] ResolveStreamAsync FULL CACHE -> {descriptor}");
            return descriptor;
        }

        // --- Path 2: Partial cache fast-start ---
        var bootstrapCache = TryGetPartialBootstrapCache(track, requested, seekPosition);
        if (bootstrapCache != null)
        {
            TrackNormalizationHydrator.HydrateNormalization(track, bootstrapCache);
            TryEnrichIntegratedLufsFromLocalSources(track);

            if (TryGetCompatibleContinuationUrl(track, bootstrapCache, out var eagerUrl))
            {
                Log.Info($"[PlaybackEngine] Partial-cache fast start with eager continuation URL: {track.Id}");

                var descriptor = new ResolvedStreamDescriptor
                {
                    TrackId = track.Id,
                    Url = eagerUrl,
                    Format = bootstrapCache.Format,
                    Codec = bootstrapCache.Codec,
                    BitrateKbps = bootstrapCache.Bitrate,
                    ContentLengthBytes = bootstrapCache.TotalSize,
                    Origin = StreamSource.DiskCachePartial
                };

                Log.Info($"[PlaybackEngine] ResolveStreamAsync PARTIAL CACHE (eager URL) -> {descriptor}");
                return descriptor;
            }

            _ = PrimeContinuationUrlAsync(track, bootstrapCache, ct);

            Log.Info($"[PlaybackEngine] Partial-cache fast start: {track.Id}");

            var lazyDescriptor = new ResolvedStreamDescriptor
            {
                TrackId = track.Id,
                Url = "",
                Format = bootstrapCache.Format,
                Codec = bootstrapCache.Codec,
                BitrateKbps = bootstrapCache.Bitrate,
                ContentLengthBytes = bootstrapCache.TotalSize,
                Origin = StreamSource.DiskCachePartial
            };

            Log.Info($"[PlaybackEngine] ResolveStreamAsync PARTIAL CACHE (lazy URL) -> {lazyDescriptor}");
            return lazyDescriptor;
        }

        ct.ThrowIfCancellationRequested();

        // --- Path 3: Session cache (disk manifest with HEAD probe) ---
        var diskEntry = await SessionCacheStore
            .TryGetManifestAndProbeAsync(track.Id, SharedHttpClient.Instance, ct)
            .ConfigureAwait(false);

        if (diskEntry is { Variants.Count: > 0 })
        {
            var cacheEntry = FindNormalizationCacheEntry(track.Id);
            if (cacheEntry != null)
                TrackNormalizationHydrator.HydrateNormalization(track, cacheEntry);

            if (_youtube.SelectFromSessionManifest(diskEntry, requested) is { } descriptor)
            {
                Log.Info($"[PlaybackEngine] Session cache hit: {track.Id} -> {descriptor}");
                return descriptor;
            }
        }

        // --- Path 4: Provider memory cache (RAM manifest) ---
        var memDescriptor = _youtube.TryGetCachedStreamDescriptor(
            track.Id,
            requested.Format,
            requested.BitrateKbps);

        if (memDescriptor != null)
        {
            bool isExpired = memDescriptor.Value.ExpireUtc != default
                && DateTime.UtcNow.AddMinutes(5) >= memDescriptor.Value.ExpireUtc;
            bool isForeignEgress = !Youtube.Utils.StreamUrlEgressGuard.Shared.IsBoundToCurrentEgress(memDescriptor.Value.Url);

            if (!isExpired && !isForeignEgress)
            {
                var cacheEntry = FindNormalizationCacheEntry(track.Id);
                if (cacheEntry != null)
                    TrackNormalizationHydrator.HydrateNormalization(track, cacheEntry);

                var descriptor = memDescriptor.Value with { TrackId = track.Id };
                Log.Info($"[PlaybackEngine] Provider memory cache hit: {track.Id} -> {descriptor}");
                return descriptor;
            }
            else
            {
                Log.Debug($"[PlaybackEngine] Provider memory cache hit ignored (expired={isExpired}, foreignEgress={isForeignEgress}): {track.Id}");
            }
        }

        // --- Path 5: YouTube API call (cold path) ---
        var freshDescriptor = await _youtube.RefreshStreamAsync(track, false, ct).ConfigureAwait(false)
                              ?? throw new InvalidOperationException($"Failed to resolve stream URL for {track.Id}");

        Log.Info($"[PlaybackEngine] ResolveStreamAsync YOUTUBE API -> {freshDescriptor}");
        return freshDescriptor;
    }

    #endregion

    #region URL Acquisition & Continuation

    /// <summary>
    /// Returns the current single-flight task fetching the track continuation URL, or starts a new one.
    /// </summary>
    /// <param name="track">Track requiring a continuation URL.</param>
    /// <param name="variant">
    /// Variant (container/bitrate) whose bytes are already present in source and partial cache;
    /// <c>null</c> — track preference (legacy behavior).
    /// </param>
    /// <param name="expectedContentLength">Full size of this variant (<c>clen</c>); <c>0</c> if unknown.</param>
    private Task<ContinuationUrlResult?> GetOrStartContinuationUrlAcquisitionAsync(
        TrackInfo track,
        StreamSelectionHint? variant,
        long expectedContentLength)
    {
        int session = _session.Current;
        var sessionToken = GetSessionToken();
        var key = new ContinuationKey(track.Id, session, variant, expectedContentLength);
        if (_pendingUrlAcquisitions.TryGetValue(key, out var pending))
            return pending;

        var completion = new TaskCompletionSource<ContinuationUrlResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acquisition = _pendingUrlAcquisitions.GetOrAdd(key, completion.Task);
        if (ReferenceEquals(acquisition, completion.Task))
            _ = CompleteContinuationAcquisitionAsync(key, track, completion, sessionToken);

        return acquisition;
    }

    /// <summary>
    /// Obtains a continuation URL for the exact variant already partially stored in cache:
    /// the session manifest is selected by exact <c>clen</c>, and refresh is performed with a source variant hint.
    /// A URL for a different variant is not returned: source guard would reject it anyway, stalling playback.
    /// </summary>
    /// <param name="track">Track requiring a continuation URL.</param>
    /// <param name="variant">Source variant; <c>null</c> — track preference.</param>
    /// <param name="expectedContentLength">Expected <c>clen</c>; <c>0</c> if unknown.</param>
    /// <param name="ct">Playback session token.</param>
    private async Task<ContinuationUrlResult?> AcquireContinuationUrlCoreAsync(
        TrackInfo track,
        StreamSelectionHint? variant,
        long expectedContentLength,
        int session,
        CancellationToken ct)
    {
        if (_session.IsStaleOrCancelled(session, ct)) return null;
        var source = _player.GetActivePipeline()?.Source as Audio.Sources.CachingStreamSource;
        var requested = variant is { HasFormat: true } exactVariant
            ? exactVariant
            : StreamSelectionHint.FromTrack(track, _library.Settings.RememberTrackFormat);

        string referenceUrl = requested.HasFormat && requested.HasBitrate
            ? AudioSourceFactory.GlobalCache.GetCacheInfo(
                AudioSourceFactory.BuildCacheKey(track.Id, requested.Format!.Value, requested.BitrateKbps))?.OriginalUrl ?? ""
            : "";
        _ = int.TryParse(UrlEx.TryGetQueryParameterValue(referenceUrl, "itag"), out int expectedItag);

        var diskEntry = await SessionCacheStore
            .TryGetManifestAndProbeAsync(track.Id, SharedHttpClient.Instance, ct)
            .ConfigureAwait(false);

        if (_session.IsStaleOrCancelled(session, ct)) return null;
        if (diskEntry != null)
        {
            var selectedVariant = SelectContinuationVariantFromEntry(diskEntry.Variants, requested, expectedContentLength, expectedItag);
            if (selectedVariant != null)
            {
                return new ContinuationUrlResult(
                    selectedVariant.Url,
                    selectedVariant.Clen,
                    selectedVariant.Bitrate / 1000,
                    selectedVariant.Format,
                    selectedVariant.CodecType,
                    diskEntry.IntegratedLufs);
            }
        }

        var descriptor = await _youtube.RefreshStreamAsync(track, false, ct, variant,
            expectedContentLength: expectedContentLength, expectedItag: expectedItag).ConfigureAwait(false);
        if (_session.IsStaleOrCancelled(session, ct) || descriptor is not { HasLiveUrl: true })
            return null;

        var d = descriptor.Value;

        if (requested.Format is { } format)
        {
            // Priming may finish before or after the bootstrap pipeline is published.
            source ??= _player.GetActivePipeline()?.Source as Audio.Sources.CachingStreamSource;
            var request = new StreamUrlRequest(StreamUrlRequestKind.Acquire, track.Id, format,
                requested.BitrateKbps, expectedContentLength, referenceUrl, false);
            if (!MatchesSourceVariant(request, d))
            {
                TryReopenChangedStream(track, request, d, source, session, ct);
                return null;
            }
        }

        return new ContinuationUrlResult(
            d.Url,
            d.ContentLengthBytes,
            d.BitrateKbps,
            d.Format,
            d.Codec,
            d.IntegratedLufs);
    }

    private async Task CompleteContinuationAcquisitionAsync(
        ContinuationKey key, TrackInfo track, TaskCompletionSource<ContinuationUrlResult?> completion, CancellationToken ct)
    {
        try
        {
            completion.TrySetResult(await AcquireContinuationUrlCoreAsync(track, key.Variant, key.ContentLength,
                key.Session, ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            completion.TrySetResult(null);
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
        finally
        {
            _pendingUrlAcquisitions.TryRemove(new KeyValuePair<ContinuationKey, Task<ContinuationUrlResult?>>(key, completion.Task));
        }
    }

    private async ValueTask<TrackInfo?> TryResolveActiveTrackForCallbackAsync(
        string trackId,
        CancellationToken ct)
    {
        if (IsSealedFailedTrack(trackId)) return null;

        var track = (CurrentTrack?.Id == trackId ? CurrentTrack : null)
                    ?? _trackRegistry.TryGet(trackId)
                    ?? await _library.GetTrackAsync(trackId, ct).ConfigureAwait(false);

        return (track == null || IsSealedFailedTrack(trackId)) ? null : track;
    }

    /// <summary>
    /// Selects a session manifest variant for the continuation URL. Given a known size, only an exact match
    /// of container and <c>clen</c> is permitted: a neighboring variant of the same container (e.g., itag 250 instead of 251)
    /// has different byte offsets, and the source guard will reject it anyway.
    /// </summary>
    /// <param name="variants">Session manifest variants.</param>
    /// <param name="requested">Variant hint (container/bitrate).</param>
    /// <param name="expectedContentLength">Expected <c>clen</c>; <c>0</c> — select by container only (legacy behavior).</param>
    /// <returns>A matching variant or <c>null</c>.</returns>
    internal static VariantEntry? SelectContinuationVariantFromEntry(
        List<VariantEntry> variants,
        StreamSelectionHint requested,
        long expectedContentLength,
        int expectedItag = 0)
    {
        ArgumentNullException.ThrowIfNull(variants);

        var blacklist = AudioSourceFactory.CdnBlacklist;
        VariantEntry? best = null;
        bool bestBlocked = true;
        double bestDelta = double.MaxValue;

        for (int i = 0; i < variants.Count; i++)
        {
            var v = variants[i];
            if ((requested.HasFormat && v.Format != requested.Format)
                || (expectedContentLength > 0 && v.Clen != expectedContentLength)
                || (expectedItag > 0 && v.Itag != expectedItag)
                || UrlEx.IsUrlExpiredOrExpiringSoon(v.Url)
                || !Youtube.Utils.StreamUrlEgressGuard.Shared.IsBoundToCurrentEgress(v.Url))
                continue;

            bool blocked = blacklist.IsBlockedUrl(v.Url);
            double delta = requested.HasBitrate ? Math.Abs(v.Bitrate / 1000.0 - requested.BitrateKbps) : 0;
            if (best != null && (blocked == bestBlocked ? delta >= bestDelta : blocked))
                continue;

            best = v;
            bestBlocked = blocked;
            bestDelta = delta;
        }

        return best;
    }

    /// <summary>
    /// Unified source entry point for a stream URL. The request explicitly carries the track and stream variant of the initiating source,
    /// so the engine does not guess it from the active pipeline: this holds true during <c>InitializeAsync</c>,
    /// when the pipeline is not yet published to <c>AudioPlayer</c>.
    /// </summary>
    /// <param name="request">Source request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A live URL of a compatible variant, or <c>null</c>.</returns>
    private ValueTask<string?> ProvideStreamUrlAsync(StreamUrlRequest request, CancellationToken ct) =>
        request.Kind == StreamUrlRequestKind.Refresh
            ? RefreshUrlCallbackAsync(request, ct)
            : AcquireUrlCallbackAsync(request, ct);

    /// <summary>
    /// Returns a snapshot of clients excluded after a CDN 403 for the track; an empty array if there are no exclusions.
    /// </summary>
    /// <param name="trackId">Track identifier.</param>
    private string[] GetCdnForbiddenClients(string trackId) =>
        _cdnForbiddenClients.GetSnapshot(trackId);

    /// <summary>
    /// Clears excluded CDN clients for the track after an IP-bound egress mismatch.
    /// </summary>
    /// <param name="trackId">Track identifier.</param>
    private void ClearCdnForbiddenClients(string trackId) =>
        _cdnForbiddenClients.Clear(trackId);

    /// <summary>
    /// Registers a client whose URL was rejected by the CDN with HTTP 403 and returns the current list of track exclusions.
    /// </summary>
    /// <param name="trackId">Track identifier.</param>
    /// <param name="clientName">Value of the <c>c</c> parameter from the rejected URL; <c>null</c> — extend TTL only.</param>
    private string[] RegisterCdnForbiddenClient(string trackId, string? clientName) =>
        _cdnForbiddenClients.Register(trackId, clientName);

    /// <summary>
    /// Returns the URL of the refreshed descriptor only if it targets the same stream variant as source.
    /// </summary>
    /// <param name="request">Source request describing the expected stream variant.</param>
    /// <param name="descriptor">Refresh result.</param>
    /// <param name="trackId">Track identifier (for diagnostics).</param>
    /// <param name="stage">Refresh stage (for diagnostics).</param>
    /// <returns>A compatible live URL or <c>null</c>.</returns>
    private static string? AcceptRefreshedUrl(
        StreamUrlRequest request,
        ResolvedStreamDescriptor? descriptor,
        string trackId,
        string stage)
    {
        if (descriptor is not { HasLiveUrl: true } d)
            return null;

        if (!MatchesSourceVariant(request, d))
        {
            Log.Warn($"[PlaybackEngine] {stage} refresh for {trackId} returned incompatible variant " +
                     $"({d.Format}/{d.BitrateKbps}kbps, itag={d.Itag}, clen={d.ContentLengthBytes}); source expects " +
                     $"{request.Format}/{request.BitrateKbps}kbps, clen={request.ContentLength}");
            return null;
        }

        return d.Url;
    }

    internal static bool MatchesSourceVariant(StreamUrlRequest request, ResolvedStreamDescriptor descriptor)
    {
        if (!request.IsCompatible(descriptor.Format, descriptor.ContentLengthBytes))
            return false;

        return !int.TryParse(UrlEx.TryGetQueryParameterValue(request.CurrentUrl, "itag"), out int itag)
            || descriptor.Itag == itag;
    }

    /// <summary>
    /// Refreshes the URL for the source stream variant: soft refresh, or on repeated CDN 403 — force refresh excluding the client.
    /// </summary>
    /// <param name="request">Source request with <see cref="StreamUrlRequestKind.Refresh"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A compatible live URL or <c>null</c>.</returns>
    private async ValueTask<string?> RefreshUrlCallbackAsync(StreamUrlRequest request, CancellationToken ct)
    {
        string trackId = request.TrackId;
        int session = _session.Current;
        var activeSource = _player.GetActivePipeline()?.Source as Audio.Sources.CachingStreamSource;

        var track = await TryResolveActiveTrackForCallbackAsync(trackId, ct).ConfigureAwait(false);
        if (track == null || _session.IsStaleOrCancelled(session, ct))
        {
            Log.Warn($"[PlaybackEngine] URL refresh skipped for {trackId}: track is stale, sealed or unresolvable");
            return null;
        }

        var sessionToken = GetSessionToken();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, sessionToken);

        // Refresh the exact variant (container/bitrate) whose bytes are already stored in source and partial cache,
        // rather than the current user preference: swapping WebM for MP4 breaks byte offsets.
        var variant = request.ToSelectionHint();
        _ = int.TryParse(UrlEx.TryGetQueryParameterValue(request.CurrentUrl, "itag"), out int itag);

        bool isForbiddenDriven = request.IsForbiddenDriven;

        // A URL issued for a different external IP (VPN/network node change) is rejected by the CDN regardless of client:
        // the client is not at fault and is not excluded; a fresh URL is acquired via standard soft refresh.
        bool isEgressMismatch = isForbiddenDriven
            && !Youtube.Utils.StreamUrlEgressGuard.Shared.IsBoundToCurrentEgress(request.CurrentUrl);
        bool blameClient = isForbiddenDriven && !isEgressMismatch;

        // Client whose URL just received an HTTP 403 from CDN (parameter c=...).
        string? failedClient = blameClient
            ? UrlEx.TryGetQueryParameterValue(request.CurrentUrl, "c")
            : null;

        if (isEgressMismatch)
        {
            ClearCdnForbiddenClients(trackId);
            Log.Warn($"[PlaybackEngine] 403 for {trackId}: URL is bound to ip=" +
                     $"{Youtube.Utils.StreamUrlEgressGuard.TryGetBoundIp(request.CurrentUrl)}, " +
                     $"current egress ip={Youtube.Utils.StreamUrlEgressGuard.Shared.ObservedIp}; client is not blamed");
        }

        try
        {
            SessionCacheStore.Invalidate(trackId);
            _youtube.InvalidateMemoryCache(trackId);

            long nowTick = Environment.TickCount64;
            var lastSoftRefresh = _lastSoftRefresh;
            bool hadRecentSoftRefresh = lastSoftRefresh is not null
                && string.Equals(lastSoftRefresh.TrackId, trackId, StringComparison.Ordinal)
                && (nowTick - lastSoftRefresh.Tick) < 60_000;

            string[] excludedClients = GetCdnForbiddenClients(trackId);

            // A 403 on a fresh URL (>15m left) indicates active CDN rejection rather than ordinary TTL expiry.
            bool isUrlFresh = blameClient
                && !string.IsNullOrEmpty(failedClient)
                && !UrlEx.IsUrlExpiredOrExpiringSoon(request.CurrentUrl, TimeSpan.FromMinutes(15));

            if (isUrlFresh && string.Equals(failedClient, Youtube.Utils.YoutubeClientNames.WebRemix, StringComparison.OrdinalIgnoreCase))
            {
                _youtube.ReportWebRemixCdnForbidden(trackId);
            }

            // One-shot GuestVisitorData rotation on fresh VISIONOS 403 before excluding VISIONOS:
            // an anonymous visitorData can occasionally land in YouTube's SABR/fexp cutoff bucket (52227522).
            var lastGuestRotation = _lastGuestVisitorRotation;
            bool rotatedForThisTrack = lastGuestRotation is not null
                && string.Equals(lastGuestRotation.TrackId, trackId, StringComparison.Ordinal)
                && (nowTick - lastGuestRotation.Tick) < GuestVisitorRotationCooldownMs;
            bool attemptedGuestVisitorRotation = false;
            if (isUrlFresh
                && !rotatedForThisTrack
                && string.Equals(failedClient, Youtube.Utils.YoutubeClientNames.VisionOs, StringComparison.OrdinalIgnoreCase))
            {
                attemptedGuestVisitorRotation = true;
                _lastGuestVisitorRotation = new TrackTimestamp(trackId, nowTick);

                await Youtube.Utils.YoutubeClientUtils
                    .EnsureGuestVisitorDataAsync(forceRefresh: true, ct: linked.Token)
                    .ConfigureAwait(false);

                Log.Info($"[PlaybackEngine] 403 on VISIONOS for {trackId}: rotated GuestVisitorData before excluding client");

                var rotatedDescriptor = await _youtube
                    .RefreshStreamAsync(track, false, linked.Token, variant, excludedClients.Length > 0 ? excludedClients : null,
                        request.ContentLength, itag)
                    .ConfigureAwait(false);

                if (_session.IsStaleOrCancelled(session, linked.Token))
                    return null;

                string? rotatedUrl = AcceptRefreshedUrl(request, rotatedDescriptor, trackId, "GuestVisitorRotation");
                if (rotatedUrl != null)
                {
                    Log.Info($"[PlaybackEngine] GuestVisitorData rotation returned new URL for {trackId}");
                    return rotatedUrl;
                }
            }

            // The first 403 for a near-expiry URL is usually TTL expiry: soft refresh using the same client.
            // A 403 on a fresh URL (>15m left), repeated 403, or failed VISIONOS rotation skips same-client retry.
            bool skipSameClientSoftRefresh = attemptedGuestVisitorRotation || isUrlFresh;

            bool clientRegisteredForbidden = false;
            if (blameClient && (hadRecentSoftRefresh || excludedClients.Length > 0 || skipSameClientSoftRefresh))
            {
                excludedClients = RegisterCdnForbiddenClient(trackId, failedClient);
                clientRegisteredForbidden = true;
            }

            if ((!hadRecentSoftRefresh && !skipSameClientSoftRefresh) || isEgressMismatch)
            {
                _lastSoftRefresh = new TrackTimestamp(trackId, nowTick);

                Log.Info($"[PlaybackEngine] {(isForbiddenDriven ? "403" : "TTL")} refresh: per-track caches invalidated for {trackId}");

                var descriptor = await _youtube
                    .RefreshStreamAsync(track, false, linked.Token, variant, excludedClients.Length > 0 ? excludedClients : null,
                        request.ContentLength, itag)
                    .ConfigureAwait(false);

                if (_session.IsStaleOrCancelled(session, linked.Token))
                    return null;

                string? softUrl = AcceptRefreshedUrl(request, descriptor, trackId, "Soft");
                if (softUrl != null)
                {
                    Log.Info($"[PlaybackEngine] Soft refresh returned new URL for {trackId}");
                    return softUrl;
                }

                if ((!isForbiddenDriven || UrlEx.IsUrlExpiredOrExpiringSoon(request.CurrentUrl))
                    && TryReopenChangedStream(track, request, descriptor, activeSource, session, linked.Token))
                    return null;
            }

            if (blameClient && !clientRegisteredForbidden)
                excludedClients = RegisterCdnForbiddenClient(trackId, failedClient);

            Log.Warn($"[PlaybackEngine] Escalating 403 refresh to force refresh (PoToken + client rotation) for {trackId}, " +
                     $"failed client: {failedClient ?? "-"}, " +
                     $"excluded clients: {(excludedClients.Length == 0 ? "-" : string.Join(",", excludedClients))}");
            _lastSoftRefresh = null;

            // After a CDN 403, force refresh always follows CDN-403 ordering (WEB first), even if the client
            // is unrecognized: ANDROID_VR as first choice almost guaranteed hits bot detection and gets quarantined for 2 hours.
            IReadOnlyList<string>? forcedExclusions = isForbiddenDriven || excludedClients.Length > 0
                ? excludedClients
                : null;

            var forcedDescriptor = await _youtube
                .RefreshStreamAsync(track, true, linked.Token, variant, forcedExclusions, request.ContentLength, itag)
                .ConfigureAwait(false);

            if (_session.IsStaleOrCancelled(session, linked.Token))
                return null;

            var forcedUrl = AcceptRefreshedUrl(request, forcedDescriptor, trackId, "Force");
            if (forcedUrl == null)
                TryReopenChangedStream(track, request, forcedDescriptor, activeSource, session, linked.Token);

            return forcedUrl;
        }
        catch (Exception) when (linked.IsCancellationRequested
                                || sessionToken.IsCancellationRequested
                                || !string.Equals(CurrentTrack?.Id, trackId, StringComparison.Ordinal))
        {
            Log.Debug($"[PlaybackEngine] URL refresh for {trackId} abandoned: cancelled or track switched");
            return null;
        }
        catch (Exception ex) when (ex is Youtube.Exceptions.VideoUnplayableException or Youtube.Exceptions.StreamUnavailableException)
        {
            Log.Warn($"[PlaybackEngine] URL refresh terminally unavailable for {trackId}: {ex.Message}");
            throw;
        }
        catch (Exception ex)
        {
            // Background URL refresh errors (e.g., transient network/VPN drops) must not kill or remove the playing track;
            // returning null allows CachingStreamSource to enter a waiting state until network recovers.
            Log.Warn($"[PlaybackEngine] URL refresh failed for {trackId} (non-fatal, awaiting network recovery): {ex.Message}");
            return null;
        }
    }

    private bool TryReopenChangedStream(
        TrackInfo track, StreamUrlRequest request, ResolvedStreamDescriptor? descriptor,
        Audio.Sources.CachingStreamSource? source, int session, CancellationToken ct)
    {
        if (descriptor is not { HasLiveUrl: true } replacement || MatchesSourceVariant(request, replacement))
            return false;

        lock (_playerDispatchLock)
        {
            if (_session.IsStaleOrCancelled(session, ct) || IsSealedFailedTrack(track.Id)
                || _automaticQualityRecoverySession == session || CurrentTrack?.Id != track.Id
                || !ReferenceEquals(_player.GetActivePipeline()?.Source, source)
                || (source != null && (source.TrackId != track.Id
                    || (request.Kind == StreamUrlRequestKind.Refresh && source.CurrentUrl != request.CurrentUrl)
                    || (request.Kind == StreamUrlRequestKind.Acquire && !string.IsNullOrEmpty(source.CurrentUrl)))))
                return false;

            var position = CurrentPosition;
            int replacementSession = BeginNewSession();
            _automaticQualityRecoverySession = replacementSession;
            Log.Info($"[PlaybackEngine] Reopening changed stream at {position}: {replacement}");
            EnqueueCommand(new SwitchQualityCommand(track, position, replacement.Format, replacement.BitrateKbps,
                replacementSession, replacement));
            return true;
        }
    }

    /// <summary>
    /// Obtains a continuation URL for the stream variant of partial-cache source.
    /// </summary>
    /// <param name="request">Source request with <see cref="StreamUrlRequestKind.Acquire"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Live URL or <c>null</c>.</returns>
    private async ValueTask<string?> AcquireUrlCallbackAsync(StreamUrlRequest request, CancellationToken ct)
    {
        // Continuation URL is requested for the source variant (partial cache), not for the track preference:
        // otherwise a WebM cache receives an MP4 URL, the guard rejects it, and playback stalls indefinitely.
        string trackId = request.TrackId;

        var primed = Volatile.Read(ref _lastPrimedContinuation);
        if (primed != null
            && string.Equals(primed.TrackId, trackId, StringComparison.Ordinal)
            && request.IsCompatible(primed.Format, primed.ContentLength)
            && !UrlEx.IsUrlExpiredOrExpiringSoon(primed.Url)
            && Youtube.Utils.StreamUrlEgressGuard.Shared.IsBoundToCurrentEgress(primed.Url)
            && Environment.TickCount64 - primed.TimestampTicks < 60_000)
        {
            return primed.Url;
        }

        var track = await TryResolveActiveTrackForCallbackAsync(trackId, ct).ConfigureAwait(false);
        if (track == null) return null;

        try
        {
            var task = GetOrStartContinuationUrlAcquisitionAsync(
                track,
                request.ToSelectionHint(),
                request.ContentLength);
            var result = await task.WaitAsync(ct).ConfigureAwait(false);
            return result?.Url;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception) when (!string.Equals(CurrentTrack?.Id, trackId, StringComparison.Ordinal))
        {
            return null;
        }
        catch (Exception ex) when (ex is Youtube.Exceptions.VideoUnplayableException or Youtube.Exceptions.StreamUnavailableException)
        {
            Log.Warn($"[PlaybackEngine] Acquire URL terminally unavailable for {trackId}: {ex.Message}");
            throw;
        }
        catch (Exception ex)
        {
            Log.Debug($"[PlaybackEngine] Acquire URL skipped for {trackId}: {ex.Message}");
            return null;
        }
    }

    #endregion

    #region Partial Cache Fast Start

    private static int ComputePartialCacheBootstrapBytes(int bitrateKbps)
    {
        double bitrateBytesPerSec = Math.Max(1, bitrateKbps) * 1000.0 / 8.0;
        int bytes = (int)Math.Ceiling(bitrateBytesPerSec * PartialCacheBootstrapTargetMs / 1000.0);
        return Math.Clamp(bytes, PartialCacheBootstrapMinBytes, PartialCacheBootstrapMaxBytes);
    }

    private static AudioCacheEntry? TryGetPartialBootstrapCache(TrackInfo track, StreamSelectionHint requested, TimeSpan? seekPosition)
    {
        if (seekPosition is { TotalMilliseconds: > 0 })
            return null;

        var cacheManager = AudioSourceFactory.GlobalCache;
        if (cacheManager == null)
            return null;

        int requiredBytes = ComputePartialCacheBootstrapBytes(requested.HasBitrate ? requested.BitrateKbps : 160);
        return cacheManager.FindBestStartupCache(track.Id, requiredBytes, requested);
    }

    private bool TryAttachPrimedContinuationUrlToActiveSource(TrackInfo track, string url)
    {
        if (_disposed || string.IsNullOrWhiteSpace(url))
            return false;

        var current = CurrentTrack;
        if (current == null || !string.Equals(current.Id, track.Id, StringComparison.Ordinal))
            return false;

        var pipeline = _player.GetActivePipeline();
        if (pipeline?.Source is not Audio.Sources.CachingStreamSource cachingSource)
            return false;

        if (cachingSource.TryAttachContinuationUrl(url))
        {
            Log.Debug($"[PlaybackEngine] Primed continuation URL attached to live source: {track.Id}");
            return true;
        }

        return false;
    }

    private async Task PrimeContinuationUrlAsync(
        TrackInfo track,
        AudioCacheEntry expectedEntry,
        CancellationToken ct)
    {
        try
        {
            if (ct.IsCancellationRequested || IsSealedFailedTrack(track.Id))
                return;

            if (TryGetCompatibleContinuationUrl(track, expectedEntry, out var existingUrl))
            {
                TryAttachPrimedContinuationUrlToActiveSource(track, existingUrl);
                return;
            }

            var result = await GetOrStartContinuationUrlAcquisitionAsync(
                    track,
                    new StreamSelectionHint(expectedEntry.Format, expectedEntry.Bitrate),
                    expectedEntry.TotalSize)
                .WaitAsync(ct)
                .ConfigureAwait(false);

            if (result == null || string.IsNullOrEmpty(result.Value.Url))
                return;

            if (!IsContinuationVariantCompatible(expectedEntry, result.Value.Format, result.Value.Bitrate, result.Value.Size))
            {
                Log.Warn($"[PlaybackEngine] Continuation priming variant mismatch for {track.Id}: " +
                         $"expected={expectedEntry.Format}/{expectedEntry.Bitrate}kbps/{expectedEntry.TotalSize}B, " +
                         $"actual={result.Value.Format}/{result.Value.Bitrate}kbps/{result.Value.Size}B");
                return;
            }

            Volatile.Write(
                ref _lastPrimedContinuation,
                new PrimedContinuationEntry(
                    track.Id,
                    result.Value.Format,
                    result.Value.Size,
                    result.Value.Url,
                    Environment.TickCount64));

            TryAttachPrimedContinuationUrlToActiveSource(track, result.Value.Url);

            if (float.IsFinite(result.Value.IntegratedLufs))
            {
                CommitIntegratedLufs(
                    track.Id,
                    result.Value.IntegratedLufs,
                    LoudnessSource.YoutubePerceptual);

                UpdateRunningPipelineGain(track.Id, result.Value.IntegratedLufs);
            }

            Log.Info($"[PlaybackEngine] Partial-cache continuation primed: {track.Id} " +
                     $"({result.Value.Codec.ToDisplayName()}/{result.Value.Bitrate}kbps)");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Debug($"[PlaybackEngine] Continuation priming skipped for {track.Id}: {ex.Message}");
        }
    }

    #endregion

    #region Cache & Metadata Helpers

    /// <summary>Finds the same physically valid, plausible variant for playback and local library search.</summary>
    internal static AudioCacheEntry? FindCompleteCacheForPlayback(
        AudioCacheManager cache, TrackInfo track, StreamSelectionHint requested)
    {
        AudioCacheEntry? entry;
        if (requested.HasFormat && requested.HasBitrate)
        {
            string key = AudioSourceFactory.BuildCacheKey(track.Id, requested.Format!.Value, requested.BitrateKbps);
            entry = cache.GetCompleteEntry(key);
        }
        else
        {
            string rawId = track.GetRawId();
            if (requested.HasFormat)
            {
                entry = FindBestCompleteCacheForFormatCore(cache, track.Id, requested.Format!.Value);
                if (entry == null && rawId != track.Id)
                    entry = FindBestCompleteCacheForFormatCore(cache, rawId, requested.Format.Value);
            }
            else
            {
                entry = cache.FindBestCache(track.Id);
                if (entry == null && rawId != track.Id)
                    entry = cache.FindBestCache(rawId);
            }
        }

        return entry != null && IsCacheSizePlausible(entry, track.Duration) ? entry : null;
    }

    private static AudioCacheEntry? FindBestCompleteCacheForFormatCore(
        AudioCacheManager cache,
        string id,
        AudioFormat format)
    {
        var cachedFormats = cache.GetCachedFormats(id);
        int bestBitrate = -1;

        for (int i = 0; i < cachedFormats.Count; i++)
        {
            var (fmt, bitrate) = cachedFormats[i];
            if (fmt == format && bitrate > bestBitrate)
                bestBitrate = bitrate;
        }

        if (bestBitrate < 0)
            return null;

        string key = AudioSourceFactory.BuildCacheKey(id, format, bestBitrate);
        var entry = cache.GetCacheInfo(key);
        return entry is { IsComplete: true } ? entry : null;
    }

    /// <summary>
    /// Returns <c>true</c> if the candidate stream maps to the exact same format and normalized bitrate cache bucket
    /// as the requested partial-cache variant.
    /// </summary>
    internal static bool IsSameCacheBucket(
        StreamSelectionHint requested,
        AudioFormat candidateFormat,
        int candidateBitrateKbps) =>
        requested.HasFormat
        && requested.HasBitrate
        && candidateFormat == requested.Format
        && candidateBitrateKbps > 0
        && AudioConstants.NormalizeBitrate(candidateBitrateKbps) == AudioConstants.NormalizeBitrate(requested.BitrateKbps);

    internal static bool IsContinuationVariantCompatible(
        AudioCacheEntry expectedEntry,
        AudioFormat format,
        int bitrate,
        long contentLength = 0)
    {
        if (format == AudioFormat.Unknown)
            return false;

        if (format != expectedEntry.Format)
            return false;

        if (contentLength > 0 && expectedEntry.TotalSize > 0 && contentLength != expectedEntry.TotalSize)
            return false;

        if (bitrate <= 0 || expectedEntry.Bitrate <= 0)
            return true;

        string candidateKey = AudioSourceFactory.BuildCacheKey(
            expectedEntry.TrackId,
            format,
            bitrate);

        return string.Equals(candidateKey, expectedEntry.CacheKey, StringComparison.Ordinal);
    }

    private bool TryGetCompatibleContinuationUrl(
        TrackInfo track,
        AudioCacheEntry expectedEntry,
        out string url)
    {
        url = string.Empty;

        var manifest = SessionCacheStore.GetManifest(track.Id);

        if (manifest != null && IsContinuationUrlLikelyFresh(manifest))
        {
            for (int i = 0; i < manifest.Variants.Count; i++)
            {
                var variant = manifest.Variants[i];
                if (IsContinuationVariantCompatible(expectedEntry, variant.Format, variant.Bitrate / 1000, variant.Clen)
                    && !UrlEx.IsUrlExpiredOrExpiringSoon(variant.Url)
                    && !AudioCacheManager.HasDifferentStreamItag(expectedEntry.OriginalUrl, variant.Url))
                {
                    url = variant.Url;
                    return true;
                }
            }
        }

        var descriptor = _youtube.TryGetCachedStreamDescriptor(
            track.Id,
            expectedEntry.Format,
            expectedEntry.Bitrate);

        if (descriptor is { HasLiveUrl: true } d &&
            IsContinuationVariantCompatible(expectedEntry, d.Format, d.BitrateKbps, d.ContentLengthBytes)
            && !AudioCacheManager.HasDifferentStreamItag(expectedEntry.OriginalUrl, d.Url))
        {
            if (d.ExpireUtc == default || DateTime.UtcNow.AddMinutes(5) < d.ExpireUtc)
            {
                url = d.Url;
                return true;
            }
        }

        return false;
    }

    private static bool IsContinuationUrlLikelyFresh(
        TrackManifestEntry manifest,
        int safetyBufferMinutes = 5)
    {
        if (manifest.ExpireUtc == default || manifest.ExpireUtc == DateTime.MinValue)
            return true;

        return DateTime.UtcNow.AddMinutes(safetyBufferMinutes) < manifest.ExpireUtc;
    }

    private static AudioCacheEntry? FindNormalizationCacheEntry(string trackId)
    {
        var cache = AudioSourceFactory.GlobalCache;
        if (cache == null || string.IsNullOrEmpty(trackId))
            return null;

        return cache.FindBestCacheByTrackId(trackId) ?? cache.FindBestStartupCache(trackId, 0);
    }

    private static void TryEnrichIntegratedLufsFromLocalSources(TrackInfo track)
    {
        if (track.HasIntegratedLufs)
            return;

        var manifest = SessionCacheStore.GetManifest(track.Id);
        if (manifest is null)
            return;

        if (!float.IsFinite(manifest.IntegratedLufs))
            return;

        track.SetIntegratedLufs(
            manifest.IntegratedLufs,
            LoudnessSource.YoutubePerceptual);

        AudioSourceFactory.GlobalCache.TryUpdateIntegratedLufs(
            track.Id,
            manifest.IntegratedLufs,
            LoudnessSource.YoutubePerceptual);

        Log.Debug($"[PlaybackEngine] Enriched LUFS from SessionCache: {track.Id} → {manifest.IntegratedLufs:F2} LUFS");
    }

    /// <summary>
    /// Validates whether the cached file size is plausible for the specified track duration.
    /// </summary>
    /// <param name="entry">The cache entry.</param>
    /// <param name="duration">The track duration from metadata.</param>
    /// <returns><c>true</c> if the file size conforms to codec physics.</returns>
    internal static bool IsCacheSizePlausible(AudioCacheEntry entry, TimeSpan duration)
    {
        if (duration <= TimeSpan.FromSeconds(5))
            return entry.TotalSize > 32 * 1024;

        int bitrate = entry.Bitrate > 0 ? entry.Bitrate : 128;
        long minExpectedBytes = (long)(duration.TotalSeconds * bitrate * 1000.0 / 8.0 * 0.50);
        return entry.TotalSize >= minExpectedBytes;
    }

    #endregion
}
