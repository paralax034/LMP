using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;

namespace LMP.UI.Features.Shared;

/// <summary>
/// ViewModel representing an individual track in lists and queues.
/// </summary>
public sealed partial class TrackItemViewModel : ViewModelBase
{
    #region Weak Event Subscription

    private sealed class WeakPropertyChangedSubscription
    {
        private readonly WeakReference<TrackItemViewModel> _weak;
        private readonly INotifyPropertyChanged _source;
        private int _isUnsubscribed;

        internal WeakPropertyChangedSubscription(TrackItemViewModel vm, INotifyPropertyChanged source)
        {
            _weak = new WeakReference<TrackItemViewModel>(vm);
            _source = source;
            source.PropertyChanged += Handle;
        }

        private void Handle(object? sender, PropertyChangedEventArgs e)
        {
            if (_weak.TryGetTarget(out var vm))
            {
                vm.OnTrackPropertyChanged(sender, e);
            }
            else
            {
                Unsubscribe();
            }
        }

        internal void Unsubscribe()
        {
            if (Interlocked.Exchange(ref _isUnsubscribed, 1) == 0)
            {
                _source.PropertyChanged -= Handle;
            }
        }
    }

    private readonly WeakPropertyChangedSubscription _trackSubscription;

    #endregion

    #region Static Geometries Cache

    private static StreamGeometry? _checkCircleGeometry;
    private static StreamGeometry? _cloudCheckGeometry;

    private static StreamGeometry? CheckCircleGeometry =>
        _checkCircleGeometry ??= ResolveStaticGeometry("Icon.CheckCircle");

    private static StreamGeometry? CloudCheckGeometry =>
        _cloudCheckGeometry ??= ResolveStaticGeometry("Icon.CloudCheck");

    private static StreamGeometry? ResolveStaticGeometry(string key) =>
        Avalonia.Application.Current?.Resources.TryGetResource(key, null, out var res) == true
            ? res as StreamGeometry
            : null;

    #endregion

    private readonly PlaybackController _playerControl;
    private readonly PlaylistService _playlistService;
    private readonly DownloadService _downloads;
    private readonly DialogService _dialog;
    private readonly LibraryService _library;

    private readonly TrackInfo[] _singleTarget;
    private CancellationTokenSource? _submenuCts;

    private Action<TrackInfo>? _onPlay;

    private ICommand? _addToQueueCommand;
    private ICommand? _startRadioCommand;
    private ICommand? _saveToDownloadsCommand;
    private ICommand? _removeFromPlaylistCommand;
    private ICommand? _removeFromQueueCommand;
    private RadioSource? _menuVerifiedArtist;
    private IReadOnlyList<TrackInfo>? _menuRadioTargets;
    private TrackInfo? _menuRadioTarget;
    private PlaybackController.RadioIntent? _menuRadioIntent;
    private RadioExclusionTicket? _menuRadioExclusion;
    private RadioExclusionTicket? _rowRadioExclusion;
    private bool _canExcludeRadioRow;
    private string _radioRowHintKey = "Radio_ExcludeTrackUnavailable";
    private string _radioMenuHintKey = "Radio_ExcludeTrackUnavailable";
    internal bool RadioRowFeedbackCaptured { get; private set; }

    public TrackInfo Track { get; }
    internal TrackRegistry.OwnerScope? OwnerProjectionScope { get; init; }
    public bool IsDisposed { get; private set; }

    public string Id => Track.Id;
    public string Title => Track.Title;
    public string Author => Track.Author;
    public TimeSpan Duration => Track.Duration;
    public string ThumbnailUrl => Track.ThumbnailUrl;

    public bool IsLiked => (OwnerProjectionScope == null || _playerControl.IsOwnerProjectionCurrent(OwnerProjectionScope)) && Track.IsLiked;
    public bool IsDownloaded => Track.IsDownloaded;

    public string FormattedDuration => DurationFormatter.FormatShort(Duration);

    [ObservableProperty] public partial bool IsActive { get; private set; }
    [ObservableProperty] public partial bool IsPlaying { get; private set; }
    [ObservableProperty] public partial bool IsDownloading { get; private set; }
    [ObservableProperty] public partial float DownloadProgress { get; private set; }
    [ObservableProperty] public partial bool IsMenuOpen { get; set; }
    [ObservableProperty] public partial bool IsSelected { get; set; }
    [ObservableProperty] public partial bool IsPlaylistContext { get; set; }
    [ObservableProperty] public partial bool IsQueueContext { get; set; }

    private ObservableCollection<PlaylistMenuItemViewModel>? _playlistMenuItems;

    [ObservableProperty] public partial string AddToPlaylistHeader { get; private set; } = string.Empty;
    [ObservableProperty] public partial string CopyMenuHeader { get; private set; } = string.Empty;
    public ObservableCollection<PlaylistMenuItemViewModel> PlaylistMenuItems => _playlistMenuItems ??= [];

    public bool ShowAddToQueue => !IsQueueContext;
    public bool HasCacheIcon => !IsDownloading && (Track.IsDownloaded || Track.IsCached);

    public StreamGeometry? CacheIconGeometry => Track.IsDownloaded
        ? CheckCircleGeometry
        : (Track.IsCached ? CloudCheckGeometry : null);

    public string? CacheIconTooltip => Track.IsDownloaded
        ? L["Track_Downloaded"]
        : (Track.IsCached ? L["Track_SaveToFolder"] : null);

    public string DownloadStatusText
    {
        get
        {
            if (Track.IsDownloaded) return L["Track_Downloaded"];
            if (Track.IsCached) return L["Track_SaveToFolder"];
            return L["Track_Download"];
        }
    }

    public Action<IReadOnlyList<TrackInfo>>? StartRadioAction { get; set; }
    public Action<IReadOnlyList<TrackInfo>>? RemoveFromPlaylistAction { get; set; }
    public Func<IReadOnlyList<TrackInfo>>? SelectionProvider { get; set; }
    public string? SourceContextId { get; set; }

    public ICommand PlayCommand { get; }
    public ICommand ToggleLikeCommand { get; }

    public ICommand AddToQueueCommand =>
        _addToQueueCommand ??= new TrackSyncCommand(OnAddToQueue);

    public ICommand StartRadioCommand =>
        _startRadioCommand ??= new TrackSyncCommand(OnStartRadio);

    public ICommand SaveToDownloadsCommand =>
        _saveToDownloadsCommand ??= new TrackAsyncCommand(SaveToDownloadsAsync);

    public ICommand RemoveFromPlaylistCommand =>
        _removeFromPlaylistCommand ??= new TrackSyncCommand(OnRemoveFromPlaylist);

    public ICommand RemoveFromQueueCommand =>
        _removeFromQueueCommand ??= new TrackSyncCommand(OnRemoveFromQueue);

    public TrackItemViewModel(
        TrackInfo track,
        PlaybackController playerControl,
        PlaylistService playlistService,
        DownloadService downloads,
        DialogService dialog,
        LibraryService library,
        Action<TrackInfo>? onPlay = null)
    {
        Track = track;
        _playerControl = playerControl;
        _playlistService = playlistService;
        _downloads = downloads;
        _dialog = dialog;
        _library = library;
        _onPlay = onPlay;

        _singleTarget = [track];

        PlayCommand = new TrackAsyncCommand(PlayAsync);
        ToggleLikeCommand = new TrackAsyncCommand(ToggleLikeAsync);

        _trackSubscription = new WeakPropertyChangedSubscription(this, track);
        UpdateMenuHeaders(1);
    }

    private void OnTrackPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnTrackPropertyChanged(sender, e));
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(Track.Title):
                OnPropertyChanged(nameof(Title));
                break;

            case nameof(Track.Author):
                OnPropertyChanged(nameof(Author));
                break;

            case nameof(Track.Duration):
                OnPropertyChanged(nameof(Duration));
                OnPropertyChanged(nameof(FormattedDuration));
                break;

            case nameof(Track.ThumbnailUrl):
                OnPropertyChanged(nameof(ThumbnailUrl));
                break;

            case nameof(Track.IsLiked):
                OnPropertyChanged(nameof(IsLiked));
                break;

            case nameof(Track.IsDownloaded):
                if (Track.IsDownloaded && IsDownloading)
                {
                    IsDownloading = false;
                    DownloadProgress = 0f;
                }
                OnPropertyChanged(nameof(IsDownloaded));
                OnPropertyChanged(nameof(DownloadStatusText));
                OnPropertyChanged(nameof(HasCacheIcon));
                OnPropertyChanged(nameof(CacheIconGeometry));
                OnPropertyChanged(nameof(CacheIconTooltip));
                break;

            case nameof(Track.IsCached):
                OnPropertyChanged(nameof(DownloadStatusText));
                OnPropertyChanged(nameof(HasCacheIcon));
                OnPropertyChanged(nameof(CacheIconGeometry));
                OnPropertyChanged(nameof(CacheIconTooltip));
                break;
        }
    }

    public IReadOnlyList<TrackInfo> GetActionTargets()
    {
        if (IsSelected && SelectionProvider != null)
        {
            var selected = SelectionProvider();
            if (selected.Count > 1)
                return selected;
        }

        return _singleTarget;
    }

    private void UpdateMenuHeaders(int targetCount)
    {
        AddToPlaylistHeader = targetCount > 1
            ? string.Format(L["AddToPlaylist_BatchHeader"], targetCount)
            : L["AddToPlaylist_Title"];
        CopyMenuHeader = targetCount > 1
            ? string.Format(L["Track_CopyBatchHeader"], targetCount)
            : L["ContextMenu_Copy"];
    }

    public async Task PreparePlaylistSubmenuAsync(CancellationToken ct = default, RadioSession? feedbackScope = null)
    {
        if (IsDisposed || !_playerControl.IsOwnerProjectionCurrent(OwnerProjectionScope)) return;
        _submenuCts?.Cancel();
        _submenuCts?.Dispose();
        _submenuCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _submenuCts.Token;

        var targets = GetActionTargets();
        UpdateMenuHeaders(targets.Count);
        var intent = _playerControl.CaptureRadioIntent();
        _menuRadioIntent = intent;
        _menuRadioTargets = ReferenceEquals(targets, _singleTarget) ? _singleTarget : targets.ToArray();
        _menuRadioTarget = targets.Count == 1 ? targets[0] : null;
        var keys = intent.Basis?.Sources.Select(source => source.Key).ToHashSet(StringComparer.Ordinal);
        SelectedSources = keys != null && targets.All(t => keys.Contains(t.Id));
        CanRemoveRadioSources = SelectedSources && keys!.Count > targets.Count;
        // RadioSource.Artist is a fail-closed verified identity factory, not an uploader/name inference.
        _menuVerifiedArtist = _menuRadioTarget is { ArtistEvidence: { } evidence } artistTrack &&
            artistTrack.IsOfficialArtist && artistTrack.IsMusic && evidence.Matches(artistTrack.Author, artistTrack.ChannelId)
            ? RadioSource.Artist(artistTrack) : null;
        VerifiedArtistIsSource = _menuVerifiedArtist != null && keys?.Contains(_menuVerifiedArtist.Key) == true;
        CanRemoveVerifiedArtist = VerifiedArtistIsSource && keys!.Count > 1;

        RefreshRadioMenuFeedback(feedbackScope);
        OnPropertyChanged(nameof(RadioActive));
        OnPropertyChanged(nameof(SelectedSources));
        OnPropertyChanged(nameof(CanRemoveRadioSources));
        OnPropertyChanged(nameof(RadioRemoveSourceHint));
        OnPropertyChanged(nameof(HasVerifiedArtist));
        OnPropertyChanged(nameof(VerifiedArtistLabel));
        OnPropertyChanged(nameof(VerifiedArtistIsSource));
        OnPropertyChanged(nameof(CanAddVerifiedArtist));
        OnPropertyChanged(nameof(CanRemoveVerifiedArtist));
        OnPropertyChanged(nameof(VerifiedArtistRemoveHint));


        try
        {
            await _playlistService.EnsureIndexInitializedAsync(token).ConfigureAwait(false);
            var playlists = await _playlistService.GetEditablePlaylistsAsync(token).ConfigureAwait(false);

            if (token.IsCancellationRequested || !IsMenuOpen || IsDisposed || !_playerControl.IsOwnerProjectionCurrent(OwnerProjectionScope))
                return;

            var items = new List<PlaylistMenuItemViewModel>(playlists.Count + 2);

            var createItem = new PlaylistMenuItemViewModel(
                playlistId: string.Empty,
                name: L["Playlist_CreateNew"],
                state: PlaylistMembershipState.None,
                countText: string.Empty,
                onToggle: _ => CreateNewPlaylistWithTargetsAsync(targets),
                isCreateAction: true);
            items.Add(createItem);
            items.Add(PlaylistMenuItemViewModel.CreateSeparator());

            for (int i = 0; i < playlists.Count; i++)
            {
                var p = playlists[i];
                var (state, includedCount, totalCount) = _playlistService.GetMembershipStatus(p.Id, targets);
                string? countText = null;
                if (targets.Count > 1 && state == PlaylistMembershipState.Indeterminate)
                {
                    countText = $"{includedCount}/{totalCount}";
                }

                var item = new PlaylistMenuItemViewModel(
                    playlistId: p.Id,
                    name: p.Name,
                    state: state,
                    countText: countText,
                    onToggle: vm => TogglePlaylistMembershipAsync(vm, targets));

                items.Add(item);
            }

            if (token.IsCancellationRequested || !IsMenuOpen || IsDisposed || !_playerControl.IsOwnerProjectionCurrent(OwnerProjectionScope))
                return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || !IsMenuOpen || IsDisposed || !_playerControl.IsOwnerProjectionCurrent(OwnerProjectionScope))
                    return;

                PlaylistMenuItems.Clear();
                for (int i = 0; i < items.Count; i++)
                {
                    PlaylistMenuItems.Add(items[i]);
                }
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Error($"[TrackItemVM] PreparePlaylistSubmenuAsync failed: {ex.Message}");
        }
    }

    public void ClearPlaylistSubmenu()
    {
        _submenuCts?.Cancel();
        _submenuCts?.Dispose();
        _submenuCts = null;
        _playlistMenuItems?.Clear();
    }

    private async Task TogglePlaylistMembershipAsync(PlaylistMenuItemViewModel item, IReadOnlyList<TrackInfo> targets)
    {
        if (IsDisposed || OwnerProjectionScope is not { } scope || !_playerControl.IsOwnerProjectionCurrent(scope)) return;
        var previousState = item.State;
        var previousCountText = item.CountText;

        if (previousState == PlaylistMembershipState.All)
        {
            item.State = PlaylistMembershipState.None;
            item.CountText = string.Empty;
        }
        else
        {
            item.State = PlaylistMembershipState.All;
            item.CountText = string.Empty;
        }

        try
        {
            var newState = await _playlistService.ToggleTracksMembershipAsync(item.PlaylistId, targets, scope).ConfigureAwait(false);
            if (!_playerControl.IsOwnerProjectionCurrent(scope)) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                item.State = newState;
                item.CountText = string.Empty;
            });

            var notif = AppEntry.Services.GetService<NotificationService>();
            if (notif != null)
            {
                string msgKey = newState == PlaylistMembershipState.All
                    ? "Playlist_TracksAdded_Toast"
                    : "Playlist_TracksRemoved_Toast";

                await notif.ShowToastAsync(
                    titleKey: "Dialog_Success",
                    messageKey: msgKey,
                    severity: NotificationSeverity.Success,
                    durationMs: 3000,
                    messageArgs: [targets.Count, item.Name]).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[TrackItemVM] Failed to toggle playlist membership: {ex.Message}");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                item.State = previousState;
                item.CountText = previousCountText;
            });
        }
    }

    private async Task CreateNewPlaylistWithTargetsAsync(IReadOnlyList<TrackInfo> targets)
    {
        if (IsDisposed || OwnerProjectionScope is not { } scope || !_playerControl.IsOwnerProjectionCurrent(scope)) return;
        var result = await _dialog.ShowCreatePlaylistDialogAsync();
        if (result == null || string.IsNullOrWhiteSpace(result.Name) || !_playerControl.IsOwnerProjectionCurrent(scope)) return;

        try
        {
            var playlist = await _playlistService.CreatePlaylistForOwnerAsync(
                result.Name.Trim(), result.Description, result.ThumbnailUrl, result.CustomColor,
                result.ComputedColor, scope).ConfigureAwait(false);
            if (playlist == null || !_playerControl.IsOwnerProjectionCurrent(scope)) return;

            await _playlistService.AddTracksToPlaylistAsync(playlist.Id, targets, scope, CancellationToken.None).ConfigureAwait(false);
            if (!_playerControl.IsOwnerProjectionCurrent(scope)) return;
            if (result.SyncToCloud)
                await _playlistService.LinkToCloudAsync(playlist.Id, scope).ConfigureAwait(false);
            if (!_playerControl.IsOwnerProjectionCurrent(scope)) return;

            var notif = AppEntry.Services.GetService<NotificationService>();
            if (notif != null)
            {
                await notif.ShowToastAsync(
                    titleKey: "Dialog_Success",
                    messageKey: "Playlist_TracksAdded_Toast",
                    severity: NotificationSeverity.Success,
                    durationMs: 3000,
                    messageArgs: [targets.Count, playlist.Name]).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[TrackItemVM] Failed to create playlist with tracks: {ex.Message}");
        }
    }

    private Task ToggleLikeAsync()
    {
        if (IsDisposed || !_playerControl.IsOwnerProjectionCurrent(OwnerProjectionScope)) return Task.CompletedTask;
        return _playerControl.ToggleLikesAsync(GetActionTargets(), OwnerProjectionScope);
    }
    private void OnAddToQueue()
    {
        var targets = GetActionTargets();
        _playerControl.EnqueueRangeUnique(targets);
    }

    public bool RadioActive => _menuRadioIntent?.CommittedStation != null;
    public bool CanRemoveRadioSources { get; private set; }
    public bool SelectedSources { get; private set; }
    public bool HasVerifiedArtist => _menuVerifiedArtist != null;
    public string VerifiedArtistLabel => string.Format(L["Radio_VerifiedArtistLabel"], _menuVerifiedArtist?.Title ?? string.Empty);
    public bool VerifiedArtistIsSource { get; private set; }
    public bool CanAddVerifiedArtist => RadioActive && HasVerifiedArtist && !VerifiedArtistIsSource;
    public bool CanRemoveVerifiedArtist { get; private set; }
    public string VerifiedArtistRemoveHint => L[CanRemoveVerifiedArtist ? "Radio_RemoveArtist" : "Radio_LastSourceHint"];
    public string RadioRemoveSourceHint => L[CanRemoveRadioSources ? "Radio_RemoveSource" : "Radio_LastSourceHint"];
    public bool ShowRadioExcludeAction { get; private set; }
    public bool CanExcludeRadioMenu => _menuRadioExclusion != null;
    public bool CanExcludeRadioRow => _canExcludeRadioRow;
    public string RadioExcludeMenuLabel => L[_menuRadioExclusion?.WasCurrent == true ? "Radio_ExcludeAndSkip" : "Radio_ExcludeTrack"];
    public string RadioExcludeRowLabel => L[_rowRadioExclusion?.WasCurrent == true ? "Radio_ExcludeAndSkip" : "Radio_ExcludeTrack"];
    public string RadioExcludeMenuHint => L[_radioMenuHintKey];
    public string RadioExcludeRowHint => L[_radioRowHintKey];

    private string GetRadioExclusionHint(TrackInfo track, RadioSession? feedbackScope, RadioExclusionTicket? ticket)
    {
        if (ticket != null) return ticket.WasCurrent ? "Radio_ExcludeCurrentTrackHint" : "Radio_ExcludeTrackHint";
        if (feedbackScope == null || !ReferenceEquals(feedbackScope, _playerControl.Station))
            return "Radio_ExcludeTrackUnavailable";
        var editing = _playerControl.EditingStation;
        if (PlaybackEngine.IsExplicitTrackSource(feedbackScope, track.Id) ||
            PlaybackEngine.IsExplicitTrackSource(editing, track.Id))
            return (editing ?? feedbackScope).Sources.Count == 1 ? "Radio_ExcludeLastSourceHint" : "Radio_ExcludeSourceHint";
        return _playerControl.IsRadioTrackExcluded(track, feedbackScope)
            ? "Radio_ExcludeAlreadyHint" : "Radio_ExcludeTrackUnavailable";
    }

    internal void RefreshRadioMenuFeedback(RadioSession? feedbackScope)
    {
        var target = _menuRadioTarget;
        bool visible = !IsDisposed && IsQueueContext && feedbackScope != null && target != null;
        if (visible && _menuRadioIntent?.CommittedStation is { } original &&
            (original.StationId != feedbackScope!.StationId || original.Owner != feedbackScope.Owner))
            visible = false;
        ShowRadioExcludeAction = visible;
        _menuRadioExclusion = visible ? _playerControl.CaptureRadioExclusion(target!, feedbackScope) : null;
        _radioMenuHintKey = visible ? GetRadioExclusionHint(target!, feedbackScope, _menuRadioExclusion) : "Radio_ExcludeTrackUnavailable";
        OnPropertyChanged(nameof(ShowRadioExcludeAction));
        OnPropertyChanged(nameof(CanExcludeRadioMenu));
        OnPropertyChanged(nameof(RadioExcludeMenuLabel));
        OnPropertyChanged(nameof(RadioExcludeMenuHint));
    }

    internal void RefreshRadioRowFeedback(RadioSession? feedbackScope)
    {
        var old = _rowRadioExclusion;
        RadioRowFeedbackCaptured = true;
        _rowRadioExclusion = !IsDisposed && IsQueueContext && feedbackScope != null
            ? _playerControl.CaptureRadioExclusion(Track, feedbackScope) : null;
        string nextHint = GetRadioExclusionHint(Track, feedbackScope, _rowRadioExclusion);
        SetProperty(ref _canExcludeRadioRow, _rowRadioExclusion != null, nameof(CanExcludeRadioRow));
        if (old?.WasCurrent != _rowRadioExclusion?.WasCurrent) OnPropertyChanged(nameof(RadioExcludeRowLabel));
        if (_radioRowHintKey != nextHint)
        {
            _radioRowHintKey = nextHint;
            OnPropertyChanged(nameof(RadioExcludeRowHint));
        }
    }

    internal void ClearRadioRowFeedback()
    {
        RadioRowFeedbackCaptured = false;
        bool wasCurrent = _rowRadioExclusion?.WasCurrent == true;
        _rowRadioExclusion = null;
        SetProperty(ref _canExcludeRadioRow, false, nameof(CanExcludeRadioRow));
        if (wasCurrent) OnPropertyChanged(nameof(RadioExcludeRowLabel));
        if (_radioRowHintKey != "Radio_ExcludeTrackUnavailable")
        {
            _radioRowHintKey = "Radio_ExcludeTrackUnavailable";
            OnPropertyChanged(nameof(RadioExcludeRowHint));
        }
    }

    [RelayCommand]
    private void ExcludeRadioMenu()
    {
        if (!IsDisposed && IsQueueContext && _menuRadioExclusion is { } ticket)
            _playerControl.ExcludeRadioTrack(ticket);
    }

    [RelayCommand]
    private void ExcludeRadioRow()
    {
        // Apply only the immutable ticket obtained before the click; never retry the action on release.
        if (IsDisposed || !IsQueueContext || _rowRadioExclusion is not { } ticket) return;
        _playerControl.ExcludeRadioTrack(ticket);
        // A benign background round may have invalidated this gesture. Renew eligibility for
        // the next gesture only, and never cross the station or owner boundary.
        if (!ReferenceEquals(_rowRadioExclusion, ticket)) return;
        var current = _playerControl.Station;
        if (current != null && current.StationId == ticket.Station.StationId && current.Owner == ticket.Owner)
            RefreshRadioRowFeedback(current);
        else
            ClearRadioRowFeedback();
    }


    [RelayCommand]
    private Task StartVerifiedArtistRadioAsync() => ApplyVerifiedArtistRadioActionAsync(PlaybackController.ArtistRadioAction.Start);

    [RelayCommand]
    private Task AddVerifiedArtistRadioAsync() => ApplyVerifiedArtistRadioActionAsync(PlaybackController.ArtistRadioAction.Add);

    [RelayCommand]
    private Task RemoveVerifiedArtistRadioAsync() => ApplyVerifiedArtistRadioActionAsync(PlaybackController.ArtistRadioAction.Remove);

    private Task ApplyVerifiedArtistRadioActionAsync(PlaybackController.ArtistRadioAction action) =>
        !IsDisposed && _menuVerifiedArtist is { } source && _menuRadioTarget is { } target &&
        RadioSource.Artist(target) is { } latest && latest.Key == source.Key && _menuRadioIntent is { } intent
            ? _playerControl.ApplyArtistRadioActionAsync(source, action, intent) : Task.CompletedTask;

    [RelayCommand]
    private Task AddRadioSourcesAsync() =>
        !IsDisposed && _menuRadioTargets is { } tracks && _menuRadioIntent is { } intent
            ? _playerControl.StartRadioAsync(tracks, add: true, intent: intent) : Task.CompletedTask;

    [RelayCommand]
    private Task RemoveRadioSourcesAsync() =>
        !IsDisposed && _menuRadioTargets is { } tracks && _menuRadioIntent is { } intent
            ? _playerControl.EditRadioAsync(tracks.Select(RadioSource.Single), true, intent) : Task.CompletedTask;

    private void OnStartRadio()
    {
        if (IsDisposed || !_playerControl.IsOwnerProjectionCurrent(OwnerProjectionScope) ||
            _menuRadioIntent is not { } opened || _menuRadioTargets is not { } targets) return;
        var latest = _playerControl.CaptureRadioIntent();
        if (latest.Owner != opened.Owner || latest.Version != opened.Version) return;
        StartRadioAction?.Invoke(targets);
    }

    private void OnRemoveFromPlaylist()
    {
        if (!IsPlaylistContext) return;
        RemoveFromPlaylistAction?.Invoke(GetActionTargets());
    }

    private void OnRemoveFromQueue()
    {
        if (!IsQueueContext) return;

        var targets = GetActionTargets();
        if (targets.Count == 1)
            _playerControl.RemoveFromQueue(targets[0]);
        else if (targets.Count > 1)
            _playerControl.RemoveRangeFromQueue(targets);
    }

    private async Task PlayAsync()
    {
        if (string.Equals(_playerControl.CurrentTrack?.Id, Id, StringComparison.Ordinal))
        {
            await _playerControl.PlayPauseAsync().ConfigureAwait(false);
            return;
        }

        var onPlay = _onPlay;
        if (onPlay != null)
            onPlay(Track);
        else
            await _playerControl.PlayTrackAsync(Track).ConfigureAwait(false);
    }

    private async Task SaveToDownloadsAsync()
    {
        var targets = GetActionTargets();
        for (int i = 0; i < targets.Count; i++)
        {
            var targetTrack = targets[i];
            if (targetTrack.IsDownloaded) continue;

            if (targetTrack.IsCached)
            {
                bool success = await AudioSourceFactory.GlobalCache.ExportTrackToDownloadsAsync(
                    targetTrack.Id,
                    async id => await _library.GetTrackAsync(id).ConfigureAwait(false),
                    async t => await _library.AddOrUpdateTrackAsync(t).ConfigureAwait(false)).ConfigureAwait(false);

                if (success) targetTrack.IsDownloaded = true;
            }
            else
            {
                _downloads.StartDownload(targetTrack);
            }
        }
    }

    public void SetActive(bool isActive, bool isPlaying)
    {
        IsActive = isActive;
        IsPlaying = isActive && isPlaying;
    }

    public void SetDownloadState(bool isDownloading, float progress)
    {
        if (Track.IsDownloaded)
            isDownloading = false;

        IsDownloading = isDownloading;
        DownloadProgress = isDownloading ? progress : 0f;

        OnPropertyChanged(nameof(HasCacheIcon));
        OnPropertyChanged(nameof(CacheIconGeometry));
        OnPropertyChanged(nameof(CacheIconTooltip));

        if (!isDownloading)
        {
            OnPropertyChanged(nameof(DownloadStatusText));
        }
    }

    public void UpdatePlayAction(Action<TrackInfo>? onPlay) => _onPlay = onPlay;

    [RelayCommand]
    private async Task CopyTrackAsync(TrackCopyField field)
    {
        if (IsDisposed) return;

        var targets = GetActionTargets();
        string text = TrackCopyText.Format(targets, field, out int copied);
        if (copied == 0)
        {
            string key = field == TrackCopyField.Link ? "Track_CopyLink_NoUrl" : "Track_CopyNoData";
            CopyHintService.Instance.Show(L[key], CopyHintKind.Warning);
            return;
        }

        if (!await Clipboard.TrySetTextAsync(text))
        {
            CopyHintService.Instance.Show(L["Common_CopyFailed"], CopyHintKind.Error);
            return;
        }

        CopyHintService.Instance.Show(targets.Count > 1
            ? string.Format(L["Track_CopiedBatch"], copied)
            : L["Track_Copied"]);
    }

    internal void ReleaseClosedMenuState()
    {
        if (IsMenuOpen || IsDisposed) return;
        _submenuCts?.Cancel();
        _submenuCts?.Dispose();
        _submenuCts = null;
        _menuVerifiedArtist = null;
        _menuRadioIntent = null;
        _menuRadioTarget = null;
        _menuRadioTargets = null;
        _menuRadioExclusion = null;
        _playlistMenuItems?.Clear();
    }
    protected override void Dispose(bool disposing)
    {
        if (IsDisposed) return;
        if (disposing)
        {
            _submenuCts?.Cancel();
            _submenuCts?.Dispose();
            _submenuCts = null;

            _trackSubscription?.Unsubscribe();
            _onPlay = null;
            StartRadioAction = null;
            _menuVerifiedArtist = null;
            _menuRadioIntent = null;
            _menuRadioTarget = null;
            _menuRadioTargets = null;
            _menuRadioExclusion = null;
            _rowRadioExclusion = null;
            RemoveFromPlaylistAction = null;
            SelectionProvider = null;
            _playlistMenuItems?.Clear();
        }
        base.Dispose(disposing);
        IsDisposed = true;
    }
}
