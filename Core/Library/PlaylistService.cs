using LMP.Core.Data.Repositories;

namespace LMP.Core.Library;

/// <summary>
/// Unified centralized service for managing the playlist lifecycle.
/// Serves as the Single Source of Truth for CRUD operations, track bindings, and two-way cloud synchronization.
/// </summary>
public sealed class PlaylistService
{
    private readonly IPlaylistRepository _playlists;
    private readonly ITrackRepository _tracks;
    private readonly TrackRegistry _registry;
    private readonly CookieAuthService _auth;
    private readonly PlaylistSyncService _syncService;
    private readonly LibraryService? _library;

    private readonly Dictionary<string, HashSet<string>> _playlistTrackIndex = new(StringComparer.Ordinal);
    private readonly Lock _indexLock = new();
    private readonly SemaphoreSlim _indexInitLock = new(1, 1);
    private volatile bool _isIndexInitialized;

    public event Action<Playlist>? OnPlaylistChanged;
    public event Action<string>? OnPlaylistRemoved;
    public event Action<string, IReadOnlyList<string>>? OnTracksAddedToPlaylist;

    private string CurrentOwnerId => _auth.State.DisplayId;
    internal TrackRegistry.OwnerScope CaptureOwnerScope() => _registry.CaptureOwnerScope();
    internal bool IsOwnerScopeCurrent(TrackRegistry.OwnerScope scope, CancellationToken ct = default) =>
        _registry.IsOwnerScopeCurrent(scope, ct);

    private static Playlist CreateLikedPlaylist(string ownerId, int trackCount) => new()
    {
        Id = LibraryService.LikedPlaylistId,
        StoredName = "Liked",
        SyncMode = PlaylistSyncMode.LocalOnly,
        Ownership = PlaylistOwnership.System,
        TrackCount = trackCount,
        OwnerChannelId = ownerId,
        OwnerId = ownerId
    };

    public PlaylistService(
        IPlaylistRepository playlists,
        ITrackRepository tracks,
        TrackRegistry registry,
        CookieAuthService auth,
        PlaylistSyncService syncService,
        LibraryService? library = null)
    {
        ArgumentNullException.ThrowIfNull(playlists);
        ArgumentNullException.ThrowIfNull(tracks);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(syncService);

        _playlists = playlists;
        _tracks = tracks;
        _registry = registry;
        _auth = auth;
        _syncService = syncService;
        _library = library;

        _auth.OnAuthStateChanged += InvalidateIndex;
        _syncService.OnCloudPlaylistStateChanged += playlist => OnPlaylistChanged?.Invoke(playlist);
    }

    #region Read API

    public Task<Playlist?> GetPlaylistAsync(string id, CancellationToken ct = default) =>
        GetPlaylistAsync(id, _registry.CaptureOwnerScope(), ct);

    internal async Task<Playlist?> GetPlaylistAsync(string id, TrackRegistry.OwnerScope scope, CancellationToken ct)
    {
        if (!_registry.IsOwnerScopeCurrent(scope, ct)) return null;
        if (id == LibraryService.LikedPlaylistId)
        {
            int count = await _tracks.CountLikedAsync(scope.OwnerId, ct).ConfigureAwait(false);
            return _registry.IsOwnerScopeCurrent(scope, ct) ? CreateLikedPlaylist(scope.OwnerId, count) : null;
        }

        var playlist = await _playlists.GetByIdAsync(id, scope.OwnerId, ct).ConfigureAwait(false);
        return _registry.IsOwnerScopeCurrent(scope, ct) ? playlist : null;
    }

    public async Task<(Playlist Playlist, int TrackCount)?> GetPlaylistWithCountAsync(string playlistId, CancellationToken ct = default)
    {
        var scope = _registry.CaptureOwnerScope();
        if (playlistId == LibraryService.LikedPlaylistId)
        {
            var pl = await GetPlaylistAsync(playlistId, scope, ct).ConfigureAwait(false);
            if (pl == null) return null;
            return (pl, pl.TrackCount);
        }

        var playlist = await GetPlaylistAsync(playlistId, scope, ct).ConfigureAwait(false);
        if (playlist == null) return null;
        var count = await _playlists.GetTrackCountAsync(playlistId, scope.OwnerId, ct).ConfigureAwait(false);
        return _registry.IsOwnerScopeCurrent(scope, ct) ? (playlist, count) : null;
    }

    public async Task<List<(Playlist Playlist, int TrackCount)>> GetAllPlaylistsWithCountsAsync(CancellationToken ct = default)
    {
        var scope = _registry.CaptureOwnerScope();
        var localList = await _playlists.GetAllWithCountsAsync(scope.OwnerId, ct).ConfigureAwait(false);
        if (!_registry.IsOwnerScopeCurrent(scope, ct)) return [];
        int likedCount = await _tracks.CountLikedAsync(scope.OwnerId, ct).ConfigureAwait(false);
        if (!_registry.IsOwnerScopeCurrent(scope, ct)) return [];

        var likedPlaylist = CreateLikedPlaylist(scope.OwnerId, likedCount);

        var result = new List<(Playlist Playlist, int TrackCount)>(localList.Count + 1)
        {
            (likedPlaylist, likedCount)
        };
        result.AddRange(localList);

        return _registry.IsOwnerScopeCurrent(scope, ct) ? result : [];
    }

    public async Task<List<Playlist>> GetAllPlaylistsAsync(CancellationToken ct = default)
    {
        var withCounts = await GetAllPlaylistsWithCountsAsync(ct).ConfigureAwait(false);
        var result = new List<Playlist>(withCounts.Count);
        for (int i = 0; i < withCounts.Count; i++)
        {
            var pl = withCounts[i].Playlist;
            pl.TrackCount = withCounts[i].TrackCount;
            result.Add(pl);
        }
        return result;
    }

    public Task<List<string>> GetPlaylistTrackIdsAsync(string playlistId, CancellationToken ct = default) =>
        GetPlaylistTrackIdsAsync(playlistId, _registry.CaptureOwnerScope(), ct);

    internal async Task<List<string>> GetPlaylistTrackIdsAsync(string playlistId, TrackRegistry.OwnerScope scope,
        CancellationToken ct)
    {
        if (!_registry.IsOwnerScopeCurrent(scope, ct)) return [];
        var ids = playlistId == LibraryService.LikedPlaylistId
            ? await _tracks.GetLikedTrackIdsAsync(scope.OwnerId, 10000, 0, ct).ConfigureAwait(false)
            : await _playlists.GetTrackIdsAsync(playlistId, scope.OwnerId, ct).ConfigureAwait(false);
        return _registry.IsOwnerScopeCurrent(scope, ct) ? ids : [];
    }

    public Task<List<TrackInfo>> GetPlaylistTracksAsync(string playlistId, CancellationToken ct = default) =>
            GetPlaylistTracksAsync(playlistId, limit: 10000, offset: 0, ct);

    public Task<List<TrackInfo>> GetPlaylistTracksAsync(string playlistId, int limit, int offset = 0, CancellationToken ct = default) =>
        GetPlaylistTracksAsync(playlistId, _registry.CaptureOwnerScope(), ct, limit, offset);

    internal Task<List<TrackInfo>> GetPlaylistTracksAsync(string playlistId, TrackRegistry.OwnerScope scope,
        CancellationToken ct, int limit = 10000, int offset = 0)
    {
        if (!_registry.IsOwnerScopeCurrent(scope, ct)) return Task.FromResult<List<TrackInfo>>([]);
        if (playlistId == LibraryService.LikedPlaylistId)
            return ReadLikedPlaylistAsync(_registry, scope, _tracks.GetLikedAsync(scope.OwnerId, limit, offset, ct),
                _playlists.GetPlaylistsForTracksAsync, ct);

        return ReadPlaylistIdsAsync(_registry, scope,
            _playlists.GetTrackIdsAsync(playlistId, scope.OwnerId, limit, offset, ct), ct);
    }

    internal static async Task<List<TrackInfo>> ReadLikedPlaylistAsync(TrackRegistry registry,
        TrackRegistry.OwnerScope scope, Task<List<TrackInfo>> read, LibraryService.ReadMemberships readMemberships,
        CancellationToken ct)
    {
        var liked = await LibraryService.PublishOwnerPageAsync(registry, scope, new(read), readMemberships, ct)
            .ConfigureAwait(false);
        // A local unlike might have won since the rows were read.
        liked.RemoveAll(static track => !track.IsLiked);
        return registry.IsOwnerScopeCurrent(scope, ct) ? liked : [];
    }

    internal static async Task<List<TrackInfo>> ReadPlaylistIdsAsync(TrackRegistry registry,
        TrackRegistry.OwnerScope scope, Task<List<string>> read, CancellationToken ct)
    {
        var ids = await read.ConfigureAwait(false);
        if (!registry.IsOwnerScopeCurrent(scope, ct)) return [];
        return await registry.PreloadAndReturnAsync(ids, scope, ct).ConfigureAwait(false);
    }

    public async Task<TimeSpan> GetPlaylistTotalDurationAsync(string playlistId, CancellationToken ct = default)
    {
        if (playlistId == LibraryService.LikedPlaylistId)
        {
            var ticks = await _tracks.GetLikedTotalDurationTicksAsync(CurrentOwnerId, ct).ConfigureAwait(false);
            return TimeSpan.FromTicks(ticks);
        }

        var ticksTotal = await _playlists.GetTotalDurationTicksAsync(playlistId, CurrentOwnerId, ct).ConfigureAwait(false);
        return TimeSpan.FromTicks(ticksTotal);
    }

    public async Task<List<Playlist>> GetEditablePlaylistsAsync(CancellationToken ct = default)
    {
        var all = await GetAllPlaylistsAsync(ct).ConfigureAwait(false);
        var editable = new List<Playlist>(all.Count);
        for (int i = 0; i < all.Count; i++)
        {
            var p = all[i];
            if (p.Id != LibraryService.LikedPlaylistId && p.CanEditTracks)
                editable.Add(p);
        }
        return editable;
    }

    #endregion

    #region In-Memory Reverse Index & Membership Status

    public async Task EnsureIndexInitializedAsync(CancellationToken ct = default)
    {
        if (_isIndexInitialized) return;

        await _indexInitLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_isIndexInitialized) return;

            var scope = _registry.CaptureOwnerScope();
            var playlists = await _playlists.GetAllAsync(scope.OwnerId, ct).ConfigureAwait(false);
            if (!_registry.IsOwnerScopeCurrent(scope, ct)) return;
            var batchTrackIdsMap = await _playlists.GetAllPlaylistTrackIdsAsync(scope.OwnerId, ct).ConfigureAwait(false);

            lock (_indexLock)
            {
                if (!_registry.IsOwnerScopeCurrent(scope, ct))
                    return;

                for (int i = 0; i < playlists.Count; i++)
                {
                    var p = playlists[i];
                    if (!p.IsEditable) continue;

                    if (!batchTrackIdsMap.TryGetValue(p.Id, out var loadedTrackIds))
                    {
                        loadedTrackIds = new HashSet<string>(StringComparer.Ordinal);
                    }

                    if (_playlistTrackIndex.TryGetValue(p.Id, out var existingSet))
                    {
                        existingSet.UnionWith(loadedTrackIds);
                    }
                    else
                    {
                        _playlistTrackIndex[p.Id] = loadedTrackIds;
                    }
                }

                _isIndexInitialized = true;
            }
        }
        finally
        {
            _indexInitLock.Release();
        }
    }

    private void InvalidateIndex()
    {
        lock (_indexLock)
        {
            _playlistTrackIndex.Clear();
            _isIndexInitialized = false;
        }
    }

    public (PlaylistMembershipState State, int IncludedCount, int TotalCount) GetMembershipStatus(
        string playlistId,
        IReadOnlyList<TrackInfo> targets)
    {
        if (targets.Count == 0)
            return (PlaylistMembershipState.None, 0, 0);

        HashSet<string>? trackIds;
        lock (_indexLock)
        {
            _playlistTrackIndex.TryGetValue(playlistId, out trackIds);
        }

        if (trackIds == null || trackIds.Count == 0)
            return (PlaylistMembershipState.None, 0, targets.Count);

        int matchCount = 0;
        for (int i = 0; i < targets.Count; i++)
        {
            if (trackIds.Contains(targets[i].Id))
                matchCount++;
        }

        if (matchCount == 0)
            return (PlaylistMembershipState.None, 0, targets.Count);

        if (matchCount == targets.Count)
            return (PlaylistMembershipState.All, matchCount, targets.Count);

        return (PlaylistMembershipState.Indeterminate, matchCount, targets.Count);
    }

    public Task<PlaylistMembershipState> ToggleTracksMembershipAsync(string playlistId,
        IReadOnlyList<TrackInfo> targets, CancellationToken ct = default) =>
        ToggleTracksMembershipAsync(playlistId, targets, _registry.CaptureOwnerScope(), ct);

    internal async Task<PlaylistMembershipState> ToggleTracksMembershipAsync(
        string playlistId, IReadOnlyList<TrackInfo> targets, TrackRegistry.OwnerScope scope, CancellationToken ct = default)
    {
        if (targets.Count == 0 || !_registry.IsOwnerScopeCurrent(scope, ct))
            return PlaylistMembershipState.None;

        await EnsureIndexInitializedAsync(ct).ConfigureAwait(false);
        if (!_registry.IsOwnerScopeCurrent(scope, ct)) return PlaylistMembershipState.None;

        var (state, _, _) = GetMembershipStatus(playlistId, targets);

        if (state == PlaylistMembershipState.All)
        {
            await RemoveTracksFromPlaylistAsync(playlistId, targets, scope, ct).ConfigureAwait(false);
            return PlaylistMembershipState.None;
        }
        else
        {
            HashSet<string>? currentIds;
            lock (_indexLock)
            {
                _playlistTrackIndex.TryGetValue(playlistId, out currentIds);
            }

            var toAdd = new List<TrackInfo>(targets.Count);
            for (int i = 0; i < targets.Count; i++)
            {
                if (currentIds == null || !currentIds.Contains(targets[i].Id))
                    toAdd.Add(targets[i]);
            }

            if (toAdd.Count > 0)
            {
                await AddTracksToPlaylistAsync(playlistId, toAdd, scope, ct).ConfigureAwait(false);
            }

            return PlaylistMembershipState.All;
        }
    }

    #endregion

    #region Mutation CRUD API

    /// <summary>
    /// Creates a new local playlist with the current user's permissions and full metadata.
    /// </summary>
    public async Task<Playlist> CreatePlaylistAsync(
        string name,
        string? description = null,
        string? thumbnailUrl = null,
        string? customColor = null,
        string? computedColor = null,
        CancellationToken ct = default) =>
        await CreatePlaylistForOwnerAsync(name, description, thumbnailUrl, customColor, computedColor,
            _registry.CaptureOwnerScope(), ct).ConfigureAwait(false) ?? throw new OperationCanceledException("Playlist owner changed", ct);

    internal async Task<Playlist?> CreatePlaylistForOwnerAsync(string name, string? description, string? thumbnailUrl,
        string? customColor, string? computedColor, TrackRegistry.OwnerScope scope, CancellationToken ct = default)
    {
        if (!_registry.IsOwnerScopeCurrent(scope, ct)) return null;
        var playlist = new Playlist
        {
            Name = name,
            Description = description,
            ThumbnailUrl = thumbnailUrl,
            CustomColor = customColor,
            ComputedColor = computedColor,
            SyncMode = PlaylistSyncMode.LocalOnly,
            Ownership = PlaylistOwnership.Mine,
            OwnerId = scope.OwnerId,
            CreatedAt = DateTime.Now,
            UpdatedAt = DateTime.Now
        };

        await _playlists.UpsertAsync(playlist, ct).ConfigureAwait(false);

        if (!_registry.IsOwnerScopeCurrent(scope, ct)) return null;
        lock (_indexLock)
        {
            if (!_registry.IsOwnerScopeCurrent(scope, ct)) return null;
            _playlistTrackIndex[playlist.Id] = new HashSet<string>(StringComparer.Ordinal);
        }

        if (_registry.IsOwnerScopeCurrent(scope, ct)) OnPlaylistChanged?.Invoke(playlist);
        return playlist;
    }

    public async Task<Playlist> CreateCopyAsync(string sourcePlaylistId, string copyName, string? description,
        string? customColor, string? computedColor, string? thumbnailUrl, CancellationToken ct = default) =>
        await CreateCopyAsync(sourcePlaylistId, copyName, description, customColor, computedColor, thumbnailUrl,
            _registry.CaptureOwnerScope(), ct).ConfigureAwait(false) ?? throw new OperationCanceledException("Playlist owner changed", ct);

    internal async Task<Playlist?> CreateCopyAsync(string sourcePlaylistId, string copyName, string? description,
        string? customColor, string? computedColor, string? thumbnailUrl, TrackRegistry.OwnerScope scope, CancellationToken ct = default)
    {
        if (!_registry.IsOwnerScopeCurrent(scope, ct)) return null;
        var source = await GetPlaylistAsync(sourcePlaylistId, scope, ct).ConfigureAwait(false);
        if (source == null || source.OwnerId != scope.OwnerId) return null;
        var originalTrackIds = await GetPlaylistTrackIdsAsync(sourcePlaylistId, scope, ct).ConfigureAwait(false);
        if (!_registry.IsOwnerScopeCurrent(scope, ct)) return null;

        var copy = new Playlist
        {
            Name = copyName,
            ThumbnailUrl = thumbnailUrl,
            CustomColor = customColor,
            Description = description,
            ComputedColor = computedColor,
            SyncMode = PlaylistSyncMode.LocalOnly,
            YoutubeId = null,
            TrackIds = [.. originalTrackIds],
            OwnerId = scope.OwnerId,
            CreatedAt = DateTime.Now,
            UpdatedAt = DateTime.Now
        };

        if (!await AddOrUpdatePlaylistAsync(copy, scope, ct).ConfigureAwait(false)) return null;
        return _registry.IsOwnerScopeCurrent(scope, ct) ? copy : null;
    }

    /// <summary>
    /// Creates a remote playlist counterpart on YouTube Music and switches it to two-way synchronization mode.
    /// </summary>
    public Task<bool> LinkToCloudAsync(string playlistId, CancellationToken ct = default) =>
        LinkToCloudAsync(playlistId, _registry.CaptureOwnerScope(), ct);

    internal async Task<bool> LinkToCloudAsync(string playlistId, TrackRegistry.OwnerScope scope, CancellationToken ct = default)
    {
        try
        {
            var playlist = await GetPlaylistAsync(playlistId, scope, ct).ConfigureAwait(false);
            if (playlist == null || !_registry.IsOwnerScopeCurrent(scope, ct)) return false;

            bool linked = await _syncService.LinkToCloudAsync(playlist, scope, ct).ConfigureAwait(false);
            if (linked && _registry.IsOwnerScopeCurrent(scope, ct))
                OnPlaylistChanged?.Invoke(playlist);

            return linked;
        }
        catch (Exception ex)
        {
            Log.Error($"[PlaylistService] LinkToCloudAsync failed for '{playlistId}': {ex.Message}");
            return false;
        }
    }

    public Task UnlinkFromCloudAsync(string playlistId, CancellationToken ct = default) =>
        UnlinkFromCloudAsync(playlistId, _registry.CaptureOwnerScope(), ct);

    internal async Task<bool> UnlinkFromCloudAsync(string playlistId, TrackRegistry.OwnerScope scope, CancellationToken ct = default)
    {
        var playlist = await GetPlaylistAsync(playlistId, scope, ct).ConfigureAwait(false);
        if (playlist == null || playlist.OwnerId != scope.OwnerId || !_registry.IsOwnerScopeCurrent(scope, ct)) return false;

        _syncService.DiscardPlaylistOutbox(playlistId, scope.OwnerId);
        playlist.SyncMode = PlaylistSyncMode.LocalOnly;
        playlist.YoutubeId = null;
        playlist.UpdatedAt = DateTime.Now;

        await _playlists.UpsertAsync(playlist, ct).ConfigureAwait(false);
        if (_registry.IsOwnerScopeCurrent(scope, ct)) OnPlaylistChanged?.Invoke(playlist);
        return true;
    }

    /// <summary>Persists an import under its captured owner before publishing it to the current view.</summary>
    internal async Task SaveImportedPlaylistAsync(Playlist playlist, IReadOnlyList<(string TrackId, string SetVideoId)>? entryIds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await _playlists.SaveImportedAsync(playlist, entryIds, ct).ConfigureAwait(false);
        if (!string.Equals(playlist.OwnerId, CurrentOwnerId, StringComparison.Ordinal))
            return;

        lock (_indexLock)
            _playlistTrackIndex[playlist.Id] = new HashSet<string>(playlist.TrackIds, StringComparer.Ordinal);
        OnPlaylistChanged?.Invoke(playlist);
    }

    public Task AddOrUpdatePlaylistAsync(Playlist playlist, CancellationToken ct = default) =>
        AddOrUpdatePlaylistAsync(playlist, _registry.CaptureOwnerScope(), ct);

    internal async Task<bool> AddOrUpdatePlaylistAsync(Playlist playlist, TrackRegistry.OwnerScope scope, CancellationToken ct = default)
    {
        // The entity already belongs to its captured owner. Never assign the current owner to a retained edit.
        if (playlist.OwnerId != scope.OwnerId || !_registry.IsOwnerScopeCurrent(scope, ct)) return false;
        await _playlists.UpsertAsync(playlist, ct).ConfigureAwait(false);

        if (playlist.TrackIds.Count > 0)
        {
            var existingTrackIds = await _playlists.GetTrackIdsAsync(playlist.Id, scope.OwnerId, ct).ConfigureAwait(false);
            var existingSet = new HashSet<string>(existingTrackIds, StringComparer.Ordinal);
            var newTrackIds = new List<string>(playlist.TrackIds.Count);
            for (int i = 0; i < playlist.TrackIds.Count; i++)
            {
                var id = playlist.TrackIds[i];
                if (existingSet.Add(id)) newTrackIds.Add(id);
            }

            if (newTrackIds.Count > 0)
                await _playlists.AddTracksAsync(playlist.Id, newTrackIds, scope.OwnerId, ct).ConfigureAwait(false);

            lock (_indexLock)
            {
                if (!_registry.IsOwnerScopeCurrent(scope, ct)) return true;
                _playlistTrackIndex[playlist.Id] = existingSet;
            }
        }
        else
        {
            lock (_indexLock)
            {
                if (!_registry.IsOwnerScopeCurrent(scope, ct)) return true;
                if (!_playlistTrackIndex.ContainsKey(playlist.Id))
                    _playlistTrackIndex[playlist.Id] = new HashSet<string>(StringComparer.Ordinal);
            }
        }

        if (_registry.IsOwnerScopeCurrent(scope, ct)) OnPlaylistChanged?.Invoke(playlist);
        return true;
    }

    public Task RenamePlaylistAsync(string playlistId, string newName, CancellationToken ct = default) =>
        RenamePlaylistAsync(playlistId, newName, _registry.CaptureOwnerScope(), ct);

    internal async Task RenamePlaylistAsync(string playlistId, string newName, TrackRegistry.OwnerScope scope,
        CancellationToken ct = default)
    {
        if (playlistId == LibraryService.LikedPlaylistId || !_registry.IsOwnerScopeCurrent(scope, ct)) return;
        bool syncToCloud = _auth.IsAuthenticated;
        var existing = await GetPlaylistAsync(playlistId, scope, ct).ConfigureAwait(false);
        if (existing == null || existing.OwnerId != scope.OwnerId || !_registry.IsOwnerScopeCurrent(scope, ct)) return;
        var baselineName = existing.Name;
        await _playlists.RenameAsync(playlistId, newName, ct).ConfigureAwait(false);
        existing.Name = newName;

        if (syncToCloud && existing.IsCloudBound)
            _syncService.EnqueueMetadataUpdateForOwner(scope.OwnerId, existing, newName: newName, baselineName: baselineName);
        if (_registry.IsOwnerScopeCurrent(scope, ct)) OnPlaylistChanged?.Invoke(existing);
    }

    /// <summary>
    /// Persists the computed dominant header color for a playlist without raising <see cref="OnPlaylistChanged"/>.
    /// </summary>
    public Task UpdateComputedColorAsync(string playlistId, string computedColor, CancellationToken ct = default) =>
        UpdateComputedColorAsync(playlistId, computedColor, _registry.CaptureOwnerScope(), ct);

    internal async Task UpdateComputedColorAsync(string playlistId, string computedColor, TrackRegistry.OwnerScope scope,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(playlistId) || playlistId == LibraryService.LikedPlaylistId) return;
        var existing = await GetPlaylistAsync(playlistId, scope, ct).ConfigureAwait(false);
        if (existing == null || existing.OwnerId != scope.OwnerId || !_registry.IsOwnerScopeCurrent(scope, ct) ||
            string.Equals(existing.ComputedColor, computedColor, StringComparison.OrdinalIgnoreCase)) return;

        existing.ComputedColor = computedColor;
        await _playlists.UpsertAsync(existing, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Persists a refreshed playlist cover URL without raising <see cref="OnPlaylistChanged"/>.
    /// </summary>
    public async Task UpdateThumbnailUrlSilentlyAsync(string playlistId, string thumbnailUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(playlistId) || playlistId == LibraryService.LikedPlaylistId)
            return;

        var existing = await GetPlaylistAsync(playlistId, ct).ConfigureAwait(false);
        if (existing == null || string.Equals(existing.ThumbnailUrl, thumbnailUrl, StringComparison.Ordinal))
            return;

        existing.ThumbnailUrl = thumbnailUrl;
        await _playlists.UpsertAsync(existing, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Enqueues cloud playlist metadata updates (name, description, cover) into the background Outbox queue using a Last-Write-Wins strategy.
    /// </summary>
    public void EnqueueCloudMetadataUpdate(
        Playlist playlist,
        string? newName = null,
        string? baselineName = null,
        string? newDescription = null,
        string? baselineDescription = null,
        string? newThumbnailUrl = null,
        bool thumbnailChanged = false)
    {
        var scope = _registry.CaptureOwnerScope();
        if (!_auth.IsAuthenticated || !_registry.IsOwnerScopeCurrent(scope)) return;
        EnqueueCloudMetadataUpdate(playlist, scope, newName, baselineName, newDescription, baselineDescription,
            newThumbnailUrl, thumbnailChanged);
    }

    // Only call after a successful local metadata edit admitted under this scope.
    internal void EnqueueCloudMetadataUpdate(Playlist playlist, TrackRegistry.OwnerScope scope,
        string? newName = null, string? baselineName = null, string? newDescription = null,
        string? baselineDescription = null, string? newThumbnailUrl = null, bool thumbnailChanged = false)
    {
        if (playlist.OwnerId != scope.OwnerId || !playlist.IsCloudBound) return;
        _syncService.EnqueueMetadataUpdateForOwner(scope.OwnerId, playlist, newName, baselineName,
            newDescription, baselineDescription, newThumbnailUrl, thumbnailChanged);
    }

    /// <summary>
    /// Deletes a playlist locally and, optionally, from the YouTube Music cloud account.
    /// </summary>
    /// <param name="playlistId">The identifier of the playlist to delete.</param>
    /// <param name="deleteFromCloud">Flag indicating whether to delete the playlist from YouTube Music cloud.</param>
    /// <param name="ct">Cancellation token to cancel the asynchronous operation.</param>
    /// <returns>A task representing the asynchronous delete operation.</returns>
    public Task DeletePlaylistAsync(string playlistId, bool deleteFromCloud = false, CancellationToken ct = default) =>
        DeletePlaylistAsync(playlistId, deleteFromCloud, _registry.CaptureOwnerScope(), ct);

    internal async Task DeletePlaylistAsync(string playlistId, bool deleteFromCloud,
        TrackRegistry.OwnerScope scope, CancellationToken ct = default)
    {
        if (playlistId == LibraryService.LikedPlaylistId || !_registry.IsOwnerScopeCurrent(scope, ct)) return;
        bool syncToCloud = _auth.IsAuthenticated;
        var playlist = await GetPlaylistAsync(playlistId, scope, ct).ConfigureAwait(false);
        if (playlist == null || playlist.OwnerId != scope.OwnerId || !_registry.IsOwnerScopeCurrent(scope, ct)) return;

        await _playlists.DeleteAsync(playlistId, ct).ConfigureAwait(false);

        // A committed deletion belongs to the owner that admitted it, even after an account switch.
        if (deleteFromCloud && syncToCloud && playlist.SyncMode == PlaylistSyncMode.TwoWaySync)
            _syncService.EnqueueDeletePlaylistForOwner(scope.OwnerId, playlist);
        else
            _syncService.DiscardPlaylistOutbox(playlistId, scope.OwnerId);

        if (!_registry.IsOwnerScopeCurrent(scope, ct)) return;
        // Concurrent dictionary enumeration is safe; each mutation independently validates the exact owner
        // and recomputes pin status under the registry gate, so no B track is changed if A is revoked.
        foreach (var track in _registry.GetPinnedTracks())
        {
            if (!_registry.IsOwnerScopeCurrent(scope, ct)) return;
            if (track.InPlaylists.Contains(playlistId))
                _registry.TrySetPlaylistMembership(track.Id, playlistId, false, scope, ct);
        }

        lock (_indexLock)
        {
            if (!_registry.IsOwnerScopeCurrent(scope, ct)) return;
            _playlistTrackIndex.Remove(playlistId);
        }

        if (_registry.IsOwnerScopeCurrent(scope, ct)) OnPlaylistRemoved?.Invoke(playlistId);
    }

    /// <summary>
    /// Adds a track to the local playlist with immediate mutation synchronization to the cloud.
    /// </summary>
    public Task AddTrackToPlaylistAsync(string playlistId, TrackInfo track, CancellationToken ct = default) =>
        AddTracksToPlaylistAsync(playlistId, [track], ct);

    /// <summary>
    /// Batch-adds a set of tracks to the local playlist followed by cloud mutation synchronization.
    /// </summary>
    public Task AddTracksToPlaylistAsync(string playlistId, IReadOnlyList<TrackInfo> tracks, CancellationToken ct = default) =>
        AddTracksToPlaylistAsync(playlistId, tracks, _registry.CaptureOwnerScope(), ct);

    internal async Task AddTracksToPlaylistAsync(string playlistId, IReadOnlyList<TrackInfo> tracks,
        TrackRegistry.OwnerScope scope, CancellationToken ct)
    {
        if (tracks.Count == 0 || !_registry.IsOwnerScopeCurrent(scope, ct)) return;
        if (playlistId == LibraryService.LikedPlaylistId)
        {
            await SetLikedPlaylistTracksAsync(tracks, true, scope, ct).ConfigureAwait(false);
            return;
        }

        bool syncToCloud = _auth.IsAuthenticated;
        var playlist = await GetPlaylistAsync(playlistId, scope, ct).ConfigureAwait(false);
        if (playlist == null || !playlist.CanEditTracks) return;

        var trackIds = new List<string>(tracks.Count);
        var canonicalTracks = new List<TrackInfo>(tracks.Count);
        for (int i = 0; i < tracks.Count; i++)
        {
            var canonical = _registry.TryPublish(tracks[i], scope, ct, hasUserContext: false);
            if (canonical == null) return;
            await _tracks.UpsertAsync(canonical, ct).ConfigureAwait(false);
            if (!_registry.IsOwnerScopeCurrent(scope, ct)) return;
            trackIds.Add(canonical.Id);
            canonicalTracks.Add(canonical);
        }

        await _playlists.AddTracksAsync(playlistId, trackIds, scope.OwnerId, ct).ConfigureAwait(false);

        // A committed local edit retains its original outbox owner.
        if (syncToCloud && playlist.IsCloudBound)
            _syncService.EnqueueAddTracksForOwner(scope.OwnerId, playlist, trackIds);

        if (!_registry.IsOwnerScopeCurrent(scope, ct)) return;
        for (int i = 0; i < canonicalTracks.Count; i++)
            _registry.TrySetPlaylistMembership(canonicalTracks[i].Id, playlistId, true, scope, ct);

        lock (_indexLock)
        {
            if (!_registry.IsOwnerScopeCurrent(scope, ct)) return;
            if (!_playlistTrackIndex.TryGetValue(playlistId, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                _playlistTrackIndex[playlistId] = set;
            }
            for (int i = 0; i < trackIds.Count; i++)
                set.Add(trackIds[i]);
        }

        if (!_registry.IsOwnerScopeCurrent(scope, ct)) return;
        OnTracksAddedToPlaylist?.Invoke(playlistId, trackIds);
        if (_registry.IsOwnerScopeCurrent(scope, ct)) OnPlaylistChanged?.Invoke(playlist);
    }

    private async Task SetLikedPlaylistTracksAsync(IReadOnlyList<TrackInfo> tracks, bool liked,
        TrackRegistry.OwnerScope scope, CancellationToken ct)
    {
        bool syncToCloud = _auth.IsAuthenticated && _library?.Settings.LikeSyncMode != LikeSyncMode.LocalOnly;
        var affected = new List<string>(tracks.Count);
        for (int i = 0; i < tracks.Count; i++)
        {
            var canonical = await _registry.ResolveLikeStateAsync(tracks[i], scope, ct).ConfigureAwait(false);
            if (canonical == null) return;
            bool baseline = canonical.IsLiked;
            if (baseline == liked) continue;

            Func<TrackInfo, bool, Action?>? admit = syncToCloud
                ? (actual, previous) => _syncService.AdmitLikeMutationForOwner(scope.OwnerId, actual.Id, liked, previous)
                : null;
            if (_library != null)
            {
                if (!await _library.SetLikeStateAsync(canonical, liked, scope, ct, admit).ConfigureAwait(false)) return;
            }
            else
            {
                // The standalone path uses the same admission and durable-write gate as the library.
                await _registry.LikeWriteGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (_registry.TrySetLikeState(canonical, scope, liked, ct, admit,
                        out var afterAdmission, out bool writeRequired) == null) return;
                    afterAdmission?.Invoke();
                    if (writeRequired)
                        await LibraryService.PersistAcceptedLikeAsync(_tracks, canonical, scope, liked).ConfigureAwait(false);
                }
                finally
                {
                    _registry.LikeWriteGate.Release();
                }
            }

            affected.Add(canonical.Id);
            if (!_registry.IsOwnerScopeCurrent(scope, ct)) return;
        }

        if (affected.Count == 0 || !_registry.IsOwnerScopeCurrent(scope, ct)) return;
        if (liked) OnTracksAddedToPlaylist?.Invoke(LibraryService.LikedPlaylistId, affected);
        var playlist = await GetPlaylistAsync(LibraryService.LikedPlaylistId, scope, ct).ConfigureAwait(false);
        if (playlist != null && _registry.IsOwnerScopeCurrent(scope, ct)) OnPlaylistChanged?.Invoke(playlist);
    }

    /// <summary>
    /// Removes a track from the local playlist and enqueues the removal (with preserved SetVideoId) into the background Outbox queue.
    /// </summary>
    /// <param name="playlistId">The playlist identifier.</param>
    /// <param name="trackId">The identifier of the track to remove.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    /// <returns>A task representing the asynchronous delete operation.</returns>
    public Task RemoveTrackFromPlaylistAsync(string playlistId, string trackId, CancellationToken ct = default)
    {
        var track = _registry.TryGet(trackId) ?? new TrackInfo { Id = trackId };
        return RemoveTracksFromPlaylistAsync(playlistId, [track], ct);
    }

    /// <summary>
    /// Batch-removes a collection of tracks from the local playlist and non-blockingly enqueues the removal into the cloud Outbox queue.
    /// Extracts preserved <c>SetVideoId</c> values before deleting entries from the <c>PlaylistTracks</c> table.
    /// </summary>
    public Task RemoveTracksFromPlaylistAsync(string playlistId, IReadOnlyList<TrackInfo> tracks, CancellationToken ct = default) =>
        RemoveTracksFromPlaylistAsync(playlistId, tracks, _registry.CaptureOwnerScope(), ct);

    internal async Task RemoveTracksFromPlaylistAsync(string playlistId, IReadOnlyList<TrackInfo> tracks,
        TrackRegistry.OwnerScope scope, CancellationToken ct)
    {
        if (tracks.Count == 0 || !_registry.IsOwnerScopeCurrent(scope, ct)) return;
        if (playlistId == LibraryService.LikedPlaylistId)
        {
            await SetLikedPlaylistTracksAsync(tracks, false, scope, ct).ConfigureAwait(false);
            return;
        }

        bool syncToCloud = _auth.IsAuthenticated;
        var playlist = await GetPlaylistAsync(playlistId, scope, ct).ConfigureAwait(false);
        if (playlist == null || !playlist.CanEditTracks) return;

        var trackIds = new List<string>(tracks.Count);
        for (int i = 0; i < tracks.Count; i++) trackIds.Add(tracks[i].Id);

        // Extract SetVideoId before deleting rows, for the captured owner only.
        bool isCloudBound = syncToCloud && playlist.IsCloudBound;
        Dictionary<string, string?>? existingSetVideoIds = null;
        if (isCloudBound)
            existingSetVideoIds = await _playlists.GetSetVideoIdsAsync(playlistId, trackIds, ct).ConfigureAwait(false);
        if (!_registry.IsOwnerScopeCurrent(scope, ct)) return;

        await _playlists.RemoveTracksAsync(playlistId, trackIds, scope.OwnerId, ct).ConfigureAwait(false);

        if (isCloudBound)
        {
            var removedEntries = new List<(string TrackId, string? SetVideoId)>(trackIds.Count);
            for (int i = 0; i < trackIds.Count; i++)
            {
                var tId = trackIds[i];
                string? svId = null;
                existingSetVideoIds?.TryGetValue(tId, out svId);
                removedEntries.Add((tId, svId));
            }
            _syncService.EnqueueRemoveTracksForOwner(scope.OwnerId, playlist, removedEntries);
        }

        if (!_registry.IsOwnerScopeCurrent(scope, ct)) return;
        for (int i = 0; i < trackIds.Count; i++)
            _registry.TrySetPlaylistMembership(trackIds[i], playlistId, false, scope, ct);
        lock (_indexLock)
        {
            if (!_registry.IsOwnerScopeCurrent(scope, ct)) return;
            if (_playlistTrackIndex.TryGetValue(playlistId, out var set))
            {
                for (int i = 0; i < trackIds.Count; i++) set.Remove(trackIds[i]);
            }
        }

        if (_registry.IsOwnerScopeCurrent(scope, ct)) OnPlaylistChanged?.Invoke(playlist);
    }

    /// <summary>
    /// Changes a track index in the local playlist and enqueues the compacted reorder mutation into the cloud Outbox queue.
    /// </summary>
    public Task MovePlaylistTrackAsync(string playlistId, int oldIndex, int newIndex, CancellationToken ct = default) =>
        MovePlaylistTrackAsync(playlistId, oldIndex, newIndex, _registry.CaptureOwnerScope(), ct);

    internal async Task MovePlaylistTrackAsync(string playlistId, int oldIndex, int newIndex,
        TrackRegistry.OwnerScope scope, CancellationToken ct = default)
    {
        if (playlistId == LibraryService.LikedPlaylistId || oldIndex == newIndex ||
            !_registry.IsOwnerScopeCurrent(scope, ct)) return;
        bool syncToCloud = _auth.IsAuthenticated;
        var playlist = await GetPlaylistAsync(playlistId, scope, ct).ConfigureAwait(false);
        if (playlist == null || playlist.OwnerId != scope.OwnerId || !playlist.CanEditTracks) return;

        var trackIds = await _playlists.GetTrackIdsAsync(playlistId, scope.OwnerId, ct).ConfigureAwait(false);
        if (!_registry.IsOwnerScopeCurrent(scope, ct) ||
            oldIndex < 0 || oldIndex >= trackIds.Count || newIndex < 0 || newIndex >= trackIds.Count) return;

        var baselineOrder = new List<string>(trackIds);
        var movingTrackId = trackIds[oldIndex];
        await _playlists.MoveTrackAsync(playlistId, oldIndex, newIndex, ct).ConfigureAwait(false);

        trackIds.RemoveAt(oldIndex);
        trackIds.Insert(newIndex, movingTrackId);

        if (syncToCloud && playlist.IsCloudBound)
            _syncService.EnqueueReorderTracksForOwner(scope.OwnerId, playlist, baselineOrder, trackIds);

        if (_registry.IsOwnerScopeCurrent(scope, ct)) OnPlaylistChanged?.Invoke(playlist);
    }

    #endregion

    #region Delegated Cloud Operations

    /// <summary>
    /// Forwards the diff snapshot generation request to the synchronization service.
    /// </summary>
    public Task<PlaylistSyncPreview?> BuildPreviewAsync(string playlistId, CancellationToken ct = default) =>
        BuildPreviewAsync(playlistId, _registry.CaptureOwnerScope(), ct);

    internal async Task<PlaylistSyncPreview?> BuildPreviewAsync(string playlistId, TrackRegistry.OwnerScope scope,
        CancellationToken ct = default)
    {
        var playlist = await GetPlaylistAsync(playlistId, scope, ct).ConfigureAwait(false);
        if (playlist == null || playlist.OwnerId != scope.OwnerId || !_registry.IsOwnerScopeCurrent(scope, ct)) return null;
        var preview = await _syncService.BuildPreviewAsync(playlist, scope, ct).ConfigureAwait(false);
        return _registry.IsOwnerScopeCurrent(scope, ct) ? preview : null;
    }

    /// <summary>
    /// Forwards the sync settings application request to the synchronization service.
    /// </summary>
    public Task<PlaylistSyncResult> ApplySyncAsync(string playlistId, PlaylistSyncPreview preview,
        PlaylistSyncOptions options, CancellationToken ct = default) =>
        ApplySyncAsync(playlistId, preview, options, _registry.CaptureOwnerScope(), ct);

    internal async Task<PlaylistSyncResult> ApplySyncAsync(string playlistId, PlaylistSyncPreview preview,
        PlaylistSyncOptions options, TrackRegistry.OwnerScope scope, CancellationToken ct = default)
    {
        var playlist = await GetPlaylistAsync(playlistId, scope, ct).ConfigureAwait(false);
        if (playlist == null || playlist.OwnerId != scope.OwnerId || !_registry.IsOwnerScopeCurrent(scope, ct))
            return PlaylistSyncResult.Fail("Playlist not found");

        var result = await _syncService.ApplySyncAsync(playlist, preview, options, scope, ct).ConfigureAwait(false);
        if (result.Success && _registry.IsOwnerScopeCurrent(scope, ct))
        {
            InvalidateIndex();
            var updated = await GetPlaylistAsync(playlistId, scope, ct).ConfigureAwait(false) ?? playlist;
            if (_registry.IsOwnerScopeCurrent(scope, ct)) OnPlaylistChanged?.Invoke(updated);
        }
        return result;
    }

    /// <summary>
    /// Delegates direct playlist synchronization to the synchronization service.
    /// </summary>
    public Task<PlaylistSyncResult> SyncDirectAsync(string playlistId, PlaylistSyncOptions options,
        CancellationToken ct = default) =>
        SyncDirectAsync(playlistId, options, _registry.CaptureOwnerScope(), ct);

    internal async Task<PlaylistSyncResult> SyncDirectAsync(string playlistId, PlaylistSyncOptions options,
        TrackRegistry.OwnerScope scope, CancellationToken ct = default)
    {
        var playlist = await GetPlaylistAsync(playlistId, scope, ct).ConfigureAwait(false);
        if (playlist == null || playlist.OwnerId != scope.OwnerId || !_registry.IsOwnerScopeCurrent(scope, ct))
            return PlaylistSyncResult.Fail("Playlist not found");

        var result = await _syncService.SyncDirectAsync(playlist, options, scope, ct).ConfigureAwait(false);
        if (result.Success && _registry.IsOwnerScopeCurrent(scope, ct))
        {
            InvalidateIndex();
            if (_registry.IsOwnerScopeCurrent(scope, ct)) OnPlaylistChanged?.Invoke(playlist);
        }
        return result;
    }

    /// <summary>
    /// Delegates liked tracks synchronization to the synchronization service.
    /// </summary>
    public Task SyncLikedTracksAsync(CancellationToken ct = default) =>
        SyncLikedTracksAsync(_registry.CaptureOwnerScope(), ct);

    internal async Task SyncLikedTracksAsync(TrackRegistry.OwnerScope scope, CancellationToken ct = default)
    {
        if (!_registry.IsOwnerScopeCurrent(scope, ct)) return;
        await _syncService.SyncLikedTracksAsync(scope, ct).ConfigureAwait(false);
        var liked = await GetPlaylistAsync(LibraryService.LikedPlaylistId, scope, ct).ConfigureAwait(false);
        if (liked != null && _registry.IsOwnerScopeCurrent(scope, ct)) OnPlaylistChanged?.Invoke(liked);
    }

    #endregion
}