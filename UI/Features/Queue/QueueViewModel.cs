using LMP.Core.Youtube.Music;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;

namespace LMP.UI.Features.Queue;

public sealed partial class RadioChipDisplay(string key, Guid stationId, RadioOwnerContext owner) : ObservableObject
{
    public string Key { get; } = key;
    public Guid StationId { get; } = stationId;
    public RadioOwnerContext Owner { get; } = owner;
    [ObservableProperty] public partial string Label { get; internal set; } = string.Empty;
    [ObservableProperty] public partial string? Tooltip { get; internal set; }
    [ObservableProperty] public partial string HintTitle { get; internal set; } = string.Empty;
    public bool HasHintDetail => HintDetail.Length != 0;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasHintDetail))] public partial string HintDetail { get; internal set; } = string.Empty;
    public bool HasOrigin => Origin.Length != 0;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasOrigin))] public partial string Origin { get; internal set; } = string.Empty;
    [ObservableProperty] public partial bool FromServer { get; internal set; }
    [ObservableProperty] public partial bool Frequent { get; internal set; }
    [ObservableProperty] public partial bool IsActive { get; internal set; }
    [ObservableProperty] public partial bool IsPending { get; internal set; }
    internal YtmRadioChip Chip { get; set; } = YtmRadioFilterCatalog.DefaultAllChip;
}
public sealed record RadioEndTarget(Guid StationId, RadioOwnerContext Owner);
public sealed record RadioExcludedDisplay(RadioExcludedTrack? Item, RadioDirectionExclusion? DirectionItem,
    RadioNegativeUndoTicket? UndoTicket, string Detail, string ActionLabel, string Hint)
{
    internal object Token => (object?)DirectionItem ?? Item!;
    public bool CanUndo => UndoTicket != null;
    public string Title => DirectionItem?.Title ?? Item!.Track.Title;
    // A persisted decision stores only a title and an ID. Do not mask the actual cover on a live row.
    public string? Cover => Item?.Track is { HasThumbnail: true } live ? live.ThumbnailUrl :
        DirectionItem?.Track is { HasThumbnail: true } remembered ? remembered.ThumbnailUrl :
        (DirectionItem?.Track ?? Item?.Track) is { } track && RadioAnchor.IsUsableSeed(track)
            ? ThumbnailUtils.GetDefaultVideoCover(track.GetRawId()) : null;
    public string Tooltip => $"{Title}\n{Detail}\n{Hint}";
    public string ActionName => $"{ActionLabel}: {Title}";
}

public sealed record RadioMemoryMenu(Guid StationId, RadioOwnerContext Owner, IReadOnlyList<RadioExcludedDisplay> ExcludedTracks, string ExcludedHeader)
{
    public bool HasExcluded => ExcludedTracks.Count > 0;
}
/// <summary>
/// ViewModel for the current playback queue screen.
/// Synchronizes queue items, live playback telemetry, and source playlist navigation with <see cref="PlaybackController"/>.
/// </summary>
public sealed partial class QueueViewModel : TrackListBaseViewModel
{
    private readonly PlaylistService _playlistService;
    private readonly PlaylistEditService _editService;
    private readonly Action _syncQueueOnUiDelegate;
    private readonly Action _syncSourceStateOnUiDelegate;

    private string? _activePlaylistId;
    private string? _lastStationTitle;
    private bool _isLikedSource;
    private CancellationTokenSource? _colorLoadCts;
    private TimeSpan _elapsedBeforeCurrent;
    private TimeSpan _totalQueueDuration;
    private long _lastRenderedPositionSecond = long.MinValue;
    private int _queueSyncPending;
    private volatile bool _isPageActive;
    private long _scrollLifecycleRevision;
    private readonly Lock _stationFollowGate = new();
    private RadioEndTarget? _observedStation;
    private QueueScrollRequest? _stationFollow;
    private string? _lastTrackEventId;
    private string? _resumeReplayTrackId;
    private bool _isLivePositionSubscribed;
    private bool _disposed;
    private readonly System.Collections.ObjectModel.ObservableCollection<RadioChipDisplay> _radioChips = [];
    private RadioEndTarget? _radioMemoryScope;
    private IReadOnlyList<RadioExcludedTrack> _radioExclusions = [];
    private IReadOnlyList<RadioDirectionExclusion> _radioDirectionExclusions = [];
    private RadioEndTarget? _radioIdentity;

    [ObservableProperty] public partial int CurrentTrackIndex { get; private set; } = -1;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HeaderCurrentTrackNumber)),
        NotifyPropertyChangedFor(nameof(ScrollToCurrentTooltip))]
    public partial string CurrentTrackNumberDisplay { get; private set; } = string.Empty;
    [ObservableProperty] public partial string FormattedElapsedDuration { get; private set; } = string.Empty;
    [ObservableProperty] public partial string FormattedRemainingDuration { get; private set; } = string.Empty;
    [ObservableProperty] public partial string FormattedTotalDuration { get; private set; } = string.Empty;
    [ObservableProperty]
    public partial string QueueTimeTooltip { get; private set; } = string.Empty;
    [ObservableProperty] public partial double QueueProgressRatio { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowPlaylistHeader)),
        NotifyPropertyChangedFor(nameof(ShowQueueHeader))]
    public partial bool HasSourcePlaylist { get; private set; }
    [ObservableProperty] public partial bool IsQueueMixed { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(QueueBackdropColor))]
    public partial Color? SourcePlaylistColor { get; private set; }

    protected override bool HandlesAccountChanges => false;

    public IVirtualTrackList QueueItems => Items;
    public RadioSession? RadioFeedbackStation { get; private set; }
    public long RadioFeedbackRevision { get; private set; }

    private void SetRadioFeedbackStation(RadioSession? station)
    {
        if (ReferenceEquals(RadioFeedbackStation, station)) return;
        RadioFeedbackStation = station;
        OnPropertyChanged(nameof(RadioFeedbackStation));
    }

    private void AdvanceRadioFeedbackRevision()
    {
        RadioFeedbackRevision++;
        OnPropertyChanged(nameof(RadioFeedbackRevision));
    }

    public bool IsEmpty => TotalCount == 0;
    public bool IsStartingRadioFromQueue => PlayerControl.Work == RadioWork.Starting && !HasStation && !IsEmpty;
    public bool ShowQueueTracks => !IsEmpty && !IsFilterEmpty && !IsStartingRadioFromQueue;
    public bool ShowRadioStartingView => (IsEmpty && RadioBusy) || IsStartingRadioFromQueue;
    public TrackInfo? PendingRadioSeedTrack => PlayerControl.PendingRadioSeedTrack ?? PlayerControl.CurrentTrack;
    public bool HasPendingRadioSeed => ShowRadioStartingView && PendingRadioSeedTrack != null;
    public string PendingRadioSeedTitle => PendingRadioSeedTrack?.Title ?? string.Empty;
    public string PendingRadioSeedArtist => PendingRadioSeedTrack?.Author ?? string.Empty;
    public string? PendingRadioSeedCover => PendingRadioSeedTrack?.ThumbnailUrl;
    public string HeaderCurrentTrackNumber => IsEmpty ? "0" : CurrentTrackNumberDisplay;
    public string ScrollToCurrentTooltip => $"{HeaderCurrentTrackNumber}/{TotalCount} · {L["Queue_ScrollToCurrent"]}";
    public IReadOnlyList<RadioChipDisplay> RadioChipDisplay => _radioChips;
    public bool ShowPlaylistHeader => !IsEmpty && HasSourcePlaylist && !ShowRadioTitle;
    public bool ShowQueueHeader => !HasSourcePlaylist && !ShowRadioTitle;
    public bool ShowRadioTitle => ShowEmpty || HasStation || ShowRadioStatus;
    [ObservableProperty] public partial bool HasSelectedStyles { get; private set; }
    [ObservableProperty] public partial string StyleFraction { get; private set; } = string.Empty;
    [ObservableProperty] public partial string StyleCount { get; private set; } = string.Empty;
    public bool CanChooseRadioStyle => PlayerControl.CanEditRadioFilters && (HasStation || ShowEmpty);
    public string? RadioHeaderTitle => RadioBusy
        ? PlayerControl.PendingRadioTitle ?? StationName ?? L["Radio_Title"]
        : StationName ?? PlayerControl.PendingRadioTitle ?? L["Radio_Title"];
    public IReadOnlyList<RadioExcludedTrack> RadioExclusions => _radioExclusions;
    public bool HasRadioExclusions => _radioExclusions.Count > 0 || _radioDirectionExclusions.Count > 0;
    public bool CanReloadRadio => PlayerControl.CanReloadRadio;
    public bool CanRetryRadio => PlayerControl.CanRetryRadio;
    public bool RadioBusy => PlayerControl.Work is RadioWork.Starting or RadioWork.Refreshing or RadioWork.Adding or RadioWork.Editing;
    public bool IsRadioAdding => PlayerControl.Work == RadioWork.Adding;
    public bool RadioError => PlayerControl.Work is RadioWork.Empty or RadioWork.Failed or RadioWork.Interrupted;
    public bool ShowRadioStatus => RadioBusy || RadioError;
    public bool RadioSignalActive => _isPageActive && !IsEffectivelySuspended && (RadioBusy || PlayerControl.Work == RadioWork.Background);
    public bool QueueActivity => RadioSignalActive || (_isPageActive && !IsEffectivelySuspended && LoadingSeeds);
    public bool ShowEmpty => IsEmpty && !RadioBusy;
    public bool ShowEmptyRadioState => IsEmpty && RadioError;
    public bool ShowUnanchoredRadioRetry => !HasStation && !IsEmpty && CanRetryRadio;
    public bool ShowRadioCancel => RadioBusy || (!IsEmpty && RadioError);
    public string RadioCancelLabel => L[RadioBusy ? "Radio_CancelRequest" : "Window_Close"];
    public string RadioRefreshLabel => L[CanRetryRadio ? "Radio_Retry" : "Radio_Refresh"];
    public string RadioRefreshTooltip => RadioBusy ? RadioStatus : CanRetryRadio ? RadioRetryTooltip : L["Radio_ReplaceUpcoming"];
    public string RadioRetryTooltip => PlayerControl.PendingRadioTitle is { } title
        ? string.Format(L["Radio_RetryTarget"], title) : L["Radio_Retry"];
    public string RadioMoreTooltip => RadioBusy ? RadioStatus : L["Radio_MoreHint"];
    public string QueueDownloadTooltip => L[HasStation ? "Queue_DownloadRadioHint" : "Queue_DownloadAll"];
    public string QueueSaveTooltip => L[HasStation ? "Queue_SaveRadioHint" : "Queue_SaveToPlaylist"];
    internal long RadioStatusVersion => PlayerControl.CaptureRadioIntent().Version;
    public string RadioStatusHint
    {
        get
        {
            var hint = PlayerControl.Work switch
            {
                RadioWork.Failed when PlayerControl.LastRadioIssue == RadioIssue.StyleMismatch => L["Radio_StyleMismatch"],
                RadioWork.Failed when PlayerControl.LastRadioIssue == RadioIssue.Fallback => L["Radio_FallbackHint"],
                RadioWork.Failed when PlayerControl.LastRadioIssue == RadioIssue.Timeout => L["Radio_TimeoutHint"],
                RadioWork.Failed when IsEmpty => L["Radio_StartFailedHint"],
                RadioWork.Failed => L["Radio_Unavailable"],
                RadioWork.Empty when PlayerControl.LastRadioIssue == RadioIssue.Exhausted => L["Radio_ExhaustedHint"],
                RadioWork.Empty when PlayerControl.LastRadioIssue is RadioIssue.Filtered or RadioIssue.NoEligible => L["Radio_NoEligibleHint"],
                RadioWork.Empty when PlayerControl.LastRadioIssueHasFilters => L["Radio_EmptyFilteredHint"],
                RadioWork.Empty => L[IsEmpty ? "Radio_EmptyHint" : "Radio_EmptyQueueUnchanged"],
                RadioWork.Interrupted => L["Radio_InterruptedHint"],
                _ => RadioStatus
            };
            return hint;
        }
    }
    public string RadioStatus => L[PlayerControl.Work switch
    {
        RadioWork.Starting => "Radio_Loading",
        RadioWork.Editing when PlayerControl.IsEditingRadioFilters => "Radio_Editing",
        RadioWork.Editing => "Radio_Retuning",
        RadioWork.Refreshing => "Radio_RefreshProgress",
        RadioWork.Adding or RadioWork.Background => "Radio_MoreProgress",
        RadioWork.Interrupted => "Radio_Interrupted",
        RadioWork.Empty when PlayerControl.LastRadioIssue == RadioIssue.Exhausted => "Radio_Exhausted",
        RadioWork.Empty => "Radio_Empty",
        RadioWork.Failed when PlayerControl.LastRadioIssue == RadioIssue.StyleMismatch => "Radio_StyleMismatchShort",
        RadioWork.Failed => "Radio_FailedStatus",
        _ => HasStation ? "Radio_Active" : "Radio_Idle"
    }];

    internal RadioTuneTarget? CaptureRadioTuneTarget()
    {
        var intent = PlayerControl.CaptureRadioIntent();
        return PlayerControl.CaptureRadioTuneTarget(intent, PlayerControl.CurrentTrack, playingOnly: true);
    }

    internal string GetTuneHint(RadioTuneTarget? target) => L[Shared.RadioTuneText.HintKey(PlayerControl.GetRadioTuneState(target))];

    private bool CanTuneRadio(RadioTuneTarget? target) => PlayerControl.GetRadioTuneState(target) == RadioTuneState.Ready;

    [RelayCommand(CanExecute = nameof(CanTuneRadio))]
    private Task TuneRadioAsync(RadioTuneTarget? target) => PlayerControl.TuneRadioAsync(target);

    [RelayCommand] private void CancelRadio() => PlayerControl.CancelRadioRequestAndReset();
    [RelayCommand] private Task RetryRadioAsync() => PlayerControl.RetryRadioAsync();
    [RelayCommand] private Task RadioRefreshOrRetryAsync() => CanRetryRadio ? PlayerControl.RetryRadioAsync() : PlayerControl.ReloadRadioAsync(false);
    [RelayCommand] private Task MoreRadioAsync() => PlayerControl.ReloadRadioAsync(true);
    private TrackInfo? FindQueueRadioSeed()
    {
        if (PlayerControl.CurrentTrack is { } current && RadioAnchor.IsUsableSeed(current))
            return current;

        int count = _items.TotalCount;
        for (int i = count - 1; i >= 0; i--)
        {
            var candidate = _items.GetMasterTrackAt(i);
            if (RadioAnchor.IsUsableSeed(candidate))
                return candidate;
        }
        return null;
    }

    public bool ShowRadioFooter => HasStation && !IsRadioAdding;

    public bool ShowFamiliarRadioStyle => PlayerControl.CaptureRadioIntent().Owner.IsAuthenticated;

    public string? QueueRadioSeedTitle => FindQueueRadioSeed()?.Title;

    public bool ShowStartRadioFooter =>
        !HasStation && !ShowRadioTitle && !IsEmpty && !IsFilterEmpty && FindQueueRadioSeed() != null;

    [RelayCommand]
    private Task StartRadioFromQueueAsync() => StartRadioFromQueueWithStyleAsync(null);

    [RelayCommand]
    private Task StartRadioFromQueueWithStyleAsync(string? filterCode)
    {
        if (_disposed || HasStation || FindQueueRadioSeed() is not { } seed)
            return Task.CompletedTask;

        var intent = PlayerControl.CaptureRadioIntent();
        return YtmRadioFilterCatalog.TryResolveMenuFilter(filterCode, intent.Owner.IsAuthenticated, out var filter)
            ? PlayerControl.StartRadioAsync(seed, intent, filter) : Task.CompletedTask;
    }

    [RelayCommand]
    private void ResetQueueFilter()
    {
        FilterQuery = string.Empty;
        FlushPendingFilter();
    }

    [RelayCommand]
    private async Task UndoRadioNegativeAsync(RadioNegativeUndoTicket ticket)
    {
        var scope = _radioMemoryScope;
        if (scope == null || CaptureRadioEndTarget() != scope) return;
        var result = await PlayerControl.UndoRadioNegativeAsync(ticket);
        if (result == RadioNegativeUndoResult.WriteFailed && !_disposed && CaptureRadioEndTarget() == scope &&
            AppEntry.Services.GetService<NotificationService>() is { } notif)
            await notif.ShowToastAsync("Dialog_Warning_Title", "Radio_NegativeUndoWriteFailed", NotificationSeverity.Warning, durationMs: 3000);
    }
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task ToggleRadioChipAsync(RadioChipDisplay? display)
    {
        if (display == null || !_radioChips.Contains(display)) return Task.CompletedTask;
        return ChangeStylesAsync(display.Chip.Token, null, display.StationId, display.Owner);
    }

    private Task ChangeStylesAsync(YtmFilterToken? toggle, YtmFilterToken[]? preset, Guid stationId, RadioOwnerContext owner)
    {
        if (_disposed || !_isPageActive || !CanChooseRadioStyle) return Task.CompletedTask;
        var intent = PlayerControl.CaptureRadioIntent();
        if (intent.Owner != owner || stationId != (intent.CommittedStation?.StationId ?? Guid.Empty) ||
            !ReferenceEquals(_displayAnchor, intent.CommittedStation?.Anchor))
            return Task.CompletedTask;
        if (ShowEmpty && stationId == Guid.Empty)
        {
            if (RadioError && PlayerControl.TryEditFailedStart(intent, toggle, preset))
                _seedFilters = [.. PlayerControl.CaptureFailedStartFilters(owner) ?? []];
            else
                _seedFilters = preset != null ? [.. preset] : toggle is { } clicked
                    ? YtmRadioFilterCatalog.ApplyToggle(_seedFilters, clicked) : [];
            SyncRadioChips(null, owner);
            return Task.CompletedTask;
        }
        return HasStation ? PlayerControl.EditRadioFiltersAsync(intent, toggle, preset) : Task.CompletedTask;
    }

    private void SyncRadioChips(RadioSession? station, RadioOwnerContext owner, bool force = false)
    {
        if (station == null && !ShowRadioTitle)
        {
            if (_radioChips.Count != 0) _radioChips.Clear();
            _displayAnchor = null;
            _displayServerChips = null;
            _displayCommitted = null;
            _styleSelection = [];
            return;
        }

        var stationId = station?.StationId ?? Guid.Empty;
        EnsureStyleHistory(owner);
        if (!ReferenceEquals(_displayAnchor, station?.Anchor) ||
            (_radioChips.Count != 0 && (_radioChips[0].StationId != stationId || _radioChips[0].Owner != owner)))
        {
            // Generated chips and open menu rows belong to an anchor, not merely to a station ID.
            _displayAnchor = station?.Anchor;
            _radioChips.Clear();
            CloseStylePanel();
            OnPropertyChanged(nameof(StyleAnchor));
        }
        IReadOnlyList<YtmFilterToken> committed = station?.ActiveFilters ?? PlayerControl.CaptureFailedStartFilters(owner) ?? _seedFilters;
        var pending = station == null ? null : PlayerControl.CapturePendingRadioFilters(station);
        var serverChips = station?.ServerChips;
        var selection = pending ?? committed;
        // Station and pending snapshots are immutable. Queue and feedback events
        // frequently re-publish the same inputs without changing any chip.
        bool rebuild = _radioChips.Count == 0 || !ReferenceEquals(serverChips, _displayServerChips);
        if (!rebuild && !force && ReferenceEquals(committed, _displayCommitted) &&
            ReferenceEquals(selection, _styleSelection)) return;

        if (rebuild || HasMissingChips(committed) || (pending != null && HasMissingChips(pending)))
        {
            var chips = YtmRadioFilterCatalog.MergeDisplayChips(serverChips ?? [], owner.IsAuthenticated, committed, pending);
            chips.RemoveAll(static c => c.IsDefaultAll);
            if (_radioChips.Count == 0) PrioritizeStyles(chips, owner);

            // Append new suggestions without moving existing targets under the pointer.
            var existing = _radioChips.ToDictionary(item => item.Key, StringComparer.Ordinal);
            foreach (var chip in chips)
            {
                if (!existing.TryGetValue(chip.Key, out var item))
                {
                    item = new RadioChipDisplay(chip.Key, stationId, owner);
                    _radioChips.Add(item);
                    existing.Add(item.Key, item);
                    _styleCatalog = null;
                }
                if (!chip.IsFromServer && item.Chip.IsFromServer) continue;
                if (item.Chip.Token != chip.Token || item.Chip.IsFromServer != chip.IsFromServer) _styleCatalog = null;
                item.Chip = chip;
            }
        }

        _displayServerChips = serverChips;
        _displayCommitted = committed;
        _styleSelection = selection;
        HasSelectedStyles = _styleSelection.Count != 0;
        StyleFraction = $"{_styleSelection.Count}/{YtmRadioFilterCatalog.MaxActiveFilters}";
        StyleCount = string.Format(L["Radio_StyleCount"], _styleSelection.Count, YtmRadioFilterCatalog.MaxActiveFilters);
        foreach (var item in _radioChips)
        {
            var token = item.Chip.Token!.Value;
            var selected = FindStyle(_styleSelection, token.Code);
            item.IsActive = selected.Code != null;
            item.Label = StyleLabel(token, selected.FallbackLabel ?? item.Chip.ServerLabel);
            item.IsPending = pending != null && item.IsActive != (FindStyle(committed, token.Code).Code != null);
            SetStyleHint(item, token, item.Chip.IsFromServer);
        }
        RefreshStylePanel();
    }

    internal RadioAnchor? StyleAnchor => _displayAnchor;

    private bool HasMissingChips(IReadOnlyList<YtmFilterToken> filters)
    {
        for (int i = 0; i < filters.Count; i++)
        {
            int j = 0;
            while (j < _radioChips.Count && _radioChips[j].Key != filters[i].Code) j++;
            if (j == _radioChips.Count) return true;
        }
        return false;
    }

    private static bool SameMemoryItems<T>(IReadOnlyList<T> left, IReadOnlyList<T> right) where T : class
    {
        if (ReferenceEquals(left, right)) return true;
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
            if (!ReferenceEquals(left[i], right[i])) return false;
        return true;
    }

    private void SyncRadioMemory(bool force = false) => SyncRadioMemory(PlayerControl.CaptureRadioFeedback(), force);

    private void SyncRadioMemory((RadioSession? Station, RadioOwnerContext Owner,
        IReadOnlyList<RadioExcludedTrack> Exclusions, IReadOnlyList<RadioDirectionExclusion> DirectionExclusions) feedback, bool force = false)
    {
        var scope = feedback.Station is { } station ? new RadioEndTarget(station.StationId, feedback.Owner) : null;
        bool changed = force || scope != _radioMemoryScope || !SameMemoryItems(feedback.Exclusions, _radioExclusions) ||
            !SameMemoryItems(feedback.DirectionExclusions, _radioDirectionExclusions);
        if (!changed) return;
        bool hadExclusions = HasRadioExclusions;
        _radioMemoryScope = scope;
        _radioExclusions = feedback.Exclusions;
        _radioDirectionExclusions = feedback.DirectionExclusions;
        OnPropertyChanged(nameof(RadioExclusions));
        if (hadExclusions != HasRadioExclusions) OnPropertyChanged(nameof(HasRadioExclusions));
    }

    internal RadioMemoryMenu? CreateRadioMemoryMenu(bool refresh = true)
    {
        if (refresh) SyncRadioMemory();
        if (_radioMemoryScope is not { } scope || !HasRadioExclusions || CaptureRadioEndTarget() != scope) return null;
        RadioExcludedDisplay CreateExcluded(RadioExcludedTrack? temporary, RadioDirectionExclusion? remembered)
        {
            var ticket = PlayerControl.CaptureRadioNegativeUndo(temporary, remembered);
            return new(temporary, remembered, ticket,
                L[remembered == null ? "Radio_ExclusionStationScope" : "Radio_ExclusionDirectionScope"],
                L["Radio_AllowTrack"], L[ticket == null ? "Radio_AllowTrackUnavailable" :
                    remembered == null ? "Radio_AllowTrackHint" : "Radio_ForgetDirectionHint"]);
        }
        var excluded = new List<RadioExcludedDisplay>();
        var byTrack = _radioDirectionExclusions.ToDictionary(item => item.TrackId, StringComparer.Ordinal);
        foreach (var item in _radioExclusions)
        {
            if (item.StationId != scope.StationId || item.Owner != scope.Owner) continue;
            byTrack.Remove(item.TrackId, out var remembered);
            excluded.Add(CreateExcluded(item, remembered));
        }
        foreach (var item in byTrack.Values) excluded.Add(CreateExcluded(null, item));
        return excluded.Count == 0 ? null : new(scope.StationId, scope.Owner, excluded, L["Radio_ExcludedPrompt"]);
    }
    internal bool CanUndoRadioNegative(RadioExcludedDisplay row) =>
        row.UndoTicket != null && _radioMemoryScope is { } scope && CaptureRadioEndTarget() == scope &&
        (row.Item == null || _radioExclusions.Any(candidate => ReferenceEquals(candidate, row.Item))) &&
        (row.DirectionItem == null || _radioDirectionExclusions.Any(candidate => ReferenceEquals(candidate, row.DirectionItem)));

    protected override void OnFilterApplied()
    {
        base.OnFilterApplied();
        OnPropertyChanged(nameof(ShowQueueTracks));
        OnPropertyChanged(nameof(ShowStartRadioFooter));
        OnPropertyChanged(nameof(QueueRadioSeedTitle));
    }

    private void SyncRadio()
    {
        // The radio completion can be dispatched before the coalesced queue notification.
        if (IsEmpty && !RadioBusy && HasStation && PlayerControl.CaptureRadioQueueView().Queue.Count > 0)
            SyncWithAudioQueue();
        else
            SyncRadioCore(notifyFeedback: true);
    }

    private void OnOwnerProjectionChanged()
    {
        if (_disposed) return;
        Interlocked.Increment(ref _scrollLifecycleRevision);
        RebaseStationFollow();
        _seedFilters = [];
        ResetStyleHistory();
        ResetDiscovery();
        _items.RefreshOwnerProjection();
        SyncRadioCore(notifyFeedback: true);
    }

    private void SyncRadioCore(bool notifyFeedback)
    {
        if (_disposed) return;
        var feedback = PlayerControl.CaptureRadioFeedback();
        var identity = feedback.Station is { } station ? new RadioEndTarget(station.StationId, feedback.Owner) : null;
        if (identity != _radioIdentity)
        {
            _radioIdentity = identity;
            if (identity != null && !string.IsNullOrWhiteSpace(FilterQuery))
                ResetQueueFilter();
            OnPropertyChanged(nameof(RadioIdentity));
        }
        var stationTitle = StationName;
        if (!string.Equals(_lastStationTitle, stationTitle, StringComparison.Ordinal))
        {
            bool visibilityChanged = (_lastStationTitle is null) != (stationTitle is null);
            _lastStationTitle = stationTitle;
            OnPropertyChanged(nameof(StationName));
            if (visibilityChanged)
            {
                OnPropertyChanged(nameof(HasStation));
                OnPropertyChanged(nameof(QueueBackdropColor));
            }
        }
        SyncRadioChips(feedback.Station, feedback.Owner);
        SyncRadioMemory(feedback);
        OnPropertyChanged(nameof(CanReloadRadio));
        OnPropertyChanged(nameof(CanRetryRadio));
        OnPropertyChanged(nameof(RadioBusy));
        OnPropertyChanged(nameof(RadioError));
        OnPropertyChanged(nameof(ShowRadioStatus));
        OnPropertyChanged(nameof(RadioSignalActive));
        OnPropertyChanged(nameof(QueueActivity));
        OnPropertyChanged(nameof(RadioStatus));
        OnPropertyChanged(nameof(RadioRefreshLabel));
        OnPropertyChanged(nameof(RadioRefreshTooltip));
        OnPropertyChanged(nameof(RadioRetryTooltip));
        OnPropertyChanged(nameof(RadioMoreTooltip));
        OnPropertyChanged(nameof(QueueDownloadTooltip));
        OnPropertyChanged(nameof(QueueSaveTooltip));
        if (notifyFeedback)
        {
            NotifyQueueRadioLayout();
            // Metadata-only updates can replace the immutable station without changing queue rows.
            // A different station must wait for the queue+station capture before exposing row actions.
            var shown = RadioFeedbackStation;
            var current = feedback.Station;
            SetRadioFeedbackStation(shown != null && current != null &&
                shown.StationId == current.StationId && shown.Owner == current.Owner ? current : null);
            AdvanceRadioFeedbackRevision();
            PublishPendingStationFollow();
        }
    }
    private void NotifyQueueRadioLayout()
    {
        OnPropertyChanged(nameof(ShowPlaylistHeader));
        OnPropertyChanged(nameof(ShowRadioTitle));
        OnPropertyChanged(nameof(RadioHeaderTitle));
        OnPropertyChanged(nameof(ShowQueueHeader));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(CanChooseRadioStyle));
        UpdateDiscovery();
        OnPropertyChanged(nameof(QueueBackdropColor));
        OnPropertyChanged(nameof(ShowEmptyRadioState));
        OnPropertyChanged(nameof(ShowUnanchoredRadioRetry));
        OnPropertyChanged(nameof(ShowRadioCancel));
        OnPropertyChanged(nameof(RadioCancelLabel));
        OnPropertyChanged(nameof(RadioStatusHint));
        OnPropertyChanged(nameof(IsRadioAdding));
        OnPropertyChanged(nameof(IsStartingRadioFromQueue));
        OnPropertyChanged(nameof(ShowQueueTracks));
        OnPropertyChanged(nameof(ShowRadioStartingView));
        OnPropertyChanged(nameof(HasPendingRadioSeed));
        OnPropertyChanged(nameof(PendingRadioSeedTitle));
        OnPropertyChanged(nameof(PendingRadioSeedArtist));
        OnPropertyChanged(nameof(PendingRadioSeedCover));
        OnPropertyChanged(nameof(ShowRadioFooter));
        OnPropertyChanged(nameof(ShowFamiliarRadioStyle));
        OnPropertyChanged(nameof(ShowStartRadioFooter));
        OnPropertyChanged(nameof(QueueRadioSeedTitle));
    }

    public override bool CanReorderItems => CanReorder && TotalCount > 1;

    public bool HasSourcePlaylistName => !string.IsNullOrWhiteSpace(PlayerControl.ActivePlaylistName);

    public string SourcePlaylistDisplayName =>
        !string.IsNullOrWhiteSpace(PlayerControl.ActivePlaylistName)
            ? PlayerControl.ActivePlaylistName
            : L["Nav_Playlist"];

    public string GoToPlaylistTooltip => HasSourcePlaylistName
        ? string.Format(L["Queue_GoToPlaylistNamed"], SourcePlaylistDisplayName)
        : L["Queue_GoToPlaylist"];

    public IRelayCommand ScrollToCurrentTrackCommand { get; }
    public Color? QueueBackdropColor => ShowEmpty ? null : HasStation
        ? ThemeManagerService.GetThemeColor("Accent")
        : SourcePlaylistColor ?? ThemeManagerService.GetThemeColor("Accent");
    public string? StationName => PlayerControl.RadioTitle;
    public bool HasStation => StationName != null;
    public IRelayCommand EndRadioCommand { get; }
    public RadioEndTarget? RadioIdentity => _radioIdentity;

    internal RadioEndTarget? CaptureRadioEndTarget()
    {
        var intent = PlayerControl.CaptureRadioIntent();
        return intent.CommittedStation is { } station ? new(station.StationId, intent.Owner) : null;
    }
    public IRelayCommand GoToSourcePlaylistCommand { get; }
    public IRelayCommand ClearQueueCommand { get; }
    public IRelayCommand ShuffleQueueCommand { get; }
    public IAsyncRelayCommand DownloadAllCommand { get; }
    public IAsyncRelayCommand SaveQueueToPlaylistCommand { get; }

    /// <summary>
    /// Raised when the user requests navigation to the queue's source playlist.
    /// </summary>
    public event Action<string>? NavigateToPlaylistRequested;

    internal enum QueueScrollKind { CurrentChanged, NewStation, Explicit, Shuffle, OpenQueue }
    internal readonly record struct QueueScrollInput(long RouteRevision, long SnapRevision);
    internal sealed record QueueScrollRequest(QueueScrollKind Kind, long Lifecycle, QueueScrollInput Input,
        string? TrackId, RadioEndTarget? Station = null, string? SeedId = null);

    // The view supplies a thread-safe manual-input stamp; capture it at emission, not after dispatch.
    private volatile Func<QueueScrollInput>? _captureScrollIntentRevision;
    internal Func<QueueScrollInput>? CaptureScrollIntentRevision
    {
        get => _captureScrollIntentRevision;
        set => _captureScrollIntentRevision = value;
    }
    internal event Action<QueueScrollRequest>? QueueFollowRequested;

    /// <summary>
    /// Initializes a new instance of the <see cref="QueueViewModel"/> class.
    /// </summary>
    public QueueViewModel(
        PlaylistService playlistService,
        PlaylistEditService editService,
        TrackViewModelFactory vmFactory,
        DownloadService downloads,
        PlaybackController? playerControl = null)
        : base(downloads, vmFactory, playerControl)
    {
        _playlistService = playlistService;
        _editService = editService;

        _syncQueueOnUiDelegate = SyncQueueFromPendingOnUi;
        _syncSourceStateOnUiDelegate = SyncSourcePlaylistState;
        _lastTrackEventId = PlayerControl.CurrentTrack?.Id;
        _observedStation = StationIdentity(PlayerControl.Station);

        _items.IsQueueContext = true;

        ScrollToCurrentTrackCommand = new RelayCommand(RequestScrollToCurrentTrack, () => CurrentTrackIndex >= 0);
        EndRadioCommand = new RelayCommand<RadioEndTarget>(target =>
        {
            if (target != null) PlayerControl.EndRadio(target.StationId, target.Owner);
        }, target => target != null);
        GoToSourcePlaylistCommand = new RelayCommand(GoToSourcePlaylist, () => HasSourcePlaylist);
        ClearQueueCommand = new RelayCommand(AudioClearQueue, CanClearQueue);
        ShuffleQueueCommand = new RelayCommand(AudioShuffleQueue, () => TotalCount > 1);
        DownloadAllCommand = new AsyncRelayCommand(DownloadAllAsync, () => TotalCount > 0);
        SaveQueueToPlaylistCommand = new AsyncRelayCommand(SaveQueueToPlaylistAsync, () => TotalCount > 0);

        LibService.RadioStyles.Changed += OnStyleHistoryChanged;
        PlayerControl.RadioChanged += SyncRadio;
        PlayerControl.OwnerProjectionChanged += OnOwnerProjectionChanged;
        PlayerControl.QueueChanged += OnAudioQueueChanged;
        PlayerControl.QueueShuffled += OnAudioQueueShuffled;
        PlayerControl.CurrentTrackChanged += OnCurrentTrackChanged;
        PlayerControl.PlaybackPurityChanged += OnPlaybackPurityChanged;
        _playlistService.OnPlaylistChanged += OnSourcePlaylistChanged;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;

        SyncWithAudioQueue();
        SyncSourcePlaylistState();
        IsLoading = false;
    }

    public override Task OnNavigatedToAsync()
    {
        var baseTask = base.OnNavigatedToAsync();
        Interlocked.Increment(ref _scrollLifecycleRevision);
        RebaseStationFollow();
        _isPageActive = true;
        if (ShowEmpty && !HasStation && _styleReorderDue)
        {
            _radioChips.Clear();
            SyncRadioChips(null, PlayerControl.CaptureRadioIntent().Owner);
        }
        UpdateDiscovery();
        UpdateLivePositionSubscription(IsEffectivelySuspended);
        RefreshPlaybackTiming(force: true);
        if (_isLikedSource)
            ApplyLikedAccentColor();
        if (HasStation || SourcePlaylistColor is null)
            OnPropertyChanged(nameof(QueueBackdropColor));

        return baseTask;
    }

    public override void OnNavigatedFrom()
    {
        Interlocked.Increment(ref _scrollLifecycleRevision);
        _resumeReplayTrackId = null;
        _isPageActive = false;
        LeaveDiscovery();
        UpdateLivePositionSubscription(IsEffectivelySuspended);
        base.OnNavigatedFrom();
    }

    protected override void OnSuspend(SuspendLevel level)
    {
        Interlocked.Increment(ref _scrollLifecycleRevision);
        if (IsEffectivelySuspended) ResetDiscovery();
        UpdateLivePositionSubscription(isSuspended: true);
        base.OnSuspend(level);
    }

    protected override void OnResume(SuspendLevel previousLevel)
    {
        Interlocked.Increment(ref _scrollLifecycleRevision);
        // A queue commit while hidden can publish its UI notification after restoration.
        // Observe the already committed station now, rather than treating that event as a new intent.
        RebaseStationFollow();
        // RestoreFromTray calls ForceSync after this callback. It may publish a track
        // change whose audio state was updated while hidden but whose UI event was not
        // delivered yet. That replay is not a new visible playback-follow gesture.
        string? actualTrackId = PlayerControl.CurrentTrack?.Id;
        _resumeReplayTrackId = string.Equals(actualTrackId, _lastTrackEventId, StringComparison.Ordinal)
            ? null : actualTrackId;
        base.OnResume(previousLevel);
        UpdateLivePositionSubscription(isSuspended: false);
        if (_isPageActive)
        {
            UpdateDiscovery();
            RefreshPlaybackTiming(force: true);
        }
    }

    public int GetCurrentTrackVisualIndex()
    {
        int masterIndex = CurrentTrackIndex;
        var playingId = CurrentPlayingTrack?.Id;
        if (masterIndex < 0 || string.IsNullOrEmpty(playingId))
            return -1;

        if (string.IsNullOrWhiteSpace(FilterQuery)
            && (uint)masterIndex < (uint)_items.FilteredCount
            && string.Equals(_items.GetMasterTrackAt(masterIndex)?.Id, playingId, StringComparison.Ordinal))
        {
            return masterIndex;
        }

        return _items.IndexOfTrackId(playingId);
    }

    private bool CanRequestQueueScroll => !_disposed && _isPageActive && !IsEffectivelySuspended;
    internal long ScrollLifecycleRevision => Volatile.Read(ref _scrollLifecycleRevision);

    private QueueScrollRequest CaptureScrollRequest(QueueScrollKind kind, string? trackId,
        RadioEndTarget? station = null, string? seedId = null) =>
        new(kind, ScrollLifecycleRevision, CaptureScrollIntentRevision?.Invoke() ?? default, trackId,
            station ?? StationIdentity(PlayerControl.Station), seedId);

    internal bool IsScrollRequestCurrent(QueueScrollRequest request) =>
        CanRequestQueueScroll && request.Lifecycle == ScrollLifecycleRevision &&
        request.Input == (CaptureScrollIntentRevision?.Invoke() ?? default) &&
        (request.Kind == QueueScrollKind.Explicit || string.IsNullOrWhiteSpace(FilterQuery)) &&
        (request.Kind == QueueScrollKind.NewStation || request.TrackId == PlayerControl.CurrentTrack?.Id) &&
        MatchesStation(request.Station, PlayerControl.CaptureRadioIntent().CommittedStation);

    internal bool IsFollowQueuePublished(QueueScrollRequest request) =>
        request.Station == RadioIdentity && MatchesStation(request.Station, RadioFeedbackStation);

    internal int GetFollowVisualIndex(QueueScrollRequest request)
    {
        if (request.Kind != QueueScrollKind.NewStation) return GetCurrentTrackVisualIndex();
        // The committed queue can retain the same current track, or publish the seed first.
        int current = _items.IndexOfTrackId(PlayerControl.CurrentTrack?.Id);
        return current >= 0 ? current : _items.IndexOfTrackId(request.SeedId);
    }

    private void RebaseStationFollow()
    {
        var identity = StationIdentity(PlayerControl.Station);
        lock (_stationFollowGate)
        {
            _observedStation = identity;
            _stationFollow = null;
        }
    }

    private static RadioEndTarget? StationIdentity(RadioSession? station) =>
        station?.Owner is { } owner ? new RadioEndTarget(station.StationId, owner) : null;

    private static bool MatchesStation(RadioEndTarget? identity, RadioSession? station) =>
        station?.Owner is { } owner
            ? identity != null && identity.StationId == station.StationId && identity.Owner == owner
            : identity == null;

    internal QueueScrollRequest? CaptureOpenQueueRequest() =>
        CanRequestQueueScroll && string.IsNullOrWhiteSpace(FilterQuery) && PlayerControl.CurrentTrack is { } track
            ? CaptureScrollRequest(QueueScrollKind.OpenQueue, track.Id) : null;

    private void RequestScrollToCurrentTrack()
    {
        if (!CanRequestQueueScroll || CurrentTrackIndex < 0) return;
        var request = CaptureScrollRequest(QueueScrollKind.Explicit, PlayerControl.CurrentTrack?.Id);
        if (!string.IsNullOrWhiteSpace(FilterQuery) && GetCurrentTrackVisualIndex() < 0)
            ResetQueueFilter();
        if (IsScrollRequestCurrent(request))
            QueueFollowRequested?.Invoke(request);
    }

    private void GoToSourcePlaylist()
    {
        var playlistId = _activePlaylistId;
        if (string.IsNullOrEmpty(playlistId))
            return;

        NavigateToPlaylistRequested?.Invoke(playlistId);
    }

    private bool CanClearQueue() =>
        TotalCount > 1
        || (TotalCount == 1 && (PlayerControl.CurrentTrack == null || HasSourcePlaylist));

    private void AudioClearQueue()
    {
        if (!string.IsNullOrWhiteSpace(FilterQuery))
        {
            if (TotalCount > 1)
                ClearFilterSilent();
            else
                FilterQuery = string.Empty;
        }

        PlayerControl.ClearQueue();
    }

    private void AudioShuffleQueue() => PlayerControl.ShuffleQueue();

    protected override void OnPlay(TrackInfo track)
    {
        if (_disposed) return;

        FlushPendingFilter();

        if (!string.IsNullOrWhiteSpace(FilterQuery))
        {
            var visible = GetFilteredItemsSnapshot();
            if (visible.Count > 0 && PlaybackEngine.FindTrackIndexById(visible, track.Id) >= 0)
            {
                _ = PlayerControl.ReorderQueueAndPlayAsync(visible, track);
                return;
            }
        }

        _ = PlayerControl.PlayTrackAsync(track);
    }

    protected override Task SaveMoveAsync(int fromVisualIndex, int toVisualIndex, CancellationToken ct)
    {
        PlayerControl.MoveQueueItem(fromVisualIndex, toVisualIndex);
        RecalculateQueueTimingState();
        return Task.CompletedTask;
    }

    private void UpdateLivePositionSubscription(bool isSuspended)
    {
        OnPropertyChanged(nameof(RadioSignalActive));
        OnPropertyChanged(nameof(QueueActivity));
        bool shouldSubscribe = !_disposed && _isPageActive && !isSuspended;
        if (shouldSubscribe == _isLivePositionSubscribed)
            return;

        _isLivePositionSubscribed = shouldSubscribe;
        if (shouldSubscribe)
        {
            PlayerControl.PositionChanged += OnPlayerPositionChanged;
            PlayerControl.SeekCompleted += OnPlayerSeekCompleted;
        }
        else
        {
            PlayerControl.PositionChanged -= OnPlayerPositionChanged;
            PlayerControl.SeekCompleted -= OnPlayerSeekCompleted;
        }
    }

    private void OnPlayerPositionChanged(TimeSpan position)
    {
        if (_disposed || !_isPageActive || IsEffectivelySuspended)
            return;

        if (Dispatcher.UIThread.CheckAccess())
        {
            RefreshPlaybackTiming(force: false, explicitPosition: position);
            return;
        }

        PostToUiIfAlive(() =>
        {
            if (_disposed || !_isPageActive || IsEffectivelySuspended)
                return;

            RefreshPlaybackTiming(force: false, explicitPosition: position);
        });
    }

    private void OnPlayerSeekCompleted(TimeSpan position)
    {
        if (_disposed || !_isPageActive || IsEffectivelySuspended)
            return;

        if (Dispatcher.UIThread.CheckAccess())
        {
            RefreshPlaybackTiming(force: true, explicitPosition: position);
            return;
        }

        PostToUiIfAlive(() =>
        {
            if (_disposed || !_isPageActive || IsEffectivelySuspended)
                return;

            RefreshPlaybackTiming(force: true, explicitPosition: position);
        });
    }

    protected override void OnPlayerForceSynced()
    {
        if (!_disposed && _isPageActive)
            RefreshPlaybackTiming(force: true);
    }

    private void OnCurrentTrackChanged(TrackInfo? track)
    {
        if (_disposed) return;

        var request = CaptureScrollRequest(QueueScrollKind.CurrentChanged, track?.Id);
        bool follow = CanRequestQueueScroll && string.IsNullOrWhiteSpace(FilterQuery);
        if (Dispatcher.UIThread.CheckAccess())
            HandleCurrentTrackChangedOnUi(request, follow);
        else
            Dispatcher.UIThread.Post(() => HandleCurrentTrackChangedOnUi(request, follow));
    }

    private void HandleCurrentTrackChangedOnUi(QueueScrollRequest request, bool follow)
    {
        if (_disposed) return;

        string? trackId = request.TrackId;
        bool isCurrentEvent = string.Equals(trackId, PlayerControl.CurrentTrack?.Id, StringComparison.Ordinal);
        bool changed = !string.Equals(trackId, _lastTrackEventId, StringComparison.Ordinal);
        bool replay = isCurrentEvent && _resumeReplayTrackId != null &&
            string.Equals(trackId, _resumeReplayTrackId, StringComparison.Ordinal);
        if (isCurrentEvent)
        {
            _resumeReplayTrackId = null;
            _lastTrackEventId = trackId;
        }

        RecalculateQueueTimingState();
        ClearQueueCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowStartRadioFooter));
        OnPropertyChanged(nameof(QueueRadioSeedTitle));
        AdvanceRadioFeedbackRevision();

        // Do not require the row to be published already: the view latches the request
        // until its matching queue and viewport are ready.
        if (follow && changed && !replay && trackId != null && isCurrentEvent && IsScrollRequestCurrent(request))
            QueueFollowRequested?.Invoke(request);
    }

    private void OnAudioQueueChanged()
    {
        if (_disposed) return;
        // QueueChanged is the committed mutation event, not radio metadata/continuation updates.
        // Capture without nesting the engine queue lock under the view-model gate.
        var station = PlayerControl.Station;
        lock (_stationFollowGate)
        {
            if (!MatchesStation(_observedStation, station))
            {
                var identity = StationIdentity(station);
                _observedStation = identity;
                _stationFollow = identity != null && CanRequestQueueScroll && string.IsNullOrWhiteSpace(FilterQuery)
                    ? CaptureScrollRequest(QueueScrollKind.NewStation, null, identity, station!.Anchor.SeedTrack.Id)
                    : null;
            }
        }
        if (Interlocked.CompareExchange(ref _queueSyncPending, 1, 0) != 0)
            return;

        Dispatcher.UIThread.Post(_syncQueueOnUiDelegate);
    }

    private void SyncQueueFromPendingOnUi()
    {
        if (Interlocked.Exchange(ref _queueSyncPending, 0) != 0 && !_disposed)
            SyncWithAudioQueue();
    }

    private void OnAudioQueueShuffled()
    {
        if (_disposed) return;
        var request = CaptureScrollRequest(QueueScrollKind.Shuffle, PlayerControl.CurrentTrack?.Id);
        bool follow = CanRequestQueueScroll && string.IsNullOrWhiteSpace(FilterQuery);

        PostToUiIfAlive(() =>
        {
            if (_disposed) return;
            if (Interlocked.Exchange(ref _queueSyncPending, 0) != 0)
                SyncWithAudioQueue();
            else
                AdvanceRadioFeedbackRevision();

            if (follow && IsScrollRequestCurrent(request))
                QueueFollowRequested?.Invoke(request);
        }, DispatcherPriority.Background);
    }

    private void OnPlaybackPurityChanged(string? playlistId, bool isQueuePure, bool isPlayingPure)
    {
        if (_disposed) return;

        if (Dispatcher.UIThread.CheckAccess())
            SyncSourcePlaylistState();
        else
            Dispatcher.UIThread.Post(_syncSourceStateOnUiDelegate);
    }

    private void OnLanguageChanged(object? sender, string _)
    {
        if (_disposed) return;

        OnPropertyChanged(nameof(SourcePlaylistDisplayName));
        OnPropertyChanged(nameof(HasSourcePlaylistName));
        OnPropertyChanged(nameof(GoToPlaylistTooltip));
        OnPropertyChanged(nameof(ScrollToCurrentTooltip));
        OnPropertyChanged(nameof(RadioStatus));
        OnPropertyChanged(nameof(RadioCancelLabel));
        OnPropertyChanged(nameof(RadioStatusHint));
        OnPropertyChanged(nameof(RadioRefreshLabel));
        OnPropertyChanged(nameof(RadioRefreshTooltip));
        OnPropertyChanged(nameof(RadioRetryTooltip));
        OnPropertyChanged(nameof(RadioMoreTooltip));
        OnPropertyChanged(nameof(QueueDownloadTooltip));
        OnPropertyChanged(nameof(QueueSaveTooltip));
        OnPropertyChanged(nameof(RadioHeaderTitle));
        UpdateDiscovery(refresh: true);
        SyncRadioMemory(force: true);
        var (station, owner, _, _) = PlayerControl.CaptureRadioFeedback();
        _styleCatalog = null;
        SyncRadioChips(station, owner, force: true);
        RefreshPlaybackTiming(force: true);
    }

    private void SyncSourcePlaylistState()
    {
        if (_disposed) return;

        var playlistId = PlayerControl.ActivePlaylistId;
        bool hasSource = !string.IsNullOrEmpty(playlistId);
        bool isMixed = hasSource && !PlayerControl.IsQueuePure;

        bool idChanged = !string.Equals(_activePlaylistId, playlistId, StringComparison.Ordinal);
        bool visibilityChanged = HasSourcePlaylist != hasSource;
        bool mixedChanged = IsQueueMixed != isMixed;

        _activePlaylistId = playlistId;

        if (visibilityChanged)
        {
            HasSourcePlaylist = hasSource;
            GoToSourcePlaylistCommand.NotifyCanExecuteChanged();
            ClearQueueCommand.NotifyCanExecuteChanged();
        }

        if (mixedChanged)
        {
            IsQueueMixed = isMixed;
        }

        OnPropertyChanged(nameof(SourcePlaylistDisplayName));
        OnPropertyChanged(nameof(HasSourcePlaylistName));
        OnPropertyChanged(nameof(GoToPlaylistTooltip));

        if (idChanged)
        {
            UpdateSourcePlaylistAppearance(playlistId);
        }
    }

    private void OnSourcePlaylistChanged(Core.Models.Playlist playlist)
    {
        if (_disposed || !string.Equals(playlist.Id, _activePlaylistId, StringComparison.Ordinal))
            return;

        string? colorHex = playlist.EffectiveColor;
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyPlaylistColor(colorHex);
        }
        else
        {
            string targetId = playlist.Id;
            PostToUiIfAlive(() =>
            {
                if (!_disposed && string.Equals(_activePlaylistId, targetId, StringComparison.Ordinal))
                    ApplyPlaylistColor(colorHex);
            });
        }
    }

    private void UpdateSourcePlaylistAppearance(string? playlistId)
    {
        CancelColorLoad();

        if (string.IsNullOrEmpty(playlistId))
        {
            _isLikedSource = false;
            SourcePlaylistColor = null;
            return;
        }

        if (string.Equals(playlistId, LibraryService.LikedPlaylistId, StringComparison.Ordinal))
        {
            _isLikedSource = true;
            ApplyLikedAccentColor();
            return;
        }

        _isLikedSource = false;
        var cts = _colorLoadCts = new CancellationTokenSource();
        _ = LoadSourcePlaylistMetadataAsync(playlistId, cts.Token);
    }

    private void ApplyLikedAccentColor() =>
        SourcePlaylistColor = ResolvePlaylistAccentColor(isLikedPlaylist: true, colorHex: null);

    private async Task LoadSourcePlaylistMetadataAsync(string playlistId, CancellationToken ct)
    {
        try
        {
            var playlist = await _playlistService.GetPlaylistAsync(playlistId, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || _disposed)
                return;

            string? colorHex = playlist?.EffectiveColor;
            PostToUiIfAlive(() =>
            {
                if (_disposed || ct.IsCancellationRequested || !string.Equals(_activePlaylistId, playlistId, StringComparison.Ordinal))
                    return;

                ApplyPlaylistColor(colorHex);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Debug($"[Queue] Failed to resolve playlist metadata for '{playlistId}': {ex.Message}");
        }
    }

    private void ApplyPlaylistColor(string? colorHex) =>
        SourcePlaylistColor = ResolvePlaylistAccentColor(isLikedPlaylist: false, colorHex);

    private void CancelColorLoad()
    {
        _colorLoadCts?.Cancel();
        _colorLoadCts?.Dispose();
        _colorLoadCts = null;
    }

    private void SyncWithAudioQueue()
    {
        if (_disposed) return;

        _items.RefreshOwnerProjection();
        SyncRadioCore(notifyFeedback: false);
        var (rawQueue, feedbackStation) = PlayerControl.CaptureRadioQueueView();

        if (rawQueue.Count == 0 && !string.IsNullOrWhiteSpace(FilterQuery))
        {
            ClearFilterSilent();
        }

        if (!IsQueueContentIdentical(rawQueue))
        {
            SetTracks(rawQueue, explicitOrder: null, preserveSelection: true);
        }
        else
        {
            _items.UpdatePlaybackState(PlayerControl.CurrentTrack, PlayerControl.IsPlaying);
        }

        SetRadioFeedbackStation(feedbackStation);
        RecalculateQueueTimingState(rawQueue);
        OnPropertyChanged(nameof(IsEmpty));
        if (ShowEmpty && !HasStation && _radioChips.Count == 0)
            SyncRadioChips(null, PlayerControl.CaptureRadioIntent().Owner);
        if (!IsEmpty) _seedFilters = [];
        OnPropertyChanged(nameof(ShowQueueTracks));
        NotifyQueueRadioLayout();
        OnPropertyChanged(nameof(HeaderCurrentTrackNumber));
        OnPropertyChanged(nameof(ScrollToCurrentTooltip));
        OnPropertyChanged(nameof(CanReorderItems));
        NotifyCommandStates();
        SyncSourcePlaylistState();
        AdvanceRadioFeedbackRevision();
        PublishPendingStationFollow();
    }

    private void PublishPendingStationFollow()
    {
        QueueScrollRequest? follow = null;
        lock (_stationFollowGate)
        {
            // A radio-only notification or queue-only snapshot may arrive first. Consume
            // only when the identity and the station published with the list agree.
            if (_stationFollow is { } pending && pending.Station == RadioIdentity &&
                MatchesStation(pending.Station, RadioFeedbackStation))
            {
                follow = pending;
                _stationFollow = null;
            }
        }
        if (follow != null && IsScrollRequestCurrent(follow))
            QueueFollowRequested?.Invoke(follow);
    }

    private void RecalculateQueueTimingState() => RecalculateQueueTimingState(PlayerControl.Queue);

    private void RecalculateQueueTimingState(IReadOnlyList<TrackInfo> rawQueue)
    {
        var currentTrack = PlayerControl.CurrentTrack;
        string? currentId = currentTrack?.Id;

        int currentIndex = -1;
        if (currentId != null)
        {
            int engineIndex = PlayerControl.CurrentQueueIndex;
            if ((uint)engineIndex < (uint)rawQueue.Count
                && string.Equals(rawQueue[engineIndex].Id, currentId, StringComparison.Ordinal))
            {
                currentIndex = engineIndex;
            }
            else
            {
                currentIndex = PlaybackEngine.FindTrackIndexById(rawQueue, currentId);
            }
        }

        TimeSpan total = TimeSpan.Zero;
        TimeSpan beforeCurrent = TimeSpan.Zero;

        for (int i = 0; i < rawQueue.Count; i++)
        {
            var duration = rawQueue[i].Duration;
            if (duration <= TimeSpan.Zero)
                continue;

            if (i < currentIndex)
                beforeCurrent += duration;

            total += duration;
        }

        _totalQueueDuration = total;
        _elapsedBeforeCurrent = beforeCurrent;

        if (CurrentTrackIndex != currentIndex)
        {
            CurrentTrackIndex = currentIndex;
            ScrollToCurrentTrackCommand.NotifyCanExecuteChanged();
        }

        CurrentTrackNumberDisplay = currentIndex >= 0 ? (currentIndex + 1).ToString() : "–";
        RefreshPlaybackTiming(force: true);
    }

    private void RefreshPlaybackTiming(bool force, TimeSpan? explicitPosition = null)
    {
        var rawPosition = explicitPosition ?? PlayerControl.CurrentPosition;
        var trackDuration = PlayerControl.TotalDuration;

        if (rawPosition < TimeSpan.Zero)
            rawPosition = TimeSpan.Zero;
        else if (trackDuration > TimeSpan.Zero && rawPosition > trackDuration)
            rawPosition = trackDuration;

        long positionSecond = (long)rawPosition.TotalSeconds;
        if (!force && positionSecond == _lastRenderedPositionSecond)
            return;

        _lastRenderedPositionSecond = positionSecond;

        TimeSpan elapsed = CurrentTrackIndex >= 0
            ? _elapsedBeforeCurrent + rawPosition
            : TimeSpan.Zero;

        if (elapsed > _totalQueueDuration)
            elapsed = _totalQueueDuration;

        TimeSpan remaining = _totalQueueDuration - elapsed;
        if (remaining < TimeSpan.Zero)
            remaining = TimeSpan.Zero;

        string elapsedText = FormatDuration(elapsed);
        string remainingText = FormatDuration(remaining);
        string totalText = FormatDuration(_totalQueueDuration);

        FormattedElapsedDuration = elapsedText;
        FormattedRemainingDuration = IsEmpty ? remainingText : $"-{remainingText}";
        FormattedTotalDuration = totalText;
        QueueProgressRatio = _totalQueueDuration.TotalSeconds > 0
            ? Math.Clamp(elapsed.TotalSeconds / _totalQueueDuration.TotalSeconds, 0.0, 1.0)
            : 0.0;
        QueueTimeTooltip = string.Format(L["Queue_TimeTooltip"], elapsedText, remainingText, totalText);
    }

    private static string FormatDuration(TimeSpan duration) =>
        DurationFormatter.FormatShort(duration);

    private bool IsQueueContentIdentical(IReadOnlyList<TrackInfo> rawQueue)
    {
        if (_items.TotalCount != rawQueue.Count) return false;
        for (int i = 0; i < rawQueue.Count; i++)
        {
            var existing = _items.GetMasterTrackAt(i);
            if (!ReferenceEquals(existing, rawQueue[i]))
                return false;
        }
        return true;
    }

    private void NotifyCommandStates()
    {
        ScrollToCurrentTrackCommand.NotifyCanExecuteChanged();
        ClearQueueCommand.NotifyCanExecuteChanged();
        ShuffleQueueCommand.NotifyCanExecuteChanged();
        DownloadAllCommand.NotifyCanExecuteChanged();
        SaveQueueToPlaylistCommand.NotifyCanExecuteChanged();
    }

    private Task DownloadAllAsync() => Downloads.StartDownloadsBatchAsync(PlayerControl.QueueForExport());

    /// <summary>
    /// Saves the current playback queue to a new playlist with optional binding to YouTube Music.
    /// </summary>
    private Task<Core.Models.Playlist?> SaveQueueToPlaylistAsync()
    {
        var scope = _editService.CaptureOwnerScope();
        return _editService.CreatePlaylistAsync(PlayerControl.QueueForExport(), scope);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            ResetDiscovery();
            _isPageActive = false;
            UpdateLivePositionSubscription(isSuspended: true);

            LibService.RadioStyles.Changed -= OnStyleHistoryChanged;
            PlayerControl.RadioChanged -= SyncRadio;
            PlayerControl.OwnerProjectionChanged -= OnOwnerProjectionChanged;
            PlayerControl.QueueChanged -= OnAudioQueueChanged;
            PlayerControl.QueueShuffled -= OnAudioQueueShuffled;
            PlayerControl.CurrentTrackChanged -= OnCurrentTrackChanged;
            PlayerControl.PlaybackPurityChanged -= OnPlaybackPurityChanged;
            _playlistService.OnPlaylistChanged -= OnSourcePlaylistChanged;
            LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;

            CancelColorLoad();
            SourcePlaylistColor = null;

            NavigateToPlaylistRequested = null;
            QueueFollowRequested = null;
            CaptureScrollIntentRevision = null;
        }

        base.Dispose(disposing);
    }
}