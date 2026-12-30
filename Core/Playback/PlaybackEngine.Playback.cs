using LMP.Core.Audio.Helpers;
using LMP.Core.Audio.Interfaces;
using LMP.Core.Audio.Sources;
using LMP.Core.Exceptions;

namespace LMP.Core.Playback;

public sealed partial class PlaybackEngine
{
    #region Command Loop

    /// <summary>
    /// Unified processing loop for typed commands.
    /// </summary>
    private async Task ProcessCommandsAsync()
    {
        try
        {
            await foreach (var cmd in _commandQueue.Reader.ReadAllAsync(_lifetimeCts.Token).ConfigureAwait(false))
            {
                try
                {
                    switch (cmd)
                    {
                        case PlayTrackCommand play:
                            await HandlePlayTrackAsync(play).ConfigureAwait(false);
                            break;

                        case StartQueueCommand start:
                            await HandleStartQueueAsync(start).ConfigureAwait(false);
                            break;

                        case ReorderQueueAndPlayCommand reorder:
                            await HandleReorderQueueAndPlayAsync(reorder).ConfigureAwait(false);
                            break;

                        case PlayCurrentIndexCommand pci:
                            await PlayCurrentIndexAsync(
                                pci.Session,
                                startPlaying: pci.StartPlaying,
                                pauseEpoch: pci.PauseEpoch,
                                startReason: pci.StartReason,
                                previousEndReason: pci.PreviousEndReason).ConfigureAwait(false);
                            break;

                        case WaitingRadioAdvanceCommand advance:
                            await HandleWaitingRadioAdvanceAsync(advance).ConfigureAwait(false);
                            break;

                        case CurrentRadioExclusionCommand exclude:
                            await HandleCurrentRadioExclusionAsync(exclude).ConfigureAwait(false);
                            break;

                        case NavigateCommand nav:
                            await HandleNavigateAsync(nav).ConfigureAwait(false);
                            break;

                        case SwitchQualityCommand sq:
                            await HandleSwitchQualityAsync(sq).ConfigureAwait(false);
                            break;
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Log.Warn($"[PlaybackEngine] Command error: {ex.Message}"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Enqueues a typed command.</summary>
    private void EnqueueCommand(IEngineCommand command)
    {
        _commandQueue.Writer.TryWrite(command);
    }

    private void DispatchPlayCurrentIndex(bool startPlaying)
    {
        int session;
        int pauseEpoch;
        lock (_playerDispatchLock)
        {
            if (startPlaying)
                _playIntent = true;

            pauseEpoch = Volatile.Read(ref _pauseEpoch);
            session = BeginNewSession();
        }

        EnqueueCommand(new PlayCurrentIndexCommand(session, StartPlaying: startPlaying, PauseEpoch: pauseEpoch));
    }

    private void DispatchPlayCurrentIndexFromCurrentIntent()
    {
        int session;
        int pauseEpoch;
        bool startPlaying;
        lock (_playerDispatchLock)
        {
            startPlaying = CurrentTrack != null && _playIntent;
            pauseEpoch = Volatile.Read(ref _pauseEpoch);
            session = BeginNewSession();
        }

        EnqueueCommand(new PlayCurrentIndexCommand(session, StartPlaying: startPlaying, PauseEpoch: pauseEpoch));
    }

    #endregion

    #region Navigation & Queue Handlers

    private async Task HandlePlayTrackAsync(PlayTrackCommand cmd)
    {
        if (_session.IsStale(cmd.Session)) return;

        if (!cmd.IsRetry)
        {
            Volatile.Write(ref _cacheRetryCount, 0);
        }

        PlaySource resolvedSource = cmd.Source;
        string? resolvedSourceId = cmd.SourceId;

        lock (_queueLock)
        {
            RemoveWaitingRadioAnchorBeforeSelectionLocked(cmd.Track.Id);
            int idx = FindTrackIndexById(_queue, cmd.Track.Id);
            if (idx >= 0)
            {
                _currentIndex = idx;
                // Canonical replacement is not an explicit queue promotion.
                ReplaceRadioQueueOccurrence(_queue, idx, _radioTail, cmd.Track);
            }
            else
            {
                _queue.Clear();
                _queue.Add(cmd.Track);
                _currentIndex = 0;
            }

            _queueSource = TransitionOnPlayTrack(
                _queueSource, ref _queueSourceGeneration,
                wasInQueue: idx >= 0, analyticsSource: cmd.Source);
            RecalculateQueuePurityLocked();
            InvalidateQueueSnapshot();

            if (resolvedSource == PlaySource.Unknown)
                (resolvedSource, resolvedSourceId) = InferPlaySource(_queueSource, cmd.Track.Id, wasInQueue: idx >= 0);
        }

        RaiseOnUI(_raiseQueueChangedOnUIDelegate);
        await PlayCurrentIndexAsync(
            cmd.Session,
            cmd.SeekPosition,
            startPlaying: true,
            isRetry: cmd.IsRetry,
            pauseEpoch: cmd.PauseEpoch,
            bypassLocalDownload: cmd.BypassLocalDownload,
            startReason: cmd.StartReason,
            previousEndReason: cmd.PreviousEndReason,
            source: resolvedSource,
            sourceId: resolvedSourceId).ConfigureAwait(false);
    }

    internal static bool CanCommitRadioStart(long expectedEpoch, long actualEpoch, bool sessionCurrent, CancellationToken ct) =>
        expectedEpoch == actualEpoch && sessionCurrent && !ct.IsCancellationRequested;

    internal static bool CanAdmitRadioStart(RadioStartSnapshot expected, RadioStartSnapshot actual, CancellationToken ct) =>
        CanCommitRadioStart(expected.Epoch, actual.Epoch, expected.Session == actual.Session, ct) &&
        expected.ReplaceSequence == actual.ReplaceSequence && expected.PauseEpoch == actual.PauseEpoch &&
        ReferenceEquals(expected.Station, actual.Station) && expected.TrackId == actual.TrackId;

    private async Task HandleStartQueueAsync(StartQueueCommand cmd)
    {
        PlaySource resolvedSource = cmd.Source;
        string? resolvedSourceId = cmd.SourceId;
        int session = cmd.Session;
        int pauseEpoch = cmd.PauseEpoch;
        bool committed = false;
        try
        {
            if (cmd.RadioCommit is { } radioCommit)
            {
                if (cmd.RadioAdmission is not { } expected) return;

                // Admission serializes with ordinary transport dispatch and station/epoch changes.
                // No existing session, queue, or play intent is invalidated before the claim succeeds.
                lock (_playerDispatchLock)
                {
                    lock (_queueLock)
                    {
                        var actual = new RadioStartSnapshot(_radioEpoch, ReplaceSequence, _session.Current,
                            Volatile.Read(ref _pauseEpoch), _station, CurrentTrack?.Id);
                        if (_lifetimeCts.IsCancellationRequested || !CanAdmitRadioStart(expected, actual, cmd.RadioCancellation)) return;

                        var automatic = new HashSet<TrackInfo>(_radioTail, ReferenceEqualityComparer.Instance);
                        var candidates = cmd.Tracks as IReadOnlyList<TrackInfo> ?? cmd.Tracks.ToList();
                        var incoming = ComposeRadio(_queue, _currentIndex, _queueSource, automatic,
                            candidates, cmd.PreservePrefixCount);
                        // Live manual changes can consume every candidate after the fetch.
                        // Do not replace playback with an effectively empty station.
                        if (automatic.Count == 0)
                        {
                            radioCommit.Metrics?.AllDuplicates = true;
                            return;
                        }

                        // The timeout can fire while composing. Cancellation wins until the atomic admission.
                        if (_lifetimeCts.IsCancellationRequested || cmd.RadioCancellation.IsCancellationRequested ||
                            !radioCommit.TryBeginCommit()) return;
                        if (_lifetimeCts.IsCancellationRequested || cmd.RadioCancellation.IsCancellationRequested) return;

                        ResetSealedFailedTrack();
                        Volatile.Write(ref _cacheRetryCount, 0);
                        _playIntent = true;
                        Interlocked.Increment(ref _queueReplaceSeq);
                        session = BeginNewSession();
                        pauseEpoch = Volatile.Read(ref _pauseEpoch);

                        _radioRejected.Clear();
                        _radioExplicitRejected.Clear();
                        _radioWaitingAfterExclusion = null;
                        _radioPendingAdvance = null;
                        _pendingWaitingRadioAdvance = null;
                        _radioTail.Clear();
                        _radioTail.UnionWith(automatic);
                        radioCommit.Metrics?.Count = automatic.Count;
                        _station = cmd.Station;
                        CommitStartQueueLocked(cmd, incoming, ref resolvedSource, ref resolvedSourceId);
                        SetRadioReserveLocked(candidates.Skip(cmd.PreservePrefixCount), append: false, cmd.Station);
                        if (cmd.Station != null)
                        {
                            _radioDirectionMemory = radioCommit.Direction;
                            FilterDirectionReserveLocked(cmd.Station);
                        }
                        committed = true;
                    }
                }
            }
            else
            {
                // Ordinary starts retain the existing dispatch and commit path.
                if (_session.IsStale(cmd.Session)) return;
                Volatile.Write(ref _cacheRetryCount, 0);

                lock (_queueLock)
                {

                    var incoming = cmd.Tracks;
                    if (cmd.Source == PlaySource.Radio)
                    {
                        if (_lifetimeCts.IsCancellationRequested ||
                            !CanCommitRadioStart(cmd.RadioEpoch, _radioEpoch, !_session.IsStale(cmd.Session), cmd.RadioCancellation)) return;
                        _radioRejected.Clear();
                        _radioExplicitRejected.Clear();
                        _radioWaitingAfterExclusion = null;
                        _radioPendingAdvance = null;
                        _pendingWaitingRadioAdvance = null;
                        incoming = ComposeRadio(_queue, _currentIndex, _queueSource, _radioTail,
                            cmd.Tracks as IReadOnlyList<TrackInfo> ?? cmd.Tracks.ToList(), cmd.PreservePrefixCount);
                        _radioReserve.Clear();
                        _radioDirectionMemory = null;
                        _station = cmd.Station;
                    }
                    CommitStartQueueLocked(cmd, incoming, ref resolvedSource, ref resolvedSourceId);
                    committed = true;
                }
            }

            RaiseOnUI(_raiseQueueChangedOnUIDelegate);
        }
        finally
        {
            cmd.RadioCommit?.Complete(committed);
        }

        await PlayCurrentIndexAsync(
            session,
            pauseEpoch: pauseEpoch,
            startReason: PlayStartReason.ManualClick,
            previousEndReason: PlayEndReason.UserSwitch,
            source: resolvedSource,
            sourceId: resolvedSourceId).ConfigureAwait(false);
    }

    private void CommitStartQueueLocked(StartQueueCommand cmd, IEnumerable<TrackInfo> incoming,
        ref PlaySource resolvedSource, ref string? resolvedSourceId)
    {
        _queue.Clear();
        _queue.AddRange(incoming);
        if (cmd.Source == PlaySource.Radio) CommitRadioStylesLocked(futureFullyReissued: true);
        _currentIndex = FindTrackIndexById(_queue, cmd.StartTrack.Id);
        if (_currentIndex == -1 && _queue.Count > 0) _currentIndex = 0;

        bool playlistOwnerCurrent = CanStartPlaylistQueue(_trackRegistry, cmd.PlaylistOwner);
        // Dispatch already accepted and replaced the old session. If the bound owner
        // was revoked before the actor ran, keep the accepted playback selection as
        // a manual queue rather than creating a live source for the different owner.
        _queueSource = TransitionOnStartQueue(
            ref _queueSourceGeneration,
            _queue,
            cmd.PlaylistId,
            cmd.PlaylistName,
            analyticsSource: cmd.Source, playlistOwner: cmd.PlaylistOwner, ownerCurrent: playlistOwnerCurrent);
        if (!playlistOwnerCurrent)
        {
            resolvedSource = PlaySource.Queue;
            resolvedSourceId = null;
        }

        if (cmd.Source != PlaySource.Radio && ShuffleEnabled && _queue.Count > 1)
        {
            if (cmd.PreservePrefixCount > 0)
                ApplyShuffleTailInPlace(cmd.PreservePrefixCount);
            else
                ApplyShuffleInPlace(preserveCurrentAtStart: true);
        }

        RecalculateQueuePurityLocked();
        InvalidateQueueSnapshot();

        if (resolvedSource == PlaySource.Unknown)
            (resolvedSource, resolvedSourceId) =
                InferPlaySource(_queueSource, cmd.StartTrack.Id, wasInQueue: false);
    }

    private async Task HandleReorderQueueAndPlayAsync(ReorderQueueAndPlayCommand cmd)
    {
        if (_session.IsStale(cmd.Session)) return;

        Volatile.Write(ref _cacheRetryCount, 0);

        lock (_queueLock)
        {
            // Filtered starts are queue selections, not authority to restore a removed
            // recommendation. The rejected paused anchor is removed just as in normal play.
            if (cmd.RadioStationId is { } stationId)
            {
                if (!CanApplyRadioFilteredSelection(_station, stationId, cmd.RadioOwner, cmd.ReplaceSequence,
                    ReplaceSequence, _queue, cmd.StartTrack.Id)) return;
            }
            else if (_station != null && FindTrackIndexById(_queue, cmd.StartTrack.Id) < 0) return;
            RemoveWaitingRadioAnchorBeforeSelectionLocked(cmd.StartTrack.Id);
            if (_queue.Count == 0)
            {
                _queue.Add(cmd.StartTrack);
                _currentIndex = 0;
                _queueSource = TransitionOnPlayTrack(_queueSource, ref _queueSourceGeneration, wasInQueue: false);
            }
            else
            {
                int prefixCount = ReorderQueueWithPriorityPrefixLocked(cmd.PriorityPrefix, cmd.StartTrack);
                if (ShuffleEnabled && _queue.Count > 1 && prefixCount > 0)
                    ApplyShuffleTailInPlace(prefixCount);
            }

            RecalculateQueuePurityLocked();
            InvalidateQueueSnapshot();
        }

        RaiseOnUI(_raiseQueueChangedOnUIDelegate);
        await PlayCurrentIndexAsync(cmd.Session, pauseEpoch: cmd.PauseEpoch).ConfigureAwait(false);
    }

    private async Task HandleWaitingRadioAdvanceAsync(WaitingRadioAdvanceCommand cmd)
    {
        TrackInfo? successor = null;
        int session = -1;
        int pauseEpoch;
        bool startPlaying;
        try
        {
            lock (_playerDispatchLock)
            {
                lock (_queueLock)
                {
                    if (!ReferenceEquals(_pendingWaitingRadioAdvance, cmd) || _lifetimeCts.IsCancellationRequested ||
                        cmd.Session != _session.Current || cmd.ReplaceSequence != ReplaceSequence ||
                        !ReferenceEquals(_radioWaitingAfterExclusion, cmd.Waiting) ||
                        !IsWaitingRadioExclusionLocked(cmd.Waiting)) return;
                    var blocked = ScopedRadioExclusionIds(_radioExplicitRejected.Values, _station, cmd.Waiting.Owner)
                        .ToHashSet(StringComparer.Ordinal);
                    if (!TryMoveAfterCurrentRadioExclusion(_queue, ref _currentIndex, _radioTail, blocked,
                        Volatile.Read(ref _sealedFailedTrackId))) return;

                    _radioWaitingAfterExclusion = null;
                    successor = _queue[_currentIndex];
                    pauseEpoch = Volatile.Read(ref _pauseEpoch);
                    startPlaying = cmd.StartPlaying && cmd.PauseEpoch == pauseEpoch;
                    _playIntent = startPlaying;
                    Interlocked.Increment(ref _radioEpoch);
                    ResetSealedFailedTrack();
                    session = BeginNewSession();
                    _radioPendingAdvance = new(successor, session, ReplaceSequence);
                    RecalculateQueuePurityLocked();
                    InvalidateQueueSnapshot();
                }
            }

            RaiseOnUI(_raiseQueueChangedOnUIDelegate);
            await PlayCurrentIndexAsync(session, startPlaying: startPlaying, pauseEpoch: pauseEpoch,
                startReason: PlayStartReason.AutoNext, previousEndReason: PlayEndReason.UserNext,
                expectedTrack: successor, expectedReplaceSequence: cmd.ReplaceSequence).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.CompareExchange(ref _pendingWaitingRadioAdvance, null, cmd);
            lock (_queueLock)
                if (successor != null) CompletePendingRadioAdvanceLocked(successor, session);
        }
    }
    private async Task HandleCurrentRadioExclusionAsync(CurrentRadioExclusionCommand cmd)
    {
        RadioCurrentExclusionResult result = default;
        TrackInfo? successor = null;
        int session = -1;
        int pauseEpoch = -1;
        bool startPlaying = false;
        try
        {
            // Match the exact click after older actor commands have run. Neither a stale radio
            // round nor an intervening transport can authorize skipping a different current row.
            lock (_playerDispatchLock)
            {
                lock (_queueLock)
                {
                    var ticket = cmd.Ticket;
                    if (!ReferenceEquals(_pendingCurrentRadioExclusion, ticket) ||
                        _lifetimeCts.IsCancellationRequested || !cmd.IsOwnerCurrent() ||
                        !CanExcludeRadioTrack(ticket, _station, ReplaceSequence, _queue, _currentIndex, CurrentTrack,
                            _radioExplicitRejected, _radioTail, _session.Current)) return;
                    int before = CountFutureAutomaticLocked();
                    var item = new RadioExcludedTrack(ticket.Station.StationId, ticket.Track, ticket.TrackId,
                        ticket.Owner, ++_radioExclusionSequence);
                    _radioExplicitRejected.Add(ticket.TrackId, item);
                    FilterDirectionReserveLocked(ticket.Station);
                    var blocked = ScopedRadioExclusionIds(_radioExplicitRejected.Values, _station, ticket.Owner)
                        .ToHashSet(StringComparer.Ordinal);
                    ReplaceExcludedFutureAutomatic(_queue, _currentIndex, _radioTail, ticket.TrackId, _radioReserve,
                        _radioRejected, blocked);
                    string? sealedId = Volatile.Read(ref _sealedFailedTrackId);
                    if (FindRadioExclusionSuccessor(_queue, _currentIndex, _radioTail, blocked, sealedId) < 0 &&
                        _radioReserve.Count > 0)
                    {
                        // Only admit an eligible spare if navigation otherwise has no successor.
                        if (ApplyRadioTail(_queue, _currentIndex, _queueSource, _radioTail, _radioRejected,
                            _radioReserve.Where(track => track.Id != sealedId).ToArray(), append: true, reset: false,
                            blocked, limit: 1))
                            SetRadioReserveLocked(_radioReserve, append: false, _station);
                    }
                    if (TryMoveAfterCurrentRadioExclusion(_queue, ref _currentIndex, _radioTail, blocked, sealedId))
                    {
                        _radioWaitingAfterExclusion = null;
                        successor = _queue[_currentIndex];
                        startPlaying = _playIntent;
                        pauseEpoch = Volatile.Read(ref _pauseEpoch);
                        Interlocked.Increment(ref _radioEpoch);
                        ResetSealedFailedTrack();
                        session = BeginNewSession();
                        _radioPendingAdvance = new(successor, session, ReplaceSequence);
                    }
                    else
                    {
                        // Keep a paused anchor only to admit future radio suggestions. Play/Next
                        // cannot resume or wrap this rejected occurrence while it waits.
                        _radioWaitingAfterExclusion = item;
                        _playIntent = false;
                        Interlocked.Increment(ref _pauseEpoch);
                        Interlocked.Increment(ref _radioEpoch);
                    }
                    result = new(true, Math.Max(RadioPageSize, before));
                    RecalculateQueuePurityLocked();
                    InvalidateQueueSnapshot();
                }
                if (successor == null) _player.Pause();
            }

            RaiseOnUI(_raiseQueueChangedOnUIDelegate);
            if (successor != null)
                await PlayCurrentIndexAsync(session, startPlaying: startPlaying, pauseEpoch: pauseEpoch,
                    startReason: PlayStartReason.AutoNext, previousEndReason: PlayEndReason.UserNext,
                    expectedTrack: successor, expectedReplaceSequence: cmd.Ticket.ReplaceSequence).ConfigureAwait(false);
        }
        finally
        {
            lock (_queueLock)
            {
                if (ReferenceEquals(_pendingCurrentRadioExclusion, cmd.Ticket)) _pendingCurrentRadioExclusion = null;
                if (successor != null) CompletePendingRadioAdvanceLocked(successor, session);
            }
            cmd.Completion.TrySetResult(result);
        }
    }
    private bool IsNavigateStale(NavigateCommand cmd)
    {
        if (cmd.ReplaceSeq != Volatile.Read(ref _queueReplaceSeq))
            return true;

        if (cmd.PauseEpoch >= 0 && cmd.PauseEpoch != Volatile.Read(ref _pauseEpoch))
            return true;

        return !cmd.UserInitiated && ((cmd.Session >= 0 && _session.IsStale(cmd.Session)) || !_playIntent);
    }

    internal static bool ShouldKeepExhaustedRadioAnchor(bool forward, RadioSession? station,
        IReadOnlyList<TrackInfo> queue, int currentIndex, TrackInfo? current) =>
        forward && station?.Owner != null && IsRadioMemoryCurrent(station, queue, currentIndex, current);

    private async Task HandleNavigateAsync(NavigateCommand cmd)
    {
        if (IsNavigateStale(cmd))
            return;

        bool canMove;
        bool queueMutated;

        lock (_queueLock)
        {
            // A deferred auto-transition from the end of a track that the queue has already moved away from is discarded until BeginNewSession:
            // otherwise it will cancel the running next track and skip over it
            if (cmd.EndedTrackId != null &&
                IsStaleTrackEnd(cmd.EndedTrackId, (uint)_currentIndex < (uint)_queue.Count ? _queue[_currentIndex].Id : null))
            {
                return;
            }

            // While a rejected anchor waits for future recommendations, stale Next/end commands
            // cannot wrap/repeat it. A deliberate Previous selects a prior queue item and removes
            // the rejected anchor rather than leaving it as a future automatic row.
            if (_radioWaitingAfterExclusion is { } waiting && IsWaitingRadioExclusionLocked(waiting))
            {
                if (cmd.Forward || !cmd.UserInitiated || _currentIndex <= 0) return;
                _radioTail.Remove(waiting.Track);
                _queue.RemoveAt(_currentIndex--);
                _radioWaitingAfterExclusion = null;
                RecalculateQueuePurityLocked();
                InvalidateQueueSnapshot();
                canMove = true;
                queueMutated = true;
            }
            else
            {
                canMove = cmd.Forward ? TryMoveNext(cmd.UserInitiated) : TryMovePrevious();
                queueMutated = _queueMutatedByNavigation;
            }
        }

        if (queueMutated) RaiseOnUI(_raiseQueueChangedOnUIDelegate);

        bool shouldStartTrack = canMove
            || (!cmd.Forward && _player.State == PlaybackState.Stopped && cmd.UserInitiated && CurrentTrack != null && cmd.StartPlaying);

        if (shouldStartTrack)
        {
            int session;
            lock (_playerDispatchLock)
            {
                if (IsNavigateStale(cmd))
                    return;

                if (cmd.StartPlaying)
                    _playIntent = true;
                session = BeginNewSession();
            }

            PlayEndReason previousEndReason = cmd.Forward
                ? (cmd.UserInitiated ? PlayEndReason.UserNext : PlayEndReason.NaturalEnd)
                : PlayEndReason.UserPrev;

            PlayStartReason nextStartReason = !cmd.Forward
                ? PlayStartReason.Prev
                : (!cmd.UserInitiated && RepeatMode == RepeatMode.One
                    ? PlayStartReason.Repeat
                    : PlayStartReason.AutoNext);

            await PlayCurrentIndexAsync(
                session,
                startPlaying: !canMove || cmd.StartPlaying,
                pauseEpoch: cmd.PauseEpoch,
                startReason: nextStartReason,
                previousEndReason: previousEndReason).ConfigureAwait(false);
            return;
        }

        if (!cmd.Forward && _player.State != PlaybackState.Stopped)
        {
            RecordSeekBackIfApplicable(_player.Position, TimeSpan.Zero);
            Volatile.Write(ref _lastSwitchPositionTicks, 0);
            await _player.SeekAsync(TimeSpan.Zero).ConfigureAwait(false);
        }
        else if (!cmd.UserInitiated)
        {
            lock (_playerDispatchLock)
            {
                if (IsNavigateStale(cmd)) return;
                bool keepRadioAnchor;
                lock (_queueLock)
                    keepRadioAnchor = ShouldKeepExhaustedRadioAnchor(cmd.Forward, _station, _queue, _currentIndex, CurrentTrack);

                // A failed/empty refill must not strand the station without a current anchor:
                // the user can request More or Refresh, then deliberately advance the queue.
                // Keep the stopped transport and source intact; ordinary exhaustion still clears.
                if (keepRadioAnchor) StopCore(clearTrackAndSource: false, preserveQueueSequence: true);
                else Stop();
            }
        }
    }

    #endregion

    #region Playback Core

    /// <summary>
    /// Starts track playback at the current queue index with an optional position and auto-start flag.
    /// </summary>
    /// <param name="session">Playback session identifier.</param>
    /// <param name="seekPosition">Initial playback position when seeking.</param>
    /// <param name="startPlaying">Automatic playback start flag.</param>
    /// <param name="isRetry">Whether this startup is an automatic cache recovery retry.</param>
    /// <param name="pauseEpoch">Pause generation captured when the command was enqueued.</param>
    private Task PlayCurrentIndexAsync(
        int session,
        TimeSpan? seekPosition = null,
        bool startPlaying = true,
        bool isRetry = false,
        int pauseEpoch = -1,
        bool bypassLocalDownload = false,
        PlayStartReason startReason = PlayStartReason.ManualClick,
        PlayEndReason previousEndReason = PlayEndReason.UserSwitch,
        PlaySource source = PlaySource.Unknown,
        string? sourceId = null,
        TrackInfo? expectedTrack = null,
        long? expectedReplaceSequence = null)
    {
        TrackInfo? track;
        RadioStylePlay? stylePlay;
        lock (_queueLock)
        {
            if (_currentIndex < 0 || _currentIndex >= _queue.Count) return Task.CompletedTask;
            track = _queue[_currentIndex];
            if ((expectedTrack != null && !ReferenceEquals(track, expectedTrack)) ||
                (expectedReplaceSequence is { } sequence && sequence != ReplaceSequence)) return Task.CompletedTask;
            stylePlay = _radioStyles.Capture(_station, _queue, _radioTail, track);
            if (source == PlaySource.Unknown && _queueSource.AnalyticsSource != PlaySource.Unknown)
                source = _queueSource.AnalyticsSource;
        }

        if (track == null || IsSealedFailedTrack(track.Id)) return Task.CompletedTask;
        if (_session.IsStale(session)) return Task.CompletedTask;

        // Do not block the actor thread waiting for the previous canceled task:
        // cancellation of the old session was already initiated via CancellationTokenSource in BeginNewSession().
        // The new task starts instantly, while the canceled one completes asynchronously on the ThreadPool.
        var playTask = PlayTrackCoreAsync(
            track,
            session,
            GetSessionToken(),
            seekPosition,
            startPlaying,
            isRetry,
            pauseEpoch,
            bypassLocalDownload,
            startReason,
            previousEndReason,
            source,
            sourceId,
            stylePlay);
        Volatile.Write(ref _activePlayTask, playTask);

        return Task.CompletedTask;
    }

    private static (PlaySource Source, string? SourceId) InferPlaySource(
        QueueSource queueSource,
        string trackId,
        bool wasInQueue)
    {
        if (queueSource.Kind == QueueSourceKind.Playlist)
        {
            return string.Equals(queueSource.Id, LibraryService.LikedPlaylistId, StringComparison.Ordinal)
                ? (PlaySource.Liked, LibraryService.LikedPlaylistId)
                : (PlaySource.Playlist, queueSource.Id);
        }

        if (queueSource.AnalyticsSource != PlaySource.Unknown)
            return (queueSource.AnalyticsSource, null);

        if (trackId.StartsWith("local_", StringComparison.Ordinal))
            return (PlaySource.Local, null);

        return wasInQueue ? (PlaySource.Queue, null) : (PlaySource.Unknown, null);
    }

    internal static PlaybackMedium ResolvePlaybackMedium(IAudioSource? source, StreamSource origin)
    {
        // Only the opened pipeline proves that a personal download or full cache was
        // selected. Availability of a local path says nothing about a requested variant.
        if (source is LocalFileSource local)
            return local.IsCacheBacked ? PlaybackMedium.DiskCache : PlaybackMedium.LocalFile;

        return origin is StreamSource.DiskCacheFull or StreamSource.DiskCachePartial
            ? PlaybackMedium.DiskCache : PlaybackMedium.Network;
    }

    // Queue entries can outlive an account change. A loaded canonical model owns the
    // authoritative user/device settings; never hydrate those fields from a retained row.
    internal static TrackInfo ResolvePlaybackTrackProjection(TrackRegistry registry, TrackInfo queued, TrackInfo? loaded)
    {
        var scope = registry.CaptureOwnerScope();
        var canonical = loaded == null || loaded.HasForeignOwnerScope(scope)
            ? registry.TryGet(queued.Id) : loaded;
        if (canonical == null) return registry.RegisterOrUpdate(queued);
        if (!ReferenceEquals(canonical, queued)) canonical.UpdateDescriptiveMetadata(queued);
        return canonical;
    }

    /// <summary>
    /// Main method for preparing and starting track playback with support for SeekPosition and lazy loading.
    /// </summary>
    private async Task PlayTrackCoreAsync(
       TrackInfo track,
       int session,
       CancellationToken ct,
       TimeSpan? seekPosition = null,
       bool startPlaying = true,
       bool isRetry = false,
       int pauseEpoch = -1,
       bool bypassLocalDownload = false,
       PlayStartReason startReason = PlayStartReason.ManualClick,
       PlayEndReason previousEndReason = PlayEndReason.UserSwitch,
       PlaySource source = PlaySource.Unknown,
       string? sourceId = null,
       RadioStylePlay? stylePlay = null)
    {
        if (_session.IsStaleOrCancelled(session, ct) || IsSealedFailedTrack(track.Id))
            return;

        Log.Debug($"[PlaybackEngine] [PlayTrackCore] Initiating playback for track: {track.Id} | " +
                          $"Session: {session} | StartPlaying: {startPlaying}");

        FlushPendingEqualizerSave();

        bool effectiveStartPlaying;
        lock (_playerDispatchLock)
        {
            if (_session.IsStaleOrCancelled(session, ct) || IsSealedFailedTrack(track.Id))
                return;

            effectiveStartPlaying = startPlaying
                && (pauseEpoch < 0 || pauseEpoch == Volatile.Read(ref _pauseEpoch) || _playIntent);
            _playIntent = effectiveStartPlaying;
            CurrentTrack = track;
            SetManualLoading(true);

            // Keep existing audio alive only on cache recovery retries; re-clicking the active track resets it.
            if (!isRetry)
            {
                EndPlaybackSessionLocked(TrackEndReason.Skipped, previousEndReason);

                StreamInfo = AudioStreamInfo.Empty;
                Volatile.Write(ref _lastSwitchPositionTicks, seekPosition?.Ticks ?? 0);
                _player.Stop();
            }
        }

        if (_session.IsStaleOrCancelled(session, ct) || IsSealedFailedTrack(track.Id))
        {
            if (!_session.IsStale(session))
                SetManualLoading(false);
            return;
        }

        try
        {
            var canonical = await _library.GetTrackAsync(track.Id, ct).ConfigureAwait(false);
            if (_session.IsStaleOrCancelled(session, ct) || IsSealedFailedTrack(track.Id))
                return;

            track = ResolvePlaybackTrackProjection(_trackRegistry, track, canonical);

            if (bypassLocalDownload && (track.IsDownloaded || !string.IsNullOrEmpty(track.LocalPath)))
            {
                track.IsDownloaded = false;
                track.LocalPath = null;
            }

            lock (_playerDispatchLock)
            {
                if (_session.IsStaleOrCancelled(session, ct) || IsSealedFailedTrack(track.Id))
                    return;

                if (!startPlaying || !_playIntent)
                    effectiveStartPlaying = false;

                if (!effectiveStartPlaying && isRetry)
                    TrySyncActivePlaybackSessionLocked(track, session);

                CurrentTrack = track;
                if (!isRetry || effectiveStartPlaying)
                    StreamInfo = AudioStreamInfo.Empty;
            }

            if (!effectiveStartPlaying && isRetry)
            {
                SetManualLoading(false);
                return;
            }

            RaiseOnUI(() =>
            {
                if (_session.IsStale(session))
                    return;

                OnTrackChanged?.Invoke(track);
                OnPositionChanged?.Invoke(TimeSpan.Zero);
            });

            if (!effectiveStartPlaying)
            {
                SetManualLoading(false);
                return;
            }

            ct.ThrowIfCancellationRequested();
            lock (_playerDispatchLock)
            {
                if (_session.IsStaleOrCancelled(session, ct) || IsSealedFailedTrack(track.Id))
                    return;

                Volatile.Write(ref _nTokenWarnedTrackId, null);
                Volatile.Write(ref _nTokenActiveSession, session);
                Volatile.Write(ref _nTokenActiveTrackId, track.Id);
            }

            AudioSourceFactory.PreWarmCdnConnections(
                SharedHttpClient.Instance, _lifetimeCts.Token);

            const int maxStartupAttempts = 3;
            const int maxCdnFailoverAttempts = 3;

            for (int attempt = 1; attempt <= maxStartupAttempts; attempt++)
            {
                try
                {
                    ct.ThrowIfCancellationRequested();

                    var descriptor = await ResolveStreamAsync(track, ct, seekPosition, bypassLocalDownload).ConfigureAwait(false);
                    var effectiveSource = source;
                    var effectiveSourceId = sourceId;
                    if (effectiveSource == PlaySource.Unknown)
                        (effectiveSource, effectiveSourceId) =
                            InferPlaySource(QueueSource, track.Id, wasInQueue: false);

                    if (descriptor.HasPerceptualLufs)
                    {
                        track.SetIntegratedLufs(
                            descriptor.IntegratedLufs,
                            Audio.Normalization.LoudnessSource.YoutubePerceptual);

                        CommitIntegratedLufs(
                            track.Id,
                            descriptor.IntegratedLufs,
                            Audio.Normalization.LoudnessSource.YoutubePerceptual);
                    }

                    Task? playTask;
                    lock (_playerDispatchLock)
                    {
                        if (_session.IsStaleOrCancelled(session, ct) || IsSealedFailedTrack(track.Id))
                            return;

                        if (!_playIntent)
                        {
                            if (isRetry)
                                TrySyncActivePlaybackSessionLocked(track, session);

                            Log.Debug($"[PlaybackEngine] PlayTrackCore paused before pipeline start: {track.Id}");
                            return;
                        }

                        Log.Info($"[PlaybackEngine] PlayTrackCore resolved -> {descriptor}");
                        playTask = _player.PlayAsync(descriptor, ct, seekPosition: seekPosition);
                    }

                    try
                    {
                        await playTask.ConfigureAwait(false);
                    }
                    catch (Exception ex)
                        when (ex is not OperationCanceledException
                              && ex is not CacheInvalidatedException
                              && ex is not InvalidDataException
                              && TryExtractCdnException(ex) is null
                              && !_session.IsStaleOrCancelled(session, ct))
                    {
                        // AudioPlayer.HandlePlayAsync already published this failure via Events.ErrorOccurred.
                        if (ex is not AudioDeviceException)
                            AbortCurrentTrackPlaybackAfterFatalError(track.Id);
                        return;
                    }

                    lock (_playerDispatchLock)
                    {
                        if (_session.IsStaleOrCancelled(session, ct)) return;
                        var playbackMedium = ResolvePlaybackMedium(_player.GetActivePipeline()?.Source, descriptor.Origin);
                        if (!(isRetry && TrySyncActivePlaybackSessionLocked(
                                track, session, resumeClockIfPlaying: true, updatedMedium: playbackMedium))
                            && _playIntent)
                        {
                            BeginPlaybackSessionLocked(
                                track,
                                session,
                                isPlayingNow: _player.State == PlaybackState.Playing,
                                startReason: startReason,
                                previousEndReason: previousEndReason,
                                source: effectiveSource,
                                sourceId: effectiveSourceId,
                                medium: playbackMedium,
                                stylePlay: stylePlay);
                        }
                    }

                    PreWarmNextTracksInQueue(
                        CurrentQueueIndex,
                        SharedHttpClient.Instance,
                        _lifetimeCts.Token,
                        session);
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested || _session.IsStale(session))
                {
                    // User switched track — exit instantly without retries
                    throw;
                }
                catch (Exception ex)
                    when (TryExtractCdnException(ex) is { } cdnEx
                          && attempt < maxCdnFailoverAttempts
                          && !_session.IsStaleOrCancelled(session, ct))
                {
                    Log.Warn($"[PlaybackEngine] CDN unavailable: host={cdnEx.Host}, " +
                             $"attempt={attempt}/{maxCdnFailoverAttempts}. " +
                             "Blacklisting host and forcing manifest refresh.");

                    AudioSourceFactory.CdnBlacklist.MarkBlocked(cdnEx.Host);
                    _youtube.InvalidateMemoryCache(track.Id);
                    SessionCacheStore.Invalidate(track.Id);

                    _player.Stop();
                    if (!await ct.DelayNoThrowAsync(300, continueOnCapturedContext: false).ConfigureAwait(false))
                        return;
                }
                catch (OperationCanceledException ex)
                    when (!_session.IsStaleOrCancelled(session, ct) && attempt < maxStartupAttempts)
                {
                    Log.Warn($"[PlaybackEngine] Transient internal timeout during track startup " +
                             $"(attempt {attempt}/{maxStartupAttempts}): {ex.Message}");
                    _player.Stop();
                    if (!await ct.DelayNoThrowAsync(150, continueOnCapturedContext: false).ConfigureAwait(false))
                        return;
                }
            }

            ApplyGainToPipeline();
            ApplyLifecycleSourceSuspendPolicy();
        }
        catch (OperationCanceledException ex)
        {
            if (!_session.IsStaleOrCancelled(session, ct))
            {
                Log.Warn($"[PlaybackEngine] Playback startup aborted: {ex.Message}");
                lock (_playerDispatchLock)
                {
                    EndPlaybackSessionLocked(TrackEndReason.Error, PlayEndReason.Error);
                    _playIntent = false;
                    Interlocked.Increment(ref _pauseEpoch);
                    _player.Stop();
                }
                RaiseError(ex, session, track.Id);
            }
        }
        catch (Exception) when (_session.IsStaleOrCancelled(session, ct)) { }
        catch (CacheInvalidatedException)
        {
            // Routed and deduplicated via AudioPlayer.Events.ErrorOccurred -> HandleCacheInvalidated.
        }
        catch (InvalidDataException) when (_player.GetActivePipeline()?.Source is Audio.Sources.LocalFileSource { IsCacheBacked: false })
        {
            // Routed and deduplicated via AudioPlayer.Events.ErrorOccurred -> HandleCorruptedLocalDownload.
        }
        catch (Exception ex)
        {
            AbortCurrentTrackPlaybackAfterFatalError(track.Id);
            RaiseError(ex, session, track.Id);
        }
        finally
        {
            if (!_session.IsStale(session))
                SetManualLoading(false);

            lock (_playerDispatchLock)
            {
                if (Volatile.Read(ref _nTokenActiveSession) == session)
                {
                    Volatile.Write(ref _nTokenActiveTrackId, null);
                    Volatile.Write(ref _nTokenActiveSession, 0);
                }
            }
        }
    }

    #endregion

    #region Player Event Handlers

    /// <summary>
    /// Subscribes to low-level player events (<see cref="AudioPlayer"/>).
    /// </summary>
    private void SubscribeToPlayerEvents()
    {
        _player.Events.PositionChanged += _positionChangedHandler;
        _player.Events.StateChanged += HandlePlayerStateChanged;
        _player.Events.TrackEndedWithId += HandlePlayerTrackEnded;
        _player.Events.TrackFastReplayed += HandlePlayerTrackFastReplayed;
        _player.Events.StreamInfoChanged += HandleStreamInfoChanged;
        _player.Events.BufferStateChanged += _bufferStateChangedHandler;
        _player.Events.SeekCompleted += _seekCompletedHandler;
        _player.Events.DeviceLost += _deviceLostHandler;
        _player.Events.DeviceRestored += _deviceRestoredHandler;

        _player.Events.ErrorOccurred += err =>
        {
            if (CancellationHelper.IsUserCancellation(err.Exception)) return;

            var ex = err.Exception;
            if (ex is AudioDeviceException)
            {
                RaiseError(new AudioDeviceException(err.Message, ex?.InnerException));
            }
            else if (ex is CacheInvalidatedException cacheEx)
            {
                HandleCacheInvalidated(cacheEx);
            }
            else if (ex is InvalidDataException
                     && _player.GetActivePipeline()?.Source is Audio.Sources.LocalFileSource { IsCacheBacked: false }
                     && HandleCorruptedLocalDownload(ex))
            {
                return;
            }
            else
            {
                RaiseError(new AudioException(err.Message, ex));
            }
        };
    }

    private void HandlePlayerStateChanged(PlaybackState state)
    {
        QueueSource? snapshotSource = state == PlaybackState.Playing ? QueueSource : null;

        // Ignore delayed Paused events from an evicted/stopped track while a new track is preparing.
        lock (_playerDispatchLock)
        {
            if (state == PlaybackState.Playing)
            {
                _playIntent = true;
                if (_activePlaybackTrack is { } activeTrack)
                {
                    CaptureBestTotalDurationLocked(activeTrack);
                    HandleResumeOrStartClockLocked();
                }
                else if (Volatile.Read(ref _manualLoadingFlag) == 0 && CurrentTrack is { } currentTrack)
                {
                    var (inferredSource, inferredSourceId) = snapshotSource != null
                        ? InferPlaySource(snapshotSource, currentTrack.Id, wasInQueue: false)
                        : (PlaySource.Unknown, null);

                    BeginPlaybackSessionLocked(
                        currentTrack,
                        _session.Current,
                        isPlayingNow: true,
                        startReason: PlayStartReason.Restored,
                        previousEndReason: PlayEndReason.UserSwitch,
                        source: inferredSource,
                        sourceId: inferredSourceId);
                }
            }
            else
            {
                if (_activePlaybackTrack != null)
                {
                    AccumulatePlayingTimeLocked();
                    if (state == PlaybackState.Paused
                        && _activePlaybackStartedAtUnixMs > 0
                        && _activePlaybackPausedSinceTick == 0)
                    {
                        _activePlaybackPausedSinceTick = Environment.TickCount64;
                    }
                }

                if (state == PlaybackState.Paused
                    && Volatile.Read(ref _manualLoadingFlag) == 0
                    && _player.GetActivePipeline()?.IsDeviceLost != true)
                {
                    _playIntent = false;
                }
            }
        }

        ApplyLifecycleSourceSuspendPolicy();
        RaiseOnUI(_raiseStateChangedOnUIDelegate);
    }

    /// <summary>
    /// Handler for natural track completion.
    /// Routed via typed command to preserve actor invariant.
    /// </summary>
    private void HandlePlayerTrackEnded(string? trackId)
    {
        string? endedTrackId;
        long replaceSeq;
        int currentSession;
        int pauseEpoch;

        lock (_playerDispatchLock)
        {
            if (_player.State == PlaybackState.Loading || Volatile.Read(ref _manualLoadingFlag) != 0)
                return;

            var expectedTrackId = _activePlaybackTrack?.Id ?? CurrentTrack?.Id;
            if (!string.IsNullOrEmpty(trackId)
                && !string.IsNullOrEmpty(expectedTrackId)
                && !string.Equals(expectedTrackId, trackId, StringComparison.Ordinal))
            {
                return;
            }

            currentSession = _session.Current;
            if (_activePlaybackTrack != null && _activePlaybackEngineSession != currentSession)
                return;

            endedTrackId = trackId ?? expectedTrackId;
            replaceSeq = Volatile.Read(ref _queueReplaceSeq);
            pauseEpoch = Volatile.Read(ref _pauseEpoch);

            EndPlaybackSessionLocked(TrackEndReason.Completed, PlayEndReason.NaturalEnd);
        }

        EnqueueCommand(new NavigateCommand(
            Forward: true,
            UserInitiated: false,
            EndedTrackId: endedTrackId,
            ReplaceSeq: replaceSeq,
            Session: currentSession,
            PauseEpoch: pauseEpoch));
    }

    private void HandlePlayerTrackFastReplayed(string? trackId, bool restartedPlaying)
    {
        lock (_playerDispatchLock)
        {
            if (_player.State == PlaybackState.Loading || Volatile.Read(ref _manualLoadingFlag) != 0)
                return;

            if (_activePlaybackTrack is not { } activeTrack)
                return;

            if (!string.IsNullOrEmpty(trackId)
                && !string.Equals(activeTrack.Id, trackId, StringComparison.Ordinal))
            {
                return;
            }

            int currentSession = _session.Current;
            if (_activePlaybackEngineSession != currentSession)
                return;

            var prevSource = _activePlaybackSource;
            var prevSourceId = _activePlaybackSourceId;
            var prevMedium = _activePlaybackMedium;
            var stylePlay = _activeStylePlay;

            EndPlaybackSessionLocked(TrackEndReason.Completed, PlayEndReason.NaturalEnd);

            if (restartedPlaying)
            {
                BeginPlaybackSessionLocked(
                    activeTrack,
                    currentSession,
                    isPlayingNow: _player.State == PlaybackState.Playing,
                    startReason: PlayStartReason.Repeat,
                    previousEndReason: PlayEndReason.NaturalEnd,
                    source: prevSource,
                    sourceId: prevSourceId,
                    medium: prevMedium,
                    stylePlay: stylePlay);
            }
        }
    }

    private void HandleStreamInfoChanged(AudioStreamInfo info)
    {
        if (info.IsValid && info.DurationMs > 0)
        {
            lock (_playerDispatchLock)
            {
                if (_activePlaybackTrack != null
                    && (string.IsNullOrEmpty(info.TrackId)
                        || string.Equals(_activePlaybackTrack.Id, info.TrackId, StringComparison.Ordinal)))
                {
                    _activePlaybackTotalDuration = TimeSpan.FromMilliseconds(info.DurationMs);
                }
            }
        }

        RaiseOnUI(() => { StreamInfo = info; OnStreamInfoChanged?.Invoke(info); });
    }

    #endregion
}
