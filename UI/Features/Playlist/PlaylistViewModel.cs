using System.Globalization;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using LMP.Core.Youtube.Music;
using LMP.UI.Dialogs;
using LMP.UI.Features.Shell;
using Microsoft.Extensions.DependencyInjection;

namespace LMP.UI.Features.Playlist;

/// <summary>
/// ViewModel for the playlist screen.
/// </summary>
public sealed partial class PlaylistViewModel : TrackListBaseViewModel
{
    #region Fields

    private readonly DialogService _dialog;
    private readonly DominantColorService _dominantColor;
    private readonly MainWindowViewModel _mainWindow;
    private readonly PlaylistEditService _editService;
    private readonly PlaylistService _playlistService;
    private readonly CookieAuthService _auth;
    private readonly DiscordRpcService _discordRpc;

    private readonly EventHandler<string> _languageChangedHandler;
    private DispatcherTimer? _dataChangedDebounceTimer;
    private DispatcherTimer? _shuffleAnimationTimer;
    private DispatcherTimer? _downloadAnimationTimer;

    private CancellationTokenSource? _playlistLoadCts;
    private string _currentPlaylistId = "";
    private Core.Models.Playlist? _currentPlaylist;
    private TrackRegistry.OwnerScope? _loadedOwnerScope;

    private DateTime _lastLocalMutationTime = DateTime.MinValue;
    private const int LocalMutationDebounceMs = 1500;

    private volatile bool _disposed;
    private int _syncInProgressGate;
    private long _playlistRevision;
    private long _appliedPlaylistRevision = -1;

    private void InvalidatePlaylist() => Interlocked.Increment(ref _playlistRevision);

    #endregion

    #region Properties — Metadata

    [ObservableProperty] public partial string PlaylistName { get; private set; } = string.Empty;
    [ObservableProperty] public partial string? ThumbnailUrl { get; private set; }
    [ObservableProperty] public partial string? Description { get; private set; }
    [ObservableProperty] public partial int TrackCount { get; private set; }
    [ObservableProperty] public partial TimeSpan TotalDuration { get; private set; }
    [ObservableProperty] public partial string FormattedDuration { get; set; } = "";
    [ObservableProperty] public partial Color? AmbientColor { get; private set; }
    [ObservableProperty] public partial bool IsLikedPlaylist { get; private set; }
    [ObservableProperty] public partial string? FormattedViewCount { get; private set; }
    [ObservableProperty] public partial string? FormattedReleaseDate { get; private set; }

    public string FormattedTrackCount =>
        LocalizationService.Instance.GetPlural("Playlist_TracksCount", TrackCount);

    public string? PlaylistYoutubeUrl => _currentPlaylist?.GetYoutubeUrl(_auth.IsAuthenticated);

    [ObservableProperty] public partial bool HasYoutubeLink { get; private set; }

    partial void OnTrackCountChanged(int value)
    {
        PlayAllCommand.NotifyCanExecuteChanged();
        ShufflePlayCommand.NotifyCanExecuteChanged();
        DownloadAllCommand.NotifyCanExecuteChanged();
        AddToQueueCommand.NotifyCanExecuteChanged();
        PlaylistRadioCommand.NotifyCanExecuteChanged();
        PlaylistRadioStyleCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasRadioTracks));
    }

    #endregion

    #region Properties — Author & Ownership

    [ObservableProperty] public partial string? AuthorName { get; private set; }
    [ObservableProperty] public partial bool ShowAuthor { get; private set; }
    [ObservableProperty] public partial bool IsReadOnly { get; private set; }
    [ObservableProperty] public partial bool CanEdit { get; private set; }
    [ObservableProperty] public partial bool IsPrivate { get; private set; }
    [ObservableProperty] public partial bool IsUnlisted { get; private set; }

    partial void OnCanEditChanged(bool value)
    {
        _items.IsPlaylistContext = value;
        OnPropertyChanged(nameof(CanReorderItems));
        EditPlaylistCommand.NotifyCanExecuteChanged();
    }

    public override bool CanReorderItems => CanEdit && CanReorder;

    #endregion

    #region Properties — Cloud & Sync

    [ObservableProperty] public partial bool HasCloudSource { get; private set; }
    [ObservableProperty] public partial bool CanRefreshFromCloud { get; private set; }
    [ObservableProperty] public partial bool IsSyncing { get; private set; }
    [ObservableProperty] public partial bool HasStatusChips { get; private set; }
    [ObservableProperty] public partial string? LastSyncedText { get; private set; }

    partial void OnCanRefreshFromCloudChanged(bool value) => RefreshPlaylistCommand.NotifyCanExecuteChanged();
    partial void OnIsSyncingChanged(bool value) => RefreshPlaylistCommand.NotifyCanExecuteChanged();

    #endregion

    #region Properties — Playback State

    [ObservableProperty] public partial bool IsPlayingThisPlaylist { get; private set; }
    [ObservableProperty] public partial bool IsShuffleActive { get; private set; }
    [ObservableProperty] public partial bool IsDownloadingActive { get; private set; }
    [ObservableProperty] public partial bool IsQueuePure { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlayingBarsActive))]
    public partial bool IsPlayingPure { get; private set; }

    public bool IsPageActive { get; private set; }
    public bool IsPlayingBarsActive => IsPlayingPure && IsPageActive && !IsEffectivelySuspended;

    public string PlayButtonTooltip
    {
        get
        {
            if (IsQueuePure)
                return IsPlayingPure ? SL["Player_Pause"] : SL["Player_Play"];
            return SL["Playlist_PlayAll"];
        }
    }

    #endregion

    #region Properties — Header UI

    public GridLength HeaderHeight
    {
        get => _headerHeight;
        set
        {
            if (!value.IsAbsolute) return;
            var clamped = new GridLength(Math.Clamp(value.Value, HeaderHeightMin, HeaderHeightMax));
            if (SetProperty(ref _headerHeight, clamped))
            {
                if (Math.Abs(LibService.Settings.PlaylistHeaderHeight - clamped.Value) > 1)
                    LibService.UpdateSettings(s => s.PlaylistHeaderHeight = clamped.Value);
            }
        }
    }

    private GridLength _headerHeight;
    private const double HeaderHeightMin = 215;
    private const double HeaderHeightMax = 270;

    #endregion

    #region Commands

    public IAsyncRelayCommand PlayAllCommand { get; }
    public IAsyncRelayCommand ShufflePlayCommand { get; }
    public IAsyncRelayCommand DownloadAllCommand { get; }
    public IAsyncRelayCommand RefreshPlaylistCommand { get; }
    public IAsyncRelayCommand PlaylistRadioCommand { get; }
    public IAsyncRelayCommand<string?> PlaylistRadioStyleCommand { get; }
    private PlaybackController.RadioIntent? _styleMenuIntent;
    private Core.Models.Playlist? _styleMenuPlaylist;
    public bool ShowFamiliarRadioStyle => _styleMenuIntent?.Owner.IsAuthenticated == true;
    public string StartRadioMenuLabel => L[PlayerControl.RadioTitle != null ? "Radio_StartNew" : "Track_StartRadio"];
    private void RefreshRadioLabel() => OnPropertyChanged(nameof(StartRadioMenuLabel));
    public bool HasRadioTracks => TrackCount > 0;

    internal void PrepareRadioMenu()
    {
        _styleMenuPlaylist = _currentPlaylist;
        _styleMenuIntent = PlayerControl.CaptureRadioIntent();
        OnPropertyChanged(nameof(ShowFamiliarRadioStyle));
    }

    internal void ReleaseRadioMenu()
    {
        _styleMenuPlaylist = null;
        _styleMenuIntent = null;
    }
    public IRelayCommand AddToQueueCommand { get; }
    public IAsyncRelayCommand EditPlaylistCommand { get; }
    public IRelayCommand OpenAuthorCommand { get; }

    /// <summary>
    /// Raised when switching to a different playlist so the track list resets scroll position to the top.
    /// </summary>
    public event Action? ScrollToTopRequested;

    #endregion

    public PlaylistViewModel(
        DownloadService downloads,
        DialogService dialog,
        TrackViewModelFactory vmFactory,
        DominantColorService dominantColor,
        MainWindowViewModel mainWindow,
        PlaylistService playlistService,
        PlaylistEditService editService,
        PlaybackController playerControl,
        CookieAuthService auth,
        DiscordRpcService discordRpc)
        : base(downloads, vmFactory, playerControl)
    {
        _dialog = dialog;
        _dominantColor = dominantColor;
        _mainWindow = mainWindow;
        _playlistService = playlistService;
        _editService = editService;
        _auth = auth;
        _discordRpc = discordRpc;

        _items.RemoveFromPlaylistAction = targets => _ = RemoveFromPlaylistAsync(targets);

        _languageChangedHandler = (_, _) =>
        {
            OnPropertyChanged(nameof(FormattedTrackCount));
            RefreshRadioLabel();
        };
        LocalizationService.Instance.LanguageChanged += _languageChangedHandler;

        _headerHeight = new GridLength(Math.Clamp(
            LibService.Settings.PlaylistHeaderHeight,
            HeaderHeightMin, HeaderHeightMax));

        PlayAllCommand = new AsyncRelayCommand(PlayAllAsync, () => TrackCount > 0);

        RefreshPlaylistCommand = new AsyncRelayCommand(
            RefreshPlaylistAsync,
            () => CanRefreshFromCloud && !IsSyncing);

        ShufflePlayCommand = new AsyncRelayCommand(ShufflePlayAsync, () => TrackCount > 0);
        DownloadAllCommand = new AsyncRelayCommand(DownloadAllAsync, () => TrackCount > 0);
        PlaylistRadioCommand = new AsyncRelayCommand(() => StartPlaylistRadioAsync(PlayerControl.CaptureRadioIntent(), null), () => HasRadioTracks);
        PlaylistRadioStyleCommand = new AsyncRelayCommand<string?>(code =>
        {
            if (!ReferenceEquals(_styleMenuPlaylist, _currentPlaylist) || _styleMenuIntent is not { } intent ||
                intent != PlayerControl.CaptureRadioIntent()) return Task.CompletedTask;
            return YtmRadioFilterCatalog.TryResolveMenuFilter(code, intent.Owner.IsAuthenticated, out var filter)
                ? StartPlaylistRadioAsync(intent, filter) : Task.CompletedTask;
        }, _ => HasRadioTracks);
        _items.StartRadioAction = (track, intent, filter) =>
        {
            if (HasCurrentPlaylistScope()) _ = RequestRadioAsync(track, intent, filter);
        };
        AddToQueueCommand = new RelayCommand(EnqueueUniquePlaylistTracks, () => TrackCount > 0);

        EditPlaylistCommand = new AsyncRelayCommand(EditPlaylistAsync, () => CanEdit);

        OpenAuthorCommand = new RelayCommand(() =>
        {
            var url = _currentPlaylist?.AuthorUrl;
            if (string.IsNullOrEmpty(url)) return;

            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Log.Warn($"[Playlist] Failed to open author URL: {ex.Message}");
            }
        });

        LibService.OnDataChanged += OnLibraryDataChanged;
        _playlistService.OnPlaylistChanged += OnServicePlaylistChanged;
        PlayerControl.PlaybackPurityChanged += OnPlaybackPurityChanged;
    }

    private void OnServicePlaylistChanged(Core.Models.Playlist playlist)
    {
        if (_disposed || playlist.Id != _currentPlaylistId) return;
        InvalidatePlaylist();
        if (IsEffectivelySuspended) return;
        PostToUiIfAlive(() =>
        {
            if (_disposed || IsEffectivelySuspended || playlist.Id != _currentPlaylistId) return;
            if ((DateTime.Now - _lastLocalMutationTime).TotalMilliseconds >= LocalMutationDebounceMs)
            {
                _ = LoadPlaylistAsync(_currentPlaylistId, showLoader: false, CancellationToken.None, forceReload: true);
            }
        });
    }

    private void OnLibraryDataChanged()
    {
        if (_disposed || !IsLikedPlaylist) return;
        InvalidatePlaylist();
        if (IsEffectivelySuspended) return;

        if (!Dispatcher.UIThread.CheckAccess())
        {
            PostToUiIfAlive(OnLibraryDataChanged);
            return;
        }

        if ((DateTime.Now - _lastLocalMutationTime).TotalMilliseconds < LocalMutationDebounceMs)
            return;

        _dataChangedDebounceTimer ??= new DispatcherTimer(
            TimeSpan.FromMilliseconds(600),
            DispatcherPriority.Background,
            (_, _) =>
            {
                _dataChangedDebounceTimer?.Stop();
                if (_disposed || IsEffectivelySuspended || !IsLikedPlaylist || string.IsNullOrEmpty(_currentPlaylistId)) return;

                _ = LoadPlaylistAsync(_currentPlaylistId, showLoader: false, CancellationToken.None, forceReload: true);
            });

        _dataChangedDebounceTimer.Stop();
        _dataChangedDebounceTimer.Start();
    }

    #region Lifecycle

    public override Task OnNavigatedToAsync()
    {
        var baseTask = base.OnNavigatedToAsync();
        PlayerControl.RadioChanged -= RefreshRadioLabel;
        PlayerControl.RadioChanged += RefreshRadioLabel;
        PlayerControl.QueueChanged -= RefreshRadioLabel;
        PlayerControl.QueueChanged += RefreshRadioLabel;
        RefreshRadioLabel();
        IsPageActive = true;
        if (IsLikedPlaylist)
            AmbientColor = ResolvePlaylistAccentColor(isLikedPlaylist: true, colorHex: null);

        if (_currentPlaylist != null && string.Equals(_currentPlaylist.Id, _currentPlaylistId, StringComparison.Ordinal))
            _discordRpc.SetViewingPlaylist(_currentPlaylist);

        OnPropertyChanged(nameof(IsPlayingBarsActive));
        return baseTask;
    }

    public override void OnNavigatedFrom()
    {
        PlayerControl.RadioChanged -= RefreshRadioLabel;
        PlayerControl.QueueChanged -= RefreshRadioLabel;
        IsPageActive = false;
        OnPropertyChanged(nameof(IsPlayingBarsActive));
        base.OnNavigatedFrom();
    }

    protected override void OnSuspend(SuspendLevel level)
    {
        OnPropertyChanged(nameof(IsPlayingBarsActive));
        base.OnSuspend(level);
    }

    protected override void OnResume(SuspendLevel previousLevel)
    {
        base.OnResume(previousLevel);
        UpdatePlaybackState();
        OnPropertyChanged(nameof(IsPlayingBarsActive));
        OnPropertyChanged(nameof(FormattedTrackCount));
    }

    protected override void OnAccountChanged()
    {
        _loadedOwnerScope = null;
        InvalidatePlaylist();
        _playlistLoadCts?.Cancel();
        _currentPlaylist = null;
        TrackCount = 0;
        base.OnAccountChanged();
    }

    #endregion

    #region TrackListBaseViewModel Implementation

    protected override void OnPlay(TrackInfo track) => _ = PlayFromPlaylistAsync(track);

    protected override async Task SaveMoveAsync(int fromVisualIndex, int toVisualIndex, CancellationToken ct)
    {
        if (!HasCurrentPlaylistScope() || _loadedOwnerScope is not { } scope) return;
        _lastLocalMutationTime = DateTime.Now;
        await _playlistService.MovePlaylistTrackAsync(_currentPlaylistId, fromVisualIndex, toVisualIndex, scope, ct);
    }

    internal async Task RemoveFromPlaylistAsync(IReadOnlyList<TrackInfo> targets)
    {
        if (!HasCurrentPlaylistScope() || !CanEdit || targets.Count == 0 || _loadedOwnerScope is not { } scope) return;
        string playlistId = _currentPlaylistId;
        var generation = _playlistLoadCts;

        _lastLocalMutationTime = DateTime.Now;

        var (removedCount, durationRemoved) = RemoveTracksLocally(targets);

        if (removedCount > 0)
        {
            InvalidatePlaylist();
            TrackCount = Math.Max(0, TrackCount - removedCount);
            OnPropertyChanged(nameof(FormattedTrackCount));

            if (durationRemoved > TimeSpan.Zero)
            {
                TotalDuration = TotalDuration > durationRemoved
                    ? TotalDuration - durationRemoved
                    : TimeSpan.Zero;
                FormatDuration();
            }
        }

        try
        {
            await _playlistService.RemoveTracksFromPlaylistAsync(playlistId, targets, scope, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Log.Error($"[Playlist] Failed to remove tracks from '{playlistId}': {ex.Message}");
            if (removedCount == 0 || !HasCurrentPlaylistScope() || _currentPlaylistId != playlistId ||
                !ReferenceEquals(_loadedOwnerScope, scope)) return;

            // Even if navigation started a newer load, do not treat this playlist as clean
            // after the failed optimistic delete. Only reload the current operation immediately.
            InvalidatePlaylist();
            if (IsCurrentPlaylistOperation(playlistId, scope, generation) && !IsEffectivelySuspended && IsPageActive)
                await LoadPlaylistAsync(playlistId, showLoader: false, CancellationToken.None, forceReload: true);
        }
    }

    #endregion

    public Task LoadPlaylistAsync(string playlistId) =>
        LoadPlaylistAsync(playlistId, showLoader: true, CancellationToken.None, forceReload: false);

    private CancellationTokenSource ReplacePlaylistLoadCts()
    {
        var nextCts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _playlistLoadCts, nextCts);
        previous?.Cancel();
        return nextCts;
    }

    private async Task LoadPlaylistAsync(string playlistId, bool showLoader, CancellationToken ct, bool forceReload = false)
    {
        if (_disposed) return;
        var scope = _playlistService.CaptureOwnerScope();

        bool isDifferentPlaylist = !string.Equals(_currentPlaylistId, playlistId, StringComparison.Ordinal);

        // Revisiting the exact same unmodified playlist: skip full SQLite reload, TrackInfo
        // allocations, and VirtualTrackList reset (ItemsRepeater teardown/re-measure).
        if (!isDifferentPlaylist
            && !forceReload
            && Volatile.Read(ref _playlistRevision) == _appliedPlaylistRevision
            && _currentPlaylist != null
            && _loadedOwnerScope is { } loadedScope
            && _playlistService.IsOwnerScopeCurrent(loadedScope, ct))
        {
            _items.SourceContextId = playlistId;
            if (IsPageActive)
                _discordRpc.SetViewingPlaylist(_currentPlaylist);
            UpdatePlaybackState();
            return;
        }

        var loadCts = ReplacePlaylistLoadCts();
        using var externalReg = ct.CanBeCanceled
            ? ct.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), loadCts)
            : default;
        var loadCt = loadCts.Token;

        if (isDifferentPlaylist)
        {
            _currentPlaylist = null;
            _loadedOwnerScope = null;
            InvalidatePlaylist();
            ClearFilterSilent();
            IsLikedPlaylist = string.Equals(playlistId, LibraryService.LikedPlaylistId, StringComparison.Ordinal);
            AmbientColor = ResolvePlaylistAccentColor(IsLikedPlaylist, colorHex: null);
            IsPlayingThisPlaylist = false;
            IsQueuePure = false;
            IsPlayingPure = false;
            OnPropertyChanged(nameof(IsPlayingBarsActive));
        }

        _currentPlaylistId = playlistId;
        _items.SourceContextId = playlistId;
        IsLoading = showLoader;
        long loadRevision = Volatile.Read(ref _playlistRevision);

        try
        {
            loadCt.ThrowIfCancellationRequested();

            var payload = await Task.Run(async () =>
            {
                var playlist = await _playlistService.GetPlaylistAsync(playlistId, scope, loadCt).ConfigureAwait(false);
                if (playlist is null || !_playlistService.IsOwnerScopeCurrent(scope, loadCt)) return null;
                var trackIds = await _playlistService.GetPlaylistTrackIdsAsync(playlistId, scope, loadCt).ConfigureAwait(false);
                if (!_playlistService.IsOwnerScopeCurrent(scope, loadCt)) return null;
                var tracks = await _playlistService.GetPlaylistTracksAsync(playlistId, scope, loadCt).ConfigureAwait(false);
                if (!_playlistService.IsOwnerScopeCurrent(scope, loadCt)) return null;

                var totalDuration = TimeSpan.Zero;
                for (int i = 0; i < tracks.Count; i++)
                {
                    if (tracks[i].Duration > TimeSpan.Zero)
                        totalDuration += tracks[i].Duration;
                }

                return new PlaylistLoadPayload(playlist, trackIds, totalDuration, tracks);
            }, loadCt).ConfigureAwait(false);

            if (payload is null || !_playlistService.IsOwnerScopeCurrent(scope, loadCt)) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed || !ReferenceEquals(_playlistLoadCts, loadCts) ||
                    !_playlistService.IsOwnerScopeCurrent(scope, loadCt)) return;

                bool preserveSelection = !isDifferentPlaylist && ReferenceEquals(_loadedOwnerScope, scope);
                _loadedOwnerScope = scope;
                ApplyLoadedPayload(payload);
                SetTracks(payload.Tracks, payload.TrackIds, preserveSelection);

                // Only a successfully published snapshot accounts for the revision it actually read.
                // Notifications during the read/publication stay dirty for the next navigation.
                if (_disposed || !ReferenceEquals(_playlistLoadCts, loadCts) ||
                    !_playlistService.IsOwnerScopeCurrent(scope, loadCt)) return;
                _appliedPlaylistRevision = loadRevision;

                if (isDifferentPlaylist)
                    ScrollToTopRequested?.Invoke();

                _ = LoadAmbientColorAsync(payload.Playlist, payload.Playlist.ThumbnailUrl, IsLikedPlaylist, scope, loadCt);
                _ = HydrateCacheStatusAsync(loadCt);

                UpdatePlaybackState();
            }, DispatcherPriority.Normal);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Error($"[Playlist] Error loading playlist '{playlistId}': {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_playlistLoadCts, loadCts))
            {
                RunOnUiIfAlive(() =>
                {
                    if (ReferenceEquals(_playlistLoadCts, loadCts))
                        IsLoading = false;
                });
            }
        }
    }

    private void ApplyLoadedPayload(PlaylistLoadPayload payload)
    {
        var playlist = payload.Playlist;
        _currentPlaylist = playlist;

        PlaylistName = playlist.Name;
        ThumbnailUrl = playlist.ThumbnailUrl;
        Description = playlist.Description;
        IsLikedPlaylist = _currentPlaylistId == LibraryService.LikedPlaylistId;

        AuthorName = playlist.Author;
        ShowAuthor = !string.IsNullOrEmpty(playlist.Author);
        IsReadOnly = playlist.IsReadOnly;
        CanEdit = playlist.IsEditable;
        IsPrivate = playlist.Visibility == PlaylistVisibility.Private;
        IsUnlisted = playlist.Visibility == PlaylistVisibility.Unlisted;

        _items.IsPlaylistContext = CanEdit;

        HasCloudSource = playlist.HasCloudLink || (IsLikedPlaylist && _auth.IsAuthenticated);
        CanRefreshFromCloud = playlist.CanPullFromCloud || (IsLikedPlaylist && _auth.IsAuthenticated);
        HasStatusChips = IsReadOnly || IsPrivate || IsUnlisted || HasCloudSource;
        LastSyncedText = FormatRelativeTime(playlist.LastSyncedAtUtc);

        FormattedViewCount = FormatViewCount(playlist.ViewCount);
        FormattedReleaseDate = FormatReleaseDate(playlist.ReleaseDate);

        OnPropertyChanged(nameof(PlaylistYoutubeUrl));
        HasYoutubeLink = PlaylistYoutubeUrl is not null;

        TrackCount = payload.TrackIds.Count;
        OnPropertyChanged(nameof(FormattedTrackCount));

        TotalDuration = payload.TotalDuration;
        FormatDuration();

        if (IsPageActive)
            _discordRpc.SetViewingPlaylist(playlist);
    }

    private async Task LoadAmbientColorAsync(
        Core.Models.Playlist targetPlaylist,
        string? thumbnailUrl,
        bool isLiked,
        TrackRegistry.OwnerScope scope,
        CancellationToken ct)
    {
        try
        {
            if (isLiked)
            {
                await SetAmbientColorAsync(
                    ResolvePlaylistAccentColor(isLikedPlaylist: true, colorHex: null),
                    targetPlaylist.Id,
                    scope,
                    ct);
                return;
            }

            if (ResolvePlaylistAccentColor(isLikedPlaylist: false, targetPlaylist.EffectiveColor) is { } cachedColor)
            {
                await SetAmbientColorAsync(cachedColor, targetPlaylist.Id, scope, ct);
                return;
            }

            if (string.IsNullOrEmpty(thumbnailUrl) || !PlaylistEditorViewModel.IsValidUri(thumbnailUrl))
            {
                await SetAmbientColorAsync(null, targetPlaylist.Id, scope, ct);
                return;
            }

            var dominantColor = await _dominantColor.GetDominantColorAsync(thumbnailUrl);
            if (_disposed || !_playlistService.IsOwnerScopeCurrent(scope, ct))
                return;

            if (dominantColor is not null)
            {
                _ = SaveComputedColorAsync(targetPlaylist, dominantColor.Value, scope, ct);
                await SetAmbientColorAsync(dominantColor.Value, targetPlaylist.Id, scope, ct);
            }
            else
            {
                await SetAmbientColorAsync(null, targetPlaylist.Id, scope, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Warn($"[Playlist] Ambient color error: {ex.Message}");
            if (!ct.IsCancellationRequested && !_disposed)
                await SetAmbientColorAsync(null, targetPlaylist.Id, scope, ct);
        }
    }

    private async Task SaveComputedColorAsync(Core.Models.Playlist targetPlaylist, Color color,
        TrackRegistry.OwnerScope scope, CancellationToken ct)
    {
        if (!_playlistService.IsOwnerScopeCurrent(scope, ct)) return;
        var colorHex = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        if (string.Equals(targetPlaylist.ComputedColor, colorHex, StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            targetPlaylist.ComputedColor = colorHex;
            await _playlistService.UpdateComputedColorAsync(targetPlaylist.Id, colorHex, scope, ct);
        }
        catch (Exception ex)
        {
            Log.Warn($"[Playlist] Failed to save ComputedColor: {ex.Message}");
        }
    }

    private async Task SetAmbientColorAsync(Color? color, string targetPlaylistId, TrackRegistry.OwnerScope scope,
        CancellationToken ct) =>
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!_disposed && _playlistService.IsOwnerScopeCurrent(scope, ct) &&
                string.Equals(_currentPlaylistId, targetPlaylistId, StringComparison.Ordinal))
                AmbientColor = color;
        });

    #region Playback

    private bool HasCurrentPlaylistScope() => !_disposed && _loadedOwnerScope is { } scope &&
        _playlistService.IsOwnerScopeCurrent(scope) && _currentPlaylist?.Id == _currentPlaylistId;

    private List<TrackInfo> GetPlaylistTracksSnapshot() => HasCurrentPlaylistScope() ? GetItemsSnapshot() : [];

    private Task StartPlaylistRadioAsync(PlaybackController.RadioIntent intent, YtmFilterToken? filter)
    {
        var tracks = GetPlaylistTracksSnapshot();
        return tracks.Count == 0 || _currentPlaylist is not { } playlist ? Task.CompletedTask :
            PlayerControl.StartPlaylistRadioAsync(playlist.Id, playlist.YoutubeId, PlaylistName, tracks, intent, filter);
    }

    private async Task PlayAllAsync()
    {
        if (TrackCount == 0 || !HasCurrentPlaylistScope()) return;

        if (IsQueuePure)
        {
            await PlayerControl.PlayPauseAsync();
            return;
        }

        var allTracks = GetPlaylistTracksSnapshot();
        if (allTracks.Count == 0) return;

        IsShuffleActive = false;
        await PlayerControl.PlayPlaylistAsync(
            _currentPlaylistId,
            allTracks,
            playlistName: PlaylistName);
    }

    private async Task ShufflePlayAsync()
    {
        if (TrackCount == 0) return;
        var allTracks = GetPlaylistTracksSnapshot();
        if (allTracks.Count == 0) return;

        await PlayerControl.PlayPlaylistAsync(
            _currentPlaylistId,
            allTracks,
            enableShuffle: true,
            playlistName: PlaylistName);

        IsShuffleActive = true;
        _shuffleAnimationTimer ??= new DispatcherTimer(
            TimeSpan.FromMilliseconds(800),
            DispatcherPriority.Normal,
            (_, _) =>
            {
                IsShuffleActive = false;
                _shuffleAnimationTimer?.Stop();
            });

        _shuffleAnimationTimer.Stop();
        _shuffleAnimationTimer.Start();
    }

    private async Task PlayFromPlaylistAsync(TrackInfo track)
    {
        if (!HasCurrentPlaylistScope()) return;
        IsShuffleActive = false;
        var (tracks, preservePrefixCount) = BuildPlaybackQueueForClick(track);

        await PlayerControl.PlayPlaylistAsync(
            _currentPlaylistId,
            tracks,
            track,
            enableShuffle: null,
            playlistName: PlaylistName,
            preservePrefixCount: preservePrefixCount);
    }

    private async Task DownloadAllAsync()
    {
        if (!HasCurrentPlaylistScope()) return;
        IsDownloadingActive = true;
        var allTracks = GetPlaylistTracksSnapshot();

        _downloadAnimationTimer ??= new DispatcherTimer(
            TimeSpan.FromSeconds(2),
            DispatcherPriority.Normal,
            (_, _) =>
            {
                IsDownloadingActive = false;
                _downloadAnimationTimer?.Stop();
            });

        _downloadAnimationTimer.Stop();
        _downloadAnimationTimer.Start();

        await Downloads.StartDownloadsBatchAsync(allTracks);
    }

    private void EnqueueUniquePlaylistTracks()
    {
        var tracks = GetPlaylistTracksSnapshot();
        if (tracks.Count == 0) return;
        PlayerControl.EnqueuePlaylistWithNotification(tracks, PlaylistName);
    }

    private void OnPlaybackPurityChanged(string? activeId, bool isPure, bool isPlayingPure) => UpdatePlaybackState();

    private void UpdatePlaybackState()
    {
        bool isThis = string.Equals(PlayerControl.ActivePlaylistId, _currentPlaylistId, StringComparison.Ordinal);
        IsPlayingThisPlaylist = isThis;
        IsPlaybackActive = PlayerControl.IsPlaying;
        IsQueuePure = isThis && PlayerControl.IsQueuePure;
        IsPlayingPure = isThis && PlayerControl.IsPlayingPure;
        OnPropertyChanged(nameof(IsPlayingBarsActive));
        OnPropertyChanged(nameof(PlayButtonTooltip));
    }

    #endregion

    #region Sync & Edit

    private bool IsCurrentPlaylistOperation(string playlistId, TrackRegistry.OwnerScope scope,
        CancellationTokenSource? loadGeneration) =>
        !_disposed && _playlistService.IsOwnerScopeCurrent(scope) &&
        MatchesPlaylistOperation(playlistId, scope, loadGeneration, _currentPlaylistId, _loadedOwnerScope, _playlistLoadCts);

    internal static bool MatchesPlaylistOperation(string playlistId, TrackRegistry.OwnerScope scope,
        CancellationTokenSource? loadGeneration, string currentPlaylistId, TrackRegistry.OwnerScope? currentScope,
        CancellationTokenSource? currentLoadGeneration) =>
        ReferenceEquals(scope, currentScope) && ReferenceEquals(loadGeneration, currentLoadGeneration) &&
        currentPlaylistId == playlistId;

    private async Task RefreshPlaylistAsync()
    {
        if (!CanRefreshFromCloud || !HasCurrentPlaylistScope() || _loadedOwnerScope is not { } scope) return;
        if (Interlocked.Exchange(ref _syncInProgressGate, 1) != 0)
            return;

        string playlistId = _currentPlaylistId;
        string playlistName = PlaylistName;
        bool isLikedPlaylist = IsLikedPlaylist;
        var generation = _playlistLoadCts;
        bool StillCurrent() => IsCurrentPlaylistOperation(playlistId, scope, generation);

        async Task<bool> ReloadCurrentAsync(bool showLoader = true)
        {
            if (!StillCurrent()) return false;
            var load = LoadPlaylistAsync(playlistId, showLoader, CancellationToken.None, forceReload: true);
            generation = _playlistLoadCts;
            await load;
            return StillCurrent();
        }

        IsSyncing = true;

        try
        {
            if (!StillCurrent()) return;
            var notifications = AppEntry.Services.GetRequiredService<NotificationService>();

            if (isLikedPlaylist)
            {
                await _playlistService.SyncLikedTracksAsync();
                if (!await ReloadCurrentAsync()) return;

                await notifications.ShowToastAsync(
                    titleKey: "Playlist_SyncComplete_Toast_Title",
                    messageKey: "Sync_Success_Msg_LikedOnly",
                    severity: NotificationSeverity.Success);
                if (StillCurrent()) NotificationService.PlaySuccessSound();
            }
            else
            {
                var preview = await _playlistService.BuildPreviewAsync(playlistId, scope, CancellationToken.None);
                if (!StillCurrent()) return;
                if (preview == null)
                {
                    var current = await _playlistService.GetPlaylistAsync(playlistId, scope, CancellationToken.None);
                    if (!StillCurrent()) return;
                    if (current is { SyncMode: PlaylistSyncMode.LocalOnly })
                    {
                        await ReloadCurrentAsync();
                        return;
                    }

                    await notifications.ShowToastAsync(
                        titleKey: "Dialog_Error_Title",
                        messageKey: "Playlist_SyncFetchFailed",
                        severity: NotificationSeverity.Error);
                    return;
                }

                var updatedPlaylist = await _playlistService.GetPlaylistAsync(playlistId, scope, CancellationToken.None);
                if (!StillCurrent() || updatedPlaylist == null || string.IsNullOrEmpty(preview.YoutubePlaylistId) ||
                    !string.Equals(updatedPlaylist.YoutubeId, preview.YoutubePlaylistId, StringComparison.Ordinal)) return;
                _currentPlaylist = updatedPlaylist;

                if (!preview.HasAnyDifference)
                {
                    Log.Info($"[Playlist] Sync check for '{playlistName}' ({playlistId}): no differences found.");
                    if (!await ReloadCurrentAsync(showLoader: false)) return;
                    await notifications.ShowToastAsync(
                        titleKey: "Playlist_SyncWithCloud",
                        messageKey: "Playlist_SyncNoChanges",
                        severity: NotificationSeverity.Info);
                    return;
                }

                PlaylistSyncOptions? options;
                if (updatedPlaylist is { CanSyncToCloud: false } or { IsReadOnly: true })
                {
                    Log.Info($"[Playlist] Playlist '{playlistName}' is read-only/foreign (Ownership={updatedPlaylist.Ownership}). " +
                             "Skipping sync dialog and pulling cloud state directly (ReplaceLocal).");
                    options = new PlaylistSyncOptions
                    {
                        Strategy = PlaylistSyncStrategy.ReplaceLocal,
                        SyncName = preview.NameDiffers,
                        SyncDescription = preview.DescriptionDiffers,
                        SyncThumbnail = preview.ThumbnailDiffers,
                        SyncTracks = preview.TracksDiffer
                    };
                }
                else
                {
                    options = await _dialog.ShowPlaylistSyncDialogAsync(preview);
                    if (!StillCurrent()) return;
                    if (options == null)
                    {
                        Log.Info($"[Playlist] Sync dialog cancelled by user for '{playlistName}'.");
                        await ReloadCurrentAsync(showLoader: false);
                        return;
                    }
                }

                if (!StillCurrent()) return;
                _lastLocalMutationTime = DateTime.Now;
                var result = await _playlistService.ApplySyncAsync(playlistId, preview, options, scope, CancellationToken.None);
                if (!StillCurrent()) return;

                if (result.Success)
                {
                    _lastLocalMutationTime = DateTime.Now;
                    if (!await ReloadCurrentAsync()) return;

                    if (result.TracksAddedLocally > 0 || result.TracksAddedToCloud > 0 ||
                        result.TracksRemovedLocally > 0 || result.TracksRemovedFromCloud > 0 ||
                        result.MetadataChanged)
                    {
                        await notifications.ShowToastAsync(
                            titleKey: "Playlist_SyncComplete_Toast_Title",
                            messageKey: "Playlist_SyncSuccess_Details",
                            messageArgs:
                            [
                                result.TracksAddedLocally, result.TracksAddedToCloud,
                                result.TracksRemovedLocally, result.TracksRemovedFromCloud
                            ],
                            severity: NotificationSeverity.Success);
                        if (StillCurrent()) NotificationService.PlaySuccessSound();
                    }
                }
                else
                {
                    await _dialog.ShowInfoAsync(
                        SL["Dialog_Error_Title"],
                        result.ErrorMessage ?? SL["Playlist_SyncFailed"]);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[Playlist] Sync error: {ex.Message}");
            if (StillCurrent())
                await _dialog.ShowInfoAsync(SL["Dialog_Error_Title"], ex.Message);
        }
        finally
        {
            IsSyncing = false;
            Volatile.Write(ref _syncInProgressGate, 0);
        }
    }

    private async Task EditPlaylistAsync()
    {
        if (!HasCurrentPlaylistScope() || _loadedOwnerScope is not { } scope) return;
        string playlistId = _currentPlaylistId;
        var generation = _playlistLoadCts;
        _lastLocalMutationTime = DateTime.Now;
        var result = await _editService.EditPlaylistAsync(
            playlistId,
            _mainWindow.LockNavigation,
            _mainWindow.UnlockNavigation,
            scope);

        if (result is { Changed: true } && IsCurrentPlaylistOperation(playlistId, scope, generation))
        {
            _lastLocalMutationTime = DateTime.Now;
            InvalidatePlaylist();
            await LoadPlaylistAsync(playlistId, showLoader: true, CancellationToken.None, forceReload: true);
        }
    }

    #endregion

    #region Formatting

    private static string? FormatViewCount(long? views)
    {
        if (views is null or <= 0) return null;

        long v = views.Value;
        if (v < 1_000_000)
            return SL.GetPlural("Playlist_Views", (int)v);

        string number = v >= 1_000_000_000
            ? string.Create(CultureInfo.CurrentCulture, $"{v / 1_000_000_000.0:0.#}B")
            : string.Create(CultureInfo.CurrentCulture, $"{v / 1_000_000.0:0.#}M");

        var pattern = SL["Playlist_Views_other"];
        return string.Format(CultureInfo.CurrentCulture, pattern, number);
    }

    private static string? FormatReleaseDate(DateOnly? date)
    {
        if (date is null) return null;

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        int daysDiff = today.DayNumber - date.Value.DayNumber;

        if (daysDiff == 0) return SL["Playlist_Updated_JustNow"];
        if (daysDiff == 1) return SL["Playlist_Updated_Yesterday"];
        if (daysDiff is > 1 and < 7)
            return string.Format(SL["Playlist_Updated_DaysAgo"], daysDiff);

        return date.Value.ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }

    private void FormatDuration()
    {
        int totalHours = (int)TotalDuration.TotalHours;
        int minutes = TotalDuration.Minutes;
        int seconds = TotalDuration.Seconds;

        FormattedDuration = totalHours > 0
            ? $"{totalHours}{SL["Duration_Hours"]} {minutes}{SL["Duration_Minutes"]}"
            : minutes > 0
                ? $"{minutes}{SL["Duration_Minutes"]} {seconds}{SL["Duration_Seconds"]}"
                : $"{seconds}{SL["Duration_Seconds"]}";
    }

    private static string? FormatRelativeTime(DateTime? utcTime)
    {
        if (utcTime is null) return null;

        var diff = DateTime.UtcNow - utcTime.Value;
        if (diff.TotalMinutes < 1) return SL["Playlist_Synced_JustNow"];
        if (diff.TotalHours < 1) return string.Format(SL["Playlist_Synced_MinutesAgo"], (int)diff.TotalMinutes);
        if (diff.TotalDays < 1) return string.Format(SL["Playlist_Synced_HoursAgo"], (int)diff.TotalHours);
        if (diff.TotalDays < 7) return string.Format(SL["Playlist_Synced_DaysAgo"], (int)diff.TotalDays);
        if (diff.TotalDays < 30) return string.Format(SL["Playlist_Synced_WeeksAgo"], (int)(diff.TotalDays / 7));
        return string.Format(SL["Playlist_Synced_MonthsAgo"], (int)(diff.TotalDays / 30));
    }

    #endregion

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;

            LocalizationService.Instance.LanguageChanged -= _languageChangedHandler;
            LibService.OnDataChanged -= OnLibraryDataChanged;
            _playlistService.OnPlaylistChanged -= OnServicePlaylistChanged;
            PlayerControl.PlaybackPurityChanged -= OnPlaybackPurityChanged;

            _dataChangedDebounceTimer?.Stop();
            _dataChangedDebounceTimer = null;

            _shuffleAnimationTimer?.Stop();
            _shuffleAnimationTimer = null;

            _downloadAnimationTimer?.Stop();
            _downloadAnimationTimer = null;

            Interlocked.Exchange(ref _playlistLoadCts, null)?.Cancel();

            _items.RemoveFromPlaylistAction = null;
            PlayerControl.RadioChanged -= RefreshRadioLabel;
            PlayerControl.QueueChanged -= RefreshRadioLabel;
            _items.StartRadioAction = null;
            ScrollToTopRequested = null;
        }
        base.Dispose(disposing);
    }

    private sealed record PlaylistLoadPayload(
        Core.Models.Playlist Playlist,
        List<string> TrackIds,
        TimeSpan TotalDuration,
        List<TrackInfo> Tracks);
}
