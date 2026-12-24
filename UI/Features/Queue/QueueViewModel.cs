using Avalonia.Media;
using Avalonia.Threading;

namespace LMP.UI.Features.Queue;

/// <summary>Presentation only; the original radio source remains the command parameter.</summary>
public sealed record RadioSourceDisplay(RadioSource Source, Guid StationId, RadioOwnerContext Owner, string Subtitle, string Help, string RemoveLabel, bool CanRemove,
    bool IsPendingAddition, bool IsPendingRemoval)
{
    public string Title => Source.Title;
    public string? Cover => Source.Cover;
    public bool IsArtist => Source.Kind == RadioSourceKind.Artist;
    public bool IsPlaylist => Source.Kind == RadioSourceKind.Playlist;
    public bool IsTrack => !IsArtist && !IsPlaylist;
    public double CoverOpacity => IsPendingRemoval ? 0.48 : IsPendingAddition ? 0.82 : 1;
    public string Tooltip => $"{Title}\n{Subtitle}\n{Help}";
}

/// <summary>A lightweight menu token; never retains a queue, source plan or track after the popup closes.</summary>
public sealed record RadioTuneTarget(string TrackId, Guid StationId, long Version, RadioOwnerContext Owner);

public sealed record RadioEndTarget(Guid StationId, RadioOwnerContext Owner);

internal sealed record RadioSourceReorderGesture(PlaybackController.RadioSourceReorderTicket Ticket,
    IReadOnlyList<RadioSourceDisplay> Displays, int SourceIndex);

/// <summary>Immutable popup row retaining the original station-memory token, never a reconstructed source.</summary>
public sealed record RadioMemoryDisplay(RadioMemoryItem Item, string Detail, string Hint, string ActionLabel, bool CanRestore)
{
    public string Title => Item.Source.Title;
    public string? Cover => Item.Source.Cover;
    public bool IsArtist => Item.Source.Kind == RadioSourceKind.Artist;
    public bool IsPlaylist => Item.Source.Kind == RadioSourceKind.Playlist;
    public bool ShowTooltipDetail => !string.IsNullOrWhiteSpace(Detail) && !string.Equals(Detail, Hint, StringComparison.Ordinal);
    public string Tooltip => $"{Title}\n{Hint}";
    public string ActionName => $"{ActionLabel}: {Title}";
}

public sealed record RadioExcludedDisplay(RadioExcludedTrack Item, string Detail, string ActionLabel, string Hint)
{
    public string Title => Item.Track.Title;
    public string? Cover => Item.Track.ThumbnailUrl;
    public string Tooltip => $"{Title}\n{Detail}\n{Hint}";
    public string ActionName => $"{ActionLabel}: {Title}";
}

public sealed record RadioMemoryMenu(Guid StationId, RadioOwnerContext Owner, bool CanRestore,
    IReadOnlyList<RadioMemoryDisplay> RemovedSources, IReadOnlyList<RadioMemoryDisplay> TrackSuggestions,
    IReadOnlyList<RadioExcludedDisplay> ExcludedTracks, string RemovedHeader, string SuggestionsHeader,
    string ExcludedHeader, string UnavailableHint)
{
    public bool HasRemoved => RemovedSources.Count > 0;
    public bool HasSuggestions => TrackSuggestions.Count > 0;
    public bool HasExcluded => ExcludedTracks.Count > 0;
    public bool ShowUnavailableHint => !CanRestore && (HasRemoved || HasSuggestions);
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
    private readonly Action _handleCurrentTrackChangedOnUiDelegate;
    private readonly Action _ensureCurrentVisibleOnUiDelegate;

    private string? _activePlaylistId;
    private string? _lastStationTitle;
    private bool _isLikedSource;
    private CancellationTokenSource? _colorLoadCts;
    private TimeSpan _elapsedBeforeCurrent;
    private TimeSpan _totalQueueDuration;
    private long _lastRenderedPositionSecond = long.MinValue;
    private int _queueSyncPending;
    private bool _isPageActive;
    private bool _isLivePositionSubscribed;
    private bool _disposed;
    private RadioSourceDisplay[] _radioSourceDisplays = [];
    private RadioSession? _sourceDisplayBasis;
    private RadioSession? _sourceDisplayCommitted;
    private RadioOwnerContext _sourceDisplayOwner;
    private RadioMemorySnapshot _radioMemory = RadioMemorySnapshot.Empty;
    private RadioEndTarget? _radioMemoryScope;
    private IReadOnlyList<RadioExcludedTrack> _radioExclusions = [];
    private RadioEndTarget? _radioIdentity;

    [ObservableProperty] public partial int CurrentTrackIndex { get; private set; } = -1;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RadioHeaderStatusTooltip)), NotifyPropertyChangedFor(nameof(HeaderCurrentTrackNumber)),
        NotifyPropertyChangedFor(nameof(ScrollToCurrentTooltip))]
    public partial string CurrentTrackNumberDisplay { get; private set; } = string.Empty;
    [ObservableProperty] public partial string FormattedElapsedDuration { get; private set; } = string.Empty;
    [ObservableProperty] public partial string FormattedRemainingDuration { get; private set; } = string.Empty;
    [ObservableProperty] public partial string FormattedTotalDuration { get; private set; } = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RadioHeaderStatusTooltip))]
    public partial string QueueTimeTooltip { get; private set; } = string.Empty;
    [ObservableProperty] public partial double QueueProgressRatio { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowPlaylistHeader)), NotifyPropertyChangedFor(nameof(ShowPendingRadioTitle)),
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
    public bool ShowQueueTracks => !IsEmpty && !IsFilterEmpty;
    public string HeaderCurrentTrackNumber => IsEmpty ? "0" : CurrentTrackNumberDisplay;
    public string ScrollToCurrentTooltip => $"{HeaderCurrentTrackNumber}/{TotalCount} · {L["Queue_ScrollToCurrent"]}";
    public IReadOnlyList<RadioSource> RadioSources => PlayerControl.EditingStation?.Sources ?? [];
    public IReadOnlyList<RadioSourceDisplay> RadioSourceDisplays => _radioSourceDisplays;
    public bool ShowPlaylistHeader => HasSourcePlaylist && !HasStation && !ShowInitialHeaderStatus && !ShowPendingRadioTitle;
    public bool ShowQueueHeader => !HasSourcePlaylist && !HasStation && !ShowInitialHeaderStatus && !ShowPendingRadioTitle;
    public bool ShowPendingRadioTitle => ShowRadioStatus && !HasStation && IsEmpty;
    public bool CanRemoveSource => RadioSources.Count > 1;
    public bool CanReorderRadioSources => PlayerControl.CanReorderRadioSources;

    internal RadioSourceReorderGesture? CaptureSourceReorder(RadioSourceDisplay display)
    {
        if (PlayerControl.CaptureRadioSourceReorder() is not { } ticket) return null;
        var displays = _radioSourceDisplays;
        var sources = ticket.Station.Sources;
        if (displays.Length != sources.Count) return null;

        int sourceIndex = -1;
        for (int i = 0; i < displays.Length; i++)
        {
            var candidate = displays[i];
            if (!ReferenceEquals(candidate.Source, sources[i]) || candidate.StationId != ticket.Station.StationId ||
                candidate.Owner != ticket.Owner || candidate.IsPendingAddition || candidate.IsPendingRemoval)
                return null;
            if (ReferenceEquals(candidate, display)) sourceIndex = i;
        }
        return sourceIndex >= 0 ? new(ticket, displays, sourceIndex) : null;
    }

    internal bool IsSourceReorderCurrent(RadioSourceReorderGesture gesture) =>
        ReferenceEquals(gesture.Displays, _radioSourceDisplays) &&
        PlayerControl.CaptureRadioSourceReorder() is { } current &&
        ReferenceEquals(current.Station, gesture.Ticket.Station) && current == gesture.Ticket;

    internal bool TryCommitSourceReorder(RadioSourceReorderGesture gesture, int destinationIndex)
    {
        if ((uint)destinationIndex >= (uint)gesture.Displays.Count || destinationIndex == gesture.SourceIndex ||
            !ReferenceEquals(gesture.Displays, _radioSourceDisplays)) return false;

        if (!PlayerControl.TryReorderRadioSource(gesture.Ticket, gesture.Displays[gesture.SourceIndex].Source.Key, destinationIndex))
            return false;

        // Publish the exact new order before the drag preview is rendered at its old positions.
        SyncRadioSourceDisplays();
        OnPropertyChanged(nameof(CanReorderRadioSources));
        return true;
    }
    public bool HasPendingSources => !ReferenceEquals(PlayerControl.EditingStation, PlayerControl.Station);
    public RadioMemorySnapshot RadioMemory => _radioMemory;
    public IReadOnlyList<RadioExcludedTrack> RadioExclusions => _radioExclusions;
    public bool HasRadioMemory => _radioMemory.RemovedSources.Count > 0 || _radioMemory.TrackSuggestions.Count > 0;
    public bool HasRadioExclusions => _radioExclusions.Count > 0;
    public string SourceListTooltip => string.Format(L["Radio_StationSources"], StationName);
    public bool CanReloadRadio => PlayerControl.CanReloadRadio;
    public bool RadioBusy => PlayerControl.Work is RadioWork.Starting or RadioWork.Refreshing or RadioWork.Adding or RadioWork.Editing;
    public bool RadioError => PlayerControl.Work is RadioWork.Empty or RadioWork.Failed or RadioWork.Interrupted;
    public bool ShowRadioStatus => RadioBusy || RadioError;
    public bool ShowHeaderRadioStatus => ShowRadioStatus && !IsEmpty;
    public bool ShowInitialHeaderStatus => ShowHeaderRadioStatus && !HasStation;
    public bool ShowStationHeaderStatus => HasStation && (ShowHeaderRadioStatus || LoadingTail);
    public bool LoadingTail => PlayerControl.Work == RadioWork.Background;
    public bool QueueActivity => RadioBusy || LoadingTail;
    public bool ShowEmpty => IsEmpty && !ShowRadioStatus;
    public bool ShowEmptyRadioState => IsEmpty && ShowRadioStatus;
    public string RadioDismissLabel => L[RadioError ? "Window_Close" : "Common_Cancel"];
    public string? PendingRadioTitle => PlayerControl.PendingRadioTitle;
    public string RadioHeaderStatusTooltip => IsEmpty ? RadioStatusHint : $"{RadioStatusHint}\n{CurrentTrackNumberDisplay}/{TotalCount} · {QueueTimeTooltip}";
    public string RadioStatusHint
    {
        get
        {
            var hint = PlayerControl.Work switch
            {
                RadioWork.Failed when IsEmpty => L["Radio_StartFailedHint"],
                RadioWork.Failed => L["Radio_Unavailable"],
                RadioWork.Empty => L["Radio_EmptyHint"],
                RadioWork.Interrupted => L["Radio_InterruptedHint"],
                _ => RadioStatus
            };
            return RadioError && HasPendingSources ? $"{hint} {L["Radio_PendingSources"]}" : hint;
        }
    }
    public string RadioStatus => L[PlayerControl.Work switch
    {
        RadioWork.Editing => "Radio_Editing",
        RadioWork.Refreshing => "Radio_RefreshProgress",
        RadioWork.Adding or RadioWork.Background => "Radio_MoreProgress",
        RadioWork.Failed or RadioWork.Empty or RadioWork.Interrupted when HasPendingSources => "Radio_DraftNotApplied",
        RadioWork.Interrupted => "Radio_Interrupted",
        RadioWork.Empty => "Radio_Empty",
        RadioWork.Failed => "Radio_FailedStatus",
        _ => "Radio_Loading"
    }];

    internal RadioTuneTarget? CaptureRadioTuneTarget()
    {
        var intent = PlayerControl.CaptureRadioIntent();
        return intent.CommittedStation is { } station && PlayerControl.CurrentTrack is { } track && RadioSource.IsUsableSeed(track)
            ? new(track.Id, station.StationId, intent.Version, intent.Owner) : null;
    }

    private static bool CanTuneRadio(RadioTuneTarget? target) => target is not null;

    [RelayCommand(CanExecute = nameof(CanTuneRadio))]
    private Task TuneRadioAsync(RadioTuneTarget? target)
    {
        if (target is null || PlayerControl.CurrentTrack is not { } track || track.Id != target.TrackId)
            return Task.CompletedTask;

        var intent = PlayerControl.CaptureRadioIntent();
        return intent.Version == target.Version && intent.Owner == target.Owner && intent.CommittedStation?.StationId == target.StationId
            ? PlayerControl.TuneRadioAsync(track, intent) : Task.CompletedTask;
    }

    [RelayCommand] private void CancelRadio() => PlayerControl.CancelRadioRequestAndReset();
    [RelayCommand] private Task RetryRadioAsync() => PlayerControl.RetryRadioAsync();
    [RelayCommand] private Task RefreshRadioAsync() => PlayerControl.ReloadRadioAsync(false);
    [RelayCommand] private Task MoreRadioAsync() => PlayerControl.ReloadRadioAsync(true);
    [RelayCommand]
    private void ResetQueueFilter()
    {
        FilterQuery = string.Empty;
        FlushPendingFilter();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RestoreRadioMemoryAsync(RadioMemoryItem item) => PlayerControl.RestoreRadioMemoryAsync(item);
    [RelayCommand]
    private void UndoRadioExclusion(RadioExcludedTrack item) => PlayerControl.UndoRadioExclusion(item);
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RemoveSourceAsync(RadioSourceDisplay display)
    {
        if (display == null || !display.CanRemove) return Task.CompletedTask;
        var intent = PlayerControl.CaptureRadioIntent();
        if (intent.Owner != display.Owner || intent.CommittedStation?.StationId != display.StationId ||
            intent.Basis is not { } basis || basis.StationId != display.StationId || basis.Sources.Count < 2 ||
            !basis.Sources.Any(source => ReferenceEquals(source, display.Source))) return Task.CompletedTask;
        return PlayerControl.EditRadioAsync([display.Source], true, intent);
    }

    private string DescribeRadioSource(RadioSource source) => source.Kind switch
    {
        RadioSourceKind.Playlist => $"{L["Nav_Playlist"]} · {L.GetPlural("Playlist_TracksCount", source.Tracks.Count)}",
        RadioSourceKind.Artist => L["Radio_SourceArtist"],
        _ => string.IsNullOrWhiteSpace(source.Tracks[0].Author)
            ? L["Radio_SourceTrack"] : $"{L["Radio_SourceTrack"]} · {source.Tracks[0].Author}"
    };

    private void SyncRadioSourceDisplays(bool force = false)
    {
        // Capture the source basis and owner together, not across independent station reads.
        var intent = PlayerControl.CaptureRadioIntent();
        var committed = intent.CommittedStation;
        var basis = intent.Basis;
        if (!force && ReferenceEquals(basis, _sourceDisplayBasis) && ReferenceEquals(committed, _sourceDisplayCommitted) &&
            intent.Owner == _sourceDisplayOwner) return;
        _sourceDisplayBasis = basis;
        _sourceDisplayCommitted = committed;
        _sourceDisplayOwner = intent.Owner;
        Guid stationId = basis?.StationId ?? committed?.StationId ?? Guid.Empty;
        var sources = basis?.Sources ?? [];
        var committedSources = committed?.Sources ?? [];
        bool hasDraft = !ReferenceEquals(basis, committed);
        var existing = new Dictionary<RadioSource, RadioSourceDisplay>(ReferenceEqualityComparer.Instance);
        foreach (var display in _radioSourceDisplays) existing[display.Source] = display;
        var displays = new List<RadioSourceDisplay>(sources.Count);
        var committedKeys = hasDraft ? committedSources.Select(source => source.Key).ToHashSet(StringComparer.Ordinal) : null;
        var draftKeys = hasDraft ? sources.Select(source => source.Key).ToHashSet(StringComparer.Ordinal) : null;

        void AddDisplay(RadioSource source, bool pendingAddition, bool pendingRemoval)
        {
            bool canRemove = !pendingRemoval && sources.Count > 1;
            string subtitle = DescribeRadioSource(source);
            string removeLabel = L[pendingRemoval ? "Radio_SourceRemovalPending" : canRemove ? "Radio_SourceRemoveAction" : "Radio_SourceLast"];
            string help = pendingRemoval ? L["Radio_SourcePendingRemoval"] :
                canRemove ? L["Radio_SourceHelp"] : L["Radio_LastSourceHint"];
            if (pendingAddition) help = $"{L["Radio_SourcePendingAddition"]}\n{help}";
            displays.Add(existing.TryGetValue(source, out var old) && old.StationId == stationId && old.Owner == intent.Owner &&
                old.Subtitle == subtitle && old.Help == help && old.RemoveLabel == removeLabel && old.CanRemove == canRemove &&
                old.IsPendingAddition == pendingAddition && old.IsPendingRemoval == pendingRemoval
                ? old : new(source, stationId, intent.Owner, subtitle, help, removeLabel, canRemove, pendingAddition, pendingRemoval));
        }

        // Represent the intended order, then retain any committed sources awaiting removal.
        foreach (var source in sources)
            AddDisplay(source, committedKeys != null && !committedKeys.Contains(source.Key), pendingRemoval: false);
        if (draftKeys != null)
            foreach (var source in committedSources)
                if (!draftKeys.Contains(source.Key)) AddDisplay(source, pendingAddition: false, pendingRemoval: true);

        if (displays.Count == _radioSourceDisplays.Length)
        {
            bool identical = true;
            for (int i = 0; i < displays.Count; i++)
            {
                if (ReferenceEquals(displays[i], _radioSourceDisplays[i])) continue;
                identical = false;
                break;
            }
            if (identical) return;
        }
        _radioSourceDisplays = displays.ToArray();
        OnPropertyChanged(nameof(RadioSourceDisplays));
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

    private void SyncRadioMemory((RadioSession? Station, RadioOwnerContext Owner, RadioMemorySnapshot Memory,
        IReadOnlyList<RadioExcludedTrack> Exclusions) feedback, bool force = false)
    {
        var scope = feedback.Station is { } station ? new RadioEndTarget(station.StationId, feedback.Owner) : null;
        var next = feedback.Memory;
        var exclusions = feedback.Exclusions;
        bool scopeChanged = scope != _radioMemoryScope;
        bool memoryChanged = force || scopeChanged || next.StationId != _radioMemory.StationId || next.CanRestore != _radioMemory.CanRestore ||
            !SameMemoryItems(next.RemovedSources, _radioMemory.RemovedSources) ||
            !SameMemoryItems(next.TrackSuggestions, _radioMemory.TrackSuggestions);
        bool exclusionsChanged = force || scopeChanged || !SameMemoryItems(exclusions, _radioExclusions);
        if (!memoryChanged && !exclusionsChanged) return;

        bool hadMemory = HasRadioMemory;
        bool hadExclusions = HasRadioExclusions;
        _radioMemoryScope = scope;
        _radioMemory = next;
        _radioExclusions = exclusions;
        if (memoryChanged)
        {
            OnPropertyChanged(nameof(RadioMemory));
            if (hadMemory != HasRadioMemory) OnPropertyChanged(nameof(HasRadioMemory));
        }
        if (exclusionsChanged)
        {
            OnPropertyChanged(nameof(RadioExclusions));
            if (hadExclusions != HasRadioExclusions) OnPropertyChanged(nameof(HasRadioExclusions));
        }
    }

    internal RadioMemoryMenu? CreateRadioMemoryMenu(bool exclusionsOnly, bool refresh = true)
    {
        if (refresh) SyncRadioMemory();
        var snapshot = _radioMemory;
        if (_radioMemoryScope is not { } scope || !(exclusionsOnly ? HasRadioExclusions : HasRadioMemory)) return null;
        Guid stationId = scope.StationId;
        bool canRestore = snapshot.StationId == stationId && snapshot.CanRestore;

        RadioMemoryDisplay CreateItem(RadioMemoryItem item, bool removed)
        {
            string detail = item.Source.Kind switch
            {
                RadioSourceKind.Playlist => L.GetPlural("Playlist_TracksCount", item.Source.Tracks.Count),
                RadioSourceKind.Artist => L["Radio_SourceArtist"],
                _ => string.IsNullOrWhiteSpace(item.Source.Tracks[0].Author) ? L["Radio_SourceTrack"] : item.Source.Tracks[0].Author
            };
            string hint = DescribeRadioSource(item.Source);
            if (!removed)
            {
                bool liked = (item.Reason & RadioMemoryReason.Liked) != 0;
                bool repeated = (item.Reason & RadioMemoryReason.Repeated) != 0;
                string reason = liked && repeated ? $"{L["Radio_MemoryLiked"]} · {L["Radio_MemoryRepeatEnabled"]}" :
                    liked ? L["Radio_MemoryLiked"] : repeated ? L["Radio_MemoryRepeatEnabled"] : string.Empty;
                if (reason.Length > 0) hint = $"{reason} · {hint}";
            }
            return new(item, detail, hint, L[removed ? "Radio_MemoryRestore" : "Radio_MemoryAdd"], canRestore);
        }

        RadioMemoryDisplay[] removed = exclusionsOnly ? [] : snapshot.RemovedSources.Where(item => item.StationId == stationId)
            .Select(item => CreateItem(item, removed: true)).ToArray();
        RadioMemoryDisplay[] suggestions = exclusionsOnly ? [] : snapshot.TrackSuggestions.Where(item => item.StationId == stationId)
            .Select(item => CreateItem(item, removed: false)).ToArray();
        RadioExcludedDisplay[] excluded = !exclusionsOnly ? [] : _radioExclusions.Where(item => item.StationId == stationId && item.Owner == scope.Owner)
            .Select(item => new RadioExcludedDisplay(item,
                string.IsNullOrWhiteSpace(item.Track.Author) ? L["Radio_SourceTrack"] : item.Track.Author,
                L["Radio_AllowTrack"], L["Radio_AllowTrackHint"])).ToArray();
        if (removed.Length == 0 && suggestions.Length == 0 && excluded.Length == 0) return null;
        return new(stationId, scope.Owner, canRestore, removed, suggestions, excluded,
            L["Radio_MemoryRemoved"], L["Radio_MemorySuggested"], L["Radio_ExcludedPrompt"], L["Radio_MemoryUnavailable"]);
    }

    internal bool CanRestoreRadioMemoryItem(RadioMemoryItem item) =>
        _radioMemoryScope is { } scope && CaptureRadioEndTarget() == scope &&
        _radioMemory.CanRestore && _radioMemory.StationId == item.StationId &&
        (_radioMemory.RemovedSources.Any(candidate => ReferenceEquals(candidate, item)) ||
         _radioMemory.TrackSuggestions.Any(candidate => ReferenceEquals(candidate, item)));

    internal bool CanUndoRadioExclusion(RadioExcludedTrack item) =>
        _radioMemoryScope is { } scope && CaptureRadioEndTarget() == scope &&
        scope.StationId == item.StationId && scope.Owner == item.Owner &&
        _radioExclusions.Any(candidate => ReferenceEquals(candidate, item));

    protected override void OnFilterApplied()
    {
        base.OnFilterApplied();
        OnPropertyChanged(nameof(ShowQueueTracks));
    }

    private void SyncRadio() => SyncRadioCore(notifyFeedback: true);

    private void OnOwnerProjectionChanged()
    {
        if (_disposed) return;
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
        SyncRadioSourceDisplays();
        SyncRadioMemory(feedback);
        OnPropertyChanged(nameof(RadioSources));
        OnPropertyChanged(nameof(CanRemoveSource));
        OnPropertyChanged(nameof(CanReorderRadioSources));
        OnPropertyChanged(nameof(HasPendingSources));
        OnPropertyChanged(nameof(SourceListTooltip));
        OnPropertyChanged(nameof(CanReloadRadio));
        OnPropertyChanged(nameof(RadioBusy));
        OnPropertyChanged(nameof(RadioError));
        OnPropertyChanged(nameof(ShowRadioStatus));
        OnPropertyChanged(nameof(LoadingTail));
        OnPropertyChanged(nameof(QueueActivity));
        OnPropertyChanged(nameof(RadioStatus));
        OnPropertyChanged(nameof(RadioDismissLabel));
        OnPropertyChanged(nameof(PendingRadioTitle));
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
        }
    }
    private void NotifyQueueRadioLayout()
    {
        OnPropertyChanged(nameof(ShowHeaderRadioStatus));
        OnPropertyChanged(nameof(ShowInitialHeaderStatus));
        OnPropertyChanged(nameof(ShowStationHeaderStatus));
        OnPropertyChanged(nameof(ShowPlaylistHeader));
        OnPropertyChanged(nameof(ShowPendingRadioTitle));
        OnPropertyChanged(nameof(ShowQueueHeader));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(ShowEmptyRadioState));
        OnPropertyChanged(nameof(RadioStatusHint));
        OnPropertyChanged(nameof(RadioHeaderStatusTooltip));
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
    public Color? QueueBackdropColor => HasStation ? ThemeManagerService.GetThemeColor("Accent") : SourcePlaylistColor;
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

    /// <summary>
    /// Raised when the user requests scrolling the queue list to the currently playing track.
    /// </summary>
    public event Action? ScrollToCurrentRequested;

    /// <summary>
    /// Raised when the queue list should scroll smoothly to the top (e.g., after shuffling).
    /// </summary>
    public event Action? ScrollToTopRequested;

    /// <summary>
    /// Raised when playback advances to another track while the queue screen is active
    /// so the view can smoothly bring the active track into view if it is off-screen.
    /// </summary>
    public event Action? EnsureCurrentVisibleRequested;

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
        _handleCurrentTrackChangedOnUiDelegate = HandleCurrentTrackChangedOnUi;
        _ensureCurrentVisibleOnUiDelegate = EnsureCurrentVisibleOnUi;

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
        _isPageActive = true;
        UpdateLivePositionSubscription(IsEffectivelySuspended);
        RefreshPlaybackTiming(force: true);
        if (_isLikedSource)
            ApplyLikedAccentColor();
        if (HasStation) OnPropertyChanged(nameof(QueueBackdropColor));

        return baseTask;
    }

    public override void OnNavigatedFrom()
    {
        _isPageActive = false;
        UpdateLivePositionSubscription(IsEffectivelySuspended);
        base.OnNavigatedFrom();
    }

    protected override void OnSuspend(SuspendLevel level)
    {
        UpdateLivePositionSubscription(isSuspended: true);
        base.OnSuspend(level);
    }

    protected override void OnResume(SuspendLevel previousLevel)
    {
        base.OnResume(previousLevel);
        UpdateLivePositionSubscription(isSuspended: false);
        if (_isPageActive)
            RefreshPlaybackTiming(force: true);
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

    private void RequestScrollToCurrentTrack()
    {
        if (CurrentTrackIndex < 0)
            return;

        if (!string.IsNullOrWhiteSpace(FilterQuery) && GetCurrentTrackVisualIndex() < 0)
        {
            FilterQuery = string.Empty;
            PostToUiIfAlive(() =>
            {
                if (!_disposed && CurrentTrackIndex >= 0)
                    ScrollToCurrentRequested?.Invoke();
            }, DispatcherPriority.Loaded);
            return;
        }

        ScrollToCurrentRequested?.Invoke();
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

    private void OnCurrentTrackChanged(TrackInfo? _)
    {
        if (_disposed) return;

        if (Dispatcher.UIThread.CheckAccess())
            HandleCurrentTrackChangedOnUi();
        else
            Dispatcher.UIThread.Post(_handleCurrentTrackChangedOnUiDelegate);
    }

    private void HandleCurrentTrackChangedOnUi()
    {
        if (_disposed) return;

        RecalculateQueueTimingState();
        ClearQueueCommand.NotifyCanExecuteChanged();
        AdvanceRadioFeedbackRevision();

        if (_isPageActive && !IsEffectivelySuspended && GetCurrentTrackVisualIndex() >= 0)
            Dispatcher.UIThread.Post(_ensureCurrentVisibleOnUiDelegate, DispatcherPriority.Loaded);
    }

    private void EnsureCurrentVisibleOnUi()
    {
        if (!_disposed && _isPageActive && !IsEffectivelySuspended && GetCurrentTrackVisualIndex() >= 0)
            EnsureCurrentVisibleRequested?.Invoke();
    }

    private void OnAudioQueueChanged()
    {
        if (_disposed) return;
        if (Interlocked.CompareExchange(ref _queueSyncPending, 1, 0) != 0)
            return;

        Dispatcher.UIThread.Post(_syncQueueOnUiDelegate);
    }

    private void SyncQueueFromPendingOnUi()
    {
        Volatile.Write(ref _queueSyncPending, 0);
        if (!_disposed)
            SyncWithAudioQueue();
    }

    private void OnAudioQueueShuffled()
    {
        if (_disposed) return;

        PostToUiIfAlive(() =>
        {
            if (_disposed) return;

            bool syncedNow = Interlocked.Exchange(ref _queueSyncPending, 0) != 0;
            if (syncedNow)
                SyncWithAudioQueue();
            else
                AdvanceRadioFeedbackRevision();

            if (!_isPageActive || IsEffectivelySuspended)
                return;

            void TriggerScroll()
            {
                if (_disposed || !_isPageActive || IsEffectivelySuspended)
                    return;

                if (GetCurrentTrackVisualIndex() >= 0)
                    ScrollToCurrentRequested?.Invoke();
                else
                    ScrollToTopRequested?.Invoke();
            }

            if (syncedNow)
                PostToUiIfAlive(TriggerScroll, DispatcherPriority.Loaded);
            else
                TriggerScroll();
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
        OnPropertyChanged(nameof(RadioStatusHint));
        OnPropertyChanged(nameof(RadioHeaderStatusTooltip));
        OnPropertyChanged(nameof(RadioDismissLabel));
        OnPropertyChanged(nameof(PendingRadioTitle));
        OnPropertyChanged(nameof(SourceListTooltip));
        SyncRadioSourceDisplays(force: true);
        SyncRadioMemory(force: true);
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
        OnPropertyChanged(nameof(ShowQueueTracks));
        NotifyQueueRadioLayout();
        OnPropertyChanged(nameof(HeaderCurrentTrackNumber));
        OnPropertyChanged(nameof(ScrollToCurrentTooltip));
        OnPropertyChanged(nameof(CanReorderItems));
        NotifyCommandStates();
        SyncSourcePlaylistState();
        AdvanceRadioFeedbackRevision();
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
        FormattedRemainingDuration = $"-{remainingText}";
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
            _isPageActive = false;
            UpdateLivePositionSubscription(isSuspended: true);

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
            ScrollToCurrentRequested = null;
            ScrollToTopRequested = null;
            EnsureCurrentVisibleRequested = null;
        }

        base.Dispose(disposing);
    }
}