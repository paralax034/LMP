using LMP.Core.Youtube.Music;

namespace LMP.Core.Playback;

public sealed record RadioExcludedTrack(Guid StationId, TrackInfo Track, string TrackId, RadioOwnerContext Owner, long Sequence);

public sealed record RadioExclusionTicket(RadioSession Station, TrackInfo Track, string TrackId, long ReplaceSequence, RadioOwnerContext Owner,
    bool WasCurrent = false, int PlaybackSession = -1);

public sealed record RadioAnchor(TrackInfo SeedTrack, string Title, string DirectionKey,
    string? LocalPlaylistId = null, string? YoutubePlaylistId = null)
{
    public string SeedVideoId => SeedTrack.GetRawId();

    public string BasePlaylistId => string.IsNullOrEmpty(YoutubePlaylistId)
        ? YtmRadioPlaylistIdBuilder.TrackMixPrefix + SeedVideoId
        : YtmRadioPlaylistIdBuilder.PlaylistMixPrefix + YoutubePlaylistId;

    internal static bool IsUsableSeed(TrackInfo? track) => track != null && IsUsableSeedId(track.Id);

    internal static bool IsUsableSeedId(string id) =>
        id.StartsWith(Youtube.Utils.YoutubeIdHelper.VideoIdPrefix, StringComparison.Ordinal) &&
        !id.StartsWith(Youtube.Utils.YoutubeIdHelper.PlaylistIdPrefix, StringComparison.Ordinal) &&
        Youtube.Videos.VideoId.IsValid(Youtube.Utils.YoutubeIdHelper.ExtractRawIdSpan(id));

    public static RadioAnchor ForTrack(TrackInfo track) => new(track, track.Title, track.Id);
}

public sealed record RadioSession(RadioAnchor Anchor)
{
    internal const int MaxAutoReseedsPerStation = 24;

    public IReadOnlyList<YtmRadioChip> ServerChips { get; init; } = [];
    public IReadOnlyList<YtmFilterToken> ActiveFilters { get; init; } = [];
    public string ActivePlaylistId { get; init; } = string.Empty;
    public string? ContinuationToken { get; init; }
    public IReadOnlyList<string> UsedReseedVideoIds { get; init; } = [];
    // An unaccepted provider response is not evidence of exhaustion. Only a foreground
    // More/Retry may revisit this already-counted seed; automatic refills stay bounded.
    internal string? PendingFailedReseed { get; init; }

    internal RadioSession? WithRadioPage(YtmRadioPage page, bool isContinuation = false)
    {
        if (page.IsFallbackQueue || (!isContinuation &&
            !YtmRadioPlaylistIdBuilder.MatchesResolvedFilters(ActivePlaylistId, page.ResolvedPlaylistId))) return null;

        return this with
        {
            ServerChips = page.Chips.Any(static chip => !chip.IsDefaultAll) ? page.Chips.ToArray() : ServerChips,
            // A response cannot advance to the cursor it just consumed.
            ContinuationToken = isContinuation && page.ContinuationToken == ContinuationToken ? null : page.ContinuationToken
        };
    }
    // A failed reseed contributes its attempted ID, never its unvalidated playlist/cursor.
    internal RadioSession ObserveReseedAttempt(RadioSession attempted, RadioSession? validatedResponse,
        string? attemptedSeed = null)
    {
        var next = validatedResponse ?? this with { UsedReseedVideoIds = attempted.UsedReseedVideoIds };
        return next with
        {
            PendingFailedReseed = validatedResponse == null && attemptedSeed != null ? attemptedSeed :
                attemptedSeed == PendingFailedReseed ? null : PendingFailedReseed
        };
    }

    public Guid StationId { get; init; } = Guid.NewGuid();
    // Bound once when an explicit start is prepared; all edits and rounds retain this immutable owner.
    public RadioOwnerContext? Owner { get; init; }
    public string Title => Anchor.Title;
}

// Only count items admitted from this page, excluding retained automatic rows and reserve.
internal sealed class RadioAdmission
{
    internal int Count;
    internal bool AllDuplicates;
}

public enum RadioWork { Idle, Starting, Editing, Refreshing, Adding, Background, Empty, Failed, Interrupted }


internal enum RadioTailUpdateResult { Applied, CursorAdvanced, Empty, Stale }


/// <summary>
/// Identifies the origin of the active playback queue.
/// </summary>
public enum QueueSourceKind : byte
{
    /// <summary>Queue was assembled manually, from search/home, or detached from its original playlist.</summary>
    Manual = 0,

    /// <summary>Queue is bound to a specific library or system playlist.</summary>
    Playlist = 1
}

/// <summary>
/// Immutable snapshot of the active queue origin, track composition, and generation counter.
/// Mutated exclusively under <see cref="PlaybackEngine._queueLock"/> alongside the queue itself.
/// </summary>
public sealed class QueueSource
{
    private readonly HashSet<string> _snapshotSet;

    /// <summary>Singleton initial manual source at generation 0.</summary>
    public static readonly QueueSource EmptyManual = new(
        QueueSourceKind.Manual,
        id: null,
        name: null,
        orderedIds: [],
        snapshotSet: new HashSet<string>(StringComparer.Ordinal),
        generation: 0);

    /// <summary>Origin kind of the queue.</summary>
    public QueueSourceKind Kind { get; }

    /// <summary>Source playlist identifier, or <see langword="null"/> when <see cref="Kind"/> is <see cref="QueueSourceKind.Manual"/>.</summary>
    public string? Id { get; }

    /// <summary>Display name of the source playlist, or <see langword="null"/> when manual.</summary>
    public string? Name { get; }

    /// <summary>Ordered track identifiers in the source snapshot.</summary>
    public IReadOnlyList<string> OrderedIds { get; }

    /// <summary>Monotonically increasing generation counter incremented on every source transition.</summary>
    public int Generation { get; }

    /// <summary>Listening analytics provenance of a manually built queue.</summary>
    internal PlaySource AnalyticsSource { get; }

    internal TrackRegistry.OwnerScope? PlaylistOwner { get; }

    /// <summary>Number of unique tracks in the source snapshot.</summary>
    public int SnapshotCount => _snapshotSet.Count;

    private QueueSource(
        QueueSourceKind kind,
        string? id,
        string? name,
        IReadOnlyList<string> orderedIds,
        HashSet<string> snapshotSet,
        int generation,
        PlaySource analyticsSource = PlaySource.Unknown, TrackRegistry.OwnerScope? playlistOwner = null)
    {
        Kind = kind;
        Id = id;
        Name = name;
        OrderedIds = orderedIds;
        _snapshotSet = snapshotSet;
        Generation = generation;
        AnalyticsSource = analyticsSource;
        PlaylistOwner = playlistOwner;
    }

    /// <summary>
    /// Checks in O(1) whether the specified track identifier belongs to the source snapshot.
    /// </summary>
    public bool ContainsTrack(string trackId) => _snapshotSet.Contains(trackId);

    /// <summary>
    /// Creates a manual queue source with the specified generation.
    /// </summary>
    public static QueueSource CreateManual(int generation, PlaySource analyticsSource = PlaySource.Unknown) =>
        new(QueueSourceKind.Manual, id: null, name: null, orderedIds: [],
            new HashSet<string>(StringComparer.Ordinal), generation, analyticsSource);

    /// <summary>
    /// Creates a playlist queue source with a deduplicated snapshot of track identifiers.
    /// </summary>
    public static QueueSource CreatePlaylist(
        string playlistId,
        string? name,
        IReadOnlyList<string> trackIds,
        int generation) => CreatePlaylist(playlistId, name, trackIds, generation, null);

    internal static QueueSource CreatePlaylist(
        string playlistId,
        string? name,
        IReadOnlyList<string> trackIds,
        int generation,
        TrackRegistry.OwnerScope? playlistOwner)
    {
        var set = new HashSet<string>(trackIds.Count, StringComparer.Ordinal);
        var ordered = new List<string>(trackIds.Count);
        for (int i = 0; i < trackIds.Count; i++)
        {
            string id = trackIds[i];
            if (!string.IsNullOrEmpty(id) && set.Add(id))
                ordered.Add(id);
        }

        return new QueueSource(QueueSourceKind.Playlist, playlistId, name, ordered, set, generation, playlistOwner: playlistOwner);
    }

    /// <summary>
    /// Returns a new <see cref="QueueSource"/> of the same generation with an updated track composition snapshot and optional name.
    /// </summary>
    internal QueueSource WithUpdatedSnapshot(IReadOnlyList<string> newTrackIds, string? newName = null) =>
        CreatePlaylist(Id ?? string.Empty, newName ?? Name, newTrackIds, Generation, PlaylistOwner);

    /// <summary>
    /// Returns a new <see cref="QueueSource"/> of the same generation and snapshot with an updated display name.
    /// </summary>
    internal QueueSource WithName(string? newName) =>
        new(Kind, Id, newName, OrderedIds, _snapshotSet, Generation, AnalyticsSource, PlaylistOwner);
}

/// <summary>
/// Result of applying a live playlist diff to the playback queue.
/// </summary>
public readonly record struct PlaylistDiffOutcome(
    bool Applied,
    bool QueueMutated,
    bool SourceChanged,
    bool RemovedCurrent,
    bool CanMoveNext,
    bool IsQueuePure);

public sealed partial class PlaybackEngine
{
    #region Queue State

    private readonly List<TrackInfo> _queue = new(64);
    private IReadOnlyList<TrackInfo>? _queueSnapshot;
    private int _currentIndex = -1;
    private bool _queueMutatedByNavigation;
    private QueueSource _queueSource = QueueSource.EmptyManual;
    private int _queueSourceGeneration;
    private bool _isQueuePure;

    // Membership only. The transport queue remains the sole ordered list.
    internal const int RadioPageSize = 20;
    internal const int RadioReserveLimit = 60;
    private readonly HashSet<TrackInfo> _radioTail = new(ReferenceEqualityComparer.Instance);
    // Not a second queue: bounded, unplayed candidate metadata from the last successful round.
    // Lives only with the committed station under the queue lock.
    private readonly List<TrackInfo> _radioReserve = new(RadioReserveLimit);
    private RadioDirectionSnapshot? _radioDirectionMemory;
    private RadioSession? _station;
    private readonly RadioStyleAttribution _radioStyles = new();

    private void CommitRadioStylesLocked(bool futureFullyReissued, string? retainedCurrentId = null)
    {
        var state = _auth.State;
        _radioStyles.Commit(_station, _trackRegistry.CaptureOwnerScope(), state.ActiveGaiaId,
            state.IsAuthenticated, futureFullyReissued, retainedCurrentId);
    }

    internal bool IsStyleOwnerCurrent(RadioStyleSelection selection)
    {
        var state = _auth.State;
        var ledger = selection.Ledger;
        return ledger.Owner.IsAuthenticated == state.IsAuthenticated &&
            RadioDirectionStore.CanUseOwner(ledger.Owner, state.ActiveGaiaId) && _trackRegistry.IsOwnerScopeCurrent(ledger.Scope);
    }

    internal bool IsStylePlayAdmitted(RadioStylePlay play)
    {
        lock (_queueLock)
            return _radioStyles.StillAdmitted(play, _station, _queue, _radioTail) && IsStyleOwnerCurrent(play.Selection);
    }

    private string? _radioTitle => _station?.Title;
    internal RadioSession? Station { get { lock (_queueLock) return _station; } }

    // Queue replacement publishes the station before PlayTrackCoreAsync updates CurrentTrack.
    // Capture a coherent identity at one queue-lock observation; a mismatched track is not station evidence.
    internal (RadioSession? Station, TrackInfo? Current) CaptureRadioRefillContext()
    {
        lock (_queueLock)
        {
            var station = _station;
            var current = CurrentTrack; // Volatile read; queue membership and station cannot change under this lock.
            return (station, IsRadioMemoryCurrent(station, _queue, _currentIndex, current) ? current : null);
        }
    }

    internal static bool IsRadioMemoryCurrent(RadioSession? station, IReadOnlyList<TrackInfo> queue, int currentIndex,
        TrackInfo? current) =>
        station != null && current != null && (uint)currentIndex < (uint)queue.Count &&
        queue[currentIndex].Id == current.Id;
    private long _radioEpoch;
    private readonly HashSet<string> _radioRejected = new(StringComparer.Ordinal);
    // Explicit feedback is distinct from ordinary RemoveFromQueue suppression, so undo cannot undo a deletion.
    private readonly Dictionary<string, RadioExcludedTrack> _radioExplicitRejected = new(StringComparer.Ordinal);
    private long _radioExclusionSequence;
    private RadioExclusionTicket? _pendingCurrentRadioExclusion;
    private RadioExcludedTrack? _radioWaitingAfterExclusion;
    private sealed record RadioPendingAdvance(TrackInfo Track, int Session, long ReplaceSequence);
    private RadioPendingAdvance? _radioPendingAdvance;
    private WaitingRadioAdvanceCommand? _pendingWaitingRadioAdvance;

    internal readonly record struct RadioCurrentExclusionResult(bool Accepted, int RefillTarget);

    internal (RadioSession? Station, IReadOnlyList<RadioExcludedTrack> Exclusions) CaptureRadioFeedback(RadioOwnerContext owner)
    {
        lock (_queueLock)
        {
            var station = _station;
            if (station == null || station.Owner != owner) return (station, []);
            return (station, _radioExplicitRejected.Values
                .Where(item => item.StationId == station.StationId && item.Owner == owner)
                .OrderByDescending(item => item.Sequence).ToArray());
        }
    }

    internal IReadOnlyList<RadioExcludedTrack> RadioExclusions(RadioOwnerContext owner) =>
        CaptureRadioFeedback(owner).Exclusions;

    internal bool IsRadioExcluded(Guid stationId, RadioOwnerContext owner, string trackId)
    {
        lock (_queueLock)
            return _station is { } station && station.StationId == stationId && station.Owner == owner &&
                _radioExplicitRejected.TryGetValue(trackId, out var item) &&
                item.Owner == owner;
    }

    internal static bool IsExplicitTrackSource(RadioSession? station, string trackId) =>
        station?.Anchor is { LocalPlaylistId: null } anchor && anchor.SeedTrack.Id == trackId;

    internal static bool CanExcludeRadioTrack(RadioExclusionTicket ticket, RadioSession? station, long sequence,
        IReadOnlyList<TrackInfo> queue, int currentIndex, TrackInfo? current,
        IReadOnlyDictionary<string, RadioExcludedTrack> rejected, HashSet<TrackInfo>? automatic = null,
        int playbackSession = -1, bool requireAutomatic = false)
    {
        if (!ReferenceEquals(ticket.Station, station) || station?.Owner != ticket.Owner || ticket.ReplaceSequence != sequence ||
            !IsRadioMemoryCurrent(station, queue, currentIndex, current) || ticket.TrackId != ticket.Track.Id ||
            IsExplicitTrackSource(station, ticket.TrackId) || rejected.ContainsKey(ticket.TrackId) ||
            (requireAutomatic && automatic?.Contains(ticket.Track) != true) ||
            !queue.Any(track => ReferenceEquals(track, ticket.Track))) return false;
        bool targetsCurrent = ReferenceEquals(queue[currentIndex], ticket.Track);
        if (targetsCurrent != ticket.WasCurrent) return false;
        // A ticket captured for a future row must never turn into a transport operation after navigation.
        // For current audio, the exact automatic occurrence and playback generation must both match.
        return !targetsCurrent || (ticket.PlaybackSession == playbackSession &&
            automatic?.Contains(ticket.Track) == true &&
            queue.Count(track => track.Id == ticket.TrackId) == 1);
    }

    internal static RadioExclusionTicket? CreateRadioExclusionTicket(RadioSession? station, RadioSession? expectedStation,
        long sequence, RadioOwnerContext owner, IReadOnlyList<TrackInfo> queue, int currentIndex, TrackInfo? current,
        IReadOnlyDictionary<string, RadioExcludedTrack> rejected, string trackId, HashSet<TrackInfo>? automatic = null,
        int playbackSession = -1, bool requireAutomatic = false)
    {
        if (station == null || !ReferenceEquals(station, expectedStation) || station.Owner != owner) return null;
        // A virtual row may display the canonical registry instance rather than the raw queue object.
        // An ambiguous duplicate of the current id cannot authorize changing the transport.
        if (current?.Id == trackId && queue.Count(track => track.Id == trackId) != 1) return null;
        var actual = queue.FirstOrDefault(track => track.Id == trackId);
        if (actual == null) return null;
        bool wasCurrent = (uint)currentIndex < (uint)queue.Count && ReferenceEquals(queue[currentIndex], actual);
        var ticket = new RadioExclusionTicket(station, actual, trackId, sequence, owner, wasCurrent,
            wasCurrent ? playbackSession : -1);
        return CanExcludeRadioTrack(ticket, station, sequence, queue, currentIndex, current, rejected, automatic,
            playbackSession, requireAutomatic) ? ticket : null;
    }

    internal RadioTuneTarget? CaptureTuneTarget(PlaybackController.RadioIntent intent, TrackInfo displayed,
        bool playingOnly, TrackRegistry.OwnerScope? scope, bool external)
    {
        lock (_queueLock)
        {
            if (!ReferenceEquals(intent.CommittedStation, _station) || _station == null ||
                intent.Owner != _station.Owner || !RadioAnchor.IsUsableSeed(displayed) ||
                _radioExplicitRejected.ContainsKey(displayed.Id)) return null;
            var row = external ? displayed : RadioTuneTarget.ResolveOccurrence(displayed, _queue);
            if (row == null) return null;
            var target = new RadioTuneTarget(intent, row, row.Id, ReplaceSequence, playingOnly ? _session.Current : null)
                { OwnerScope = scope, IsExternal = external };
            return IsTuneTargetLiveLocked(target) ? target : null;
        }
    }

    internal bool IsTuneTargetLive(RadioTuneTarget target)
    {
        lock (_queueLock) return IsTuneTargetLiveLocked(target);
    }

    private bool IsTuneTargetLiveLocked(RadioTuneTarget target) =>
        !_radioExplicitRejected.ContainsKey(target.TrackId) &&
        target.IsLive(_station, ReplaceSequence, _queue, _currentIndex, CurrentTrack?.Id, _session.Current);

    internal RadioExclusionTicket? CaptureRadioExclusion(TrackInfo track, RadioSession expectedStation, RadioOwnerContext owner,
        bool requireAutomatic = false)
    {
        lock (_queueLock)
        {
            if (_pendingCurrentRadioExclusion is { } pending && pending.TrackId == track.Id &&
                pending.Station.StationId == expectedStation.StationId && pending.Owner == owner) return null;
            return CreateRadioExclusionTicket(_station, expectedStation, ReplaceSequence, owner, _queue, _currentIndex,
                CurrentTrack, _radioExplicitRejected, track.Id, _radioTail, _session.Current, requireAutomatic);
        }
    }

    // Only a forward, existing queue position can advance on negative feedback; never wrap or repeat.
    internal static int FindRadioExclusionSuccessor(IReadOnlyList<TrackInfo> queue, int currentIndex,
        HashSet<TrackInfo> automatic, IReadOnlySet<string> rejected, string? sealedId)
    {
        if ((uint)currentIndex >= (uint)queue.Count) return -1;
        string currentId = queue[currentIndex].Id;
        for (int i = currentIndex + 1; i < queue.Count; i++)
        {
            var track = queue[i];
            if (track.Id == currentId || track.Id == sealedId ||
                (automatic.Contains(track) && rejected.Contains(track.Id))) continue;
            return i;
        }
        return -1;
    }

    internal static void ReplaceRadioQueueOccurrence(List<TrackInfo> queue, int index, HashSet<TrackInfo> automatic,
        TrackInfo replacement)
    {
        if (automatic.Remove(queue[index])) automatic.Add(replacement);
        queue[index] = replacement;
    }
    internal static bool TryMoveAfterCurrentRadioExclusion(List<TrackInfo> queue, ref int currentIndex,
        HashSet<TrackInfo> automatic, IReadOnlySet<string> rejected, string? sealedId)
    {
        int successor = FindRadioExclusionSuccessor(queue, currentIndex, automatic, rejected, sealedId);
        if (successor < 0) return false;
        automatic.Remove(queue[currentIndex]);
        queue.RemoveAt(currentIndex);
        currentIndex = successor - 1;
        return true;
    }
    // Only future automatic positions are removed; the current/played/manual queue positions and player are untouched.
    internal static bool RemoveExcludedFutureAutomatic(List<TrackInfo> queue, int currentIndex,
        HashSet<TrackInfo> automatic, string trackId) =>
        ReplaceExcludedFutureAutomatic(queue, currentIndex, automatic, trackId, [], [], []) != 0;

    // Fill an excluded automatic slot in place when an eligible spare exists. Never move a manual
    // entry or the current track to make room. Invalid spares cannot re-enter through this path.
    internal static int ReplaceExcludedFutureAutomatic(List<TrackInfo> queue, int currentIndex,
        HashSet<TrackInfo> automatic, string trackId, List<TrackInfo> reserve,
        IEnumerable<string> ordinaryRejected, IEnumerable<string> explicitRejected)
    {
        var blocked = new HashSet<string>(queue.Select(track => track.Id), StringComparer.Ordinal);
        blocked.UnionWith(ordinaryRejected);
        blocked.UnionWith(explicitRejected);
        blocked.Add(trackId);
        int changed = 0;
        for (int i = currentIndex + 1; i < queue.Count; i++)
        {
            var track = queue[i];
            if (track.Id != trackId || !automatic.Remove(track)) continue;
            int candidateIndex = reserve.FindIndex(item => !blocked.Contains(item.Id) &&
                !string.IsNullOrWhiteSpace(item.Title));
            if (candidateIndex >= 0)
            {
                var replacement = reserve[candidateIndex];
                reserve.RemoveAt(candidateIndex);
                blocked.Add(replacement.Id);
                queue[i] = replacement;
                automatic.Add(replacement);
            }
            else
            {
                queue.RemoveAt(i);
                i--;
            }
            changed++;
        }
        return changed;
    }

    internal static int GetFeedbackRefillTarget(int before, int after)
    {
        int target = Math.Max(before, RadioPageSize);
        return after < target ? target : 0;
    }
    private int CountFutureAutomaticLocked() =>
        _queue.Skip(_currentIndex + 1).Count(_radioTail.Contains);

    internal int CountFutureRadioSuggestions(RadioSession station, long sequence, RadioOwnerContext owner)
    {
        lock (_queueLock)
            return ReferenceEquals(station, _station) && sequence == ReplaceSequence && station.Owner == owner
                ? CountFutureAutomaticLocked() : 0;
    }

    // Hidden fallback candidates are selected only from the actual station queue, never from a
    // separate library/history lookup. The accepted automatic rows remain ordinary queue rows.
    private static bool DirectionBlockedLocked(RadioSession station, string id, RadioDirectionSnapshot? memory) =>
        memory?.Blocks(station.Anchor.DirectionKey, id) == true;
    private void FilterDirectionReserveLocked(RadioSession station)
    {
        if (_radioDirectionMemory is { Entries.Count: > 0 } memory)
            _radioReserve.RemoveAll(track => DirectionBlockedLocked(station, track.Id, memory));
    }
    internal void UpdateDirectionMemory(RadioOwnerContext owner, RadioDirectionSnapshot memory, Func<bool> isScopeCurrent)
    {
        lock (_queueLock)
        {
            if (_station is not { } station || station.Owner != owner || !isScopeCurrent()) return;
            _radioDirectionMemory = memory;
            FilterDirectionReserveLocked(station);
        }
    }
    internal bool TryFillRadioFromReserve(RadioSession station, long sequence, RadioOwnerContext owner, int target,
        Func<bool> isOwnerCurrent)
    {
        lock (_queueLock)
        {
            if (!ReferenceEquals(station, _station) || station.Owner != owner || sequence != ReplaceSequence ||
                !isOwnerCurrent() || !IsRadioMemoryCurrent(station, _queue, _currentIndex, CurrentTrack) ||
                _radioReserve.Count == 0) return false;
            FilterDirectionReserveLocked(station);
            int limit = Math.Clamp(target - CountFutureAutomaticLocked(), 0, RadioPageSize);
            if (!ApplyRadioTail(_queue, _currentIndex, _queueSource, _radioTail, _radioRejected, _radioReserve,
                    append: true, reset: false, ScopedRadioExclusionIds(_radioExplicitRejected.Values, _station, owner), limit))
                return false;
            SetRadioReserveLocked(_radioReserve, append: false, station);
            RecalculateQueuePurityLocked();
            InvalidateQueueSnapshot();
        }
        RaiseOnUI(_raiseQueueChangedOnUIDelegate);
        return true;
    }

    internal bool TryExcludeRadioTrack(RadioExclusionTicket ticket, Func<bool> isOwnerCurrent, out int refillTarget, bool requireAutomatic = false)
    {
        refillTarget = 0;
        bool changed;
        lock (_queueLock)
        {
            if (ticket.WasCurrent || (requireAutomatic && !_radioTail.Contains(ticket.Track)) || !CanExcludeRadioTrack(ticket, _station, ReplaceSequence, _queue, _currentIndex, CurrentTrack,
                    _radioExplicitRejected, _radioTail, _session.Current) || !isOwnerCurrent()) return false;
            _radioExplicitRejected.Add(ticket.TrackId,
                new(ticket.Station.StationId, ticket.Track, ticket.TrackId, ticket.Owner, ++_radioExclusionSequence));
            int before = CountFutureAutomaticLocked();
            changed = ReplaceExcludedFutureAutomatic(_queue, _currentIndex, _radioTail, ticket.TrackId, _radioReserve,
                _radioRejected, ScopedRadioExclusionIds(_radioExplicitRejected.Values, _station, ticket.Owner)) != 0;
            if (changed)
            {
                refillTarget = GetFeedbackRefillTarget(before, CountFutureAutomaticLocked());
                RecalculateQueuePurityLocked();
                InvalidateQueueSnapshot();
            }
        }
        if (changed) RaiseOnUI(_raiseQueueChangedOnUIDelegate);
        return true;
    }

    internal Task<RadioCurrentExclusionResult> QueueCurrentRadioExclusionAsync(RadioExclusionTicket ticket, Func<bool> isOwnerCurrent)
    {
        var completion = new TaskCompletionSource<RadioCurrentExclusionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_queueLock)
        {
            if (!ticket.WasCurrent || _pendingCurrentRadioExclusion != null || _lifetimeCts.IsCancellationRequested ||
                !CanExcludeRadioTrack(ticket, _station, ReplaceSequence, _queue, _currentIndex, CurrentTrack,
                    _radioExplicitRejected, _radioTail, _session.Current) || !isOwnerCurrent())
                return Task.FromResult(default(RadioCurrentExclusionResult));
            _pendingCurrentRadioExclusion = ticket;
            if (!_commandQueue.Writer.TryWrite(new CurrentRadioExclusionCommand(ticket, isOwnerCurrent, completion)))
            {
                _pendingCurrentRadioExclusion = null;
                return Task.FromResult(default(RadioCurrentExclusionResult));
            }
        }
        return AwaitCurrentExclusionAsync(completion.Task);
    }

    private async Task<RadioCurrentExclusionResult> AwaitCurrentExclusionAsync(Task<RadioCurrentExclusionResult> completion)
    {
        try { return await completion.WaitAsync(_lifetimeCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested) { return default; }
    }
    internal static bool IsRadioAdvanceCurrent(TrackInfo expected, TrackInfo? actual, int expectedSession,
        int actualSession, long expectedSequence, long actualSequence) =>
        ReferenceEquals(expected, actual) && expectedSession == actualSession && expectedSequence == actualSequence;

    private bool IsPendingRadioAdvanceLocked()
    {
        if (_radioPendingAdvance is not { } pending) return false;
        if ((uint)_currentIndex < (uint)_queue.Count && IsRadioAdvanceCurrent(pending.Track, _queue[_currentIndex],
            pending.Session, _session.Current, pending.ReplaceSequence, ReplaceSequence)) return true;
        _radioPendingAdvance = null;
        return false;
    }

    private void CompletePendingRadioAdvanceLocked(TrackInfo? track, int session)
    {
        if (_radioPendingAdvance is { } pending && ReferenceEquals(pending.Track, track) && pending.Session == session)
            _radioPendingAdvance = null;
    }
    private bool IsPendingWaitingRadioAdvanceLocked()
    {
        if (_pendingWaitingRadioAdvance is not { } pending) return false;
        if (pending.Session == _session.Current && pending.ReplaceSequence == ReplaceSequence &&
            ReferenceEquals(_radioWaitingAfterExclusion, pending.Waiting) && IsWaitingRadioExclusionLocked(pending.Waiting))
            return true;
        Interlocked.CompareExchange(ref _pendingWaitingRadioAdvance, null, pending);
        return false;
    }

    // Caller holds the transport dispatch lock. Returning true means the ordinary Play/Next
    // path must not execute (including if no eligible successor has arrived yet).
    private bool TryAdvanceWaitingRadioExclusionLocked(bool startPlaying)
    {
        lock (_queueLock)
        {
            if (IsPendingRadioAdvanceLocked() || IsPendingWaitingRadioAdvanceLocked()) return true;
            var waiting = _radioWaitingAfterExclusion;
            if (waiting == null || !IsWaitingRadioExclusionLocked(waiting))
            {
                _radioWaitingAfterExclusion = null;
                return false;
            }
            var blocked = ScopedRadioExclusionIds(_radioExplicitRejected.Values, _station, waiting.Owner)
                .ToHashSet(StringComparer.Ordinal);
            if (FindRadioExclusionSuccessor(_queue, _currentIndex, _radioTail, blocked,
                Volatile.Read(ref _sealedFailedTrackId)) < 0) return true;

            // Do not move the authoritative queue before the bounded actor accepts the
            // command. DropOldest can discard this intent harmlessly while leaving the
            // paused rejected anchor intact and eligible for a later explicit retry.
            var command = new WaitingRadioAdvanceCommand(waiting, startPlaying, _session.Current,
                ReplaceSequence, Volatile.Read(ref _pauseEpoch));
            _pendingWaitingRadioAdvance = command;
            if (!_commandQueue.Writer.TryWrite(command))
                Interlocked.CompareExchange(ref _pendingWaitingRadioAdvance, null, command);
            return true;
        }
    }
    private bool IsWaitingRadioExclusionLocked(RadioExcludedTrack waiting) =>
        CanUndoRadioExclusion(waiting, _station, _radioExplicitRejected) &&
        IsRadioMemoryCurrent(_station, _queue, _currentIndex, CurrentTrack) &&
        ReferenceEquals(_queue[_currentIndex], waiting.Track);
    private void RemoveWaitingRadioAnchorBeforeSelectionLocked(string selectedId)
    {
        var waiting = _radioWaitingAfterExclusion;
        if (waiting == null) return;
        _radioWaitingAfterExclusion = null;
        // An explicit choice of another track removes the paused rejected anchor; it must not
        // become a future automatic candidate if the user goes backward in the queue.
        if (!CanUndoRadioExclusion(waiting, _station, _radioExplicitRejected)) return;
        RemoveRejectedAnchorBeforeSelection(_queue, ref _currentIndex, _radioTail, waiting.Track, selectedId);
    }

    internal static bool RemoveRejectedAnchorBeforeSelection(List<TrackInfo> queue, ref int currentIndex,
        HashSet<TrackInfo> automatic, TrackInfo waiting, string selectedId)
    {
        if (waiting.Id == selectedId) return false;
        int index = queue.FindIndex(track => ReferenceEquals(track, waiting));
        if (index < 0) return false;
        automatic.Remove(waiting);
        queue.RemoveAt(index);
        currentIndex = ComputeIndexAfterRemove(index, currentIndex);
        return true;
    }
    internal static bool CanUndoRadioExclusion(RadioExcludedTrack item, RadioSession? station,
        IReadOnlyDictionary<string, RadioExcludedTrack> rejected) =>
        station != null && station.StationId == item.StationId && station.Owner == item.Owner &&
        rejected.TryGetValue(item.TrackId, out var actual) &&
        ReferenceEquals(item, actual);

    internal bool TryUndoRadioExclusion(RadioExcludedTrack item, Func<bool> isOwnerCurrent)
    {
        lock (_queueLock)
        {
            if (!CanUndoRadioExclusion(item, _station, _radioExplicitRejected) || !isOwnerCurrent()) return false;
            if (ReferenceEquals(_radioWaitingAfterExclusion, item)) _radioWaitingAfterExclusion = null;
            return _radioExplicitRejected.Remove(item.TrackId);
        }
    }

    internal RadioExcludedTrack? CaptureRadioUndoTrack(RadioSession expected, RadioOwnerContext owner, string trackId)
    {
        lock (_queueLock)
            return _station is { } station && station.StationId == expected.StationId && station.Owner == owner &&
                _radioExplicitRejected.TryGetValue(trackId, out var item) && CanUndoRadioExclusion(item, station, _radioExplicitRejected)
                    ? item : null;
    }

    // A direct track anchor overrides its own temporary exclusion only on commit.
    internal static void CommitRadioExclusions(Dictionary<string, RadioExcludedTrack> rejected, RadioSession? station, bool reset)
    {
        if (reset) rejected.Clear();
        else if (station?.Anchor is { LocalPlaylistId: null } anchor &&
            rejected.TryGetValue(anchor.SeedTrack.Id, out var item) && item.StationId == station.StationId && item.Owner == station.Owner)
            rejected.Remove(anchor.SeedTrack.Id);
    }
    internal static IEnumerable<string> ScopedRadioExclusionIds(IEnumerable<RadioExcludedTrack> rejected,
        RadioSession? station, RadioOwnerContext? owner) =>
        station != null && owner != null && station.Owner == owner
            ? rejected.Where(item => item.StationId == station.StationId && item.Owner == owner).Select(item => item.TrackId)
            : [];

    internal IReadOnlyList<TrackInfo> QueueForExport()
    {
        lock (_queueLock)
        {
            if (_radioTitle == null) return Queue;
            return _queue.Where((track, i) => i <= _currentIndex || !_radioTail.Contains(track)).ToArray();
        }
    }

    private void RejectRadioItemLocked(TrackInfo item)
    {
        if (_radioTail.Remove(item)) _radioRejected.Add(item.Id);
    }
    internal long ReplaceSequence => Volatile.Read(ref _queueReplaceSeq);

    internal static List<TrackInfo> ComposeRadio(IReadOnlyList<TrackInfo> queue, int current,
        QueueSource source, HashSet<TrackInfo> automatic, IReadOnlyList<TrackInfo> incoming, int prefix)
    {
        var next = new List<TrackInfo>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var track in incoming.Take(prefix))
            if (ids.Add(track.Id)) next.Add(track);
        for (int i = current + 1; i < queue.Count; i++)
        {
            var item = queue[i];
            if (!automatic.Contains(item) && !source.ContainsTrack(item.Id) && ids.Add(item.Id))
                next.Add(item);
        }

        automatic.Clear();
        foreach (var track in incoming.Skip(prefix))
        {
            if (automatic.Count >= RadioPageSize) break;
            if (!ids.Add(track.Id)) continue;
            next.Add(track);
            automatic.Add(track);
        }
        return next;
    }

    /// <summary>Invalidates queued radio starts without touching the committed station or queue.</summary>
    internal void InvalidatePendingRadioStart()
    {
        lock (_queueLock) Interlocked.Increment(ref _radioEpoch);
    }

    internal static bool CanApplyRadioTail(long expectedSequence, long actualSequence, RadioSession? expectedStation,
        RadioSession? activeStation, TrackInfo? expectedCurrent, TrackInfo? activeCurrent) =>
        expectedSequence == actualSequence && ReferenceEquals(expectedStation, activeStation) &&
        expectedCurrent != null && expectedCurrent.Id == activeCurrent?.Id;

    internal static RadioSession? AdvanceEmptyRadioTransport(long expectedSequence, long actualSequence,
        RadioSession? expectedStation, RadioSession? activeStation, TrackInfo? expectedCurrent,
        TrackInfo? activeCurrent, RadioSession proposed, RadioOwnerContext owner, bool ownerCurrent)
    {
        if (!ownerCurrent || activeStation == null || activeStation.Owner != owner || proposed.Owner != owner ||
            !CanApplyRadioTail(expectedSequence, actualSequence, expectedStation, activeStation, expectedCurrent, activeCurrent) ||
            activeStation.StationId != proposed.StationId || !ReferenceEquals(activeStation.Anchor, proposed.Anchor) ||
            !activeStation.ActiveFilters.SequenceEqual(proposed.ActiveFilters) ||
            proposed.UsedReseedVideoIds.Count > RadioSession.MaxAutoReseedsPerStation ||
            proposed.UsedReseedVideoIds.Count < activeStation.UsedReseedVideoIds.Count ||
            (proposed.PendingFailedReseed is { } retry &&
                (retry == proposed.Anchor.SeedVideoId || !proposed.UsedReseedVideoIds.Contains(retry, StringComparer.Ordinal))))
            return null;
        for (int i = 0; i < activeStation.UsedReseedVideoIds.Count; i++)
            if (!string.Equals(activeStation.UsedReseedVideoIds[i], proposed.UsedReseedVideoIds[i], StringComparison.Ordinal))
                return null;

        if (activeStation.ActivePlaylistId == proposed.ActivePlaylistId &&
            activeStation.ContinuationToken == proposed.ContinuationToken &&
            activeStation.PendingFailedReseed == proposed.PendingFailedReseed &&
            activeStation.UsedReseedVideoIds.SequenceEqual(proposed.UsedReseedVideoIds))
            return null;

        // A transport-only commit cannot replace visible suggestions, reserve, filters or chips.
        return activeStation with
        {
            ActivePlaylistId = proposed.ActivePlaylistId,
            ContinuationToken = proposed.ContinuationToken,
            UsedReseedVideoIds = proposed.UsedReseedVideoIds,
            PendingFailedReseed = proposed.PendingFailedReseed
        };
    }

    // Admission filters against the live authoritative queue before applying the page limit.
    // Partial replacement pages fill existing automatic slots; retain valid older suggestions in
    // unfilled slots instead of deleting the rest of the user's radio queue.
    internal static bool ApplyRadioTail(List<TrackInfo> queue, int current, QueueSource source,
        HashSet<TrackInfo> automatic, HashSet<string> rejected, IReadOnlyList<TrackInfo> page, bool append, bool reset,
        IEnumerable<string>? explicitRejected = null, int limit = RadioPageSize, bool requireNovel = false,
        Func<TrackInfo, bool>? retainAutomatic = null, bool strictReplace = false, bool replaceQueue = false,
        TrackInfo? preserveSeedOccurrence = null, RadioAdmission? admission = null)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (replaceQueue && !append)
        {
            var active = queue[current];
            ids.Add(active.Id);
            var next = page.Where(t => !string.IsNullOrWhiteSpace(t.Title) && ids.Add(t.Id)).Take(limit).ToList();
            if (next.Count == 0) return false;
            admission?.Count = next.Count;

            queue.Clear();
            queue.Add(active);
            queue.AddRange(next);
            automatic.Clear();
            automatic.UnionWith(next);
            if (reset) rejected.Clear();
            return true;
        }
        if (!reset)
        {
            ids.UnionWith(rejected);
            if (explicitRejected != null) ids.UnionWith(explicitRejected);
        }
        for (int i = 0; i < queue.Count; i++)
        {
            var track = queue[i];
            if (append || i <= current || ReferenceEquals(track, preserveSeedOccurrence) ||
                (!automatic.Contains(track) && (strictReplace || !source.ContainsTrack(track.Id))))
                ids.Add(track.Id);
        }
        var existing = requireNovel ? queue.Select(track => track.Id).ToHashSet(StringComparer.Ordinal) : null;
        IEnumerable<TrackInfo> ordered = existing == null ? page : page.OrderBy(track => existing.Contains(track.Id));
        var additions = ordered.Where(t => !string.IsNullOrWhiteSpace(t.Title) && ids.Add(t.Id)).Take(limit).ToList();
        if (additions.Count == 0 || (existing != null && additions.All(track => existing.Contains(track.Id)))) return false;
        admission?.Count = additions.Count;

        if (!append)
        {
            var replacementSlots = new List<int>();
            for (int i = current + 1; i < queue.Count; i++)
                if (!ReferenceEquals(queue[i], preserveSeedOccurrence) &&
                    (automatic.Contains(queue[i]) || (!strictReplace && source.ContainsTrack(queue[i].Id)))) replacementSlots.Add(i);
            if (!reset && !strictReplace)
            {
                // A short replacement page may have only a few genuinely new eligible IDs.
                // Keep the remaining old slots first, then use displaced valid items only as fallback.
                int filled = Math.Min(additions.Count, replacementSlots.Count);
                for (int i = filled; i < replacementSlots.Count; i++)
                {
                    var item = queue[replacementSlots[i]];
                    if (automatic.Contains(item) && (retainAutomatic == null || retainAutomatic(item)) && ids.Add(item.Id)) additions.Add(item);
                }
                for (int i = 0; i < filled && additions.Count < replacementSlots.Count; i++)
                {
                    var item = queue[replacementSlots[i]];
                    if (automatic.Contains(item) && (retainAutomatic == null || retainAutomatic(item)) && ids.Add(item.Id)) additions.Add(item);
                }
            }
            int replaceCount = Math.Min(additions.Count, replacementSlots.Count);
            for (int i = 0; i < replaceCount; i++)
                queue[replacementSlots[i]] = additions[i];
            for (int i = replacementSlots.Count - 1; i >= replaceCount; i--)
                queue.RemoveAt(replacementSlots[i]);
            // Rebuilding the future must not promote the currently playing recommendation
            // to a manual row. A new station reset deliberately drops the old membership.
            var currentAutomatic = !reset && (uint)current < (uint)queue.Count &&
                automatic.Contains(queue[current]) ? queue[current] : null;
            bool keepSeedAutomatic = !reset && preserveSeedOccurrence != null && automatic.Contains(preserveSeedOccurrence);
            automatic.Clear();
            if (currentAutomatic != null) automatic.Add(currentAutomatic);
            if (keepSeedAutomatic) automatic.Add(preserveSeedOccurrence!);
            if (reset) rejected.Clear();
            automatic.UnionWith(additions);
            for (int i = replaceCount; i < additions.Count; i++) queue.Add(additions[i]);
        }
        else
        {
            automatic.UnionWith(additions);
            queue.AddRange(additions);
        }
        return true;
    }

    internal static List<TrackInfo> CollectRadioReserve(IEnumerable<TrackInfo> page, IReadOnlyList<TrackInfo> queue,
        IEnumerable<string> ordinaryRejected, IEnumerable<string> explicitRejected, IEnumerable<TrackInfo>? previous = null)
    {
        if (previous != null) page = page.Concat(previous);
        var used = new HashSet<string>(queue.Select(track => track.Id), StringComparer.Ordinal);
        used.UnionWith(ordinaryRejected);
        used.UnionWith(explicitRejected);
        return page.Where(track => !string.IsNullOrWhiteSpace(track.Title) && used.Add(track.Id))
            .Take(RadioReserveLimit).ToList();
    }

    // Retain eligible spares only within the committed style.
    internal static bool ShouldRetainRadioReserve(RadioSession? previous, RadioSession? station, bool append,
        bool reset, bool requireNovel) =>
        !reset && (append || (requireNovel && previous != null && station != null &&
            previous.StationId == station.StationId && previous.Owner == station.Owner && previous.ActivePlaylistId == station.ActivePlaylistId));

    private void SetRadioReserveLocked(IEnumerable<TrackInfo> candidates, bool append, RadioSession? station)
    {
        var reserve = CollectRadioReserve(candidates, _queue, _radioRejected,
            ScopedRadioExclusionIds(_radioExplicitRejected.Values, station, station?.Owner), append ? _radioReserve : null);
        _radioReserve.Clear();
        _radioReserve.AddRange(reserve);
    }

    internal static bool CanEndRadioStation(RadioSession? station, Guid expectedStationId, RadioOwnerContext? owner) =>
        station != null && station.StationId == expectedStationId && owner != null && station.Owner == owner;

    internal sealed record RadioFilterTail(RadioSession Station, long Sequence, TrackInfo[] Candidates, int VisibleCount)
    {
        internal bool MatchesStation(RadioSession plan, long sequence) => Sequence == sequence &&
            Station.StationId == plan.StationId && Station.Owner == plan.Owner && ReferenceEquals(Station.Anchor, plan.Anchor);

        internal bool Matches(RadioSession plan, long sequence) =>
            MatchesStation(plan, sequence) && Station.ActivePlaylistId == plan.ActivePlaylistId;

        internal int RestoreLimit => VisibleCount > 0 ? VisibleCount : RadioPageSize;

        internal RadioSession RestoreSession(RadioSession plan, RadioSession current) => Station with
        {
            ActiveFilters = plan.ActiveFilters,
            UsedReseedVideoIds = current.UsedReseedVideoIds,
            PendingFailedReseed = plan.PendingFailedReseed,
            ServerChips = Station.ServerChips.Count > 0 ? Station.ServerChips : current.ServerChips
        };
    }

    internal RadioFilterTail? CaptureRadioFilterTail(RadioSession station, long sequence)
    {
        lock (_queueLock)
        {
            if (!ReferenceEquals(_station, station) || ReplaceSequence != sequence) return null;
            var visible = _queue.Skip(_currentIndex + 1).Where(_radioTail.Contains).Take(RadioReserveLimit + 1).ToArray();
            if (visible.Length > RadioReserveLimit || (visible.Length == 0 && _radioReserve.Count == 0)) return null;
            return new(station, sequence, [.. visible, .. _radioReserve], visible.Length);
        }
    }

    internal RadioTailUpdateResult UpdateRadioTail(IReadOnlyList<TrackInfo>? page, TrackInfo? expected, RadioSession? station,
        bool append, bool reset = false, long? expectedSequence = null, RadioSession? expectedStation = null,
        RadioOwnerContext? owner = null, Func<bool>? isOwnerCurrent = null, int? refillTarget = null, bool requireNovel = false,
        Guid? expectedEndStationId = null, RadioDirectionSnapshot? direction = null,
        bool strictReplace = false, bool advanceContinuation = false, int? replacementLimit = null,
        bool replaceQueue = false, RadioTuneTarget? tuneTarget = null, RadioAdmission? admission = null)
    {
        lock (_queueLock)
        {
            if (page == null)
            {
                // A stale menu must not invalidate a queued start or stop a different station.
                // The exact station check and clearing share the engine's queue admission lock.
                if (expectedEndStationId is { } stationId &&
                    (!CanEndRadioStation(_station, stationId, owner) || isOwnerCurrent?.Invoke() == false))
                    return RadioTailUpdateResult.Stale;
                Interlocked.Increment(ref _radioEpoch);
                if (_radioTitle == null)
                {
                    _radioDirectionMemory = null;
                    return RadioTailUpdateResult.Empty;
                }
                for (int i = _queue.Count - 1; i > _currentIndex; i--)
                    if (_radioTail.Contains(_queue[i])) _queue.RemoveAt(i);
                _radioTail.Clear();
                _radioReserve.Clear();
                _radioDirectionMemory = null;
                _station = null;
                _radioWaitingAfterExclusion = null;
                _radioPendingAdvance = null;
                _pendingWaitingRadioAdvance = null;
                _radioRejected.Clear();
                _radioExplicitRejected.Clear();
                _queueSource = TransitionOnClearQueue(ref _queueSourceGeneration);
            }
            else
            {
                if ((uint)_currentIndex >= (uint)_queue.Count || (append && _station == null) ||
                    expectedSequence is not { } sequence ||
                    owner == null || station?.Owner != owner || (!reset && _station?.Owner != owner) ||
                    isOwnerCurrent?.Invoke() == false || (tuneTarget != null && !IsTuneTargetLiveLocked(tuneTarget)) ||
                    !CanApplyRadioTail(sequence, ReplaceSequence, expectedStation, _station, expected, _queue[_currentIndex]))
                    return RadioTailUpdateResult.Stale;

                int limit = refillTarget is int target
                    ? Math.Clamp(target - CountFutureAutomaticLocked(), 0, RadioPageSize) : replacementLimit ?? RadioPageSize;
                if (!ApplyRadioTail(_queue, _currentIndex, _queueSource, _radioTail, _radioRejected, page, append, reset,
                        ScopedRadioExclusionIds(_radioExplicitRejected.Values, _station, owner), limit, requireNovel,
                        direction == null || direction.Entries.Count == 0 ? null : track => !DirectionBlockedLocked(station!, track.Id, direction),
                        strictReplace, replaceQueue, tuneTarget?.ProtectedOccurrence, admission))
                {
                    if (!advanceContinuation || station == null ||
                        AdvanceEmptyRadioTransport(sequence, ReplaceSequence, expectedStation, _station, expected,
                            _queue[_currentIndex], station, owner.Value, isOwnerCurrent?.Invoke() != false) is not { } advanced)
                        return RadioTailUpdateResult.Empty;
                    _station = advanced;
                    return RadioTailUpdateResult.CursorAdvanced;
                }
                if (replaceQueue && !append) _currentIndex = 0;
                CommitRadioExclusions(_radioExplicitRejected, station, reset);
                if (reset)
                {
                    _radioWaitingAfterExclusion = null;
                    _radioPendingAdvance = null;
                    _pendingWaitingRadioAdvance = null;
                }
                else if (_radioWaitingAfterExclusion is { } waiting &&
                    !CanUndoRadioExclusion(waiting, station, _radioExplicitRejected))
                    _radioWaitingAfterExclusion = null;
                if (!append)
                    _queueSource = QueueSource.CreateManual(++_queueSourceGeneration, PlaySource.Radio);
                _station = station;
                CommitRadioStylesLocked(reset || (strictReplace && !append),
                    _radioTail.Contains(_queue[_currentIndex]) ? _queue[_currentIndex].Id : null);
                SetRadioReserveLocked(page, !strictReplace && ShouldRetainRadioReserve(expectedStation, station, append, reset, requireNovel), station);
                _radioDirectionMemory = direction;
                FilterDirectionReserveLocked(station!);
            }
            RecalculateQueuePurityLocked();
            InvalidateQueueSnapshot();
        }
        RaiseOnUI(_raiseQueueChangedOnUIDelegate);
        return RadioTailUpdateResult.Applied;
    }

    internal static void ShuffleSuggestions(List<TrackInfo> queue, int current, HashSet<TrackInfo> automatic, Random random)
    {
        var slots = new List<int>();
        for (int i = current + 1; i < queue.Count; i++)
        {
            if (!automatic.Contains(queue[i])) continue;
            slots.Add(i);
            int j = slots[random.Next(slots.Count)];
            (queue[i], queue[j]) = (queue[j], queue[i]);
        }
    }

    private int ManualInsertIndexLocked()
    {
        if (_radioTitle != null)
            for (int i = _currentIndex + 1; i < _queue.Count; i++)
                if (_radioTail.Contains(_queue[i])) return i;
        return _queue.Count;
    }

    public IReadOnlyList<TrackInfo> Queue
    {
        get
        {
            lock (_queueLock)
            {
                _queueSnapshot ??= [.. _queue];
                return _queueSnapshot;
            }
        }
    }

    internal (IReadOnlyList<TrackInfo> Queue, RadioSession? Station) CaptureRadioQueueView()
    {
        lock (_queueLock)
        {
            _queueSnapshot ??= [.. _queue];
            return (_queueSnapshot, _station);
        }
    }

    internal (IReadOnlyList<TrackInfo> Queue, int CurrentIndex, HashSet<string> ExcludedIds) CaptureRadioReseedContext(
        RadioSession station, RadioOwnerContext owner)
    {
        lock (_queueLock)
        {
            _queueSnapshot ??= [.. _queue];
            var excluded = new HashSet<string>(_radioRejected, StringComparer.Ordinal);
            foreach (var id in ScopedRadioExclusionIds(_radioExplicitRejected.Values, station, owner))
                excluded.Add(id);
            return (_queueSnapshot, _currentIndex, excluded);
        }
    }

    /// <summary>
    /// Current queue source snapshot read atomically under <see cref="_queueLock"/>.
    /// </summary>
    public QueueSource QueueSource
    {
        get
        {
            lock (_queueLock)
                return _queueSource;
        }
    }

    /// <summary>
    /// Indicates whether the current queue composition matches the active playlist source snapshot.
    /// </summary>
    public bool IsQueuePure
    {
        get
        {
            lock (_queueLock)
                return _isQueuePure;
        }
    }

    /// <summary>
    /// Gets whether manual next navigation can advance in the queue under current repeat settings.
    /// </summary>
    public bool CanGoNext
    {
        get
        {
            lock (_queueLock)
            {
                if (_queue.Count == 0 || _currentIndex < 0 || _currentIndex >= _queue.Count)
                    return false;

                if (_radioWaitingAfterExclusion is { } waiting && IsWaitingRadioExclusionLocked(waiting))
                    return FindRadioExclusionSuccessor(_queue, _currentIndex, _radioTail,
                        ScopedRadioExclusionIds(_radioExplicitRejected.Values, _station, waiting.Owner).ToHashSet(StringComparer.Ordinal),
                        Volatile.Read(ref _sealedFailedTrackId)) >= 0;
                return ComputeNextIndex(_currentIndex, _queue.Count, RepeatMode == RepeatMode.All, userInitiated: true) >= 0;
            }
        }
    }

    /// <summary>
    /// Gets whether manual previous navigation is available (jumps to previous track or restarts current track).
    /// </summary>
    public bool CanGoPrevious
    {
        get
        {
            lock (_queueLock)
            {
                return (_queue.Count > 0 && _currentIndex >= 0 && _currentIndex < _queue.Count)
                       || CurrentTrack != null;
            }
        }
    }

    #endregion

    #region Public API

    private TrackInfo? TryClaimIdleAutoplayLocked(int candidateIndex)
    {
        if (CurrentTrack is null && !IsPlaying && !IsLoading && (uint)candidateIndex < (uint)_queue.Count)
        {
            _currentIndex = candidateIndex;
            return _queue[candidateIndex];
        }

        return null;
    }

    private void TriggerIdleAutoplay(TrackInfo? playbackTrack)
    {
        if (playbackTrack is null)
            return;

        ResetSealedFailedTrack();
        DispatchPlayCurrentIndex(startPlaying: true);
    }

    internal bool CanEnqueueNext(IReadOnlyList<TrackInfo> selection)
    {
        lock (_queueLock)
            return CanPlaceNext(_queue, _currentIndex, selection);
    }

    internal static bool CanPlaceNext(IReadOnlyList<TrackInfo> queue, int currentIndex, IReadOnlyList<TrackInfo> selection)
    {
        if ((uint)currentIndex >= (uint)queue.Count) return false;
        var current = queue[currentIndex];
        var nextId = currentIndex + 1 < queue.Count ? queue[currentIndex + 1].Id : null;
        for (int i = 0; i < selection.Count; i++)
            if (IsNextCandidate(selection[i], current) && selection[i].Id != nextId) return true;
        return false;
    }

    private static bool IsNextCandidate(TrackInfo track, TrackInfo? current) => track.Id != current?.Id;

    // Move existing entries instead of duplicating them. Keep the playing object even
    // when the selection contains tracks that precede it in the queue.
    internal static int PlaceNext(List<TrackInfo> queue, ref int currentIndex,
        HashSet<TrackInfo> radioTail, IReadOnlyList<TrackInfo> selection)
    {
        if (selection.Count == 0) return 0;
        var current = (uint)currentIndex < (uint)queue.Count ? queue[currentIndex] : null;
        var positions = new Dictionary<string, int>(selection.Count, StringComparer.Ordinal);
        var ordered = new List<TrackInfo>(selection.Count);
        foreach (var track in selection)
        {
            if (IsNextCandidate(track, current) && positions.TryAdd(track.Id, ordered.Count))
                ordered.Add(track);
        }
        if (ordered.Count == 0) return 0;

        int write = 0;
        for (int i = 0; i < queue.Count; i++)
        {
            var item = queue[i];
            if (positions.Remove(item.Id, out int index))
            {
                radioTail.Remove(item);
                ordered[index] = item;
                continue;
            }
            if (i == currentIndex) currentIndex = write;
            queue[write++] = item;
        }
        queue.RemoveRange(write, queue.Count - write);
        if (current == null) currentIndex = -1;
        queue.InsertRange(currentIndex + 1, ordered);
        return ordered.Count;
    }

    internal int EnqueueNext(IReadOnlyList<TrackInfo> selection)
    {
        TrackInfo? playbackTrack;
        int count;
        lock (_queueLock)
        {
            count = PlaceNext(_queue, ref _currentIndex, _radioTail, selection);
            if (count == 0) return 0;
            RecalculateQueuePurityLocked();
            InvalidateQueueSnapshot();
            playbackTrack = TryClaimIdleAutoplayLocked(_currentIndex + 1);
        }
        RaiseOnUI(_raiseQueueChangedOnUIDelegate);
        TriggerIdleAutoplay(playbackTrack);
        return count;
    }

    /// <summary>
    /// Adds a range of tracks to the queue, filtering out duplicates without LINQ allocations.
    /// If the queue was empty, automatically starts playback of the first added track.
    /// </summary>
    /// <param name="tracks">The list of tracks to add.</param>
    /// <returns>The number of unique tracks actually added.</returns>
    public int EnqueueRangeUnique(IEnumerable<TrackInfo> tracks)
    {
        int addedCount = 0;
        TrackInfo? playbackTrack;

        lock (_queueLock)
        {
            var existingIds = new HashSet<string>(_queue.Count + 16, StringComparer.Ordinal);
            for (int i = 0; i < _queue.Count; i++)
                existingIds.Add(_queue[i].Id);

            int initialCount = ManualInsertIndexLocked();
            foreach (var track in tracks)
            {
                if (!existingIds.Add(track.Id))
                {
                    // Explicitly queuing a pending suggestion promotes it to a manual entry.
                    if (_radioTitle == null) continue;
                    int index = FindTrackIndexById(_queue, track.Id);
                    if (index <= _currentIndex || !_radioTail.Remove(_queue[index])) continue;
                    _queue.RemoveAt(index);
                }
                _queue.Insert(initialCount + addedCount, track);
                addedCount++;
            }

            if (addedCount == 0)
                return 0;

            RecalculateQueuePurityLocked();
            InvalidateQueueSnapshot();
            playbackTrack = TryClaimIdleAutoplayLocked(initialCount);
        }

        RaiseOnUI(_raiseQueueChangedOnUIDelegate);
        TriggerIdleAutoplay(playbackTrack);

        return addedCount;
    }

    public void Enqueue(TrackInfo track)
    {
        TrackInfo? playbackTrack;

        lock (_queueLock)
        {
            if (FindTrackIndexById(_queue, track.Id) >= 0)
                return;

            int inserted = ManualInsertIndexLocked();
            _queue.Insert(inserted, track);
            RecalculateQueuePurityLocked();
            InvalidateQueueSnapshot();
            playbackTrack = TryClaimIdleAutoplayLocked(inserted);
        }

        RaiseOnUI(_raiseQueueChangedOnUIDelegate);
        TriggerIdleAutoplay(playbackTrack);
    }

    public void EnqueueRange(IEnumerable<TrackInfo> tracks)
    {
        int count;

        lock (_queueLock)
        {
            if (tracks is ICollection<TrackInfo> coll && coll.Count == 0)
                return;

            int before = _queue.Count;
            _queue.InsertRange(ManualInsertIndexLocked(), tracks);
            count = _queue.Count - before;
            if (count == 0) return;

            RecalculateQueuePurityLocked();
            InvalidateQueueSnapshot();
        }

        RaiseOnUI(_raiseQueueChangedOnUIDelegate);
    }

    internal void ShuffleQueue()
    {
        lock (_queueLock)
        {
            if (_queue.Count < 2) return;
            ApplyShuffleInPlace(preserveCurrentAtStart: true);
            RecalculateQueuePurityLocked();
        }
        RaiseOnUI(_raiseQueueShuffledOnUIDelegate);
    }

    internal void ClearQueue()
    {
        lock (_queueLock)
        {
            Interlocked.Increment(ref _radioEpoch);
            var current = CurrentTrack;
            _queue.Clear();
            _currentIndex = -1;
            if (current != null) { _queue.Add(current); _currentIndex = 0; }
            _queueSource = TransitionOnClearQueue(ref _queueSourceGeneration);
            RecalculateQueuePurityLocked();
            InvalidateQueueSnapshot();
        }
        RaiseOnUI(_raiseQueueChangedOnUIDelegate);
    }

    /// <summary>
    /// Removes a track from the queue. A removed currently playing track is immediately replaced by the next one according to the "Next" rules:
    /// at the end of the queue — loops if RepeatMode.All or stops; if paused, the next track is loaded without starting playback.
    /// </summary>
    public void RemoveFromQueue(TrackInfo track) => _ = RemoveFromQueueCore(track);

    internal bool TryRemoveFromQueue(TrackInfo track) => RemoveFromQueueCore(track);

    private bool RemoveFromQueueCore(TrackInfo track)
    {
        bool removedCurrent;
        bool canMove = false;

        lock (_queueLock)
        {
            int removedIndex = FindTrackIndexById(_queue, track.Id);
            if (removedIndex == -1) return false;

            removedCurrent = removedIndex == _currentIndex;
            RejectRadioItemLocked(_queue[removedIndex]);
            _queue.RemoveAt(removedIndex);
            _currentIndex = ComputeIndexAfterRemove(removedIndex, _currentIndex);
            if (removedCurrent)
            {
                canMove = TryMoveNext(userInitiated: true);
                if (!canMove)
                    _currentIndex = -1;
            }
            RecalculateQueuePurityLocked();
            InvalidateQueueSnapshot();
        }

        NotifyAfterQueueRemoval(removedCurrent, canMove);
        return true;
    }

    private void NotifyAfterQueueRemoval(bool removedCurrent, bool canMove)
    {
        RaiseOnUI(_raiseQueueChangedOnUIDelegate);

        if (!removedCurrent) return;

        if (canMove)
        {
            ResetSealedFailedTrack();
            DispatchPlayCurrentIndexFromCurrentIntent();
        }
        else
        {
            Stop();
        }
    }

    /// <summary>
    /// Atomically removes a batch of tracks from the queue in a single O(N) pass under <see cref="_queueLock"/>,
    /// emitting at most one UI notification and at most one playback transition if the active track was removed.
    /// </summary>
    public int RemoveRangeFromQueue(IReadOnlyList<TrackInfo> tracks)
    {
        if (tracks.Count == 0)
            return 0;

        if (tracks.Count == 1)
        {
            var single = tracks[0];
            return single != null && RemoveFromQueueCore(single) ? 1 : 0;
        }

        int removedCount;
        bool removedCurrent;
        bool canMove = false;

        lock (_queueLock)
        {
            (removedCount, removedCurrent) = RemoveRangeFromQueueCore(_queue, ref _currentIndex, tracks);
            if (removedCount == 0)
                return 0;
            if (_radioTitle != null)
            {
                var removed = new HashSet<string>(tracks.Select(t => t.Id), StringComparer.Ordinal);
                foreach (var item in _radioTail.Where(t => removed.Contains(t.Id)).ToArray())
                    RejectRadioItemLocked(item);
            }

            if (removedCurrent)
            {
                canMove = TryMoveNext(userInitiated: true);
                if (!canMove)
                    _currentIndex = -1;
            }

            RecalculateQueuePurityLocked();
            InvalidateQueueSnapshot();
        }

        NotifyAfterQueueRemoval(removedCurrent, canMove);
        return removedCount;
    }

    /// <summary>
    /// Pure single-pass O(N) batch removal compaction preserving track order and aligning
    /// <paramref name="currentIndex"/> so a subsequent <see cref="TryMoveNext"/> lands on the next surviving track.
    /// </summary>
    internal static (int RemovedCount, bool RemovedCurrent) RemoveRangeFromQueueCore(
        List<TrackInfo> queue,
        ref int currentIndex,
        IReadOnlyList<TrackInfo> tracks)
    {
        if (queue.Count == 0 || tracks.Count == 0)
            return (0, false);

        var removeIds = new HashSet<string>(tracks.Count, StringComparer.Ordinal);
        for (int i = 0; i < tracks.Count; i++)
        {
            var id = tracks[i]?.Id;
            if (!string.IsNullOrEmpty(id))
                removeIds.Add(id);
        }

        if (removeIds.Count == 0)
            return (0, false);

        int writeIdx = 0;
        int removedCount = 0;
        bool removedCurrent = false;
        int newCurrentIndex = currentIndex;

        for (int readIdx = 0; readIdx < queue.Count; readIdx++)
        {
            var item = queue[readIdx];
            if (removeIds.Contains(item.Id))
            {
                removedCount++;
                if (readIdx == currentIndex)
                {
                    removedCurrent = true;
                    newCurrentIndex = writeIdx - 1;
                }
                else if (!removedCurrent && readIdx < currentIndex)
                {
                    newCurrentIndex--;
                }
            }
            else
            {
                if (writeIdx != readIdx)
                    queue[writeIdx] = item;
                writeIdx++;
            }
        }

        if (removedCount > 0)
            queue.RemoveRange(writeIdx, queue.Count - writeIdx);

        currentIndex = newCurrentIndex;
        return (removedCount, removedCurrent);
    }

    internal bool MoveQueueItem(int from, int to)
    {
        lock (_queueLock)
        {
            if (from < 0 || from >= _queue.Count || to < 0 || to >= _queue.Count || from == to) return false;
            var item = _queue[from];
            _radioTail.Remove(item);
            _queue.RemoveAt(from);
            _queue.Insert(to, item);
            if (_currentIndex == from) _currentIndex = to;
            else if (from < _currentIndex && to >= _currentIndex) _currentIndex--;
            else if (from > _currentIndex && to <= _currentIndex) _currentIndex++;
            InvalidateQueueSnapshot();
        }

        RaiseOnUI(_raiseQueueChangedOnUIDelegate);
        return true;
    }

    internal static bool CanDetachPlaylistSource(QueueSource source, string playlistId, int? expectedGeneration) =>
        source.Kind == QueueSourceKind.Playlist && string.Equals(source.Id, playlistId, StringComparison.Ordinal) &&
        (expectedGeneration == null || source.Generation == expectedGeneration);

    /// <summary>
    /// Detaches the active playlist source (transitioning to <see cref="QueueSourceKind.Manual"/>) if the specified playlist was deleted,
    /// leaving the queued tracks untouched.
    /// </summary>
    public bool DetachPlaylistSource(string playlistId, int? expectedGeneration = null)
    {
        bool detached = false;
        lock (_queueLock)
        {
            if (CanDetachPlaylistSource(_queueSource, playlistId, expectedGeneration))
            {
                _queueSource = TransitionOnClearQueue(ref _queueSourceGeneration);
                _isQueuePure = false;
                detached = true;
            }
        }

        if (detached)
            RaiseOnUI(_raiseQueueSourceChangedOnUIDelegate);

        return detached;
    }

    /// <summary>
    /// Synchronously applies a live playlist diff under <see cref="_queueLock"/>, rejecting stale generations
    /// and advancing playback immediately if the playing track was removed from the playlist.
    /// </summary>
    public PlaylistDiffOutcome ApplyPlaylistDelta(
        string playlistId,
        int expectedGeneration,
        IReadOnlyList<string> newPlaylistTrackIds,
        IReadOnlyList<TrackInfo> addedTracks,
        string? newPlaylistName = null, Func<bool>? stillCurrent = null)
    {
        PlaylistDiffOutcome outcome;
        bool purityChanged;

        lock (_queueLock)
        {

            outcome = ApplyPlaylistDiffCore(
                _queue,
                ref _currentIndex,
                ref _queueSource,
                playlistId,
                expectedGeneration,
                newPlaylistTrackIds,
                addedTracks,
                ShuffleEnabled,
                RepeatMode == RepeatMode.All,
                newPlaylistName, stillCurrent: stillCurrent);

            purityChanged = outcome.Applied && _isQueuePure != outcome.IsQueuePure;
            if (outcome.Applied)
            {
                _isQueuePure = outcome.IsQueuePure;

                if (outcome.QueueMutated)
                    InvalidateQueueSnapshot();
            }
        }

        if (!outcome.Applied)
            return outcome;

        if (outcome.QueueMutated)
        {
            RaiseOnUI(_raiseQueueChangedOnUIDelegate);
        }
        else if (outcome.SourceChanged || purityChanged)
        {
            RaiseOnUI(_raiseQueueSourceChangedOnUIDelegate);
        }

        if (outcome.RemovedCurrent)
        {
            if (outcome.CanMoveNext)
            {
                ResetSealedFailedTrack();
                DispatchPlayCurrentIndexFromCurrentIntent();
            }
            else
            {
                Stop();
            }
        }

        return outcome;
    }

    #endregion

    #region Pure QueueSource & Live Diff Algorithms

    /// <summary>
    /// Finds the index of a track with the specified identifier in a list without closure allocations.
    /// </summary>
    internal static int FindTrackIndexById(IReadOnlyList<TrackInfo> list, string? trackId)
    {
        if (string.IsNullOrEmpty(trackId)) return -1;
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Id, trackId, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    /// <summary>
    /// Builds a playback queue prioritizing <paramref name="visibleTracks"/> in their display order,
    /// followed by remaining tracks from <paramref name="allTracks"/> without duplicates.
    /// </summary>
    internal static List<TrackInfo> BuildFilteredPriorityQueue(
        IReadOnlyList<TrackInfo> visibleTracks,
        IReadOnlyList<TrackInfo> allTracks,
        out int prefixCount)
    {
        var result = new List<TrackInfo>(Math.Max(visibleTracks.Count, allTracks.Count));
        var seen = new HashSet<string>(result.Capacity, StringComparer.Ordinal);

        for (int i = 0; i < visibleTracks.Count; i++)
        {
            var track = visibleTracks[i];
            if (track != null && !string.IsNullOrEmpty(track.Id) && seen.Add(track.Id))
                result.Add(track);
        }

        prefixCount = result.Count;

        for (int i = 0; i < allTracks.Count; i++)
        {
            var track = allTracks[i];
            if (track != null && !string.IsNullOrEmpty(track.Id) && seen.Add(track.Id))
                result.Add(track);
        }

        return result;
    }

    /// <summary>
    /// Determines whether the queue composition matches the source playlist snapshot (order-independent).
    /// </summary>
    internal static bool ComputeIsQueuePure(IReadOnlyList<TrackInfo> queue, QueueSource source)
    {
        if (source.Kind != QueueSourceKind.Playlist || source.SnapshotCount == 0)
            return false;

        if (queue.Count != source.SnapshotCount)
            return false;

        for (int i = 0; i < queue.Count; i++)
        {
            if (!source.ContainsTrack(queue[i].Id))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Inserts a track at a random position strictly after <paramref name="currentIndex"/> within the user queue.
    /// </summary>
    internal static int InsertRandomAfterCurrent(
        List<TrackInfo> queue,
        int currentIndex,
        TrackInfo track,
        Random? random = null)
    {
        int count = queue.Count;
        if (count == 0 || currentIndex < 0 || currentIndex >= count)
        {
            queue.Add(track);
            return count;
        }

        int minIndex = currentIndex + 1;
        int maxExclusive = count + 1;
        int insertIndex = minIndex >= count
            ? count
            : (random ?? Random.Shared).Next(minIndex, maxExclusive);

        queue.Insert(insertIndex, track);
        return insertIndex;
    }

    /// <summary>
    /// O(1) allocation-free filter for <see cref="LibraryService.OnTrackUpdated"/>:
    /// returns <see langword="true"/> only when the active source is the system "Liked" playlist
    /// and <see cref="TrackInfo.IsLiked"/> diverges from the current source snapshot.
    /// </summary>
    internal static bool ShouldSyncLikedOnTrackUpdated(QueueSource source, TrackInfo? track)
    {
        if (track == null
            || source.Kind != QueueSourceKind.Playlist
            || !string.Equals(source.Id, LibraryService.LikedPlaylistId, StringComparison.Ordinal))
        {
            return false;
        }

        return track.IsLiked != source.ContainsTrack(track.Id);
    }

    /// <summary>
    /// Pure transition for starting a queue from a playlist or manually.
    /// </summary>
    internal static QueueSource TransitionOnStartQueue(
        ref int generationCounter,
        IReadOnlyList<TrackInfo> tracks,
        string? playlistId,
        string? playlistName,
        PlaySource analyticsSource = PlaySource.Unknown, TrackRegistry.OwnerScope? playlistOwner = null,
        bool ownerCurrent = true)
    {
        int gen = ++generationCounter;
        if (!ownerCurrent) return QueueSource.CreateManual(gen, PlaySource.Queue);
        if (string.IsNullOrEmpty(playlistId))
            return QueueSource.CreateManual(gen, analyticsSource);

        var ids = new List<string>(tracks.Count);
        for (int i = 0; i < tracks.Count; i++)
            ids.Add(tracks[i].Id);

        return QueueSource.CreatePlaylist(playlistId, playlistName, ids, gen, playlistOwner);
    }

    /// <summary>
    /// Pure transition for playing a single track: preserves source if the track is already in the queue,
    /// or resets to <see cref="QueueSourceKind.Manual"/> with a new generation if the queue was replaced.
    /// </summary>
    internal static QueueSource TransitionOnPlayTrack(
        QueueSource currentSource,
        ref int generationCounter,
        bool wasInQueue,
        PlaySource analyticsSource = PlaySource.Unknown)
    {
        return wasInQueue
            ? currentSource
            : QueueSource.CreateManual(++generationCounter, analyticsSource);
    }

    /// <summary>
    /// Pure transition for clearing the queue: resets source to <see cref="QueueSourceKind.Manual"/> with a new generation.
    /// </summary>
    internal static QueueSource TransitionOnClearQueue(ref int generationCounter) =>
        QueueSource.CreateManual(++generationCounter);

    /// <summary>
    /// Pure function that applies a live playlist diff ("old snapshot -> new composition") to the queue:
    /// - Rejects diffs for a stale generation or different playlist;
    /// - Removes tracks deleted from the playlist (advancing immediately if the current track was removed) while leaving manually added foreign tracks intact;
    /// - Inserts newly added playlist tracks without duplicates (at the end when <paramref name="shuffleEnabled"/> is <see langword="false"/>, or at a random index after <paramref name="currentIndex"/> when <see langword="true"/>), without re-adding tracks previously removed from the queue by the user;
    /// - Ignores pure track reordering in the playlist;
    /// - Updates source metadata and recalculates queue purity.
    /// </summary>
    internal static PlaylistDiffOutcome ApplyPlaylistDiffCore(
        List<TrackInfo> queue,
        ref int currentIndex,
        ref QueueSource source,
        string playlistId,
        int expectedGeneration,
        IReadOnlyList<string> newPlaylistTrackIds,
        IReadOnlyList<TrackInfo> addedTracks,
        bool shuffleEnabled,
        bool repeatAll,
        string? newPlaylistName = null,
        Random? random = null, Func<bool>? stillCurrent = null)
    {
        if (stillCurrent?.Invoke() == false) return default;
        if (source.Kind != QueueSourceKind.Playlist
            || source.Generation != expectedGeneration
            || !string.Equals(source.Id, playlistId, StringComparison.Ordinal))
        {
            return new PlaylistDiffOutcome(
                Applied: false,
                QueueMutated: false,
                SourceChanged: false,
                RemovedCurrent: false,
                CanMoveNext: false,
                IsQueuePure: ComputeIsQueuePure(queue, source));
        }

        var newSet = new HashSet<string>(newPlaylistTrackIds.Count, StringComparer.Ordinal);
        for (int i = 0; i < newPlaylistTrackIds.Count; i++)
        {
            string id = newPlaylistTrackIds[i];
            if (!string.IsNullOrEmpty(id))
                newSet.Add(id);
        }

        bool queueMutated = false;
        bool removedCurrent = false;

        // 1. Remove tracks that were part of the previous playlist snapshot but are absent from the new composition
        int idx = 0;
        while (idx < queue.Count)
        {
            string trackId = queue[idx].Id;
            if (source.ContainsTrack(trackId) && !newSet.Contains(trackId))
            {
                if (idx == currentIndex)
                    removedCurrent = true;

                queue.RemoveAt(idx);
                currentIndex = ComputeIndexAfterRemove(idx, currentIndex);
                queueMutated = true;
                continue;
            }

            idx++;
        }

        bool canMoveNext = false;
        if (removedCurrent && queue.Count > 0)
        {
            int nextIdx = ComputeNextIndex(currentIndex, queue.Count, repeatAll, userInitiated: true);
            if (nextIdx >= 0)
            {
                currentIndex = nextIdx;
                canMoveNext = true;
            }
            else
            {
                currentIndex = -1;
            }
        }

        // 2. Insert tracks newly added to the playlist (absent from the previous snapshot) without duplicates
        for (int i = 0; i < newPlaylistTrackIds.Count; i++)
        {
            string id = newPlaylistTrackIds[i];
            if (string.IsNullOrEmpty(id) || source.ContainsTrack(id))
                continue;

            if (FindTrackIndexById(queue, id) >= 0)
                continue;

            int addedIdx = FindTrackIndexById(addedTracks, id);
            if (addedIdx < 0)
                continue;

            var trackToInsert = addedTracks[addedIdx];
            if (shuffleEnabled)
            {
                InsertRandomAfterCurrent(queue, currentIndex, trackToInsert, random);
            }
            else
            {
                queue.Add(trackToInsert);
            }

            queueMutated = true;

            if (removedCurrent && !canMoveNext && queue.Count > 0)
            {
                currentIndex = 0;
                canMoveNext = true;
            }
        }

        // 3. Update snapshot and metadata
        bool compositionChanged = newSet.Count != source.SnapshotCount
            || !CloudOutboxCoalescer.SequenceEqualOrdinal(source.OrderedIds, newPlaylistTrackIds);
        bool nameChanged = newPlaylistName != null
            && !string.Equals(source.Name, newPlaylistName, StringComparison.Ordinal);

        if (compositionChanged)
        {
            source = source.WithUpdatedSnapshot(newPlaylistTrackIds, newPlaylistName ?? source.Name);
        }
        else if (nameChanged)
        {
            source = source.WithName(newPlaylistName);
        }

        bool isPure = ComputeIsQueuePure(queue, source);

        return new PlaylistDiffOutcome(
            Applied: true,
            QueueMutated: queueMutated,
            SourceChanged: compositionChanged || nameChanged,
            RemovedCurrent: removedCurrent,
            CanMoveNext: canMoveNext,
            IsQueuePure: isPure);
    }

    private void RecalculateQueuePurityLocked()
    {
        _isQueuePure = ComputeIsQueuePure(_queue, _queueSource);
    }

    #endregion

    #region Pre-warm

    private string? _lastPrefetchedManifestTrackId;

    // Background work is optional: never probe a local file or bet on a reshuffle at a queue boundary.
    internal static bool IsNetworkLookaheadCandidate(TrackInfo? track) =>
        track != null && !track.IsAvailableOffline && string.IsNullOrEmpty(track.LocalPath)
        && !track.Id.StartsWith("local_", StringComparison.Ordinal);

    internal static int GetLookaheadIndex(int currentIndex, int count, RepeatMode mode, bool shuffle) =>
        count <= 1 || (uint)currentIndex >= (uint)count || mode == RepeatMode.One ? -1
        : ComputeNextIndex(currentIndex, count, mode == RepeatMode.All && !shuffle, userInitiated: false);

    internal static bool IsCurrentNetworkLookahead(IReadOnlyList<TrackInfo> queue, int currentIndex,
        RepeatMode mode, bool shuffle, TrackInfo candidate)
    {
        int i = GetLookaheadIndex(currentIndex, queue.Count, mode, shuffle);
        return i >= 0 && ReferenceEquals(queue[i], candidate) && IsNetworkLookaheadCandidate(candidate);
    }

    private bool IsStillNextForNetwork(TrackInfo candidate)
    {
        lock (_queueLock)
            return IsCurrentNetworkLookahead(_queue, _currentIndex, RepeatMode, ShuffleEnabled, candidate);
    }

    /// <summary>
    /// Speculatively prewarms CDN connections (and schedules debounced manifest pre-resolution for the next track)
    /// for upcoming tracks in the queue.
    /// </summary>
    private void PreWarmNextTracksInQueue(int currentIndex, HttpClient httpClient, CancellationToken ct, int session)
    {
        if (RepeatMode == RepeatMode.One)
            return;

        TrackInfo? next1 = null;
        TrackInfo? next2 = null;
        int idx1;
        int idx2 = -1;

        lock (_queueLock)
        {
            int count = _queue.Count;
            if (count <= 1 || currentIndex < 0)
                return;

            var repeat = RepeatMode;
            bool shuffle = ShuffleEnabled;
            idx1 = GetLookaheadIndex(currentIndex, count, repeat, shuffle);
            if (idx1 >= 0 && count > 2)
            {
                idx2 = GetLookaheadIndex(idx1, count, repeat, shuffle);
                if (idx2 == currentIndex)
                    idx2 = -1;
            }

            if ((uint)idx1 < (uint)count) next1 = _queue[idx1];
            if ((uint)idx2 < (uint)count) next2 = _queue[idx2];
        }

        if (!IsNetworkLookaheadCandidate(next1)) next1 = null;
        if (!IsNetworkLookaheadCandidate(next2)) next2 = null;
        bool warmed1 = PreWarmSingleQueueTrack(next1, idx1, httpClient, ct);
        _ = PreWarmSingleQueueTrack(next2, idx2, httpClient, ct);

        if (next1 is not null && !warmed1 && AudioSourceFactory.FindAnyCachedTrack(next1.Id) is null)
        {
            _ = ScheduleNextTrackManifestPrefetchAsync(next1, session, httpClient, ct);
        }
    }

    private bool PreWarmSingleQueueTrack(TrackInfo? next, int queueIdx, HttpClient httpClient, CancellationToken ct)
    {
        if (next == null) return false;
        if (AudioSourceFactory.FindAnyCachedTrack(next.Id) != null) return true;

        string? targetUrl = null;

        var manifest = SessionCacheStore.GetManifest(next.Id);
        if (manifest is { Variants.Count: > 0 })
        {
            targetUrl = manifest.Variants[0].Url;
        }
        else
        {
            string rawId = next.GetRawId();
            var hint = StreamSelectionHint.FromTrack(next, _library.Settings.RememberTrackFormat);
            var descriptor = _youtube.TryGetCachedStreamDescriptor(
                rawId,
                hint.Format,
                hint.BitrateKbps);

            if (descriptor is { HasLiveUrl: true } d)
                targetUrl = d.Url;
        }

        if (!string.IsNullOrEmpty(targetUrl))
        {
            CdnConnectionPreWarmer.PreWarmHost(httpClient, targetUrl, ct);
            Log.Debug($"[PlaybackEngine] Lookahead CDN prewarm queue[{queueIdx}]: {next.Id}");
            return true;
        }

        return false;
    }

    private async Task ScheduleNextTrackManifestPrefetchAsync(
        TrackInfo nextTrack,
        int session,
        HttpClient httpClient,
        CancellationToken ct)
    {
        try
        {
            if (!await ct.DelayNoThrowAsync(5_000, continueOnCapturedContext: false).ConfigureAwait(false))
                return;

            if (_disposed
                || _session.IsStaleOrCancelled(session, ct)
                || _player.State != PlaybackState.Playing
                || !IsStillNextForNetwork(nextTrack)
                || AudioSourceFactory.FindAnyCachedTrack(nextTrack.Id) is not null
                || IsSealedFailedTrack(nextTrack.Id)
                || Youtube.Videos.VideoController.IsInCooldown)
            {
                return;
            }

            if (string.Equals(Volatile.Read(ref _lastPrefetchedManifestTrackId), nextTrack.Id, StringComparison.Ordinal)
                || SessionCacheStore.GetManifest(nextTrack.Id) is not null)
            {
                return;
            }

            Volatile.Write(ref _lastPrefetchedManifestTrackId, nextTrack.Id);

            var descriptor = await _youtube.RefreshStreamAsync(nextTrack, forceRefresh: false, ct).ConfigureAwait(false);
            if (!_session.IsStaleOrCancelled(session, ct) && IsStillNextForNetwork(nextTrack)
                && descriptor is { HasLiveUrl: true } d)
            {
                CdnConnectionPreWarmer.PreWarmHost(httpClient, d.Url, ct);
                Log.Debug($"[PlaybackEngine] Speculative manifest prefetch ready: {nextTrack.Id}");
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"[PlaybackEngine] Speculative manifest prefetch skipped ({nextTrack.Id}): {ex.Message}");
        }
    }

    #endregion

    #region Navigation

    private bool TryMoveNext(bool userInitiated)
    {
        _queueMutatedByNavigation = false;
        if (_queue.Count == 0) return false;
        if (!userInitiated && RepeatMode == RepeatMode.One) return true;

        int next = ComputeNextIndex(_currentIndex, _queue.Count, RepeatMode == RepeatMode.All, userInitiated);
        if (next < 0) return false;

        string? sealedId = Volatile.Read(ref _sealedFailedTrackId);
        if (sealedId != null && string.Equals(_queue[next].Id, sealedId, StringComparison.Ordinal))
        {
            return TryMoveNextSkippingTrack(sealedId);
        }

        // Loop transition on RepeatMode.All: in auto-shuffle mode, the queue is reshuffled
        if (next <= _currentIndex && ShuffleEnabled && _queue.Count > 1)
        {
            ApplyShuffleInPlace(preserveCurrentAtStart: false);
            _queueMutatedByNavigation = true;
        }

        _currentIndex = next;
        return true;
    }

    /// <summary>
    /// Pure arithmetic for moving one step forward in the queue, ignoring RepeatMode.One.
    /// Returns the index of the next track, or -1 if the end of the queue is reached.
    /// </summary>
    internal static int ComputeNextIndex(int currentIndex, int count, bool repeatAll, bool userInitiated)
    {
        if (count == 0) return -1;
        if (currentIndex + 1 < count) return currentIndex + 1;
        if (!repeatAll || (!userInitiated && count == 1)) return -1;
        return 0;
    }

    /// <summary>
    /// Pure arithmetic for recalculating the current track index after removing a queue item.
    /// Removing the current track itself shifts the index to the previous slot so that the next step forward lands on the track that followed it.
    /// </summary>
    internal static int ComputeIndexAfterRemove(int removedIndex, int currentIndex)
    {
        return removedIndex <= currentIndex ? currentIndex - 1 : currentIndex;
    }

    /// <summary>
    /// Whether the automatic track-end transition is stale: the queue has already moved to a different track (via removal of the playing track or manual transition).
    /// </summary>
    internal static bool IsStaleTrackEnd(string? endedTrackId, string? queueTrackId)
    {
        return endedTrackId != null && queueTrackId != null && !string.Equals(endedTrackId, queueTrackId, StringComparison.Ordinal);
    }

    private bool TryMovePrevious()
    {
        if (_queue.Count == 0) return false;
        if (CurrentPosition.TotalSeconds > 3) return false;
        if (_currentIndex > 0) { _currentIndex--; return true; }
        if (RepeatMode == RepeatMode.All) { _currentIndex = _queue.Count - 1; return true; }
        return false;
    }

    private bool TryMoveNextSkippingTrack(string? skippedTrackId)
    {
        if (_queue.Count <= 1 || _currentIndex < 0 || _currentIndex >= _queue.Count) return false;
        for (int step = 1; step < _queue.Count; step++)
        {
            int idx = (_currentIndex + step) % _queue.Count;
            if (_queue[idx].Id != skippedTrackId) { _currentIndex = idx; return true; }
        }
        return false;
    }

    /// <summary>Fisher-Yates shuffle in-place.</summary>
    private void ApplyShuffleInPlace(bool preserveCurrentAtStart)
    {
        if (_queue.Count < 2) return;

        if (_radioTitle != null)
        {
            ShuffleSuggestions(_queue, _currentIndex, _radioTail, Random.Shared);
            InvalidateQueueSnapshot();
            return;
        }
        if (preserveCurrentAtStart && _currentIndex >= 0 && _currentIndex < _queue.Count)
        {
            if (_currentIndex != 0) (_queue[0], _queue[_currentIndex]) = (_queue[_currentIndex], _queue[0]);
            for (int n = _queue.Count - 1; n > 1; n--)
            {
                int k = 1 + Random.Shared.Next(n);
                (_queue[k], _queue[n]) = (_queue[n], _queue[k]);
            }
            _currentIndex = 0;
        }
        else
        {
            for (int n = _queue.Count - 1; n > 0; n--)
            {
                int k = Random.Shared.Next(n + 1);
                (_queue[k], _queue[n]) = (_queue[n], _queue[k]);
            }
        }

        InvalidateQueueSnapshot();
    }

    /// <summary>
    /// Shuffles only the tail of <see cref="_queue"/> starting at <paramref name="tailStartIndex"/>,
    /// keeping any preceding filtered prefix intact in display order.
    /// </summary>
    private void ApplyShuffleTailInPlace(int tailStartIndex)
    {
        if (tailStartIndex <= 0)
        {
            ApplyShuffleInPlace(preserveCurrentAtStart: true);
            return;
        }

        if (ShuffleTailInPlace(_queue, ref _currentIndex, tailStartIndex))
            InvalidateQueueSnapshot();
    }

    /// <summary>
    /// Pure Fisher-Yates shuffle over the queue tail starting at <paramref name="tailStartIndex"/>,
    /// preserving any preceding filtered prefix in display order.
    /// </summary>
    internal static bool ShuffleTailInPlace(
        List<TrackInfo> queue,
        ref int currentIndex,
        int tailStartIndex,
        Random? random = null)
    {
        int count = queue.Count;
        if (tailStartIndex < 0 || tailStartIndex >= count - 1)
            return false;

        int shuffleStart = tailStartIndex;
        if (currentIndex >= tailStartIndex && currentIndex < count)
        {
            if (currentIndex != tailStartIndex)
                (queue[tailStartIndex], queue[currentIndex]) = (queue[currentIndex], queue[tailStartIndex]);
            currentIndex = tailStartIndex;
            shuffleStart = tailStartIndex + 1;
        }

        var rng = random ?? Random.Shared;
        for (int n = count - 1; n > shuffleStart; n--)
        {
            int k = shuffleStart + rng.Next(n - shuffleStart + 1);
            (queue[k], queue[n]) = (queue[n], queue[k]);
        }

        return true;
    }

    internal static bool CanApplyRadioFilteredSelection(RadioSession? station, Guid expectedStationId,
        RadioOwnerContext? owner, long expectedSequence, long actualSequence, IReadOnlyList<TrackInfo> queue, string trackId) =>
        station != null && station.StationId == expectedStationId && owner != null && station.Owner == owner &&
        expectedSequence == actualSequence && queue.Any(track => track.Id == trackId);
    private int ReorderQueueWithPriorityPrefixLocked(IReadOnlyList<TrackInfo> priorityPrefix, TrackInfo startTrack) =>
        ReorderWithPriorityPrefix(_queue, ref _currentIndex, priorityPrefix, startTrack, _radioTail);

    /// <summary>
    /// Pure reorder placing <paramref name="priorityPrefix"/> tracks present in <paramref name="queue"/> first
    /// in display order followed by remaining queued tracks without duplicates, setting <paramref name="currentIndex"/>
    /// to <paramref name="startTrack"/>.
    /// </summary>
    internal static int ReorderWithPriorityPrefix(
        List<TrackInfo> queue,
        ref int currentIndex,
        IReadOnlyList<TrackInfo> priorityPrefix,
        TrackInfo startTrack,
        HashSet<TrackInfo>? automatic = null)
    {
        var remainingById = new Dictionary<string, TrackInfo>(queue.Count, StringComparer.Ordinal);
        for (int i = 0; i < queue.Count; i++)
        {
            var t = queue[i];
            remainingById.TryAdd(t.Id, t);
        }

        bool startWasAutomatic = remainingById.TryGetValue(startTrack.Id, out var existingStart) &&
            automatic?.Contains(existingStart) == true;
        var reordered = new List<TrackInfo>(queue.Count);

        for (int i = 0; i < priorityPrefix.Count; i++)
        {
            var candidate = priorityPrefix[i];
            if (candidate != null
                && !string.IsNullOrEmpty(candidate.Id)
                && remainingById.Remove(candidate.Id, out var existingInQueue))
            {
                reordered.Add(string.Equals(candidate.Id, startTrack.Id, StringComparison.Ordinal)
                    ? startTrack
                    : existingInQueue);
            }
        }

        int prefixCount = reordered.Count;

        for (int i = 0; i < queue.Count; i++)
        {
            var existing = queue[i];
            if (remainingById.Remove(existing.Id, out _))
            {
                reordered.Add(string.Equals(existing.Id, startTrack.Id, StringComparison.Ordinal)
                    ? startTrack
                    : existing);
            }
        }

        queue.Clear();
        queue.AddRange(reordered);
        if (automatic != null)
        {
            // The filtered start uses a canonical row, and duplicate occurrences are removed.
            // Transfer only the chosen authoritative row's membership and prune dead references.
            automatic.IntersectWith(queue);
            if (startWasAutomatic) automatic.Add(startTrack);
        }

        currentIndex = FindTrackIndexById(queue, startTrack.Id);
        if (currentIndex < 0)
        {
            queue.Insert(0, startTrack);
            currentIndex = 0;
            prefixCount++;
        }

        return prefixCount;
    }

    private void InvalidateQueueSnapshot()
    {
        _queueSnapshot = null;
        if (_station == null) _radioStyles.Clear();
        if (_radioTitle != null && _queueSource.AnalyticsSource != PlaySource.Radio)
        {
            _station = null;
            _radioStyles.Clear();
            _radioWaitingAfterExclusion = null;
            _radioPendingAdvance = null;
            _pendingWaitingRadioAdvance = null;
            _radioRejected.Clear();
            _radioExplicitRejected.Clear();
            _radioTail.Clear();
            _radioReserve.Clear();
            _radioDirectionMemory = null;
        }
    }

    #endregion
}
