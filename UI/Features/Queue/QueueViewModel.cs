using Avalonia.Media;
using Avalonia.Threading;

namespace LMP.UI.Features.Queue;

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
    private bool _isLikedSource;
    private CancellationTokenSource? _colorLoadCts;
    private TimeSpan _elapsedBeforeCurrent;
    private TimeSpan _totalQueueDuration;
    private long _lastRenderedPositionSecond = long.MinValue;
    private int _queueSyncPending;
    private bool _isPageActive;
    private bool _isLivePositionSubscribed;
    private bool _disposed;

    [ObservableProperty] public partial int CurrentTrackIndex { get; private set; } = -1;
    [ObservableProperty] public partial string CurrentTrackNumberDisplay { get; private set; } = string.Empty;
    [ObservableProperty] public partial string FormattedElapsedDuration { get; private set; } = string.Empty;
    [ObservableProperty] public partial string FormattedRemainingDuration { get; private set; } = string.Empty;
    [ObservableProperty] public partial string FormattedTotalDuration { get; private set; } = string.Empty;
    [ObservableProperty] public partial string QueueTimeTooltip { get; private set; } = string.Empty;
    [ObservableProperty] public partial double QueueProgressRatio { get; private set; }
    [ObservableProperty] public partial bool HasSourcePlaylist { get; private set; }
    [ObservableProperty] public partial bool IsQueueMixed { get; private set; }
    [ObservableProperty] public partial Color? SourcePlaylistColor { get; private set; }

    protected override bool HandlesAccountChanges => false;

    public IVirtualTrackList QueueItems => Items;

    public bool IsEmpty => TotalCount == 0;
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
        GoToSourcePlaylistCommand = new RelayCommand(GoToSourcePlaylist, () => HasSourcePlaylist);
        ClearQueueCommand = new RelayCommand(AudioClearQueue, CanClearQueue);
        ShuffleQueueCommand = new RelayCommand(AudioShuffleQueue, () => TotalCount > 1);
        DownloadAllCommand = new AsyncRelayCommand(DownloadAllAsync, () => TotalCount > 0);
        SaveQueueToPlaylistCommand = new AsyncRelayCommand(SaveQueueToPlaylistAsync, () => TotalCount > 0);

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

        var rawQueue = PlayerControl.Queue;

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

        RecalculateQueueTimingState(rawQueue);
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CanReorderItems));
        NotifyCommandStates();
        SyncSourcePlaylistState();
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
            if (existing == null || !string.Equals(existing.Id, rawQueue[i].Id, StringComparison.Ordinal))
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

    private Task DownloadAllAsync() => Downloads.StartDownloadsBatchAsync(PlayerControl.Queue);

    /// <summary>
    /// Saves the current playback queue to a new playlist with optional binding to YouTube Music.
    /// </summary>
    private Task<Core.Models.Playlist?> SaveQueueToPlaylistAsync() =>
        _editService.CreatePlaylistAsync(PlayerControl.Queue);

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _isPageActive = false;
            UpdateLivePositionSubscription(isSuspended: true);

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