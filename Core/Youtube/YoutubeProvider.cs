using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LMP.Core.Audio.Cache;
using LMP.Core.Audio.Interfaces;
using LMP.Core.Youtube.Bridge.NToken;
using LMP.Core.Youtube.Bridge.PoToken;
using LMP.Core.Youtube.Bridge.SigCipher;
using LMP.Core.Youtube.Exceptions;
using LMP.Core.Youtube.Music;
using LMP.Core.Youtube.Playlists;
using LMP.Core.Youtube.Search;
using LMP.Core.Youtube.Utils;
using LMP.Core.Youtube.Videos;
using LMP.Core.Youtube.Videos.ClosedCaptions;
using LMP.Core.Youtube.Videos.Streams;

namespace LMP.Core.Youtube;

/// <summary>
/// Central integration provider for YouTube and YouTube Music.
/// Coordinates API operations, token deciphering, search, playlists, and session stream cache management.
/// </summary>
public partial class YoutubeProvider : IDisposable
{
    #region Fields & Dependencies

    private readonly NetworkManager _networkManager;
    private readonly NTokenDecryptor _nTokenDecryptor;
    private readonly SigCipherDecryptor _sigCipherDecryptor;
    private readonly TrackRegistry _trackRegistry;
    private readonly LibraryService? _libraryService;
    private PoTokenProvider? _poTokenProvider;

    /// <summary>
    /// Global authorization service via session cookies.
    /// </summary>
    public readonly CookieAuthService AuthService = null!;

    /// <summary>
    /// RAM cache for full manifests. Key = trackId (with yt_ prefix).
    /// Mirrors the disk-based SessionCacheStore for instant access within the current session.
    /// </summary>
    private readonly ConcurrentDictionary<string, StreamManifest> _manifestRamCache = new(StringComparer.Ordinal);

    private YoutubeClient _youtube = null!;
    private volatile bool _disposed;

    private readonly Lock _forceRefreshLock = new();
    private readonly Dictionary<string, long> _recentForceRefreshTracks = new(StringComparer.Ordinal);
    private const long GlobalResetWindowMs = 60_000;
    private const int GlobalResetDistinctTrackThreshold = 3;

    private readonly Dictionary<string, long> _webRemixForbiddenTracks = new(StringComparer.Ordinal);
    private long _webRemixDemotedUntilTick;
    private const long WebRemixDemotionWindowMs = 10 * 60_000;
    private const long WebRemixDemotionDurationMs = 15 * 60_000;
    private const int WebRemixDemotionTrackThreshold = 2;

    private Task? _initTask;
    private readonly Lock _initLock = new();

    // URL parsing is delegated to VideoId.TryParse and PlaylistId.TryParse.

    #endregion

    #region Properties & Events

    /// <summary>
    /// Indicates whether the background initialization of the provider is complete.
    /// </summary>
    public bool IsReady { get; private set; }

    /// <summary>
    /// Event raised when resource-intensive n-token deciphering begins.
    /// Passes the video ID to the UI to display a progress animation.
    /// </summary>
    public event Action<string>? OnNTokenDecryptionStarted;

    #endregion

    #region Constructor

    /// <summary>
    /// Creates an instance of the YouTube provider.
    /// </summary>
    public YoutubeProvider(
        NetworkManager networkManager,
        TrackRegistry trackRegistry,
        LibraryService? libraryService,
        CookieAuthService cookieAuth,
        NTokenDecryptor nTokenDecryptor,
        SigCipherDecryptor sigCipherDecryptor)
    {
        _networkManager = networkManager;
        _trackRegistry = trackRegistry;
        _libraryService = libraryService;
        AuthService = cookieAuth;
        _nTokenDecryptor = nTokenDecryptor;
        _sigCipherDecryptor = sigCipherDecryptor;
        _poTokenProvider = new PoTokenProvider(() => _networkManager.AudioClient);

        // Bind the centralized utility class to session cookies and network manager
        YoutubeClientUtils.Initialize(
            cookieAuth,
            () => _networkManager.ApiClient,
            () => _networkManager.IsVpnActive);

        _nTokenDecryptor.OnComplexDecryptionStarted += HandleNTokenDecryptionStarted;

        ReloadClient();

        AuthService?.OnAuthStateChanged += ReloadClient;

        _networkManager.NetworkRebuilt += ReloadClient;
    }

    #endregion

    #region Client Initialization

    /// <summary>
    /// Recreates the internal <see cref="YoutubeClient"/> based on the current ApiClient from <see cref="NetworkManager"/>.
    /// Called when switching accounts, changing network interfaces (VPN), or updating proxy settings.
    /// </summary>
    private void ReloadClient()
    {
        if (_disposed) return;

        // VisitorData and BotDetection cooldown are tied to the network route/session; reset them during rebuild.
        _poTokenProvider?.Invalidate();
        YoutubeClientUtils.InvalidateVisitorData();
        ResetWebRemixCdnDemotion();
        VideoController.ResetBotDetectionState();

        var baseHttpClient = _networkManager.ApiClient;
        var youtubeHandler = new YoutubeHttpHandler(baseHttpClient, AuthService, disposeClient: false);

        var wrappedClient = new HttpClient(youtubeHandler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        var newClient = new YoutubeClient(
            wrappedClient,
            _nTokenDecryptor,
            _sigCipherDecryptor,
            isAuthenticatedCheck: () => AuthService?.IsAuthenticated ?? false,
            ownsHttpClient: true,
            poTokenProvider: _poTokenProvider,
            isWebRemixDemotedCheck: () => IsWebRemixDemoted);

        var oldClient = Interlocked.Exchange(ref _youtube, newClient);
        if (oldClient != null)
        {
            // Deferred disposal of the old client wrapper to avoid breaking active calls
            _ = Task.Run(async () =>
            {
                if (await CancellationToken.None.DelayNoThrowAsync(15_000, continueOnCapturedContext: false).ConfigureAwait(false))
                {
                    try { oldClient.Dispose(); } catch { }
                }
            });
        }

        Log.Info($"[YouTube] Client reloaded via NetworkManager. Auth: {AuthService?.IsAuthenticated ?? false}");
    }

    /// <summary>
    /// Performs asynchronous initialization of the provider. Thread-safe.
    /// </summary>
    public Task InitializeAsync()
    {
        lock (_initLock)
        {
            IsReady = true;
            _initTask ??= InitializeInternalAsync();
            return _initTask;
        }
    }

    /// <summary>
    /// Ensures background initialization (VisitorData / BotGuard / QuickJS) is triggered on demand
    /// if the application was started in fast mode without initial warmup.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureInitializedOnDemand()
    {
        if (_disposed) return;
        if (!IsReady || _initTask is null)
        {
            _ = InitializeAsync();
        }
    }

    private async Task InitializeInternalAsync()
    {
        try
        {
            Log.Info("[YouTube] Initiating lazy background Visitor Data resolution...");

            // Pre-warm DNS + TCP + TLS + HTTP/2 connection to music.youtube.com in parallel with VisitorData.
            _ = WarmMusicOriginAsync();

            // Retrieve authenticated VisitorData and isolated anonymous GuestVisitorData (when signed in) in parallel.
            string visitorData;
            if (AuthService?.IsAuthenticated == true)
            {
                var authVdTask = YoutubeClientUtils.EnsureVisitorDataAsync();
                var guestVdTask = YoutubeClientUtils.EnsureGuestVisitorDataAsync();
                await Task.WhenAll(authVdTask, guestVdTask).ConfigureAwait(false);
                visitorData = authVdTask.Result;
            }
            else
            {
                visitorData = await YoutubeClientUtils.EnsureVisitorDataAsync().ConfigureAwait(false);
            }

            // Launch non-blocking background warmup for BotGuard (IntegrityToken with 12-hour TTL) and player STS,
            // so the user's first clicked track uses fast-mint (2 ms instead of ~900 ms).
            var poProvider = _poTokenProvider;
            if (poProvider != null && !_disposed)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var warmupTask = poProvider.WarmupAsync(visitorData);
                        var jsInitTask = _sigCipherDecryptor.EnsureInitializedAsync().AsTask();
                        await Task.WhenAll(warmupTask, jsInitTask).ConfigureAwait(false);
                        Log.Info("[YouTube] Background BotGuard & QuickJS player context warmup completed.");
                    }
                    catch (Exception ex)
                    {
                        Log.Debug($"[YouTube] Background BotGuard/PlayerContext warmup notice: {ex.Message}");
                    }
                });
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[YouTube] Initialization non-fatal warning: {ex.Message}");
        }
        finally
        {
            IsReady = true;
            Log.Info("[YouTube] Initialized");
        }
    }

    private async Task WarmMusicOriginAsync()
    {
        try
        {
            if (_disposed) return;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var req = new HttpRequestMessage(HttpMethod.Get, YoutubeHttpHandler.MusicOrigin + "/generate_204");
            req.Headers.TryAddWithoutValidation("User-Agent", YoutubeClientUtils.UaWeb);
            using var resp = await _networkManager.ApiClient
                .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            Log.Debug($"[YouTube] music.youtube.com HTTP/2 pre-warmed (HTTP {(int)resp.StatusCode})");
        }
        catch (Exception ex)
        {
            Log.Debug($"[YouTube] music.youtube.com pre-warm skipped: {ex.Message}");
        }
    }

    /// <summary>
    /// Returns a configured <see cref="YoutubeClient"/> instance, triggering deferred warmup if necessary.
    /// </summary>
    public YoutubeClient GetClient()
    {
        EnsureInitializedOnDemand();
        return Volatile.Read(ref _youtube) ?? throw new InvalidOperationException("YouTube client not initialized");
    }

    #endregion

    #region Handles

    private void HandleNTokenDecryptionStarted(string? rawVideoId)
    {
        if (string.IsNullOrWhiteSpace(rawVideoId))
            return;

        OnNTokenDecryptionStarted?.Invoke(rawVideoId);
    }

    #endregion

    #region Edit YouTube Data

    private void EnsureCanMutatePlaylist(string? playlistId, bool validatePlaylistId = true)
    {
        if (validatePlaylistId && string.IsNullOrWhiteSpace(playlistId))
            throw new ArgumentException("Playlist ID cannot be empty.", nameof(playlistId));

        if (AuthService?.IsAuthenticated != true)
            throw new InvalidOperationException("Cannot modify cloud playlist: user is not authenticated.");

        VideoController.ThrowIfInCooldown();
    }

    /// <summary>
    /// Sets the "Liked" status for a track on YouTube Music.
    /// </summary>
    public async Task LikeTrackAsync(string trackId, bool like, CancellationToken ct = default)
    {
        if (AuthService?.IsAuthenticated != true) return;
        try
        {
            var rawId = YoutubeIdHelper.ExtractRawId(trackId);
            await GetClient().Music.LikeTrackAsync(rawId, like, ct);
            Log.Info($"[Music] Like={like} for {rawId}");
        }
        catch (Exception ex)
        {
            Log.Error($"[Music] Failed to like: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Creates a new cloud playlist in the YouTube account.
    /// </summary>
    public async Task<string?> CreatePlaylistAsync(
        string title,
        IReadOnlyList<string>? videoIds = null,
        string? description = null,
        CancellationToken ct = default)
    {
        EnsureCanMutatePlaylist(null, validatePlaylistId: false);

        try
        {
            var ytId = await GetClient().Mutations.CreatePlaylistAsync(title, videoIds, description, ct);
            Log.Info($"[Music] Created playlist '{title}' → YT ID: {ytId}");
            return ytId;
        }
        catch (BotDetectionException) { throw; }
        catch (Exception ex)
        {
            Log.Error($"[Music] Failed to create playlist '{title}': {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Performs batch addition of tracks to a cloud playlist.
    /// </summary>
    public async Task<List<string?>> AddTracksToPlaylistAsync(
        string playlistId, IReadOnlyList<string> trackIds)
    {
        if (AuthService?.IsAuthenticated != true) return [];

        VideoController.ThrowIfInCooldown();

        try
        {
            return await MutationsClientAddTracksAsync(playlistId, trackIds, CancellationToken.None).ConfigureAwait(false);
        }
        catch (BotDetectionException) { throw; }
        catch (Exception ex)
        {
            Log.Error($"[Music] Failed to batch add to playlist: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Performs batch addition of tracks to a cloud playlist, rethrowing network and HTTP exceptions for the Outbox queue.
    /// </summary>
    internal async Task<List<string?>> MutationsClientAddTracksAsync(
        string playlistId,
        IReadOnlyList<string> trackIds,
        CancellationToken ct = default)
    {
        if (AuthService?.IsAuthenticated != true || trackIds.Count == 0) return [];

        VideoController.ThrowIfInCooldown();

        var rawIds = new List<string>(trackIds.Count);
        for (int i = 0; i < trackIds.Count; i++)
            rawIds.Add(YoutubeIdHelper.ExtractRawId(trackIds[i]));

        var result = await GetClient().Mutations.AddTracksAsync(playlistId, rawIds, ct).ConfigureAwait(false);
        Log.Info($"[Music] Batch added {trackIds.Count} tracks to {playlistId}");
        return result;
    }

    /// <summary>
    /// Performs batch deletion of items from a cloud playlist.
    /// </summary>
    public async Task RemoveTracksFromPlaylistAsync(
        string playlistId, IReadOnlyList<string> setVideoIds)
    {
        if (AuthService?.IsAuthenticated != true) return;

        VideoController.ThrowIfInCooldown();

        try
        {
            await MutationsClientRemoveTracksAsync(playlistId, setVideoIds, CancellationToken.None).ConfigureAwait(false);
        }
        catch (BotDetectionException) { throw; }
        catch (Exception ex)
        {
            Log.Error($"[Music] Failed to batch remove from playlist: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Performs batch deletion of items from a cloud playlist with cancellation token support for the Outbox queue.
    /// </summary>
    internal async Task MutationsClientRemoveTracksAsync(
        string playlistId,
        IReadOnlyList<string> setVideoIds,
        CancellationToken ct = default)
    {
        if (AuthService?.IsAuthenticated != true || setVideoIds.Count == 0) return;

        VideoController.ThrowIfInCooldown();

        await GetClient().Mutations.RemoveTracksAsync(playlistId, setVideoIds, ct).ConfigureAwait(false);
        Log.Info($"[Music] Batch removed {setVideoIds.Count} tracks from {playlistId}");
    }

    /// <summary>
    /// Performs batch reordering of tracks in a YouTube cloud playlist.
    /// </summary>
    public async Task MoveTracksInPlaylistAsync(
        string playlistId,
        IReadOnlyList<(string SetVideoId, string? PredecessorSetVideoId, string? SuccessorSetVideoId)> moves,
        CancellationToken ct = default)
    {
        if (AuthService?.IsAuthenticated != true || moves.Count == 0) return;

        VideoController.ThrowIfInCooldown();

        try
        {
            await GetClient().Mutations.MoveTracksAsync(playlistId, moves, ct);
            Log.Info($"[Music] Reordered {moves.Count} tracks in playlist {playlistId}");
        }
        catch (BotDetectionException) { throw; }
        catch (Exception ex)
        {
            Log.Error($"[Music] Failed to reorder tracks in playlist {playlistId}: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Edits the text description of a cloud playlist.
    /// </summary>
    public async Task EditPlaylistDescriptionAsync(string playlistId, string description)
    {
        EnsureCanMutatePlaylist(playlistId);

        try
        {
            await GetClient().Mutations.SetPlaylistDescriptionAsync(playlistId, description);
            Log.Info($"[Music] Updated description for playlist {playlistId}");
        }
        catch (BotDetectionException) { throw; }
        catch (Exception ex)
        {
            Log.Error($"[Music] Failed to update playlist description {playlistId}: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Uploads a custom cover art image for a cloud playlist.
    /// </summary>
    public async Task<bool> UploadPlaylistThumbnailAsync(
        string playlistId,
        byte[] imageData)
    {
        EnsureCanMutatePlaylist(playlistId);

        try
        {
            var result = await GetClient().Mutations.UploadPlaylistThumbnailAsync(
                playlistId, imageData);

            if (result)
            {
                Log.Info($"[Music] Thumbnail uploaded for playlist {playlistId}");
            }

            return result;
        }
        catch (BotDetectionException) { throw; }
        catch (Exception ex)
        {
            Log.Error($"[Music] Failed to upload thumbnail for playlist {playlistId}: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Updates the title and/or description of a cloud playlist in a single request.
    /// </summary>
    public async Task EditPlaylistDetailsAsync(
        string playlistId,
        string? newTitle,
        string? description,
        CancellationToken ct = default)
    {
        EnsureCanMutatePlaylist(playlistId);

        try
        {
            await GetClient().Mutations.EditPlaylistDetailsAsync(playlistId, newTitle, description, ct)
                .ConfigureAwait(false);
            Log.Info($"[Music] Updated details for playlist {playlistId} " +
                     $"(name={newTitle != null}, desc={description != null})");
        }
        catch (BotDetectionException) { throw; }
        catch (Exception ex)
        {
            Log.Error($"[Music] Failed to update playlist details {playlistId}: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Updates the title of a cloud playlist.
    /// </summary>
    public async Task RenamePlaylistAsync(string playlistId, string newTitle)
    {
        EnsureCanMutatePlaylist(playlistId);

        try
        {
            await GetClient().Mutations.RenamePlaylistAsync(playlistId, newTitle);
            Log.Info($"[Music] Renamed playlist {playlistId} → '{newTitle}'");
        }
        catch (BotDetectionException) { throw; }
        catch (Exception ex)
        {
            Log.Error($"[Music] Failed to rename playlist {playlistId}: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Deletes a cloud playlist from the YouTube account.
    /// </summary>
    public async Task DeletePlaylistAsync(string playlistId, CancellationToken ct = default)
    {
        EnsureCanMutatePlaylist(playlistId);

        try
        {
            await GetClient().Mutations.DeletePlaylistAsync(playlistId, ct);
            Log.Info($"[Music] Deleted playlist {playlistId} from YouTube");
        }
        catch (BotDetectionException) { throw; }
        catch (Exception ex)
        {
            Log.Error($"[Music] Failed to delete playlist {playlistId}: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Fetches complete playlist synchronization data from YouTube, including tracks, author, and privacy status.
    /// Rethrows resource missing exceptions (404 / PlaylistUnavailableException) for graceful fallback handling.
    /// </summary>
    public async Task<FullPlaylistSyncData?> GetFullPlaylistDataAsync(
        string youtubePlaylistId,
        CancellationToken ct = default)
    {
        if (AuthService?.IsAuthenticated != true) return null;

        VideoController.ThrowIfInCooldown();

        try
        {
            var data = await GetClient().Sync.GetFullPlaylistDataAsync(youtubePlaylistId, ct);

            Log.Info($"[Music] Fetched full playlist data: " +
                     $"'{data.Title}', {data.Tracks.Count} tracks for {youtubePlaylistId}");

            return data;
        }
        catch (BotDetectionException) { throw; }
        catch (HttpRequestException) { throw; }
        catch (PlaylistUnavailableException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Error($"[Music] Failed to fetch full playlist data: {ex.Message}");
            return null;
        }
    }

    #endregion

    #region Resolve Stream (3-Tier Cache Strategy)

    /// <summary>
    /// Resolves the stream URL for a track via the YouTube API.
    /// <para><b>High-performance 3-tier algorithm:</b></para>
    /// <list type="number">
    ///   <item>Exact full disk cache: Instantly returns local file if requested format matches.</item>
    ///   <item>Any full disk cache: Returns any local file if user didn't request a specific format.</item>
    ///   <item>RAM manifest cache: Extracts descriptor from full in-memory manifest copy (0 network calls).</item>
    ///   <item>Disk manifest cache: Performs adaptive HEAD request to CDN. On 200/206, restores entire manifest without querying YouTube API.</item>
    ///   <item>YouTube API call: Requests full manifest with all media variants, saving them to RAM and disk (1 API call for all formats).</item>
    /// </list>
    /// </summary>
    /// <param name="track">Track requiring stream URL.</param>
    /// <param name="forceRefresh">Bypass local caches and reset PoToken/cipher state prior to request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="variantOverride">
    /// Exact variant (container/bitrate) of currently playing source. Takes priority over track preference
    /// to prevent refresh from replacing WebM with MP4 during partial cache playback.
    /// </param>
    /// <param name="excludedClients">
    /// Clients whose URLs for this track were rejected by CDN with HTTP 403. When present, RAM/disk manifests are skipped.
    /// </param>
    public async Task<ResolvedStreamDescriptor?> RefreshStreamAsync(
        TrackInfo track,
        bool forceRefresh = false,
        CancellationToken ct = default,
        StreamSelectionHint? variantOverride = null,
        IReadOnlyList<string>? excludedClients = null,
        long expectedContentLength = 0,
        int expectedItag = 0)
    {
        EnsureInitializedOnDemand();

        var rawVideoId = track.GetRawIdSpan().ToString();
        if (string.IsNullOrEmpty(rawVideoId)) return null;

        var requested = variantOverride is { HasFormat: true } exactVariant
            ? exactVariant
            : StreamSelectionHint.FromTrack(track, _libraryService?.Settings.RememberTrackFormat == true);

        bool hasExcludedClients = excludedClients is { Count: > 0 };

        Log.Info($"[YouTube] RefreshStreamAsync start: track={track.Id}, force={forceRefresh}, target={requested.Format?.ToContainerName() ?? "-"}/{requested.BitrateKbps}" +
                 (hasExcludedClients ? $", excluded={string.Join(",", excludedClients!)}" : ""));

        if (forceRefresh)
        {
            PerformForceRefreshReset(rawVideoId, track.Id);
        }

        if (!forceRefresh && variantOverride is null && requested.HasFormat && requested.HasBitrate)
        {
            string cacheKey = AudioSourceFactory.BuildCacheKey(track.Id, requested.Format!.Value, requested.BitrateKbps);
            if (AudioSourceFactory.GlobalCache.IsFullyCached(cacheKey))
            {
                var entry = AudioSourceFactory.GlobalCache.GetCacheInfo(cacheKey);
                if (entry != null && PlaybackEngine.IsCacheSizePlausible(entry, track.Duration))
                {
                    var d = CreateDescriptorFromCacheEntry(track.Id, entry);
                    Log.Info($"[YouTube] RefreshStreamAsync FULL CACHE (exact) -> {d}");
                    return d;
                }
            }
        }

        if (!forceRefresh && variantOverride is null && !requested.HasFormat)
        {
            var anyCache = AudioSourceFactory.FindAnyCachedTrack(rawVideoId);
            if (anyCache != null && PlaybackEngine.IsCacheSizePlausible(anyCache.Value.Entry, track.Duration))
            {
                var d = CreateDescriptorFromCacheEntry(track.Id, anyCache.Value.Entry);
                Log.Info($"[YouTube] RefreshStreamAsync FULL CACHE (any) -> {d}");
                return d;
            }
        }

        bool requireExactFormat = variantOverride is { HasFormat: true };

        // RAM/disk manifests may contain URLs for a client already rejected with HTTP 403 by CDN: bypass caches and call API if exclusions exist.
        if (!forceRefresh && !hasExcludedClients && _manifestRamCache.TryGetValue(track.Id, out var ramManifest))
        {
            var d = SelectFromManifest(ramManifest, track.Id, requested, StreamSource.ProviderMemoryCache,
                requireExactFormat, expectedContentLength, expectedItag);

            if (d != null)
            {
                Log.Info($"[YouTube] RefreshStreamAsync RAM MANIFEST -> {d}");
                return d;
            }
        }

        if (!forceRefresh && !hasExcludedClients)
        {
            var diskEntry = await SessionCacheStore
                .TryGetManifestAndProbeAsync(track.Id, SharedHttpClient.Instance, ct)
                .ConfigureAwait(false);

            if (diskEntry is { Variants.Count: > 0 })
            {
                var diskManifest = ReconstructManifest(diskEntry);
                var d = SelectFromManifest(diskManifest, track.Id, requested, StreamSource.SessionCache,
                    requireExactFormat, expectedContentLength, expectedItag);

                if (d != null)
                {
                    _manifestRamCache[track.Id] = diskManifest;
                    Log.Info($"[YouTube] RefreshStreamAsync DISK MANIFEST ({diskEntry.Variants.Count} variants) -> {d}");
                    return d;
                }
            }
        }

        VideoController.ThrowIfInCooldown();

        try
        {
            var vId = VideoId.Parse(rawVideoId);
            var manifest = await GetClient().Videos.Streams
                .GetManifestAsync(vId, ct, forceRefresh, excludedClients)
                .ConfigureAwait(false);

            var audioStreams = manifest.GetAudioOnlyStreams();
            if (audioStreams.Count == 0)
                throw new StreamUnavailableException($"No audio streams for {rawVideoId}", rawVideoId, StreamUnavailableReason.AllClientsFailed);

            ct.ThrowIfCancellationRequested();
            StreamUrlEgressGuard.Shared.ObserveFreshUrl(audioStreams[0].Url);
            TryCacheManifest(track.Id, manifest, audioStreams);

            // Prefer identical bytes for continuation. If absent, return a playable descriptor so
            // the engine can reopen the source rather than splicing it into the old container.
            var descriptor = SelectFromManifest(manifest, track.Id, requested, StreamSource.YouTubeApi,
                requireExactFormat, expectedContentLength, expectedItag);
            if (descriptor is null && (requireExactFormat || expectedContentLength > 0 || expectedItag > 0))
            {
                descriptor = SelectFromManifest(manifest, track.Id,
                    StreamSelectionHint.FromTrack(track, _libraryService?.Settings.RememberTrackFormat == true),
                    StreamSource.YouTubeApi);
            }
            Log.Info($"[YouTube] RefreshStreamAsync YOUTUBE API ({audioStreams.Count} variants) -> {descriptor}");
            return descriptor;
        }
        catch (OperationCanceledException) { throw; }
        catch (StreamUnavailableException) { throw; }
        catch (BotDetectionException) { throw; }
        catch (LoginRequiredException) { throw; }
        catch (Exception ex)
        {
            Log.Error($"[YouTube] RefreshStreamAsync error: {ex.Message}");
            throw;
        }
    }

    #endregion

    #region Quality Options (Menu UI Support)

    /// <summary>
    /// Returns a list of available stream formats for the specified video, supporting cancellation and forced refresh.
    /// Prevents unnecessary network requests by reading downloaded files, previously saved manifests, and disk cache.
    /// </summary>
    /// <param name="videoId">Video or track ID.</param>
    /// <param name="ct">Operation cancellation token.</param>
    /// <param name="forceRefresh">Flag to force bypass of local cache and invoke YouTube API.</param>
    /// <returns>List of audio stream variants.</returns>
    public async Task<List<StreamOption>> GetStreamOptionsAsync(
        string videoId,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        if (string.IsNullOrWhiteSpace(videoId)) return [];
        string trackId = YoutubeIdHelper.ToTrackId(videoId);
        string rawId = YoutubeIdHelper.ExtractRawId(videoId);
        var cachedManifest = GetCachedOptionsManifest(trackId);
        List<StreamOption> options = cachedManifest is null ? [] : MapManifestToOptions(cachedManifest);
        if (VideoId.TryParse(rawId) is { } id &&
            (forceRefresh || cachedManifest is null || options.Count == 0 || HasStaleStreamOptions(cachedManifest)))
        {
            EnsureInitializedOnDemand();
            try
            {
                var manifest = await GetClient().Videos.Streams.GetManifestAsync(id, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var streams = manifest.GetAudioOnlyStreams();
                if (streams.Count > 0)
                    StreamUrlEgressGuard.Shared.ObserveFreshUrl(streams[0].Url);

                var freshOptions = MapManifestToOptions(manifest, requireFreshUrls: true);
                if (freshOptions.Count > 0)
                {
                    TryCacheManifest(trackId, manifest, streams);
                    options = freshOptions;
                }
            }
            catch (Exception ex) when (!forceRefresh && !ct.IsCancellationRequested && ex is not OperationCanceledException)
            {
                AddLocalStreamOptions(trackId, rawId, options);
                if (options.Count == 0)
                    throw;

                Log.Debug($"[YouTube] Showing available cached formats for {trackId}: {ex.Message}");
                return options;
            }
        }

        AddLocalStreamOptions(trackId, rawId, options);
        return options;
    }

    private StreamManifest? GetCachedOptionsManifest(string trackId)
    {
        if (_manifestRamCache.TryGetValue(trackId, out var manifest))
            return manifest;

        return SessionCacheStore.GetManifest(trackId) is { } entry ? ReconstructManifest(entry) : null;
    }

    internal List<StreamOption> GetCachedStreamOptions(string trackId)
    {
        var manifest = GetCachedOptionsManifest(trackId);
        List<StreamOption> options = manifest is null ? [] : MapManifestToOptions(manifest);
        AddLocalStreamOptions(trackId, YoutubeIdHelper.ExtractRawId(trackId), options);
        return options;
    }

    private void AddLocalStreamOptions(string trackId, string rawId, List<StreamOption> options)
    {
        if (AudioSourceFactory.TryGetInitializedGlobalCache() is { } cache)
        {
            AddCompleteCacheOptions(cache, trackId, options);
            if (rawId != trackId)
                AddCompleteCacheOptions(cache, rawId, options);
        }

        if ((_trackRegistry.TryGet(trackId) ?? _trackRegistry.TryGet(rawId)) is not { IsDownloaded: true, LocalPath: { Length: > 0 } path } track
            || !File.Exists(path))
            return;

        var format = AudioSourceFactory.DetectFormat(path);
        if (format == AudioFormat.Unknown)
            return;

        long bytes = new FileInfo(path).Length;
        int bitrate = track.Duration.TotalSeconds > 0
            ? Math.Max((int)(bytes * 8 / track.Duration.TotalSeconds / 1000), 32)
            : 128;
        AddLocalStreamOption(options, format, AudioSourceFactory.GetCodecForFormat(format), bitrate, bytes);
    }

    private static void AddCompleteCacheOptions(AudioCacheManager cache, string trackId, List<StreamOption> options)
    {
        foreach (var (format, bitrate) in cache.GetCachedFormats(trackId))
        {
            var key = AudioSourceFactory.BuildCacheKey(trackId, format, bitrate);
            if (cache.GetCacheInfo(key) is { IsComplete: true } entry)
                AddLocalStreamOption(options, format, entry.Codec, bitrate, entry.TotalSize);
        }
    }

    private static void AddLocalStreamOption(List<StreamOption> options, AudioFormat format, AudioCodec codec, int bitrate, long bytes)
    {
        int bucket = AudioConstants.NormalizeBitrate(bitrate);
        foreach (var option in options)
        {
            if (option.Format != format || AudioConstants.NormalizeBitrate((int)option.Bitrate) != bucket)
                continue;

            option.IsDownloaded = true;
            return;
        }

        options.Add(new StreamOption
        {
            Format = format,
            CodecType = codec,
            Bitrate = bitrate,
            SizeMb = bytes / (1024.0 * 1024.0),
            IsDownloaded = true
        });
    }

    /// <summary>
    /// Invalidates the RAM manifest cache for a specific track.
    /// Called from <see cref="PlaybackEngine"/> on 403 status code, so that the next
    /// <c>RefreshStreamAsync(force=false)</c> queries the YouTube API
    /// instead of returning the same dead URL from RAM.
    /// </summary>
    /// <param name="trackId">Track identifier (with or without yt_ prefix).</param>
    public void InvalidateMemoryCache(string trackId)
    {
        if (string.IsNullOrEmpty(trackId))
            return;

        // Remove by exact key (usually "yt_xxxxx")
        _manifestRamCache.TryRemove(trackId, out _);

        // Fallback: if a rawId without prefix was passed, try both variants.
        var rawId = YoutubeIdHelper.ExtractRawId(trackId);
        if (!string.Equals(rawId, trackId, StringComparison.Ordinal))
        {
            _manifestRamCache.TryRemove(YoutubeIdHelper.ToTrackId(rawId), out _);
            _manifestRamCache.TryRemove(rawId, out _);
        }

        Log.Debug($"[YouTube] RAM manifest cache invalidated for {trackId}");
    }
    #endregion

    #region Support Helpers

    internal static AudioOnlyStreamInfo? SelectBestStream(
        IReadOnlyList<AudioOnlyStreamInfo> streams,
        StreamSelectionHint requested,
        AudioQualityPreference qualityPreference,
        bool requireExactFormat = false,
        long expectedContentLength = 0,
        int expectedItag = 0)
    {
        AudioOnlyStreamInfo? best = null;
        int bestRank = int.MaxValue;
        double bestDelta = double.MaxValue;
        var blacklist = AudioSourceFactory.CdnBlacklist;

        // Manifests are sorted by bitrate. Equal scores keep the higher bitrate.
        for (int i = 0; i < streams.Count; i++)
        {
            var stream = streams[i];
            var format = YoutubeIdHelper.MapContainerToFormat(stream.Container.Name);
            bool matchesFormat = requested.HasFormat && format == requested.Format;
            if (stream.HasEncryptedNToken
                || format is AudioFormat.Unknown or AudioFormat.Hls || stream.Itag is 325 or 328 or 338
                || (requireExactFormat && requested.HasFormat && !matchesFormat)
                || (expectedContentLength > 0 && stream.Size.Bytes != expectedContentLength)
                || (expectedItag > 0 && stream.Itag != expectedItag)
                || UrlEx.IsUrlExpiredOrExpiringSoon(stream.Url)
                || !StreamUrlEgressGuard.Shared.IsBoundToCurrentEgress(stream.Url))
                continue;

            int rank = matchesFormat ? 0 : qualityPreference == AudioQualityPreference.Standard && format == AudioFormat.Mp4 ? 1 : 2;
            if (blacklist.IsBlockedUrl(stream.Url))
                rank += 3;

            double delta = matchesFormat && requested.HasBitrate
                ? Math.Abs(stream.Bitrate.KiloBitsPerSecond - requested.BitrateKbps)
                : 0;
            if (rank > bestRank || (rank == bestRank && delta >= bestDelta))
                continue;

            best = stream;
            bestRank = rank;
            bestDelta = delta;
        }

        return best;
    }

    private static AudioCodec DetermineCodec(AudioOnlyStreamInfo stream, AudioFormat format)
    {
        return stream.AudioCodec.ToAudioCodec(format);
    }

    #endregion

    #region Search Base

    /// <summary>
    /// Determines the type of the given search query (URL, playlist, or plain text).
    /// </summary>
    public static QueryType DetectQueryType(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return QueryType.None;
        query = query.Trim();

        if (PlaylistId.TryParseUrl(query) is not null) return QueryType.Playlist;
        if (VideoId.TryParseUrl(query) is not null ||
            query.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            query.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return QueryType.DirectUrl;
        }

        return QueryType.Search;
    }

    /// <summary>
    /// Extracts the 11-character YouTube video ID from any URL.
    /// </summary>
    public static string? ExtractVideoId(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        return VideoId.TryParse(url)?.Value;
    }

    /// <summary>
    /// Loads detailed track metadata by its direct link.
    /// </summary>
    public async Task<TrackInfo?> GetTrackByUrlAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        EnsureInitializedOnDemand();
        try
        {
            var videoId = VideoId.TryParse(url);
            if (videoId is null) return null;
            var rawTrack = await GetClient().Videos.GetAsync(videoId.Value);
            return _trackRegistry.RegisterOrUpdate(rawTrack);
        }
        catch (Exception ex)
        {
            Log.Error($"[YouTube] GetTrackByUrlAsync error: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Performs a streaming search for music content on YouTube.
    /// </summary>
    private async IAsyncEnumerable<List<TrackInfo>> SearchStreamingAsync(
        string query,
        int maxResults = 300,
        SearchFilter filter = SearchFilter.MusicSong,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            yield break;

        EnsureInitializedOnDemand();

        try
        {
            VideoController.ThrowIfInCooldown();
        }
        catch (BotDetectionException ex)
        {
            Log.Error($"[YouTube] Search blocked: wait {ex.RemainingCooldown.TotalSeconds:F0}s");
            yield break;
        }

        var sw = Stopwatch.StartNew();
        int count = 0;
        bool isMusicFilter = filter.IsMusicContext();

        Log.Info($"[YouTube] Streaming search '{query}' (Filter: {filter})...");

        await foreach (var batch in GetClient().Search.GetResultBatchesAsync(query, filter, ct))
        {
            if (ct.IsCancellationRequested) yield break;

            if (VideoController.IsInCooldown)
            {
                Log.Warn("[YouTube] Search interrupted by bot detection cooldown");
                yield break;
            }

            var tracks = new List<TrackInfo>(batch.Items.Count);

            for (int i = 0; i < batch.Items.Count && count < maxResults; i++)
            {
                if (batch.Items[i] is not TrackInfo rawTrack) continue;

                if (isMusicFilter) rawTrack.IsMusic = true;

                var track = _trackRegistry.RegisterOrUpdate(rawTrack);
                tracks.Add(track);
                count++;
            }

            if (tracks.Count > 0)
            {
                Log.Info($"[YouTube] +{tracks.Count} (total: {count}) in {sw.ElapsedMilliseconds}ms");
                yield return tracks;
            }

            if (count >= maxResults) break;
        }

        sw.Stop();
        Log.Info($"[YouTube] Search done: {count} results in {sw.ElapsedMilliseconds}ms");
    }

    /// <summary>
    /// Lightweight fast search method without step-by-step batch streaming.
    /// </summary>
    public async Task<List<TrackInfo>> SearchFastAsync(
     string query,
     int maxResults = 100,
     SearchFilter filter = SearchFilter.MusicSong,
     CancellationToken ct = default)
    {
        try
        {
            VideoController.ThrowIfInCooldown();
        }
        catch (BotDetectionException ex)
        {
            Log.Error($"[YouTube] Search blocked: wait {ex.RemainingCooldown.TotalSeconds:F0}s");
            return [];
        }

        var results = new List<TrackInfo>(maxResults);

        try
        {
            await foreach (var batch in SearchStreamingAsync(query, maxResults, filter, ct))
            {
                results.AddRange(batch);
                if (results.Count >= maxResults) break;
            }
        }
        catch (OperationCanceledException)
        {
            Log.Info($"[YouTube] Search cancelled after {results.Count} results");
        }
        catch (BotDetectionException) { }
        catch (Exception ex)
        {
            Log.Error($"[YouTube] SearchFastAsync error: {ex.Message}");
        }

        return results;
    }

    /// <summary>
    /// Standard YouTube search.
    /// </summary>
    public Task<List<TrackInfo>> SearchAsync(
        string query,
        int maxResults = 100,
        SearchFilter filter = SearchFilter.MusicSong)
    {
        return SearchFastAsync(query, maxResults, filter);
    }

    #endregion

    #region Search Session Nested Type

    /// <summary>
    /// Iterative paged search session with auto-deduplication and non-blocking disposal.
    /// Dynamically requests the active YoutubeClient, preventing ObjectDisposedException during network rebuilds.
    /// </summary>
    public sealed class SearchSession : IAsyncDisposable, IDisposable
    {
        private readonly YoutubeProvider _provider;
        private readonly TrackRegistry _registry;
        private readonly string _query;
        private readonly int _maxResults;
        private readonly HashSet<string> _seenIds;
        private readonly CancellationTokenSource _sessionCts = new();

        private IAsyncEnumerator<Batch<ISearchResult>>? _enumerator;
        private bool _hasMore = true;
        private int _isDisposed;
        private int _isFetching;

        private readonly Queue<TrackInfo> _buffer = new();
        private string? _lastContinuationToken;

        /// <summary>
        /// Indicates whether there are more results to fetch.
        /// </summary>
        public bool HasMore => (_hasMore || _buffer.Count > 0) && _isDisposed == 0 && _seenIds.Count < _maxResults;

        /// <summary>
        /// Count of loaded unique tracks in the current session.
        /// </summary>
        public int LoadedCount => _seenIds.Count;

        /// <summary>
        /// Applied search filter.
        /// </summary>
        public SearchFilter Filter { get; }

        internal SearchSession(
            YoutubeProvider provider,
            TrackRegistry registry,
            string query,
            int maxResults = 300,
            SearchFilter filter = SearchFilter.Video,
            IEnumerable<string>? skipTrackIds = null)
        {
            _provider = provider;
            _registry = registry;
            _query = query;
            _maxResults = maxResults;
            Filter = filter;
            _seenIds = new HashSet<string>(64, StringComparer.Ordinal);

            if (skipTrackIds != null)
            {
                foreach (var id in skipTrackIds)
                {
                    _seenIds.Add(YoutubeIdHelper.ExtractRawId(id));
                }
            }
        }

        /// <summary>
        /// Fetches the next batch of search results with network quota control.
        /// Automatically recreates the enumerator when the network client changes (ObjectDisposedException recovery).
        /// </summary>
        public async Task<List<TrackInfo>> FetchNextBatchAsync(int count = 25, CancellationToken ct = default)
        {
            if (_isDisposed != 0 || _seenIds.Count >= _maxResults || !HasMore)
                return [];

            if (Interlocked.CompareExchange(ref _isFetching, 1, 0) != 0)
            {
                Log.Warn("[SearchSession] FetchNextBatchAsync rejected: another fetch is currently active.");
                return [];
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _sessionCts.Token);
            var token = linkedCts.Token;

            try
            {
                if (_isDisposed != 0 || _seenIds.Count >= _maxResults)
                    return [];

                var results = new List<TrackInfo>(Math.Min(count, 32));

                // 1. Yield remaining items from the buffer
                while (_buffer.Count > 0 && results.Count < count)
                {
                    results.Add(_buffer.Dequeue());
                }

                if (results.Count >= count || !_hasMore)
                    return results;

                // 2. Network fetching: maximum 2 network requests per single scroll phase
                int networkCalls = 0;
                const int maxNetworkCalls = 2;

                while (results.Count < count && _hasMore && _seenIds.Count < _maxResults && networkCalls < maxNetworkCalls)
                {
                    networkCalls++;

                    bool moveNextOk;
                    try
                    {
                        var client = _provider.GetClient();
                        _enumerator ??= client.Search
                            .GetResultBatchesAsync(_query, Filter, _lastContinuationToken, token)
                            .GetAsyncEnumerator(token);

                        moveNextOk = await _enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException)
                    {
                        // Network was rebuilt (RebuildAll). Restoring enumerator from the saved continuation token
                        Log.Info("[SearchSession] Client was rebuilt during active search session. Recovering enumerator with continuation token...");
                        _enumerator = null;
                        var freshClient = _provider.GetClient();
                        _enumerator = freshClient.Search
                            .GetResultBatchesAsync(_query, Filter, _lastContinuationToken, token)
                            .GetAsyncEnumerator(token);

                        moveNextOk = await _enumerator.MoveNextAsync().ConfigureAwait(false);
                    }

                    if (!moveNextOk)
                    {
                        _hasMore = false;
                        break;
                    }

                    var batch = _enumerator.Current;
                    _lastContinuationToken = batch.ContinuationToken;
                    for (int i = 0; i < batch.Items.Count; i++)
                    {
                        if (_seenIds.Count >= _maxResults)
                        {
                            _hasMore = false;
                            break;
                        }

                        if (batch.Items[i] is not TrackInfo tInfo)
                            continue;

                        var rawId = tInfo.GetRawId();
                        if (!_seenIds.Add(rawId))
                            continue;

                        var canonicalTrack = _registry.RegisterOrUpdate(tInfo);

                        if (results.Count < count)
                            results.Add(canonicalTrack);
                        else
                            _buffer.Enqueue(canonicalTrack);
                    }
                }

                return results;
            }
            catch (OperationCanceledException) { return []; }
            catch (Exception ex)
            {
                Log.Error($"[SearchSession] Iteration failed: {ex.Message}");
                _hasMore = false;
                return [];
            }
            finally
            {
                Interlocked.Exchange(ref _isFetching, 0);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
                return;

            _hasMore = false;
            _sessionCts.Cancel();

            _buffer.Clear();
            _seenIds.Clear();

            if (_enumerator != null)
            {
                try { await _enumerator.DisposeAsync().ConfigureAwait(false); }
                catch (NotSupportedException) { }
                catch (Exception ex) { Log.Warn($"[SearchSession] Async dispose warning: {ex.Message}"); }
                _enumerator = null;
            }

            _sessionCts.Dispose();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
                return;

            _hasMore = false;
            _sessionCts.Cancel();

            _buffer.Clear();
            _seenIds.Clear();

            var enumerator = _enumerator;
            _enumerator = null;

            if (enumerator != null)
            {
                _ = Task.Run(async () =>
                {
                    try { await enumerator.DisposeAsync().ConfigureAwait(false); }
                    catch (NotSupportedException) { }
                    catch (Exception ex) { Log.Warn($"[SearchSession] Background dispose warning: {ex.Message}"); }
                });
            }

            _sessionCts.Dispose();
        }
    }

    private SearchSession? _currentSearchSession;
    private readonly ConcurrentDictionary<string, (DateTime ExpireAt, List<string> Items)> _suggestionsCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Creates a new iterative search session.
    /// </summary>
    public SearchSession CreateSearchSession(
        string query,
        int maxResults = 300,
        SearchFilter filter = SearchFilter.MusicSong,
        IEnumerable<string>? skipTrackIds = null)
    {
        _currentSearchSession?.Dispose();
        _currentSearchSession = new SearchSession(this, _trackRegistry, query, maxResults, filter, skipTrackIds);
        Log.Info($"[YouTube] Search session: '{query}' (max:{maxResults}, filter:{filter})");
        return _currentSearchSession;
    }

    /// <summary>
    /// Starts search, returning both first batch tracks and the active session object for further loading.
    /// </summary>
    public async Task<(List<TrackInfo> Tracks, SearchSession Session)> SearchWithSessionAsync(
        string query,
        int initialCount = 25,
        int maxResults = 300,
        SearchFilter filter = SearchFilter.MusicSong,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return ([], null!);

        EnsureInitializedOnDemand();

        var sw = Stopwatch.StartNew();
        var session = CreateSearchSession(query, maxResults, filter);
        var tracks = await session.FetchNextBatchAsync(initialCount, ct).ConfigureAwait(false);

        sw.Stop();
        Log.Info($"[YouTube] Initial '{query}': {tracks.Count} in {sw.ElapsedMilliseconds}ms (Filter: {filter})");

        return (tracks, session);
    }

    /// <summary>
    /// Fetches search suggestions from Google/YouTube Suggest API with independent node timeouts and freeze protection.
    /// </summary>
    /// <param name="query">Search query.</param>
    /// <param name="ct">Caller cancellation token.</param>
    /// <returns>List of text suggestions (up to 10 items).</returns>
    public async Task<List<string>> GetSearchSuggestionsAsync(string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var normalizedQuery = query.Trim();

        // Check local RAM suggestion cache (TTL 5 minutes) to skip redundant requests on Backspace
        if (_suggestionsCache.TryGetValue(normalizedQuery, out var cached) && cached.ExpireAt > DateTime.UtcNow)
        {
            return cached.Items;
        }

        var client = _networkManager.ProbeClient;
        var encoded = Uri.EscapeDataString(normalizedQuery);

        for (int i = 0; i < 2; i++)
        {
            if (ct.IsCancellationRequested) return [];

            using var attemptTimeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1800));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, attemptTimeoutCts.Token);
            var token = linkedCts.Token;

            var hl = Uri.EscapeDataString(YoutubeHttpHandler.GetHl());
            var endpoint = i == 0
                ? $"https://suggestqueries.google.com/complete/search?client=firefox&ds=yt&q={encoded}&hl={hl}"
                : $"https://suggestqueries-clients6.youtube.com/complete/search?client=firefox&ds=yt&q={encoded}&hl={hl}";

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                request.Headers.UserAgent.ParseAdd(YoutubeClientUtils.UaWeb);

                using var response = await client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                    continue;

                await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);

                if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() < 2)
                    continue;

                var arr = doc.RootElement[1];
                if (arr.ValueKind != JsonValueKind.Array)
                    continue;

                int maxSuggestions = _libraryService?.Settings.MaxSuggestionsCount ?? 8;
                int length = arr.GetArrayLength();
                var result = new List<string>(Math.Min(length, maxSuggestions));

                foreach (var item in arr.EnumerateArray())
                {
                    var text = item.GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        result.Add(text);
                        if (result.Count >= maxSuggestions)
                            break;
                    }
                }

                if (_suggestionsCache.Count > 100)
                    _suggestionsCache.Clear();

                _suggestionsCache[normalizedQuery] = (DateTime.UtcNow.AddMinutes(5), result);
                return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return [];
            }
            catch (OperationCanceledException) when (attemptTimeoutCts.IsCancellationRequested)
            {
                Log.Debug($"[YouTube] Suggestion timeout for '{normalizedQuery}' on endpoint #{i}");
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException && (ct.IsCancellationRequested || attemptTimeoutCts.IsCancellationRequested))
            {
                // Suppress expected socket interruptions when cancellation token triggers
            }
            catch (Exception ex)
            {
                Log.Debug($"[YouTube] Suggestion endpoint #{i} failed: {ex.Message}");
            }
        }

        return [];
    }

    #endregion

    #region Playlists, Channels, Radio & Downloads

    /// <summary>
    /// Retrieves the title and track list from an external YouTube playlist.
    /// </summary>
    public async Task<(string Name, List<TrackInfo> Tracks)?> GetPlaylistAsync(string url)
    {
        EnsureInitializedOnDemand();

        try
        {
            VideoController.ThrowIfInCooldown();
        }
        catch (BotDetectionException ex)
        {
            Log.Error($"[YouTube] Playlist blocked: wait {ex.RemainingCooldown.TotalSeconds:F0}s");
            return null;
        }

        try
        {
            var playlistId = PlaylistId.TryParse(url);
            if (playlistId == null) return null;

            var client = GetClient();
            var playlist = await client.Playlists.GetAsync(playlistId.Value);
            var rawTracks = await client.Playlists.GetVideosAsync(playlistId.Value).CollectAsync();

            var tracks = new List<TrackInfo>(rawTracks.Count);
            for (int i = 0; i < rawTracks.Count; i++)
            {
                var canonical = _trackRegistry.RegisterOrUpdate(rawTracks[i]);
                tracks.Add(canonical);
            }

            Log.Info($"[YouTube] Playlist '{playlist.Name}': {tracks.Count} tracks");
            return (playlist.Name, tracks);
        }
        catch (BotDetectionException)
        {
            return null;
        }
        catch (Exception ex)
        {
            Log.Error($"[YouTube] GetPlaylistAsync error: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Retrieves the list of cloud playlists for the currently authorized user directly from the YouTube Music API.
    /// Re-throws network layer exceptions to caller, preventing false reports of empty playlist collections.
    /// </summary>
    /// <returns>A list of <see cref="Playlist"/> models.</returns>
    public async Task<List<Playlist>> GetUserPlaylistsByAuthAsync()
    {
        if (AuthService?.IsAuthenticated != true) return [];

        try
        {
            return await GetClient().Music.GetLibraryPlaylistsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error($"[Sync] Failed to get user playlists: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Imports a playlist: loads metadata and all tracks in a single request,
    /// returning remote entry identifiers for persistence under the selected local playlist.
    /// </summary>
    public async Task<PlaylistImportResult?> ImportPlaylistAsync(
        string playlistId, bool isAccountSync, bool includeEntryIds, CancellationToken ct = default)
    {
        try
        {
            VideoController.ThrowIfInCooldown();
        }
        catch (BotDetectionException ex)
        {
            Log.Error($"[YouTube] Import blocked: wait {ex.RemainingCooldown.TotalSeconds:F0}s");
            return null;
        }

        try
        {
            var plId = new PlaylistId(playlistId);

            var result = await GetClient().Playlists.ImportAsync(plId, ct).ConfigureAwait(false);

            var playlist = result.Playlist;
            playlist.SyncMode = isAccountSync
                ? PlaylistSyncMode.TwoWaySync
                : PlaylistSyncMode.CloudPublic;

            // Ownership & Visibility
            ResolveOwnershipAndVisibility(playlist, isAccountSync);

            var tracks = result.Tracks;
            var entryIds = includeEntryIds ? result.SetVideoIdMappings : null;
            if (_libraryService != null)
            {
                ct.ThrowIfCancellationRequested();
                await _libraryService.AddOrUpdateTracksBatchAsync(tracks, ct).ConfigureAwait(false);
                for (int i = 0; i < tracks.Count; i++)
                    playlist.TrackIds.Add(tracks[i].Id);

                // Entry identifiers are persisted only after the owner and destination are known.
                if (includeEntryIds && entryIds is not { Count: > 0 } && isAccountSync &&
                    AuthService?.IsAuthenticated == true && !string.IsNullOrEmpty(playlist.YoutubeId))
                {
                    try
                    {
                        var fullData = await GetClient().Sync.GetFullPlaylistDataAsync(playlist.YoutubeId, ct).ConfigureAwait(false);
                        if (fullData?.Tracks is { Count: > 0 } remoteTracks)
                        {
                            var mappings = new List<(string TrackId, string SetVideoId)>(remoteTracks.Count);
                            for (int i = 0; i < remoteTracks.Count; i++)
                            {
                                var r = remoteTracks[i];
                                if (!string.IsNullOrEmpty(r.SetVideoId))
                                    mappings.Add((YoutubeIdHelper.ToTrackId(r.VideoId), r.SetVideoId));
                            }

                            entryIds = mappings;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.Warn($"[YouTube] Non-fatal: failed to read setVideoIds during import of {playlistId}: {ex.Message}");
                    }
                }
            }
            else
            {
                for (int i = 0; i < tracks.Count; i++)
                    playlist.TrackIds.Add(tracks[i].Id);
            }

            Log.Info($"[YouTube] ImportPlaylist '{playlistId}': {tracks.Count} tracks, " +
                     $"Ownership={playlist.Ownership}, Visibility={playlist.Visibility}");
            return result with { SetVideoIdMappings = entryIds };
        }
        catch (BotDetectionException) { throw; }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests)
        {
            throw;
        }
        catch (OperationCanceledException) { throw; }
        catch (PlaylistUnavailableException ex)
        {
            Log.Warn($"[YouTube] Playlist '{playlistId}' unavailable: {ex.Message}");
            return null;
        }
        catch (Exception ex)
        {
            Log.Error($"[YouTube] Error importing playlist '{playlistId}': {ex.Message}");
            return null;
        }
    }

    private void ResolveOwnershipAndVisibility(Playlist playlist, bool isAccountSync)
    {
        if (!isAccountSync)
        {
            playlist.Ownership = PlaylistOwnership.Foreign;

            // URL import: if privacy couldn't be retrieved from API, assume at least Public
            if (playlist.Visibility == PlaylistVisibility.Unknown)
                playlist.Visibility = PlaylistVisibility.Public;

            return;
        }

        // Account sync: determine ownership by presence of private dropdown or comparison with profile
        if (AuthService?.IsAuthenticated != true)
        {
            playlist.Ownership = PlaylistOwnership.Unknown;
            return;
        }

        if (playlist.Visibility is PlaylistVisibility.Private or PlaylistVisibility.Unlisted)
        {
            playlist.Ownership = PlaylistOwnership.Mine;
            return;
        }

        var userName = AuthService.State.UserName;
        var playlistAuthor = playlist.Author;

        if (string.IsNullOrEmpty(userName) || string.IsNullOrEmpty(playlistAuthor))
        {
            playlist.Ownership = PlaylistOwnership.Unknown;
            return;
        }

        bool matchesActiveUser = playlistAuthor.Equals(userName, StringComparison.OrdinalIgnoreCase);
        if (!matchesActiveUser && AuthService.State.CachedAccounts is { Count: > 0 } cachedAccounts)
        {
            for (int i = 0; i < cachedAccounts.Count; i++)
            {
                if (cachedAccounts[i].IsSelected &&
                    (playlistAuthor.Equals(cachedAccounts[i].Name, StringComparison.OrdinalIgnoreCase) ||
                     playlistAuthor.Equals(cachedAccounts[i].Handle, StringComparison.OrdinalIgnoreCase)))
                {
                    matchesActiveUser = true;
                    break;
                }
            }
        }

        playlist.Ownership = matchesActiveUser
            ? PlaylistOwnership.Mine
            : PlaylistOwnership.Foreign;

        // For third-party library playlists, fallback to Public only if privacy was not recognized
        if (playlist.IsForeign && playlist.Visibility == PlaylistVisibility.Unknown)
            playlist.Visibility = PlaylistVisibility.Public;
    }

    #endregion

    #region Manifest Mapping Helpers

    /// <summary>
    /// Returns <c>true</c> if the manifest contains only the degraded single-variant muxed fallback stream (<c>itag=18</c>).
    /// Such manifests must not overwrite or poison RAM/session caches.
    /// </summary>
    internal static bool IsDegradedMuxedOnlyManifest(IReadOnlyList<AudioOnlyStreamInfo> audioStreams) =>
        audioStreams.Count == 1 && audioStreams[0].Itag == 18;

    /// <summary>
    /// Validates whether a candidate descriptor satisfies a strict format override.
    /// </summary>
    internal static bool MatchesStrictFormat(
        ResolvedStreamDescriptor descriptor,
        AudioFormat? requiredFormat,
        bool requireExactFormat) =>
        !requireExactFormat
        || requiredFormat is not { } fmt
        || fmt == AudioFormat.Unknown
        || descriptor.Format == fmt;

    internal static bool HasAnyEncryptedNToken(IReadOnlyList<AudioOnlyStreamInfo> audioStreams)
    {
        for (int i = 0; i < audioStreams.Count; i++)
        {
            if (audioStreams[i].HasEncryptedNToken)
                return true;
        }
        return false;
    }

    private void TryCacheManifest(
        string trackId,
        StreamManifest manifest,
        IReadOnlyList<AudioOnlyStreamInfo> audioStreams)
    {
        if (HasAnyEncryptedNToken(audioStreams))
        {
            Log.Warn($"[YouTube] Skipping cache persistence for manifest containing encrypted n-token: {trackId}");
            return;
        }

        if (IsDegradedMuxedOnlyManifest(audioStreams))
        {
            Log.Warn($"[YouTube] Skipping cache persistence for degraded 1-variant itag=18 manifest: {trackId}");
            return;
        }

        _manifestRamCache[trackId] = manifest;
        SessionCacheStore.RecordManifest(trackId, audioStreams, manifest.IntegratedLufs, observeFreshUrl: false);
    }

    internal ResolvedStreamDescriptor? SelectFromSessionManifest(TrackManifestEntry entry, StreamSelectionHint requested)
    {
        var manifest = ReconstructManifest(entry);
        var descriptor = SelectFromManifest(manifest, entry.TrackId, requested, StreamSource.SessionCache);
        if (descriptor != null)
            _manifestRamCache.TryAdd(entry.TrackId, manifest);

        return descriptor;
    }

    private ResolvedStreamDescriptor? SelectFromManifest(
        StreamManifest manifest,
        string trackId,
        StreamSelectionHint requested,
        StreamSource origin,
        bool requireExactFormat = false,
        long expectedContentLength = 0,
        int expectedItag = 0)
    {
        var quality = _libraryService?.Settings.QualityPreference ?? AudioQualityPreference.BestAvailable;
        var selected = SelectBestStream(manifest.GetAudioOnlyStreams(), requested, quality,
            requireExactFormat, expectedContentLength, expectedItag);
        return selected == null ? null : CreateDescriptorFromStream(trackId, selected, manifest.IntegratedLufs, origin);
    }

    private ResolvedStreamDescriptor CreateDescriptorFromStream(
         string trackId,
         AudioOnlyStreamInfo stream,
         float perceptualLufs,
         StreamSource origin = StreamSource.YouTubeApi)
    {
        var url = stream.Url;
        var format = YoutubeIdHelper.MapContainerToFormat(stream.Container.Name);
        var codec = DetermineCodec(stream, format);

        DateTime expireUtc = UrlEx.TryGetExpireUtc(url, out var parsedExpire)
            ? parsedExpire
            : DateTime.MaxValue;

        string cdnHost = "";
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            cdnHost = uri.Host;

        return new ResolvedStreamDescriptor
        {
            TrackId = trackId,
            Itag = stream.Itag,
            Url = url,
            Format = format,
            Codec = codec,
            BitrateKbps = (int)Math.Round(stream.Bitrate.KiloBitsPerSecond),
            ContentLengthBytes = stream.Size.Bytes,
            CdnHost = cdnHost,
            ExpireUtc = expireUtc,
            IntegratedLufs = perceptualLufs,
            LanguageCode = stream.AudioLanguage?.Code,
            IsDefaultLanguage = stream.IsAudioLanguageDefault ?? false,
            Origin = origin
        };
    }

    /// <summary>
    /// Creates a stream descriptor based on a fully cached entry.
    /// Bitrate is taken from the actual cache entry value rather than the user request,
    /// ensuring <see cref="AudioStreamInfo"/> accurately reflects the playing file.
    /// </summary>
    private static ResolvedStreamDescriptor CreateDescriptorFromCacheEntry(
        string trackId,
        AudioCacheEntry entry)
    {
        return new ResolvedStreamDescriptor
        {
            TrackId = trackId,
            Url = "",
            Format = entry.Format,
            Codec = entry.Codec,
            BitrateKbps = entry.Bitrate,
            ContentLengthBytes = entry.TotalSize,
            Origin = StreamSource.DiskCacheFull
        };
    }

    /// <summary>
    /// Reconstructs a <see cref="StreamManifest"/> from an on-disk manifest cache entry.
    /// </summary>
    private static StreamManifest ReconstructManifest(TrackManifestEntry entry)
    {
        var streams = new List<IStreamInfo>(entry.Variants.Count);
        for (int i = 0; i < entry.Variants.Count; i++)
        {
            var v = entry.Variants[i];
            Language? lang = !string.IsNullOrEmpty(v.LanguageCode)
                ? new Language(v.LanguageCode, v.LanguageCode)
                : null;

            streams.Add(new AudioOnlyStreamInfo(
                v.Itag,
                v.Url,
                new Container(v.Container),
                new FileSize(v.Clen),
                new Bitrate(v.Bitrate),
                v.Codec,
                lang,
                v.IsDefaultLanguage,
                hasEncryptedNToken: false));
        }

        return new StreamManifest(streams, entry.IntegratedLufs);
    }

    /// <summary>
    /// Converts a manifest into a list of UI options with deduplication by normalized bucket.
    /// Prevents displaying two formats associated with the same physical cache file.
    /// </summary>
    internal static List<StreamOption> MapManifestToOptions(StreamManifest manifest, bool requireFreshUrls = false)
    {
        var streams = manifest.GetAudioOnlyStreams();
        var seen = new HashSet<(AudioFormat, int)>();
        var result = new List<StreamOption>(streams.Count);

        for (int i = 0; i < streams.Count; i++)
        {
            var s = streams[i];
            var format = YoutubeIdHelper.MapContainerToFormat(s.Container.Name);
            if (format is AudioFormat.Unknown or AudioFormat.Hls || s.Itag is 325 or 328 or 338
                || (requireFreshUrls && IsStaleStreamUrl(s.Url)))
                continue;

            int normalizedBitrate = AudioConstants.NormalizeBitrate((int)Math.Round(s.Bitrate.KiloBitsPerSecond));

            if (!seen.Add((format, normalizedBitrate)))
                continue;

            result.Add(new StreamOption
            {
                Format = format,
                CodecType = DetermineCodec(s, format),
                Bitrate = s.Bitrate.KiloBitsPerSecond,
                SizeMb = s.Size.MegaBytes
            });
        }

        return result;
    }

    internal static bool HasStaleStreamOptions(StreamManifest manifest)
    {
        foreach (var stream in manifest.GetAudioOnlyStreams())
        {
            if (IsStaleStreamUrl(stream.Url))
                return true;
        }

        return false;
    }

    private static bool IsStaleStreamUrl(string url) =>
        UrlEx.IsUrlExpiredOrExpiringSoon(url) || !StreamUrlEgressGuard.Shared.IsBoundToCurrentEgress(url);

    internal bool IsWebRemixDemoted => Environment.TickCount64 < Volatile.Read(ref _webRemixDemotedUntilTick);

    private static void PruneExpiredEntries(Dictionary<string, long> map, long now, long windowMs)
    {
        if (map.Count == 0) return;

        List<string>? expired = null;
        foreach (var kv in map)
        {
            if (now - kv.Value > windowMs)
            {
                expired ??= [];
                expired.Add(kv.Key);
            }
        }
        if (expired is not null)
        {
            for (int i = 0; i < expired.Count; i++)
                map.Remove(expired[i]);
        }
    }

    internal void ReportWebRemixCdnForbidden(string trackId)
    {
        if (string.IsNullOrEmpty(trackId)) return;

        long now = Environment.TickCount64;
        bool demotedNow = false;
        int distinctCount;

        lock (_forceRefreshLock)
        {
            PruneExpiredEntries(_webRemixForbiddenTracks, now, WebRemixDemotionWindowMs);

            _webRemixForbiddenTracks[trackId] = now;
            distinctCount = _webRemixForbiddenTracks.Count;

            if (distinctCount >= WebRemixDemotionTrackThreshold)
            {
                _webRemixForbiddenTracks.Clear();
                Volatile.Write(ref _webRemixDemotedUntilTick, now + WebRemixDemotionDurationMs);
                demotedNow = true;
            }
        }

        if (demotedNow)
        {
            Log.Warn($"[YouTube] WEB_REMIX hit CDN 403 on {distinctCount} distinct tracks within " +
                     $"{WebRemixDemotionWindowMs / 60_000}m — soft-demoting WEB_REMIX for {WebRemixDemotionDurationMs / 60_000}m.");
        }
    }

    internal void ResetWebRemixCdnDemotion()
    {
        lock (_forceRefreshLock)
        {
            _webRemixForbiddenTracks.Clear();
            Volatile.Write(ref _webRemixDemotedUntilTick, 0);
        }
    }

    private void PerformForceRefreshReset(string rawVideoId, string trackId)
    {
        try
        {
            SessionCacheStore.Invalidate(trackId);
            _manifestRamCache.TryRemove(trackId, out _);

            bool shouldResetGlobal = false;
            int recentCount = 0;
            long now = Environment.TickCount64;
            lock (_forceRefreshLock)
            {
                PruneExpiredEntries(_recentForceRefreshTracks, now, GlobalResetWindowMs);

                _recentForceRefreshTracks[trackId] = now;
                recentCount = _recentForceRefreshTracks.Count;
                if (recentCount >= GlobalResetDistinctTrackThreshold)
                {
                    _recentForceRefreshTracks.Clear();
                    shouldResetGlobal = true;
                }
            }

            if (shouldResetGlobal)
            {
                Log.Warn($"[YouTube] [{rawVideoId}] Force refresh across {recentCount} distinct tracks in {GlobalResetWindowMs / 1000}s — resetting global caches & PoToken");
                _poTokenProvider?.Invalidate();
                _nTokenDecryptor.InvalidateCache();
                _sigCipherDecryptor.InvalidateCache();
                _nTokenDecryptor.PlayerManager.InvalidateContext();
                Volatile.Read(ref _youtube)?.Videos.Streams.InvalidateCipherManifest();
            }
            else
            {
                Log.Info($"[YouTube] [{rawVideoId}] Scoped force refresh: cleared track cache only ({recentCount}/{GlobalResetDistinctTrackThreshold} tracks in window).");
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[YouTube] [{rawVideoId}] Force refresh cache purge failed: {ex.Message}");
        }
    }

    #endregion

    #region Diagnostic Logging & Cache Clear

    /// <summary>
    /// Attempts to quickly retrieve a stream descriptor from the RAM manifest cache without disk or network requests.
    /// Supports both full trackId (with yt_ prefix) and clean 11-character videoId.
    /// </summary>
    /// <param name="videoId">Video or track identifier.</param>
    /// <param name="format">Desired format.</param>
    /// <param name="bitrate">Desired bitrate.</param>
    public ResolvedStreamDescriptor? TryGetCachedStreamDescriptor(string videoId, AudioFormat? format, int bitrate)
    {
        string trackId = YoutubeIdHelper.ToTrackId(videoId);
        return _manifestRamCache.TryGetValue(trackId, out var manifest)
            ? SelectFromManifest(manifest, trackId, new StreamSelectionHint(format, bitrate), StreamSource.ProviderMemoryCache)
            : null;
    }

    /// <summary>
    /// Clears the manifest cache from RAM.
    /// </summary>
    public void ClearCache()
    {
        _manifestRamCache.Clear();
        Log.Info("[YouTube] RAM manifest cache cleared");
    }

    #endregion

    #region Dispose

    /// <summary>
    /// Releases all managed resources of the YouTube provider.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _nTokenDecryptor.OnComplexDecryptionStarted -= HandleNTokenDecryptionStarted;
        AuthService?.OnAuthStateChanged -= ReloadClient;
        _networkManager.NetworkRebuilt -= ReloadClient;

        _currentSearchSession?.Dispose();
        _currentSearchSession = null;

        Interlocked.Exchange(ref _youtube, null!)?.Dispose();
        _poTokenProvider?.Dispose();
        _poTokenProvider = null;

        _manifestRamCache.Clear();
        Log.Info("[YouTube] Provider disposed");
    }

    #endregion
}

public sealed partial class StreamOption : ObservableObject
{
    /// <summary>Typed container format.</summary>
    public AudioFormat Format { get; init; }

    /// <summary>Typed audio codec.</summary>
    public AudioCodec CodecType { get; init; }

    public double Bitrate { get; set; }
    public double SizeMb { get; set; }

    public string Container => Format.ToContainerName();
    public string Codec => CodecType.ToDisplayName();

    public string DisplayName => $"{Codec} {string.Format(LocalizationService.Instance["Stream_Bitrate"], Bitrate)} ({Container})";

    public string SizeMbFormatted => string.Format(
        LocalizationService.Instance["Stream_Format_Mb"],
        SizeMb);

    [ObservableProperty] public partial bool IsDownloaded { get; set; }
    [ObservableProperty] public partial bool IsActive { get; set; }
}
