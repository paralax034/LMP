using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;

namespace LMP.UI.ViewModels;

/// <summary>
/// Unified architectural foundation for all music track display screens.
/// Eliminates duplication of player reactivity, loading, SIMD filtering,
/// navigation transitions, and item reordering.
/// </summary>
public abstract partial class TrackListBaseViewModel : ViewModelBase, IFilterable
{
    protected readonly LibraryService LibService;
    protected readonly DownloadService Downloads;
    protected readonly PlaybackController PlayerControl;
    protected readonly TrackViewModelFactory VmFactory;

    protected readonly VirtualTrackList _items;
    private CancellationTokenSource? _filterDebounceCts;
    private CancellationTokenSource? _loadCts;
    private const int FilterDebounceMs = 250;
    private int _consecutiveEmptyLoads;

    private bool _isDataLoading = true;
    private bool _suppressFilterQueryChange;
    private volatile bool _isBaseDisposed;

    public IVirtualTrackList Items => _items;

    /// <summary>
    /// The player's currently active track for direct view access without ViewModel materialization.
    /// </summary>
    public TrackInfo? CurrentPlayingTrack => PlayerControl.CurrentTrack;

    [ObservableProperty] public partial bool IsPlaybackActive { get; protected set; }
    [ObservableProperty] public partial double VolumeOverdriveFactor { get; protected set; } = 1.0;
    [ObservableProperty] public partial double TopGlowAttenuation { get; set; } = 1.0;

    protected bool IsEffectivelySuspended => IsSuspended || CurrentSuspendLevel != SuspendLevel.None;

    public bool IsLoading
    {
        get => _isDataLoading;
        protected set
        {
            if (_isDataLoading == value) return;
            _isDataLoading = value;
            OnPropertyChanged(nameof(IsLoading));
            OnPropertyChanged(nameof(CanReorderItems));
            LoadMoreCommand.NotifyCanExecuteChanged();
        }
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadMoreCommand))]
    public partial bool IsLoadingMore { get; protected set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadMoreCommand))]
    public partial bool IsFetchingFromNetwork { get; protected set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadMoreCommand))]
    public partial bool HasMoreItems { get; protected set; }

    [ObservableProperty] public partial bool ReachedEnd { get; protected set; }

    [ObservableProperty] public partial string FilterQuery { get; set; } = string.Empty;

    string IFilterable.FilterQuery
    {
        get => FilterQuery;
        set => FilterQuery = value;
    }

    public int TotalCount => _items.TotalCount;
    public int FilteredCount => _items.FilteredCount;
    public bool IsFilterEmpty => _items.FilteredCount == 0 && _items.TotalCount > 0;
    public bool CanReorder => string.IsNullOrWhiteSpace(FilterQuery);
    public virtual bool CanReorderItems => CanReorder && !IsLoading && TotalCount > 1;

    public IAsyncRelayCommand<(int oldIndex, int newIndex)> MoveItemCommand { get; }
    public IAsyncRelayCommand LoadMoreCommand { get; }

    protected override bool HandlesAccountChanges => true;

    protected TrackListBaseViewModel(
        DownloadService downloads,
        TrackViewModelFactory vmFactory,
        PlaybackController? playerControl = null)
    {
        Downloads = downloads;
        VmFactory = vmFactory;
        PlayerControl = playerControl ?? AppEntry.Services.GetRequiredService<PlaybackController>();
        LibService = AppEntry.Services.GetRequiredService<LibraryService>();

        _items = new VirtualTrackList(vmFactory, OnPlay)
        {
            StartRadioAction = (track, intent, filter) => _ = RequestRadioAsync(track, intent, filter)
        };
        _items.FilterMembershipChanged += NotifyFilterProperties;

        MoveItemCommand =
            new AsyncRelayCommand<(int oldIndex, int newIndex)>(tuple => MoveItemAsync(tuple.oldIndex, tuple.newIndex));
        LoadMoreCommand = new AsyncRelayCommand(LoadNextBatchAsync,
            () => !IsLoadingMore && !IsLoading && !IsFetchingFromNetwork && HasMoreItems);

        PlayerControl.CurrentTrackChanged += HandleTrackChanged;
        PlayerControl.IsPlayingChanged += HandlePlaybackStateChanged;
        PlayerControl.ForceSyncTriggered += HandleForceSyncTriggered;
        PlayerControl.VolumeOverdriveChanged += HandleVolumeOverdriveChanged;

        SyncBackdropPlaybackState();

        Downloads.OnProgress += HandleDownloadProgress;
        Downloads.OnCompleted += HandleDownloadCompleted;

        AudioSourceFactory.OnFormatCached += HandleFormatCached;
    }

    public override Task OnNavigatedToAsync()
    {
        SyncBackdropPlaybackState();
        return base.OnNavigatedToAsync();
    }

    protected override void OnResume(SuspendLevel previousLevel)
    {
        SyncBackdropPlaybackState();
        base.OnResume(previousLevel);
    }

    private void SyncBackdropPlaybackState()
    {
        IsPlaybackActive = PlayerControl.IsPlaying;
        VolumeOverdriveFactor = PlayerControl.VolumeOverdriveFactor;
    }

    private void CancelFilterDebounce()
    {
        _filterDebounceCts?.Cancel();
        _filterDebounceCts?.Dispose();
        _filterDebounceCts = null;
    }

    private void ApplyFilterCore(string query)
    {
        _items.ApplyFilter(query);
        NotifyFilterProperties();
    }

    private void NotifyFilterProperties()
    {
        OnPropertyChanged(nameof(FilteredCount));
        OnPropertyChanged(nameof(IsFilterEmpty));
        OnPropertyChanged(nameof(CanReorderItems));
        OnFilterApplied();
    }

    protected void ClearFilterSilent()
    {
        CancelFilterDebounce();
        if (string.IsNullOrEmpty(FilterQuery))
            return;

        _suppressFilterQueryChange = true;
        try
        {
            FilterQuery = string.Empty;
        }
        finally
        {
            _suppressFilterQueryChange = false;
        }

        OnPropertyChanged(nameof(CanReorder));
        OnPropertyChanged(nameof(CanReorderItems));
    }

    protected void FlushPendingFilter()
    {
        if (_filterDebounceCts == null)
            return;

        CancelFilterDebounce();
        ApplyFilterCore(FilterQuery);
    }

    partial void OnFilterQueryChanged(string value)
    {
        if (_suppressFilterQueryChange)
            return;

        OnPropertyChanged(nameof(CanReorder));
        OnPropertyChanged(nameof(CanReorderItems));

        CancelFilterDebounce();

        if (string.IsNullOrWhiteSpace(value))
        {
            if (Dispatcher.UIThread.CheckAccess())
                ApplyFilterCore(string.Empty);
            else
                PostToUiIfAlive(() => ApplyFilterCore(string.Empty));
            return;
        }

        var cts = new CancellationTokenSource();
        _filterDebounceCts = cts;

        _ = DebounceFilterAsync(value, cts);
    }

    private async Task DebounceFilterAsync(string query, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        if (!await ct.DelayNoThrowAsync(FilterDebounceMs, continueOnCapturedContext: false))
            return;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (ct.IsCancellationRequested || _isBaseDisposed) return;

            if (ReferenceEquals(_filterDebounceCts, cts))
            {
                _filterDebounceCts = null;
                cts.Dispose();
            }

            ApplyFilterCore(query);
        }, DispatcherPriority.Background);
    }

    protected virtual void OnFilterApplied()
    {
    }

    public async Task MoveItemAsync(int oldVisualIndex, int newVisualIndex)
    {
        if (!CanReorder || oldVisualIndex == newVisualIndex)
            return;

        int count = _items.FilteredCount;
        if (oldVisualIndex < 0 || oldVisualIndex >= count || newVisualIndex < 0 || newVisualIndex >= count)
            return;

        _items.MoveTrack(oldVisualIndex, newVisualIndex);

        try
        {
            await SaveMoveAsync(oldVisualIndex, newVisualIndex, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error($"[TrackListBase] Save move failed: {ex.Message}");
            await Dispatcher.UIThread.InvokeAsync(() => _items.MoveTrack(newVisualIndex, oldVisualIndex));
        }
    }

    protected virtual Task SaveMoveAsync(int fromVisualIndex, int toVisualIndex, CancellationToken ct) =>
        Task.CompletedTask;

    protected abstract void OnPlay(TrackInfo track);

    protected virtual Task<List<TrackInfo>> FetchMoreFromNetworkAsync(CancellationToken ct) =>
        Task.FromResult(new List<TrackInfo>());

    private async Task LoadNextBatchAsync()
    {
        if (IsLoadingMore || IsFetchingFromNetwork || !HasMoreItems) return;

        IsLoadingMore = true;
        IsFetchingFromNetwork = true;
        int countBefore = TotalCount;

        try
        {
            var token = _loadCts?.Token ?? CancellationToken.None;
            var newTracks = await FetchMoreFromNetworkAsync(token);

            if (token.IsCancellationRequested) return;

            if (newTracks is { Count: > 0 })
            {
                _items.AppendTracks(newTracks);
                NotifyCountProperties();

                if (TotalCount == countBefore)
                    _consecutiveEmptyLoads++;
                else
                    _consecutiveEmptyLoads = 0;

                if (_consecutiveEmptyLoads >= 5)
                    SetCanFetchMore(false);
            }
            else
            {
                SetCanFetchMore(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Error($"[TrackListBase] Batch load failure: {ex.Message}");
            SetCanFetchMore(false);
        }
        finally
        {
            IsLoadingMore = false;
            IsFetchingFromNetwork = false;
            UpdatePaginationState();
        }
    }

    protected void SetCanFetchMore(bool value)
    {
        HasMoreItems = value;
        UpdatePaginationState();
        LoadMoreCommand.NotifyCanExecuteChanged();
    }

    protected void UpdatePaginationState()
    {
        ReachedEnd = !HasMoreItems && TotalCount > 0;
    }

    protected void CancelLoading()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        IsLoadingMore = false;
        IsFetchingFromNetwork = false;
    }

    protected virtual async Task InitializeItemsAsync(IEnumerable<TrackInfo> tracks, bool canFetchMore = true)
    {
        CancelLoading();
        _loadCts = new CancellationTokenSource();
        _consecutiveEmptyLoads = 0;
        SetTracks(tracks);
        SetCanFetchMore(canFetchMore); // ReachedEnd depends on the replacement track count.
        await Task.CompletedTask;
    }

    protected virtual void ClearItems()
    {
        CancelLoading();
        _items.Clear();
        _isDataLoading = false;
        SetCanFetchMore(false);
        NotifyCountProperties();
    }

    protected Task RequestRadioAsync(TrackInfo track, PlaybackController.RadioIntent intent, Core.Youtube.Music.YtmFilterToken? initialFilter = null) =>
        PlayerControl.StartRadioAsync(track, intent, initialFilter);

    public List<TrackInfo> GetItemsSnapshot() => _items.GetMasterTracks();

    /// <summary>
    /// Returns a snapshot of only the filtered (displayed on screen) tracks.
    /// </summary>
    public List<TrackInfo> GetFilteredItemsSnapshot()
    {
        int count = _items.FilteredCount;
        var list = new List<TrackInfo>(count);
        for (int i = 0; i < count; i++)
        {
            var track = _items.GetTrackAt(i);
            if (track != null) list.Add(track);
        }

        return list;
    }

    /// <summary>
    /// Builds a playback queue starting with visible filtered tracks in display order
    /// followed by remaining tracks without duplicates, returning the protected prefix length.
    /// </summary>
    protected (List<TrackInfo> Tracks, int PreservePrefixCount) BuildPlaybackQueueForClick(TrackInfo clickedTrack)
    {
        FlushPendingFilter();

        var allTracks = GetItemsSnapshot();
        if (string.IsNullOrWhiteSpace(FilterQuery))
            return (allTracks, 0);

        var visibleTracks = GetFilteredItemsSnapshot();
        if (visibleTracks.Count == 0 || PlaybackEngine.FindTrackIndexById(visibleTracks, clickedTrack.Id) < 0)
            return (allTracks, 0);

        var prioritized = PlaybackEngine.BuildFilteredPriorityQueue(visibleTracks, allTracks, out int prefixCount);
        return (prioritized, prefixCount);
    }

    protected static Color? ResolvePlaylistAccentColor(bool isLikedPlaylist, string? colorHex)
    {
        if (isLikedPlaylist)
            return ThemeManagerService.GetThemeColor("Accent");

        return !string.IsNullOrWhiteSpace(colorHex) && Color.TryParse(colorHex, out var parsed)
            ? parsed
            : null;
    }

    public List<string> GetLoadedItemsIds()
    {
        var list = new List<string>(TotalCount);
        for (int i = 0; i < TotalCount; i++)
        {
            var track = _items.GetMasterTrackAt(i);
            if (track != null) list.Add(track.Id);
        }

        return list;
    }

    protected void SetTracks(IEnumerable<TrackInfo> tracks, IReadOnlyList<string>? explicitOrder = null,
            bool preserveSelection = false)
    {
        CancelFilterDebounce();
        string? activeFilter = string.IsNullOrWhiteSpace(FilterQuery) ? null : FilterQuery;
        _items.SetTracks(tracks, explicitOrder, preserveSelection, activeFilter);

        _items.UpdatePlaybackState(PlayerControl.CurrentTrack, PlayerControl.IsPlaying);
        _isDataLoading = false;

        NotifyCountProperties();
    }

    protected bool RemoveTrackLocally(string trackId)
    {
        bool ok = _items.RemoveTrack(trackId);
        if (ok)
        {
            NotifyCountProperties();
        }

        return ok;
    }

    protected (int RemovedCount, TimeSpan RemovedDuration) RemoveTracksLocally(IReadOnlyList<TrackInfo> targets)
    {
        if (targets.Count == 0)
            return (0, TimeSpan.Zero);

        var ids = new List<string>(targets.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            var id = targets[i]?.Id;
            if (!string.IsNullOrEmpty(id))
                ids.Add(id);
        }

        if (ids.Count == 0)
            return (0, TimeSpan.Zero);

        int removedCount = _items.RemoveTracks(ids, out var removedDuration);
        if (removedCount > 0)
        {
            NotifyCountProperties();
        }

        return (removedCount, removedDuration);
    }

    protected async Task HydrateCacheStatusAsync(CancellationToken ct = default)
    {
        if (TotalCount == 0) return;

        try
        {
            var tracks = GetItemsSnapshot();
            if (tracks.Count == 0) return;

            await Task.Run(() => AudioSourceFactory.GlobalCache.HydrateCacheStatus(tracks), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warn($"[TrackListBase] Cache hydration error: {ex.Message}");
        }
    }

    private void NotifyCountProperties()
    {
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(FilteredCount));
        OnPropertyChanged(nameof(IsFilterEmpty));
        OnPropertyChanged(nameof(CanReorderItems));
        OnPropertyChanged(nameof(IsLoading));
    }

    protected override void OnAccountChanged()
    {
        base.OnAccountChanged();
        _items.Clear();
        _isDataLoading = true;
        NotifyCountProperties();
    }

    protected void PostToUiIfAlive(Action action) =>
        PostToUiIfAlive(action, DispatcherPriority.Normal);

    protected void PostToUiIfAlive(Action action, DispatcherPriority priority)
    {
        if (_isBaseDisposed) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!_isBaseDisposed)
                action();
        }, priority);
    }

    protected void RunOnUiIfAlive(Action action)
    {
        if (_isBaseDisposed) return;

        if (Dispatcher.UIThread.CheckAccess())
            action();
        else
            PostToUiIfAlive(action);
    }

    protected virtual void OnPlayerForceSynced()
    {
    }

    private void HandleTrackChanged(TrackInfo? track)
    {
        if (_isBaseDisposed || _items.TotalCount == 0) return;

        if (Dispatcher.UIThread.CheckAccess())
            _items.UpdatePlaybackState(track, PlayerControl.IsPlaying);
        else
            PostToUiIfAlive(() => _items.UpdatePlaybackState(track, PlayerControl.IsPlaying));
    }

    private void HandlePlaybackStateChanged(bool isPlaying)
    {
        if (_isBaseDisposed) return;

        if (Dispatcher.UIThread.CheckAccess())
        {
            IsPlaybackActive = isPlaying;
            if (_items.TotalCount > 0)
                _items.UpdatePlaybackState(PlayerControl.CurrentTrack, isPlaying);
        }
        else
        {
            PostToUiIfAlive(() =>
            {
                IsPlaybackActive = isPlaying;
                if (_items.TotalCount > 0)
                    _items.UpdatePlaybackState(PlayerControl.CurrentTrack, isPlaying);
            });
        }
    }

    private void HandleVolumeOverdriveChanged(double factor)
    {
        if (_isBaseDisposed) return;

        if (Dispatcher.UIThread.CheckAccess())
            VolumeOverdriveFactor = factor;
        else
            PostToUiIfAlive(() => VolumeOverdriveFactor = factor);
    }

    private void HandleForceSyncTriggered()
    {
        if (_isBaseDisposed) return;

        if (Dispatcher.UIThread.CheckAccess())
            ApplyForceSyncOnUi();
        else
            PostToUiIfAlive(ApplyForceSyncOnUi);
    }

    private void ApplyForceSyncOnUi()
    {
        SyncBackdropPlaybackState();
        if (_items.TotalCount > 0)
            _items.UpdatePlaybackState(PlayerControl.CurrentTrack, PlayerControl.IsPlaying);
        OnPlayerForceSynced();
    }

    private void HandleDownloadProgress(string id, float progress)
    {
        if (_isBaseDisposed || IsEffectivelySuspended || _items.TotalCount == 0) return;

        if (Dispatcher.UIThread.CheckAccess())
            _items.UpdateDownloadProgress(id, progress);
        else
            PostToUiIfAlive(() => _items.UpdateDownloadProgress(id, progress));
    }

    private void HandleDownloadCompleted(string id, bool ok, string? path)
    {
        if (_isBaseDisposed || _items.TotalCount == 0) return;

        if (Dispatcher.UIThread.CheckAccess())
            _items.UpdateDownloadCompleted(id, ok, path);
        else
            PostToUiIfAlive(() => _items.UpdateDownloadCompleted(id, ok, path));
    }

    private void HandleFormatCached(string trackId, AudioFormat format, int bitrate, bool isExport)
    {
        if (_isBaseDisposed || _items.TotalCount == 0) return;

        if (Dispatcher.UIThread.CheckAccess())
            _items.UpdateCacheStatus(trackId, format, bitrate);
        else
            PostToUiIfAlive(() => _items.UpdateCacheStatus(trackId, format, bitrate));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_isBaseDisposed)
        {
            _isBaseDisposed = true;

            CancelLoading();
            CancelFilterDebounce();

            PlayerControl.CurrentTrackChanged -= HandleTrackChanged;
            PlayerControl.IsPlayingChanged -= HandlePlaybackStateChanged;
            PlayerControl.ForceSyncTriggered -= HandleForceSyncTriggered;
            PlayerControl.VolumeOverdriveChanged -= HandleVolumeOverdriveChanged;

            Downloads.OnProgress -= HandleDownloadProgress;
            Downloads.OnCompleted -= HandleDownloadCompleted;

            AudioSourceFactory.OnFormatCached -= HandleFormatCached;

            _items.FilterMembershipChanged -= NotifyFilterProperties;
            _items.Dispose();
        }

        base.Dispose(disposing);
    }
}
