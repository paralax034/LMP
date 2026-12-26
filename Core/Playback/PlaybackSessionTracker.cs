using System.Threading.Channels;
using LMP.Core.Data.Repositories;

namespace LMP.Core.Playback;

/// <summary>
/// Tracks active playback sessions from <see cref="PlaybackEngine"/> lifecycle events,
/// enriches them with owner, burst-navigation, positive-action, and incognito flags,
/// and persists classified records to SQLite via a single background <see cref="Channel{T}"/>.
/// </summary>
public sealed class PlaybackSessionTracker : IAsyncDisposable, IDisposable
{
    private const long BurstWindowMs = 20_000;
    private const int BurstQuickSwitchThreshold = 3;
    private static readonly TimeSpan ShutdownDrainTimeout = TimeSpan.FromSeconds(4);

    private readonly record struct PendingPlaySessionWrite(TrackInfo TrackSnapshot, PlaySessionRecord Record,
        RadioStyleSelection? StyleSelection);

    private readonly PlaybackEngine _audio;
    private readonly IPlayStatsRepository _repository;
    private readonly CookieAuthService _auth;
    private readonly LibraryService? _library;
    private readonly PlaylistService? _playlistService;

    private readonly Lock _stateLock = new();
    private readonly Channel<PendingPlaySessionWrite> _writeChannel;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _writerTask;

    // Small fixed ring buffer for burst-navigation timestamps (zero per-switch allocations)
    private readonly long[] _quickSwitchTicks = new long[8];
    private int _quickSwitchCount;

    private int _activeSessionToken;
    private string? _activeSessionTrackId;
    private bool _activeSessionHadPositiveAction;
    private bool _activeSessionWasBurstNavigation;
    private bool _activeSessionIncognito;

    private int _isIncognito;
    private int _disposeState;

    /// <summary>
    /// Raised after a classified session has been durably written to SQLite.
    /// </summary>
    public event Action<PlaySessionRecord>? OnSessionPersisted;

    /// <summary>
    /// When <see langword="true"/>, playback sessions are not written to SQLite.
    /// </summary>
    public bool IsIncognitoSession
    {
        get => Volatile.Read(ref _isIncognito) != 0;
        set
        {
            Volatile.Write(ref _isIncognito, value ? 1 : 0);
            if (value)
            {
                lock (_stateLock)
                {
                    if (_activeSessionToken != 0)
                        _activeSessionIncognito = true;
                }
            }
        }
    }

    public PlaybackSessionTracker(
        PlaybackEngine audio,
        IPlayStatsRepository repository,
        CookieAuthService auth,
        LibraryService? library = null,
        PlaylistService? playlistService = null)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(auth);

        _audio = audio;
        _repository = repository;
        _auth = auth;
        _library = library;
        _playlistService = playlistService;

        _writeChannel = Channel.CreateUnbounded<PendingPlaySessionWrite>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });

        _writerTask = Task.Run(ProcessWritesAsync);

        _audio.OnPlaybackSessionStarted += HandleSessionStarted;
        _audio.OnPlaybackSessionCompleted += HandleSessionCompleted;
        _auth.OnAuthStateChanged += HandleAuthStateChanged;

        _library?.OnLikeStateChanged += HandleLikeStateChanged;

        _playlistService?.OnTracksAddedToPlaylist += HandleTracksAddedToPlaylist;
    }

    /// <summary>
    /// Marks the currently active playback session as having received an explicit positive user action
    /// (e.g., liking or adding to a playlist).
    /// </summary>
    public void NotifyPositiveAction(string? trackId)
    {
        if (string.IsNullOrEmpty(trackId) || Volatile.Read(ref _disposeState) != 0)
            return;

        lock (_stateLock)
        {
            if (_activeSessionToken != 0
                && string.Equals(_activeSessionTrackId, trackId, StringComparison.Ordinal))
            {
                _activeSessionHadPositiveAction = true;
            }
        }
    }

    private void HandleSessionStarted(PlaybackEngine.PlaybackSessionStartedInfo info)
    {
        long nowTick = Environment.TickCount64;
        bool incognitoNow = IsIncognitoSession;

        lock (_stateLock)
        {
            PruneBurstTicksLocked(nowTick);
            _activeSessionToken = info.SessionToken;
            _activeSessionTrackId = info.Track.Id;
            _activeSessionHadPositiveAction = false;
            _activeSessionWasBurstNavigation = _quickSwitchCount > BurstQuickSwitchThreshold;
            _activeSessionIncognito = incognitoNow;
        }
    }

    private void HandleSessionCompleted(PlaybackEngine.PlaybackSessionCompletedInfo info)
    {
        long nowTick = Environment.TickCount64;

        bool hadPositiveAction;
        bool wasBurstNavigation;
        bool isIncognito;
        bool matchedSession;

        lock (_stateLock)
        {
            bool isQuickUserSwitch = info.EndReason is PlayEndReason.UserNext
                or PlayEndReason.UserPrev or PlayEndReason.UserSwitch
                && info.PlayedMs <= PlaySessionClassifier.EarlySkipMaxPlayedMs;

            if (isQuickUserSwitch)
            {
                RecordQuickSwitchLocked(nowTick);
            }
            else if (info.PlayedMs > PlaySessionClassifier.EarlySkipMaxPlayedMs
                || info.EndReason is PlayEndReason.NaturalEnd or PlayEndReason.UserStop
                    or PlayEndReason.AppExit or PlayEndReason.LongPause)
            {
                _quickSwitchCount = 0;
            }

            bool burstActive = _quickSwitchCount > BurstQuickSwitchThreshold;

            matchedSession = _activeSessionToken == info.SessionToken && _activeSessionTrackId == info.Track.Id;
            if (_activeSessionToken == info.SessionToken)
            {
                hadPositiveAction = _activeSessionHadPositiveAction;
                wasBurstNavigation = _activeSessionWasBurstNavigation || burstActive;
                isIncognito = _activeSessionIncognito || IsIncognitoSession;

                _activeSessionToken = 0;
                _activeSessionTrackId = null;
                _activeSessionHadPositiveAction = false;
                _activeSessionWasBurstNavigation = false;
                _activeSessionIncognito = false;
            }
            else
            {
                hadPositiveAction = false;
                wasBurstNavigation = burstActive;
                isIncognito = IsIncognitoSession;
            }
        }

        if (!PlaySessionClassifier.ShouldPersist(info.StartedAtUnixMs, info.PlayedMs, isIncognito))
            return;

        var flags = PlaySessionFlags.None;
        if (hadPositiveAction)
            flags |= PlaySessionFlags.HadPositiveAction;
        if (wasBurstNavigation)
            flags |= PlaySessionFlags.WasBurstNavigation;
        if (info.IsLiveStream)
            flags |= PlaySessionFlags.IsLiveStream;

        var outcome = PlaySessionClassifier.Classify(info.PlayedMs, info.DurationMs, info.EndReason, flags);
        long endedAtUnixMs = Math.Max(info.StartedAtUnixMs, info.EndedAtUnixMs);

        var record = new PlaySessionRecord
        {
            OwnerId = info.OwnerId,
            TrackId = info.Track.Id,
            StartedAtUnixMs = info.StartedAtUnixMs,
            EndedAtUnixMs = endedAtUnixMs,
            LocalOffsetMinutes = info.LocalOffsetMinutes,
            PlayedMs = info.PlayedMs,
            DurationMs = info.DurationMs,
            MaxPositionMs = info.MaxPositionMs,
            SeekBackCount = info.SeekBackCount,
            StartReason = info.StartReason,
            EndReason = info.EndReason,
            Outcome = outcome,
            Source = info.Source,
            SourceId = info.SourceId,
            PlaybackMedium = info.PlaybackMedium,
            Flags = flags
        };

        var play = QualifiedStylePlay(info, outcome, matchedSession, isIncognito);
        // The next track may already be active. Revalidate the captured occurrence, not the current index
        // or UI filters. A removed row or revoked generation is deliberately an undercount, never a guess.
        var selection = play != null && _audio.IsStylePlayAdmitted(play) ? play.Selection : null;
        _writeChannel.Writer.TryWrite(new PendingPlaySessionWrite(info.Track, record, selection));
    }

    internal static RadioStylePlay? QualifiedStylePlay(PlaybackEngine.PlaybackSessionCompletedInfo info,
        PlayOutcome outcome, bool matchedSession, bool isIncognito) =>
        matchedSession && !isIncognito && info.Source == PlaySource.Radio && info.EndReason != PlayEndReason.Error &&
        PlaySessionClassifier.IsValidPlay(outcome) &&
        info.StylePlay is { } play && play.Occurrence.Id == info.Track.Id && play.Selection.Ledger.Scope.OwnerId == info.OwnerId
            ? play : null;

    private void HandleAuthStateChanged()
    {
        if (Volatile.Read(ref _disposeState) == 0)
            _audio.SplitActivePlaybackSessionForAccountChange();
    }

    private void HandleLikeStateChanged(string trackId, bool isLiked)
    {
        if (isLiked)
            NotifyPositiveAction(trackId);
    }

    private void HandleTracksAddedToPlaylist(string playlistId, IReadOnlyList<string> trackIds)
    {
        if (trackIds.Count == 0 || Volatile.Read(ref _disposeState) != 0)
            return;

        lock (_stateLock)
        {
            if (_activeSessionToken == 0 || string.IsNullOrEmpty(_activeSessionTrackId))
                return;

            for (int i = 0; i < trackIds.Count; i++)
            {
                if (string.Equals(trackIds[i], _activeSessionTrackId, StringComparison.Ordinal))
                {
                    _activeSessionHadPositiveAction = true;
                    return;
                }
            }
        }
    }

    private void RecordQuickSwitchLocked(long nowTick)
    {
        PruneBurstTicksLocked(nowTick);

        if (_quickSwitchCount == _quickSwitchTicks.Length)
        {
            Array.Copy(_quickSwitchTicks, 1, _quickSwitchTicks, 0, _quickSwitchTicks.Length - 1);
            _quickSwitchCount--;
        }

        _quickSwitchTicks[_quickSwitchCount++] = nowTick;
    }

    private void PruneBurstTicksLocked(long nowTick)
    {
        int keepFrom = 0;
        while (keepFrom < _quickSwitchCount && (nowTick - _quickSwitchTicks[keepFrom]) > BurstWindowMs)
            keepFrom++;

        if (keepFrom > 0)
        {
            int remaining = _quickSwitchCount - keepFrom;
            if (remaining > 0)
                Array.Copy(_quickSwitchTicks, keepFrom, _quickSwitchTicks, 0, remaining);
            _quickSwitchCount = remaining;
        }
    }

    private async Task ProcessWritesAsync()
    {
        try
        {
            await foreach (var item in _writeChannel.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                try
                {
                    await _repository
                        .RecordSessionAsync(item.TrackSnapshot, item.Record, _disposeCts.Token)
                        .ConfigureAwait(false);

                    if (item.StyleSelection is { } style && _library != null)
                    {
                        try
                        {
                            await _library.RadioStyles.RecordListeningAsync(style, item.Record.EndedAtUnixMs,
                                () => _audio.IsStyleOwnerCurrent(style), _disposeCts.Token).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            Log.Warn($"[Radio] Cannot save listening statistics: {ex.Message}");
                        }
                    }
                    OnSessionPersisted?.Invoke(item.Record);
                }
                catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Log.Warn($"[PlayStats] Failed to persist play session for '{item.Record.TrackId}': {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[PlayStats] Session writer loop terminated with error: {ex.Message}");
        }
    }

    private void UnsubscribeEvents()
    {
        _audio.OnPlaybackSessionStarted -= HandleSessionStarted;
        _audio.OnPlaybackSessionCompleted -= HandleSessionCompleted;
        _auth.OnAuthStateChanged -= HandleAuthStateChanged;

        _library?.OnLikeStateChanged -= HandleLikeStateChanged;

        _playlistService?.OnTracksAddedToPlaylist -= HandleTracksAddedToPlaylist;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;

        using var drainDeadline = new CancellationTokenSource(ShutdownDrainTimeout);
        try
        {
            await _audio.FlushActivePlaybackSessionForAppExitAsync()
                .WaitAsync(drainDeadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (drainDeadline.IsCancellationRequested)
        {
            Log.Warn("[PlayStats] Playback events did not drain before shutdown.");
        }
        finally
        {
            UnsubscribeEvents();
            _writeChannel.Writer.TryComplete();
        }

        try
        {
            await _writerTask.WaitAsync(drainDeadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (drainDeadline.IsCancellationRequested)
        {
            Log.Warn("[PlayStats] Session writes did not drain before shutdown.");
            _disposeCts.Cancel();
        }
        finally
        {
            if (_writerTask.IsCompleted)
                _disposeCts.Dispose();
            else
                _ = DisposeWriterCancellationAsync();
        }
    }

    private async Task DisposeWriterCancellationAsync()
    {
        try
        {
            await _writerTask.ConfigureAwait(false);
        }
        finally
        {
            _disposeCts.Dispose();
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}