using Avalonia.Threading;

namespace LMP.Core.Playback;

/// <summary>
/// Unified playback management coordinator for transport commands, volume, track likes,
/// and live synchronization between the active playlist and the playback queue.
/// </summary>
public sealed partial class PlaybackController : IDisposable
{
    private const int LiveSyncDebounceMs = 75;
    private const double LowBufferYieldThresholdPercent = 15.0;

    internal static bool ShouldYieldToAudioBuffering(
        bool isLoading,
        bool isPlaying,
        bool isFullyBuffered,
        double bufferProgressPercent) =>
        isLoading || (isPlaying && !isFullyBuffered && bufferProgressPercent < LowBufferYieldThresholdPercent);

    private readonly PlaybackEngine _audio;
    private readonly LibraryService _library;
    private readonly YoutubeProvider? _youtube;
    private readonly CookieAuthService? _auth;
    private readonly TrackRegistry? _trackRegistry;
    private readonly PlaylistSyncService? _playlistSync;
    private readonly PlaylistService? _playlistService;

    private readonly Lock _liveSyncLock = new();
    private readonly SemaphoreSlim _likeGestureGate = new(1, 1);
    private TrackRegistry.OwnerScope? _lastOwnerProjection;
    private CancellationTokenSource? _liveSyncCts;
    private TrackRegistry.OwnerScope? _liveSyncOwner;
    private readonly Action<RepeatMode, bool> _playbackModesChangedHandler;

    private string? _lastTrackId;
    private int _lastNotifiedRepeatMode;
    private volatile bool _lastNotifiedShuffleEnabled;
    private volatile bool _lastCanGoNext;
    private volatile bool _lastCanGoPrevious;
    private int _currentVolume;
    private double _volumeOverdriveFactor = 1.0;
    private string? _activePlaylistId;
    private string? _activePlaylistName;
    private volatile bool _isQueuePure;
    private volatile bool _isPlayingPure;

    public event Action? OwnerProjectionChanged;

    internal TrackRegistry.OwnerScope? CaptureOwnerProjection() => _trackRegistry?.CaptureOwnerScope();

    internal bool IsOwnerProjectionCurrent(TrackRegistry.OwnerScope? scope) =>
        !_disposed && scope != null && _trackRegistry?.IsOwnerScopeCurrent(scope) == true;

    internal TrackInfo? GetOwnerProjection(TrackInfo track, TrackRegistry.OwnerScope scope) =>
        _trackRegistry?.TryPublish(track, scope, CancellationToken.None, hasUserContext: false);

    internal ValueTask<TrackInfo?> ResolveOwnerLikeProjectionAsync(TrackInfo track, TrackRegistry.OwnerScope scope,
        CancellationToken ct = default) =>
        _trackRegistry?.ResolveLikeStateAsync(track, scope, ct) ?? ValueTask.FromResult<TrackInfo?>(null);

    private void HandleOwnerProjectionChanged()
    {
        var scope = _trackRegistry?.CaptureOwnerScope();
        EndRadio();
        if (ReferenceEquals(Interlocked.Exchange(ref _lastOwnerProjection, scope), scope)) return;
        CancelPendingLiveSync(revokedOnly: true);
        DetachRevokedPlaylistSource();
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && IsOwnerProjectionCurrent(scope)) OwnerProjectionChanged?.Invoke();
        });
    }
    public bool IsPlaying => _audio.IsPlaying;

    public bool IsPaused => _audio.IsPaused;

    public bool IsLoading => _audio.IsLoading;

    public PlaybackState PlaybackState => _audio.EffectivePlaybackState;

    public bool CanGoNext => _audio.CanGoNext;

    public bool CanGoPrevious => _audio.CanGoPrevious;

    public TimeSpan CurrentPosition => _audio.CurrentPosition;

    public bool HasSeekableDuration => _audio.TotalDuration > TimeSpan.Zero;

    public TimeSpan TotalDuration
    {
        get
        {
            var audioDuration = _audio.TotalDuration;
            return audioDuration > TimeSpan.Zero
                ? audioDuration
                : (CurrentTrack?.Duration ?? TimeSpan.Zero);
        }
    }

    public TrackInfo? CurrentTrack => _audio.CurrentTrack;

    public RepeatMode RepeatMode => _audio.RepeatMode;

    public bool ShuffleEnabled => _audio.ShuffleEnabled;

    public int QueueCount => _audio.Queue.Count;

    /// <summary>
    /// Zero-based index of the currently active track inside <see cref="Queue"/>, or -1 if none.
    /// </summary>
    public int CurrentQueueIndex => _audio.CurrentQueueIndex;

    /// <summary>
    /// Snapshot of the current playback queue from <see cref="PlaybackEngine"/>.
    /// </summary>
    public IReadOnlyList<TrackInfo> Queue => _audio.Queue;

    public int CurrentVolume
    {
        get => Volatile.Read(ref _currentVolume);
        private set => Volatile.Write(ref _currentVolume, value);
    }

    /// <summary>
    /// Normalized animation intensity multiplier derived from current volume and audio boost settings.
    /// </summary>
    public double VolumeOverdriveFactor
    {
        get => Volatile.Read(ref _volumeOverdriveFactor);
        private set => Volatile.Write(ref _volumeOverdriveFactor, value);
    }

    /// <summary>
    /// ID of the playlist from which the current queue was launched.
    /// Null = source is not a playlist (Home, Search, single track, or cleared queue).
    /// </summary>
    public string? ActivePlaylistId
    {
        get => Volatile.Read(ref _activePlaylistId);
        private set => Volatile.Write(ref _activePlaylistId, value);
    }

    /// <summary>
    /// Display name of the active source playlist, or <see langword="null"/> if the source is manual.
    /// Dynamically reflects localization changes for system playlists.
    /// </summary>
    public string? ActivePlaylistName
    {
        get => Volatile.Read(ref _activePlaylistName);
        private set => Volatile.Write(ref _activePlaylistName, value);
    }

    /// <summary>
    /// Indicates whether the active playback queue matches the composition of the launched playlist.
    /// </summary>
    public bool IsQueuePure { get => _isQueuePure; private set => _isQueuePure = value; }

    /// <summary>
    /// Indicates whether the pristine queue of the launched playlist is currently playing.
    /// </summary>
    public bool IsPlayingPure { get => _isPlayingPure; private set => _isPlayingPure = value; }

    public bool HasTrack => CurrentTrack != null;

    #region Events

    public event Action? ForceSyncTriggered;
    public event Action? ResumeRequested;

    public event Action<bool>? IsPlayingChanged;
    public event Action<bool>? IsPausedChanged;
    public event Action<bool>? IsLoadingChanged;
    public event Action<PlaybackState>? PlaybackStateChanged;
    public event Action? CanNavigateChanged;
    public event Action<TimeSpan>? SeekCompleted;
    public event Action<TimeSpan>? PositionChanged;
    public event Action<TrackInfo?>? CurrentTrackChanged;
    public event Action<RepeatMode>? RepeatModeChanged;
    public event Action<bool>? ShuffleEnabledChanged;
    public event Action? QueueChanged;
    public event Action? QueueShuffled;
    public event Action<int>? QueueCountChanged;
    public event Action<int>? VolumeChanged;
    public event Action<double>? VolumeOverdriveChanged;

    /// <summary>
    /// Event raised when the active playlist source or queue purity changes.
    /// Arguments: ActivePlaylistId, IsQueuePure, IsPlayingPure.
    /// </summary>
    public event Action<string?, bool, bool>? PlaybackPurityChanged;

    #endregion

    private bool _disposed;

    #region Constructors

    public PlaybackController(
        PlaybackEngine audio,
        LibraryService library,
        YoutubeProvider? youtube = null,
        CookieAuthService? auth = null,
        TrackRegistry? trackRegistry = null,
        PlaylistSyncService? playlistSync = null,
        PlaylistService? playlistService = null)
    {
        _audio = audio;
        _library = library;
        _youtube = youtube;
        _auth = auth;
        _trackRegistry = trackRegistry;
        _lastOwnerProjection = _trackRegistry?.CaptureOwnerScope();
        _auth?.OnAuthStateChanged += HandleOwnerProjectionChanged;
        _playlistSync = playlistSync;
        _playlistService = playlistService;

        _playlistSync?.IsAudioBufferingCheck = () => ShouldYieldToAudioBuffering(
            _audio.IsLoading,
            _audio.IsPlaying,
            _audio.IsFullyBuffered,
            _audio.BufferProgress);

        _lastTrackId = _audio.CurrentTrack?.Id;
        _lastCanGoNext = _audio.CanGoNext;
        _lastCanGoPrevious = _audio.CanGoPrevious;
        Volatile.Write(ref _lastNotifiedRepeatMode, (int)_audio.RepeatMode);
        _lastNotifiedShuffleEnabled = _audio.ShuffleEnabled;
        CurrentVolume = (int)Math.Round(_audio.GetVolume());
        RefreshVolumeOverdrive(raiseEvent: false);
        SyncSourceAndPurityFromEngine(raiseEvent: false);

        _audio.OnPlaybackStateChanged += HandlePlaybackStateChanged;
        _audio.OnDetailedPlaybackStateChanged += HandleDetailedPlaybackStateChanged;
        _playbackModesChangedHandler = (_, _) => HandlePlaybackModesChanged();
        _audio.OnPlaybackModesChanged += _playbackModesChangedHandler;
        _audio.OnSeekCompleted += HandleSeekCompleted;
        _audio.OnPositionChanged += HandlePositionChanged;
        _audio.OnTrackChanged += HandleTrackChanged;
        _audio.OnTrackPlaybackStarted += HandleTrackPlaybackStarted;
        _audio.OnQueueChanged += HandleQueueChanged;
        _audio.OnQueueShuffled += HandleQueueShuffled;
        _audio.OnQueueSourceChanged += HandleQueueSourceChanged;
        _audio.OnLoadingStateChanged += HandleLoadingStateChanged;
        _audio.OnMaxVolumeChanged += HandleMaxVolumeChanged;
        _audio.OnAudioSettingsChanged += HandleAudioSettingsChanged;
        LocalizationService.Instance.LanguageChanged += HandleLanguageChanged;

        if (_playlistService != null)
        {
            _playlistService.OnPlaylistChanged += HandlePlaylistChanged;
            _playlistService.OnPlaylistRemoved += HandlePlaylistRemoved;
        }

        _library.OnTrackUpdated += HandleTrackUpdated;

        if (!_library.IsInitialized)
        {
            _library.OnInitialized += HandleLibraryInitialized;
        }

        Log.Debug("[PlayerControl] Service initialized");
    }

    private void HandleLibraryInitialized()
    {
        RefreshVolumeOverdrive(raiseEvent: true);
        ForceSync();
    }

    #endregion

    #region Commands

    public async Task PlayAsync()
    {
        try
        {
            await _audio.PlayAsync();
        }
        catch (Exception ex)
        {
            Log.Error($"[PlayerControl] Play error: {ex.Message}");
        }
    }

    public async Task PauseAsync()
    {
        try
        {
            await _audio.PauseAsync();
        }
        catch (Exception ex)
        {
            Log.Error($"[PlayerControl] Pause error: {ex.Message}");
        }
    }

    public async Task PlayPauseAsync()
    {
        try
        {
            await _audio.TogglePlaybackStateAsync();
        }
        catch (Exception ex)
        {
            Log.Error($"[PlayerControl] PlayPause error: {ex.Message}");
        }
    }

    public void StopPlaybackKeepTrack()
    {
        try
        {
            CancelRadioRequestAndReset(preserveFeedbackDebt: false);
            _audio.StopPlaybackKeepTrack();
        }
        catch (Exception ex)
        {
            Log.Error($"[PlayerControl] Stop error: {ex.Message}");
        }
    }

    public async Task SeekAsync(TimeSpan position)
    {
        try
        {
            var duration = _audio.TotalDuration;
            if (duration <= TimeSpan.Zero)
                return;

            var clamped = position < TimeSpan.Zero
                ? TimeSpan.Zero
                : position > duration ? duration : position;

            await _audio.SeekAsync(clamped).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error($"[PlayerControl] Seek error: {ex.Message}");
        }
    }

    public Task SeekRelativeAsync(TimeSpan delta)
    {
        return SeekAsync(_audio.CurrentPosition + delta);
    }

    public async Task NextAsync()
    {
        try
        {
            await _audio.PlayNextAsync();
        }
        catch (Exception ex)
        {
            Log.Error($"[PlayerControl] Next error: {ex.Message}");
        }
    }

    public async Task PreviousAsync()
    {
        try
        {
            await _audio.PlayPreviousAsync();
        }
        catch (Exception ex)
        {
            Log.Error($"[PlayerControl] Previous error: {ex.Message}");
        }
    }

    public void ToggleRepeat()
    {
        RepeatMode newMode;
        lock (_radioGate)
        {
            var previousMode = _audio.RepeatMode;
            var (station, track) = _audio.CaptureRadioMemoryContext();
            var owner = RadioOwner;
            newMode = previousMode switch
            {
                RepeatMode.None => RepeatMode.All,
                RepeatMode.All => RepeatMode.One,
                _ => RepeatMode.None
            };

            _audio.RepeatMode = newMode;
            var (committed, current) = _audio.CaptureRadioMemoryContext();
            if (newMode == RepeatMode.One && station != null && track != null && owner == RadioOwner &&
                station.StationId == committed?.StationId && track.Id == current?.Id &&
                !_audio.IsRadioExcluded(station.StationId, owner, track.Id) &&
                _radioMemory.RecordRepeat(station, owner, track))
                PublishRadio();
        }
        _library.UpdateSettings(s => s.RepeatMode = newMode);
        RefreshNavigationCapabilities();
        NotifyRepeatModeIfChanged(newMode);

        Log.Debug($"[PlayerControl] RepeatMode changed to {newMode}");
    }

    /// <summary>
    /// Validates, registers, and adds a range of unique tracks to the playback queue.
    /// </summary>
    public int EnqueueRangeUnique(IEnumerable<TrackInfo> tracks)
    {
        if (_disposed || tracks is null) return 0;

        IReadOnlyList<TrackInfo> materialized = tracks as IReadOnlyList<TrackInfo> ?? [.. tracks];
        if (materialized.Count == 0) return 0;

        if (_trackRegistry != null)
        {
            for (int i = 0; i < materialized.Count; i++)
            {
                var track = materialized[i];
                if (track != null)
                    _trackRegistry.RegisterOrUpdate(track);
            }
        }

        return _audio.EnqueueRangeUnique(materialized);
    }

    /// <summary>
    /// Safely removes a track from the playback queue.
    /// </summary>
    public void RemoveFromQueue(TrackInfo track)
    {
        if (_disposed || track is null) return;
        MaintainRadioAfterQueueEdit(_audio.TryRemoveFromQueue(track));
    }

    private void MaintainRadioAfterQueueEdit(bool changed)
    {
        if (!changed) return;
        lock (_radioGate)
        {
            var owner = RadioOwner;
            var (station, current) = _audio.CaptureRadioMemoryContext();
            if (_disposed || station == null || station.Owner != owner || current == null ||
                !ShouldMaintainRadioAfterQueueEdit(changed, IsPlaying, IsPaused, QueueCount, CurrentQueueIndex)) return;
            // Removal and reordering are not taste signals. Maintain the short tail for this
            // actual user edit, including while paused, not for notifications from our own refill.
            ScheduleFeedbackRefillLocked(station, owner, PlaybackEngine.RadioPageSize);
        }
    }

    /// <summary>
    /// Atomically removes a batch of tracks from the playback queue in a single engine operation.
    /// </summary>
    public int RemoveRangeFromQueue(IReadOnlyList<TrackInfo> tracks)
    {
        if (_disposed || tracks is null || tracks.Count == 0) return 0;
        int removed = _audio.RemoveRangeFromQueue(tracks);
        MaintainRadioAfterQueueEdit(removed > 0);
        return removed;
    }

    /// <summary>
    /// Coordinates single-track playback: cancels pending playlist live-sync, registers the track,
    /// records playback history, and starts playback with an error boundary.
    /// </summary>
    public async Task PlayTrackAsync(TrackInfo track, PlaySource source = PlaySource.Unknown)
    {
        if (_disposed || track is null) return;

        if (PlaybackEngine.FindTrackIndexById(_audio.Queue, track.Id) < 0)
        {
            if (source != PlaySource.Radio) CancelRadioRequestAndReset(preserveFeedbackDebt: false);
            CancelPendingLiveSync();
        }

        var canonical = _trackRegistry?.RegisterOrUpdate(track) ?? track;

        try
        {
            await _audio.PlayTrackAsync(canonical, source).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error($"[PlayerControl] PlayTrack error for '{canonical.Id}': {ex.Message}");
        }
    }

    /// <summary>
    /// Cancels active playlist synchronization and clears the playback queue.
    /// </summary>
    public void ClearQueue()
    {
        if (_disposed) return;

        CancelPendingLiveSync();
        CancelRadioRequestAndReset(preserveFeedbackDebt: false);
        _audio.ClearQueue();
        Log.Debug("[PlayerControl] Queue cleared");
    }

    /// <summary>
    /// Moves a track within the playback queue after validating indices.
    /// </summary>
    public void MoveQueueItem(int from, int to)
    {
        if (_disposed || from == to || from < 0 || to < 0) return;
        MaintainRadioAfterQueueEdit(_audio.MoveQueueItem(from, to));
    }

    public void ShuffleQueue()
    {
        if (_disposed) return;
        _audio.ShuffleQueue();
        Log.Debug("[PlayerControl] Queue shuffled");
    }

    /// <summary>
    /// Toggles auto-shuffle.
    /// Synchronizes PlaybackEngine, persists to settings, and updates state.
    /// </summary>
    public void ToggleAutoShuffle()
    {
        if (_disposed) return;

        bool newState = !_audio.ShuffleEnabled;
        _audio.ShuffleEnabled = newState;

        if (newState)
            _audio.ShuffleQueue();

        _library.UpdateSettings(s => s.ShuffleEnabled = newState);
        NotifyShuffleEnabledIfChanged(newState);

        Log.Debug($"[PlayerControl] AutoShuffle changed to {newState}");
    }

    internal static TrackInfo SelectPlaylistStart(IReadOnlyList<TrackInfo> tracks, TrackInfo? explicitStart, bool shuffle, Random random) =>
        explicitStart ?? tracks[shuffle ? random.Next(tracks.Count) : 0];

    /// <summary>
    /// Directly sets the auto-shuffle state.
    /// </summary>
    /// <param name="enabled">New auto-shuffle state.</param>
    private void SetShuffleEnabled(bool enabled)
    {
        if (_audio.ShuffleEnabled == enabled)
            return;

        _audio.ShuffleEnabled = enabled;
        _library.UpdateSettings(s => s.ShuffleEnabled = enabled);
        NotifyShuffleEnabledIfChanged(enabled);

        Log.Debug($"[PlayerControl] ShuffleEnabled set to {enabled}");
    }

    /// <summary>
    /// Starts playlist or multi-track playback while registering its <see cref="QueueSource"/> atomically inside <see cref="PlaybackEngine"/>.
    /// Guarantees the presence of the start track in the playback queue and records history.
    /// </summary>
    /// <param name="playlistId">Playlist ID (or empty string for an ad-hoc track list).</param>
    /// <param name="tracks">Full ordered list of playlist tracks.</param>
    /// <param name="startTrack">Track to start playback from (defaults to the first track).</param>
    /// <param name="enableShuffle">Whether to enable shuffle mode.</param>
    /// <param name="playlistName">Optional playlist display name for the queue source header.</param>
    /// <param name="preservePrefixCount">Optional leading track count whose order is preserved even when shuffle is enabled.</param>
    public async Task PlayPlaylistAsync(
        string playlistId,
        IReadOnlyList<TrackInfo> tracks,
        TrackInfo? startTrack = null,
        bool? enableShuffle = null,
        string? playlistName = null,
        int preservePrefixCount = 0,
        PlaySource source = PlaySource.Unknown)
    {
        if (_disposed || (tracks.Count == 0 && startTrack == null)) return;

        var playlistOwner = string.IsNullOrWhiteSpace(playlistId) ? null : CaptureOwnerProjection();

        if (source != PlaySource.Radio) CancelRadioRequestAndReset(preserveFeedbackDebt: false);
        CancelPendingLiveSync();

        if (enableShuffle.HasValue)
        {
            SetShuffleEnabled(enableShuffle.Value);
        }

        bool isShuffled = enableShuffle ?? ShuffleEnabled;

        IReadOnlyList<TrackInfo> effectiveTracks = tracks;
        int effectivePrefixCount = preservePrefixCount;
        if (startTrack != null && PlaybackEngine.FindTrackIndexById(tracks, startTrack.Id) < 0)
        {
            var list = new List<TrackInfo>(tracks.Count + 1) { startTrack };
            list.AddRange(tracks);
            effectiveTracks = list;
            if (effectivePrefixCount > 0)
                effectivePrefixCount++;
        }

        var targetStartTrack = SelectPlaylistStart(effectiveTracks, startTrack, isShuffled, Random.Shared);

        string? normalizedPlaylistId = string.IsNullOrWhiteSpace(playlistId) ? null : playlistId;

        try
        {
            await _audio.StartQueueAsync(
                    playlistOwner,
                    effectiveTracks,
                    targetStartTrack,
                    normalizedPlaylistId,
                    playlistName,
                    effectivePrefixCount,
                    source: source)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error($"[PlayerControl] PlayPlaylist error for '{playlistId}': {ex.Message}");
        }
    }

    /// <summary>
    /// Reorders the active playback queue so <paramref name="priorityPrefix"/> comes first in display order
    /// followed by the remaining queued tracks, and starts playback from <paramref name="startTrack"/> without resetting <see cref="QueueSource"/>.
    /// </summary>
    public async Task ReorderQueueAndPlayAsync(IReadOnlyList<TrackInfo> priorityPrefix, TrackInfo startTrack)
    {
        if (_disposed || startTrack is null) return;

        var canonical = _trackRegistry?.RegisterOrUpdate(startTrack) ?? startTrack;

        try
        {
            await _audio.ReorderQueueAndPlayAsync(priorityPrefix, canonical).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error($"[PlayerControl] ReorderQueueAndPlay error for '{canonical.Id}': {ex.Message}");
        }
    }

    /// <summary>Toggles the authoritative current-owner like state for one track.</summary>
    public Task ToggleLikeAsync(TrackInfo track, CancellationToken ct = default) =>
        ToggleLikesAsync([track], CaptureOwnerProjection(), ct);

    /// <summary>One explicit desired like state for the whole selection, never independent stale toggles.</summary>
    public Task ToggleLikesAsync(IReadOnlyList<TrackInfo> tracks, CancellationToken ct = default) =>
        ToggleLikesAsync(tracks, CaptureOwnerProjection(), ct);

    internal async Task ToggleLikesAsync(IReadOnlyList<TrackInfo> tracks, TrackRegistry.OwnerScope? scope,
        CancellationToken ct = default)
    {
        if (_trackRegistry is not { } registry || scope == null || !registry.IsOwnerScopeCurrent(scope, ct) ||
            _disposed || tracks.Count == 0) return;
        var targets = tracks.Where(track => !string.IsNullOrEmpty(track.Id)).DistinctBy(track => track.Id).ToArray();
        if (targets.Length == 0) return;
        // The cloud eligibility is part of this click. Accepted A operations are queued for A,
        // even if the user switches accounts while the local write completes.
        bool syncToCloud = _auth?.IsAuthenticated == true && _auth.State.DisplayId == scope.OwnerId &&
            _library.Settings.LikeSyncMode != LikeSyncMode.LocalOnly && _playlistSync != null;

        var tickets = new Dictionary<string, RadioMemoryState.LikeTicket>(StringComparer.Ordinal);
        lock (_radioGate)
        {
            if (!registry.IsOwnerScopeCurrent(scope, ct)) return;
            var (station, current) = _audio.CaptureRadioMemoryContext();
            var owner = RadioOwner;
            if ((owner.ProfileId ?? "guest") == scope.OwnerId)
                foreach (var track in targets)
                    if ((station == null || !_audio.IsRadioExcluded(station.StationId, owner, track.Id)) &&
                        _radioMemory.CaptureLike(station, owner, track, current?.Id) is { } ticket)
                        tickets[track.Id] = ticket;
        }

        bool acquired = false;
        try
        {
            // Unknown owner likes may need a DB read. Serializing gestures (not the UI thread)
            // preserves accepted click order and avoids inverting a stale view-model flag.
            await _likeGestureGate.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            await ApplyOwnerLikeGestureAsync(targets,
                () => !_disposed && registry.IsOwnerScopeCurrent(scope, ct),
                track => registry.ResolveLikeStateAsync(track, scope, ct),
                (canonical, target) => _library.SetLikeStateAsync(canonical, target, scope, ct,
                    syncToCloud ? (actual, previous) => _playlistSync?.AdmitLikeMutationForOwner(scope.OwnerId, actual.Id, target, previous) : null),
                (canonical, _, targetLiked) =>
                {
                    if (!tickets.TryGetValue(canonical.Id, out var completed)) return;
                    lock (_radioGate)
                    {
                        if (_disposed || !registry.IsOwnerScopeCurrent(scope, ct)) return;
                        var (station, _) = _audio.CaptureRadioMemoryContext();
                        var owner = RadioOwner;
                        if ((station == null || !_audio.IsRadioExcluded(station.StationId, owner, canonical.Id)) &&
                            _radioMemory.CompleteLike(completed, station, owner, canonical, targetLiked, canonical.IsLiked))
                            PublishRadio();
                    }
                }).ConfigureAwait(false);
        }
        finally
        {
            if (acquired) _likeGestureGate.Release();
            lock (_radioGate)
                foreach (var ticket in tickets.Values) _radioMemory.DropLike(ticket);
        }
    }

    // Shared execution policy exposes an isolated deterministic test seam without constructing
    // an audio engine, auth service, database, or network client.
    internal static async Task ApplyOwnerLikeGestureAsync(IReadOnlyList<TrackInfo> targets,
        Func<bool> isScopeCurrent, Func<TrackInfo, ValueTask<TrackInfo?>> resolve,
        Func<TrackInfo, bool, Task<bool>> commit, Action<TrackInfo, bool, bool> accepted)
    {
        if (targets.Count == 0 || !isScopeCurrent()) return;
        var canonical = new TrackInfo[targets.Count];
        bool targetLiked = false;
        for (int i = 0; i < targets.Count; i++)
        {
            if (!isScopeCurrent()) return;
            var resolved = await resolve(targets[i]).ConfigureAwait(false);
            if (resolved == null || !isScopeCurrent()) return;
            canonical[i] = resolved;
            targetLiked |= !resolved.IsLiked;
        }

        foreach (var track in canonical)
        {
            if (!isScopeCurrent()) return;
            bool previousLiked = track.IsLiked;
            if (previousLiked == targetLiked) continue;
            bool committed = await commit(track, targetLiked).ConfigureAwait(false);
            // The first accepted operation may finish under its original owner. Never start a
            // subsequent one after owner revocation, including an A -> B -> A generation change.
            if (committed) accepted(track, previousLiked, targetLiked);
            else return;
        }
    }
    private int GetEffectiveMaxVolume()
    {
        int maxVolume = _library.Settings.MaxVolumeLimit;
        return maxVolume > 0 ? maxVolume : 100;
    }

    /// <summary>
    /// Changes volume by the specified step (positive or negative).
    /// </summary>
    /// <param name="delta">Amount of volume change.</param>
    /// <returns>The new volume value.</returns>
    public int AdjustVolume(int delta)
    {
        int currentVolume = (int)Math.Round(_audio.GetVolume());
        int newVolume = Math.Clamp(currentVolume + delta, 0, GetEffectiveMaxVolume());
        SetVolume(newVolume);
        return newVolume;
    }

    /// <summary>
    /// Sets playback volume, applies it to the audio pipeline, and schedules background persistence.
    /// </summary>
    /// <param name="volume">New volume value (0–MaxVolume).</param>
    public void SetVolume(int volume)
    {
        int clamped = Math.Clamp(volume, 0, GetEffectiveMaxVolume());
        int current = (int)Math.Round(_audio.GetVolume());

        if (clamped != current)
        {
            _audio.SetVolumeInstant(clamped);
            CurrentVolume = clamped;
            VolumeChanged?.Invoke(clamped);
            RefreshVolumeOverdrive(raiseEvent: true);
        }
    }

    /// <summary>
    /// Returns current volume from PlaybackEngine (rounded to int).
    /// </summary>
    public int GetCurrentVolume() => (int)Math.Round(_audio.GetVolume());

    /// <summary>
    /// Requests Resume from MainWindow (via OnResumeRequested).
    /// </summary>
    public void RequestResume()
    {
        ResumeRequested?.Invoke();
    }

    #endregion

    #region Live Playlist Synchronization

    private void HandlePlaylistRemoved(string playlistId)
    {
        if (_disposed || string.IsNullOrEmpty(playlistId)) return;

        var source = _audio.QueueSource;
        if (source.Kind == QueueSourceKind.Playlist
            && string.Equals(source.Id, playlistId, StringComparison.Ordinal))
        {
            CancelPendingLiveSync();
            _audio.DetachPlaylistSource(playlistId, source.Generation);
        }
    }

    private void HandlePlaylistChanged(Playlist playlist)
    {
        if (_disposed || playlist == null) return;

        if (playlist.Id == LibraryService.LikedPlaylistId)
        {
            lock (_radioGate)
            {
                if (_radioMemory.RevokeUnliked(Station, RadioOwner)) PublishRadio();
            }
        }

        var source = _audio.QueueSource;
        if (source.Kind != QueueSourceKind.Playlist
            || !string.Equals(source.Id, playlist.Id, StringComparison.Ordinal))
        {
            return;
        }

        if (source.PlaylistOwner is not { } owner || !string.Equals(playlist.OwnerId, owner.OwnerId, StringComparison.Ordinal))
            return;
        ScheduleLivePlaylistSync(source, playlist.Name);
    }

    private void HandleTrackUpdated(TrackInfo track)
    {
        if (_disposed) return;

        lock (_radioGate)
        {
            if (_radioMemory.RevokeUnliked(Station, RadioOwner, track)) PublishRadio();
        }

        var source = _audio.QueueSource;
        if (!PlaybackEngine.ShouldSyncLikedOnTrackUpdated(source, track))
            return;

        if (source.PlaylistOwner is not { } owner || track.HasForeignOwnerScope(owner)) return;
        ScheduleLivePlaylistSync(source, ResolveActivePlaylistName(source));
    }

    private void DetachRevokedPlaylistSource()
    {
        var source = _audio.QueueSource;
        if (_trackRegistry == null || source.Kind != QueueSourceKind.Playlist || source.Id is not { } playlistId ||
            IsOwnerProjectionCurrent(source.PlaylistOwner)) return;

        // Only detach the exact source generation. Playback and queued tracks remain intact.
        _audio.DetachPlaylistSource(playlistId, source.Generation);
    }

    private void ScheduleLivePlaylistSync(QueueSource source, string? updatedName)
    {
        if (_playlistService == null || _trackRegistry == null || source.Id is not { } playlistId ||
            source.PlaylistOwner is not { } scope || !IsOwnerProjectionCurrent(scope)) return;

        CancellationTokenSource cts;
        CancellationTokenSource? previousCts;
        lock (_liveSyncLock)
        {
            if (!IsOwnerProjectionCurrent(scope)) return;
            previousCts = _liveSyncCts;
            cts = _liveSyncCts = new CancellationTokenSource();
            _liveSyncOwner = scope;
        }

        if (previousCts != null)
        {
            try { previousCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        _ = RunLivePlaylistSyncAsync(playlistId, source.Generation, updatedName, scope, cts);
    }

    private void CancelPendingLiveSync(bool revokedOnly = false)
    {
        CancellationTokenSource? previousCts;
        lock (_liveSyncLock)
        {
            if (revokedOnly && IsOwnerProjectionCurrent(_liveSyncOwner)) return;
            previousCts = _liveSyncCts;
            _liveSyncCts = null;
            _liveSyncOwner = null;
        }

        if (previousCts != null)
        {
            try { previousCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private bool IsLiveSyncCurrent(TrackRegistry.OwnerScope scope, CancellationTokenSource cts, CancellationToken ct) =>
        !_disposed && !ct.IsCancellationRequested && ReferenceEquals(Volatile.Read(ref _liveSyncCts), cts) &&
        _trackRegistry?.IsOwnerScopeCurrent(scope, ct) == true && _playlistService?.IsOwnerScopeCurrent(scope, ct) == true;

    private async Task RunLivePlaylistSyncAsync(
        string playlistId,
        int expectedGeneration,
        string? updatedName,
        TrackRegistry.OwnerScope scope,
        CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            if (!await ct.DelayNoThrowAsync(LiveSyncDebounceMs, continueOnCapturedContext: false).ConfigureAwait(false))
                return;

            if (!IsLiveSyncCurrent(scope, cts, ct)) return;

            var source = _audio.QueueSource;
            if (source.Kind != QueueSourceKind.Playlist
                || source.Generation != expectedGeneration
                || !ReferenceEquals(source.PlaylistOwner, scope)
                || !string.Equals(source.Id, playlistId, StringComparison.Ordinal))
            {
                return;
            }

            var freshTrackIds = await _playlistService!
                .GetPlaylistTrackIdsAsync(playlistId, scope, ct)
                .ConfigureAwait(false);

            if (!IsLiveSyncCurrent(scope, cts, ct)) return;
            // Notification names can be stale even for a later visit to the same owner. Read
            // a renamed playlist from the same captured scope before publishing its title.
            if (updatedName != null && !string.Equals(updatedName, source.Name, StringComparison.Ordinal))
            {
                var playlist = await _playlistService!.GetPlaylistAsync(playlistId, scope, ct).ConfigureAwait(false);
                if (!IsLiveSyncCurrent(scope, cts, ct) || playlist == null) return;
                updatedName = playlist.Name;
            }

            List<string>? addedIds = null;
            for (int i = 0; i < freshTrackIds.Count; i++)
            {
                string id = freshTrackIds[i];
                if (!string.IsNullOrEmpty(id) && !source.ContainsTrack(id))
                {
                    addedIds ??= [];
                    addedIds.Add(id);
                }
            }

            IReadOnlyList<TrackInfo> addedTracks = [];
            if (addedIds != null && addedIds.Count > 0)
                addedTracks = await _trackRegistry!
                    .PreloadAndReturnAsync(addedIds, scope, ct)
                    .ConfigureAwait(false);

            if (!IsLiveSyncCurrent(scope, cts, ct)) return;

            _audio.ApplyPlaylistDelta(
                playlistId,
                expectedGeneration,
                freshTrackIds,
                addedTracks,
                updatedName,
                stillCurrent: () => IsLiveSyncCurrent(scope, cts, ct));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warn($"[PlayerControl] Live playlist sync failed for '{playlistId}': {ex.Message}");
        }
        finally
        {
            lock (_liveSyncLock)
            {
                if (ReferenceEquals(_liveSyncCts, cts))
                {
                    _liveSyncCts = null;
                    _liveSyncOwner = null;
                }
            }

            cts.Dispose();
        }
    }

    #endregion

    #region PlaybackEngine Event Handlers

    private void HandlePlaybackStateChanged(bool isPlaying, bool isPaused)
    {
        IsPlayingChanged?.Invoke(isPlaying);
        IsPausedChanged?.Invoke(isPaused);

        SyncSourceAndPurityFromEngine(raiseEvent: true);
    }

    /// <summary>
    /// Handles track change from PlaybackEngine.
    /// Does not re-emit the event if track Id hasn't changed,
    /// preventing false TrackReset calls when restoring from tray.
    /// </summary>
    private void HandleTrackChanged(TrackInfo? track)
    {
        var previousId = Interlocked.Exchange(ref _lastTrackId, track?.Id);

        RefreshNavigationCapabilities();

        if (string.Equals(previousId, track?.Id, StringComparison.Ordinal))
            return;

        CurrentTrackChanged?.Invoke(track);
        SyncSourceAndPurityFromEngine(raiseEvent: true);
    }

    private void HandleTrackPlaybackStarted(TrackInfo track)
    {
        if (_disposed)
            return;

        _ = RecordRecentlyPlayedSafeAsync(track);
        lock (_radioGate)
        {
            if (Station is not { } current || !IsNearRadioEnd(QueueCount, CurrentQueueIndex) || track.Id != CurrentTrack?.Id)
                return;
            var owner = RadioOwner;
            if (current.Owner == owner)
                ScheduleFeedbackRefillLocked(current, owner, PlaybackEngine.RadioPageSize);
        }
    }

    private async Task RecordRecentlyPlayedSafeAsync(TrackInfo track)
    {
        try
        {
            await _library.AddToRecentlyPlayedAsync(track).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"[PlayerControl] Failed to record playback history for '{track.Id}': {ex.Message}");
        }
    }

    private void HandleQueueChanged()
    {
        lock (_radioGate)
        {
            var station = Station;
            var owner = RadioOwner;
            SynchronizeFallbackLocked(station?.Owner == owner ? station : null);
            if (!ReferenceEquals(_nextRadioRoundFromZero, station)) _nextRadioRoundFromZero = null;
            if (_deferredRefillStation != null &&
                !CanRebaseFeedbackDemand(_deferredRefillStation, station, _deferredRefillSequence, _audio.ReplaceSequence, owner))
                ClearDeferredRefillLocked();
            if (_radioMemory.Synchronize(station, owner)) PublishRadio();
        }
        DetachRevokedPlaylistSource();
        QueueCountChanged?.Invoke(_audio.Queue.Count);
        QueueChanged?.Invoke();
        RefreshNavigationCapabilities();
    }

    private void HandleQueueShuffled() => QueueShuffled?.Invoke();

    private void HandleQueueSourceChanged()
    {
        SyncSourceAndPurityFromEngine(raiseEvent: true);
    }

    private static string? ResolveActivePlaylistName(QueueSource source)
    {
        if (source.Kind != QueueSourceKind.Playlist)
            return null;

        if (string.Equals(source.Id, LibraryService.LikedPlaylistId, StringComparison.Ordinal))
            return LocalizationService.Instance["Playlist_Liked"];

        return source.Name;
    }

    private void HandleLanguageChanged(object? sender, string _)
    {
        if (_disposed) return;

        if (string.Equals(ActivePlaylistId, LibraryService.LikedPlaylistId, StringComparison.Ordinal))
            SyncSourceAndPurityFromEngine(raiseEvent: true);
    }

    private void HandleAudioSettingsChanged()
    {
        if (_disposed) return;
        RefreshVolumeOverdrive(raiseEvent: true);
    }

    private void SyncSourceAndPurityFromEngine(bool raiseEvent)
    {
        var source = _audio.QueueSource;
        string? newPlaylistId = source.Kind == QueueSourceKind.Playlist ? source.Id : null;
        string? newPlaylistName = ResolveActivePlaylistName(source);
        bool isPure = _audio.IsQueuePure;
        bool playingPure = isPure && IsPlaying;

        bool sourceChanged = !string.Equals(ActivePlaylistId, newPlaylistId, StringComparison.Ordinal)
                             || !string.Equals(ActivePlaylistName, newPlaylistName, StringComparison.Ordinal);
        bool purityChanged = IsQueuePure != isPure;
        bool playingPureChanged = IsPlayingPure != playingPure;

        ActivePlaylistId = newPlaylistId;
        ActivePlaylistName = newPlaylistName;
        IsQueuePure = isPure;
        IsPlayingPure = playingPure;

        if (raiseEvent && (sourceChanged || purityChanged || playingPureChanged))
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                PlaybackPurityChanged?.Invoke(ActivePlaylistId, IsQueuePure, IsPlayingPure);
            }
            else
            {
                string? capturedId = ActivePlaylistId;
                bool capturedPure = IsQueuePure;
                bool capturedPlayingPure = IsPlayingPure;
                Dispatcher.UIThread.Post(() =>
                    PlaybackPurityChanged?.Invoke(capturedId, capturedPure, capturedPlayingPure));
            }
        }
    }

    private void HandleLoadingStateChanged(bool isLoading)
    {
        IsLoadingChanged?.Invoke(isLoading);
    }

    private void HandleDetailedPlaybackStateChanged(PlaybackState state)
    {
        PlaybackStateChanged?.Invoke(state);
    }

    private void HandlePlaybackModesChanged()
    {
        NotifyRepeatModeIfChanged(_audio.RepeatMode);
        NotifyShuffleEnabledIfChanged(_audio.ShuffleEnabled);
        RefreshNavigationCapabilities();
    }

    private void NotifyRepeatModeIfChanged(RepeatMode mode)
    {
        int next = (int)mode;
        if (Interlocked.Exchange(ref _lastNotifiedRepeatMode, next) != next)
            RepeatModeChanged?.Invoke(mode);
    }

    private void NotifyShuffleEnabledIfChanged(bool enabled)
    {
        if (_lastNotifiedShuffleEnabled == enabled)
            return;

        _lastNotifiedShuffleEnabled = enabled;
        ShuffleEnabledChanged?.Invoke(enabled);
    }

    private void HandleSeekCompleted(TimeSpan position)
    {
        SeekCompleted?.Invoke(position);
    }

    private void HandlePositionChanged(TimeSpan position)
    {
        PositionChanged?.Invoke(position);
    }

    private void RefreshNavigationCapabilities()
    {
        bool next = _audio.CanGoNext;
        bool prev = _audio.CanGoPrevious;
        if (_lastCanGoNext == next && _lastCanGoPrevious == prev)
            return;

        _lastCanGoNext = next;
        _lastCanGoPrevious = prev;
        CanNavigateChanged?.Invoke();
    }

    private void HandleMaxVolumeChanged(int newMaxVolume)
    {
        int actualVolume = (int)Math.Round(_audio.GetVolume());
        if (CurrentVolume != actualVolume)
        {
            CurrentVolume = actualVolume;
            VolumeChanged?.Invoke(actualVolume);
        }

        RefreshVolumeOverdrive(raiseEvent: true);
    }

    private void RefreshVolumeOverdrive(bool raiseEvent)
    {
        var settings = _library.Settings;
        double factor = PlaybackEngine.ComputeVolumeOverdrive(
            CurrentVolume,
            settings.MaxVolumeLimit,
            settings.Audio.VolumeBoostEnabled);

        if (Math.Abs(VolumeOverdriveFactor - factor) <= 0.0001)
            return;

        VolumeOverdriveFactor = factor;
        if (!raiseEvent)
            return;

        if (Dispatcher.UIThread.CheckAccess())
            VolumeOverdriveChanged?.Invoke(factor);
        else
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed)
                    VolumeOverdriveChanged?.Invoke(factor);
            });
    }

    #endregion

    #region Sync

    /// <summary>
    /// Forces synchronization of all states when restoring from tray.
    /// </summary>
    public void ForceSync()
    {
        if (_disposed) return;

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ForceSync);
            return;
        }

        Volatile.Write(ref _lastNotifiedRepeatMode, (int)_audio.RepeatMode);
        _lastNotifiedShuffleEnabled = _audio.ShuffleEnabled;
        _lastCanGoNext = _audio.CanGoNext;
        _lastCanGoPrevious = _audio.CanGoPrevious;
        CurrentVolume = (int)Math.Round(_audio.GetVolume());
        RefreshVolumeOverdrive(raiseEvent: true);

        var actualTrack = _audio.CurrentTrack;
        var previousId = Interlocked.Exchange(ref _lastTrackId, actualTrack?.Id);
        if (!string.Equals(previousId, actualTrack?.Id, StringComparison.Ordinal))
        {
            CurrentTrackChanged?.Invoke(actualTrack);
        }

        PlaybackStateChanged?.Invoke(PlaybackState);
        CanNavigateChanged?.Invoke();
        SyncSourceAndPurityFromEngine(raiseEvent: true);
        ForceSyncTriggered?.Invoke();

        Log.Debug("[PlayerControl] Forced sync completed (soft, no track reset)");
    }

    #endregion

    #region IDisposable

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _auth?.OnAuthStateChanged -= HandleOwnerProjectionChanged;
        CancelRadioRequest();
        lock (_radioGate) _radioMemory.Synchronize(null, RadioOwner);

        CancelPendingLiveSync();

        _playlistSync?.IsAudioBufferingCheck = null;

        _library.OnInitialized -= HandleLibraryInitialized;
        _library.OnTrackUpdated -= HandleTrackUpdated;

        if (_playlistService != null)
        {
            _playlistService.OnPlaylistChanged -= HandlePlaylistChanged;
            _playlistService.OnPlaylistRemoved -= HandlePlaylistRemoved;
        }

        _audio.OnPlaybackStateChanged -= HandlePlaybackStateChanged;
        _audio.OnDetailedPlaybackStateChanged -= HandleDetailedPlaybackStateChanged;
        _audio.OnPlaybackModesChanged -= _playbackModesChangedHandler;
        _audio.OnSeekCompleted -= HandleSeekCompleted;
        _audio.OnPositionChanged -= HandlePositionChanged;
        _audio.OnTrackChanged -= HandleTrackChanged;
        _audio.OnTrackPlaybackStarted -= HandleTrackPlaybackStarted;
        _audio.OnQueueChanged -= HandleQueueChanged;
        _audio.OnQueueShuffled -= HandleQueueShuffled;
        _audio.OnQueueSourceChanged -= HandleQueueSourceChanged;
        _audio.OnLoadingStateChanged -= HandleLoadingStateChanged;
        _audio.OnMaxVolumeChanged -= HandleMaxVolumeChanged;
        _audio.OnAudioSettingsChanged -= HandleAudioSettingsChanged;
        LocalizationService.Instance.LanguageChanged -= HandleLanguageChanged;

        Log.Debug("[PlayerControl] Service disposed");
    }

    #endregion
}
