using Avalonia.Threading;

namespace LMP.Core.Playback;

public sealed partial class PlaybackController
{
    private CancellationTokenSource? _radioRequest;
    private RadioSession? _draft;
    private string? _pendingRadioTitle;
    private long _radioIntent;
    public readonly record struct RadioIntent(long Version, RadioSession? Basis, RadioSession? CommittedStation = null,
        RadioOwnerContext Owner = default);
    private sealed record RadioRetry(RadioSession Plan, RadioWork Action, long Version, RadioOwnerContext Owner);
    private RadioRetry? _retry;
    private readonly RadioMemoryState _radioMemory = new();
    private Guid _attemptStationId;
    private int _attemptRound;
    private RadioSession? _nextRadioRoundFromZero;
    private RadioSession? _feedbackRefillStation;
    private int _feedbackRefillTarget;
    private long _feedbackRefillTicket;
    private int _feedbackRefillRoundsRemaining;
    private bool _feedbackRefillWasExplicit;
    private const int RadioFeedbackRefillRoundLimit = 2;
    private RadioSession? _deferredRefillStation;
    private int _deferredRefillTarget;
    private long _deferredRefillSequence;
    private bool _deferredRefillWasExplicit;
    private RadioSession? _fallbackBasis;
    private readonly HashSet<string> _fallbackAttempted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _recentBackgroundPrimary = new(StringComparer.Ordinal);
    private const int BackgroundPrimaryCooldownMs = 5_000;
    private const int BackgroundPrimaryHistoryLimit = 12;
    private const int RadioFallbackAttemptLimit = 96;
    private const int RadioFallbackSeedsPerRequest = 2;

    // DisplayId can remain "guest" while a new login is already active and profile loading is deferred.
    private RadioOwnerContext RadioOwner => new(_auth?.State.DisplayId, _auth?.IsAuthenticated == true);

    /// <summary>A non-destructive ticket for a source lookup that may finish after another radio action.</summary>
    public RadioIntent CaptureRadioIntent()
    {
        lock (_radioGate)
        {
            var owner = RadioOwner;
            var committed = Station;
            if (committed?.Owner != owner) return new(_radioIntent, null, null, owner);
            return new(_radioIntent, _draft ?? committed, committed, owner);
        }
    }

    internal static bool MatchesRadioPreparation(RadioIntent intent, long currentVersion, RadioSession? basis) =>
        intent.Version == currentVersion &&
        (ReferenceEquals(intent.Basis, basis) || (intent.Basis != null && basis != null &&
            intent.Basis.StationId == basis.StationId && intent.Basis.HasSameSources(basis)));

    internal static bool MatchesCommittedRadioPlan(RadioIntent? intent, RadioSession? station) =>
        station != null && intent is { } ticket && ReferenceEquals(ticket.CommittedStation, station);

    private RadioIntent ReserveRadioIntent(bool preserveFeedbackDebt)
    {
        RadioIntent intent;
        lock (_radioGate)
        {
            intent = new(++_radioIntent, EditingStation, Station, RadioOwner);
            // Canceling an edit restores the last committed direction. Keep only the numeric
            // refill target for that same station; canceling playback or a refill clears it.
            bool keepDebt = preserveFeedbackDebt && _draft != null;
            CancelRadioRequest(keepDebt);
            _draft = null;
            _retry = null;
            _pendingRadioTitle = null;
            Work = RadioWork.Idle;
            if (keepDebt) ResumeDeferredRefillLocked();
        }
        PublishRadio();
        return intent;
    }
    internal static bool CanReloadRadioWork(RadioWork work, bool hasDraft) => !hasDraft &&
        work is RadioWork.Idle or RadioWork.Background or RadioWork.Empty or RadioWork.Failed or RadioWork.Interrupted;

    public bool CanReloadRadio => Station?.Owner == RadioOwner && CanReloadRadioWork(Work, _draft != null);
    internal static bool CanRestoreRadioMemoryDuringEdit(RadioWork work, RadioSession? committed, RadioSession? draft,
        RadioOwnerContext owner) =>
        work == RadioWork.Editing && committed != null && draft != null && committed.Owner == owner &&
        draft.Owner == owner && committed.StationId == draft.StationId;

    private bool CanRestoreRadioMemory => CanReloadRadio ||
        CanRestoreRadioMemoryDuringEdit(Work, Station, _draft, RadioOwner);
    public readonly record struct RadioSourceReorderTicket(RadioSession Station, RadioOwnerContext Owner,
        long ReplaceSequence, long IntentVersion);

    internal static bool CanReorderRadioSourcesCore(RadioSession? committed, RadioOwnerContext owner,
        RadioWork work, bool hasDraft, bool hasRetry, bool hasRequest) =>
        committed != null && committed.Owner == owner && committed.Sources.Count > 1 && work == RadioWork.Idle &&
        !hasDraft && !hasRetry && !hasRequest;

    private bool CanReorderRadioSourcesLocked(RadioSession? committed, RadioOwnerContext owner) =>
        !_disposed && CanReorderRadioSourcesCore(committed, owner, Work, _draft != null, _retry != null, _radioRequest != null);

    public bool CanReorderRadioSources
    {
        get { lock (_radioGate) return CanReorderRadioSourcesLocked(Station, RadioOwner); }
    }

    public RadioSourceReorderTicket? CaptureRadioSourceReorder()
    {
        lock (_radioGate)
        {
            var owner = RadioOwner;
            var committed = Station;
            return committed != null && CanReorderRadioSourcesLocked(committed, owner)
                ? new(committed, owner, _audio.ReplaceSequence, _radioIntent) : null;
        }
    }

    public bool TryReorderRadioSource(RadioSourceReorderTicket ticket, string sourceKey, int destinationIndex)
    {
        lock (_radioGate)
        {
            var owner = RadioOwner;
            var committed = Station;
            if (ticket.IntentVersion != _radioIntent || ticket.Owner != owner ||
                !ReferenceEquals(committed, ticket.Station) || !CanReorderRadioSourcesLocked(committed, owner) ||
                !_audio.TryReorderRadioSource(ticket.Station, ticket.ReplaceSequence, owner, sourceKey, destinationIndex,
                    () => owner == RadioOwner, out var reordered) || reordered == null) return false;

            // Existing negative/positive evidence and recent fallback attempts are station-scoped;
            // this is only an order preference, not new taste or permission to replay hidden seeds.
            if (SameRefillStation(_fallbackBasis, ticket.Station)) _fallbackBasis = reordered;
            _nextRadioRoundFromZero = reordered;
            _attemptStationId = reordered.StationId;
            _attemptRound = 0;
            _radioIntent++;

            // A scheduled (not yet running) repair must retain its exact existing debt and budget.
            if (ReferenceEquals(_feedbackRefillStation, ticket.Station))
            {
                int target = _feedbackRefillTarget;
                int rounds = _feedbackRefillRoundsRemaining;
                bool explicitFeedback = _feedbackRefillWasExplicit;
                ResetFeedbackRefillLocked();
                if (_audio.CountFutureRadioSuggestions(reordered, ticket.ReplaceSequence, owner) < target)
                    ScheduleFeedbackRefillLocked(reordered, owner, target, rounds, explicitFeedback);
            }
            ResumeDeferredRefillLocked();
            PublishRadio();
            return true;
        }
    }
    public string? PendingRadioTitle => _pendingRadioTitle ?? _retry?.Plan.Title;
    public RadioWork Work { get; private set; }
    public RadioSession? Station => _audio.Station;
    public RadioSession? EditingStation => _draft ?? Station;
    public RadioMemorySnapshot RadioMemory => CaptureRadioFeedback().Memory;

    public (RadioSession? Station, RadioOwnerContext Owner, RadioMemorySnapshot Memory,
        IReadOnlyList<RadioExcludedTrack> Exclusions) CaptureRadioFeedback()
    {
        lock (_radioGate)
        {
            var owner = RadioOwner;
            var (committed, exclusions) = _audio.CaptureRadioFeedback(owner);
            bool canRestore = committed?.Owner == owner && (CanReloadRadioWork(Work, _draft != null) ||
                CanRestoreRadioMemoryDuringEdit(Work, committed, _draft, owner));
            var snapshot = _radioMemory.Snapshot(committed, _draft ?? committed, owner, canRestore);
            if (exclusions.Count > 0)
            {
                var excluded = exclusions.Select(item => item.TrackId).ToHashSet(StringComparer.Ordinal);
                snapshot = snapshot with
                {
                    RemovedSources = snapshot.RemovedSources.Where(item => item.Source.Kind != RadioSourceKind.Track ||
                        !excluded.Contains(item.Source.Key)).ToArray(),
                    TrackSuggestions = snapshot.TrackSuggestions.Where(item => !excluded.Contains(item.Source.Key)).ToArray()
                };
            }
            return owner == RadioOwner
                ? (committed?.Owner == owner ? committed : null, owner, snapshot, exclusions)
                : (null, RadioOwner, RadioMemorySnapshot.Empty, []);
        }
    }

    public IReadOnlyList<RadioExcludedTrack> RadioExclusions
    {
        get { lock (_radioGate) return _audio.RadioExclusions(RadioOwner); }
    }

    public (IReadOnlyList<TrackInfo> Queue, RadioSession? FeedbackStation) CaptureRadioQueueView()
    {
        lock (_radioGate)
        {
            var owner = RadioOwner;
            var (queue, station) = _audio.CaptureRadioQueueView();
            return (queue, station?.Owner == owner && owner == RadioOwner ? station : null);
        }
    }

    public RadioExclusionTicket? CaptureRadioExclusion(TrackInfo track, RadioSession? expectedStation)
    {
        lock (_radioGate)
        {
            var owner = RadioOwner;
            if (_disposed || expectedStation == null || expectedStation.Owner != owner ||
                PlaybackEngine.IsExplicitTrackSource(_draft, track.Id)) return null;
            return _audio.CaptureRadioExclusion(track, expectedStation, owner);
        }
    }

    public bool IsRadioTrackExcluded(TrackInfo track, RadioSession? expectedStation)
    {
        lock (_radioGate)
        {
            var owner = RadioOwner;
            var committed = Station;
            return expectedStation != null && committed != null && committed.StationId == expectedStation.StationId &&
                expectedStation.Owner == owner && committed.Owner == owner &&
                _audio.IsRadioExcluded(committed.StationId, owner, track.Id);
        }
    }

    public void ExcludeRadioTrack(RadioExclusionTicket ticket)
    {
        lock (_radioGate)
        {
            if (_disposed || ticket == null || ticket.Owner != RadioOwner ||
                PlaybackEngine.IsExplicitTrackSource(_draft, ticket.TrackId)) return;
            if (ticket.WasCurrent)
            {
                long intent = _radioIntent;
                var pending = _audio.QueueCurrentRadioExclusionAsync(ticket,
                    () => !_disposed && ticket.Owner == RadioOwner && intent == Volatile.Read(ref _radioIntent));
                _ = ObserveCurrentRadioExclusionAsync(ticket, pending);
                return;
            }
            if (_audio.TryExcludeRadioTrack(ticket, () => ticket.Owner == RadioOwner, out int refillTarget))
                CompleteRadioExclusionLocked(ticket, refillTarget);
        }
    }

    private async Task ObserveCurrentRadioExclusionAsync(RadioExclusionTicket ticket,
        Task<PlaybackEngine.RadioCurrentExclusionResult> operation)
    {
        var result = await operation.ConfigureAwait(false);
        lock (_radioGate)
        {
            if (_disposed) return;
            if (result.Accepted) CompleteRadioExclusionLocked(ticket, result.RefillTarget);
            else PublishRadio(); // Re-enable a stale, uncommitted pending gesture.
        }
    }

    private void CompleteRadioExclusionLocked(RadioExclusionTicket ticket, int refillTarget)
    {
        var committed = Station;
        var owner = RadioOwner;
        if (committed?.StationId == ticket.Station.StationId && owner == ticket.Owner)
        {
            _radioMemory.SuppressTrack(committed, owner, ticket.TrackId);
            if (refillTarget > 0) ScheduleFeedbackRefillLocked(committed, owner,
                Math.Max(refillTarget, PlaybackEngine.RadioPageSize), explicitFeedback: true);
        }
        else
            _radioMemory.Synchronize(committed, owner);
        PublishRadio();
    }
    internal static int NextRadioRound(RadioSession station, Guid attemptStationId, int attemptRound) =>
        Math.Max(station.Round, attemptStationId == station.StationId ? attemptRound : station.Round) + 1;

    internal static int NextRadioRoundAfterReorder(RadioSession station, RadioSession? nextRoundFromZero,
        Guid attemptStationId, int attemptRound) =>
        ReferenceEquals(station, nextRoundFromZero) ? 0 : NextRadioRound(station, attemptStationId, attemptRound);

    private int NextRadioRoundLocked(RadioSession station) =>
        NextRadioRoundAfterReorder(station, _nextRadioRoundFromZero, _attemptStationId, _attemptRound);

    private void ResetFeedbackRefillLocked()
    {
        _feedbackRefillStation = null;
        _feedbackRefillTarget = 0;
        _feedbackRefillRoundsRemaining = 0;
        _feedbackRefillWasExplicit = false;
        _feedbackRefillTicket++;
    }

    private static bool SameRefillStation(RadioSession? left, RadioSession? right) =>
        left != null && right != null && left.StationId == right.StationId && left.Owner == right.Owner &&
        left.HasSameSources(right);

    internal static bool CanRebaseFeedbackDemand(RadioSession? previous, RadioSession? committed,
        long expectedSequence, long actualSequence, RadioOwnerContext owner) =>
        previous != null && committed != null && previous.StationId == committed.StationId &&
        previous.Owner == owner && committed.Owner == owner && expectedSequence == actualSequence;

    // Automatic playback/queue maintenance must not erase a user's manual failure/retry.
    internal static bool CanResumeDeferredRefill(RadioWork work, bool hasDraft, RadioWork? retryAction,
        bool explicitFeedback) =>
        !hasDraft && ((work == RadioWork.Idle && retryAction == null) ||
            (explicitFeedback && (work is RadioWork.Empty or RadioWork.Failed or RadioWork.Interrupted) &&
                retryAction is RadioWork.Adding or RadioWork.Refreshing));

    internal static bool KeepFeedbackPrivilegeForRequest(RadioWork nextAction, bool explicitFeedback) =>
        nextAction == RadioWork.Background && explicitFeedback;

    private void ClearDeferredRefillLocked()
    {
        _deferredRefillStation = null;
        _deferredRefillTarget = 0;
        _deferredRefillSequence = 0;
        _deferredRefillWasExplicit = false;
    }

    private void DeferFeedbackRefillLocked(RadioSession station, int target, bool explicitFeedback)
    {
        long sequence = _audio.ReplaceSequence;
        if (!CanRebaseFeedbackDemand(_deferredRefillStation, station, _deferredRefillSequence, sequence, RadioOwner))
            ClearDeferredRefillLocked();
        _deferredRefillStation = station;
        _deferredRefillSequence = sequence;
        _deferredRefillTarget = Math.Max(_deferredRefillTarget, target);
        _deferredRefillWasExplicit |= explicitFeedback;
    }

    internal static bool ShouldContinueFeedbackRefill(int target, int remaining, int roundsRemaining, bool applied) =>
        applied && roundsRemaining > 1 && remaining < target;

    internal static int MergeFeedbackRefillRounds(int remaining, int requested, bool explicitFeedback) =>
        explicitFeedback ? Math.Min(RadioFeedbackRefillRoundLimit, Math.Max(remaining, requested)) : remaining;

    internal static bool ShouldDeferCoalescedFeedback(bool explicitFeedback, bool requestRunning) =>
        explicitFeedback && requestRunning;

    private void ScheduleFeedbackRefillLocked(RadioSession station, RadioOwnerContext owner, int target,
        int roundsRemaining = RadioFeedbackRefillRoundLimit, bool explicitFeedback = false)
    {
        if (ReferenceEquals(_feedbackRefillStation, station))
        {
            _feedbackRefillTarget = Math.Max(_feedbackRefillTarget, target);
            // A new explicit action may renew the bounded wave, but automatic maintenance
            // cannot. The continuation still requires actual progress to prevent retry loops.
            _feedbackRefillRoundsRemaining = MergeFeedbackRefillRounds(_feedbackRefillRoundsRemaining,
                roundsRemaining, explicitFeedback);
            _feedbackRefillWasExplicit |= explicitFeedback;
            // Keep separately the deficit caused by a genuinely new gesture during
            // this request. A failed/empty in-flight round must not consume that new
            // action, but automatic maintenance never earns another wave.
            if (ShouldDeferCoalescedFeedback(explicitFeedback, _radioRequest != null))
                DeferFeedbackRefillLocked(station, target, explicitFeedback);
            return;
        }
        // A foreground request cannot be interrupted by feedback. Keep its deficit separate and
        // reconcile once that specific request completes; never trigger from our own queue events.
        if (_radioRequest != null)
        {
            DeferFeedbackRefillLocked(station, target, explicitFeedback);
            return;
        }
        if (!CanResumeDeferredRefill(Work, _draft != null, _retry?.Action, explicitFeedback))
        {
            DeferFeedbackRefillLocked(station, target, explicitFeedback);
            return;
        }
        // Only a new explicit feedback action supersedes a failed manual addition/refresh.
        // Do not discard an edited draft or cancel an in-progress request.
        if (_retry != null)
        {
            _retry = null;
            Work = RadioWork.Idle;
        }
        if (CanRebaseFeedbackDemand(_deferredRefillStation, station, _deferredRefillSequence, _audio.ReplaceSequence, owner))
        {
            target = Math.Max(target, _deferredRefillTarget);
            explicitFeedback |= _deferredRefillWasExplicit;
        }
        ClearDeferredRefillLocked();
        long ticket = ++_feedbackRefillTicket;
        _feedbackRefillStation = station;
        _feedbackRefillTarget = target;
        _feedbackRefillRoundsRemaining = roundsRemaining;
        _feedbackRefillWasExplicit = explicitFeedback;
        _ = RefillAfterFeedbackAsync(station, owner, _radioIntent, _audio.ReplaceSequence, ticket);
    }

    private void ResumeDeferredRefillLocked()
    {
        var committed = Station;
        var owner = RadioOwner;
        int target = _deferredRefillTarget;
        long sequence = _deferredRefillSequence;
        bool explicitFeedback = _deferredRefillWasExplicit;
        if (_disposed || committed == null ||
            !CanRebaseFeedbackDemand(_deferredRefillStation, committed, sequence, _audio.ReplaceSequence, owner) ||
            _audio.CountFutureRadioSuggestions(committed, sequence, owner) >= target)
        {
            ClearDeferredRefillLocked();
            return;
        }
        // A failed edit or a manual retry remains visible and owns the next action. Do not lose
        // the numerical deficit, but never start work that would hide the still-pending draft.
        _deferredRefillStation = committed;
        if (!CanResumeDeferredRefill(Work, _draft != null, _retry?.Action, explicitFeedback)) return;
        ClearDeferredRefillLocked();
        ScheduleFeedbackRefillLocked(committed, owner, target, explicitFeedback: explicitFeedback);
    }
    private void SynchronizeFallbackLocked(RadioSession? station)
    {
        if (SameRefillStation(_fallbackBasis, station)) return;
        _fallbackBasis = station;
        _fallbackAttempted.Clear();
        _recentBackgroundPrimary.Clear();
    }

    internal static bool ShouldFetchBackgroundPrimary(int target, int eligibleCount, long now, long? lastSuccess) =>
        eligibleCount < target && (!lastSuccess.HasValue || now - lastSuccess.Value >= BackgroundPrimaryCooldownMs);

    private int BackgroundGapLocked(RadioSession station, long sequence, RadioOwnerContext owner, long? feedbackTicket) =>
        feedbackTicket == _feedbackRefillTicket
            ? Math.Clamp(_feedbackRefillTarget - _audio.CountFutureRadioSuggestions(station, sequence, owner),
                0, PlaybackEngine.RadioPageSize)
            : PlaybackEngine.RadioPageSize;

    private void RecordBackgroundPrimaryLocked(string id, long now)
    {
        if (_recentBackgroundPrimary.Count >= BackgroundPrimaryHistoryLimit &&
            !_recentBackgroundPrimary.ContainsKey(id))
        {
            string oldest = _recentBackgroundPrimary.MinBy(item => item.Value).Key;
            _recentBackgroundPrimary.Remove(oldest);
        }
        _recentBackgroundPrimary[id] = now;
    }

    private TrackInfo? TakeFallbackSeedLocked(RadioSession station, RadioOwnerContext owner, long sequence)
    {
        SynchronizeFallbackLocked(station);
        if (_fallbackAttempted.Count >= RadioFallbackAttemptLimit) return null;
        // Only positive evidence recorded within this exact station is used for preference.
        // Other existing suggestions are neutral exploration seeds, not inferred likes.
        var preferred = _radioMemory.Snapshot(station, station, owner, false).TrackSuggestions
            .Where(item => (item.Reason & RadioMemoryReason.Liked) != 0)
            .Select(item => item.Source.Key).ToHashSet(StringComparer.Ordinal);
        var seed = _audio.CaptureRadioFallbackSeed(station, sequence, owner, _fallbackAttempted, preferred);
        if (seed != null) _fallbackAttempted.Add(seed.Id);
        return seed;
    }
    private async Task RefillAfterFeedbackAsync(RadioSession station, RadioOwnerContext owner, long version,
        long sequence, long ticket)
    {
        await Task.Delay(450).ConfigureAwait(false);
        lock (_radioGate)
        {
            if (ticket != _feedbackRefillTicket) return;
            int target = _feedbackRefillTarget;
            if (_disposed || owner != RadioOwner || version != _radioIntent || sequence != _audio.ReplaceSequence ||
                !ReferenceEquals(Station, station) || _radioRequest != null || _retry != null || Work != RadioWork.Idle ||
                _audio.CountFutureRadioSuggestions(station, sequence, owner) >= target)
            {
                ResetFeedbackRefillLocked();
                return;
            }

            _audio.TryFillRadioFromReserve(station, sequence, owner, target, () => owner == RadioOwner);
            if (_audio.CountFutureRadioSuggestions(station, sequence, owner) >= target)
            {
                ResetFeedbackRefillLocked();
                return;
            }

            _ = FetchRadioAsync(station with { Round = NextRadioRoundLocked(station) }, RadioWork.Background,
                new(version, station, station, owner), allowBackgroundReschedule: false, feedbackTicket: ticket);
        }
    }

    public void UndoRadioExclusion(RadioExcludedTrack item)
    {
        lock (_radioGate)
        {
            if (_disposed || item == null || item.Owner != RadioOwner ||
                !_audio.TryUndoRadioExclusion(item, () => item.Owner == RadioOwner)) return;
            PublishRadio();
        }
    }
    public event Action? RadioChanged;
    public event Action? RadioOpening;

    private void PublishRadio() => Dispatcher.UIThread.Post(() => RadioChanged?.Invoke());

    public void CancelRadioRequestAndReset(bool preserveFeedbackDebt = true) => _ = ReserveRadioIntent(preserveFeedbackDebt);

    public string? RadioTitle => _audio.RadioTitle;
    public IReadOnlyList<TrackInfo> QueueForExport() => _audio.QueueForExport();

    public void EndRadio()
    {
        lock (_radioGate)
        {
            CancelRadioRequestAndReset(preserveFeedbackDebt: false);
            _audio.UpdateRadioTail(null, null, null, false);
            _radioMemory.Synchronize(null, RadioOwner);
        }
    }

    // Menus may outlive their station snapshot. A delayed click must not stop a replacement station.
    public void EndRadio(Guid stationId, RadioOwnerContext owner)
    {
        lock (_radioGate)
        {
            if (_disposed || owner != RadioOwner ||
                _audio.UpdateRadioTail(null, null, null, false, owner: owner, isOwnerCurrent: () => owner == RadioOwner,
                    expectedEndStationId: stationId) != RadioTailUpdateResult.Applied) return;
            // Atomic engine clear revoked the old queue start epoch; only then cancel our work.
            CancelRadioRequestAndReset(preserveFeedbackDebt: false);
            _radioMemory.Synchronize(null, RadioOwner);
        }
    }
    public Task RestoreRadioMemoryAsync(RadioMemoryItem item)
    {
        lock (_radioGate)
        {
            var committed = Station;
            var basis = _draft ?? committed;
            var owner = RadioOwner;
            if (_disposed || item == null || (committed != null && item.Source.Kind == RadioSourceKind.Track &&
                    _audio.IsRadioExcluded(committed.StationId, owner, item.Source.Key)) ||
                !_radioMemory.CanRestore(item, committed, basis, owner, CanRestoreRadioMemory))
                return Task.CompletedTask;
            return EditRadioAsync([item.Source], false, new(_radioIntent, basis, committed, owner));
        }
    }

    private void CancelRadioRequest(bool preserveDeferred = false)
    {
        lock (_radioGate)
        {
            var pending = _radioRequest;
            _radioRequest = null;
            ResetFeedbackRefillLocked();
            if (!preserveDeferred) ClearDeferredRefillLocked();
            if (pending != null && Work == RadioWork.Starting) _audio.InvalidatePendingRadioStart();
            pending?.Cancel();
        }
    }

    private readonly Lock _radioGate = new();

    public Task StartRadioAsync(IReadOnlyList<TrackInfo> tracks, string? name = null,
        bool fromPlaylist = false, string? playlistId = null, bool add = false, RadioIntent? intent = null)
    {
        var unique = tracks.DistinctBy(t => t.Id).ToArray();
        if (unique.Length == 0) return Task.CompletedTask;
        RadioSource[] sources = fromPlaylist
            ? [new("playlist:" + (playlistId ?? name), name ?? unique[0].Title, unique, RadioSourceKind.Playlist)]
            : unique.Select(RadioSource.Single).ToArray();
        return add ? EditRadioAsync(sources, false, intent) : FetchRadioAsync(new(sources), RadioWork.Starting, intent);
    }

    public enum ArtistRadioAction { Start, Add, Remove }

    internal static bool IsArtistRadioActionValid(ArtistRadioAction action, RadioSession? basis, string key)
    {
        if (action == ArtistRadioAction.Start) return true;
        if (basis == null) return false;
        bool exists = basis.Sources.Any(source => source.Key == key);
        return action == ArtistRadioAction.Add ? !exists : exists && basis.Sources.Count > 1;
    }

    public Task ApplyArtistRadioActionAsync(RadioSource source, ArtistRadioAction action, RadioIntent? intent = null)
    {
        lock (_radioGate)
        {
            var owner = RadioOwner;
            var basis = EditingStation;
            var committed = Station;
            if (_disposed || source.Kind != RadioSourceKind.Artist || source.Tracks.Count == 0 ||
                RadioSource.Artist(source.Tracks[0])?.Key != source.Key ||
                (action != ArtistRadioAction.Start && committed?.Owner != owner) ||
                (intent is { } reserved && (reserved.Owner != owner ||
                    !MatchesRadioPreparation(reserved, _radioIntent, basis))) ||
                !IsArtistRadioActionValid(action, basis, source.Key)) return Task.CompletedTask;

            var admission = new RadioIntent(_radioIntent, basis, committed, owner);
            return action == ArtistRadioAction.Start
                ? FetchRadioAsync(new([source]), RadioWork.Starting, admission)
                : EditRadioAsync([source], action == ArtistRadioAction.Remove, admission);
        }
    }

    /// <summary>Steer the committed station by an explicit track anchor without restarting playback.</summary>
    public Task TuneRadioAsync(TrackInfo track, RadioIntent? intent = null)
    {
        lock (_radioGate)
        {
            var owner = RadioOwner;
            var committed = Station;
            var basis = _draft ?? committed;
            if (_disposed || basis == null || committed?.Owner != owner || !RadioSource.IsUsableSeed(track) ||
                (intent is { } reserved && (reserved.Owner != owner ||
                    !MatchesRadioPreparation(reserved, _radioIntent, basis)))) return Task.CompletedTask;

            // Promote the requested track to the first group in this attempt; keep all other
            // sources and the owner/StationId. Successful commit alone overrides its exclusion.
            var plan = basis.Edit([RadioSource.Single(track)], remove: false)!;
            return FetchRadioAsync(plan, RadioWork.Editing, new(_radioIntent, basis, committed, owner));
        }
    }

    public Task EditRadioAsync(IEnumerable<RadioSource> items, bool remove, RadioIntent? intent = null)
    {
        lock (_radioGate)
        {
            var owner = RadioOwner;
            var committed = Station;
            var basis = _draft ?? committed;
            if (_disposed || basis == null || committed?.Owner != owner ||
                (intent is { } reserved && (reserved.Owner != owner ||
                    !MatchesRadioPreparation(reserved, _radioIntent, basis))))
                return Task.CompletedTask;

            var plan = basis.Edit(items, remove);
            if (plan == null || plan.HasSameSources(basis)) return Task.CompletedTask;

            if (_draft != null && committed != null && owner == RadioOwner && plan.HasSameSources(committed))
            {
                CancelRadioRequestAndReset();
                return Task.CompletedTask;
            }

            return FetchRadioAsync(plan, RadioWork.Editing, new(_radioIntent, basis, committed, owner));
        }
    }

    public Task ReloadRadioAsync(bool more)
    {
        lock (_radioGate)
        {
            if (Station is not { } station || !CanReloadRadio) return Task.CompletedTask;
            var intent = new RadioIntent(_radioIntent, station, station, RadioOwner);
            return FetchRadioAsync(station with { Round = NextRadioRoundLocked(station) },
                more ? RadioWork.Adding : RadioWork.Refreshing, intent);
        }
    }

    public Task RetryRadioAsync()
    {
        RadioRetry retry;
        RadioIntent intent;
        lock (_radioGate)
        {
            if (_retry is not { } pending || pending.Owner != RadioOwner) return Task.CompletedTask;
            retry = Work == RadioWork.Empty
                ? pending with { Plan = pending.Plan with { Round = pending.Plan.Round + 1 } } : pending;
            intent = new(retry.Version, EditingStation, Station, pending.Owner);
        }
        return FetchRadioAsync(retry.Plan, retry.Action, intent);
    }

    private async Task FetchRadioAsync(RadioSession plan, RadioWork action, RadioIntent? intent = null,
        bool allowBackgroundReschedule = true, long? feedbackTicket = null)
    {
        bool starting = action == RadioWork.Starting;
        bool background = action == RadioWork.Background;
        bool append = background || action == RadioWork.Adding;
        long fetchStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        RadioOwnerContext owner;
        long sequence;
        int pauseEpoch;
        TrackInfo? current;
        RadioSession? previous;
        long version;
        lock (_radioGate)
        {
            owner = RadioOwner;
            if (_disposed || (!starting && (!MatchesCommittedRadioPlan(intent, Station) ||
                    Station?.Owner != owner || plan.Owner != owner)) ||
                (intent is { } reserved && (reserved.Version != _radioIntent || reserved.Owner != owner)) ||
                ((action is RadioWork.Adding or RadioWork.Refreshing) && !CanReloadRadio) ||
                (background && (_radioRequest != null || _retry != null))) return;

            var prior = _radioRequest;
            // Serialize supersession against the queued start's epoch check before taking our snapshot.
            if (prior != null && Work == RadioWork.Starting) _audio.InvalidatePendingRadioStart();
            sequence = _audio.ReplaceSequence;
            pauseEpoch = _audio.PauseEpoch;
            current = CurrentTrack;
            previous = Station;
            if (owner != RadioOwner || (!starting && (!MatchesCommittedRadioPlan(intent, previous) || previous?.Owner != owner)) ||
                (action == RadioWork.Editing && intent is { } edit && !MatchesRadioPreparation(edit, _radioIntent, EditingStation)))
                return;

            if (starting)
            {
                if (plan.Owner != null && plan.Owner != owner) return;
                plan = plan with { Owner = owner };
            }

            if (feedbackTicket == null)
            {
                if (starting) ClearDeferredRefillLocked();
                else if (previous != null && ReferenceEquals(_feedbackRefillStation, previous))
                    DeferFeedbackRefillLocked(previous, _feedbackRefillTarget, _feedbackRefillWasExplicit);
                ResetFeedbackRefillLocked();
            }
            else if (feedbackTicket != _feedbackRefillTicket || !ReferenceEquals(_feedbackRefillStation, previous))
                return;

            // A newer manual request owns its own failure/retry. Keep earlier numerical debt
            // but only a subsequent negative action can earn the right to supersede its retry.
            _deferredRefillWasExplicit = KeepFeedbackPrivilegeForRequest(action, _deferredRefillWasExplicit);

            // Record attempts even when the page is empty: repeating Refresh/More otherwise asks
            // the same representative indefinitely. New source edits reset only on commit.
            if (!starting && action != RadioWork.Editing && previous != null)
            {
                if (ReferenceEquals(_nextRadioRoundFromZero, previous)) _nextRadioRoundFromZero = null;
                _attemptStationId = previous.StationId;
                _attemptRound = plan.Round;
            }

            version = background ? _radioIntent : ++_radioIntent;
            _radioRequest = request;
            prior?.Cancel();
            _retry = null;
            _draft = action == RadioWork.Editing ? plan : null;
            _pendingRadioTitle = background ? null : plan.Title;
            Work = action;
        }
        var result = RadioWork.Idle;
        bool rescheduleBackground = false;
        bool feedbackApplied = false;
        try
        {
            if (starting) RadioOpening?.Invoke();
            PublishRadio();
            if (action == RadioWork.Editing) await Task.Delay(400, request.Token);
            if (_youtube == null) { result = RadioWork.Failed; return; }
            // Only enrich artists whose group is scheduled for this round. The chosen track remains a
            // valid representative if a bounded music search yields no additional exact-channel matches.
            var sources = plan.Sources.ToArray();
            var explicitExcluded = starting ? new HashSet<string>(StringComparer.Ordinal)
                : _audio.RadioExclusions(owner).Select(item => item.TrackId).ToHashSet(StringComparer.Ordinal);
            foreach (int index in plan.SeedGroups(explicitExcluded).Select(seed => seed.SourceIndex).Distinct())
            {
                var source = sources[index];
                if (source.Kind != RadioSourceKind.Artist || source.ArtistSeedsResolved) continue;
                request.Token.ThrowIfCancellationRequested();
                try
                {
                    var candidates = await _youtube.GetClient().Search.GetMusicSongPageAsync(source.Title, request.Token);
                    sources[index] = source.ResolveArtistSeeds(candidates);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !request.IsCancellationRequested)
                {
                    // A failed search is not an artist identity match. Use the already verified representative.
                    Log.Warn($"[Radio] Artist sample unavailable: {ex.GetType().Name}");
                }
            }
            plan = plan with { Sources = sources };
            request.Token.ThrowIfCancellationRequested();
            var selected = plan.Sources.Select(group => group.Tracks[0]).DistinctBy(track => track.Id).ToArray();
            var excluded = new HashSet<string>(selected.Select(t => t.Id), StringComparer.Ordinal);
            if (!starting) excluded.UnionWith(explicitExcluded);
            if (append) excluded.UnionWith(Queue.Select(t => t.Id));
            var pages = new Dictionary<string, List<TrackInfo>>(StringComparer.Ordinal);
            // A maximum of three representatives, scheduled by source; never let the currently playing
            // track displace an explicit source. A shared representative is fetched once.
            var seeds = plan.SeedGroups(explicitExcluded).ToArray();
            // The final authoritative admission owns the page limit and validates provenance.
            // Fallback pages remain request-local and never add a visible station source.
            var fallbackPages = new List<(TrackInfo Seed, List<TrackInfo> Page)>(RadioFallbackSeedsPerRequest);
            var fetchedRound = new RadioFetchedRound(seeds, pages, excluded, fallbackPages);
            bool mixFailed = false;
            foreach (var seed in seeds.Select(item => item.Track).DistinctBy(track => track.Id))
            {
                request.Token.ThrowIfCancellationRequested();

                if (!starting && !PlaybackEngine.IsExplicitTrackSource(plan, seed.Id) &&
                    _audio.IsRadioExcluded(plan.StationId, owner, seed.Id)) continue;
                if (background && previous != null)
                {
                    lock (_radioGate)
                    {
                        if (_disposed || _radioRequest != request || version != _radioIntent || owner != RadioOwner ||
                            !ReferenceEquals(Station, previous) || sequence != _audio.ReplaceSequence) return;
                        SynchronizeFallbackLocked(previous);
                        int gap = BackgroundGapLocked(previous, sequence, owner, feedbackTicket);
                        int eligible = _audio.CountNovelRadioCandidates(previous, sequence, owner,
                            _audio.PreviewRadioRound(fetchedRound, plan, previous, sequence, owner));
                        if (eligible >= gap) break;
                        long? last = _recentBackgroundPrimary.TryGetValue(seed.Id, out long timestamp) ? timestamp : null;
                        if (!ShouldFetchBackgroundPrimary(gap, eligible, Environment.TickCount64, last)) continue;
                    }
                }
                try
                {
                    var page = await _youtube.GetClient().Playlists.GetRadioPageAsync(seed.GetRawId(), request.Token);
                    if (page.Count > 0)
                    {
                        plan.VaryDiscoveryPage(page, seed.Id, action);
                        pages.Add(seed.Id, page);
                    }
                    if (background && previous != null)
                    {
                        lock (_radioGate)
                            if (_radioRequest == request && version == _radioIntent && owner == RadioOwner &&
                                ReferenceEquals(Station, previous) && sequence == _audio.ReplaceSequence)
                            {
                                SynchronizeFallbackLocked(previous);
                                RecordBackgroundPrimaryLocked(seed.Id, Environment.TickCount64);
                            }
                    }
                }
                catch (Youtube.Exceptions.PlaylistUnavailableException)
                {
                    // One unavailable mix does not invalidate the other selected seeds.
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !request.IsCancellationRequested)
                {
                    mixFailed = true;
                    Log.Warn($"[Radio] Source page unavailable: {ex.GetType().Name}");
                }
            }
            if (action == RadioWork.Refreshing && previous != null && pages.Count > 0)
            {
                var ranks = _audio.CaptureRadioDiscoveryRanks(previous, sequence, owner, pages.Values);
                foreach (string key in pages.Keys.ToArray())
                    pages[key] = pages[key].OrderBy(track => ranks.GetValueOrDefault(track.Id)).ToList();
            }
            if ((append || action == RadioWork.Refreshing) && previous != null)
            {
                for (int attempt = 0; attempt < RadioFallbackSeedsPerRequest; attempt++)
                {
                    TrackInfo? seed;
                    TimeSpan budget;
                    lock (_radioGate)
                    {
                        if (_disposed || _radioRequest != request || version != _radioIntent ||
                            owner != RadioOwner || !ReferenceEquals(Station, previous)) return;
                        if (sequence != _audio.ReplaceSequence)
                        {
                            if (!background) result = RadioWork.Interrupted;
                            return;
                        }
                        if (request.IsCancellationRequested)
                        {
                            result = RadioWork.Failed;
                            return;
                        }
                        int target = BackgroundGapLocked(previous, sequence, owner, feedbackTicket);
                        if (action == RadioWork.Refreshing) target = 1;
                        int count = _audio.CountNovelRadioCandidates(previous, sequence, owner,
                            _audio.PreviewRadioRound(fetchedRound, plan, previous, sequence, owner));
                        if (count >= target) break;
                        // Fallback is optional. Leave time to commit a partial primary response.
                        budget = TimeSpan.FromSeconds(14) - System.Diagnostics.Stopwatch.GetElapsedTime(fetchStarted);
                        if (budget < TimeSpan.FromSeconds(1)) break;
                        seed = TakeFallbackSeedLocked(previous, owner, sequence);
                        if (seed == null) break;
                    }
                    using var fallbackRequest = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
                    fallbackRequest.CancelAfter(budget < TimeSpan.FromSeconds(3) ? budget : TimeSpan.FromSeconds(3));
                    try
                    {
                        var page = await _youtube.GetClient().Playlists.GetRadioPageAsync(seed.GetRawId(), fallbackRequest.Token);
                        if (page.Count > 0)
                        {
                            plan.VaryDiscoveryPage(page, seed.Id, action);
                            fallbackPages.Add((seed, page));
                        }
                    }
                    catch (OperationCanceledException) when (!request.IsCancellationRequested) { }
                    catch (Youtube.Exceptions.PlaylistUnavailableException) { }
                    catch (Exception ex) when (ex is not OperationCanceledException && !request.IsCancellationRequested)
                    {
                        mixFailed = true;
                        Log.Warn($"[Radio] Fallback page unavailable: {ex.GetType().Name}");
                    }
                }
            }

            Task<bool>? queueCommit = null;
            lock (_radioGate)
            {
                if (_disposed || _radioRequest != request || version != _radioIntent ||
                    owner != RadioOwner || !ReferenceEquals(Station, previous) ||
                    (!starting && previous?.Owner != owner)) return;

                var liveCurrent = CurrentTrack;
                if (sequence != _audio.ReplaceSequence || (starting && current?.Id != liveCurrent?.Id))
                {
                    if (!background) result = RadioWork.Interrupted;
                    return;
                }
                request.Token.ThrowIfCancellationRequested();
                // A new station has no inherited source exclusions. For a live station, mix under
                // the engine queue lock after validating the exact station/queue/current identity.
                var suggestions = starting ? fetchedRound.Mix(plan, explicitExcluded) : [];
                if (starting && suggestions.Count == 0) { result = mixFailed ? RadioWork.Failed : RadioWork.Empty; return; }
                var start = selected[0];
                if (!starting || (liveCurrent?.Id == start.Id && (IsPlaying || IsPaused) && selected.Length == 1))
                {
                    // A normal Next does not replace the station. Rebase the fetched suggestions on the
                    // live track, then validate identity and queue generation together under the queue lock.
                    var updated = _audio.UpdateRadioTail(suggestions, liveCurrent, plan, append, reset: starting,
                        expectedSequence: sequence, expectedStation: previous, owner: owner, isOwnerCurrent: () => owner == RadioOwner,
                        refillTarget: feedbackTicket == _feedbackRefillTicket ? _feedbackRefillTarget : null,
                        requireNovel: action == RadioWork.Refreshing, fetchedRound: starting ? null : fetchedRound);
                    if (updated != RadioTailUpdateResult.Applied)
                    {
                        result = updated == RadioTailUpdateResult.Empty
                            ? mixFailed ? RadioWork.Failed : RadioWork.Empty : RadioWork.Interrupted;
                        rescheduleBackground = background && allowBackgroundReschedule && updated == RadioTailUpdateResult.Stale &&
                            sequence == _audio.ReplaceSequence && liveCurrent?.Id != CurrentTrack?.Id;
                        return;
                    }
                    feedbackApplied = feedbackTicket != null;
                    var committed = Station;
                    var actualOwner = RadioOwner;
                    if (ReferenceEquals(committed, plan) && actualOwner == owner)
                    {
                        _attemptStationId = plan.StationId;
                        _attemptRound = plan.Round;
                    }
                    _radioMemory.Synchronize(committed, actualOwner);
                    if (action == RadioWork.Editing && previous != null && ReferenceEquals(committed, plan) &&
                        owner == actualOwner)
                        _radioMemory.CommitEdit(previous, plan, owner);
                    if (starting) CancelPendingLiveSync();
                    return;
                }

                CancelPendingLiveSync();
                queueCommit = _audio.StartRadioQueueAsync(selected.Concat(suggestions).ToList(), start, selected.Length, plan,
                    sequence, previous, liveCurrent?.Id, request.Token, () => owner == RadioOwner, pauseEpoch);
            }

            // Do not hide startup until the actor actually publishes the new queue.
            if (queueCommit != null)
            {
                if (!await queueCommit.ConfigureAwait(false))
                    result = RadioWork.Interrupted;
                else
                {
                    lock (_radioGate)
                    {
                        if (ReferenceEquals(Station, plan) && RadioOwner == owner)
                        {
                            _attemptStationId = plan.StationId;
                            _attemptRound = plan.Round;
                        }
                        _radioMemory.Synchronize(Station, RadioOwner);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            result = RadioWork.Failed;
        }
        catch (Exception ex)
        {
            Log.Warn($"[Radio] Mix unavailable: {ex.GetType().Name}");
            result = RadioWork.Failed;
        }
        finally
        {
            lock (_radioGate)
            {
                if (_radioRequest == request)
                {
                    _radioRequest = null;
                    int continuationTarget = 0;
                    int continuationRounds = 0;
                    bool continuationExplicit = false;
                    if (feedbackTicket == _feedbackRefillTicket)
                    {
                        var committed = Station;
                        if (!_disposed && version == _radioIntent && owner == RadioOwner &&
                            sequence == _audio.ReplaceSequence && SameRefillStation(previous, committed) &&
                            committed != null && ShouldContinueFeedbackRefill(_feedbackRefillTarget,
                                _audio.CountFutureRadioSuggestions(committed, sequence, owner),
                                _feedbackRefillRoundsRemaining, feedbackApplied))
                        {
                            continuationTarget = _feedbackRefillTarget;
                            continuationRounds = _feedbackRefillRoundsRemaining - 1;
                            continuationExplicit = _feedbackRefillWasExplicit;
                        }
                        ResetFeedbackRefillLocked();
                    }
                    bool retryable = !background && version == _radioIntent && owner == RadioOwner &&
                        ReferenceEquals(Station, previous) && (result is RadioWork.Failed or RadioWork.Empty or RadioWork.Interrupted);
                    _draft = retryable && action == RadioWork.Editing ? plan : null;
                    _pendingRadioTitle = null;
                    Work = retryable ? result : RadioWork.Idle;
                    _retry = retryable ? new(plan, action, version, owner) : null;
                    // One bounded follow-up round after an actual partial append, never
                    // retry after zero progress, failure, cancellation, or station replacement.
                    if (continuationTarget > 0 && Station is { } nextStation)
                        ScheduleFeedbackRefillLocked(nextStation, owner, continuationTarget, continuationRounds, continuationExplicit);
                    ResumeDeferredRefillLocked();
                    PublishRadio();
                }
            }

            if (rescheduleBackground && previous != null)
                ResumeStaleBackground(previous, version, sequence, owner);
        }
    }

    internal static bool IsNearRadioEnd(int queueCount, int currentIndex) =>
        currentIndex >= 0 && currentIndex < queueCount && queueCount - currentIndex <= 4;

    internal static bool ShouldMaintainRadioAfterQueueEdit(bool changed, bool playing, bool paused,
        int queueCount, int currentIndex) =>
        changed && (playing || paused) && IsNearRadioEnd(queueCount, currentIndex);

    private void ResumeStaleBackground(RadioSession previous, long version, long sequence, RadioOwnerContext owner)
    {
        lock (_radioGate)
        {
            if (_disposed || _radioRequest != null || _retry != null || Work != RadioWork.Idle ||
                version != _radioIntent || sequence != _audio.ReplaceSequence ||
                owner != RadioOwner || !ReferenceEquals(Station, previous) || !IsPlaying ||
                !IsNearRadioEnd(QueueCount, CurrentQueueIndex)) return;

            _ = FetchRadioAsync(previous with { Round = NextRadioRoundLocked(previous) }, RadioWork.Background,
                new(version, previous, previous, owner), allowBackgroundReschedule: false);
        }
    }

}
