using System.ComponentModel;
using System.Threading.Channels;

namespace LMP.Core.Integrations.MediaTransport;

/// <summary>
/// Event-driven coordinator bridging <see cref="PlaybackController"/> and <see cref="ImageCacheService"/>
/// with <see cref="ISystemMediaTransport"/> without background polling timers or bitmap decoding.
/// </summary>
public sealed class MediaTransportCoordinator : IDisposable
{
    private const int CoverDebounceMs = 100;
    private const long TimelineSyncIntervalMs = 5_000;
    private static readonly TimeSpan SeekStep = TimeSpan.FromSeconds(10);

    private enum TransportWorkKind : byte
    {
        State,
        Capabilities,
        Timeline,
        Metadata,
        Clear
    }

    private readonly record struct TransportWorkItem(
        TransportWorkKind Kind,
        long Generation,
        PlaybackState State = default,
        MediaTransportCapabilities Capabilities = default,
        MediaTransportTimeline Timeline = default,
        MediaTransportMetadata Metadata = default,
        string? CoverUrl = null,
        string? CoverFilePath = null);

    private readonly ISystemMediaTransport _transport;
    private readonly PlaybackController _playerControl;
    private readonly ImageCacheService _imageCache;
    private readonly Lock _coverLock = new();
    private readonly Lock _publishLock = new();
    private readonly Channel<TransportWorkItem> _workQueue;
    private readonly Task _workLoopTask;

    private readonly LibraryService? _library;

    private TrackInfo? _observedTrack;
    private CancellationTokenSource? _coverCts;
    private long _trackGeneration;
    private nint _windowHandle;
    private volatile bool _enabled = true;
    private volatile bool _subscribed;
    private bool _hasLastCapabilities;
    private MediaTransportCapabilities _lastCapabilities;
    private PlaybackState? _lastPublishedState;
    private bool _hasLastTimeline;
    private MediaTransportTimeline _lastTimeline;
    private long _lastTimelineSyncTick;
    private bool _hasLastMetadata;
    private MediaTransportMetadata _lastPublishedMetadata;
    private string? _lastPublishedCoverUrl;
    private int _disposed;

    public MediaTransportCoordinator(
        ISystemMediaTransport transport,
        PlaybackController playerControl,
        ImageCacheService imageCache,
        LibraryService? library = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(playerControl);
        ArgumentNullException.ThrowIfNull(imageCache);

        _transport = transport;
        _playerControl = playerControl;
        _imageCache = imageCache;
        _library = library;

        _workQueue = Channel.CreateUnbounded<TransportWorkItem>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        _workLoopTask = Task.Run(ProcessTransportWorkAsync);

        if (_library != null)
        {
            _enabled = _library.Settings.SystemMediaTransportEnabled;
            if (!_library.IsInitialized)
                _library.OnInitialized += HandleLibraryInitialized;
        }
    }

    private void HandleLibraryInitialized()
    {
        if (_library != null)
            SetEnabled(_library.Settings.SystemMediaTransportEnabled);
    }

    /// <summary>
    /// Enables or disables OS media transport integration on the fly without restarting the application.
    /// </summary>
    public void SetEnabled(bool enabled)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_transport.IsSupported)
            return;

        lock (_publishLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _enabled == enabled)
                return;

            _enabled = enabled;
            if (!enabled)
            {
                DetachTransportCoreLocked();
                Log.Info("[MediaTransport] Disabled by user setting");
            }
            else if (_windowHandle != 0)
            {
                _transport.AttachWindow(_windowHandle);
                EnsureSubscribedLocked();
                SyncAllLocked();
                Log.Info("[MediaTransport] Enabled by user setting");
            }
        }
    }

    /// <summary>
    /// Attaches the top-level window handle and starts event-driven synchronization when supported.
    /// </summary>
    public void AttachWindow(nint windowHandle)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_transport.IsSupported || windowHandle == 0)
            return;

        lock (_publishLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            _windowHandle = windowHandle;
            if (!_enabled)
                return;

            _transport.AttachWindow(windowHandle);
            EnsureSubscribedLocked();
            SyncAllLocked();
        }
    }

    /// <summary>
    /// Detaches from the window handle before HWND teardown and stops synchronization.
    /// </summary>
    public void DetachWindow()
    {
        if (!_transport.IsSupported)
            return;

        lock (_publishLock)
        {
            _windowHandle = 0;
            DetachTransportCoreLocked();
        }
    }

    private void DetachTransportCoreLocked()
    {
        Interlocked.Increment(ref _trackGeneration);
        UnsubscribeLocked();
        CancelPendingCover();
        ClearTransportLocked();
        _transport.DetachWindow();
    }

    private void EnsureSubscribedLocked()
    {
        if (_subscribed || !_transport.IsSupported)
            return;

        _subscribed = true;
        _transport.CommandReceived += HandleTransportCommand;
        _playerControl.CurrentTrackChanged += HandleCurrentTrackChanged;
        _playerControl.PlaybackStateChanged += HandlePlaybackStateChanged;
        _playerControl.CanNavigateChanged += HandleCapabilitiesChanged;
        _playerControl.SeekCompleted += HandleSeekCompleted;
        _playerControl.PositionChanged += HandlePositionChanged;
    }

    private void UnsubscribeLocked()
    {
        if (!_subscribed)
            return;

        _subscribed = false;
        _hasLastCapabilities = false;
        _lastPublishedState = null;
        _hasLastTimeline = false;
        _hasLastMetadata = false;
        _lastPublishedMetadata = default;
        _lastPublishedCoverUrl = null;

        _transport.CommandReceived -= HandleTransportCommand;
        _playerControl.CurrentTrackChanged -= HandleCurrentTrackChanged;
        _playerControl.PlaybackStateChanged -= HandlePlaybackStateChanged;
        _playerControl.CanNavigateChanged -= HandleCapabilitiesChanged;
        _playerControl.SeekCompleted -= HandleSeekCompleted;
        _playerControl.PositionChanged -= HandlePositionChanged;

        AttachObservedTrackLocked(null);
    }

    private void SyncAllLocked()
    {
        var track = _playerControl.CurrentTrack;
        AttachObservedTrackLocked(track);
        PublishCapabilitiesLocked(track);
        PublishTrackMetadataLocked(track);
        PublishStateAndTimelineLocked(_playerControl.PlaybackState);
    }

    private void HandleCurrentTrackChanged(TrackInfo? track)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_publishLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_subscribed)
                return;

            bool metadataAlreadyPublished = track != null
                && _hasLastMetadata
                && string.Equals(_lastPublishedMetadata.TrackId, track.Id, StringComparison.Ordinal)
                && string.Equals(_lastPublishedMetadata.Title, track.Title ?? string.Empty, StringComparison.Ordinal)
                && string.Equals(_lastPublishedMetadata.Artist, track.Author ?? string.Empty, StringComparison.Ordinal)
                && string.Equals(_lastPublishedCoverUrl, track.ThumbnailUrl, StringComparison.Ordinal);

            AttachObservedTrackLocked(track);

            if (!metadataAlreadyPublished)
            {
                _hasLastTimeline = false;
                PublishTrackMetadataLocked(track);
            }

            PublishCapabilitiesLocked(track);
            if (track != null)
                PublishTimelineIfChangedLocked(new MediaTransportTimeline(TimeSpan.Zero, track.Duration));
        }
    }

    private void HandlePlaybackStateChanged(PlaybackState state)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_publishLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_subscribed)
                return;

            var currentTrack = _playerControl.CurrentTrack;
            if (!string.Equals(currentTrack?.Id, _observedTrack?.Id, StringComparison.Ordinal))
            {
                _hasLastTimeline = false;
                AttachObservedTrackLocked(currentTrack);
                PublishTrackMetadataLocked(currentTrack);
            }

            PublishCapabilitiesLocked(currentTrack);
            PublishStateAndTimelineLocked(state);
        }
    }

    private void HandleCapabilitiesChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_publishLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_subscribed)
                return;

            PublishCapabilitiesLocked(_playerControl.CurrentTrack);
        }
    }

    private void HandleSeekCompleted(TimeSpan position)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_publishLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_subscribed || _playerControl.CurrentTrack == null)
                return;

            PublishTimelineIfChangedLocked(new MediaTransportTimeline(position, _playerControl.TotalDuration));
        }
    }

    private void HandlePositionChanged(TimeSpan position)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        long now = Environment.TickCount64;
        if (now - Volatile.Read(ref _lastTimelineSyncTick) < TimelineSyncIntervalMs)
            return;

        lock (_publishLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_subscribed)
                return;

            if (_playerControl.CurrentTrack == null || _playerControl.PlaybackState != PlaybackState.Playing)
                return;

            if (now - _lastTimelineSyncTick < TimelineSyncIntervalMs)
                return;

            PublishTimelineIfChangedLocked(new MediaTransportTimeline(position, _playerControl.TotalDuration));
        }
    }

    private void AttachObservedTrackLocked(TrackInfo? track)
    {
        if (ReferenceEquals(_observedTrack, track))
            return;

        _observedTrack?.PropertyChanged -= HandleObservedTrackPropertyChanged;

        _observedTrack = track;

        track?.PropertyChanged += HandleObservedTrackPropertyChanged;
    }

    private void HandleObservedTrackPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0 || sender is not TrackInfo track)
            return;

        if (e.PropertyName is not (nameof(TrackInfo.Title) or nameof(TrackInfo.Author) or nameof(TrackInfo.ThumbnailUrl)))
            return;

        lock (_publishLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_subscribed || !ReferenceEquals(track, _observedTrack))
                return;

            PublishTrackMetadataLocked(track);
        }
    }

    private void PublishCapabilitiesLocked(TrackInfo? track)
    {
        bool hasTrack = track != null;
        bool canSeek = hasTrack
            && _playerControl.HasSeekableDuration
            && _playerControl.PlaybackState is PlaybackState.Playing or PlaybackState.Paused or PlaybackState.Buffering;

        var caps = new MediaTransportCapabilities(
            CanPlay: hasTrack,
            CanPause: hasTrack,
            CanStop: hasTrack,
            CanGoNext: hasTrack && _playerControl.CanGoNext,
            CanGoPrevious: hasTrack && _playerControl.CanGoPrevious,
            CanSeek: canSeek);

        if (_hasLastCapabilities && _lastCapabilities == caps)
            return;

        _lastCapabilities = caps;
        _hasLastCapabilities = true;
        // Capabilities and State are deduplicated by _lastCapabilities/_lastPublishedState before enqueueing;
        // never drop them on _trackGeneration bumps so SMTC never freezes on stale controls or playback status.
        _workQueue.Writer.TryWrite(new TransportWorkItem(
            TransportWorkKind.Capabilities,
            Generation: -1,
            Capabilities: caps));
    }

    private void PublishStateAndTimelineLocked(PlaybackState state)
    {
        bool stateChanged = _lastPublishedState != state;
        if (stateChanged)
        {
            _lastPublishedState = state;
            _workQueue.Writer.TryWrite(new TransportWorkItem(
                TransportWorkKind.State,
                Generation: -1,
                State: state));
        }

        if (_playerControl.CurrentTrack != null
            && state is PlaybackState.Playing or PlaybackState.Paused or PlaybackState.Stopped
                or PlaybackState.Loading or PlaybackState.Buffering)
        {
            TimeSpan position = state is PlaybackState.Loading
                ? TimeSpan.Zero
                : _playerControl.CurrentPosition;

            var timeline = new MediaTransportTimeline(
                position,
                _playerControl.TotalDuration);

            if (stateChanged || !_hasLastTimeline || _lastTimeline != timeline)
                PublishTimelineIfChangedLocked(timeline);
        }
    }

    private void PublishTimelineIfChangedLocked(in MediaTransportTimeline timeline)
    {
        if (_hasLastTimeline && _lastTimeline == timeline)
            return;

        _lastTimeline = timeline;
        _hasLastTimeline = true;
        Volatile.Write(ref _lastTimelineSyncTick, Environment.TickCount64);
        _workQueue.Writer.TryWrite(new TransportWorkItem(
            TransportWorkKind.Timeline,
            Interlocked.Read(ref _trackGeneration),
            Timeline: timeline));
    }

    private void ClearTransportLocked()
    {
        _transport.Clear();
    }

    private void PublishTrackMetadataLocked(TrackInfo? track)
    {
        long generation = Interlocked.Increment(ref _trackGeneration);
        CancelPendingCover();

        if (track == null)
        {
            _hasLastMetadata = false;
            _lastPublishedMetadata = default;
            _lastPublishedCoverUrl = null;
            _workQueue.Writer.TryWrite(new TransportWorkItem(TransportWorkKind.Clear, -1));
            return;
        }

        var metadata = new MediaTransportMetadata(
            track.Id,
            track.Title ?? string.Empty,
            track.Author ?? string.Empty);

        string? url = track.ThumbnailUrl;
        _lastPublishedMetadata = metadata;
        _lastPublishedCoverUrl = url;
        _hasLastMetadata = true;

        // Enqueue metadata FIFO ahead of Timeline/State; worker checks disk cache off-UI without blocking _comLock.
        _workQueue.Writer.TryWrite(new TransportWorkItem(
            TransportWorkKind.Metadata,
            generation,
            Metadata: metadata,
            CoverUrl: url));
    }

    private void ScheduleDeferredCoverDownload(in MediaTransportMetadata metadata, string url, long generation)
    {
        var cts = new CancellationTokenSource();
        lock (_coverLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || Interlocked.Read(ref _trackGeneration) != generation)
            {
                cts.Dispose();
                return;
            }
            _coverCts = cts;
        }

        var capturedMetadata = metadata;
        _ = Task.Run(() => ResolveCoverAndPublishAsync(capturedMetadata, url, generation, cts));
    }

    private async Task ResolveCoverAndPublishAsync(
        MediaTransportMetadata metadata,
        string url,
        long generation,
        CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested || Interlocked.Read(ref _trackGeneration) != generation)
                return;

            if (!await ct.DelayNoThrowAsync(CoverDebounceMs, continueOnCapturedContext: false).ConfigureAwait(false))
                return;

            if (Volatile.Read(ref _disposed) != 0 || Interlocked.Read(ref _trackGeneration) != generation)
                return;

            string? coverPath = await _imageCache.EnsureCoverDiskPathAsync(url, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(coverPath) && !ct.IsCancellationRequested && Interlocked.Read(ref _trackGeneration) == generation)
            {
                _workQueue.Writer.TryWrite(new TransportWorkItem(
                    TransportWorkKind.Metadata,
                    generation,
                    Metadata: metadata,
                    CoverFilePath: coverPath));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Debug($"[MediaTransport] Cover update skipped: {ex.Message}");
        }
        finally
        {
            lock (_coverLock)
            {
                if (ReferenceEquals(_coverCts, cts))
                    _coverCts = null;
            }
            cts.Dispose();
        }
    }

    private async Task ProcessTransportWorkAsync()
    {
        await foreach (var item in _workQueue.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            if (Volatile.Read(ref _disposed) != 0)
                break;

            try
            {
                if (item.Kind != TransportWorkKind.Clear && !_subscribed)
                    continue;

                if (item.Generation >= 0 && Interlocked.Read(ref _trackGeneration) != item.Generation)
                    continue;

                switch (item.Kind)
                {
                    case TransportWorkKind.Capabilities:
                        _transport.UpdateCapabilities(item.Capabilities);
                        break;
                    case TransportWorkKind.State:
                        _transport.UpdateState(item.State);
                        break;
                    case TransportWorkKind.Timeline:
                        _transport.UpdateTimeline(item.Timeline);
                        break;
                    case TransportWorkKind.Metadata:
                        string? coverPath = item.CoverFilePath;
                        if (string.IsNullOrEmpty(coverPath) && !string.IsNullOrEmpty(item.CoverUrl))
                        {
                            coverPath = _imageCache.TryGetCachedDiskPath(item.CoverUrl);
                            if (string.IsNullOrEmpty(coverPath))
                                ScheduleDeferredCoverDownload(item.Metadata, item.CoverUrl, item.Generation);
                        }
                        _transport.UpdateMetadata(item.Metadata, coverPath);
                        break;
                    case TransportWorkKind.Clear:
                        _transport.Clear();
                        break;
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"[MediaTransport] Transport work '{item.Kind}' skipped: {ex.Message}");
            }
        }
    }

    private void CancelPendingCover()
    {
        CancellationTokenSource? cts;
        lock (_coverLock)
        {
            cts = _coverCts;
            _coverCts = null;
        }

        if (cts != null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void HandleTransportCommand(MediaTransportCommand command, TimeSpan seekPosition)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        try
        {
            _ = DispatchCommandSafeAsync(command, seekPosition);
        }
        catch (Exception ex)
        {
            Log.Warn($"[MediaTransport] Command dispatch '{command}' failed: {ex.Message}");
        }
    }

    private async Task DispatchCommandSafeAsync(MediaTransportCommand command, TimeSpan seekPosition)
    {
        try
        {
            switch (command)
            {
                case MediaTransportCommand.Play:
                    await _playerControl.PlayAsync().ConfigureAwait(false);
                    break;
                case MediaTransportCommand.Pause:
                    await _playerControl.PauseAsync().ConfigureAwait(false);
                    break;
                case MediaTransportCommand.PlayPause:
                    await _playerControl.PlayPauseAsync().ConfigureAwait(false);
                    break;
                case MediaTransportCommand.Stop:
                    _playerControl.StopPlaybackKeepTrack();
                    break;
                case MediaTransportCommand.Next:
                    await _playerControl.NextAsync().ConfigureAwait(false);
                    break;
                case MediaTransportCommand.Previous:
                    await _playerControl.PreviousAsync().ConfigureAwait(false);
                    break;
                case MediaTransportCommand.FastForward:
                    await _playerControl.SeekRelativeAsync(SeekStep).ConfigureAwait(false);
                    break;
                case MediaTransportCommand.Rewind:
                    await _playerControl.SeekRelativeAsync(-SeekStep).ConfigureAwait(false);
                    break;
                case MediaTransportCommand.Seek:
                    await _playerControl.SeekAsync(seekPosition).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[MediaTransport] Command '{command}' failed: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _library?.OnInitialized -= HandleLibraryInitialized;

        _workQueue.Writer.TryComplete();
        try { _workLoopTask.Wait(millisecondsTimeout: 200); } catch { }

        DetachWindow();
        _transport.Dispose();
    }
}