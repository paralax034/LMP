using LMP.Core.Audio.Interfaces;
using LMP.Core.Audio.Parsers;

namespace LMP.Core.Audio.Sources;

internal sealed partial class CachingStreamSource
{
    // --- InitializeAsync ---

    /// <inheritdoc/>
    public async ValueTask<bool> InitializeAsync(CancellationToken ct = default)
    {
        using var owner = _resourceUsers.Enter();
        if (!owner.IsHeld || _disposed) return false;
        if (_initialized) return true;

        try
        {
            Log.Info($"[CachingSource] Initialize: track={_trackId}, cacheKey={_cacheKey}, " +
                     $"format={_format}, codec={Codec}, bitrate={_bitrate}kbps, " +
                     $"contentLength={_contentLength}, " +
                     $"hasInitialUrl={!string.IsNullOrWhiteSpace(_currentUrl)}");

            CancellationToken lifetimeToken;
            lock (_epochLock)
            {
                if (_disposed) return false;
                if (!_leaseAcquired)
                {
                    _cacheManager.AcquireLease(_cacheKey);
                    _leaseAcquired = true;
                }
                _lifetimeCts ??= new CancellationTokenSource();
                lifetimeToken = _lifetimeCts.Token;
                InitializeFirstEpoch();
            }

            _cacheEntry = _cacheManager.CreateOrUpdate(
                _cacheKey, _trackId, _currentUrl, _contentLength, _format,
                AudioSourceFactory.GetCodecForFormat(_format), _bitrate,
                alignmentBytes: _requestAlignmentBytes);

            Log.Debug($"[CachingSource] Cache entry: downloaded={_cacheEntry.DownloadedBytes}, " +
                      $"total={_cacheEntry.TotalSize}, complete={_cacheEntry.IsComplete}, " +
                      $"alignment={_cacheEntry.AlignmentBytes}");

            if (_cacheEntry.DownloadedBytes > 0)
            {
                _requestAlignmentBytes = Math.Max(4096, _cacheEntry.AlignmentBytes);
                Log.Info($"[CachingSource] Resuming: {_cacheEntry.DownloadedBytes}/{_cacheEntry.TotalSize} bytes");
            }

            using var initCts = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetimeToken);
            var initToken = initCts.Token;

            int initialBytes = Math.Min(
                _config.InitialPrebufferBytes,
                (int)Math.Min(_contentLength, int.MaxValue));

            bool hasLocalBootstrap = HasLocalInitialBootstrapData(initialBytes);

            if (!hasLocalBootstrap)
            {
                if (string.IsNullOrWhiteSpace(_currentUrl))
                {
                    bool urlReady = await EnsureUrlAvailableAsync(initToken)
                        .ConfigureAwait(false);
                    if (!urlReady)
                        throw new InvalidOperationException(
                            "Failed to acquire continuation URL for source initialization");
                }

                // Cold network startup: fetch StartupPrefetchBytes in the single critical Range GET
                // so BufferedAheadMs clears the warmup threshold in 1 RTT without forcing a deferred resume.
                int startupTarget = Math.Max(initialBytes, _config.StartupPrefetchBytes);
                int coldFetchBytes = (int)Math.Min(
                    Math.Min(startupTarget, _config.MaxRequestSizeBytes),
                    _contentLength);

                await EnsureRangeAsync(0, coldFetchBytes, initToken, isCritical: true)
                    .ConfigureAwait(false);
            }
            else
            {
                Log.Debug($"[CachingSource] Local bootstrap prefix is sufficient: {initialBytes} bytes");
            }

            lock (_epochLock)
            {
                if (_disposed) return false;
                _readStream = new AsyncCachingReadStream(this);
                _parser = CreateParser(_readStream);
            }

            if (!await _parser.ParseHeadersAsync(initToken).ConfigureAwait(false))
                throw new InvalidOperationException("Failed to parse container headers");

            lock (_epochLock)
            {
                if (_disposed) return false;
                Codec = _parser.Codec;
                _cacheEntry.Codec = Codec;
                _cacheEntry.DurationMs = _parser.DurationMs;
                _cacheEntry.Bitrate = _bitrate;
                _initialized = true;
            }

            Log.Info($"[CachingSource] Parser ready: track={_trackId}, codec={Codec}, " +
                     $"sampleRate={SampleRate}, channels={Channels}, duration={DurationMs}ms");

            // PreloadLoopAsync starts immediately without initial delay and drives startup prefetching.
            _ = Task.Run(
                () => PreloadLoopAsync(lifetimeToken), lifetimeToken);

            Log.Info($"[CachingSource] Initialized: duration={DurationMs}ms, " +
                     $"cached={_cacheEntry.DownloadProgress:F0}%");
            return true;
        }
        catch (Exceptions.CdnUnavailableException)
        {
            // Pass through unchanged to add host to CdnBlacklist and perform failover retry
            throw;
        }
        catch (Exceptions.UrlExpiredException)
        {
            throw;
        }
        catch (Exceptions.ChunkDownloadFatalException)
        {
            throw;
        }
        catch (Youtube.Exceptions.VideoUnplayableException)
        {
            throw;
        }
        catch (Youtube.Exceptions.StreamUnavailableException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error($"[CachingSource] Init failed: {ex.Message}", ex);
            return false;
        }
    }

    // --- Bootstrap Check ---

    /// <summary>
    /// Checks whether enough locally available data exists from the beginning of the file
    /// for a safe bootstrap start of the parser/decoder without making a network request.
    /// </summary>
    /// <param name="initialBytes">Minimum starting prefix size in bytes.</param>
    /// <returns>
    /// <c>true</c> if the contiguous local prefix starting from position 0 is sufficient;
    /// otherwise, <c>false</c>.
    /// </returns>
    private bool HasLocalInitialBootstrapData(int initialBytes)
    {
        if (_cacheEntry == null || initialBytes <= 0)
            return false;

        long contiguous = _cacheEntry.GetContiguousDownloadedBytesFrom(0);
        return contiguous >= initialBytes;
    }

    // --- Parser Factory ---

    /// <summary>Selects the container parser based on the track format.</summary>
    private IContainerParser CreateParser(Stream stream) => _format switch
    {
        AudioFormat.WebM or AudioFormat.Ogg => new WebMContainerParser(stream),
        AudioFormat.Mp4 => new Mp4ContainerParser(stream),
        _ => throw new NotSupportedException($"Format not supported: {_format}")
    };
}