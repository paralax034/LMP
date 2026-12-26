using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using LMP.UI.Features.Shared;

namespace LMP.UI.ViewModels;

/// <summary>
/// Virtualized list adapter with ViewModel ring pool support
/// and selection state retention by stable track IDs (prevents phantom items).
/// </summary>
public sealed class VirtualTrackList : IVirtualTrackList
{
    private const int MaxActiveVms = 192;
    private const int EvictionKeepRadius = 64;

    private readonly CompactTrackIndex _index = new();
    private readonly TrackViewModelFactory _vmFactory;
    private readonly Action<TrackInfo>? _onPlay;
    private TrackRegistry.OwnerScope _ownerProjection;
    private readonly List<int> _evictionBuffer = new(MaxActiveVms);

    private int[] _filteredIndices = [];
    private int _filteredCount;

    private readonly Dictionary<int, TrackItemViewModel> _activeVms = new(MaxActiveVms);
    private List<(int Key, TrackItemViewModel Vm)>? _remapBuffer;
    private readonly HashSet<TrackItemViewModel> _realizedVms = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<string> _selectedTrackIds = new(StringComparer.Ordinal);

    private string? _currentActiveTrackId;
    private string _currentFilterQuery = string.Empty;
    private bool _currentIsPlaying;
    private bool _suppressSelectionCallback;

    private volatile bool _isDisposed;
    private int _searchRefreshQueued;

    public event NotifyCollectionChangedEventHandler? CollectionChanged;
    public event Action? SelectionChanged;
    internal event Action? FilterMembershipChanged;
    internal event Action? FilterApplied;

    public int TotalCount => _index.Count;
    public int FilteredCount => _filteredCount;
    public int SelectedCount => _selectedTrackIds.Count;

    public int Count => _filteredCount;
    public bool IsReadOnly => false;
    public bool IsFixedSize => false;
    public bool IsSynchronized => false;
    public object SyncRoot => this;

    public Func<IReadOnlyList<TrackInfo>>? SelectionProvider { get; set; }
    public bool IsPlaylistContext { get; set; }
    public bool IsQueueContext { get; set; }
    public string? SourceContextId { get; set; }
    public Action<IReadOnlyList<TrackInfo>>? RemoveFromPlaylistAction { get; set; }
    public Action<TrackInfo, PlaybackController.RadioIntent, Core.Youtube.Music.YtmFilterToken?>? StartRadioAction { get; set; }
    internal bool DispatchCollectionChangedSynchronously { get; set; }

    public VirtualTrackList(TrackViewModelFactory vmFactory, Action<TrackInfo>? onPlay = null)
    {
        ArgumentNullException.ThrowIfNull(vmFactory);
        _vmFactory = vmFactory;
        _onPlay = onPlay;
        _ownerProjection = vmFactory.CaptureOwnerProjection();
        _vmFactory.OwnerProjectionChanged += HandleOwnerProjectionChanged;
        TrackInfo.SearchTextChanged += HandleSearchTextChanged;
    }

    /// <summary>
    /// Returns or materializes the track view model for the specified visual index from the pool.
    /// </summary>
    public TrackItemViewModel this[int visualIndex]
    {
        get
        {
            if ((uint)visualIndex >= (uint)_filteredCount)
                throw new ArgumentOutOfRangeException(nameof(visualIndex));

            int masterIndex = _filteredIndices[visualIndex];

            if (_activeVms.TryGetValue(masterIndex, out var cachedVm))
            {
                return cachedVm;
            }

            var track = _index.GetTrack(masterIndex);
            var vm = _vmFactory.GetOrCreate(track, _onPlay);

            vm.IsSelected = _selectedTrackIds.Contains(track.Id);
            vm.IsPlaylistContext = IsPlaylistContext;
            vm.IsQueueContext = IsQueueContext;
            vm.SourceContextId = SourceContextId;
            vm.SelectionProvider = SelectionProvider ?? GetSelectedTracks;
            vm.RemoveFromPlaylistAction = RemoveFromPlaylistAction;
            vm.StartRadioAction = StartRadioAction;

            vm.PropertyChanged += HandleVmPropertyChanged;

            if (string.Equals(track.Id, _currentActiveTrackId, StringComparison.Ordinal))
            {
                vm.SetActive(true, _currentIsPlaying);
            }

            _activeVms[masterIndex] = vm;

            if (_activeVms.Count > MaxActiveVms)
            {
                EvictDistantViewModels(visualIndex);
            }

            return vm;
        }
        set => throw new NotSupportedException();
    }

    object? IList.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException();
    }

    private void HandleVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_suppressSelectionCallback)
            return;

        if (e.PropertyName == nameof(TrackItemViewModel.IsSelected) && sender is TrackItemViewModel vm)
        {
            bool changed = vm.IsSelected
                ? _selectedTrackIds.Add(vm.Id)
                : _selectedTrackIds.Remove(vm.Id);

            if (changed)
                NotifySelectionChanged();
        }
    }

    /// <summary>
    /// Initializes the list with a new collection, preserving selected tracks in O(S) time.
    /// </summary>
    public void SetTracks(IEnumerable<TrackInfo> tracks, IReadOnlyList<string>? explicitOrder = null,
        bool preserveSelection = false) =>
        SetTracks(tracks, explicitOrder, preserveSelection, filterQuery: null);

    /// <summary>
    /// Initializes the list with a new collection and optional active filter in a single collection reset.
    /// </summary>
    internal void SetTracks(IEnumerable<TrackInfo> tracks, IReadOnlyList<string>? explicitOrder,
        bool preserveSelection, string? filterQuery)
    {
        ClearActiveViewModels();
        var scope = _vmFactory.CaptureOwnerProjection();
        Volatile.Write(ref _ownerProjection, scope);

        _index.Load(tracks, explicitOrder, scope, id => _vmFactory.TryGetSearchProjection(id, scope));

        if (!preserveSelection)
        {
            _selectedTrackIds.Clear();
        }
        else if (_selectedTrackIds.Count > 0)
        {
            _selectedTrackIds.RemoveWhere(id => _index.FindIndexById(id) < 0);
        }

        _currentFilterQuery = filterQuery ?? string.Empty;
        RebuildFilteredIndices(_currentFilterQuery);
        if (preserveSelection && _selectedTrackIds.Count > 0)
            PruneHiddenSelections();
        RaiseReset();
        NotifySelectionChanged();
    }

    public void AppendTracks(IEnumerable<TrackInfo> newTracks)
    {
        foreach (var track in newTracks)
        {
            _index.Append(track, _vmFactory.TryGetSearchProjection(track.Id, _ownerProjection));
        }

        RebuildFilteredIndices(_currentFilterQuery);
        bool selectionPruned = PruneHiddenSelections();
        PruneUnfilteredViewModels();
        RaiseReset();
        if (selectionPruned)
            NotifySelectionChanged();
    }
    public void ApplyFilter(string query)
    {
        string normalized = query ?? string.Empty;
        if (string.Equals(_currentFilterQuery, normalized, StringComparison.Ordinal))
        {
            RefreshSearchMetadata();
            return;
        }

        bool trimmedChanged = !string.Equals(
            _currentFilterQuery.Trim(),
            normalized.Trim(),
            StringComparison.Ordinal);

        _currentFilterQuery = normalized;
        RebuildFilteredIndices(_currentFilterQuery);
        bool selectionPruned = PruneHiddenSelections();
        PruneUnfilteredViewModels();
        RaiseReset();
        if (selectionPruned)
            NotifySelectionChanged();
        if (trimmedChanged)
            RaiseFilterApplied();
    }

    private void HandleSearchTextChanged(TrackInfo track, bool isPublication)
    {
        if (_isDisposed) return;
        var scope = Volatile.Read(ref _ownerProjection);
        if (!_vmFactory.IsOwnerProjectionCurrent(scope)) return;
        bool isCanonical = ReferenceEquals(_vmFactory.TryGetSearchProjection(track.Id, scope), track);
        if (isPublication && !isCanonical) return;
        if (!_index.InvalidateSearchText(track, scope, isCanonical, isPublication) ||
            string.IsNullOrWhiteSpace(Volatile.Read(ref _currentFilterQuery))) return;
        // Registry metadata may arrive off-thread and in batches. Never mutate the UI list here.
        if (Interlocked.Exchange(ref _searchRefreshQueued, 1) == 0)
            Dispatcher.UIThread.Post(RefreshSearchMetadata, DispatcherPriority.Background);
    }

    private void RefreshSearchMetadata()
    {
        Interlocked.Exchange(ref _searchRefreshQueued, 0);
        if (_isDisposed || !_vmFactory.IsOwnerProjectionCurrent(_ownerProjection) ||
            !_index.RefreshSearchMatches(_currentFilterQuery, ref _filteredIndices, ref _filteredCount)) return;

        bool selectionPruned = PruneHiddenSelections();
        PruneUnfilteredViewModels();
        RaiseReset();
        if (selectionPruned)
            NotifySelectionChanged();
        FilterMembershipChanged?.Invoke();
    }

    private bool PruneHiddenSelections()
    {
        if (_selectedTrackIds.Count == 0 || _filteredCount == _index.Count)
            return false;

        if (_filteredCount == 0)
        {
            _selectedTrackIds.Clear();
            _suppressSelectionCallback = true;
            try
            {
                foreach (var vm in _activeVms.Values)
                {
                    if (vm.IsSelected)
                        vm.IsSelected = false;
                }
            }
            finally
            {
                _suppressSelectionCallback = false;
            }
            return true;
        }

        var visibleSpan = _filteredIndices.AsSpan(0, _filteredCount);
        List<string>? hiddenIds = null;

        foreach (var id in _selectedTrackIds)
        {
            int masterIndex = _index.FindIndexById(id);
            if (masterIndex < 0 || visibleSpan.BinarySearch(masterIndex) < 0)
            {
                (hiddenIds ??= []).Add(id);
            }
        }

        if (hiddenIds == null)
            return false;

        _suppressSelectionCallback = true;
        try
        {
            for (int i = 0; i < hiddenIds.Count; i++)
            {
                string hiddenId = hiddenIds[i];
                _selectedTrackIds.Remove(hiddenId);
                int masterIdx = _index.FindIndexById(hiddenId);
                if (masterIdx >= 0 && _activeVms.TryGetValue(masterIdx, out var vm) && vm.IsSelected)
                    vm.IsSelected = false;
            }
        }
        finally
        {
            _suppressSelectionCallback = false;
        }

        return true;
    }

    private void PruneUnfilteredViewModels()
    {
        if (_activeVms.Count == 0) return;

        _evictionBuffer.Clear();
        var span = _filteredIndices.AsSpan(0, _filteredCount);

        foreach (var kvp in _activeVms)
        {
            if (span.BinarySearch(kvp.Key) < 0)
            {
                _evictionBuffer.Add(kvp.Key);
            }
        }

        for (int i = 0; i < _evictionBuffer.Count; i++)
        {
            if (_activeVms.Remove(_evictionBuffer[i], out var vm))
            {
                _realizedVms.Remove(vm);
                vm.PropertyChanged -= HandleVmPropertyChanged;
                vm.Dispose();
            }
        }
    }

    /// <summary>
    /// Moves a visual order item with bijective key preservation for active ViewModels.
    /// </summary>
    public void MoveTrack(int oldVisualIndex, int newVisualIndex)
    {
        if (oldVisualIndex == newVisualIndex ||
            (uint)oldVisualIndex >= (uint)_filteredCount ||
            (uint)newVisualIndex >= (uint)_filteredCount)
            return;

        int masterOld = _filteredIndices[oldVisualIndex];
        int masterNew = _filteredIndices[newVisualIndex];

        _index.Move(masterOld, masterNew);

        if (oldVisualIndex < newVisualIndex)
        {
            Array.Copy(_filteredIndices, oldVisualIndex + 1, _filteredIndices, oldVisualIndex,
                newVisualIndex - oldVisualIndex);
        }
        else
        {
            Array.Copy(_filteredIndices, newVisualIndex, _filteredIndices, newVisualIndex + 1,
                oldVisualIndex - newVisualIndex);
        }

        _filteredIndices[newVisualIndex] = masterNew;

        if (_filteredCount != _index.Count)
        {
            for (int i = 0; i < _filteredCount; i++)
            {
                if (i == newVisualIndex) continue;
                int currentMaster = _filteredIndices[i];
                if (masterOld < masterNew)
                {
                    if (currentMaster > masterOld && currentMaster <= masterNew)
                        _filteredIndices[i]--;
                }
                else
                {
                    if (currentMaster >= masterNew && currentMaster < masterOld)
                        _filteredIndices[i]++;
                }
            }
        }
        else
        {
            for (int i = 0; i < _filteredCount; i++)
            {
                _filteredIndices[i] = i;
            }
        }

        if (_activeVms.Count > 0)
        {
            var remap = _remapBuffer ??= new List<(int Key, TrackItemViewModel Vm)>(_activeVms.Count);
            remap.Clear();
            foreach (var kvp in _activeVms)
            {
                int oldKey = kvp.Key;
                int newKey;

                if (oldKey == masterOld)
                {
                    newKey = masterNew;
                }
                else if (masterOld < masterNew && oldKey > masterOld && oldKey <= masterNew)
                {
                    newKey = oldKey - 1;
                }
                else if (masterOld > masterNew && oldKey >= masterNew && oldKey < masterOld)
                {
                    newKey = oldKey + 1;
                }
                else
                {
                    newKey = oldKey;
                }

                remap.Add((newKey, kvp.Value));
            }

            _activeVms.Clear();
            for (int i = 0; i < remap.Count; i++)
            {
                var (key, vm) = remap[i];
                _activeVms[key] = vm;
            }
            remap.Clear();
        }

        RaiseCollectionChanged(new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Move,
            this[newVisualIndex],
            newVisualIndex,
            oldVisualIndex));
    }

    /// <summary>
    /// Removes a track from the master index while shifting keys in the active model pool.
    /// </summary>
    public bool RemoveTrack(string trackId)
    {
        int masterIndex = _index.FindIndexById(trackId);
        if (masterIndex < 0) return false;

        int visualIndex = -1;
        for (int i = 0; i < _filteredCount; i++)
        {
            if (_filteredIndices[i] == masterIndex)
            {
                visualIndex = i;
                break;
            }
        }

        bool removedSelection = _selectedTrackIds.Remove(trackId);

        if (_activeVms.Remove(masterIndex, out var vm))
        {
            _realizedVms.Remove(vm);
            vm.PropertyChanged -= HandleVmPropertyChanged;
            vm.Dispose();
        }

        _index.Remove(trackId);

        if (visualIndex >= 0)
        {
            Array.Copy(_filteredIndices, visualIndex + 1, _filteredIndices, visualIndex,
                _filteredCount - visualIndex - 1);
            _filteredCount--;
        }

        for (int i = 0; i < _filteredCount; i++)
        {
            if (_filteredIndices[i] > masterIndex)
                _filteredIndices[i]--;
        }

        if (_activeVms.Count > 0)
        {
            var remap = _remapBuffer ??= new List<(int Key, TrackItemViewModel Vm)>(_activeVms.Count);
            remap.Clear();
            foreach (var kvp in _activeVms)
            {
                int key = kvp.Key;
                int newKey = key > masterIndex ? key - 1 : key;
                remap.Add((newKey, kvp.Value));
            }

            _activeVms.Clear();
            for (int i = 0; i < remap.Count; i++)
            {
                var (key, entryVm) = remap[i];
                _activeVms[key] = entryVm;
            }
            remap.Clear();
        }

        if (visualIndex >= 0)
            RaiseReset();

        if (removedSelection)
            NotifySelectionChanged();

        return true;
    }

    /// <summary>
    /// Removes a batch of tracks in a single O(N) pass, preserving surviving ViewModels,
    /// active filter state, and emitting a single collection reset.
    /// </summary>
    internal int RemoveTracks(IReadOnlyList<string> trackIds) =>
        RemoveTracks(trackIds, out _);

    /// <summary>
    /// Removes a batch of tracks in a single O(N) pass, accumulating total removed duration,
    /// preserving surviving ViewModels and active filter state, and emitting a single collection reset.
    /// </summary>
    internal int RemoveTracks(IReadOnlyList<string> trackIds, out TimeSpan removedDuration)
    {
        removedDuration = TimeSpan.Zero;
        if (trackIds.Count == 0 || _index.Count == 0)
            return 0;

        if (trackIds.Count == 1)
        {
            string singleId = trackIds[0];
            int masterIndex = _index.FindIndexById(singleId);
            if (masterIndex < 0)
                return 0;

            var singleTrack = _index.GetTrack(masterIndex);
            if (!RemoveTrack(singleId))
                return 0;

            if (singleTrack != null && singleTrack.Duration > TimeSpan.Zero)
                removedDuration = singleTrack.Duration;
            return 1;
        }

        var toRemove = new HashSet<string>(trackIds.Count, StringComparer.Ordinal);
        for (int i = 0; i < trackIds.Count; i++)
        {
            var id = trackIds[i];
            if (!string.IsNullOrEmpty(id))
                toRemove.Add(id);
        }

        if (toRemove.Count == 0)
            return 0;

        int oldCount = _index.Count;
        var surviving = new List<TrackInfo>(oldCount);
        var remap = _remapBuffer ??= new List<(int Key, TrackItemViewModel Vm)>(_activeVms.Count);
        remap.Clear();

        int removedCount = 0;
        bool selectionChanged = false;

        for (int oldMaster = 0; oldMaster < oldCount; oldMaster++)
        {
            var track = _index.GetTrack(oldMaster);
            if (track == null) continue;

            if (toRemove.Contains(track.Id))
            {
                removedCount++;
                if (track.Duration > TimeSpan.Zero)
                    removedDuration += track.Duration;

                if (_selectedTrackIds.Remove(track.Id))
                    selectionChanged = true;

                if (_activeVms.Remove(oldMaster, out var removedVm))
                {
                    _realizedVms.Remove(removedVm);
                    removedVm.PropertyChanged -= HandleVmPropertyChanged;
                    removedVm.Dispose();
                }
            }
            else
            {
                int newMaster = surviving.Count;
                surviving.Add(track);
                if (_activeVms.TryGetValue(oldMaster, out var keptVm))
                    remap.Add((newMaster, keptVm));
            }
        }

        if (removedCount == 0)
        {
            remap.Clear();
            return 0;
        }

        var scope = _ownerProjection;
        _index.Load(surviving, explicitOrder: null, scope, id => _vmFactory.TryGetSearchProjection(id, scope));

        _activeVms.Clear();
        for (int i = 0; i < remap.Count; i++)
        {
            var (key, vm) = remap[i];
            _activeVms[key] = vm;
        }
        remap.Clear();

        RebuildFilteredIndices(_currentFilterQuery);
        selectionChanged |= PruneHiddenSelections();
        PruneUnfilteredViewModels();
        RaiseReset();

        if (selectionChanged)
            NotifySelectionChanged();

        return removedCount;
    }

    public int IndexOfTrackId(string? trackId)
    {
        if (string.IsNullOrEmpty(trackId) || _filteredCount == 0) return -1;

        int masterIndex = _index.FindIndexById(trackId);
        if (masterIndex < 0) return -1;

        if (_filteredCount == _index.Count)
            return masterIndex;

        int visualIndex = _filteredIndices.AsSpan(0, _filteredCount).BinarySearch(masterIndex);
        return visualIndex >= 0 ? visualIndex : -1;
    }

    public TrackInfo? GetTrackAt(int visualIndex)
    {
        if ((uint)visualIndex >= (uint)_filteredCount) return null;
        return _index.GetTrack(_filteredIndices[visualIndex]);
    }

    public TrackInfo? GetMasterTrackAt(int masterIndex)
    {
        if ((uint)masterIndex >= (uint)_index.Count) return null;
        return _index.GetTrack(masterIndex);
    }

    public List<TrackInfo> GetMasterTracks()
    {
        int count = _index.Count;
        if (count == 0) return [];

        var list = new List<TrackInfo>(count);
        for (int i = 0; i < count; i++)
        {
            var t = _index.GetTrack(i);
            if (t != null) list.Add(t);
        }
        return list;
    }

    public TrackItemViewModel? TryGetVm(string trackId)
    {
        int masterIndex = _index.FindIndexById(trackId);
        if (masterIndex < 0) return null;

        _activeVms.TryGetValue(masterIndex, out var vm);
        return vm;
    }

    public bool IsIndexSelected(int visualIndex)
    {
        var track = GetTrackAt(visualIndex);
        return track != null && _selectedTrackIds.Contains(track.Id);
    }

    public void SetIndexSelected(int visualIndex, bool isSelected)
    {
        var track = GetTrackAt(visualIndex);
        if (track == null) return;

        bool changed = isSelected ? _selectedTrackIds.Add(track.Id) : _selectedTrackIds.Remove(track.Id);
        if (!changed) return;

        int masterIndex = _filteredIndices[visualIndex];
        if (_activeVms.TryGetValue(masterIndex, out var vm))
        {
            vm.IsSelected = isSelected;
        }

        NotifySelectionChanged();
    }

    public void ToggleIndexSelected(int visualIndex)
    {
        var track = GetTrackAt(visualIndex);
        if (track == null) return;

        bool isSelected = !_selectedTrackIds.Contains(track.Id);
        SetIndexSelected(visualIndex, isSelected);
    }

    public void SelectAll()
    {
        for (int i = 0; i < _filteredCount; i++)
        {
            var track = _index.GetTrack(_filteredIndices[i]);
            if (track != null)
                _selectedTrackIds.Add(track.Id);
        }

        _suppressSelectionCallback = true;
        try
        {
            foreach (var vm in _activeVms.Values)
            {
                vm.IsSelected = _selectedTrackIds.Contains(vm.Id);
            }
        }
        finally
        {
            _suppressSelectionCallback = false;
        }

        NotifySelectionChanged();
    }

    public void ClearSelection()
    {
        if (_selectedTrackIds.Count == 0) return;

        _selectedTrackIds.Clear();

        _suppressSelectionCallback = true;
        try
        {
            foreach (var vm in _activeVms.Values)
            {
                vm.IsSelected = false;
            }
        }
        finally
        {
            _suppressSelectionCallback = false;
        }

        NotifySelectionChanged();
    }

    public void SelectRange(int fromVisualIndex, int toVisualIndex, bool addToExisting)
    {
        if (_filteredCount == 0) return;

        int start = Math.Clamp(Math.Min(fromVisualIndex, toVisualIndex), 0, _filteredCount - 1);
        int end = Math.Clamp(Math.Max(fromVisualIndex, toVisualIndex), 0, _filteredCount - 1);

        _suppressSelectionCallback = true;
        try
        {
            if (!addToExisting)
            {
                _selectedTrackIds.Clear();
            }

            for (int i = start; i <= end; i++)
            {
                var track = GetTrackAt(i);
                if (track != null)
                {
                    _selectedTrackIds.Add(track.Id);
                }
            }

            foreach (var kvp in _activeVms)
            {
                var track = _index.GetTrack(kvp.Key);
                bool shouldBeSelected = track != null && _selectedTrackIds.Contains(track.Id);
                if (kvp.Value.IsSelected != shouldBeSelected)
                    kvp.Value.IsSelected = shouldBeSelected;
            }
        }
        finally
        {
            _suppressSelectionCallback = false;
        }

        NotifySelectionChanged();
    }

    private bool TryGetSingleSelectedIndex(out int index)
    {
        index = -1;
        if (_selectedTrackIds.Count != 1 || _index.HasDuplicateIds) return false;
        using var ids = _selectedTrackIds.GetEnumerator();
        if (ids.MoveNext()) index = IndexOfTrackId(ids.Current);
        return index >= 0;
    }

    public List<TrackInfo> GetSelectedTracks()
    {
        if (_selectedTrackIds.Count == 0) return [];
        if (TryGetSingleSelectedIndex(out int index))
            return [_index.GetTrack(_filteredIndices[index])];
        var list = new List<TrackInfo>(_selectedTrackIds.Count);
        foreach (int i in EnumerateSelectedIndices())
            list.Add(_index.GetTrack(_filteredIndices[i]));
        return list;
    }

    public IEnumerable<int> EnumerateSelectedIndices()
    {
        int count = _selectedTrackIds.Count;
        if (count == 0) yield break;

        // A context click usually selects one track. Avoid scanning the entire list.
        // Repeated IDs require the full projection to include every matching row.
        if (TryGetSingleSelectedIndex(out int single))
        {
            yield return single;
            yield break;
        }
        if (!_index.HasDuplicateIds && count <= _filteredCount / 16)
        {
            var indices = new List<int>(count);
            foreach (var id in _selectedTrackIds)
            {
                int index = IndexOfTrackId(id);
                if (index >= 0) indices.Add(index);
            }
            indices.Sort();
            foreach (int index in indices) yield return index;
            yield break;
        }

        for (int i = 0; i < _filteredCount; i++)
            if (IsIndexSelected(i)) yield return i;
    }

    public void UpdatePlaybackState(TrackInfo? currentTrack, bool isPlaying)
    {
        string? nextId = currentTrack?.Id;
        if (string.Equals(_currentActiveTrackId, nextId, StringComparison.Ordinal)
            && _currentIsPlaying == isPlaying)
        {
            return;
        }

        _currentActiveTrackId = nextId;
        _currentIsPlaying = isPlaying;

        if (_activeVms.Count == 0)
            return;

        foreach (var kvp in _activeVms)
        {
            var vm = kvp.Value;
            bool isThis = string.Equals(vm.Id, _currentActiveTrackId, StringComparison.Ordinal);
            vm.SetActive(isThis, isThis && isPlaying);
        }
    }

    public void UpdateDownloadProgress(string trackId, float progress)
    {
        var vm = TryGetVm(trackId);
        vm?.SetDownloadState(true, progress);
    }

    public void UpdateDownloadCompleted(string trackId, bool ok, string? path)
    {
        var vm = TryGetVm(trackId);
        vm?.SetDownloadState(false, 0f);
    }

    public void UpdateCacheStatus(string trackId, AudioFormat format, int bitrate)
    {
        var vm = TryGetVm(trackId);
        if (vm != null && !vm.Track.IsCached)
        {
            vm.Track.MarkAsCached(format, bitrate);
        }
    }

    public int IndexOf(TrackItemViewModel item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return IndexOfTrackId(item.Id);
    }

    public bool Contains(TrackItemViewModel item) => IndexOf(item) >= 0;

    public void CopyTo(TrackItemViewModel[] array, int arrayIndex)
    {
        ArgumentNullException.ThrowIfNull(array);
        for (int i = 0; i < _filteredCount; i++)
        {
            array[arrayIndex + i] = this[i];
        }
    }

    void ICollection.CopyTo(Array array, int index)
    {
        ArgumentNullException.ThrowIfNull(array);
        for (int i = 0; i < _filteredCount; i++)
        {
            array.SetValue(this[i], index + i);
        }
    }

    public IEnumerator<TrackItemViewModel> GetEnumerator()
    {
        for (int i = 0; i < _filteredCount; i++)
        {
            yield return this[i];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public int Add(object? value) => throw new NotSupportedException();
    public void Clear() => SetTracks([]);
    public bool Contains(object? value) => value is TrackItemViewModel vm && Contains(vm);
    public int IndexOf(object? value) => value is TrackItemViewModel vm ? IndexOf(vm) : -1;
    public void Insert(int index, object? value) => throw new NotSupportedException();

    public void Remove(object? value)
    {
        if (value is TrackItemViewModel vm) RemoveTrack(vm.Id);
    }

    public void RemoveAt(int index)
    {
        var t = GetTrackAt(index);
        if (t != null) RemoveTrack(t.Id);
    }

    public void Add(TrackItemViewModel item) => throw new NotSupportedException();
    public bool Remove(TrackItemViewModel item) => item != null && RemoveTrack(item.Id);
    public void Insert(int index, TrackItemViewModel item) => throw new NotSupportedException();

    private void RebuildFilteredIndices(string query)
    {
        _filteredCount = _index.Filter(query, ref _filteredIndices);
    }

    internal void PinRealizedVm(TrackItemViewModel vm)
    {
        if (!_isDisposed)
            _realizedVms.Add(vm);
    }

    internal void UnpinRealizedVm(TrackItemViewModel vm) => _realizedVms.Remove(vm);

    internal void ClearRealizedVms() => _realizedVms.Clear();

    private void EvictDistantViewModels(int currentVisualIndex)
    {
        int minVisual = Math.Max(0, currentVisualIndex - EvictionKeepRadius);
        int maxVisual = Math.Min(_filteredCount - 1, currentVisualIndex + EvictionKeepRadius);

        _evictionBuffer.Clear();

        bool isUnfiltered = _filteredCount == _index.Count;
        ReadOnlySpan<int> visibleWindow = !isUnfiltered && maxVisual >= minVisual
            ? _filteredIndices.AsSpan(minVisual, maxVisual - minVisual + 1)
            : ReadOnlySpan<int>.Empty;

        foreach (var kvp in _activeVms)
        {
            // Selection lives in _selectedTrackIds, independently of row lifetime.
            if (_realizedVms.Contains(kvp.Value) || kvp.Value.IsMenuOpen)
                continue;

            int masterIdx = kvp.Key;

            bool isVisible = isUnfiltered
                ? masterIdx >= minVisual && masterIdx <= maxVisual
                : visibleWindow.BinarySearch(masterIdx) >= 0;

            if (!isVisible)
            {
                _evictionBuffer.Add(masterIdx);
            }
        }

        for (int i = 0; i < _evictionBuffer.Count; i++)
        {
            if (_activeVms.Remove(_evictionBuffer[i], out var vm))
            {
                vm.PropertyChanged -= HandleVmPropertyChanged;
                vm.Dispose();
            }
        }
    }

    private void HandleOwnerProjectionChanged() => RefreshOwnerProjection();

    internal bool RefreshOwnerProjection()
    {
        if (_isDisposed || _vmFactory.IsOwnerProjectionCurrent(_ownerProjection)) return false;
        // Keep the authoritative track references, but resolve display/search metadata
        // and realized rows in the new owner scope.
        var scope = _vmFactory.CaptureOwnerProjection();
        Volatile.Write(ref _ownerProjection, scope);
        _index.RebindSearchProjection(scope, id => _vmFactory.TryGetSearchProjection(id, scope));
        ClearActiveViewModels();
        bool membershipChanged = _index.RefreshSearchMatches(_currentFilterQuery, ref _filteredIndices, ref _filteredCount);
        bool selectionPruned = membershipChanged && PruneHiddenSelections();
        RaiseReset();
        if (selectionPruned) NotifySelectionChanged();
        if (membershipChanged) FilterMembershipChanged?.Invoke();
        return true;
    }
    private void UnsubscribeActiveViewModels()
    {
        foreach (var vm in _activeVms.Values)
        {
            vm.PropertyChanged -= HandleVmPropertyChanged;
        }
    }

    private void ClearActiveViewModels()
    {
        _realizedVms.Clear();
        UnsubscribeActiveViewModels();
        foreach (var vm in _activeVms.Values)
        {
            vm.Dispose();
        }

        _activeVms.Clear();
    }

    private void NotifySelectionChanged() => SelectionChanged?.Invoke();

    private void RaiseFilterApplied()
    {
        if (DispatchCollectionChangedSynchronously || Dispatcher.UIThread.CheckAccess())
            FilterApplied?.Invoke();
        else
            Dispatcher.UIThread.Post(() => FilterApplied?.Invoke());
    }

    private void RaiseReset()
    {
        RaiseCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    private void RaiseCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        if (DispatchCollectionChangedSynchronously || Dispatcher.UIThread.CheckAccess())
        {
            CollectionChanged?.Invoke(this, e);
        }
        else
        {
            Dispatcher.UIThread.Post(() => CollectionChanged?.Invoke(this, e));
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        TrackInfo.SearchTextChanged -= HandleSearchTextChanged;
        _vmFactory.OwnerProjectionChanged -= HandleOwnerProjectionChanged;

        ClearActiveViewModels();
        _remapBuffer?.Clear();
        _remapBuffer = null;
        _index.Clear();
        _selectedTrackIds.Clear();
        _filteredCount = 0;
        _filteredIndices = [];

        SelectionProvider = null;
        RemoveFromPlaylistAction = null;
        StartRadioAction = null;
        CollectionChanged = null;
        SelectionChanged = null;
        FilterMembershipChanged = null;
        FilterApplied = null;
    }
}
