using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using LMP.Core.Audio.Helpers;
using LMP.Core.Audio.Interfaces;
using LMP.Core.Audio.Normalization;
using LMP.Core.Audio.Sources;

namespace LMP.Core.Playback;

/// <summary>
/// Central audio playback engine.
/// Coordinates AudioPlayer, track queue, volume, and UI events.
/// </summary>
/// <remarks>
/// <para>Decoupled from inheriting the ViewModelBase UI class to maintain strict separation of Core and UI layers.</para>
/// </remarks>
public sealed partial class PlaybackEngine : ObservableObject, ISuspendable, IDisposable, IAsyncDisposable
{
    #region Engine Command Types

    /// <summary>Marker interface for typed PlaybackEngine commands.</summary>
    private interface IEngineCommand { }

    /// <summary>Play a specific track starting from an optional position (for seamless playback restoration).</summary>
    /// <param name="Track">Track information.</param>
    /// <param name="Session">Session ID to cancel obsolete commands.</param>
    /// <param name="SeekPosition">Position to start playback from.</param>
    /// <param name="IsRetry">Flag indicating an automatic retry on cache error.</param>
    private sealed record PlayTrackCommand(
        TrackInfo Track,
        int Session,
        TimeSpan? SeekPosition = null,
        bool IsRetry = false,
        int PauseEpoch = -1,
        bool BypassLocalDownload = false,
        PlayStartReason StartReason = PlayStartReason.ManualClick,
        PlayEndReason PreviousEndReason = PlayEndReason.UserSwitch,
        PlaySource Source = PlaySource.Unknown,
        string? SourceId = null) : IEngineCommand;

    /// <summary>Start the queue from the specified track.</summary>
    private sealed record StartQueueCommand(
        IEnumerable<TrackInfo> Tracks,
        TrackInfo StartTrack,
        int Session,
        string? PlaylistId = null,
        string? PlaylistName = null,
        int PauseEpoch = -1,
        int PreservePrefixCount = 0,
        PlaySource Source = PlaySource.Unknown,
        string? SourceId = null,
        long RadioEpoch = 0, RadioSession? Station = null,
        RadioQueueCommit? RadioCommit = null, CancellationToken RadioCancellation = default,
        RadioStartSnapshot? RadioAdmission = null, TrackRegistry.OwnerScope? PlaylistOwner = null) : IEngineCommand;

    internal readonly record struct RadioStartSnapshot(long Epoch, long ReplaceSequence, int Session, int PauseEpoch,
        RadioSession? Station, string? TrackId);

    /// <summary>Cancellation can win before admission; after admission only the actor completes the queue commit.</summary>
    internal sealed class RadioQueueCommit(Func<bool>? isOwnerCurrent = null, RadioDirectionSnapshot? direction = null, RadioAdmission? metrics = null)
    {
        private readonly TaskCompletionSource<bool> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _state;
        internal RadioDirectionSnapshot? Direction { get; } = direction;
        internal RadioAdmission? Metrics { get; } = metrics;
        internal Task<bool> Completion => _completion.Task;
        internal bool TryBeginCommit()
        {
            // The controller supplies a non-dispatching owner check, not a radio-gate callback.
            if (isOwnerCurrent?.Invoke() == false)
            {
                Cancel();
                return false;
            }
            return Interlocked.CompareExchange(ref _state, 1, 0) == 0;
        }
        internal void Cancel()
        {
            if (Interlocked.CompareExchange(ref _state, 2, 0) == 0) _completion.TrySetResult(false);
        }
        internal void Complete(bool committed)
        {
            if (Interlocked.Exchange(ref _state, 2) != 2) _completion.TrySetResult(committed);
        }
    }

    /// <summary>Reorders the active queue with filtered priority tracks first without resetting queue source.</summary>
    private sealed record ReorderQueueAndPlayCommand(
        IReadOnlyList<TrackInfo> PriorityPrefix,
        TrackInfo StartTrack,
        int Session,
        int PauseEpoch = -1,
        Guid? RadioStationId = null, RadioOwnerContext? RadioOwner = null, long ReplaceSequence = 0) : IEngineCommand;

    /// <summary>Play the current queue index; when StartPlaying = false, the track is loaded in a paused state.</summary>
    private sealed record PlayCurrentIndexCommand(
        int Session,
        bool StartPlaying = true,
        int PauseEpoch = -1,
        PlayStartReason StartReason = PlayStartReason.Restored,
        PlayEndReason PreviousEndReason = PlayEndReason.UserSwitch) : IEngineCommand;

    private sealed record WaitingRadioAdvanceCommand(RadioExcludedTrack Waiting, bool StartPlaying,
        int Session, long ReplaceSequence, int PauseEpoch) : IEngineCommand;

    private sealed record CurrentRadioExclusionCommand(RadioExclusionTicket Ticket, Func<bool> IsOwnerCurrent,
        TaskCompletionSource<RadioCurrentExclusionResult> Completion) : IEngineCommand;

    /// <summary>Navigate forward/backward.</summary>
    /// <param name="Forward">Navigation direction.</param>
    /// <param name="UserInitiated">Whether the action was user-initiated.</param>
    /// <param name="StartPlaying">Whether to start playback on the target track.</param>
    /// <param name="EndedTrackId">Id of the naturally finished track for auto-transition; null for transition without stale check.</param>
    /// <param name="ReplaceSeq">Queue replacement sequence captured when the command was enqueued.</param>
    /// <param name="Session">Session identifier for auto-advance staleness checks.</param>
    /// <param name="PauseEpoch">Pause generation captured when the command was enqueued.</param>
    private sealed record NavigateCommand(
        bool Forward,
        bool UserInitiated,
        bool StartPlaying = true,
        string? EndedTrackId = null,
        long ReplaceSeq = 0,
        int Session = -1,
        int PauseEpoch = -1) : IEngineCommand;

    /// <summary>Change format/quality of the active track (enqueued to prevent race conditions).</summary>
    private sealed record SwitchQualityCommand(
        TrackInfo Track,
        TimeSpan Position,
        AudioFormat Format,
        int Bitrate,
        int Session,
        ResolvedStreamDescriptor? Replacement = null) : IEngineCommand;

    #endregion

    #region Record Structs

    /// <summary>
    /// Result of acquiring a continuation URL with associated stream variant metadata.
    /// </summary>
    private readonly record struct ContinuationUrlResult(
        string Url,
        long Size,
        int Bitrate,
        AudioFormat Format,
        AudioCodec Codec,
        float IntegratedLufs = float.NaN);

    /// <summary>Context of the n-token warning.</summary>
    public readonly record struct NTokenWarningInfo(TrackInfo? Track, bool WasSkipped);

    /// <summary>Reason why an active track playback session ended.</summary>
    public enum TrackEndReason : byte
    {
        Completed = 0,
        Skipped = 1,
        Stopped = 2,
        Error = 3
    }

    /// <summary>Lifecycle payload emitted when an active playback session ends.</summary>
    public readonly record struct TrackPlaybackEndedInfo(
        TrackInfo Track,
        TimeSpan PlayedDuration,
        TimeSpan TotalDuration,
        TrackEndReason Reason);

    /// <summary>Rich lifecycle payload emitted when a playback session starts.</summary>
    public readonly record struct PlaybackSessionStartedInfo(
        int SessionToken,
        TrackInfo Track,
        PlayStartReason StartReason,
        PlaySource Source,
        string? SourceId,
        PlaybackMedium PlaybackMedium);

    /// <summary>Rich lifecycle payload emitted when an active playback session ends.</summary>
    public readonly record struct PlaybackSessionCompletedInfo(
        int SessionToken,
        string OwnerId,
        TrackInfo Track,
        long StartedAtUnixMs,
        long EndedAtUnixMs,
        int LocalOffsetMinutes,
        long PlayedMs,
        long DurationMs,
        long MaxPositionMs,
        int SeekBackCount,
        PlayStartReason StartReason,
        PlayEndReason EndReason,
        PlaySource Source,
        string? SourceId,
        PlaybackMedium PlaybackMedium,
        bool IsLiveStream)
    {
        internal RadioStylePlay? StylePlay { get; init; }
    }

    private readonly record struct PlaybackLifecycleEvent(
        bool IsStarted,
        TrackInfo? StartedTrack,
        PlaybackSessionStartedInfo StartedSession,
        TrackPlaybackEndedInfo EndedInfo,
        PlaybackSessionCompletedInfo CompletedSession,
        TaskCompletionSource? DrainSignal = null)
    {
        public static PlaybackLifecycleEvent Started(TrackInfo track, PlaybackSessionStartedInfo session) =>
            new(true, track, session, default, default);

        public static PlaybackLifecycleEvent Ended(
            TrackPlaybackEndedInfo info,
            PlaybackSessionCompletedInfo completed) =>
            new(false, null, default, info, completed);
    }

    #endregion

    #region Constants

    private const int CommandQueueCapacity = 32;

    /// <summary>Base volume range (0-200 = 0-100% without boost).</summary>
    public const int VolumeNormalRange = 200;

    /// <summary>Maximum gain (overdrive protection).</summary>
    public const float MaxGain = 4.0f;

    private const int QualitySwitchCooldownMs = 250;

    /// <summary>
    /// Target size of the local contiguous prefix for Partial Cache Fast Start.
    /// </summary>
    private const int PartialCacheBootstrapTargetMs = 12_000;

    /// <summary>
    /// Lower bound of the contiguous bootstrap prefix in bytes.
    /// </summary>
    private const int PartialCacheBootstrapMinBytes = 96 * 1024;

    /// <summary>
    /// Upper bound of the contiguous bootstrap prefix in bytes.
    /// </summary>
    private const int PartialCacheBootstrapMaxBytes = 384 * 1024;

    /// <summary>
    /// Maximum number of automatic retry attempts after
    /// recoverable <see cref="Exceptions.CacheInvalidatedException"/> for a single track.
    /// </summary>
    private const int MaxCacheAutoRetries = 2;

    /// <summary>
    /// EBU R128 pre-scan window for full-cache sources (LocalFileSource).
    /// The file is fully available locally, allowing for a deeper analysis.
    /// </summary>
    private const int PreScanDurationFullCacheMs = 80_000;

    /// <summary>
    /// EBU R128 pre-scan window for streaming and partial-cache sources.
    /// Constrained to minimize first audio frame latency.
    /// </summary>
    private const int PreScanDurationStreamingMs = 45_000;
    private const long LongPauseThresholdMs = 30L * 60L * 1000L;
    private const long SeekBackMinDeltaMs = 3_000;

    #endregion

    #region Dependencies

    private readonly NetworkManager _networkManager;
    private readonly YoutubeProvider _youtube;
    private readonly LibraryService _library;
    private readonly CookieAuthService _auth;
    private readonly AudioPlayer _player;
    private readonly TrackRegistry _trackRegistry;

    #endregion

    #region Synchronization

    private readonly Channel<IEngineCommand> _commandQueue;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Lock _queueLock = new();
    private readonly Lock _playerDispatchLock = new();
    private long _queueReplaceSeq;
    private int _pauseEpoch;
    private int _nTokenActiveSession;
    private long _lastSwitchPositionTicks;

    private SessionGuard _session;
    private CancellationTokenSource? _sessionCts;
    private readonly Lock _sessionLock = new();

    /// <summary>
    /// Single-flight work shared by priming and source-level acquire for the same session and variant.
    /// </summary>
    private readonly ConcurrentDictionary<ContinuationKey, Task<ContinuationUrlResult?>> _pendingUrlAcquisitions = new();

    /// <summary>
    /// Task for the command processing loop (<see cref="ProcessCommandsAsync"/>).
    /// Retained for deterministic awaiting during disposal:
    /// without awaiting, a race condition may occur—the command is already dequeued from the channel,
    /// but its handler has not yet finished mutating the player state.
    /// </summary>
    private readonly Task? _commandProcessorTask;

    /// <summary>
    /// Task for the volume persistence loop (<see cref="VolumeSaveLoopAsync"/>).
    /// Awaited during disposal to guarantee flushing the last pending-write
    /// to persistent storage before closing the database.
    /// </summary>
    private readonly Task? _volumeSaveTask;

    /// <summary>
    /// The single active playback preparation task.
    /// Guarantees single-flight: when a new PlayTrackCoreAsync arrives,
    /// the previous task is canceled via the session CTS, and the new one is awaited by the actor.
    /// Retained for deterministic awaiting to prevent overlapping
    /// of multiple concurrent ResolveStreamAsync / _player.PlayAsync executions.
    /// </summary>
    private Task? _activePlayTask;

    #endregion

    #region Playback State

    private volatile bool _isSuspended;
    private DateTime _lastQualitySwitchTime = DateTime.MinValue;
    private string? _nTokenActiveTrackId;
    private string? _nTokenWarnedTrackId;
    private string? _sealedFailedTrackId;
    private int _manualLoadingFlag;
    private int _lastDetailedPlaybackState = -1;

    // Playback intent. Not derived from _player.State: a track loaded "paused" stays in Stopped, not Paused
    private volatile bool _playIntent;

    /// <summary>
    /// Queue of pending integrated loudness writes to the database.
    /// Used for the new LUFS model.
    /// </summary>
    private readonly ConcurrentQueue<(string TrackId, float IntegratedLufs, LoudnessSource Source)> _pendingNormalizationWrites = new();

    /// <summary>
    /// Flag indicating completed disposal. Prevents double disposal
    /// when both paths (<see cref="DisposeAsync"/> and <see cref="Dispose(bool)"/>) are invoked.
    /// </summary>
    private int _disposeState;
    private bool _disposed => Volatile.Read(ref _disposeState) != 0;

    /// <summary>
    /// Automatic retry counter for the current track on recoverable cache errors.
    /// Reset when changing tracks in <see cref="HandlePlayTrackAsync"/>
    /// and <see cref="HandleStartQueueAsync"/>.
    /// </summary>
    private int _cacheRetryCount;

    /// <summary>
    /// Indicates whether the active <see cref="CachingStreamSource"/>
    /// was actually suspended by the engine's lifecycle policy.
    /// </summary>
    private int _sourceLifecycleSuspended;

    private readonly Channel<PlaybackLifecycleEvent> _lifecycleEvents;
    private readonly Task? _lifecycleDispatcherTask;
    private TrackInfo? _activePlaybackTrack;
    private int _activePlaybackSessionToken;
    private string _activePlaybackOwnerId = string.Empty;
    private RadioStylePlay? _activeStylePlay;
    private int _playbackSessionTokenSeq;
    private int _activePlaybackEngineSession;
    private long _activePlaybackAccumulatedMs;
    private long _activePlaybackPlayingSinceTick;
    private long _activePlaybackStartedAtUnixMs;
    private int _activePlaybackLocalOffsetMinutes;
    private long _activePlaybackLastActiveUnixMs;
    private long _activePlaybackPausedSinceTick;
    private long _activePlaybackMaxPositionMs;
    private int _activePlaybackSeekBackCount;
    private PlayStartReason _activePlaybackStartReason;
    private PlaySource _activePlaybackSource;
    private string? _activePlaybackSourceId;
    private PlaybackMedium _activePlaybackMedium;
    private TimeSpan _activePlaybackTotalDuration;

    #endregion

    #region Observable Properties

    private TrackInfo? _currentTrack;
    public TrackInfo? CurrentTrack
    {
        get => Volatile.Read(ref _currentTrack);
        private set
        {
            if (ReferenceEquals(Interlocked.Exchange(ref _currentTrack, value), value))
                return;

            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                OnPropertyChanged();
            else
                RaiseOnUI(_raiseCurrentTrackPropertyChangedDelegate);
        }
    }

    private AudioStreamInfo _streamInfo = AudioStreamInfo.Empty;
    public AudioStreamInfo StreamInfo
    {
        get => _streamInfo;
        private set
        {
            if (EqualityComparer<AudioStreamInfo>.Default.Equals(_streamInfo, value))
                return;

            _streamInfo = value;
            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                OnPropertyChanged();
            else
                RaiseOnUI(_raiseStreamInfoPropertyChangedDelegate);
        }
    }

    private volatile bool _shuffleEnabled;
    private int _repeatMode = (int)RepeatMode.None;

    public bool IsPlaying => _player.State == PlaybackState.Playing;
    public bool IsPaused => _player.State == PlaybackState.Paused;

    /// <summary>
    /// Returns true if the player is currently buffering or loading.
    /// </summary>
    public bool IsLoading => Volatile.Read(ref _manualLoadingFlag) != 0
        || _player.State is PlaybackState.Loading or PlaybackState.Buffering;

    /// <summary>
    /// Effective playback state including manual loading before pipeline initialization.
    /// </summary>
    public PlaybackState EffectivePlaybackState
    {
        get
        {
            var state = _player.State;
            if (Volatile.Read(ref _manualLoadingFlag) != 0 && state is PlaybackState.Stopped or PlaybackState.Error)
                return PlaybackState.Loading;

            return state;
        }
    }

    /// <summary>Gets whether the user currently intends playback to be active.</summary>
    public bool ShouldPlayIntent => _playIntent;

    public int CurrentQueueIndex => Volatile.Read(ref _currentIndex);

    public bool ShuffleEnabled
    {
        get => _shuffleEnabled;
        set
        {
            if (_shuffleEnabled == value) return;
            _shuffleEnabled = value;
            RaiseOnUI(_raisePlaybackModesChangedOnUIDelegate);
        }
    }

    public RepeatMode RepeatMode
    {
        get => (RepeatMode)Volatile.Read(ref _repeatMode);
        set
        {
            int next = (int)value;
            if (Interlocked.Exchange(ref _repeatMode, next) == next) return;
            RaiseOnUI(_raisePlaybackModesChangedOnUIDelegate);
        }
    }

    public TimeSpan CurrentPosition => _player.Position;
    public TimeSpan TotalDuration => _player.Duration;
    public double BufferProgress => _player.BufferProgress;
    public bool IsFullyBuffered => _player.IsFullyBuffered;

    /// <summary>Current gain after volume curve, boost, and dB adjustment.</summary>
    public float CurrentGain => _currentGain;

    #endregion

    #region Events

    public event Action<TrackInfo?>? OnTrackChanged;
    public event Action<TimeSpan>? OnPositionChanged;
    public event Action<TimeSpan>? OnSeekCompleted;
    public event Action<bool, bool>? OnPlaybackStateChanged;
    public event Action<PlaybackState>? OnDetailedPlaybackStateChanged;
    public event Action<RepeatMode, bool>? OnPlaybackModesChanged;
    public event Action? OnQueueChanged;
    public event Action? OnQueueSourceChanged;
    public event Action? OnQueueShuffled;
    public event Action<bool>? OnLoadingStateChanged;
    public event Action<int>? OnMaxVolumeChanged;
    public event Action? OnEqualizerChanged;
    public event Action? OnAudioSettingsChanged;
    public event Action<AudioStreamInfo>? OnStreamInfoChanged;
    public event Action<BufferState>? OnBufferStateChanged;
    public event Action? OnDeviceLost;
    public event Action? OnDeviceRestored;
    public event Action<Exception>? OnErrorOccurred;
    public event Action<NTokenWarningInfo>? OnNTokenDecryptionWarning;
    public event Action<TrackInfo>? OnTrackPlaybackStarted;
    public event Action<TrackPlaybackEndedInfo>? OnTrackPlaybackEnded;
    public event Action<PlaybackSessionStartedInfo>? OnPlaybackSessionStarted;
    public event Action<PlaybackSessionCompletedInfo>? OnPlaybackSessionCompleted;

    private readonly Action _raiseQueueChangedOnUIDelegate;
    private readonly Action _raiseQueueSourceChangedOnUIDelegate;
    private readonly Action _raiseQueueShuffledOnUIDelegate;
    private readonly Action _raiseCurrentTrackPropertyChangedDelegate;
    private readonly Action _raiseStreamInfoPropertyChangedDelegate;

    private readonly Action<TimeSpan> _positionChangedHandler;
    private readonly Action _raisePositionChangedOnUIDelegate;
    private long _currentPositionTicks;

    private readonly Action<BufferState> _bufferStateChangedHandler;
    private readonly Action _raiseBufferStateOnUIDelegate;
    private BufferState _currentBufferState;
    private readonly Lock _bufferStateLock = new();

    private readonly Action<TimeSpan> _seekCompletedHandler;
    private readonly Action _raiseSeekCompletedOnUIDelegate;
    private long _seekCompletedTicks;

    private readonly Action _deviceLostHandler;
    private readonly Action _raiseDeviceLostOnUIDelegate;

    private readonly Action _deviceRestoredHandler;
    private readonly Action _raiseDeviceRestoredOnUIDelegate;
    private readonly Action _raiseManualLoadingChangedOnUIDelegate;
    private readonly Action _raisePlaybackModesChangedOnUIDelegate;
    private readonly Action _raiseStateChangedOnUIDelegate;

    #endregion

    #region Constructor & Initialization

    /// <summary>
    /// Initializes the central playback engine.
    /// </summary>
    public PlaybackEngine(
        NetworkManager networkManager,
        YoutubeProvider youtube,
        LibraryService library,
        TrackRegistry trackRegistry,
        CookieAuthService auth)
    {
        _networkManager = networkManager;
        _youtube = youtube;
        _library = library;
        _auth = auth;
        _trackRegistry = trackRegistry;

        StreamInfo = AudioStreamInfo.Empty;

        _raiseQueueChangedOnUIDelegate = () =>
        {
            OnQueueChanged?.Invoke();
            OnQueueSourceChanged?.Invoke();
        };
        _raiseQueueSourceChangedOnUIDelegate = () => OnQueueSourceChanged?.Invoke();
        _raiseQueueShuffledOnUIDelegate = () =>
        {
            OnQueueChanged?.Invoke();
            OnQueueSourceChanged?.Invoke();
            OnQueueShuffled?.Invoke();
        };
        _raiseCurrentTrackPropertyChangedDelegate = () => OnPropertyChanged(nameof(CurrentTrack));
        _raiseStreamInfoPropertyChangedDelegate = () => OnPropertyChanged(nameof(StreamInfo));

        _positionChangedHandler = HandlePositionChangedInternal;
        _raisePositionChangedOnUIDelegate = () => OnPositionChanged?.Invoke(TimeSpan.FromTicks(Volatile.Read(ref _currentPositionTicks)));

        _bufferStateChangedHandler = HandleBufferStateChangedInternal;
        _raiseBufferStateOnUIDelegate = () => OnBufferStateChanged?.Invoke(GetLatestBufferState());

        _seekCompletedHandler = HandleSeekCompletedInternal;
        _raiseSeekCompletedOnUIDelegate = () => OnSeekCompleted?.Invoke(TimeSpan.FromTicks(Volatile.Read(ref _seekCompletedTicks)));

        _deviceLostHandler = HandleDeviceLostInternal;
        _raiseDeviceLostOnUIDelegate = () => OnDeviceLost?.Invoke();

        _deviceRestoredHandler = HandleDeviceRestoredInternal;
        _raiseDeviceRestoredOnUIDelegate = () => OnDeviceRestored?.Invoke();
        _raiseManualLoadingChangedOnUIDelegate = () =>
        {
            OnPropertyChanged(nameof(IsLoading));
            OnLoadingStateChanged?.Invoke(IsLoading);
            RaiseDetailedPlaybackStateIfChanged(EffectivePlaybackState);
        };
        _raisePlaybackModesChangedOnUIDelegate = () =>
            OnPlaybackModesChanged?.Invoke(RepeatMode, ShuffleEnabled);

        _raiseStateChangedOnUIDelegate = RaiseStateChangedOnUI;

        _player = new AudioPlayer(new AudioPlayerOptions
        {
            UrlProvider = ProvideStreamUrlAsync,
            PositionUpdateInterval = TimeSpan.FromMilliseconds(500),
            MaxRetryAttempts = 3,
            UseNullBackend = false,
            OnPipelineConfiguring = ConfigurePipelineBeforeStart,
            OnIntegratedLufsResolved = CommitIntegratedLufs,
            ShouldFastReplay = () => CanFastReplayRadioAware(RepeatMode,
                Volatile.Read(ref _radioWaitingAfterExclusion) != null,
                Volatile.Read(ref _radioPendingAdvance) != null),
            OnStarvationDetected = NotifyNetworkStarvation
        });

        if (_library.IsInitialized)
        {
            InitializeFromSettings();
        }
        else
        {
            ApplyStreamingProfile();
            _library.OnInitialized += InitializeFromSettings;
        }

        SubscribeToPlayerEvents();
        SubscribeNetworkManagerEvents();

        _youtube.OnNTokenDecryptionStarted += HandleNTokenDecryptionStarted;
        CdnConnectionPreWarmer.OnTunnelDeadDetected += HandleCdnTunnelDead;
        CachingStreamSource.OnNetworkStalled += HandleSourceNetworkStalled;
        CachingStreamSource.OnNetworkRecovered += HandleSourceNetworkRecovered;

        _commandQueue = Channel.CreateBounded<IEngineCommand>(
            new BoundedChannelOptions(CommandQueueCapacity)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.DropOldest
            }, HandleDroppedEngineCommand);

        _lifecycleEvents = Channel.CreateUnbounded<PlaybackLifecycleEvent>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });

        _commandProcessorTask = Task.Run(ProcessCommandsAsync);
        _volumeSaveTask = Task.Run(VolumeSaveLoopAsync);
        _lifecycleDispatcherTask = Task.Run(ProcessLifecycleEventsAsync);

        LifecycleRegistry.Instance?.RegisterBackgroundSuspendable(this);
    }

    /// <summary>
    /// Retrieves saved playback parameters from settings and applies them to the active pipeline.
    /// </summary>
    private void InitializeFromSettings()
    {
        ApplyStreamingProfile();

        var settings = _library.Settings;
        ShuffleEnabled = settings.ShuffleEnabled;
        RepeatMode = settings.RepeatMode;

        InitializeVolumeFromSettings();
    }

    private void ApplyStreamingProfile()
    {
        _networkManager.UpdateProfile(_library.Settings.InternetProfile);
    }

    #endregion

    #region Internal Event Delegates

    private void HandlePositionChangedInternal(TimeSpan pos)
    {
        Volatile.Write(ref _currentPositionTicks, pos.Ticks);
        RecordActivePlaybackPositionMs((long)pos.TotalMilliseconds);
        RaiseOnUI(_raisePositionChangedOnUIDelegate);
    }

    private void HandleBufferStateChangedInternal(BufferState state)
    {
        lock (_bufferStateLock)
        {
            _currentBufferState = state;
        }
        RaiseOnUI(_raiseBufferStateOnUIDelegate);
    }

    private BufferState GetLatestBufferState()
    {
        lock (_bufferStateLock)
        {
            return _currentBufferState;
        }
    }

    private void HandleSeekCompletedInternal(TimeSpan t)
    {
        Volatile.Write(ref _seekCompletedTicks, t.Ticks);
        RaiseOnUI(_raiseSeekCompletedOnUIDelegate);
    }

    private void HandleDeviceLostInternal()
    {
        lock (_playerDispatchLock)
        {
            if (_activePlaybackTrack != null)
                AccumulatePlayingTimeLocked();
        }

        RaiseOnUI(_raiseDeviceLostOnUIDelegate);
    }

    private void HandleDeviceRestoredInternal()
    {
        RaiseOnUI(_raiseDeviceRestoredOnUIDelegate);
    }

    #endregion

    #region Session Management

    private const long SessionCtsDisposeGraceMs = 3_000;
    private readonly ConcurrentQueue<(CancellationTokenSource Cts, long DisposeAfterTick)> _retiredSessionCts = new();
    private readonly Lock _retiredCtsTimerLock = new();
    private Timer? _retiredCtsTimer;

    private int BeginNewSession()
    {
        int session = _session.BeginNew();
        CancellationTokenSource? oldCts;

        lock (_sessionLock)
        {
            oldCts = _sessionCts;
            _sessionCts = Volatile.Read(ref _disposeState) == 0
                ? CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token)
                : null;
        }

        DrainExpiredRetiredSessionCts();

        if (oldCts != null)
        {
            long disposeAt = Environment.TickCount64 + SessionCtsDisposeGraceMs;
            _retiredSessionCts.Enqueue((oldCts, disposeAt));
            ArmRetiredCtsCleanupTimer();

            // Cancel on ThreadPool to keep UI thread responsive while SessionGuard rejects stale callers synchronously.
            ThreadPool.UnsafeQueueUserWorkItem(static state =>
            {
                try { ((CancellationTokenSource)state!).Cancel(); }
                catch (ObjectDisposedException) { }
            }, oldCts);
        }

        return session;
    }

    private void ArmRetiredCtsCleanupTimer()
    {
        if (Volatile.Read(ref _disposeState) != 0)
            return;

        lock (_retiredCtsTimerLock)
        {
            if (Volatile.Read(ref _disposeState) != 0)
                return;

            _retiredCtsTimer ??= new Timer(static state => ((PlaybackEngine)state!).OnRetiredCtsCleanupTimer(), this, Timeout.Infinite, Timeout.Infinite);
            _retiredCtsTimer.Change(SessionCtsDisposeGraceMs + 100, Timeout.Infinite);
        }
    }

    private void OnRetiredCtsCleanupTimer()
    {
        DrainExpiredRetiredSessionCts();

        if (!_retiredSessionCts.IsEmpty && Volatile.Read(ref _disposeState) == 0)
            ArmRetiredCtsCleanupTimer();
    }

    private void DrainExpiredRetiredSessionCts()
    {
        long now = Environment.TickCount64;
        while (_retiredSessionCts.TryPeek(out var head) && head.DisposeAfterTick <= now)
        {
            if (_retiredSessionCts.TryDequeue(out var item))
            {
                try { item.Cts.Dispose(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private void DisposeRetiredSessionCts()
    {
        lock (_retiredCtsTimerLock)
        {
            _retiredCtsTimer?.Dispose();
            _retiredCtsTimer = null;
        }

        while (_retiredSessionCts.TryDequeue(out var item))
        {
            try { item.Cts.Dispose(); }
            catch (ObjectDisposedException) { }
        }
    }

    private CancellationToken GetSessionToken()
    {
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposeState) != 0 || _sessionCts == null)
                return new CancellationToken(canceled: true);

            return _sessionCts.Token;
        }
    }

    #endregion

    internal static bool CanFastReplayRadioAware(RepeatMode mode, bool waitingForRadioSuccessor, bool radioAdvancePending) =>
        mode == RepeatMode.One && !waitingForRadioSuccessor && !radioAdvancePending;
    internal static bool ClearDroppedRadioIntent<T>(ref T? pending, T dropped) where T : class =>
        ReferenceEquals(Interlocked.CompareExchange(ref pending, null, dropped), dropped);

    internal static void CompleteDroppedCurrentRadioExclusion(ref RadioExclusionTicket? pending, RadioExclusionTicket ticket,
        TaskCompletionSource<RadioCurrentExclusionResult> completion)
    {
        ClearDroppedRadioIntent(ref pending, ticket);
        completion.TrySetResult(default);
    }
    private void HandleDroppedEngineCommand(IEngineCommand dropped)
    {
        // Channel invokes this on a producer. Never take the queue or transport locks here;
        // compare exact references so an older dropped intent cannot clear a newer one.
        switch (dropped)
        {
            case StartQueueCommand { RadioCommit: { } commit }:
                commit.Cancel();
                break;
            case CurrentRadioExclusionCommand exclusion:
                CompleteDroppedCurrentRadioExclusion(ref _pendingCurrentRadioExclusion, exclusion.Ticket, exclusion.Completion);
                break;
            case WaitingRadioAdvanceCommand advance:
                ClearDroppedRadioIntent(ref _pendingWaitingRadioAdvance, advance);
                break;
        }
    }
    #region Playback Control API

    public Task PlayTrackAsync(TrackInfo track, PlaySource source = PlaySource.Unknown, string? sourceId = null)
    {
        if (track == null) return Task.CompletedTask;
        ResetSealedFailedTrack();

        int session;
        int pauseEpoch;
        lock (_playerDispatchLock)
        {
            _playIntent = true;
            Interlocked.Increment(ref _queueReplaceSeq);
            pauseEpoch = Volatile.Read(ref _pauseEpoch);
            session = BeginNewSession();
        }

        EnqueueCommand(new PlayTrackCommand(
            track,
            session,
            null,
            PauseEpoch: pauseEpoch,
            StartReason: PlayStartReason.ManualClick,
            PreviousEndReason: PlayEndReason.UserSwitch,
            Source: source,
            SourceId: sourceId));
        return Task.CompletedTask;
    }

    internal static bool CanStartPlaylistQueue(TrackRegistry registry, TrackRegistry.OwnerScope? owner) =>
        owner == null || registry.IsOwnerScopeCurrent(owner);

    public Task StartQueueAsync(
        IEnumerable<TrackInfo> tracks,
        TrackInfo startTrack,
        string? playlistId = null,
        string? playlistName = null,
        int preservePrefixCount = 0,
        PlaySource source = PlaySource.Unknown,
        string? sourceId = null, RadioSession? station = null) =>
        StartQueueAsync(null, tracks, startTrack, playlistId, playlistName, preservePrefixCount, source, sourceId, station);

    internal Task StartQueueAsync(
        TrackRegistry.OwnerScope? playlistOwner,
        IEnumerable<TrackInfo> tracks,
        TrackInfo startTrack,
        string? playlistId = null,
        string? playlistName = null,
        int preservePrefixCount = 0,
        PlaySource source = PlaySource.Unknown,
        string? sourceId = null, RadioSession? station = null)
    {
        int session;
        int pauseEpoch;
        lock (_playerDispatchLock)
        {
            if (!CanStartPlaylistQueue(_trackRegistry, playlistOwner)) return Task.CompletedTask;
            ResetSealedFailedTrack();
            _playIntent = true;
            Interlocked.Increment(ref _queueReplaceSeq);
            pauseEpoch = Volatile.Read(ref _pauseEpoch);
            session = BeginNewSession();
        }

        EnqueueCommand(new StartQueueCommand(
            tracks,
            startTrack,
            session,
            playlistId,
            playlistName,
            PauseEpoch: pauseEpoch,
            PreservePrefixCount: preservePrefixCount,
            Source: source,
            SourceId: sourceId,
            RadioEpoch: Volatile.Read(ref _radioEpoch), Station: station, PlaylistOwner: playlistOwner));
        return Task.CompletedTask;
    }

    internal int PauseEpoch => Volatile.Read(ref _pauseEpoch);

    /// <summary>Queues a cancellable radio start without changing the existing playback session before admission.</summary>
    internal Task<bool> StartRadioQueueAsync(IReadOnlyList<TrackInfo> tracks, TrackInfo startTrack,
        int preservePrefixCount, RadioSession station, long expectedSequence, RadioSession? expectedStation,
        string? expectedTrackId, CancellationToken ct, Func<bool>? isOwnerCurrent = null, int? expectedPauseEpoch = null,
        RadioDirectionSnapshot? direction = null, RadioAdmission? metrics = null)
    {
        if (ct.IsCancellationRequested || _lifetimeCts.IsCancellationRequested)
            return Task.FromResult(false);

        var completion = new RadioQueueCommit(isOwnerCurrent, direction, metrics);
        lock (_playerDispatchLock)
        {
            int pauseEpoch = PauseEpoch;
            if (ct.IsCancellationRequested || _lifetimeCts.IsCancellationRequested || expectedSequence != ReplaceSequence ||
                (expectedPauseEpoch is int expectedPause && expectedPause != pauseEpoch))
                return Task.FromResult(false);

            // Unlike ordinary playback commands, reserving radio work does not stop or invalidate the old stream.
            var admission = new RadioStartSnapshot(Volatile.Read(ref _radioEpoch), expectedSequence, _session.Current,
                pauseEpoch, expectedStation, expectedTrackId);
            if (!_commandQueue.Writer.TryWrite(new StartQueueCommand(
                tracks, startTrack, admission.Session, PlaylistName: station.Title, PauseEpoch: admission.PauseEpoch,
                PreservePrefixCount: preservePrefixCount, Source: PlaySource.Radio, RadioEpoch: admission.Epoch,
                Station: station, RadioCommit: completion, RadioCancellation: ct, RadioAdmission: admission)))
                completion.Cancel();
        }

        return WaitForRadioCommitAsync(completion, ct, _lifetimeCts.Token);
    }

    internal static async Task<bool> WaitForRadioCommitAsync(RadioQueueCommit completion,
        CancellationToken ct, CancellationToken lifetime)
    {
        using var requestRegistration = ct.UnsafeRegister(static state => ((RadioQueueCommit)state!).Cancel(), completion);
        using var lifetimeRegistration = lifetime.UnsafeRegister(static state => ((RadioQueueCommit)state!).Cancel(), completion);
        return await completion.Completion.ConfigureAwait(false);
    }

    /// <summary>
    /// Reorders the active playback queue so <paramref name="priorityPrefix"/> comes first in display order
    /// followed by the remaining queued tracks, then starts playback from <paramref name="startTrack"/>
    /// without resetting <see cref="QueueSource"/>.
    /// </summary>
    public Task ReorderQueueAndPlayAsync(IReadOnlyList<TrackInfo> priorityPrefix, TrackInfo startTrack)
    {
        if (startTrack == null) return Task.CompletedTask;

        int session;
        int pauseEpoch;
        long replaceSequence;
        RadioSession? expectedStation;
        lock (_playerDispatchLock)
        {
            lock (_queueLock)
            {
                expectedStation = _station;
                if (expectedStation != null && FindTrackIndexById(_queue, startTrack.Id) < 0) return Task.CompletedTask;
                replaceSequence = Interlocked.Increment(ref _queueReplaceSeq);
            }
            ResetSealedFailedTrack();
            _playIntent = true;
            pauseEpoch = Volatile.Read(ref _pauseEpoch);
            session = BeginNewSession();
        }

        EnqueueCommand(new ReorderQueueAndPlayCommand(priorityPrefix, startTrack, session, PauseEpoch: pauseEpoch,
            RadioStationId: expectedStation?.StationId, RadioOwner: expectedStation?.Owner, ReplaceSequence: replaceSequence));
        return Task.CompletedTask;
    }
    /// <summary>
    /// Starts or resumes playback idempotently and records user playback intent.
    /// </summary>
    public Task PlayAsync()
    {
        bool notifyManualLoadingPlay = false;
        bool waitingHandled;
        lock (_playerDispatchLock)
        {
            waitingHandled = TryAdvanceWaitingRadioExclusionLocked(startPlaying: true);
            if (!waitingHandled)
            {
                _playIntent = true;
                var state = _player.State;
                if (state is PlaybackState.Stopped or PlaybackState.Error)
                {
                    if (Volatile.Read(ref _manualLoadingFlag) == 0 && CurrentTrack != null)
                    {
                        ResetSealedFailedTrack();
                        int pauseEpoch = Volatile.Read(ref _pauseEpoch);
                        int session = BeginNewSession();
                        EnqueueCommand(new PlayCurrentIndexCommand(session, StartPlaying: true, PauseEpoch: pauseEpoch));
                    }
                    else if (Volatile.Read(ref _manualLoadingFlag) != 0)
                    {
                        notifyManualLoadingPlay = true;
                    }
                }
                else
                {
                    _player.Resume();
                }
            }
        }

        if (notifyManualLoadingPlay) RaiseOnUI(_raiseManualLoadingChangedOnUIDelegate);
        return Task.CompletedTask;
    }
    /// <summary>
    /// Pauses playback idempotently and records user pause intent.
    /// </summary>
    public Task PauseAsync()
    {
        bool notifyManualLoadingPause = false;

        lock (_playerDispatchLock)
        {
            _playIntent = false;
            Interlocked.Increment(ref _pauseEpoch);
            if (_player.State is PlaybackState.Stopped or PlaybackState.Error
                && Volatile.Read(ref _manualLoadingFlag) != 0)
            {
                notifyManualLoadingPause = true;
            }
            _player.Pause();
        }

        if (notifyManualLoadingPause)
            RaiseOnUI(_raiseManualLoadingChangedOnUIDelegate);

        return Task.CompletedTask;
    }

    /// <summary>
    /// Atomically toggles playback intent under <see cref="_playerDispatchLock"/>.
    /// </summary>
    internal Task TogglePlaybackStateAsync()
    {
        lock (_playerDispatchLock)
        {
            return _playIntent ? PauseAsync() : PlayAsync();
        }
    }

    /// <summary>
    /// Starts or pauses playback and records user playback intent.
    /// </summary>
    /// <param name="shouldPlay">true to play, false to pause.</param>
    public Task SetPlaybackStateAsync(bool shouldPlay) =>
        shouldPlay ? PlayAsync() : PauseAsync();

    /// <summary>
    /// Stops active audio playback and resets position to zero while keeping the current track and queue intact.
    /// </summary>
    public void StopPlaybackKeepTrack()
    {
        StopCore(clearTrackAndSource: false);
    }

    /// <summary>
    /// Stops playback and clears track state.
    /// </summary>
    public void Stop()
    {
        StopCore(clearTrackAndSource: true);
    }

    // A natural stop with an intact radio queue invalidates old playback commands,
    // but does not replace the queue that an in-flight radio request was admitted against.
    internal static void AdvanceStopEpochs(ref int pauseEpoch, ref long queueReplaceSequence, bool preserveQueueSequence)
    {
        Interlocked.Increment(ref pauseEpoch);
        if (!preserveQueueSequence) Interlocked.Increment(ref queueReplaceSequence);
    }

    private void StopCore(bool clearTrackAndSource, bool preserveQueueSequence = false)
    {
        lock (_playerDispatchLock)
        {
            EndPlaybackSessionLocked(TrackEndReason.Stopped, PlayEndReason.UserStop);

            _playIntent = false;
            AdvanceStopEpochs(ref _pauseEpoch, ref _queueReplaceSeq, preserveQueueSequence);
            BeginNewSession();
            _player.Stop();
        }

        SetManualLoading(false);
        Volatile.Write(ref _lastSwitchPositionTicks, 0);
        Volatile.Write(ref _currentPositionTicks, 0);

        if (!clearTrackAndSource)
        {
            RaiseOnUI(_raisePositionChangedOnUIDelegate);
            return;
        }

        bool sourceChanged = false;
        lock (_queueLock)
        {
            if (_queueSource.Kind != QueueSourceKind.Manual || _isQueuePure)
            {
                _queueSource = TransitionOnClearQueue(ref _queueSourceGeneration);
                _isQueuePure = false;
                sourceChanged = true;
            }
        }

        CurrentTrack = null;
        StreamInfo = AudioStreamInfo.Empty;

        RaiseOnUI(() =>
        {
            OnPositionChanged?.Invoke(TimeSpan.Zero);
            OnTrackChanged?.Invoke(null);
            if (sourceChanged)
                OnQueueSourceChanged?.Invoke();
        });
    }

    public Task PlayNextAsync(bool startPlaying = true)
    {
        long replaceSeq = 0;
        int pauseEpoch = -1;
        bool waitingHandled;
        lock (_playerDispatchLock)
        {
            waitingHandled = TryAdvanceWaitingRadioExclusionLocked(startPlaying);
            if (!waitingHandled)
            {
                ResetSealedFailedTrack();
                Interlocked.Increment(ref _radioEpoch);
                replaceSeq = Volatile.Read(ref _queueReplaceSeq);
                pauseEpoch = startPlaying ? Volatile.Read(ref _pauseEpoch) : -1;
            }
        }
        if (!waitingHandled)
            EnqueueCommand(new NavigateCommand(true, true, startPlaying, ReplaceSeq: replaceSeq, PauseEpoch: pauseEpoch));
        return Task.CompletedTask;
    }
    public Task PlayPreviousAsync(bool startPlaying = true)
    {
        ResetSealedFailedTrack();
        long replaceSeq;
        int pauseEpoch;
        lock (_playerDispatchLock)
        {
            lock (_queueLock)
                if (IsPendingRadioAdvanceLocked() || IsPendingWaitingRadioAdvanceLocked()) return Task.CompletedTask;
            Interlocked.Increment(ref _radioEpoch);
            replaceSeq = Volatile.Read(ref _queueReplaceSeq);
            pauseEpoch = startPlaying ? Volatile.Read(ref _pauseEpoch) : -1;
        }

        EnqueueCommand(new NavigateCommand(false, true, startPlaying, ReplaceSeq: replaceSeq, PauseEpoch: pauseEpoch));
        return Task.CompletedTask;
    }

    #endregion

    #region Seek

    /// <summary>
    /// Performs seek immediately.
    /// </summary>
    public ValueTask SeekAsync(TimeSpan position)
    {
        RecordSeekBackIfApplicable(_player.Position, position);
        Volatile.Write(ref _lastSwitchPositionTicks, position.Ticks);
        return _player.SeekAsync(position);
    }

    #endregion

    #region Statistics

    internal AudioPipeline? GetActivePipeline() => _player.GetActivePipeline();
    public long GetDownloadedBytes() => _player.GetDownloadedBytes();
    public IReadOnlyList<(double Start, double End)> GetBufferedRanges() => _player.GetBufferedRanges();

    public (AudioFormat Format, int Bitrate, bool IsReady) GetCurrentStreamInfo()
    {
        var info = StreamInfo;
        return (info.Format, info.Bitrate, info.IsValid);
    }

    #endregion

    #region Helpers

    /// <summary>
    /// Thread-safely updates the engine manual load status on the UI thread.
    /// </summary>
    private void SetManualLoading(bool loading)
    {
        int newVal = loading ? 1 : 0;
        if (Interlocked.Exchange(ref _manualLoadingFlag, newVal) == newVal)
            return;

        RaiseOnUI(_raiseManualLoadingChangedOnUIDelegate);
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryUnbiasedInterruptTime(out ulong unbiasedTime);

    /// <summary>
    /// Returns monotonic active system time in milliseconds that pauses while the OS sleeps/hibernates.
    /// </summary>
    internal static long GetMonotonicActiveTickMs()
    {
        if (OperatingSystem.IsWindows() && QueryUnbiasedInterruptTime(out ulong unbiased100Ns))
            return (long)(unbiased100Ns / 10_000UL);

        return Environment.TickCount64;
    }

    private bool IsPlaybackAudibleLocked() => Volatile.Read(ref _volumePercent) >= 1;

    private void OnVolumeAudibilityChanged()
    {
        lock (_playerDispatchLock)
        {
            if (_activePlaybackTrack == null)
                return;

            if (!IsPlaybackAudibleLocked())
            {
                AccumulatePlayingTimeLocked();
            }
            else if (_player.State == PlaybackState.Playing)
            {
                HandleResumeOrStartClockLocked();
            }
        }
    }

    private void RecordActivePlaybackPositionMs(long posMs)
    {
        if (posMs <= 0)
            return;

        long current = Volatile.Read(ref _activePlaybackMaxPositionMs);
        while (posMs > current)
        {
            long prev = Interlocked.CompareExchange(ref _activePlaybackMaxPositionMs, posMs, current);
            if (prev == current)
                break;
            current = prev;
        }
    }

    private void RecordSeekBackIfApplicable(TimeSpan previousPosition, TimeSpan targetPosition)
    {
        long prevMs = Math.Max(0L, (long)previousPosition.TotalMilliseconds);
        long targetMs = Math.Max(0L, (long)targetPosition.TotalMilliseconds);
        RecordActivePlaybackPositionMs(prevMs);

        if (prevMs - targetMs < SeekBackMinDeltaMs)
            return;

        lock (_playerDispatchLock)
        {
            if (_activePlaybackTrack != null && _activePlaybackStartedAtUnixMs > 0)
                Interlocked.Increment(ref _activePlaybackSeekBackCount);
        }
    }

    private void AccumulatePlayingTimeLocked()
    {
        if (_activePlaybackPlayingSinceTick == 0)
            return;

        long nowActiveTick = GetMonotonicActiveTickMs();
        long delta = nowActiveTick - _activePlaybackPlayingSinceTick;
        if (delta > 0)
            _activePlaybackAccumulatedMs += delta;

        _activePlaybackPlayingSinceTick = 0;
        _activePlaybackLastActiveUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    private void StartPlaybackClockIfNeededLocked()
    {
        if (_activePlaybackTrack == null || !IsPlaybackAudibleLocked())
            return;

        if (_activePlaybackStartedAtUnixMs == 0)
        {
            var nowOffset = DateTimeOffset.Now;
            _activePlaybackStartedAtUnixMs = nowOffset.ToUnixTimeMilliseconds();
            _activePlaybackLocalOffsetMinutes = (int)nowOffset.Offset.TotalMinutes;
            _activePlaybackLastActiveUnixMs = _activePlaybackStartedAtUnixMs;
        }

        _activePlaybackPausedSinceTick = 0;

        if (_activePlaybackPlayingSinceTick == 0)
            _activePlaybackPlayingSinceTick = GetMonotonicActiveTickMs();
    }

    private void HandleResumeOrStartClockLocked()
    {
        if (_activePlaybackTrack is not { } activeTrack)
            return;

        if (_activePlaybackPausedSinceTick > 0
            && (Environment.TickCount64 - _activePlaybackPausedSinceTick) > LongPauseThresholdMs)
        {
            int engineSession = _activePlaybackEngineSession;
            var source = _activePlaybackSource;
            var sourceId = _activePlaybackSourceId;
            var medium = _activePlaybackMedium;
            var stylePlay = _activeStylePlay;

            EndPlaybackSessionLocked(TrackEndReason.Stopped, PlayEndReason.LongPause);
            BeginPlaybackSessionLocked(
                activeTrack,
                engineSession,
                isPlayingNow: true,
                startReason: PlayStartReason.Restored,
                previousEndReason: PlayEndReason.LongPause,
                source: source,
                sourceId: sourceId,
                medium: medium,
                stylePlay: stylePlay);
            return;
        }

        StartPlaybackClockIfNeededLocked();
    }

    /// <summary>
    /// Closes an active session if it has remained paused longer than 30 minutes without requiring a background timer.
    /// </summary>
    public void FlushLongPausedSessionIfNeeded()
    {
        lock (_playerDispatchLock)
        {
            if (_activePlaybackTrack != null
                && _activePlaybackPausedSinceTick > 0
                && (Environment.TickCount64 - _activePlaybackPausedSinceTick) > LongPauseThresholdMs)
            {
                EndPlaybackSessionLocked(TrackEndReason.Stopped, PlayEndReason.LongPause);
            }
        }
    }

    /// <summary>
    /// Closes the active playback session under the current account before switching accounts
    /// and immediately opens a continuation session if playback is still active.
    /// </summary>
    internal void SplitActivePlaybackSessionForAccountChange()
    {
        lock (_playerDispatchLock)
        {
            if (_activePlaybackTrack is not { } activeTrack
                || string.Equals(_activePlaybackOwnerId, _auth.State.DisplayId, StringComparison.Ordinal))
                return;

            bool isStillPlaying = _player.State == PlaybackState.Playing;
            int engineSession = _activePlaybackEngineSession;
            var source = _activePlaybackSource;
            var sourceId = _activePlaybackSourceId;
            var medium = _activePlaybackMedium;

            EndPlaybackSessionLocked(TrackEndReason.Stopped, PlayEndReason.UserStop);

            if (isStillPlaying)
            {
                BeginPlaybackSessionLocked(
                    activeTrack,
                    engineSession,
                    isPlayingNow: true,
                    startReason: PlayStartReason.Restored,
                    previousEndReason: PlayEndReason.UserStop,
                    source: source,
                    sourceId: sourceId,
                    medium: medium);
            }
        }
    }

    /// <summary>
    /// Idempotently closes any active session with <see cref="PlayEndReason.AppExit"/> during shutdown.
    /// </summary>
    internal Task FlushActivePlaybackSessionForAppExitAsync()
    {
        lock (_playerDispatchLock)
        {
            EndPlaybackSessionLocked(TrackEndReason.Stopped, PlayEndReason.AppExit);

            var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var barrier = new PlaybackLifecycleEvent(false, null, default, default, default, drained);
            return _lifecycleEvents.Writer.TryWrite(barrier)
                ? drained.Task
                : _lifecycleDispatcherTask ?? Task.CompletedTask;
        }
    }

    private void CaptureBestTotalDurationLocked(TrackInfo track)
    {
        var liveDuration = TotalDuration;
        if (liveDuration > TimeSpan.Zero)
        {
            _activePlaybackTotalDuration = liveDuration;
        }
        else if (_activePlaybackTotalDuration <= TimeSpan.Zero && track.Duration > TimeSpan.Zero)
        {
            _activePlaybackTotalDuration = track.Duration;
        }
    }

    private void BeginPlaybackSessionLocked(
        TrackInfo track,
        int session,
        bool isPlayingNow,
        PlayStartReason startReason = PlayStartReason.ManualClick,
        PlayEndReason previousEndReason = PlayEndReason.UserSwitch,
        PlaySource source = PlaySource.Unknown,
        string? sourceId = null,
        PlaybackMedium medium = PlaybackMedium.Network,
        RadioStylePlay? stylePlay = null)
    {
        if (_activePlaybackTrack != null)
            EndPlaybackSessionLocked(TrackEndReason.Skipped, previousEndReason);

        int token = Interlocked.Increment(ref _playbackSessionTokenSeq);

        _activePlaybackTrack = track;
        _activePlaybackSessionToken = token;
        _activePlaybackOwnerId = _auth.State.DisplayId;
        _activeStylePlay = stylePlay;
        _activePlaybackEngineSession = session;
        _activePlaybackAccumulatedMs = 0;
        _activePlaybackPlayingSinceTick = 0;
        _activePlaybackStartedAtUnixMs = 0;
        _activePlaybackLocalOffsetMinutes = 0;
        _activePlaybackLastActiveUnixMs = 0;
        _activePlaybackPausedSinceTick = 0;
        Volatile.Write(ref _activePlaybackMaxPositionMs, 0);
        Volatile.Write(ref _activePlaybackSeekBackCount, 0);
        _activePlaybackStartReason = startReason;
        _activePlaybackSource = source;
        _activePlaybackSourceId = sourceId;
        _activePlaybackMedium = medium;
        _activePlaybackTotalDuration = TotalDuration > TimeSpan.Zero ? TotalDuration : track.Duration;

        if (isPlayingNow)
            StartPlaybackClockIfNeededLocked();

        var startedSession = new PlaybackSessionStartedInfo(token, track, startReason, source, sourceId, medium);
        _lifecycleEvents.Writer.TryWrite(PlaybackLifecycleEvent.Started(track, startedSession));
    }

    private bool TrySyncActivePlaybackSessionLocked(
        TrackInfo track,
        int session,
        bool resumeClockIfPlaying = false,
        PlaybackMedium? updatedMedium = null)
    {
        if (!string.Equals(_activePlaybackTrack?.Id, track.Id, StringComparison.Ordinal))
            return false;

        _activePlaybackEngineSession = session;
        if (updatedMedium.HasValue)
            _activePlaybackMedium = updatedMedium.Value;

        CaptureBestTotalDurationLocked(track);
        if (resumeClockIfPlaying && _player.State == PlaybackState.Playing)
            HandleResumeOrStartClockLocked();

        return true;
    }

    private void EndPlaybackSessionLocked(
        TrackEndReason legacyReason,
        PlayEndReason detailedReason = PlayEndReason.UserSwitch)
    {
        if (_activePlaybackTrack is not { } activeTrack)
            return;

        AccumulatePlayingTimeLocked();
        CaptureBestTotalDurationLocked(activeTrack);

        long currentPosMs = Math.Max(0L, (long)_player.Position.TotalMilliseconds);
        long maxPositionMs = Math.Max(Volatile.Read(ref _activePlaybackMaxPositionMs), currentPosMs);
        int seekBackCount = Volatile.Read(ref _activePlaybackSeekBackCount);

        var effectiveEndReason = detailedReason;
        if (effectiveEndReason is not (PlayEndReason.AppExit or PlayEndReason.Error or PlayEndReason.NaturalEnd)
            && _activePlaybackPausedSinceTick > 0
            && (Environment.TickCount64 - _activePlaybackPausedSinceTick) > LongPauseThresholdMs)
        {
            effectiveEndReason = PlayEndReason.LongPause;
        }

        long startedAtUnixMs = _activePlaybackStartedAtUnixMs;
        long endedAtUnixMs = 0;
        if (startedAtUnixMs > 0)
        {
            long candidateEnd = effectiveEndReason == PlayEndReason.LongPause && _activePlaybackLastActiveUnixMs > 0
                ? _activePlaybackLastActiveUnixMs
                : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            endedAtUnixMs = Math.Max(startedAtUnixMs, candidateEnd);
        }

        long playedMs = _activePlaybackAccumulatedMs;
        var playedDuration = TimeSpan.FromMilliseconds(playedMs);
        var totalDuration = _activePlaybackTotalDuration;
        long durationMs = totalDuration > TimeSpan.Zero ? (long)totalDuration.TotalMilliseconds : 0L;

        var completedSession = new PlaybackSessionCompletedInfo(
            SessionToken: _activePlaybackSessionToken,
            OwnerId: _activePlaybackOwnerId,
            Track: activeTrack,
            StartedAtUnixMs: startedAtUnixMs,
            EndedAtUnixMs: endedAtUnixMs,
            LocalOffsetMinutes: _activePlaybackLocalOffsetMinutes,
            PlayedMs: playedMs,
            DurationMs: durationMs,
            MaxPositionMs: maxPositionMs,
            SeekBackCount: seekBackCount,
            StartReason: _activePlaybackStartReason,
            EndReason: effectiveEndReason,
            Source: _activePlaybackSource,
            SourceId: _activePlaybackSourceId,
            PlaybackMedium: _activePlaybackMedium,
            IsLiveStream: durationMs == 0) { StylePlay = _activeStylePlay };

        _activePlaybackTrack = null;
        _activePlaybackSessionToken = 0;
        _activePlaybackOwnerId = string.Empty;
        _activeStylePlay = null;
        _activePlaybackEngineSession = 0;
        _activePlaybackAccumulatedMs = 0;
        _activePlaybackPlayingSinceTick = 0;
        _activePlaybackStartedAtUnixMs = 0;
        _activePlaybackLocalOffsetMinutes = 0;
        _activePlaybackLastActiveUnixMs = 0;
        _activePlaybackPausedSinceTick = 0;
        Volatile.Write(ref _activePlaybackMaxPositionMs, 0);
        Volatile.Write(ref _activePlaybackSeekBackCount, 0);
        _activePlaybackTotalDuration = TimeSpan.Zero;

        _lifecycleEvents.Writer.TryWrite(PlaybackLifecycleEvent.Ended(
            new TrackPlaybackEndedInfo(activeTrack, playedDuration, totalDuration, legacyReason),
            completedSession));
    }

    private async Task ProcessLifecycleEventsAsync()
    {
        await foreach (var evt in _lifecycleEvents.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            if (evt.DrainSignal is { } drained)
            {
                drained.TrySetResult();
            }
            else if (evt.IsStarted)
            {
                if (evt.StartedTrack is { } started)
                {
                    RaiseTrackPlaybackStartedSafe(started);
                    RaisePlaybackSessionStartedSafe(evt.StartedSession);
                }
            }
            else
            {
                RaiseTrackPlaybackEndedSafe(evt.EndedInfo);
                RaisePlaybackSessionCompletedSafe(evt.CompletedSession);
            }
        }
    }

    private void RaiseTrackPlaybackStartedSafe(TrackInfo track)
    {
        var handler = OnTrackPlaybackStarted;
        if (handler is null) return;

        try
        {
            handler(track);
        }
        catch (Exception ex)
        {
            Log.Warn($"[PlaybackEngine] OnTrackPlaybackStarted subscriber error: {ex.Message}");
        }
    }

    private void RaisePlaybackSessionStartedSafe(PlaybackSessionStartedInfo info)
    {
        var handler = OnPlaybackSessionStarted;
        if (handler is null) return;

        try
        {
            handler(info);
        }
        catch (Exception ex)
        {
            Log.Warn($"[PlaybackEngine] OnPlaybackSessionStarted subscriber error: {ex.Message}");
        }
    }

    private void RaisePlaybackSessionCompletedSafe(PlaybackSessionCompletedInfo info)
    {
        var handler = OnPlaybackSessionCompleted;
        if (handler is null) return;

        try
        {
            handler(info);
        }
        catch (Exception ex)
        {
            Log.Warn($"[PlaybackEngine] OnPlaybackSessionCompleted subscriber error: {ex.Message}");
        }
    }

    private void RaiseTrackPlaybackEndedSafe(TrackPlaybackEndedInfo info)
    {
        var handler = OnTrackPlaybackEnded;
        if (handler is null) return;

        try
        {
            handler(info);
        }
        catch (Exception ex)
        {
            Log.Warn($"[PlaybackEngine] OnTrackPlaybackEnded subscriber error: {ex.Message}");
        }
    }

    private void RaiseDetailedPlaybackStateIfChanged(PlaybackState effectiveState)
    {
        int next = (int)effectiveState;
        if (Interlocked.Exchange(ref _lastDetailedPlaybackState, next) != next)
            OnDetailedPlaybackStateChanged?.Invoke(effectiveState);
    }

    private void RaiseStateChangedOnUI()
    {
        var liveState = _player.State;
        OnPropertyChanged(nameof(IsPlaying));
        OnPropertyChanged(nameof(IsPaused));
        OnPropertyChanged(nameof(IsLoading));
        OnPropertyChanged(nameof(TotalDuration));
        OnPlaybackStateChanged?.Invoke(liveState == PlaybackState.Playing, liveState == PlaybackState.Paused);
        OnLoadingStateChanged?.Invoke(IsLoading);

        RaiseDetailedPlaybackStateIfChanged(EffectivePlaybackState);
    }

    private static void RaiseOnUI(Action action)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(action);
    }

    public static Task ReinitializeWithProfileAsync(InternetProfile profile)
    {
        NetworkManager.ApplyGlobalProfile(profile);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Extracts <see cref="Exceptions.CdnUnavailableException"/> from any level of the exception chain.
    /// </summary>
    private static Exceptions.CdnUnavailableException? TryExtractCdnException(Exception ex)
    {
        var current = ex;
        while (current is not null)
        {
            if (current is Exceptions.CdnUnavailableException cdn)
                return cdn;
            current = current.InnerException;
        }
        return null;
    }

    #endregion
}
