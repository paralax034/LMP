using LMP.UI.Features.Shared;

namespace LMP.UI.Services;

/// <summary>
/// A factory for creating isolated <see cref="TrackItemViewModel"/> instances.
/// </summary>
public sealed class TrackViewModelFactory
{
    private readonly LibraryService _library;
    private readonly DialogService _dialog;
    private readonly PlaybackController _playerControl;
    private readonly PlaylistService _playlistService;
    private readonly DownloadService _downloads;
    private readonly TrackRegistry _registry;

    public TrackViewModelFactory(
        LibraryService library,
        DialogService dialog,
        PlaybackController playerControl,
        PlaylistService playlistService,
        DownloadService downloads,
        TrackRegistry registry)
    {
        _library = library;
        _dialog = dialog;
        _playerControl = playerControl;
        _playlistService = playlistService;
        _downloads = downloads;
        _registry = registry;
    }

    public TrackInfo GetCanonicalTrack(TrackInfo track) =>
        _registry.RegisterOrUpdate(track);

    internal TrackRegistry.OwnerScope CaptureOwnerProjection() => _registry.CaptureOwnerScope();
    internal bool IsOwnerProjectionCurrent(TrackRegistry.OwnerScope scope) => _registry.IsOwnerScopeCurrent(scope);
    internal event Action? OwnerProjectionChanged
    {
        add { _playerControl?.OwnerProjectionChanged += value; }
        remove { _playerControl?.OwnerProjectionChanged -= value; }
    }

    internal TrackInfo? TryGetSearchProjection(string id, TrackRegistry.OwnerScope scope)
    {
        if (!_registry.IsOwnerScopeCurrent(scope)) return null;
        var canonical = _registry.TryGet(id);
        return _registry.IsOwnerScopeCurrent(scope) ? canonical : null;
    }

    public TrackItemViewModel GetOrCreate(TrackInfo track, Action<TrackInfo>? playAction = null) =>
        CreateVmInstance(track, playAction);

    public TrackItemViewModel CreateForQueue(TrackInfo track, Action<TrackInfo>? playAction = null)
    {
        var vm = CreateVmInstance(track, playAction);
        vm.IsQueueContext = true;
        return vm;
    }

    private TrackItemViewModel CreateVmInstance(TrackInfo track, Action<TrackInfo>? playAction)
    {
        var scope = _registry.CaptureOwnerScope();
        // An existing B projection is authoritative over stale descriptive A queue metadata.
        var existing = track.HasForeignOwnerScope(scope) ? TryGetSearchProjection(track.Id, scope) : null;
        var canonical = existing ?? _registry.TryPublish(track, scope, CancellationToken.None, hasUserContext: false) ?? track;
        return new TrackItemViewModel(
            canonical,
            _playerControl,
            _playlistService,
            _downloads,
            _dialog,
            _library,
            playAction)
        {
            OwnerProjectionScope = scope
        };
    }
}