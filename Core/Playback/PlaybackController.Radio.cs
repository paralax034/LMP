using Avalonia.Threading;
using LMP.Core.Youtube.Music;

namespace LMP.Core.Playback;

internal enum RadioIssue
{
    None, Unavailable, Timeout, Fallback, StyleMismatch, EmptyPage, Filtered, NoEligible, Exhausted
}

public sealed partial class PlaybackController
{
    private CancellationTokenSource? _radioRequest;
    private string? _pendingRadioTitle;
    private TrackInfo? _pendingRadioSeedTrack;
    private long _radioIntent;
    public readonly record struct RadioIntent(long Version, RadioSession? Basis, RadioSession? CommittedStation = null,
        RadioOwnerContext Owner = default);
    private sealed record RadioRetry(RadioSession Plan, RadioWork Action, long Version, RadioOwnerContext Owner,
        bool IsFilterEdit, RadioTuneTarget? TuneTarget);
    private RadioRetry? _retry;
    private (RadioSession Basis, RadioSession Plan)? _pendingFilterEdit;
    private PlaybackEngine.RadioFilterTail? _previousFilterTail;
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
    internal bool CanReadRadioStyles(RadioOwnerContext owner) => owner == RadioOwner && DirectionOwnerResolved(owner);
    private RadioOwnerContext RadioOwner => new(_auth?.State.DisplayId, _auth?.IsAuthenticated == true);

    // The generation reference protects in-flight station gestures even across A -> B -> A.
    private bool IsRadioOwnerCurrent(RadioOwnerContext owner, TrackRegistry.OwnerScope? scope) =>
        !_disposed && owner == RadioOwner && ReferenceEquals(scope, Volatile.Read(ref _lastOwnerProjection)) &&
        (scope == null || IsOwnerProjectionCurrent(scope));

    /// <summary>A non-destructive ticket for a source lookup that may finish after another radio action.</summary>
    public RadioIntent CaptureRadioIntent()
    {
        lock (_radioGate)
        {
            var owner = RadioOwner;
            var committed = Station;
            if (committed?.Owner != owner) return new(_radioIntent, null, null, owner);
            return new(_radioIntent, committed, committed, owner);
        }
    }

    internal static bool MatchesRadioPreparation(RadioIntent intent, long currentVersion, RadioSession? basis) =>
        intent.Version == currentVersion &&
        (ReferenceEquals(intent.Basis, basis) || (intent.Basis != null && basis != null &&
            intent.Basis.StationId == basis.StationId && intent.Basis.Anchor.DirectionKey == basis.Anchor.DirectionKey));
    internal static bool MatchesCommittedRadioPlan(RadioIntent? intent, RadioSession? station) =>
        station != null && intent is { } ticket && ReferenceEquals(ticket.CommittedStation, station);

    private RadioIntent ReserveRadioIntent(bool preserveFeedbackDebt)
    {
        RadioIntent intent;
        lock (_radioGate)
        {
            intent = new(++_radioIntent, Station, Station, RadioOwner);
            // Canceling an edit restores the last committed direction. Keep only the numeric
            // refill target for that same station; canceling playback or a refill clears it.
            bool keepDebt = preserveFeedbackDebt;
            CancelRadioRequest(keepDebt);
            _retry = null;
            _pendingFilterEdit = null;
            _pendingRadioTitle = null;
            _pendingRadioSeedTrack = null;
            Work = RadioWork.Idle;
            if (keepDebt) ResumeDeferredRefillLocked();
        }
        PublishRadio();
        return intent;
    }
    internal static bool CanReloadRadioWork(RadioWork work) =>
        work is RadioWork.Idle or RadioWork.Background or RadioWork.Empty or RadioWork.Failed or RadioWork.Interrupted;

    public bool CanReloadRadio => Station?.Owner == RadioOwner && CanReloadRadioWork(Work);
    public bool CanRetryRadio
    {
        get { lock (_radioGate) return _retry is { } retry && IsRadioRetryCurrent(retry); }
    }

    private bool IsRadioRetryCurrent(RadioRetry retry) => retry.Owner == RadioOwner && retry.Version == _radioIntent &&
        (retry.TuneTarget == null || IsTuneTargetCurrent(retry.TuneTarget));
    private void DropExpiredTuneRetryLocked()
    {
        if (_retry is not { TuneTarget: not null } retry || IsRadioRetryCurrent(retry)) return;
        _retry = null;
        Work = RadioWork.Idle;
        ResumeDeferredRefillLocked();
        PublishRadio();
    }

    internal bool IsEditingRadioFilters => Work == RadioWork.Editing && _pendingFilterEdit != null;
    internal bool CanEditRadioFilters => Work != RadioWork.Starting && (Work != RadioWork.Editing || IsEditingRadioFilters);
    public string? PendingRadioTitle => _pendingRadioTitle ?? _retry?.Plan.Title;
    public TrackInfo? PendingRadioSeedTrack => _pendingRadioSeedTrack ?? _retry?.Plan.Anchor.SeedTrack;
    public RadioWork Work { get; private set; }
    private RadioIssue _radioIssue;
    private bool _radioIssueHasFilters;
    internal RadioIssue LastRadioIssue => Work is RadioWork.Empty or RadioWork.Failed ? _radioIssue : RadioIssue.None;
    internal bool LastRadioIssueHasFilters => Work is RadioWork.Empty or RadioWork.Failed && _radioIssueHasFilters;
    public RadioSession? Station => _audio.Station;

    public (RadioSession? Station, RadioOwnerContext Owner,
        IReadOnlyList<RadioExcludedTrack> Exclusions, IReadOnlyList<RadioDirectionExclusion> DirectionExclusions) CaptureRadioFeedback()
    {
        lock (_radioGate)
        {
            var owner = RadioOwner;
            var (committed, exclusions) = _audio.CaptureRadioFeedback(owner);
            return owner == RadioOwner && committed?.Owner == owner ? (committed, owner, exclusions, CaptureDirectionRowsLocked(committed, owner)) : (null, owner, [], []);
        }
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

    private void CompleteRadioExclusionLocked(RadioExclusionTicket ticket, int refillTarget)
    {
        var committed = Station;
        var owner = RadioOwner;
        if (committed?.StationId == ticket.Station.StationId && owner == ticket.Owner)
        {
            if (refillTarget > 0) ScheduleFeedbackRefillLocked(committed, owner,
                Math.Max(refillTarget, PlaybackEngine.RadioPageSize), explicitFeedback: true);
        }
        PublishRadio();
    }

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
        left.Anchor.DirectionKey == right.Anchor.DirectionKey;
    internal static bool CanRebaseFeedbackDemand(RadioSession? previous, RadioSession? committed,
        long expectedSequence, long actualSequence, RadioOwnerContext owner) =>
        previous != null && committed != null && previous.StationId == committed.StationId &&
        previous.Owner == owner && committed.Owner == owner && expectedSequence == actualSequence;

    // Automatic playback/queue maintenance must not erase a user's manual failure/retry.
    internal static bool CanResumeDeferredRefill(RadioWork work, RadioWork? retryAction,
        bool explicitFeedback) =>
        ((work == RadioWork.Idle && retryAction == null) ||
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
        if (!CanResumeDeferredRefill(Work, _retry?.Action, explicitFeedback))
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
        if (!CanResumeDeferredRefill(Work, _retry?.Action, explicitFeedback)) return;
        ClearDeferredRefillLocked();
        ScheduleFeedbackRefillLocked(committed, owner, target, explicitFeedback: explicitFeedback);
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

            _ = FetchRadioAsync(station, RadioWork.Background,
                new(version, station, station, owner), feedbackTicket: ticket);
        }
    }

    public event Action? RadioChanged;
    public event Action? RadioOpening;

    private void PublishRadio() => Dispatcher.UIThread.Post(() => RadioChanged?.Invoke());

    public void CancelRadioRequestAndReset(bool preserveFeedbackDebt = true) => _ = ReserveRadioIntent(preserveFeedbackDebt);

    public string? RadioTitle => CaptureRadioIntent().CommittedStation?.Title;
    public IReadOnlyList<TrackInfo> QueueForExport() => _audio.QueueForExport();

    public void EndRadio()
    {
        lock (_radioGate)
        {
            CancelRadioRequestAndReset(preserveFeedbackDebt: false);
            _audio.UpdateRadioTail(null, null, null, false);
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
        }
    }
    private void CancelRadioRequest(bool preserveDeferred = false)
    {
        lock (_radioGate)
        {
            var pending = _radioRequest;
            _radioRequest = null;
            ResetFeedbackRefillLocked();
            if (!preserveDeferred)
            {
                ClearDeferredRefillLocked();
                _previousFilterTail = null;
            }
            if (pending != null && Work == RadioWork.Starting) _audio.InvalidatePendingRadioStart();
            pending?.Cancel();
        }
    }

    private readonly Lock _radioGate = new();

    public Task StartRadioAsync(TrackInfo track, RadioIntent? intent = null) =>
        StartRadioAsync(track, intent, initialFilter: null);

    public Task StartRadioAsync(TrackInfo track, RadioIntent? intent, YtmFilterToken? initialFilter) =>
        RadioAnchor.IsUsableSeed(track)
            ? StartAnchoredRadioAsync(RadioAnchor.ForTrack(track), intent, initialFilter)
            : Task.CompletedTask;

    public Task StartPlaylistRadioAsync(string playlistId, string? youtubePlaylistId, string name,
        IReadOnlyList<TrackInfo> tracks, RadioIntent? intent = null, YtmFilterToken? initialFilter = null)
    {
        var ticket = intent ?? CaptureRadioIntent();
        if (ticket.Owner != RadioOwner) return Task.CompletedTask;
        var plan = PreparePlaylistRadio(playlistId, youtubePlaylistId, name, tracks, ticket.Owner, initialFilter);
        return plan is null ? Task.CompletedTask : FetchRadioAsync(plan, RadioWork.Starting, ticket);
    }

    internal static RadioSession? PreparePlaylistRadio(string playlistId, string? youtubePlaylistId, string name,
        IReadOnlyList<TrackInfo> tracks, RadioOwnerContext owner, YtmFilterToken? initialFilter)
    {
        var seed = tracks.FirstOrDefault(RadioAnchor.IsUsableSeed);
        return seed == null ? null : BuildStartingRadio(new(seed, name, "playlist:" + playlistId, playlistId, youtubePlaylistId),
            InitialFilters(owner, initialFilter));
    }

    private static YtmFilterToken[] InitialFilters(RadioOwnerContext owner, YtmFilterToken? initialFilter) =>
        initialFilter is { } token && token.Axis != YtmFilterAxis.Hidden && (!token.RequiresAuth || owner.IsAuthenticated)
            ? [token] : [];

    private Task StartAnchoredRadioAsync(RadioAnchor anchor, RadioIntent? intent, YtmFilterToken? initialFilter = null)
    {
        var ticket = intent ?? CaptureRadioIntent();
        return StartFilteredRadioAsync(anchor, ticket, InitialFilters(ticket.Owner, initialFilter));
    }

    internal Task StartDiscoveryRadioAsync(TrackInfo track, RadioIntent intent, IReadOnlyList<YtmFilterToken> selected)
    {
        if (!RadioAnchor.IsUsableSeed(track) || intent.Owner != RadioOwner) return Task.CompletedTask;
        List<YtmFilterToken> filters = [];
        foreach (var filter in selected)
        {
            if (YtmRadioFilterCatalog.TryGetKnown(filter.Code, out var token) &&
                (!token.RequiresAuth || intent.Owner.IsAuthenticated))
                filters = YtmRadioFilterCatalog.ApplyToggle(filters, token);
        }
        return StartFilteredRadioAsync(RadioAnchor.ForTrack(track), intent, [.. filters]);
    }

    private Task StartFilteredRadioAsync(RadioAnchor anchor, RadioIntent? intent, YtmFilterToken[] filters)
        => FetchRadioAsync(BuildStartingRadio(anchor, filters), RadioWork.Starting, intent);

    private static RadioSession BuildStartingRadio(RadioAnchor anchor, YtmFilterToken[] filters) => new(anchor)
    {
        ActiveFilters = filters,
        ActivePlaylistId = YtmRadioPlaylistIdBuilder.Build(anchor.SeedVideoId, anchor.BasePlaylistId, filters)
    };

    private RadioSession? PendingFilterPlanLocked(RadioSession station) =>
        _pendingFilterEdit is { } edit && ReferenceEquals(edit.Basis, station) ? edit.Plan : null;

    public IReadOnlyList<YtmFilterToken>? CapturePendingRadioFilters(RadioSession station)
    {
        lock (_radioGate)
            return ReferenceEquals(Station, station) && station.Owner == RadioOwner
                ? PendingFilterPlanLocked(station)?.ActiveFilters : null;
    }

    internal static RadioSession BuildRadioFilterEdit(RadioSession committed, RadioSession? pending,
        YtmFilterToken? toggle, TrackInfo? current, RadioSession? previous = null,
        YtmFilterToken[]? preset = null)
    {
        var basis = pending ?? committed;
        YtmFilterToken[] filters = preset ?? (toggle is { } token
            ? [.. YtmRadioFilterCatalog.ApplyToggle(basis.ActiveFilters, token)] : []);
        var anchor = committed.Anchor;
        var seed = anchor.SeedVideoId;
        if (filters.Length != 0 && !string.IsNullOrEmpty(anchor.YoutubePlaylistId))
        {
            if (YtmRadioPlaylistIdBuilder.TryParseRdatTokens(basis.ActivePlaylistId, [], out var currentSeed) && currentSeed != null)
                seed = currentSeed;
            else if (RadioAnchor.IsUsableSeed(current))
                seed = current!.GetRawId();
        }
        var playlistId = YtmRadioPlaylistIdBuilder.Build(seed, anchor.BasePlaylistId, filters);
        if (playlistId != committed.ActivePlaylistId && previous != null && ReferenceEquals(previous.Anchor, anchor) &&
            filters.Length != 0 && YtmRadioPlaylistIdBuilder.TryParseRdatTokens(previous.ActivePlaylistId, [], out var previousSeed) &&
            YtmRadioPlaylistIdBuilder.Build(previousSeed, anchor.BasePlaylistId, filters) == previous.ActivePlaylistId)
            playlistId = previous.ActivePlaylistId;

        return committed with
        {
            ActiveFilters = filters,
            ActivePlaylistId = playlistId,
            ContinuationToken = null,
            PendingFailedReseed = null
        };
    }

    internal Task EditRadioFiltersAsync(RadioIntent intent, YtmFilterToken? toggle, YtmFilterToken[]? preset)
    {
        lock (_radioGate)
        {
            var owner = RadioOwner;
            if (_disposed || !CanEditRadioFilters || Station is not { } station || station.Owner != owner || intent.Owner != owner ||
                intent.Version != _radioIntent || !ReferenceEquals(intent.CommittedStation, station) ||
                !ValidStylePreset(preset, owner) || toggle is { } token && (token.Axis == YtmFilterAxis.Hidden || token.RequiresAuth && !owner.IsAuthenticated))
                return Task.CompletedTask;

            var pending = PendingFilterPlanLocked(station);
            var previous = _previousFilterTail is { } tail && tail.MatchesStation(station, _audio.ReplaceSequence)
                ? tail.Station : null;
            var plan = BuildRadioFilterEdit(station, pending, toggle, CurrentTrack, previous, preset);
            if (plan.ActivePlaylistId == station.ActivePlaylistId)
            {
                // All on an unfiltered station, or a second click returning to the committed mix.
                if (pending != null || _retry is { IsFilterEdit: true }) ReserveRadioIntent(preserveFeedbackDebt: true);
                return Task.CompletedTask;
            }
            return FetchRadioAsync(plan, RadioWork.Editing, new(_radioIntent, station, station, owner), isFilterEdit: true);
        }
    }

    internal RadioTuneTarget? CaptureRadioTuneTarget(RadioIntent intent, TrackInfo? displayed, bool playingOnly = false, bool external = false)
    {
        lock (_radioGate)
        {
            var scope = Volatile.Read(ref _lastOwnerProjection);
            return displayed != null && intent.Version == _radioIntent && IsRadioOwnerCurrent(intent.Owner, scope)
                ? _audio.CaptureTuneTarget(intent, displayed, playingOnly, scope, external) : null;
        }
    }

    private bool IsTuneTargetCurrent(RadioTuneTarget target) =>
        IsRadioOwnerCurrent(target.Intent.Owner, target.OwnerScope) && _audio.IsTuneTargetLive(target);

    internal static RadioTuneState TuneEligibility(RadioSession station, string trackId, RadioOwnerContext owner)
    {
        if (PlaybackEngine.IsExplicitTrackSource(station, trackId)) return RadioTuneState.AlreadySeed;
        foreach (var filter in station.ActiveFilters)
            if (!YtmRadioFilterCatalog.TryGetKnown(filter.Code, out var known) || known.Axis == YtmFilterAxis.Hidden ||
                known.RequiresAuth && !owner.IsAuthenticated) return RadioTuneState.StationOnlyStyle;
        return RadioTuneState.Ready;
    }

    internal RadioTuneState GetRadioTuneState(RadioTuneTarget? target)
    {
        lock (_radioGate)
            return target?.Intent.CommittedStation is { } station && target.Intent.Version == _radioIntent &&
                CanReloadRadioWork(Work) && IsTuneTargetCurrent(target)
                ? TuneEligibility(station, target.TrackId, target.Intent.Owner) : RadioTuneState.Unavailable;
    }

    internal static RadioSession BuildRadioTunePlan(RadioSession station, TrackInfo track)
    {
        // Only configured portable filters are retained, never server chips, cursors or reseed history.
        var plan = BuildStartingRadio(RadioAnchor.ForTrack(track), [.. station.ActiveFilters]);
        return plan with { StationId = station.StationId, Owner = station.Owner };
    }

    internal Task TuneRadioAsync(RadioTuneTarget? target)
    {
        lock (_radioGate)
            return target?.Intent.CommittedStation is { } station && GetRadioTuneState(target) == RadioTuneState.Ready
                ? FetchRadioAsync(BuildRadioTunePlan(station, target.Occurrence), RadioWork.Editing, target.Intent, tuneTarget: target)
                : Task.CompletedTask;
    }

    internal static bool ConfirmsTuneStyles(RadioSession plan, string? resolvedPlaylistId)
    {
        if (plan.ActiveFilters.Count == 0) return true;
        // The general paging path tolerates missing metadata. Do not silently drop a selected
        // style when moving a station to a different seed without a matching resolved filter set.
        return resolvedPlaylistId != null && YtmRadioPlaylistIdBuilder.TryParseRdatTokens(resolvedPlaylistId, [], out var seed) &&
            (seed == null || seed == plan.Anchor.SeedVideoId) &&
            YtmRadioPlaylistIdBuilder.MatchesResolvedFilters(plan.ActivePlaylistId, resolvedPlaylistId);
    }
    public Task ReloadRadioAsync(bool more)
    {
        lock (_radioGate)
            return Station is { } station && CanReloadRadio
                ? FetchRadioAsync(station, more ? RadioWork.Adding : RadioWork.Refreshing, CaptureRadioIntent())
                : Task.CompletedTask;
    }
    private RadioRetry? FailedStartLocked(RadioOwnerContext owner) =>
        Station == null && _retry is { Action: RadioWork.Starting } retry && retry.Version == _radioIntent &&
        retry.Owner == owner && owner == RadioOwner ? retry : null;

    internal IReadOnlyList<YtmFilterToken>? CaptureFailedStartFilters(RadioOwnerContext owner)
    {
        lock (_radioGate) return FailedStartLocked(owner)?.Plan.ActiveFilters;
    }

    private static bool ValidStylePreset(YtmFilterToken[]? preset, RadioOwnerContext owner) =>
        preset == null || (preset.Length <= YtmRadioFilterCatalog.MaxActiveFilters &&
            preset.All(t => t.Axis != YtmFilterAxis.Hidden && (!t.RequiresAuth || owner.IsAuthenticated)) &&
            preset.Select(t => YtmRadioFilterCatalog.GetConflictGroup(t.Axis)).Distinct().Count() == preset.Length);

    /// <summary>Edit a failed, uncommitted start locally. Retry keeps its original track or playlist.</summary>
    internal bool TryEditFailedStart(RadioIntent intent, YtmFilterToken? toggle, YtmFilterToken[]? preset = null)
    {
        lock (_radioGate)
        {
            if (intent.Version != _radioIntent || FailedStartLocked(intent.Owner) is not { } retry) return false;
            if (toggle is { } token && (token.Axis == YtmFilterAxis.Hidden || token.RequiresAuth && !intent.Owner.IsAuthenticated))
                return false;
            if (!ValidStylePreset(preset, intent.Owner)) return false;
            var plan = BuildRadioFilterEdit(retry.Plan, null, toggle, null, preset: preset);
            _retry = retry with { Plan = plan, Version = ++_radioIntent };
        }
        PublishRadio();
        return true;
    }

    public Task RetryRadioAsync()
    {
        lock (_radioGate)
            return _retry is { } retry && IsRadioRetryCurrent(retry)
                ? FetchRadioAsync(retry.Plan, retry.Action, CaptureRadioIntent(), isFilterEdit: retry.IsFilterEdit,
                    tuneTarget: retry.TuneTarget) : Task.CompletedTask;
    }
    private static bool UsesRadioContinuation(RadioSession station, RadioWork action) =>
        action is RadioWork.Adding or RadioWork.Background or RadioWork.Refreshing &&
        !string.IsNullOrEmpty(station.ContinuationToken);

    internal const int MaxAutoReseedsPerStation = RadioSession.MaxAutoReseedsPerStation;

    internal static bool HasNovelRadioCandidate(
        IReadOnlyList<TrackInfo> pageTracks,
        IReadOnlyList<TrackInfo> queue,
        IReadOnlySet<string>? excludedIds,
        RadioDirectionSnapshot? direction,
        string anchorSeedId,
        string anchorDirectionKey)
    {
        if (pageTracks.Count == 0)
            return false;

        var existingIds = new HashSet<string>(queue.Count, StringComparer.Ordinal);
        for (int i = 0; i < queue.Count; i++)
            existingIds.Add(queue[i].Id);

        for (int i = 0; i < pageTracks.Count; i++)
        {
            var track = pageTracks[i];
            if (string.IsNullOrWhiteSpace(track.Title) || track.Id == anchorSeedId)
                continue;
            if (existingIds.Contains(track.Id))
                continue;
            if (excludedIds != null && excludedIds.Contains(track.Id))
                continue;
            if (direction != null && direction.Blocks(anchorDirectionKey, track.Id))
                continue;
            return true;
        }

        return false;
    }

    internal static (RadioSession Plan, string SeedVideoId)? SelectAutoReseedPlan(
        RadioSession station,
        IReadOnlyList<TrackInfo> queue,
        int currentIndex,
        IReadOnlySet<string>? excludedIds = null,
        RadioDirectionSnapshot? direction = null,
        string? retrySeed = null)
    {
        if (queue.Count == 0 || (retrySeed == null && station.UsedReseedVideoIds.Count >= MaxAutoReseedsPerStation))
            return null;

        var used = new HashSet<string>(station.UsedReseedVideoIds, StringComparer.Ordinal)
        {
            station.Anchor.SeedVideoId
        };

        int playedEnd = Math.Clamp(currentIndex, -1, queue.Count - 1);

        // A foreground retry can revisit exactly the failed seed, but only
        // while it remains eligible in the live queue. Ordinary reseeds never repeat it.
        if (retrySeed != null && (retrySeed == station.Anchor.SeedVideoId || !used.Contains(retrySeed)))
            return null;

        // Priority: liked played/active -> liked upcoming -> early played/active -> early upcoming.
        string? seedVideoId =
            FindCandidate(0, playedEnd, requireLiked: true)
            ?? FindCandidate(playedEnd + 1, queue.Count - 1, requireLiked: true)
            ?? FindCandidate(0, playedEnd, requireLiked: false)
            ?? FindCandidate(playedEnd + 1, queue.Count - 1, requireLiked: false);

        if (seedVideoId == null)
            return null;

        IReadOnlyList<string> nextUsed = retrySeed != null ? station.UsedReseedVideoIds :
            [.. station.UsedReseedVideoIds, seedVideoId];
        YtmFilterToken[] filters = [.. station.ActiveFilters];
        string playlistId = YtmRadioPlaylistIdBuilder.Build(seedVideoId, basePlaylistId: null, filters);
        var plan = station with
        {
            ActivePlaylistId = playlistId,
            ContinuationToken = null,
            UsedReseedVideoIds = nextUsed
        };
        return (plan, seedVideoId);

        string? FindCandidate(int startInclusive, int endInclusive, bool requireLiked)
        {
            for (int i = startInclusive; i <= endInclusive; i++)
            {
                var track = queue[i];
                if (!RadioAnchor.IsUsableSeed(track) || track.IsDisliked)
                    continue;
                if (requireLiked && !track.IsLiked)
                    continue;
                if (excludedIds != null && excludedIds.Contains(track.Id))
                    continue;
                if (direction != null && direction.Blocks(station.Anchor.DirectionKey, track.Id))
                    continue;

                string rawId = track.GetRawId();
                if (retrySeed != null ? rawId == retrySeed : !used.Contains(rawId))
                    return rawId;
            }
            return null;
        }
    }

    internal static Task<YtmRadioPage?> ReadAnchoredRadioPageAsync(IRadioMetadataProvider provider,
        RadioSession station, RadioWork action, CancellationToken ct)
    {
        if (UsesRadioContinuation(station, action))
            return provider.GetRadioContinuationAsync(station.ContinuationToken!, ct);
        if (action is RadioWork.Adding or RadioWork.Background)
            return Task.FromResult<YtmRadioPage?>(null);
        var seed = station.Anchor.SeedVideoId;
        var playlistId = station.ActivePlaylistId;
        if (playlistId.StartsWith(YtmRadioPlaylistIdBuilder.TrackMixPrefix, StringComparison.Ordinal) &&
            Youtube.Videos.VideoId.IsValid(playlistId.AsSpan(YtmRadioPlaylistIdBuilder.TrackMixPrefix.Length)))
            seed = playlistId[YtmRadioPlaylistIdBuilder.TrackMixPrefix.Length..];
        else if (YtmRadioPlaylistIdBuilder.TryParseRdatTokens(playlistId, [], out var filteredSeed) && filteredSeed != null)
            seed = filteredSeed;
        return provider.GetRadioPageAsync(new(seed, station.ActivePlaylistId), ct);
    }

    internal static async Task<YtmRadioPage?> ReadAutoReseedPageAsync(IRadioMetadataProvider provider,
        string seedVideoId, RadioSession plan, CancellationToken ct)
    {
        try
        {
            return await provider.GetRadioPageAsync(new(seedVideoId, plan.ActivePlaylistId), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Preserve earlier validated transport/attempts through a later ordinary provider failure.
            Log.Warn($"[Radio] Auto-reseed unavailable: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>
    /// Selects up to <paramref name="maxSeeds"/> candidate neighbor video IDs from an unfiltered mix
    /// when a track's filtered <c>RDAT</c> request returns only the seed row.
    /// Same-artist tracks are prioritized so the resulting station stays close to the chosen track.
    /// </summary>
    internal static List<string> SelectFilteredFallbackSeeds(
        RadioSession plan,
        IReadOnlyList<TrackInfo> unfilteredTracks,
        RadioDirectionSnapshot? direction = null,
        int maxSeeds = 3)
    {
        var anchor = plan.Anchor;
        string seedRawId = anchor.SeedVideoId;
        string? anchorChannel = anchor.SeedTrack.ChannelId;
        string anchorAuthor = anchor.SeedTrack.Author;

        var seen = new HashSet<string>(plan.UsedReseedVideoIds, StringComparer.Ordinal)
        {
            seedRawId
        };

        var sameArtist = new List<string>(maxSeeds);
        var others = new List<string>(maxSeeds);

        for (int i = 0; i < unfilteredTracks.Count; i++)
        {
            var track = unfilteredTracks[i];
            if (!RadioAnchor.IsUsableSeed(track))
                continue;
            if (direction?.Blocks(anchor.DirectionKey, track.Id) == true)
                continue;

            string rawId = track.GetRawId();
            if (!seen.Add(rawId))
                continue;

            bool matchesArtist = (!string.IsNullOrWhiteSpace(anchorChannel) &&
                                  string.Equals(anchorChannel, track.ChannelId, StringComparison.Ordinal))
                              || (!string.IsNullOrWhiteSpace(anchorAuthor) &&
                                  string.Equals(anchorAuthor, track.Author, StringComparison.OrdinalIgnoreCase));

            if (matchesArtist)
            {
                if (sameArtist.Count < maxSeeds)
                    sameArtist.Add(rawId);
            }
            else if (others.Count < maxSeeds)
            {
                others.Add(rawId);
            }

            if (sameArtist.Count >= maxSeeds)
                break;
        }

        if (sameArtist.Count < maxSeeds)
        {
            for (int i = 0; i < others.Count && sameArtist.Count < maxSeeds; i++)
                sameArtist.Add(others[i]);
        }

        return sameArtist;
    }

    internal static async Task<(RadioSession Plan, YtmRadioPage Page, RadioSession Updated, int Attempts)?>
        TryFilteredNeighborReseedAsync(
            IRadioMetadataProvider provider,
            RadioSession plan,
            RadioDirectionSnapshot? direction,
            CancellationToken ct)
    {
        if (plan.ActiveFilters.Count == 0 || ct.IsCancellationRequested)
            return null;

        string baseMixId = string.Concat(YtmRadioPlaylistIdBuilder.TrackMixPrefix, plan.Anchor.SeedVideoId);
        YtmRadioPage? unfiltered;
        try
        {
            unfiltered = await provider.GetRadioPageAsync(new(plan.Anchor.SeedVideoId, baseMixId), ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warn($"[Radio] Filtered fallback base mix unavailable: {ex.GetType().Name}");
            return null;
        }

        if (unfiltered == null || unfiltered.IsFallbackQueue || unfiltered.Tracks.Count == 0)
            return null;

        var candidates = SelectFilteredFallbackSeeds(plan, unfiltered.Tracks, direction, maxSeeds: 3);
        if (candidates.Count == 0)
            return null;

        YtmFilterToken[] filters = [.. plan.ActiveFilters];
        var used = new List<string>(plan.UsedReseedVideoIds);
        int attempts = 0;

        for (int i = 0; i < candidates.Count; i++)
        {
            if (ct.IsCancellationRequested)
                return null;

            string neighborId = candidates[i];
            attempts++;
            used.Add(neighborId);

            var neighborPlan = plan with
            {
                ActivePlaylistId = YtmRadioPlaylistIdBuilder.Build(neighborId, basePlaylistId: null, filters),
                ContinuationToken = null,
                UsedReseedVideoIds = [.. used]
            };

            var neighborPage = await ReadAutoReseedPageAsync(provider, neighborId, neighborPlan, ct)
                .ConfigureAwait(false);
            if (neighborPage == null)
                continue;

            var validated = neighborPlan.WithRadioPage(neighborPage, isContinuation: false);
            if (validated == null)
                continue;

            bool hasTrack = false;
            for (int j = 0; j < neighborPage.Tracks.Count; j++)
            {
                var t = neighborPage.Tracks[j];
                if (t.Id == plan.Anchor.SeedTrack.Id)
                    continue;
                if (direction?.Blocks(plan.Anchor.DirectionKey, t.Id) == true)
                    continue;
                hasTrack = true;
                break;
            }

            if (hasTrack)
                return (neighborPlan, neighborPage, validated, attempts);
        }

        return null;
    }

    internal static RadioWork RadioNoSuggestionsResult(bool reserveAppended, bool unavailable = false) =>
        reserveAppended ? RadioWork.Idle : unavailable ? RadioWork.Failed : RadioWork.Empty;

    internal static RadioIssue ValidateRadioPage(RadioSession plan, YtmRadioPage? page, bool continuation,
        bool tuning, out RadioSession? updated)
    {
        updated = null;
        if (page == null) return RadioIssue.Unavailable;
        if (page.IsFallbackQueue) return RadioIssue.Fallback;
        if (tuning && !ConfirmsTuneStyles(plan, page.ResolvedPlaylistId)) return RadioIssue.StyleMismatch;
        updated = plan.WithRadioPage(page, continuation);
        return updated == null ? RadioIssue.StyleMismatch : RadioIssue.None;
    }

    private async Task FetchRadioAsync(RadioSession plan, RadioWork action, RadioIntent? intent = null,
        long? feedbackTicket = null, bool isFilterEdit = false, RadioTuneTarget? tuneTarget = null)
    {
        bool starting = action == RadioWork.Starting;
        bool background = action == RadioWork.Background;
        bool append = background || action == RadioWork.Adding;
        if (action == RadioWork.Editing && !isFilterEdit && tuneTarget == null) return;
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        RadioOwnerContext owner;
        long sequence;
        int pauseEpoch;
        TrackInfo? current;
        RadioSession? previous;
        long version;
        TrackRegistry.OwnerScope? initialOwnerProjection;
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
                (tuneTarget != null && !IsTuneTargetCurrent(tuneTarget)) ||
                (action == RadioWork.Editing && intent is { } edit && !MatchesRadioPreparation(edit, _radioIntent, Station)))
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

            version = background ? _radioIntent : ++_radioIntent;
            _radioRequest = request;
            prior?.Cancel();
            _retry = null;
            _pendingFilterEdit = isFilterEdit && previous != null ? (previous, plan) : null;
            _pendingRadioTitle = background ? null : plan.Title;
            _pendingRadioSeedTrack = starting ? plan.Anchor.SeedTrack : null;
            Work = action;
            initialOwnerProjection = Volatile.Read(ref _lastOwnerProjection);
        }
        var result = RadioWork.Idle;
        RadioSession? cursorAdvanced = null;
        bool feedbackApplied = false;
        bool reserveAppended = false;
        RadioIssue issue = RadioIssue.None;
        var admission = new RadioAdmission();
        int received = 0, candidates = 0, seedRows = 0, blocked = 0, reseeds = 0, chipCount = 0, contLen = 0;
        bool fallback = false, cursor = false, isInfinite = false;
        string validation = "not-checked";
        bool usedContinuation = UsesRadioContinuation(plan, action);
        string? retryReseed = action == RadioWork.Adding ? plan.PendingFailedReseed : null;
        try
        {
            if (starting || tuneTarget?.IsExternal == true) RadioOpening?.Invoke();
            PublishRadio();
            PlaybackEngine.RadioFilterTail? cached;
            lock (_radioGate)
                cached = isFilterEdit && _previousFilterTail is { } tail && tail.Matches(plan, sequence) ? tail : null;
            if (action == RadioWork.Editing && cached == null) await request.Token.DelayNoThrowAsync(400).ConfigureAwait(false);
            if (!await LoadDirectionMemoryAsync(owner, request.Token).ConfigureAwait(false)) { result = RadioWork.Interrupted; return; }
            var provider = _radioProvider;
            var anchor = plan.Anchor;
            bool IsCurrentOwner() => IsRadioOwnerCurrent(owner, initialOwnerProjection);
            bool IsCurrentRequest() => !_disposed && _radioRequest == request && !request.IsCancellationRequested &&
                version == _radioIntent && IsCurrentOwner() && sequence == _audio.ReplaceSequence && ReferenceEquals(Station, previous);

            TrackInfo[] EligibleTracks(IReadOnlyList<TrackInfo> tracks, RadioDirectionSnapshot? direction)
            {
                received = tracks.Count;
                seedRows = blocked = 0;
                var eligible = tracks.Where(track =>
                {
                    if (track.Id == anchor.SeedTrack.Id) { seedRows++; return false; }
                    if (direction?.Blocks(anchor.DirectionKey, track.Id) == true) { blocked++; return false; }
                    return true;
                }).ToArray();
                candidates = eligible.Length;
                return eligible;
            }

            lock (_radioGate)
            {
                if (!IsCurrentRequest() || (tuneTarget != null && !IsTuneTargetCurrent(tuneTarget)))
                {
                    result = RadioWork.Interrupted;
                    return;
                }
                if (cached != null && previous != null)
                {
                    var direction = DirectionSnapshotLocked(owner);
                    var outgoing = _audio.CaptureRadioFilterTail(previous, sequence);
                    var restored = cached.RestoreSession(plan, previous);
                    var update = _audio.UpdateRadioTail(EligibleTracks(cached.Candidates, direction), CurrentTrack, restored,
                        append: false, expectedSequence: sequence, expectedStation: previous, owner: owner,
                        isOwnerCurrent: () => IsCurrentOwner() && !request.IsCancellationRequested,
                        direction: direction, strictReplace: true, replacementLimit: cached.RestoreLimit, admission: admission);
                    if (update == RadioTailUpdateResult.Applied)
                    {
                        _previousFilterTail = outgoing;
                        return;
                    }
                    if (update == RadioTailUpdateResult.Stale) { result = RadioWork.Interrupted; return; }
                }
            }

            int? target = null;
            if (append && previous != null)
            {
                lock (_radioGate)
                {
                    if (!IsCurrentRequest()) { result = RadioWork.Interrupted; return; }
                    target = (feedbackTicket == _feedbackRefillTicket ? _feedbackRefillTarget :
                        (background ? PlaybackEngine.RadioPageSize : _audio.CountFutureRadioSuggestions(previous, sequence, owner) + PlaybackEngine.RadioPageSize));
                    reserveAppended = _audio.TryFillRadioFromReserve(previous, sequence, owner, target.Value, IsCurrentOwner);
                    feedbackApplied = feedbackTicket != null && reserveAppended;
                    if (_audio.CountFutureRadioSuggestions(previous, sequence, owner) >= target) return;
                }
            }


            YtmRadioPage? page = null;
            RadioSession pagePlan = plan;
            RadioSession transportProgress = plan;
            if (append)
            {
                // Revalidate the retry's exact seed against current queue, feedback and owner.
                // If that row became stale, fall back to the ordinary continuation/reseed policy.
                if (retryReseed != null)
                {
                    lock (_radioGate)
                    {
                        if (!IsCurrentRequest()) { result = RadioWork.Interrupted; return; }
                        var (queue, index, excluded) = _audio.CaptureRadioReseedContext(plan, owner);
                        if (SelectAutoReseedPlan(plan, queue, index, excluded, DirectionSnapshotLocked(owner), retryReseed) == null)
                            retryReseed = null;
                    }
                }
                bool needReseed = retryReseed != null || string.IsNullOrEmpty(plan.ContinuationToken);
                bool fetchedAnyPage = false;

                if (!needReseed)
                {
                    fetchedAnyPage = true;
                    page = await ReadAnchoredRadioPageAsync(provider, plan, action, request.Token).ConfigureAwait(false);
                    lock (_radioGate)
                    {
                        if (!IsCurrentRequest()) { result = RadioWork.Interrupted; return; }
                        if (page != null)
                        {
                            if (plan.WithRadioPage(page, true) is { } validatedContinuation)
                            {
                                transportProgress = validatedContinuation;
                                var (queue, _, excluded) = _audio.CaptureRadioReseedContext(plan, owner);
                                var direction = DirectionSnapshotLocked(owner);
                                needReseed = !HasNovelRadioCandidate(
                                    page.Tracks, queue, excluded, direction, anchor.SeedTrack.Id, anchor.DirectionKey);
                            }
                            else
                            {
                                needReseed = true;
                            }
                        }
                    }
                }

                if (needReseed)
                {
                    const int maxReseedAttemptsPerRefill = 3;
                    for (int reseedAttempt = 0; reseedAttempt < maxReseedAttemptsPerRefill; reseedAttempt++)
                    {
                        if (request.IsCancellationRequested) { result = RadioWork.Interrupted; return; }
                        (RadioSession Plan, string SeedVideoId)? reseed;
                        lock (_radioGate)
                        {
                            if (!IsCurrentRequest()) { result = RadioWork.Interrupted; return; }
                            var (queue, currentIndex, excluded) = _audio.CaptureRadioReseedContext(pagePlan, owner);
                            var direction = DirectionSnapshotLocked(owner);
                            reseed = retryReseed == null ? null :
                                SelectAutoReseedPlan(pagePlan, queue, currentIndex, excluded, direction, retryReseed);
                            retryReseed = null;
                            reseed ??= SelectAutoReseedPlan(pagePlan, queue, currentIndex, excluded, direction);
                        }

                        if (reseed is not { } chosen)
                            break;

                        // A refill may try another seed, but only the listener may clear the selected styles.
                        reseeds++;
                        var candidatePlan = chosen.Plan;
                        usedContinuation = false;
                        fetchedAnyPage = true;
                        var candidatePage = await ReadAutoReseedPageAsync(provider, chosen.SeedVideoId, candidatePlan, request.Token)
                            .ConfigureAwait(false);

                        pagePlan = candidatePlan;
                        page = candidatePage;
                        bool hasNovel;
                        lock (_radioGate)
                        {
                            if (!IsCurrentRequest()) { result = RadioWork.Interrupted; return; }
                            var validated = candidatePage == null ? null : candidatePlan.WithRadioPage(candidatePage, false);
                            transportProgress = transportProgress.ObserveReseedAttempt(candidatePlan, validated, chosen.SeedVideoId);
                            if (validated != null && candidatePage != null)
                            {
                                var (queue, _, excluded) = _audio.CaptureRadioReseedContext(candidatePlan, owner);
                                var direction = DirectionSnapshotLocked(owner);
                                hasNovel = HasNovelRadioCandidate(
                                    candidatePage.Tracks, queue, excluded, direction, anchor.SeedTrack.Id, anchor.DirectionKey);
                            }
                            else
                            {
                                hasNovel = false;
                            }
                        }

                        if (hasNovel || candidatePage == null)
                            break;
                    }
                }

                if (!fetchedAnyPage)
                {
                    issue = RadioIssue.Exhausted;
                    result = RadioNoSuggestionsResult(reserveAppended);
                    return;
                }
            }
            else
            {
                page = await ReadAnchoredRadioPageAsync(provider, plan, action, request.Token).ConfigureAwait(false);

                // When YouTube hasn't indexed a filtered mood/energy embedding for the exact seed track,
                // it returns only the seed row (plus a dead continuation loop). Try up to 3 neighbors from
                // the track's own unfiltered mix (same artist first) while keeping the original anchor.
                if (tuneTarget == null && plan.ActiveFilters.Count > 0 && page != null && !page.IsFallbackQueue)
                {
                    RadioDirectionSnapshot? probeDirection;
                    bool needsNeighborFallback;
                    lock (_radioGate)
                    {
                        if (!IsCurrentRequest()) { result = RadioWork.Interrupted; return; }
                        probeDirection = DirectionSnapshotLocked(owner);
                        var initialEligible = EligibleTracks(page.Tracks, probeDirection);
                        needsNeighborFallback = initialEligible.Length == 0 && blocked == 0
                            && ValidateRadioPage(plan, page, continuation: false, tuning: false, out _) == RadioIssue.None;
                    }

                    if (needsNeighborFallback)
                    {
                        var fallbackHit = await TryFilteredNeighborReseedAsync(
                            provider, plan, probeDirection, request.Token).ConfigureAwait(false);
                        if (fallbackHit is { } hit)
                        {
                            pagePlan = hit.Plan;
                            page = hit.Page;
                            reseeds += hit.Attempts;
                        }
                    }
                }
            }
            Task<bool>? anchoredCommit = null;
            lock (_radioGate)
            {
                if (!IsCurrentRequest()) { result = RadioWork.Interrupted; return; }
                received = page?.Tracks.Count ?? 0;
                candidates = blocked = seedRows = 0;
                fallback = page?.IsFallbackQueue == true;
                isInfinite = page?.IsInfinite == true;
                chipCount = page?.Chips.Count ?? 0;
                contLen = page?.ContinuationToken?.Length ?? 0;
                cursor = contLen > 0;
                issue = ValidateRadioPage(pagePlan, page, usedContinuation, tuneTarget != null, out var updatedPlan);
                validation = issue == RadioIssue.StyleMismatch ? "mismatch" :
                    updatedPlan == null || usedContinuation ? "not-checked" : "accepted";
                if (page == null || updatedPlan == null)
                {
                    // Even when the last reseed failed, earlier validated cursor progress and
                    // bounded attempted IDs must survive. Never install an unvalidated transport.
                    if (append && previous != null)
                    {
                        var update = _audio.UpdateRadioTail([], CurrentTrack, transportProgress, append: true,
                            expectedSequence: sequence, expectedStation: previous, owner: owner,
                            isOwnerCurrent: () => IsCurrentOwner() && !request.IsCancellationRequested,
                            advanceContinuation: true);
                        if (update == RadioTailUpdateResult.CursorAdvanced) cursorAdvanced = Station;
                    }
                    result = RadioNoSuggestionsResult(reserveAppended, unavailable: true);
                    return;
                }
                if (append)
                    updatedPlan = updatedPlan with { PendingFailedReseed = transportProgress.PendingFailedReseed };
                var liveCurrent = CurrentTrack;
                if ((starting && current?.Id != liveCurrent?.Id) || (tuneTarget != null && !IsTuneTargetCurrent(tuneTarget)))
                {
                    result = RadioWork.Interrupted;
                    return;
                }
                var direction = DirectionSnapshotLocked(owner);
                var suggestions = EligibleTracks(page.Tracks, direction);
                if (suggestions.Length == 0)
                {
                    issue = blocked > 0 ? RadioIssue.Filtered : RadioIssue.EmptyPage;
                    if (starting) { result = RadioWork.Empty; return; }
                }

                if (starting && (liveCurrent?.Id != anchor.SeedTrack.Id || !(IsPlaying || IsPaused)))
                {
                    CancelPendingLiveSync();
                    anchoredCommit = _audio.StartRadioQueueAsync([anchor.SeedTrack, .. suggestions], anchor.SeedTrack, 1,
                        updatedPlan, sequence, previous, liveCurrent?.Id, request.Token,
                        () => IsCurrentOwner() && ReferenceEquals(direction, Volatile.Read(ref _directionSnapshot)),
                        pauseEpoch, direction: direction, metrics: admission);
                }
                else
                {
                    bool strict = action == RadioWork.Refreshing || (action == RadioWork.Editing &&
                        (previous?.ActivePlaylistId != plan.ActivePlaylistId || previous?.Anchor.DirectionKey != anchor.DirectionKey));
                    var outgoing = isFilterEdit && previous != null ? _audio.CaptureRadioFilterTail(previous, sequence) : null;
                    var update = _audio.UpdateRadioTail(suggestions, liveCurrent, updatedPlan, append, reset: starting,
                        expectedSequence: sequence, expectedStation: previous, owner: owner,
                        isOwnerCurrent: () => IsCurrentOwner() && !request.IsCancellationRequested,
                        refillTarget: target, direction: direction, strictReplace: strict,
                        requireNovel: action == RadioWork.Refreshing,
                        advanceContinuation: action != RadioWork.Editing && !starting,
                        replaceQueue: starting, tuneTarget: tuneTarget, admission: admission);
                    if (update is RadioTailUpdateResult.Empty or RadioTailUpdateResult.CursorAdvanced &&
                        suggestions.Length != 0)
                        issue = RadioIssue.NoEligible;
                    if (update == RadioTailUpdateResult.Applied)
                    {
                        feedbackApplied |= feedbackTicket != null;
                        if (starting || action == RadioWork.Editing) _previousFilterTail = outgoing;
                        if (starting) CancelPendingLiveSync();
                    }
                    else if (update == RadioTailUpdateResult.CursorAdvanced)
                    {
                        cursorAdvanced = Station;
                        result = RadioNoSuggestionsResult(reserveAppended);
                    }
                    else
                        result = update == RadioTailUpdateResult.Empty ? RadioNoSuggestionsResult(reserveAppended) : RadioWork.Interrupted;
                }
            }
            if (anchoredCommit != null && !await anchoredCommit.ConfigureAwait(false))
            {
                if (admission.AllDuplicates && !request.IsCancellationRequested)
                {
                    issue = RadioIssue.NoEligible;
                    result = RadioWork.Empty;
                }
                else result = RadioWork.Interrupted;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            issue = RadioIssue.Timeout;
            result = RadioNoSuggestionsResult(reserveAppended, unavailable: true);
        }
        catch (Exception ex)
        {
            issue = RadioIssue.Unavailable;
            Log.Warn($"[Radio] Mix unavailable: {ex.GetType().Name}");
            result = RadioNoSuggestionsResult(reserveAppended, unavailable: true);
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
                    // Explicit cancellation and supersession detach the request before cancellation.
                    // A still-owned request whose deadline expired may also return without throwing.
                    if (request.IsCancellationRequested && result == RadioWork.Interrupted)
                    {
                        issue = RadioIssue.Timeout;
                        result = RadioNoSuggestionsResult(reserveAppended, unavailable: true);
                    }
                    bool showFailure = !background && version == _radioIntent && owner == RadioOwner &&
                        (tuneTarget == null || IsTuneTargetCurrent(tuneTarget)) &&
                        ReferenceEquals(Station, cursorAdvanced ?? previous) && (result is RadioWork.Failed or RadioWork.Empty or RadioWork.Interrupted);
                    // Retry only from validated progress. A bounded refill can still have unused seeds.
                    var retryPlan = cursorAdvanced ?? plan;
                    bool retryable = showFailure;
                    if (retryable && action == RadioWork.Adding && string.IsNullOrEmpty(retryPlan.ContinuationToken))
                    {
                        var (queue, index, excluded) = _audio.CaptureRadioReseedContext(retryPlan, owner);
                        var direction = DirectionSnapshotLocked(owner);
                        retryable = (retryPlan.PendingFailedReseed is { } failedSeed &&
                                SelectAutoReseedPlan(retryPlan, queue, index, excluded, direction, failedSeed) != null) ||
                            SelectAutoReseedPlan(retryPlan, queue, index, excluded, direction) != null;
                        if (!retryable && result == RadioWork.Empty) issue = RadioIssue.Exhausted;
                    }
                    _retry = retryable ? new(retryPlan, action, version, owner, isFilterEdit, tuneTarget) : null;
                    _radioIssue = showFailure ? issue : RadioIssue.None;
                    _radioIssueHasFilters = showFailure && plan.ActiveFilters.Count > 0;
                    Log.Info($"[Radio] action={action} tune={tuneTarget != null} pid={plan.ActivePlaylistId} filters={plan.ActiveFilters.Count} validation={validation} fallback={fallback} inf={isInfinite} chips={chipCount} cursor={cursor} contLen={contLen} continuation={usedContinuation} reseeds={reseeds} parsed={received} seedRows={seedRows} directionBlocked={blocked} candidates={candidates} admitted={admission.Count} advanced={cursorAdvanced != null} reserve={reserveAppended} result={result} reason={issue} visible={showFailure} retry={retryable}");
                    _pendingRadioTitle = null;
                    _pendingRadioSeedTrack = null;
                    _pendingFilterEdit = null;
                    Work = showFailure ? result : RadioWork.Idle;
                    // One bounded follow-up round after an actual partial append, never
                    // retry after zero progress, failure, cancellation, or station replacement.
                    if (continuationTarget > 0 && Station is { } nextStation)
                        ScheduleFeedbackRefillLocked(nextStation, owner, continuationTarget, continuationRounds, continuationExplicit);
                    ResumeDeferredRefillLocked();
                    PublishRadio();
                }
                else
                {
                    Log.Info($"[Radio] action={action} result=Cancelled visible=false retry=false");
                }
            }
        }
    }

    internal static bool IsNearRadioEnd(int queueCount, int currentIndex) =>
        currentIndex >= 0 && currentIndex < queueCount && queueCount - currentIndex <= 4;

    internal static bool ShouldMaintainRadioAfterQueueEdit(bool changed, bool playing, bool paused,
        int queueCount, int currentIndex) =>
        changed && (playing || paused) && IsNearRadioEnd(queueCount, currentIndex);

}
