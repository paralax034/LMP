using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using LMP.Core.Audio.Cache;
using LMP.Core.Audio.Normalization;
using LMP.Core.Data.Repositories;

namespace LMP.Core.Library;

/// <summary>
/// Track registry (Identity Map / L1 Cache) for managing in-memory <see cref="TrackInfo"/> instances.
/// Guarantees track object reference uniqueness during concurrent requests.
/// </summary>
public sealed class TrackRegistry
{
    private const int CleanupThreshold = 512;

    private readonly ConcurrentDictionary<string, WeakReference<TrackInfo>> _cache =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TrackInfo> _pinned =
        new(StringComparer.Ordinal);

    private readonly Lock _registryLock = new();
    // Shared local like commit gate; never held during a network fetch.
    internal SemaphoreSlim LikeWriteGate { get; } = new(1, 1);
    private long _acceptedLikeRevision;
    internal long AcceptedLikeRevision => Volatile.Read(ref _acceptedLikeRevision);

    private readonly ITrackRepository? _repository;
    private readonly IPlaylistRepository? _playlists;
    private readonly CookieAuthService? _auth;
    private readonly Func<string>? _ownerIdProvider;

    // Reference identity is the generation, so even returning to an earlier owner revokes old reads.
    internal sealed class OwnerScope(string ownerId)
    {
        public string OwnerId { get; } = ownerId;
    }

    private OwnerScope _ownerScope;

    private int _cleanupCounter;
    private AudioCacheManager? _subscribedCache;
    private AudioCacheManager? InitializedAudioCache =>
        Volatile.Read(ref _subscribedCache) ?? AudioSourceFactory.TryGetInitializedGlobalCache();

    /// <summary>
    /// Initializes a new instance of the track registry.
    /// </summary>
    /// <param name="repository">Track metadata repository.</param>
    /// <param name="playlists">Playlist relation management repository.</param>
    /// <param name="auth">Authentication service for extracting active user context.</param>
    public TrackRegistry(
        ITrackRepository? repository = null,
        IPlaylistRepository? playlists = null,
        CookieAuthService? auth = null)
    {
        _repository = repository;
        _playlists = playlists;
        _auth = auth;
        _ownerScope = new(CurrentOwnerId);
    }

    internal TrackRegistry(Func<string> ownerIdProvider, ITrackRepository repository)
        : this(repository)
    {
        _ownerIdProvider = ownerIdProvider;
        _ownerScope = new(CurrentOwnerId);
    }

    /// <summary>
    /// Active account identifier for end-to-end contextual data mapping.
    /// </summary>
    private string CurrentOwnerId => _ownerIdProvider?.Invoke() ?? _auth?.State?.DisplayId ?? "guest";

    // Call at the auth notification, not after the hydration debounce.
    internal OwnerScope CaptureOwnerScope()
    {
        lock (_registryLock)
        {
            return RefreshOwnerLocked();
        }
    }

    private OwnerScope RefreshOwnerLocked()
    {
        var ownerId = CurrentOwnerId;
        if (!string.Equals(_ownerScope.OwnerId, ownerId, StringComparison.Ordinal))
            ClearLocked(ownerId);
        return _ownerScope;
    }

    internal bool IsOwnerScopeCurrent(OwnerScope scope, CancellationToken ct = default) =>
        !ct.IsCancellationRequested &&
        ReferenceEquals(scope, Volatile.Read(ref _ownerScope)) &&
        string.Equals(scope.OwnerId, CurrentOwnerId, StringComparison.Ordinal);

    private void ClearLocked(string ownerId)
    {
        _cache.Clear();
        _pinned.Clear();
        Volatile.Write(ref _ownerScope, new OwnerScope(ownerId));
    }

    // DB reads can complete after a local edit. Only unknown owner state may be hydrated.
    // Metadata-only ingestion knows playlist membership but does not know the liked table.
    internal TrackInfo? TryPublishSnapshot(TrackInfo track, OwnerScope scope, CancellationToken ct,
        HashSet<string>? memberships = null, bool hasUserContext = true)
    {
        lock (_registryLock)
        {
            if (!IsOwnerScopeCurrent(scope, ct)) return null;
            bool detached = track.HasForeignOwnerScope(scope);
            if (detached)
            {
                track = track.CopyWithoutOwnerState();
                hasUserContext = false;
            }
            var canonical = TryGetCanonical(track.Id);
            bool alreadyCanonical = ReferenceEquals(canonical, track);

            if (canonical == null)
            {
                track.AttachOwnerStateScope(scope);
                if (memberships != null) track.InPlaylists = memberships;
                canonical = RegisterOrUpdateLocked(track, hasUserContext);
            }
            else if (!alreadyCanonical)
            {
                canonical.UpdateDescriptiveMetadata(track);
                if (detached) canonical.EnrichDeviceMetadata(track);
                if (!IsOwnerScopeCurrent(scope, ct)) return null;
                // PropertyChanged can synchronously perform a local edit under our reentrant lock.
                // Re-read the provenance before adopting any owner fields from the DB row.
                var known = canonical.GetKnownOwnerState(scope);
                if (hasUserContext && known != TrackInfo.KnownOwnerState.All)
                    canonical.ApplyOwnerSnapshot(track, known | TrackInfo.KnownOwnerState.Memberships);
            }

            if (!IsOwnerScopeCurrent(scope, ct)) return null;
            if ((canonical.GetKnownOwnerState(scope) & TrackInfo.KnownOwnerState.Memberships) == 0 &&
                (memberships != null || hasUserContext))
                canonical.InPlaylists = memberships ?? track.InPlaylists;
            if (hasUserContext) canonical.MarkKnownOwnerState(TrackInfo.KnownOwnerState.Likes);
            MatchLikedMembership(canonical);
            HydrateTrackFromAudioCache(canonical, InitializedAudioCache);
            if (!IsOwnerScopeCurrent(scope, ct)) return null;
            UpdatePinStatusInternal(canonical);
            return canonical;
        }
    }

    private static void MatchLikedMembership(TrackInfo track)
    {
        bool liked = track.IsLiked;
        if (track.InPlaylists.Contains(LibraryService.LikedPlaylistId) == liked) return;
        if (liked) track.AddPlaylistMembership(LibraryService.LikedPlaylistId);
        else track.RemovePlaylistMembership(LibraryService.LikedPlaylistId);
    }

    // Validation and canonical publication share the same gate as invalidation.
    internal TrackInfo? TryPublish(TrackInfo track, OwnerScope scope, CancellationToken ct,
        bool hasUserContext = true, HashSet<string>? memberships = null)
    {
        lock (_registryLock)
        {
            if (!IsOwnerScopeCurrent(scope, ct)) return null;
            // Memberships supplied by the caller belong to scope, not a detached UI model.
            bool detached = track.HasForeignOwnerScope(scope);
            if (detached) hasUserContext = false;
            // Do not mutate even the candidate outside this gate: it may already be canonical.
            if (memberships != null && !detached) track.InPlaylists = memberships;
            var canonical = RegisterOrUpdateLocked(track, hasUserContext);
            if (!IsOwnerScopeCurrent(scope, ct)) return null;
            if (!hasUserContext && memberships != null && !ReferenceEquals(track, canonical))
            {
                // Metadata may be untrusted while the membership snapshot is owner-bound DB data.
                canonical.InPlaylists = memberships;
                UpdatePinStatusInternal(canonical);
            }
            return IsOwnerScopeCurrent(scope, ct) ? canonical : null;
        }
    }

    internal TrackInfo? TrySetLikeState(TrackInfo track, OwnerScope scope, bool isLiked, CancellationToken ct) =>
        TrySetLikeState(track, scope, isLiked, ct, null, out _);

    internal TrackInfo? TrySetLikeState(TrackInfo track, OwnerScope scope, bool isLiked, CancellationToken ct,
        Func<TrackInfo, bool, Action?>? onAccepted, out Action? afterAdmission) =>
        TrySetLikeState(track, scope, isLiked, ct, onAccepted, out afterAdmission, out _);

    internal TrackInfo? TrySetLikeState(TrackInfo track, OwnerScope scope, bool isLiked, CancellationToken ct,
        Func<TrackInfo, bool, Action?>? onAccepted, out Action? afterAdmission, out bool writeRequired)
    {
        afterAdmission = null;
        writeRequired = false;
        lock (_registryLock)
        {
            if (!IsOwnerScopeCurrent(scope, ct)) return null;
            var canonical = RegisterOrUpdateLocked(track, hasUserContext: false);
            if (!IsOwnerScopeCurrent(scope, ct)) return null;
            bool previousLiked = canonical.IsLiked;
            writeRequired = previousLiked != isLiked ||
                (canonical.GetKnownOwnerState(scope) & TrackInfo.KnownOwnerState.Likes) == 0;
            canonical.SetLikedState(isLiked);
            if (!IsOwnerScopeCurrent(scope, ct)) return null;
            MatchLikedMembership(canonical);
            if (!IsOwnerScopeCurrent(scope, ct)) return null;
            UpdatePinStatusInternal(canonical);
            // PropertyChanged may have reentered and superseded this decision. Only the
            // actual still-current change is eligible for a cloud outbox admission.
            if (writeRequired) Interlocked.Increment(ref _acceptedLikeRevision);
            if (previousLiked != isLiked && canonical.IsLiked == isLiked)
                afterAdmission = onAccepted?.Invoke(canonical, previousLiked);
            return canonical;
        }
    }
    // Import owns the shared commit gate. Do not copy cloud metadata into a different owner or
    // publish a snapshot after a reentrant local decision or account change.
    internal bool TryPublishImportedLike(TrackInfo track, OwnerScope scope, long revision, CancellationToken ct)
    {
        lock (_registryLock)
        {
            if (!IsOwnerScopeCurrent(scope, ct) || AcceptedLikeRevision != revision) return false;
            var canonical = RegisterOrUpdateLocked(track, hasUserContext: false);
            if (!IsOwnerScopeCurrent(scope, ct) || AcceptedLikeRevision != revision) return false;
            canonical.SetLikedState(true);
            if (!IsOwnerScopeCurrent(scope, ct) || AcceptedLikeRevision != revision) return false;
            MatchLikedMembership(canonical);
            if (!IsOwnerScopeCurrent(scope, ct) || AcceptedLikeRevision != revision) return false;
            UpdatePinStatusInternal(canonical);
            return true;
        }
    }

    internal void TrySetPlaylistMembership(string trackId, string playlistId, bool included, OwnerScope scope,
        CancellationToken ct)
    {
        lock (_registryLock)
        {
            if (!IsOwnerScopeCurrent(scope, ct) || TryGetCanonical(trackId) is not { } track) return;
            if (included) track.AddPlaylistMembership(playlistId);
            else track.RemovePlaylistMembership(playlistId);
            if (IsOwnerScopeCurrent(scope, ct)) UpdatePinStatusInternal(track);
        }
    }

    internal bool TryUpdateMemberships(TrackInfo track, OwnerScope scope, HashSet<string> memberships, CancellationToken ct)
    {
        lock (_registryLock)
        {
            if (!IsOwnerScopeCurrent(scope, ct) || !ReferenceEquals(TryGetCanonical(track.Id), track)) return false;
            track.InPlaylists = memberships;
            UpdatePinStatusInternal(track);
            return IsOwnerScopeCurrent(scope, ct);
        }
    }

    /// <summary>
    /// Registers a new track in the cache or updates metadata of an existing canonical instance.
    /// </summary>
    /// <param name="incoming">Incoming track instance with updated metadata.</param>
    /// <returns>Canonical (unique) track instance from the memory cache.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TrackInfo RegisterOrUpdate(TrackInfo incoming) =>
        RegisterOrUpdate(incoming, hasUserContext: false);

    /// <summary>
    /// Registers a new track in the cache or updates metadata of an existing canonical instance taking into account user context.
    /// </summary>
    /// <param name="incoming">Incoming track instance with updated metadata.</param>
    /// <param name="hasUserContext">Indicates whether data originated from a trusted source with authorized user context (DB, likes sync).</param>
    /// <returns>Canonical (unique) track instance from the memory cache.</returns>
    /// <remarks>
    /// Performs track pinning synchronization in strong memory: if a track loses its status as liked, downloaded, or added to a playlist,
    /// it is automatically evicted from the strong reference dictionary and moves to the weak cache for timely garbage collection.
    /// </remarks>
    public TrackInfo RegisterOrUpdate(TrackInfo incoming, bool hasUserContext)
    {
        lock (_registryLock)
        {
            RefreshOwnerLocked();
            return RegisterOrUpdateLocked(incoming, hasUserContext);
        }
    }

    private TrackInfo RegisterOrUpdateLocked(TrackInfo incoming, bool hasUserContext)
    {
        if (string.IsNullOrEmpty(incoming.Id)) return incoming;

        if ((Interlocked.Increment(ref _cleanupCounter) & (CleanupThreshold - 1)) == 0)
        {
            Task.Run(CleanupDeadReferences);
        }

        var activeCache = InitializedAudioCache;
        // TrackInfo metadata notifies observers synchronously; a callback can revoke the scope
        // reentrantly while we hold the lock. Never re-pin the detached object on return.
        var generation = _ownerScope;
        bool detached = incoming.HasForeignOwnerScope(generation);
        if (detached) hasUserContext = false;
        if (_pinned.TryGetValue(incoming.Id, out var pinned))
        {
            MergeRegisteredMetadata(pinned, incoming, generation, hasUserContext, detached);
            HydrateTrackFromAudioCache(pinned, activeCache);
            if (ReferenceEquals(generation, _ownerScope)) UpdatePinStatusInternal(pinned);
            return pinned;
        }

        if (_cache.TryGetValue(incoming.Id, out var weakRef) && weakRef.TryGetTarget(out var cached))
        {
            MergeRegisteredMetadata(cached, incoming, generation, hasUserContext, detached);
            HydrateTrackFromAudioCache(cached, activeCache);
            if (ReferenceEquals(generation, _ownerScope)) UpdatePinStatusInternal(cached);
            return cached;
        }

        if (detached) incoming = incoming.CopyWithoutOwnerState();
        incoming.AttachOwnerStateScope(generation);
        if (hasUserContext) incoming.MarkKnownOwnerState(TrackInfo.KnownOwnerState.All);
        _cache[incoming.Id] = new WeakReference<TrackInfo>(incoming);
        HydrateTrackFromAudioCache(incoming, activeCache);
        if (IsOwnerScopeCurrent(generation))
        {
            UpdatePinStatusInternal(incoming);
            incoming.NotifySearchProjectionPublished();
        }
        return incoming;
    }

    private static void MergeRegisteredMetadata(TrackInfo canonical, TrackInfo incoming, OwnerScope scope,
        bool hasUserContext, bool detached)
    {
        if (detached)
        {
            canonical.UpdateDescriptiveMetadata(incoming);
            canonical.EnrichDeviceMetadata(incoming);
            return;
        }

        if (!ReferenceEquals(canonical, incoming))
        {
            // An untrusted raw metadata object must never resurrect a known unlike.
            if (!hasUserContext && (canonical.GetKnownOwnerState(scope) & TrackInfo.KnownOwnerState.Likes) != 0)
                canonical.UpdateDescriptiveMetadata(incoming);
            else
                canonical.UpdateMetadata(incoming, hasUserContext);
        }
        // A self-registration cannot assert that an unknown model actually had a DB context.
        if (hasUserContext && !ReferenceEquals(canonical, incoming))
            canonical.MarkKnownOwnerState(TrackInfo.KnownOwnerState.All);
    }

    /// <summary>
    /// Enriches the runtime track model with local cache status and metadata normalization.
    /// In the LUFS model, the source of truth is strictly <see cref="TrackInfo.IntegratedLufs"/>.
    /// </summary>
    /// <param name="track">Canonical track instance.</param>
    /// <param name="audioCache">Audio cache manager.</param>
    private static void HydrateTrackFromAudioCache(TrackInfo track, AudioCacheManager? audioCache)
    {
        if (audioCache == null || string.IsNullOrEmpty(track.Id))
            return;

        AudioCacheEntry? completeEntry = null;

        if (!track.IsDownloaded && !track.IsCached)
        {
            completeEntry = audioCache.FindBestCacheByTrackId(track.Id);
            if (completeEntry != null)
                track.MarkAsCached(completeEntry.Format, completeEntry.Bitrate);
        }

        if (track.HasIntegratedLufs)
            return;

        var metadataEntry = completeEntry
            ?? audioCache.FindBestCacheByTrackId(track.Id)
            ?? audioCache.FindBestStartupCache(track.Id, 0);

        if (metadataEntry == null)
            return;

        TrackNormalizationHydrator.HydrateNormalization(track, metadataEntry);
    }

    /// <summary>
    /// Performs a fast attempt to retrieve a track from the in-memory L1 cache without database calls.
    /// </summary>
    /// <param name="id">Unique track identifier.</param>
    /// <returns>Canonical track instance, or <c>null</c> if it was collected by GC.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TrackInfo? TryGet(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;

        var scope = Volatile.Read(ref _ownerScope);
        if (!IsOwnerScopeCurrent(scope)) return null;
        var track = TryGetCanonical(id);
        return IsOwnerScopeCurrent(scope) ? track : null;
    }

    private TrackInfo? TryGetCanonical(string id)
    {
        if (_pinned.TryGetValue(id, out var pinned)) return pinned;
        if (_cache.TryGetValue(id, out var weak) && weak.TryGetTarget(out var cached)) return cached;

        return null;
    }

    /// <summary>
    /// Returns the canonical track instance, fetching it from the database on cache miss.
    /// </summary>
    /// <param name="id">Track identifier.</param>
    /// <param name="ct">Cancellation token for the asynchronous operation.</param>
    /// <returns>Track instance, or <c>null</c> if the track does not exist in the DB.</returns>
    public async ValueTask<TrackInfo?> GetOrLoadAsync(string id, CancellationToken ct = default)
    {
        var scope = CaptureOwnerScope();
        if (!IsOwnerScopeCurrent(scope, ct)) return null;
        var cached = TryGet(id);
        if (cached != null) return IsOwnerScopeCurrent(scope, ct) ? cached : null;

        if (_repository == null) return null;

        var fromDb = await _repository.GetByIdAsync(id, scope.OwnerId, ct).ConfigureAwait(false);
        if (fromDb == null || !IsOwnerScopeCurrent(scope, ct)) return null;

        var memberships = _playlists == null ? null :
            await _playlists.GetPlaylistsForTrackAsync(id, scope.OwnerId, ct).ConfigureAwait(false);
        return TryPublishSnapshot(fromDb, scope, ct, memberships);
    }

    internal async ValueTask<TrackInfo?> ResolveLikeStateAsync(
        TrackInfo incoming, OwnerScope scope, CancellationToken ct)
    {
        if (!IsOwnerScopeCurrent(scope, ct)) return null;
        var cached = TryGet(incoming.Id);
        if (cached != null && (cached.GetKnownOwnerState(scope) & TrackInfo.KnownOwnerState.Likes) != 0)
            return IsOwnerScopeCurrent(scope, ct) ? cached : null;
        if (_repository == null) return null;

        var row = await _repository.GetByIdAsync(incoming.Id, scope.OwnerId, ct).ConfigureAwait(false);
        if (!IsOwnerScopeCurrent(scope, ct)) return null;
        var memberships = _playlists == null ? null :
            await _playlists.GetPlaylistsForTrackAsync(incoming.Id, scope.OwnerId, ct).ConfigureAwait(false);
        // A successful no-row read also establishes a known unlike, but never trusts the UI object's state.
        return TryPublishSnapshot(row ?? (cached ?? incoming).CopyWithoutOwnerState(), scope, ct, memberships);
    }

    /// <summary>
    /// Loads tracks from the DB, registers them in the cache, and returns the loaded instances directly,
    /// preserving the order of the input identifier list.
    /// <para>
    /// Returns an empty list if the captured owner scope is revoked or cancellation is observed;
    /// never combines cached or loaded results from different owner generations.
    /// </para>
    /// </summary>
    /// <param name="ids">Ordered list of track identifiers.</param>
    /// <param name="ct">Cancellation token for the asynchronous operation.</param>
    /// <returns>List of tracks matching the order of <paramref name="ids"/>. Identifiers missing from the DB are omitted.</returns>
    public Task<List<TrackInfo>> PreloadAndReturnAsync(
        IReadOnlyList<string> ids, CancellationToken ct = default) =>
        PreloadAndReturnAsync(ids, CaptureOwnerScope(), ct);

    internal async Task<List<TrackInfo>> PreloadAndReturnAsync(
        IReadOnlyList<string> ids, OwnerScope scope, CancellationToken ct)
    {
        if (_repository == null || ids.Count == 0) return [];

        if (!IsOwnerScopeCurrent(scope, ct)) return [];
        var found = new Dictionary<string, TrackInfo>(ids.Count, StringComparer.Ordinal);
        var toLoad = new List<string>();

        for (int i = 0; i < ids.Count; i++)
        {
            var id = ids[i];
            var cached = TryGet(id);
            if (cached != null)
                found[id] = cached;
            else
                toLoad.Add(id);
        }

        if (toLoad.Count > 0)
        {
            if (!IsOwnerScopeCurrent(scope, ct)) return [];
            var loaded = await _repository.GetByIdsAsync(toLoad, scope.OwnerId, ct).ConfigureAwait(false);
            if (!IsOwnerScopeCurrent(scope, ct)) return [];

            Dictionary<string, HashSet<string>>? playlistsMap = null;
            if (_playlists != null && loaded.Count > 0)
            {
                var loadedIds = new List<string>(loaded.Count);
                for (int i = 0; i < loaded.Count; i++)
                    loadedIds.Add(loaded[i].Id);

                playlistsMap = await _playlists.GetPlaylistsForTracksAsync(
                    loadedIds, scope.OwnerId, ct).ConfigureAwait(false);
            }

            for (int i = 0; i < loaded.Count; i++)
            {
                var track = loaded[i];

                var canonical = TryPublishSnapshot(track, scope, ct, playlistsMap?.GetValueOrDefault(track.Id));
                if (canonical == null) return [];
                found[canonical.Id] = canonical;
            }
        }

        var result = new List<TrackInfo>(ids.Count);
        for (int i = 0; i < ids.Count; i++)
        {
            if (found.TryGetValue(ids[i], out var track))
                result.Add(track);
        }

        return IsOwnerScopeCurrent(scope, ct) ? result : [];
    }

    /// <summary>
    /// Internal method for updating strong memory pinning of a track.
    /// Pins a track in strong references if it is liked, downloaded, or linked to user playlists.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool UpdatePinStatusInternal(TrackInfo track)
    {
        bool shouldPin = track.IsLiked ||
                        track.IsDownloaded ||
                        track.IsDisliked ||
                        track.InPlaylists.Count > 0;

        if (shouldPin)
        {
            _pinned.TryAdd(track.Id, track);
        }
        else
        {
            _pinned.TryRemove(track.Id, out _);
        }

        return shouldPin;
    }

    /// <summary>
    /// Updates the strong pin status of a track in RAM.
    /// </summary>
    /// <param name="track">Track instance.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void UpdatePinStatus(TrackInfo track)
    {
        lock (_registryLock)
        {
            RefreshOwnerLocked();
            // An operation retaining a detached object must not repin it after a profile change.
            if (ReferenceEquals(TryGetCanonical(track.Id), track))
                UpdatePinStatusInternal(track);
        }
    }

    /// <summary>
    /// Warmup/populates the L1 cache during library initialization or account switching.
    /// Optimized to prevent memory leaks when dealing with recent track lists.
    /// </summary>
    /// <param name="ct">Cancellation token for the asynchronous operation.</param>
    public Task HydrateAsync(CancellationToken ct = default) => HydrateAsync(CaptureOwnerScope(), ct);

    internal async Task<bool> HydrateAsync(OwnerScope scope, CancellationToken ct = default)
    {
        if (!IsOwnerScopeCurrent(scope, ct)) return false;
        if (_repository == null) return true;

        Log.Info("[TrackRegistry] Hydrating from database...");
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var likedTask = _repository.GetLikedAsync(scope.OwnerId, 1000, 0, ct);
        var downloadTask = _repository.GetDownloadedAsync(scope.OwnerId, 1000, 0, ct);
        var recentTask = _repository.GetRecentlyPlayedAsync(scope.OwnerId, 100, ct);

        await Task.WhenAll(likedTask, downloadTask, recentTask).ConfigureAwait(false);
        if (!IsOwnerScopeCurrent(scope, ct)) return false;

        var pinnedCandidates = new List<TrackInfo>(
            likedTask.Result.Count + downloadTask.Result.Count);

        pinnedCandidates.AddRange(likedTask.Result);
        pinnedCandidates.AddRange(downloadTask.Result);

        var allIds = new HashSet<string>(
            pinnedCandidates.Count + recentTask.Result.Count,
            StringComparer.Ordinal);

        for (int i = 0; i < pinnedCandidates.Count; i++)
            allIds.Add(pinnedCandidates[i].Id);

        for (int i = 0; i < recentTask.Result.Count; i++)
            allIds.Add(recentTask.Result[i].Id);

        Dictionary<string, HashSet<string>>? playlistsMap = null;
        if (_playlists != null && allIds.Count > 0)
            playlistsMap = await _playlists.GetPlaylistsForTracksAsync(allIds, scope.OwnerId, ct).ConfigureAwait(false);
        if (!IsOwnerScopeCurrent(scope, ct)) return false;

        for (int i = 0; i < pinnedCandidates.Count; i++)
        {
            var t = pinnedCandidates[i];

            if (TryPublishSnapshot(t, scope, ct, playlistsMap?.GetValueOrDefault(t.Id)) == null) return false;
        }

        for (int i = 0; i < recentTask.Result.Count; i++)
        {
            var t = recentTask.Result[i];
            if (TryPublishSnapshot(t, scope, ct, playlistsMap?.GetValueOrDefault(t.Id)) == null) return false;
        }

        if (!IsOwnerScopeCurrent(scope, ct)) return false;
        InitializedAudioCache?.HydrateCacheStatus(_pinned.Values);
        // Do not trigger lazy GlobalCache creation during hydration: LibraryService.IsInitialized
        // is not set until InitializeAsync finishes, so premature creation falls back to 2048 MB
        // and can evict cached tracks. The cache factory subscribes when it creates the actual cache.

        sw.Stop();
        Log.Info($"[TrackRegistry] Hydrated {_pinned.Count} pinned tracks in {sw.ElapsedMilliseconds}ms");
        return IsOwnerScopeCurrent(scope, ct);
    }

    /// <summary>
    /// Flushes modified metadata of memory-pinned tracks to persistent storage.
    /// </summary>
    /// <param name="ct">Cancellation token for the asynchronous operation.</param>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        if (_repository == null) return;

        var tracks = _pinned.Values.ToList();
        if (tracks.Count == 0) return;

        try
        {
            await _repository.UpsertBatchAsync(tracks, ct).ConfigureAwait(false);
            Log.Info($"[TrackRegistry] Flushed {tracks.Count} tracks to database");
        }
        catch (Exception ex)
        {
            Log.Error($"[TrackRegistry] Flush failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Returns all tracks currently held in memory by strong references.
    /// </summary>
    /// <returns>An enumerable of pinned tracks.</returns>
    public IEnumerable<TrackInfo> GetPinnedTracks() => _pinned.Values;

    /// <summary>
    /// Cleans up weak references to tracks that have already been collected by garbage collection.
    /// </summary>
    /// <returns>The number of keys successfully purged from the registry.</returns>
    public int CleanupDeadReferences()
    {
        var maxDeadCount = _cache.Count;
        if (maxDeadCount == 0) return 0;

        var deadEntries = ArrayPool<KeyValuePair<string, WeakReference<TrackInfo>>>.Shared.Rent(maxDeadCount);
        int deadCount = 0;

        try
        {
            foreach (var kvp in _cache)
            {
                if (!kvp.Value.TryGetTarget(out _) && !_pinned.ContainsKey(kvp.Key))
                {
                    if (deadCount < deadEntries.Length)
                    {
                        deadEntries[deadCount++] = kvp;
                    }
                }
            }

            int removedCount = 0;
            for (int i = 0; i < deadCount; i++)
            {
                if (_cache.TryRemove(deadEntries[i]))
                    removedCount++;
            }

            return removedCount;
        }
        finally
        {
            ArrayPool<KeyValuePair<string, WeakReference<TrackInfo>>>.Shared.Return(deadEntries, clearArray: true);
        }
    }

    /// <summary>
    /// Completely purges all in-memory cache levels.
    /// Invoked when switching user accounts.
    /// </summary>
    public void Clear()
    {
        lock (_registryLock)
        {
            ClearLocked(CurrentOwnerId);
        }
        Log.Debug("[TrackRegistry] Memory caches successfully cleared on profile transition.");
    }

    /// <summary>
    /// Binds the registry to its singleton cache before that cache is published or enforced.
    /// Does not create the cache from the registry or wait for disk hydration on the UI thread.
    /// </summary>
    internal Task SubscribeToCacheEvents(AudioCacheManager cache)
    {
        if (Interlocked.CompareExchange(ref _subscribedCache, cache, null) != null)
            return Task.CompletedTask;

        cache.OnCacheCleared += HandleCacheCleared;
        cache.OnFormatCached += HandleFormatCached;
        cache.OnEntryEvicted += trackId => HandleEntryEvicted(cache, trackId);

        Log.Info("[TrackRegistry] Subscribed to AudioCache events");
        // Pinned tracks may already exist in fast startup. Disk recovery must not block first access.
        return Task.Run(() =>
        {
            try { cache.HydrateCacheStatus(_pinned.Values); }
            catch (Exception ex) { Log.Warn($"[TrackRegistry] Cache hydration error: {ex.Message}"); }
        });
    }

    /// <summary>
    /// Resets the IsCached track status upon eviction from the LRU cache.
    /// </summary>
    private void HandleEntryEvicted(AudioCacheManager cache, string trackId)
    {
        if (TryGet(trackId) is { IsCached: true, IsDownloaded: false } track
            && cache.FindBestCacheByTrackId(trackId) == null)
        {
            track.ClearCacheStatus();
            Log.Debug($"[TrackRegistry] Evicted cache status reset for track {trackId}");
        }
    }

    /// <summary>
    /// Resets the local cache flag when the disk Cache directory is cleared.
    /// </summary>
    private void HandleCacheCleared()
    {
        int cleared = 0;

        foreach (var track in _pinned.Values)
        {
            if (track.IsCached && !track.IsDownloaded)
            {
                track.ClearCacheStatus();
                cleared++;
            }
        }

        foreach (var weakRef in _cache.Values)
        {
            if (weakRef.TryGetTarget(out var track) && track.IsCached && !track.IsDownloaded)
            {
                if (!_pinned.ContainsKey(track.Id))
                {
                    track.ClearCacheStatus();
                    cleared++;
                }
            }
        }

        Log.Info($"[TrackRegistry] Cache cleared: reset IsCached on {cleared} tracks");
    }

    /// <summary>
    /// Handles successful completion of local track caching by updating its runtime properties.
    /// </summary>
    private void HandleFormatCached(string trackId, AudioFormat format, int bitrate, bool isDownloaded)
    {
        if (TryGet(trackId) is not { } track) return;

        if (isDownloaded)
            track.MarkAsDownloaded(track.LocalPath ?? "", format, bitrate);
        else
            track.MarkAsCached(format, bitrate);

        Log.Debug($"[TrackRegistry] Marked track {trackId} as cached ({format}/{bitrate}kbps)");
    }
}