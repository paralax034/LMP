using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using LMP.Core.Youtube.Exceptions;
using LMP.UI.Controls;

namespace LMP.UI.Features.Player;

/// <summary>
/// ViewModel for the bottom player control bar (Player Bar).
/// </summary>
public sealed partial class PlayerBarViewModel : ViewModelBase
{
    #region Constants - UI & UX

    private const int HintDisplayDurationMs = 1500;
    private const int FallbackPositionIntervalMs = 500;
    private const int ShuffleAnimationDurationMs = 500;

    /// <summary>
    /// Maximum allowed bitrate difference (kbps) for matching
    /// a downloaded format with a cache record.
    /// Prevents false matches within the same normalized bucket
    /// (e.g., 55 and 69 kbps → both fall into bucket 64, delta = 14 > 10).
    /// </summary>
    private const int BitrateMatchEpsilonKbps = 10;

    /// <summary>Timeout after which the Reset state is considered hung (sec).</summary>
    private const int StaleResetTimeoutSec = 3;

    /// <summary>Audio playback time threshold for determining activity (sec).</summary>
    private const double AudioIsPlayingThresholdSec = 0.5;

    #endregion

    #region Constants - Audio & Volume

    private const int DefaultVolume = 50;
    private const int DefaultMaxVolume = 100;
    private const int VolumeScrollStepDivisor = 200;

    #endregion

    #region Fields

    private readonly PlaybackEngine _audio = null!;
    private readonly LibraryService _library = null!;
    private readonly YoutubeProvider _youtube = null!;
    private readonly PlaybackController _playerControl = null!;
    private readonly NotificationService _notificationService = null!;

    /// <summary>
    /// Cache of tracks for which fetching formats is impossible due to content restrictions.
    /// Key = trackId, value = restriction reason.
    /// Excludes network errors as they are transient and not cached.
    /// </summary>
    private readonly Dictionary<string, LoginRequiredReason> _restrictedTracks = [];

    private CancellationTokenSource? _formatsCts;

    private DispatcherTimer? _fallbackTimer;
    private DispatcherTimer? _shuffleAnimationTimer;

    private TrackInfo? _observedTrack;
    private TrackInfo? _observedLikeTrack;
    private TrackRegistry.OwnerScope? _likeProjectionScope;
    private long _likeProjectionRevision;

    private bool _isSeeking;
    private bool _isFormatsFlyoutOpen;
    private bool _isInitializing;
    private bool _disposed;

    private int _lastVolumeBeforeMute;

    private DateTime _trackResetStartTime;
    private string? _pendingStreamInfoTrackId;
    private string _lastValidStreamInfo = "";

    private CancellationTokenSource? _activeHintCts;
    private Action<bool>? _activeHintSetter;

    #endregion

    #region Properties - Playback State

    [ObservableProperty] public partial TrackInfo? CurrentTrack { get; private set; }
    [ObservableProperty] public partial bool IsLoading { get; private set; }
    [ObservableProperty] public partial bool IsPlaying { get; private set; }
    [ObservableProperty] public partial bool IsPaused { get; private set; }
    [ObservableProperty] public partial bool HasTrack { get; private set; }
    [ObservableProperty] public partial bool IsLiked { get; private set; }
    [ObservableProperty] public partial bool IsNavigating { get; private set; }
    [ObservableProperty] public partial bool IsTrackResetting { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FormatsRefreshTooltip))]
    public partial bool IsFormatsLoading { get; private set; }

    public string FormatsRefreshTooltip => IsFormatsLoading ? SL["Nav_PleaseWait"] : SL["Stream_RefreshFormats"];

    public string? CurrentTrackUrl => CurrentTrack?.Url;

    public string SafeTitle => CurrentTrack?.Title ?? SL["Player_NotPlaying"];
    public string SafeAuthor => CurrentTrack?.Author ?? "";
    public string? SafeThumbnail => CurrentTrack?.ThumbnailUrl;

    #endregion

    #region Properties - Queue Info

    [ObservableProperty] public partial int CurrentTrackIndex { get; private set; }
    [ObservableProperty] public partial int TotalTracksInQueue { get; private set; }
    [ObservableProperty] public partial bool HasQueueToShuffle { get; private set; }

    public string CurrentTrackIndexDisplay => (CurrentTrackIndex + 1).ToString();

    #endregion

    #region Properties - Seek & Duration

    [ObservableProperty] public partial TimeSpan Position { get; set; }
    [ObservableProperty] public partial TimeSpan Duration { get; private set; }
    [ObservableProperty] public partial double PositionSeconds { get; set; }
    [ObservableProperty] public partial double DurationSeconds { get; private set; }
    [ObservableProperty] public partial bool IsSeekBusy { get; private set; }
    [ObservableProperty] public partial bool IsSeekPreviewVisible { get; set; }

    #endregion

    #region Properties - Buffer Progress

    [ObservableProperty] public partial double BufferProgressPercent { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<(double Start, double End)> BufferedRanges { get; private set; } = [];

    public bool UseSegmentedBuffer => BufferedRanges.Count > 1;
    [ObservableProperty] public partial bool IsFullyBuffered { get; private set; }

    #endregion

    #region Properties - Volume

    [ObservableProperty] public partial int Volume { get; set; }
    [ObservableProperty] public partial int MaxVolume { get; private set; } = DefaultMaxVolume;
    [ObservableProperty] public partial bool VolumeBoostEnabled { get; private set; } = true;

    public bool IsMuted => Volume < 1;

    partial void OnVolumeChanged(int value)
    {
        if (!_isInitializing && _playerControl.CurrentVolume != value)
        {
            _playerControl.SetVolume(value);
        }

        RaiseVolumePropertiesChanged();
    }

    #endregion

    #region Properties - Repeat & Shuffle

    [ObservableProperty] public partial bool IsShuffleAnimating { get; private set; }
    [ObservableProperty] public partial bool AutoShuffleEnabled { get; private set; }
    [ObservableProperty] public partial RepeatMode RepeatMode { get; set; }

    public bool IsRepeatNone => RepeatMode == RepeatMode.None;
    public bool IsRepeatOne => RepeatMode == RepeatMode.One;
    public bool IsRepeatAll => RepeatMode == RepeatMode.All;

    #endregion

    #region Properties - Hints

    [ObservableProperty] public partial bool IsRepeatHintVisible { get; private set; }
    [ObservableProperty] public partial string RepeatHintText { get; private set; } = "";
    [ObservableProperty] public partial bool IsLikeHintVisible { get; private set; }
    [ObservableProperty] public partial string LikeHintText { get; private set; } = "";

    #endregion

    #region Properties - Stream Info

    [ObservableProperty] public partial string StreamInfo { get; private set; } = "";
    [ObservableProperty] public partial bool ShowStreamInfo { get; private set; }
    [ObservableProperty] public partial string NetworkSpeedText { get; private set; } = "";
    [ObservableProperty] public partial string PingText { get; private set; } = "";
    [ObservableProperty] public partial IBrush PingBrush { get; private set; } = Brushes.White;
    [ObservableProperty] public partial FontWeight PingWeight { get; private set; } = FontWeight.SemiBold;
    [ObservableProperty] public partial bool ShowNetworkStats { get; private set; }

    public ObservableCollection<StreamOption> AvailableFormats { get; } = [];

    #endregion

    #region Properties - Equalizer

    /// <summary>
    /// Shared equalizer state and preset management ViewModel.
    /// </summary>
    public EqualizerScopeViewModel Equalizer { get; }

    #endregion

    #region Properties - Tooltips

    public string ShuffleTooltip => AutoShuffleEnabled
        ? SL["Player_Shuffle_AutoEnabled"]
        : SL["Player_Shuffle_AutoDisabled"];

    public static string PreviousTooltip => SL["Player_Previous"];
    public static string NextTooltip => SL["Player_Next"];

    public bool ShowPauseIcon => IsPlaying || (IsLoading && _audio.ShouldPlayIntent);

    public string PlayPauseTooltip => ShowPauseIcon
        ? SL["Player_Pause"]
        : SL["Player_Play"];

    public string RepeatTooltip => RepeatMode switch
    {
        RepeatMode.None => SL["Player_Repeat_Off"],
        RepeatMode.All => SL["Player_Repeat_All"],
        RepeatMode.One => SL["Player_Repeat_One"],
        _ => ""
    };

    public string LikeTooltip => IsLiked
        ? SL["Track_Unlike"]
        : SL["Track_Like"];

    public string MuteTooltip => IsMuted
        ? SL["Player_Unmute"]
        : SL["Player_Mute"];

    public string TrackNumberTooltip => string.Format(
        SL["Player_TrackNumber"],
        CurrentTrackIndex + 1,
        TotalTracksInQueue);

    public string DurationTooltip
    {
        get
        {
            if (IsLoading || DurationSeconds <= 0)
                return SL["Player_Loading_Duration"];

            return string.Format(
                SL["Player_Duration"],
                FormatTime(Position),
                FormatTime(Duration));
        }
    }

    #endregion

    #region Commands

    public IAsyncRelayCommand PlayPauseCommand { get; private set; } = null!;
    public IAsyncRelayCommand PreviousCommand { get; private set; } = null!;
    public IAsyncRelayCommand NextCommand { get; private set; } = null!;
    public IRelayCommand ShuffleQueueCommand { get; private set; } = null!;
    public IRelayCommand ToggleAutoShuffleCommand { get; private set; } = null!;
    public IRelayCommand ToggleRepeatCommand { get; private set; } = null!;
    public IAsyncRelayCommand ToggleLikeCommand { get; private set; } = null!;
    public IRelayCommand ToggleMuteCommand { get; private set; } = null!;
    public IAsyncRelayCommand LoadFormatsCommand { get; private set; } = null!;
    public IAsyncRelayCommand ForceLoadFormatsCommand { get; private set; } = null!;
    public IAsyncRelayCommand<StreamOption> SwitchFormatCommand { get; private set; } = null!;

    #endregion

    #region Events for View

    public event Action? SuspendRequested;
    public event Action? ResumeRequested;

    #endregion

    #region Constructor

    public PlayerBarViewModel(
        PlaybackEngine audio,
        LibraryService library,
        YoutubeProvider youtube,
        PlaybackController playerControl,
        NotificationService notificationService)
    {
        _audio = audio;
        _library = library;
        _youtube = youtube;
        _playerControl = playerControl;
        _notificationService = notificationService;
        Equalizer = new EqualizerScopeViewModel(audio, library);

        Log.Debug("[PlayerBar] Created, initializing...");

        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        _youtube.AuthService.OnAuthStateChanged += ClearRestrictedTracksCache;

        // Commands must be created BEFORE initializing settings and subscribing to events
        SetupCommands();
        InitializeFromSettings();
        SubscribeEvents();

        LifecycleRegistry.Instance?.RegisterBackgroundSuspendable(this);

        Log.Info("[PlayerBar] Initialization complete");
    }

    #endregion

    #region Setup

    private void InitializeFromSettings()
    {
        _isInitializing = true;
        try
        {
            var settings = _library.Settings;

            int newMax = Math.Max(settings.MaxVolumeLimit, DefaultMaxVolume);
            MaxVolume = newMax;

            int savedVolume = settings.Volume;
            if (savedVolume >= 0 && savedVolume <= MaxVolume)
            {
                Volume = savedVolume;
                _lastVolumeBeforeMute = savedVolume > 0 ? savedVolume : DefaultVolume;
            }
            else if (savedVolume > MaxVolume)
            {
                Volume = MaxVolume;
                _lastVolumeBeforeMute = MaxVolume;
            }
            else
            {
                Volume = DefaultVolume;
                _lastVolumeBeforeMute = DefaultVolume;
            }

            AutoShuffleEnabled = _playerControl.ShuffleEnabled;
            RepeatMode = _playerControl.RepeatMode;
            VolumeBoostEnabled = settings.Audio.VolumeBoostEnabled;

            RaiseVolumePropertiesChanged();
            UpdateQueueState();
            Equalizer.SyncState();
        }
        finally
        {
            _isInitializing = false;
        }

        Log.Info(
            $"[PlayerBar] Initialized: Vol={Volume}, MaxVol={MaxVolume}, AutoShuffle={AutoShuffleEnabled}, Repeat={RepeatMode}");
    }

    private void SetupCommands()
    {
        PlayPauseCommand = new AsyncRelayCommand(_playerControl.PlayPauseAsync, () => HasTrack);

        NextCommand = new AsyncRelayCommand(async () =>
        {
            IsNavigating = true;
            try
            {
                await _playerControl.NextAsync();
            }
            finally
            {
                IsNavigating = false;
            }
        }, () => HasTrack);

        PreviousCommand = new AsyncRelayCommand(async () =>
        {
            IsNavigating = true;
            try
            {
                await _playerControl.PreviousAsync();
            }
            finally
            {
                IsNavigating = false;
            }
        }, () => HasTrack);

        ShuffleQueueCommand = new RelayCommand(() =>
        {
            _playerControl.ShuffleQueue();
            IsShuffleAnimating = true;

            _shuffleAnimationTimer ??= new DispatcherTimer(
                TimeSpan.FromMilliseconds(ShuffleAnimationDurationMs),
                DispatcherPriority.Normal,
                (_, _) =>
                {
                    IsShuffleAnimating = false;
                    _shuffleAnimationTimer?.Stop();
                });
            _shuffleAnimationTimer.Stop();
            _shuffleAnimationTimer.Start();
        }, () => HasQueueToShuffle);

        ToggleAutoShuffleCommand = new RelayCommand(() =>
        {
            _playerControl.ToggleAutoShuffle();
            OnPropertyChanged(nameof(ShuffleTooltip));
        });

        ToggleRepeatCommand = new RelayCommand(() =>
        {
            _playerControl.ToggleRepeat();
            _ = ShowHintAsync(
                v => IsRepeatHintVisible = v,
                () => RepeatHintText = RepeatMode switch
                {
                    RepeatMode.None => SL["Player_Repeat_Off"],
                    RepeatMode.All => SL["Player_Repeat_All"],
                    RepeatMode.One => SL["Player_Repeat_One"],
                    _ => ""
                });
        });

        ToggleMuteCommand = new RelayCommand(() =>
        {
            if (IsMuted)
            {
                int restoreVolume = Math.Min(
                    _lastVolumeBeforeMute > 0 ? _lastVolumeBeforeMute : DefaultVolume,
                    MaxVolume);
                Volume = restoreVolume;
            }
            else
            {
                _lastVolumeBeforeMute = Volume;
                Volume = 0;
            }
        });

        ToggleLikeCommand = new AsyncRelayCommand(async () =>
        {
            var raw = CurrentTrack;
            var scope = _likeProjectionScope;
            if (raw != null && scope != null && _playerControl.IsOwnerProjectionCurrent(scope))
            {
                bool wasLiked = IsLiked;
                await _playerControl.ToggleLikesAsync([raw], scope);
                if (!_playerControl.IsOwnerProjectionCurrent(scope) || CurrentTrack?.Id != raw.Id) return;
                var canonical = _library.GetTrack(raw.Id);
                if (canonical == null || !_playerControl.IsOwnerProjectionCurrent(scope)) return;
                AttachObservedLikeTrack(canonical, scope);
                IsLiked = canonical.IsLiked;
                OnPropertyChanged(nameof(LikeTooltip));
                if (wasLiked != IsLiked)
                    _ = ShowHintAsync(
                        v => IsLikeHintVisible = v,
                        () => LikeHintText = IsLiked ? SL["Track_Added"] : SL["Track_Removed"]);
            }
        }, () => HasTrack);

        LoadFormatsCommand = new AsyncRelayCommand(
            () => LoadFormatsAsync(forceRefresh: false),
            AsyncRelayCommandOptions.AllowConcurrentExecutions);
        ForceLoadFormatsCommand = new AsyncRelayCommand(
            () => LoadFormatsAsync(forceRefresh: true),
            AsyncRelayCommandOptions.AllowConcurrentExecutions);

        SwitchFormatCommand = new AsyncRelayCommand<StreamOption>(async option =>
        {
            if (option == null || option.IsActive) return;
            int targetBitrate = (int)Math.Round(option.Bitrate);
            UpdateActiveFormat(option.Format, targetBitrate);
            BeginTrackReset();
            await _audio.SwitchQualityAsync(option.Format, targetBitrate);
        });
    }

    private void SubscribeEvents()
    {
        _playerControl.IsPlayingChanged += OnPlayerControlIsPlayingChanged;
        _playerControl.IsPausedChanged += OnPlayerControlIsPausedChanged;
        _playerControl.CurrentTrackChanged += HandleTrackChanged;
        _playerControl.OwnerProjectionChanged += RefreshOwnerLikeProjection;
        _playerControl.RepeatModeChanged += OnPlayerControlRepeatModeChanged;
        _playerControl.ShuffleEnabledChanged += OnPlayerControlShuffleEnabledChanged;
        _playerControl.IsLoadingChanged += OnPlayerControlIsLoadingChanged;
        _playerControl.QueueCountChanged += OnPlayerControlQueueCountChanged;
        _playerControl.ForceSyncTriggered += HandleForceSync;
        _playerControl.VolumeChanged += OnPlayerControlVolumeChanged;

        _audio.OnStreamInfoChanged += OnAudioStreamInfoChanged;
        _audio.OnMaxVolumeChanged += HandleMaxVolumeChanged;
        _audio.OnAudioSettingsChanged += HandleAudioSettingsChanged;

        _library.OnTrackUpdated += OnLibraryTrackUpdated;

        AudioSourceFactory.OnFormatCached += OnFormatCachedHandler;
        AudioSourceFactory.OnCacheCleared += OnCacheClearedHandler;

        SubscribeHeavy();
    }

    private void HandleAudioSettingsChanged()
    {
        VolumeBoostEnabled = _library.Settings.Audio.VolumeBoostEnabled;
        RaiseVolumePropertiesChanged();
    }

    private void SubscribeHeavy()
    {
        UnsubscribeHeavy();

        _audio.OnPositionChanged += OnAudioPositionChanged;
        _audio.OnSeekCompleted += OnAudioSeekCompleted;
        _audio.OnBufferStateChanged += OnAudioBufferStateChanged;

        _fallbackTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(FallbackPositionIntervalMs),
            DispatcherPriority.Background,
            (_, _) => FallbackPositionUpdate());
        _fallbackTimer.Start();
    }

    private void UnsubscribeHeavy()
    {
        _audio.OnPositionChanged -= OnAudioPositionChanged;
        _audio.OnSeekCompleted -= OnAudioSeekCompleted;
        _audio.OnBufferStateChanged -= OnAudioBufferStateChanged;

        _fallbackTimer?.Stop();
        _fallbackTimer = null;
    }

    private void OnPlayerControlIsPlayingChanged(bool isPlaying)
    {
        IsPlaying = isPlaying;
        if (isPlaying)
        {
            IsSeekBusy = false;
        }

        OnPropertyChanged(nameof(ShowPauseIcon));
        OnPropertyChanged(nameof(PlayPauseTooltip));
        if (isPlaying && IsTrackResetting)
        {
            EndTrackReset();
        }
    }

    private void OnPlayerControlIsPausedChanged(bool isPaused)
    {
        IsPaused = isPaused;
        if (isPaused)
        {
            IsSeekBusy = false;
        }

        OnPropertyChanged(nameof(ShowPauseIcon));
        OnPropertyChanged(nameof(PlayPauseTooltip));
    }

    private void OnPlayerControlRepeatModeChanged(RepeatMode mode)
    {
        RepeatMode = mode;
        OnPropertyChanged(nameof(RepeatTooltip));
        OnPropertyChanged(nameof(IsRepeatNone));
        OnPropertyChanged(nameof(IsRepeatOne));
        OnPropertyChanged(nameof(IsRepeatAll));
    }

    private void OnPlayerControlShuffleEnabledChanged(bool enabled)
    {
        AutoShuffleEnabled = enabled;
        OnPropertyChanged(nameof(ShuffleTooltip));
    }

    private void OnPlayerControlIsLoadingChanged(bool loading)
    {
        IsLoading = loading;
        OnPropertyChanged(nameof(ShowPauseIcon));
        OnPropertyChanged(nameof(PlayPauseTooltip));

        if (!loading && !IsPlaying && !_audio.StreamInfo.IsValid)
        {
            EndTrackReset();
            if (string.IsNullOrEmpty(_lastValidStreamInfo))
            {
                ShowStreamInfo = CurrentTrack != null;
                StreamInfo = ShowStreamInfo ? SL["Stream_SelectQuality"] : "";
            }
        }
    }

    private void OnPlayerControlQueueCountChanged(int count)
    {
        UpdateQueueState();
    }

    private void OnPlayerControlVolumeChanged(int v)
    {
        if (Volume != v)
        {
            Volume = v;
        }
    }

    private void OnAudioStreamInfoChanged(AudioStreamInfo info)
    {
        UpdateStreamInfo(info);
    }

    private void OnLibraryTrackUpdated(TrackInfo t)
    {
        if (CurrentTrack?.Id != t.Id) return;
        void SyncUpdatedTrack()
        {
            var scope = _likeProjectionScope;
            if (_disposed || CurrentTrack?.Id != t.Id || scope == null || !_playerControl.IsOwnerProjectionCurrent(scope) ||
                !ReferenceEquals(_library.GetTrack(t.Id), t)) return;
            AttachObservedLikeTrack(t, scope);
            IsLiked = t.IsLiked;
            OnPropertyChanged(nameof(LikeTooltip));
        }

        if (Dispatcher.UIThread.CheckAccess()) SyncUpdatedTrack();
        else Dispatcher.UIThread.Post(SyncUpdatedTrack);
    }
    private void OnFormatCachedHandler(string trackId, AudioFormat format, int bitrate, bool downloaded)
    {
        OnFormatCached(trackId, format, bitrate, downloaded);
    }

    private void OnCacheClearedHandler()
    {
        SyncBufferState();
    }

    private void OnAudioPositionChanged(TimeSpan pos)
    {
        if (IsTrackResetting) return;
        Position = pos;
        PositionSeconds = pos.TotalSeconds;
        OnPropertyChanged(nameof(DurationTooltip));
    }

    private void OnAudioSeekCompleted(TimeSpan pos)
    {
        PositionSeconds = pos.TotalSeconds;
        Position = pos;
        SyncBufferState();

        // Deterministic reset of busy state upon actual physical completion
        IsSeekBusy = false;
    }

    private void OnAudioBufferStateChanged(BufferState state)
    {
        SyncBufferState(state);
    }

    #endregion

    #region Unified Hint System

    private async Task ShowHintAsync(Action<bool> setVisible, Action setText, int durationMs = HintDisplayDurationMs)
    {
        _activeHintCts?.Cancel();
        _activeHintCts?.Dispose();
        _activeHintSetter?.Invoke(false);

        var cts = new CancellationTokenSource();
        _activeHintCts = cts;
        _activeHintSetter = setVisible;

        setText();
        setVisible(true);

        try
        {
            if (!await cts.Token.DelayNoThrowAsync(durationMs))
                return;

            setVisible(false);
        }
        catch (Exception ex)
        {
            Log.Debug($"[PlayerBar] Hint timer error: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_activeHintCts, cts))
            {
                _activeHintCts = null;
                _activeHintSetter = null;
                cts.Dispose();
            }
        }
    }

    #endregion

    #region Buffer Progress

    private void SyncBufferState(BufferState? externalState = null)
    {
        if (!HasTrack || CurrentTrack == null || IsTrackResetting)
            return;

        bool isPlayingLocalFile = _audio.StreamInfo.IsValid && _audio.StreamInfo.IsFromCache;

        if (isPlayingLocalFile)
        {
            SetFullyBuffered();
            UpdateNetworkStats(0, 0); // Disable network stats only if the ACTIVE stream is indeed local
            return;
        }

        double currentRatio = DurationSeconds > 0 ? PositionSeconds / DurationSeconds : 0.0;

        IReadOnlyList<(double Start, double End)> rawRanges;
        if (externalState.HasValue)
        {
            var state = externalState.Value;
            BufferProgressPercent = state.Progress;
            IsFullyBuffered = state.IsFullyBuffered;
            rawRanges = state.Ranges;

            // Update UI telemetry from the engine
            UpdateNetworkStats(state.SpeedBytesPerSec, state.AveragePingMs);
        }
        else
        {
            BufferProgressPercent = _audio.BufferProgress;
            IsFullyBuffered = _audio.IsFullyBuffered;
            rawRanges = _audio.GetBufferedRanges();
        }

        if (IsFullyBuffered)
        {
            SetFullyBuffered();
            UpdateNetworkStats(0, 0);
            return;
        }

        bool isPcmDataGuaranteed = !IsLoading && !IsSeekBusy;

        if (isPcmDataGuaranteed && rawRanges.Count > 0 && currentRatio > 0.0)
        {
            var adjustedRanges = new List<(double Start, double End)>(rawRanges.Count);

            int closestIndex = -1;
            double minDistance = double.MaxValue;

            for (int i = 0; i < rawRanges.Count; i++)
            {
                var (startVal, endVal) = rawRanges[i];
                double dist = 0;
                if (currentRatio < startVal) dist = startVal - currentRatio;
                else if (currentRatio > endVal) dist = currentRatio - endVal;

                if (dist < minDistance)
                {
                    minDistance = dist;
                    closestIndex = i;
                }
            }

            for (int i = 0; i < rawRanges.Count; i++)
            {
                double start = rawRanges[i].Start;
                double end = rawRanges[i].End;

                if (i == closestIndex && minDistance < 0.15)
                {
                    if (start > currentRatio) start = Math.Max(0.0, currentRatio - 0.005);
                    if (end < currentRatio) end = Math.Min(1.0, currentRatio + 0.005);
                }

                adjustedRanges.Add((start, end));
            }

            BufferedRanges = adjustedRanges;
        }
        else
        {
            BufferedRanges = rawRanges;
        }

        OnPropertyChanged(nameof(UseSegmentedBuffer));
    }

    private void UpdateNetworkStats(double speedBytesPerSec, double pingMs)
    {
        if (IsFullyBuffered || (speedBytesPerSec <= 0 && pingMs <= 0))
        {
            ShowNetworkStats = false;
            return;
        }

        ShowNetworkStats = true;

        // Localized speed formatting
        if (speedBytesPerSec > 1024 * 1024)
        {
            double speedMb = speedBytesPerSec / (1024.0 * 1024.0);
            NetworkSpeedText = string.Format(LocalizationService.Instance["Stream_Speed_Mb"], speedMb);
        }
        else if (speedBytesPerSec > 0)
        {
            double speedKb = speedBytesPerSec / 1024.0;
            NetworkSpeedText = string.Format(LocalizationService.Instance["Stream_Speed_Kb"], speedKb);
        }
        else
        {
            NetworkSpeedText = string.Format(LocalizationService.Instance["Stream_Speed_Kb"], 0);
        }

        // Localized ping
        PingText = string.Format(LocalizationService.Instance["Stream_Ping_Ms"], pingMs);

        // Dynamic adaptive styling for network latency
        var app = Application.Current;
        if (pingMs < 200)
        {
            // Stable ping: default format color (TextMutedBrush), default font weight
            if (app?.Resources.TryGetResource("TextMutedBrush", app.ActualThemeVariant, out var b) == true &&
                b is IBrush brush)
                PingBrush = brush;
            else
                PingBrush = Brushes.Gray;

            PingWeight = FontWeight.SemiBold;
        }
        else if (pingMs < 500)
        {
            // Less stable: player accent color, default font weight
            if (app?.Resources.TryGetResource("AccentBrush", app.ActualThemeVariant, out var b) == true &&
                b is IBrush brush)
                PingBrush = brush;
            else
                PingBrush = Brushes.DodgerBlue;

            PingWeight = FontWeight.SemiBold;
        }
        else
        {
            // Critical latency: system red color and extra bold font weight (Heavy)
            if (app?.Resources.TryGetResource("SystemErrorBrush", app.ActualThemeVariant, out var b) == true &&
                b is IBrush brush)
                PingBrush = brush;
            else
                PingBrush = Brushes.Red;

            PingWeight = FontWeight.Heavy;
        }
    }

    private void SetFullyBuffered()
    {
        if (IsFullyBuffered
            && BufferProgressPercent >= 100
            && BufferedRanges is [{ Start: <= 0.0, End: >= 1.0 }])
        {
            return;
        }

        BufferProgressPercent = 100;
        BufferedRanges = AudioConstants.FullBufferedRanges;
        IsFullyBuffered = true;
        OnPropertyChanged(nameof(UseSegmentedBuffer));
    }

    private void ResetBufferState()
    {
        BufferProgressPercent = 0;
        BufferedRanges = [];
        IsFullyBuffered = false;
        OnPropertyChanged(nameof(UseSegmentedBuffer));
    }

    #endregion

    #region Track Reset Visual

    private void BeginTrackReset()
    {
        _trackResetStartTime = DateTime.UtcNow;
        IsTrackResetting = true;
        Position = TimeSpan.Zero;
        PositionSeconds = 0;
        ResetBufferState();
    }

    private void EndTrackReset()
    {
        if (!IsTrackResetting) return;
        IsTrackResetting = false;
    }

    #endregion

    #region Private Handlers

    private void HandleMaxVolumeChanged(int newMax)
    {
        if (MaxVolume == newMax) return;

        int oldMax = MaxVolume;
        MaxVolume = newMax;

        if (Volume > MaxVolume)
            Volume = MaxVolume;

        if (_lastVolumeBeforeMute > MaxVolume)
            _lastVolumeBeforeMute = MaxVolume;

        RaiseVolumePropertiesChanged();
        Log.Info($"[PlayerBar] MaxVolume changed: {oldMax} -> {newMax}");
    }

    private void AttachObservedTrack(TrackInfo? track)
    {
        if (ReferenceEquals(_observedTrack, track))
            return;

        _observedTrack?.PropertyChanged -= OnObservedTrackPropertyChanged;

        _observedTrack = track;

        track?.PropertyChanged += OnObservedTrackPropertyChanged;
    }

    private void OnObservedTrackPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is not TrackInfo track || !ReferenceEquals(track, CurrentTrack))
            return;

        if (e.PropertyName is nameof(TrackInfo.Title) or nameof(TrackInfo.Author) or nameof(TrackInfo.ThumbnailUrl) or nameof(TrackInfo.Url))
        {
            if (Dispatcher.UIThread.CheckAccess())
                RaiseTrackInfoChanged();
            else
                Dispatcher.UIThread.Post(RaiseTrackInfoChanged);
        }

    }

    private void AttachObservedLikeTrack(TrackInfo? track, TrackRegistry.OwnerScope? scope)
    {
        if (!ReferenceEquals(_observedLikeTrack, track))
        {
            _observedLikeTrack?.PropertyChanged -= OnObservedLikePropertyChanged;
            _observedLikeTrack = track;
            track?.PropertyChanged += OnObservedLikePropertyChanged;
        }
        _likeProjectionScope = scope;
    }

    private void OnObservedLikePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TrackInfo.IsLiked) || sender is not TrackInfo track) return;
        void SyncLiked()
        {
            if (_disposed || !ReferenceEquals(_observedLikeTrack, track) || CurrentTrack?.Id != track.Id ||
                !_playerControl.IsOwnerProjectionCurrent(_likeProjectionScope)) return;
            IsLiked = track.IsLiked;
            OnPropertyChanged(nameof(LikeTooltip));
        }
        if (Dispatcher.UIThread.CheckAccess()) SyncLiked();
        else Dispatcher.UIThread.Post(SyncLiked);
    }

    private void RefreshOwnerLikeProjection()
    {
        if (_disposed) return;
        var raw = CurrentTrack;
        var scope = _playerControl.CaptureOwnerProjection();
        long revision = ++_likeProjectionRevision;
        AttachObservedLikeTrack(null, scope);
        IsLiked = false;
        OnPropertyChanged(nameof(LikeTooltip));
        if (raw == null || scope == null || !_playerControl.IsOwnerProjectionCurrent(scope)) return;
        var canonical = _library.GetTrack(raw.Id) ?? _playerControl.GetOwnerProjection(raw, scope);
        if (canonical == null || !_playerControl.IsOwnerProjectionCurrent(scope)) return;
        AttachObservedLikeTrack(canonical, scope);
        IsLiked = canonical.IsLiked;
        OnPropertyChanged(nameof(LikeTooltip));
        if ((canonical.GetKnownOwnerState(scope) & TrackInfo.KnownOwnerState.Likes) == 0)
            _ = FinishOwnerLikeProjectionAsync(canonical, scope, revision);
    }

    private async Task FinishOwnerLikeProjectionAsync(TrackInfo track, TrackRegistry.OwnerScope scope, long revision)
    {
        try
        {
            var canonical = await _playerControl.ResolveOwnerLikeProjectionAsync(track, scope).ConfigureAwait(false);
            if (canonical == null) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed || revision != _likeProjectionRevision || CurrentTrack?.Id != canonical.Id ||
                    !_playerControl.IsOwnerProjectionCurrent(scope)) return;
                AttachObservedLikeTrack(canonical, scope);
                IsLiked = canonical.IsLiked;
                OnPropertyChanged(nameof(LikeTooltip));
            });
        }
        catch (Exception ex)
        {
            Log.Debug($"[PlayerBar] Like projection not available: {ex.Message}");
        }
    }
    private void HandleTrackChanged(TrackInfo? track)
    {
        Equalizer.FlushPendingSave();

        AttachObservedTrack(track);
        CurrentTrack = track;
        HasTrack = track != null;
        RefreshOwnerLikeProjection();

        // Reset seeking busy flag when switching tracks
        IsSeekBusy = false;

        RaiseTrackInfoChanged();

        if (track != null)
        {
            _lastValidStreamInfo = "";
            AvailableFormats.Clear();
            _pendingStreamInfoTrackId = track.Id;

            CancelFormatsLoading();
            if (_isFormatsFlyoutOpen)
                _ = LoadFormatsAsync(forceRefresh: false);

            BeginTrackReset();

            Duration = track.Duration;
            DurationSeconds = Duration.TotalSeconds > 0 ? Duration.TotalSeconds : 1;

            ShowStreamInfo = true;
            StreamInfo = SL["Player_StreamInfo_Loading"];

            Log.Debug($"[PlayerBar] New track: {track.Id}");

            var storedTrack = _library.GetTrack(track.Id);
            if (storedTrack != null && string.IsNullOrEmpty(track.EqualizerPresetId))
                track.EqualizerPresetId = storedTrack.EqualizerPresetId;
        }
        else
        {
            ResetToNoTrack();
        }

        OnPropertyChanged(nameof(DurationTooltip));
        UpdateQueueState();
        RefreshCommandStates();
        Equalizer.SyncState();
    }

    private void RefreshCommandStates()
    {
        PlayPauseCommand.NotifyCanExecuteChanged();
        NextCommand.NotifyCanExecuteChanged();
        PreviousCommand.NotifyCanExecuteChanged();
        ToggleLikeCommand.NotifyCanExecuteChanged();
    }

    private void UpdateQueueState()
    {
        var queue = _audio.Queue;
        TotalTracksInQueue = queue.Count;
        HasQueueToShuffle = queue.Count > 1;

        if (CurrentTrack != null)
        {
            CurrentTrackIndex = 0;
            for (int i = 0; i < queue.Count; i++)
            {
                if (queue[i].Id == CurrentTrack.Id)
                {
                    CurrentTrackIndex = i;
                    break;
                }
            }
        }
        else
        {
            CurrentTrackIndex = 0;
        }

        OnPropertyChanged(nameof(CurrentTrackIndexDisplay));
        OnPropertyChanged(nameof(TrackNumberTooltip));
        ShuffleQueueCommand.NotifyCanExecuteChanged();
    }

    private void ResetToNoTrack()
    {
        CancelFormatsLoading();
        _pendingStreamInfoTrackId = null;
        _lastValidStreamInfo = "";
        AvailableFormats.Clear();
        Duration = TimeSpan.Zero;
        DurationSeconds = 1;
        ShowStreamInfo = false;
        StreamInfo = "";
        ShowNetworkStats = false;
        IsLiked = false;
        IsTrackResetting = false;
        IsSeekBusy = false;
        Position = TimeSpan.Zero;
        PositionSeconds = 0;
        ResetBufferState();
    }

    /// <summary>
    /// Forces synchronization of the panel display state with the low-level engine.
    /// </summary>
    private void HandleForceSync()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(HandleForceSync);
            return;
        }

        if (!HasTrack || CurrentTrack == null)
            return;

        if (IsTrackResetting)
        {
            IsTrackResetting = false;
        }

        IsSeekBusy = false;

        SyncPositionFromEngine();

        var dur = _audio.TotalDuration;
        if (dur.TotalSeconds > 0)
        {
            Duration = dur;
            DurationSeconds = dur.TotalSeconds;
        }

        SyncBufferState();

        if (!string.IsNullOrEmpty(_lastValidStreamInfo))
        {
            StreamInfo = _lastValidStreamInfo;
            ShowStreamInfo = true;
        }

        RefreshOwnerLikeProjection();

        NetworkSpeedText = "";
        PingText = "";
        ShowNetworkStats = false;

        RaiseTrackInfoChanged();
        OnPropertyChanged(nameof(DurationTooltip));
        OnPropertyChanged(nameof(LikeTooltip));
        OnPropertyChanged(nameof(PlayPauseTooltip));

        UpdateQueueState();
    }

    /// <summary>
    /// Updates the stream info text badge and synchronizes the quality buttons state.
    /// </summary>
    private void UpdateStreamInfo(AudioStreamInfo info)
    {
        Log.Debug($"[PlayerBar] StreamInfo UI update: track={CurrentTrack?.Id}, valid={info.IsValid}, " +
                  $"display='{info.FormatDisplay}', duration={info.DurationMs}ms");

        if (CurrentTrack == null)
        {
            ShowStreamInfo = false;
            StreamInfo = "";
            return;
        }

        if (info.IsValid)
        {
            if (!string.IsNullOrEmpty(info.TrackId) && info.TrackId != CurrentTrack.Id)
                return;

            _lastValidStreamInfo = info.FormatDisplay;
            StreamInfo = info.FormatDisplay;

            Duration = TimeSpan.FromMilliseconds(info.DurationMs);
            DurationSeconds = Duration.TotalSeconds > 0 ? Duration.TotalSeconds : 1;
            OnPropertyChanged(nameof(DurationTooltip));

            if (_isFormatsFlyoutOpen && !IsFormatsLoading && info.TrackId == CurrentTrack.Id)
                ApplyStreamOptions(_youtube.GetCachedStreamOptions(info.TrackId));
            else
            {
                UpdateActiveFormat(info.Format, info.Bitrate);
                SyncFormatDownloadStatus();
            }

            if (IsTrackResetting)
            {
                bool isForCurrentTrack =
                    (!string.IsNullOrEmpty(info.TrackId) && CurrentTrack.Id == info.TrackId)
                    || (string.IsNullOrEmpty(info.TrackId)
                        && _pendingStreamInfoTrackId == CurrentTrack.Id);

                if (isForCurrentTrack)
                {
                    _pendingStreamInfoTrackId = null;
                    EndTrackReset();
                }
            }

            SyncBufferState();
        }
        else
        {
            StreamInfo = SL["Player_StreamInfo_Loading"];
        }

        ShowStreamInfo = true;
    }

    private void FallbackPositionUpdate()
    {
        if (!HasTrack)
            return;

        if (IsTrackResetting)
        {
            var elapsed = DateTime.UtcNow - _trackResetStartTime;
            bool audioIsPlaying = IsPlaying || _audio.CurrentPosition.TotalSeconds > AudioIsPlayingThresholdSec;

            // Protection against stuck reset state: if audio plays longer than the timeout, force reset the flag
            if (audioIsPlaying && elapsed > TimeSpan.FromSeconds(StaleResetTimeoutSec))
            {
                Log.Warn(
                    $"[PlayerBar] TrackReset stuck for {elapsed.TotalSeconds:F1}s while audio is playing — force clearing");
                IsTrackResetting = false;
                SyncPositionFromEngine();
                SyncBufferState();

                if (!string.IsNullOrEmpty(_lastValidStreamInfo))
                {
                    StreamInfo = _lastValidStreamInfo;
                    ShowStreamInfo = true;
                }
            }
            else if (!IsLoading && elapsed > TimeSpan.FromSeconds(StaleResetTimeoutSec * 2))
            {
                // If the device is paused or restoring, but loading is not active, clear the hung visual flag
                Log.Debug($"[PlayerBar] TrackReset cleared in paused/idle state ({elapsed.TotalSeconds:F1}s)");
                IsTrackResetting = false;
                SyncPositionFromEngine();
                SyncBufferState();
            }

            return;
        }

        if (IsSeekBusy || _isSeeking)
        {
            return;
        }

        if (IsPlaying)
        {
            var pos = _audio.CurrentPosition;

            if ((long)pos.TotalSeconds != (long)Position.TotalSeconds)
            {
                Position = pos;
                PositionSeconds = pos.TotalSeconds;
            }
        }
    }

    #endregion

    #region Public Interaction

    internal void SetFormatsFlyoutOpen(bool isOpen) => _isFormatsFlyoutOpen = isOpen;

    public void StartSeek()
    {
        _isSeeking = true;
    }

    public void UpdateSeekPosition(double seconds)
    {
        if (!_isSeeking) return;

        seconds = Math.Clamp(seconds, 0, DurationSeconds);
        PositionSeconds = seconds;
        Position = TimeSpan.FromSeconds(seconds);
        OnPropertyChanged(nameof(DurationTooltip));
    }

    /// <summary>
    /// Initiates seeking. The IsSeekBusy state is reset on the OnSeekCompleted event.
    /// </summary>
    public async void EndSeek()
    {
        if (!HasTrack)
        {
            _isSeeking = false;
            IsSeekBusy = false;
            return;
        }

        double target = PositionSeconds;
        _isSeeking = false;

        PositionSeconds = target;
        Position = TimeSpan.FromSeconds(target);
        OnPropertyChanged(nameof(DurationTooltip));

        IsSeekBusy = true;

        try
        {
            await _audio.SeekAsync(TimeSpan.FromSeconds(target));
        }
        catch (Exception ex)
        {
            Log.Warn($"[PlayerBar] Seek failed: {ex.Message}");
            IsSeekBusy = false;
            SyncPositionFromEngine();
        }
    }

    public double ReadCurrentPositionSeconds() => _audio.CurrentPosition.TotalSeconds;

    public void CancelSeek()
    {
        _isSeeking = false;
        IsSeekBusy = false;
        SyncPositionFromEngine();
    }

    public int GetVolumeScrollStep()
    {
        if (MaxVolume <= DefaultMaxVolume) return 1;
        return Math.Max(1, MaxVolume / VolumeScrollStepDivisor);
    }

    public void RequestResumeIfSuspended()
    {
        if (IsSuspended)
        {
            Log.Info($"[PlayerBar] Requesting resume (level={CurrentSuspendLevel})");
            _playerControl.RequestResume();
        }
    }

    #endregion

    #region Private Helpers

    /// <summary>
    /// Sets <see cref="StreamOption.IsActive"/> on exactly one format —
    /// the closest by bitrate among those matching the container.
    /// Resolves the issue where NormalizeBitrate(70) == NormalizeBitrate(55) == 64
    /// and both formats incorrectly get IsActive = true.
    /// </summary>
    private void UpdateActiveFormat(AudioFormat format, int infoBitrate)
    {
        // Reset all flags
        foreach (var f in AvailableFormats)
            f.IsActive = false;

        if (AvailableFormats.Count == 0) return;

        // Find the single closest format by raw bitrate for the same container
        StreamOption? bestMatch = null;
        int bestDelta = int.MaxValue;

        foreach (var f in AvailableFormats)
        {
            if (f.Format != format) continue;
            int delta = Math.Abs((int)f.Bitrate - infoBitrate);
            if (delta < bestDelta)
            {
                bestDelta = delta;
                bestMatch = f;
            }
        }

        bestMatch?.IsActive = true;
    }

    private void SyncPositionFromEngine()
    {
        var realPos = _audio.CurrentPosition;
        Position = realPos;
        PositionSeconds = realPos.TotalSeconds;
    }

    private void RaiseVolumePropertiesChanged()
    {
        OnPropertyChanged(nameof(IsMuted));
        OnPropertyChanged(nameof(MuteTooltip));
    }

    private void RaiseTrackInfoChanged()
    {
        OnPropertyChanged(nameof(SafeTitle));
        OnPropertyChanged(nameof(SafeAuthor));
        OnPropertyChanged(nameof(SafeThumbnail));
        OnPropertyChanged(nameof(PlayPauseTooltip));
        OnPropertyChanged(nameof(CurrentTrackUrl));
    }

    private static string FormatTime(TimeSpan time) =>
        DurationFormatter.FormatShort(time);

    #endregion

    #region Format Loading

    /// <summary>
    /// Synchronizes <see cref="StreamOption.IsDownloaded"/> for each item in
    /// <see cref="AvailableFormats"/> based on current cache state and explicit downloads.
    /// Uses additive logic: only sets <c>true</c>, never resets.
    /// A full reset occurs only when recreating the list in <see cref="LoadFormatsAsync"/>.
    /// </summary>
    private void SyncFormatDownloadStatus()
    {
        if (CurrentTrack == null || AvailableFormats.Count == 0)
            return;

        var cachedFormats = AudioSourceFactory.TryGetInitializedGlobalCache()?.GetCachedFormats(CurrentTrack.Id) ?? [];

        Log.Debug($"[PlayerBar] SyncDownloadStatus: track={CurrentTrack.Id}, " +
                  $"cachedFormats=[{string.Join(", ", cachedFormats.Select(f => $"{f.Format}/{f.Bitrate}"))}], " +
                  $"isDownloaded={CurrentTrack.IsDownloaded}, localPath={CurrentTrack.LocalPath ?? "null"}, " +
                  $"preferredBitrate={CurrentTrack.PreferredBitrate}, " +
                  $"formats=[{string.Join(", ", AvailableFormats.Select(f => $"{f.Format}/{f.Bitrate:F0}"))}]");

        // Phase 1: Hidden cache — epsilon-based bitrate matching
        foreach (var f in AvailableFormats)
        {
            if (f.IsDownloaded) continue;

            foreach (var (cachedFormat, cachedBitrate) in cachedFormats)
            {
                if (f.Format == cachedFormat
                    && Math.Abs((int)f.Bitrate - cachedBitrate) <= BitrateMatchEpsilonKbps)
                {
                    f.IsDownloaded = true;
                    break;
                }
            }
        }

        // Phase 2: Explicit download — closest match by container
        bool isExplicitDownload = CurrentTrack.IsDownloaded
                                  && !string.IsNullOrEmpty(CurrentTrack.LocalPath)
                                  && File.Exists(CurrentTrack.LocalPath);

        if (isExplicitDownload)
        {
            AudioFormat explicitFormat = AudioSourceFactory.DetectFormat(CurrentTrack.LocalPath!);
            if (explicitFormat == AudioFormat.Unknown)
                explicitFormat = AudioFormat.WebM;

            int referenceBitrate = EstimateRawBitrateFromFile(CurrentTrack);

            StreamOption? bestMatch = null;
            int bestDelta = int.MaxValue;

            foreach (var f in AvailableFormats)
            {
                if (f.Format != explicitFormat) continue;
                int delta = Math.Abs((int)f.Bitrate - referenceBitrate);
                if (delta < bestDelta)
                {
                    bestDelta = delta;
                    bestMatch = f;
                }
            }

            bestMatch?.IsDownloaded = true;
        }
    }

    /// <summary>
    /// Estimates the raw (unnormalized) bitrate of a downloaded file.
    /// Used for fuzzy matching when <c>PreferredBitrate</c> is unknown.
    /// </summary>
    private static int EstimateRawBitrateFromFile(TrackInfo track)
    {
        try
        {
            if (string.IsNullOrEmpty(track.LocalPath) || track.Duration.TotalSeconds <= 0)
                return 128;

            long fileSize = new FileInfo(track.LocalPath).Length;
            return Math.Max((int)(fileSize * 8 / track.Duration.TotalSeconds / 1000), 32);
        }
        catch
        {
            return 128;
        }
    }

    private async Task LoadFormatsAsync(bool forceRefresh = false)
    {
        var track = CurrentTrack;
        if (track == null) return;

        string trackId = track.Id;
        string videoId = track.GetRawId();

        if (!forceRefresh && _restrictedTracks.TryGetValue(trackId, out var cachedReason))
        {
            await HandleMissingFormatsNotificationAsync(
                new LoginRequiredException(
                    "Cached authorization restriction",
                    videoId,
                    cachedReason),
                "Cached authorization requirement");
            AvailableFormats.Clear();
            return;
        }

        CancelFormatsLoading();
        _formatsCts = new CancellationTokenSource();
        var token = _formatsCts.Token;

        IsFormatsLoading = true;
        List<StreamOption> formats = [];
        bool hasError = false;
        string? errorMessage = null;
        Exception? caughtException = null;

        try
        {
            if (AvailableFormats.Count == 0)
                ApplyStreamOptions(_youtube.GetCachedStreamOptions(trackId));

            formats = await _youtube.GetStreamOptionsAsync(trackId, token, forceRefresh);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (YoutubeNetworkException ex)
        {
            // Network errors are NOT cached — the track may become available upon
            // connection recovery
            Log.Warn($"LoadFormatsAsync network error: {ex.ErrorType} — {ex.Message}");
            caughtException = ex;
            hasError = true;
            errorMessage = ex.Message;
            formats = [];
        }
        catch (LoginRequiredException ex)
        {
            Log.Error($"LoadFormatsAsync login required: {ex.Reason} — {ex.Message}");
            caughtException = ex;
            hasError = true;
            errorMessage = ex.Message;

            // Cache ONLY content restrictions, NOT bot detection (it is transient)
            if (ex.Reason != LoginRequiredReason.BotDetection)
            {
                _restrictedTracks[trackId] = ex.Reason;
            }

            formats = [];
        }
        catch (Exception ex)
        {
            Log.Error($"LoadFormatsAsync error: {ex.Message}");
            caughtException = ex;
            hasError = true;
            errorMessage = ex.Message;

            formats = [];
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                IsFormatsLoading = false;
            }
        }

        if (token.IsCancellationRequested || CurrentTrack?.Id != trackId) return;

        if (!hasError)
            ApplyStreamOptions(formats);

        // Check for physical formats presence (allocation-free, without LINQ)
        bool hasValidPhysicalFormats = false;
        foreach (var f in formats)
        {
            if (f.SizeMb > 0 && f.Format != AudioFormat.Hls)
            {
                hasValidPhysicalFormats = true;
                break;
            }
        }

        if (hasError || (!hasValidPhysicalFormats && AvailableFormats.Count == 0))
            await HandleMissingFormatsNotificationAsync(caughtException, errorMessage);

        Log.Debug($"Loaded {AvailableFormats.Count} formats");
    }

    private void ApplyStreamOptions(List<StreamOption> options)
    {
        var info = _audio.StreamInfo;
        // Do not surface a degraded muxed fallback (itag=18) alongside real audio-only options.
        bool isMuxedFallback = info.Itag == 18 && options.Count > 0;
        if (!isMuxedFallback && info.IsValid && info.TrackId == CurrentTrack?.Id && !options.Exists(f =>
                f.Format == info.Format && AudioConstants.NormalizeBitrate((int)f.Bitrate) == AudioConstants.NormalizeBitrate(info.Bitrate)))
        {
            options.Add(new StreamOption
            {
                Format = info.Format,
                CodecType = info.CodecType,
                Bitrate = info.Bitrate,
                IsDownloaded = info.IsFromCache
            });
        }

        AvailableFormats.Clear();
        foreach (var option in options)
            AvailableFormats.Add(option);

        if (info.IsValid && info.TrackId == CurrentTrack?.Id)
            UpdateActiveFormat(info.Format, info.Bitrate);
        SyncFormatDownloadStatus();
    }

    private async Task HandleMissingFormatsNotificationAsync(Exception? exception, string? errorMessage)
    {
        const string titleKey = "Error_StreamUnavailable_Title";

        string messageKey = exception is not null
            ? PlaybackErrorMappingHelper.GetMessageKey(exception, fallbackKey: "Error_Stream_Generic")
            : "Error_Stream_Generic";

        string? recommendationKey = exception is not null
            ? PlaybackErrorMappingHelper.GetRecommendationKey(exception, _youtube.AuthService.IsAuthenticated)
            : null;

        if (recommendationKey == null)
        {
            if (errorMessage != null &&
                (errorMessage.Contains("AgeRestricted", StringComparison.OrdinalIgnoreCase) ||
                 errorMessage.Contains("Age restricted", StringComparison.OrdinalIgnoreCase)))
            {
                messageKey = "Error_Login_AgeRestricted";
                recommendationKey = "Recommendation_Login_AgeRestricted";
            }
            else if (!_youtube.AuthService.IsAuthenticated)
            {
                messageKey = "Error_Login_Required";
                recommendationKey = "Recommendation_Login";
            }
            else
            {
                recommendationKey = "Recommendation_DpiBlocked";
            }
        }

        try
        {
            await _notificationService.ShowToastAsync(
                titleKey: titleKey,
                messageKey: messageKey,
                severity: NotificationSeverity.Warning,
                trackId: CurrentTrack?.Id,
                trackTitle: CurrentTrack?.Title,
                exceptionDetails: exception?.ToString() ?? errorMessage,
                recommendationKey: recommendationKey);
        }
        catch (Exception ex)
        {
            Log.Error($"[PlayerBar] Failed to show formats notification: {ex.Message}");
        }
    }

    private void CancelFormatsLoading()
    {
        _formatsCts?.Cancel();
        _formatsCts?.Dispose();
        _formatsCts = null;
        IsFormatsLoading = false;
    }

    private void ClearRestrictedTracksCache()
    {
        _restrictedTracks.Clear();
        Log.Debug("[PlayerBar] Restricted tracks cache cleared due to AuthState change.");
    }

    private void OnFormatCached(string trackId, AudioFormat format, int bitrate, bool isDownloaded)
    {
        if (CurrentTrack == null || CurrentTrack.Id != trackId) return;

        if (!isDownloaded) return;

        bool found = false;

        foreach (var streamFormat in AvailableFormats)
        {
            if (streamFormat.Format == format
                && Math.Abs((int)streamFormat.Bitrate - bitrate) <= BitrateMatchEpsilonKbps)
            {
                streamFormat.IsDownloaded = true;
                found = true;
                break;
            }
        }

        if (!found && AvailableFormats.Count > 0)
            SyncFormatDownloadStatus();
    }

    #endregion

    #region Language

    private void OnLanguageChanged(object? sender, string newLang)
    {
        RaiseTrackInfoChanged();
        RaiseVolumePropertiesChanged();

        OnPropertyChanged(nameof(ShuffleTooltip));
        OnPropertyChanged(nameof(PreviousTooltip));
        OnPropertyChanged(nameof(NextTooltip));
        OnPropertyChanged(nameof(RepeatTooltip));
        OnPropertyChanged(nameof(LikeTooltip));
        OnPropertyChanged(nameof(TrackNumberTooltip));
        OnPropertyChanged(nameof(DurationTooltip));
        OnPropertyChanged(nameof(FormatsRefreshTooltip));
        OnPropertyChanged(nameof(L));
        OnPropertyChanged(nameof(IsRepeatNone));
        OnPropertyChanged(nameof(IsRepeatOne));
        OnPropertyChanged(nameof(IsRepeatAll));
    }

    #endregion

    #region LifeCycle

    /// <summary>
    /// Called when the UI is minimized or suspended.
    /// </summary>
    protected override void OnSuspend(SuspendLevel level)
    {
        Equalizer.FlushPendingSave();
        UnsubscribeHeavy();
        CancelFormatsLoading();

        NetworkSpeedText = "";
        PingText = "";
        ShowNetworkStats = false;

        SuspendRequested?.Invoke();

        Log.Debug($"[PlayerBar] Suspended (level={level}): heavy subscriptions disposed");
    }

    protected override void OnResume(SuspendLevel previousLevel)
    {
        Log.Debug($"[PlayerBar] OnResume called (previousLevel={previousLevel})");

        if (IsTrackResetting)
        {
            if (IsPlaying || _audio.CurrentPosition.TotalSeconds > AudioIsPlayingThresholdSec)
            {
                IsTrackResetting = false;
                SyncPositionFromEngine();
                SyncBufferState();
            }
        }

        IsSeekBusy = false;
        IsFormatsLoading = false;

        SubscribeHeavy();
        Equalizer.SyncState();

        ResumeRequested?.Invoke();

        Log.Debug("[PlayerBar] Resumed: heavy subscriptions recreated");
    }

    /// <summary>
    /// Releases resources used by the ViewModel.
    /// </summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            Equalizer.Dispose();

            LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
            _youtube.AuthService.OnAuthStateChanged -= ClearRestrictedTracksCache;

            _activeHintCts?.Cancel();
            _activeHintCts?.Dispose();
            _activeHintCts = null;
            _activeHintSetter = null;

            AttachObservedTrack(null);
            AttachObservedLikeTrack(null, null);
            _likeProjectionRevision++;

            _shuffleAnimationTimer?.Stop();
            _shuffleAnimationTimer = null;

            CancelFormatsLoading();
            UnsubscribeHeavy();

            _playerControl.IsPlayingChanged -= OnPlayerControlIsPlayingChanged;
            _playerControl.IsPausedChanged -= OnPlayerControlIsPausedChanged;
            _playerControl.CurrentTrackChanged -= HandleTrackChanged;
            _playerControl.OwnerProjectionChanged -= RefreshOwnerLikeProjection;
            _playerControl.RepeatModeChanged -= OnPlayerControlRepeatModeChanged;
            _playerControl.ShuffleEnabledChanged -= OnPlayerControlShuffleEnabledChanged;
            _playerControl.IsLoadingChanged -= OnPlayerControlIsLoadingChanged;
            _playerControl.QueueCountChanged -= OnPlayerControlQueueCountChanged;
            _playerControl.ForceSyncTriggered -= HandleForceSync;
            _playerControl.VolumeChanged -= OnPlayerControlVolumeChanged;

            _audio.OnStreamInfoChanged -= OnAudioStreamInfoChanged;
            _audio.OnMaxVolumeChanged -= HandleMaxVolumeChanged;
            _audio.OnAudioSettingsChanged -= HandleAudioSettingsChanged;
            _library.OnTrackUpdated -= OnLibraryTrackUpdated;

            AudioSourceFactory.OnFormatCached -= OnFormatCachedHandler;
            AudioSourceFactory.OnCacheCleared -= OnCacheClearedHandler;
        }

        base.Dispose(disposing);
    }

    #endregion
}