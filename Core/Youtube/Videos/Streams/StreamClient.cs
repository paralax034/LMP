using System.Globalization;
using System.Runtime.CompilerServices;
using LMP.Core.Youtube.Bridge;
using LMP.Core.Youtube.Bridge.Common;
using LMP.Core.Youtube.Bridge.NToken;
using LMP.Core.Youtube.Bridge.PoToken;
using LMP.Core.Youtube.Bridge.SigCipher;
using LMP.Core.Youtube.Exceptions;
using LMP.Core.Youtube.Utils;
using LMP.Core.Youtube.Videos.ClosedCaptions;

namespace LMP.Core.Youtube.Videos.Streams;

/// <summary>
/// Provides access to YouTube video media streams.
/// <para>
/// <b>Cache strategy (3-level):</b>
/// </para>
/// <list type="number">
///   <item>
///     <b>Disk manifest cache</b> (<see cref="SessionCacheStore"/>):
///     The full manifest (all variants) is saved to disk after the first API call.
///     Persists across application restarts. Invalidated on HTTP 403/410 during probe.
///   </item>
///   <item>
///     <b>Network resolve</b>: Only if disk cache is empty or probe failed.
///     Single API call → full manifest → written to disk.
///   </item>
///   <item>
///     <b>CDN connection pre-warming</b>: TCP+TLS prewarm to known CDN nodes
///     in parallel with the API call.
///   </item>
/// </list>
/// </summary>
public sealed class StreamClient
{
    private readonly VideoController _controller;
    private readonly NTokenDecryptor _nTokenDecryptor;
    private readonly SigCipherDecryptor _sigCipherDecryptor;
    private readonly PlayerContextManager _playerContextManager;
    private readonly Func<bool>? _isAuthenticatedCheck;
    private readonly PoTokenProvider? _poTokenProvider;

    /// <summary>
    /// Creates an instance of StreamClient.
    /// </summary>
    public StreamClient(
        HttpClient http,
        NTokenDecryptor nTokenDecryptor,
        SigCipherDecryptor sigCipherDecryptor,
        Func<bool>? isAuthenticatedCheck = null,
        PoTokenProvider? poTokenProvider = null)
    {
        _nTokenDecryptor = nTokenDecryptor;
        _sigCipherDecryptor = sigCipherDecryptor;
        _isAuthenticatedCheck = isAuthenticatedCheck;
        _playerContextManager = sigCipherDecryptor.PlayerManager;
        _controller = new VideoController(http, _playerContextManager);
        _poTokenProvider = poTokenProvider;
    }

    /// <summary>
    /// Generates audio streams from raw YouTube response data.
    /// Audio-only streams have absolute priority. Muxed streams (video + audio, e.g., itag 18)
    /// are attached exclusively as an emergency fallback if audio-only streams are missing (SABR block).
    /// </summary>
    private async IAsyncEnumerable<IStreamInfo> GetAudioStreamInfosAsync(
      VideoId videoId,
      IEnumerable<IStreamData> streamDatas,
      string? clientName,
      [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var rawList = streamDatas as IReadOnlyList<IStreamData> ?? streamDatas.ToList();

        // Check if there is at least one audio-only stream with an available URL or signature,
        // and immediately trigger speculative TCP+TLS pre-warming of the CDN host BEFORE PoToken generation and sig/n decryption.
        bool hasPureAudioStreams = false;
        string? earlyCdnUrl = null;
        for (int i = 0; i < rawList.Count; i++)
        {
            var s = rawList[i];
            if (s.MimeType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true
                && (!string.IsNullOrEmpty(s.Url) || !string.IsNullOrEmpty(s.Signature)))
            {
                hasPureAudioStreams = true;
                if (earlyCdnUrl is null && !string.IsNullOrEmpty(s.Url))
                {
                    earlyCdnUrl = s.Url;
                }
            }
        }

        bool skipPoToken = clientName is YoutubeClientNames.TvSamsung
            or YoutubeClientNames.VisionOs
            or YoutubeClientNames.AndroidVr;

        // Trigger speculative CDN host pre-warming ONLY if a cold BotGuard initialization (~800 ms)
        // or cold QuickJS compilation (~5-1000 ms) is ahead. When both contexts are already warm (fast-mint = 2 ms),
        // Range 0-65535 starts in ~10 ms, and a parallel /generate_204 merely creates a duplicate cold socket.
        bool expectsColdCryptoDelay = !_sigCipherDecryptor.IsInitialized
            || (!_nTokenDecryptor.IsInitialized)
            || (_poTokenProvider != null && !skipPoToken && !_poTokenProvider.HasActiveContext);

        if (expectsColdCryptoDelay
            && !string.IsNullOrEmpty(earlyCdnUrl)
            && !skipPoToken)
        {
            CdnConnectionPreWarmer.PreWarmHost(SharedHttpClient.Instance, earlyCdnUrl, cancellationToken);
        }

        // Declarative n-token decryption rule by client — avoids blind HEAD probe with wrong User-Agent.
        bool requiresNTokenDecryption = clientName is YoutubeClientNames.Web
            or YoutubeClientNames.WebRemix
            or YoutubeClientNames.TvSamsung
            or YoutubeClientNames.Tv;

        string? pot = null;

        if (_poTokenProvider != null && !skipPoToken)
        {
            try
            {
                pot = await _poTokenProvider
                    .GetContentTokenAsync(videoId.Value, cancellationToken)
                    .ConfigureAwait(false);

                if (!string.IsNullOrEmpty(pot))
                    Log.Debug($"[StreamClient] PoToken ready ({pot.Length} chars)");
                else
                    Log.Warn("[StreamClient] PoToken unavailable — proceeding without");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log.Warn($"[StreamClient] PoToken fetch failed: {ex.GetType().Name} — proceeding without");
            }
        }

        // Local memoization of the decrypted (and failed) n-token / sig solver state within a single PlayerResponse
        // (all audio streams in the same response share the same input n parameter and player solver).
        string? lastRawNToken = null;
        string? lastDecryptedNToken = null;
        string? lastFailedRawNToken = null;
        bool sigSolverFailed = false;

        for (int i = 0; i < rawList.Count; i++)
        {
            var streamData = rawList[i];
            cancellationToken.ThrowIfCancellationRequested();

            var itag = streamData.Itag;
            if (itag is null) continue;

            var mimeType = streamData.MimeType;
            if (string.IsNullOrEmpty(mimeType))
                continue;

            bool isAudioOnly = mimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);

            // Executing a network HEAD request costing 1.5-2 seconds just to get a guaranteed HTTP 403 is pointless:
            bool isMuxedFallback = !hasPureAudioStreams
                                 && mimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
                                 && streamData.AudioChannels > 0
                                 && !string.IsNullOrWhiteSpace(streamData.AudioCodec);

            if (!isAudioOnly && !isMuxedFallback)
                continue;

            var audioCodec = streamData.AudioCodec;
            if (string.IsNullOrWhiteSpace(audioCodec)) continue;

            var url = streamData.Url;
            if (string.IsNullOrWhiteSpace(url)) continue;

            if (!string.IsNullOrWhiteSpace(streamData.Signature))
            {
                if (sigSolverFailed)
                {
                    continue;
                }

                Log.Debug($"[StreamClient] itag={itag} needs signature decryption");
                try
                {
                    var decryptedSig = await _sigCipherDecryptor.DecipherAsync(
                        streamData.Signature, cancellationToken).ConfigureAwait(false);

                    if (string.IsNullOrWhiteSpace(decryptedSig)
                        || string.Equals(decryptedSig, streamData.Signature, StringComparison.Ordinal))
                    {
                        sigSolverFailed = true;
                        Log.Error($"[StreamClient] itag={itag} sig decryption returned unchanged/empty signature — skipping stream");
                        continue;
                    }

                    var sigParam = streamData.SignatureParameter ?? "sig";
                    url = UrlEx.SetQueryParameter(url, sigParam, decryptedSig);
                    Log.Debug($"[StreamClient] itag={itag} sig decrypted");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    sigSolverFailed = true;
                    Log.Error($"[StreamClient] itag={itag} sig decryption failed: {ex.GetType().Name}");
                    continue;
                }
            }

            var nToken = UrlEx.TryGetQueryParameterValue(url, "n");
            const bool hasEncryptedNToken = false;

            if (!string.IsNullOrEmpty(nToken) && requiresNTokenDecryption)
            {
                if (lastFailedRawNToken is not null && string.Equals(nToken, lastFailedRawNToken, StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    string decryptedN;
                    if (lastDecryptedNToken != null && string.Equals(nToken, lastRawNToken, StringComparison.Ordinal))
                    {
                        decryptedN = lastDecryptedNToken;
                    }
                    else
                    {
                        decryptedN = await _nTokenDecryptor.DecryptAsync(
                            nToken, contextId: videoId.Value, ct: cancellationToken).ConfigureAwait(false);
                        if (string.IsNullOrEmpty(decryptedN) || string.Equals(decryptedN, nToken, StringComparison.Ordinal))
                        {
                            lastFailedRawNToken = nToken;
                            Log.Error($"[StreamClient] itag={itag} n-token decryption returned unchanged/empty token — skipping stream");
                            continue;
                        }
                        lastRawNToken = nToken;
                        lastDecryptedNToken = decryptedN;
                    }

                    url = UrlEx.SetQueryParameter(url, "n", decryptedN);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    lastFailedRawNToken = nToken;
                    Log.Error($"[StreamClient] itag={itag} n-token decryption failed: {ex.GetType().Name} — skipping stream");
                    continue;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            var urlSpan = url.AsSpan();
            if (urlSpan.Contains("ump=".AsSpan(), StringComparison.Ordinal))
                url = UrlEx.RemoveQueryParameter(url, "ump");

            urlSpan = url.AsSpan();
            if (urlSpan.Contains("alr=".AsSpan(), StringComparison.Ordinal))
                url = UrlEx.RemoveQueryParameter(url, "alr");

            urlSpan = url.AsSpan();
            if (urlSpan.Contains("srfvp=".AsSpan(), StringComparison.Ordinal))
                url = UrlEx.RemoveQueryParameter(url, "srfvp");

            if (!string.IsNullOrEmpty(pot))
            {
                url = UrlEx.SetQueryParameter(url, "pot", pot);
            }
            else if (url.AsSpan().Contains("pot=".AsSpan(), StringComparison.Ordinal))
            {
                url = UrlEx.RemoveQueryParameter(url, "pot");
            }

            Log.Debug($"[StreamClient] itag={itag} FINAL URL ready.");

            var contentLength = streamData.ContentLength ?? 0;
            if (contentLength == 0)
            {
                var clenStr = UrlEx.TryGetQueryParameterValue(url, "clen");
                if (clenStr != null && long.TryParse(clenStr, out var clenVal))
                {
                    contentLength = clenVal;
                }
                else if (streamData.Bitrate.HasValue)
                {
                    double durationSec = 0;
                    var durStr = UrlEx.TryGetQueryParameterValue(url, "dur");
                    if (durStr != null && double.TryParse(durStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var durVal))
                    {
                        durationSec = durVal;
                    }

                    if (durationSec <= 0) durationSec = 180;
                    contentLength = (long)Math.Ceiling(streamData.Bitrate.Value * durationSec / 8.0);
                }
            }

            if (contentLength == 0) continue;

            var container = streamData.Container is { } c ? new Container(c) : (Container?)null;
            if (container is null) continue;

            var bitrate = streamData.Bitrate is { } b ? new Bitrate(b) : (Bitrate?)null;
            if (bitrate is null) continue;

            int channels = streamData.AudioChannels;
            if (channels > 2) continue;

            Language? audioLanguage = null;
            if (!string.IsNullOrWhiteSpace(streamData.AudioLanguageCode))
            {
                audioLanguage = new Language(
                    streamData.AudioLanguageCode,
                    streamData.AudioLanguageName ?? "");
            }

            yield return new AudioOnlyStreamInfo(
                itag.Value,
                url,
                container.Value,
                new FileSize(contentLength),
                bitrate.Value,
                audioCodec,
                audioLanguage,
                streamData.IsAudioLanguageDefault,
                hasEncryptedNToken,
                channels);
        }
    }

    /// <summary>
    /// Gets the stream manifest for a video.
    /// <para>
    /// <b>Always hits the network.</b> Caching is performed by the caller
    /// (<see cref="SessionCacheStore.RecordManifest"/>).
    /// This separation of concerns guarantees that StreamClient
    /// does not mix full and incomplete manifests.
    /// </para>
    /// </summary>
    /// <param name="videoId">Video ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="forceRefresh">Forced refresh after CDN 403: without WEB_REMIX priority.</param>
    /// <param name="excludedClients">Clients whose URLs were rejected by CDN with HTTP 403; excluded from the fallback chain.</param>
    /// <returns>Manifest containing all available audio streams.</returns>
    public async ValueTask<StreamManifest> GetManifestAsync(
        VideoId videoId,
        CancellationToken cancellationToken = default,
        bool forceRefresh = false,
        IReadOnlyList<string>? excludedClients = null)
    {
        bool isAuth = _isAuthenticatedCheck?.Invoke() ?? false;
        bool preferWebRemix = !forceRefresh
            && (isAuth || (YoutubeClientUtils.IsVpnActive && _poTokenProvider?.HasActiveContext == true));

        List<string>? activeExcluded = excludedClients is not null ? [.. excludedClients] : null;
        List<string>? decryptionFailedClients = null;

        while (true)
        {
            PlayerResponse playerResponse;
            string clientName;
            try
            {
                (playerResponse, clientName) = await _controller.GetPlayerResponseWithFallbackAsync(
                    videoId,
                    cancellationToken,
                    isAuthenticated: isAuth,
                    preferWebRemix: preferWebRemix,
                    forceMobilePriority: forceRefresh,
                    excludedClients: activeExcluded).ConfigureAwait(false);
            }
            catch (StreamUnavailableException ex)
                when (ex.Reason == StreamUnavailableReason.Forbidden403
                      && excludedClients is null
                      && decryptionFailedClients is { Count: > 0 })
            {
                throw new VideoUnplayableException(
                    $"No decrypted audio streams available for {videoId} (failed clients: {string.Join(", ", decryptionFailedClients)})",
                    videoId.Value);
            }

            if (!playerResponse.IsPlayable)
            {
                throw new VideoUnplayableException(
                    $"Video {videoId} is not playable: {playerResponse.PlayabilityError}");
            }

            var streams = new List<IStreamInfo>(playerResponse.Streams.Count);
            await foreach (var stream in GetAudioStreamInfosAsync(videoId, playerResponse.Streams, clientName, cancellationToken).ConfigureAwait(false))
            {
                streams.Add(stream);
            }

            if (streams.Count > 0)
            {
                return new StreamManifest(streams, playerResponse.PerceptualLoudnessDb);
            }

            decryptionFailedClients ??= [];
            decryptionFailedClients.Add(clientName);
            activeExcluded ??= [];
            if (!activeExcluded.Contains(clientName, StringComparer.OrdinalIgnoreCase))
            {
                activeExcluded.Add(clientName);
            }

            Log.Warn($"[StreamClient] [{videoId}] Client '{clientName}' yielded 0 usable decrypted audio streams — falling back to next client");
        }
    }

    /// <summary>
    /// Invalidates signatureTimestamp in the player context manager cache.
    /// </summary>
    public void InvalidateCipherManifest()
    {
        _controller.InvalidateSignatureTimestamp();
        Log.Debug("[StreamClient] SignatureTimestamp invalidated via controller");
    }
}