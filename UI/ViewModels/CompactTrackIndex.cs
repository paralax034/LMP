using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LMP.UI.ViewModels;

/// <summary>
/// Data-Oriented structure for flat storage and ultra-fast vectorized
/// filtering of hundreds of thousands of tracks within a strict RAM limit.
/// </summary>
public sealed class CompactTrackIndex
{
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public readonly struct CompactEntry
    {
        public readonly TrackInfo Track;
        public readonly int TextOffset;
        public readonly ushort TextLength;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public CompactEntry(TrackInfo track, int textOffset, ushort textLength)
        {
            Track = track;
            TextOffset = textOffset;
            TextLength = textLength;
        }
    }

    private CompactEntry[] _entries = [];
    private char[] _searchBuffer = [];
    private int _count;
    private int _searchBufferLength;
    private bool _searchTextDirty;
    private HashSet<string>? _duplicateIds;
    private Dictionary<string, TrackInfo>? _searchProjections;
    private object? _searchProjectionScope;

    private readonly Dictionary<string, int> _idToMasterIndex = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    /// <summary>
    /// Total number of elements loaded into the master index.
    /// </summary>
    public int Count => _count;
    internal bool HasDuplicateIds => _duplicateIds is { Count: > 0 };

    public CompactTrackIndex(int initialCapacity = 256)
    {
        int cap = Math.Max(64, initialCapacity);
        _entries = new CompactEntry[cap];
        _searchBuffer = new char[cap * 32];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public CompactEntry GetEntry(int index) => _entries[index];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TrackInfo GetTrack(int index) => _entries[index].Track;

    /// <summary>
    /// Returns the track's master index by its stable identifier in O(1).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int FindIndexById(string id)
    {
        lock (_lock)
        {
            return _idToMasterIndex.TryGetValue(id, out int index) ? index : -1;
        }
    }

    /// <summary>
    /// Batch initializes the contiguous index array and the normalized search buffer.
    /// </summary>
    public void Load(IEnumerable<TrackInfo> tracks, IReadOnlyList<string>? explicitOrder = null) =>
        Load(tracks, explicitOrder, null, null);

    internal void Load(IEnumerable<TrackInfo> tracks, IReadOnlyList<string>? explicitOrder,
        object? projectionScope, Func<string, TrackInfo?>? resolveProjection)
    {
        lock (_lock)
        {
            int previousCount = _count;
            _count = 0;
            _searchBufferLength = 0;
            _searchTextDirty = false;
            _duplicateIds?.Clear();
            _searchProjectionScope = projectionScope;
            _searchProjections?.Clear();
            _idToMasterIndex.Clear();

            try
            {
                var trackList = tracks as IList<TrackInfo> ?? tracks.ToList();
                int targetCount = explicitOrder?.Count ?? trackList.Count;
                EnsureCapacity(targetCount);

                if (explicitOrder != null)
                {
                    var lookup = new Dictionary<string, TrackInfo>(trackList.Count, StringComparer.Ordinal);
                    for (int i = 0; i < trackList.Count; i++)
                    {
                        var t = trackList[i];
                        if (!string.IsNullOrEmpty(t.Id))
                            lookup[t.Id] = t;
                    }

                    for (int i = 0; i < explicitOrder.Count; i++)
                    {
                        var id = explicitOrder[i];
                        if (lookup.TryGetValue(id, out var track))
                        {
                            AppendTrackInternal(track, resolveProjection?.Invoke(track.Id));
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < trackList.Count; i++)
                    {
                        AppendTrackInternal(trackList[i], resolveProjection?.Invoke(trackList[i].Id));
                    }
                }
            }
            finally
            {
                // Keep capacity but release references no longer covered by the logical count.
                if (previousCount > _count)
                    Array.Clear(_entries, _count, previousCount - _count);
            }
        }
    }

    /// <summary>
    /// Appends a track to the end of the contiguous buffer and mapping table.
    /// </summary>
    public void Append(TrackInfo track) => Append(track, null);

    internal void Append(TrackInfo track, TrackInfo? projection)
    {
        lock (_lock)
        {
            EnsureCapacity(_count + 1);
            AppendTrackInternal(track, projection);
        }
    }

    /// <summary>
    /// Removes a track by identifier with range shifting and granular reindexing in O(K).
    /// </summary>
    public bool Remove(string id)
    {
        lock (_lock)
        {
            if (!_idToMasterIndex.Remove(id, out int index))
                return false;

            int lastIndex = _count - 1;
            if (index < lastIndex)
            {
                Array.Copy(_entries, index + 1, _entries, index, lastIndex - index);

                for (int i = index; i < lastIndex; i++)
                {
                    _idToMasterIndex[_entries[i].Track.Id] = i;
                }
            }

            _entries[lastIndex] = default;
            _count--;

            // Duplicate IDs are uncommon. Repair only that ID's mapping and multiplicity.
            if (_duplicateIds?.Contains(id) == true)
            {
                int survivingIndex = -1;
                bool multiple = false;
                for (int i = _count - 1; i >= 0; i--)
                {
                    if (!string.Equals(_entries[i].Track.Id, id, StringComparison.Ordinal)) continue;
                    if (survivingIndex >= 0)
                    {
                        multiple = true;
                        break;
                    }
                    survivingIndex = i;
                }
                if (survivingIndex >= 0) _idToMasterIndex[id] = survivingIndex;
                if (!multiple) _duplicateIds.Remove(id);
            }
            if (!_idToMasterIndex.ContainsKey(id)) _searchProjections?.Remove(id);
            return true;
        }
    }

    /// <summary>
    /// Moves an element within the buffer by shifting the intermediate range and locally updating the dictionary in O(K).
    /// </summary>
    public void Move(int fromIndex, int toIndex)
    {
        lock (_lock)
        {
            if (fromIndex == toIndex || (uint)fromIndex >= (uint)_count || (uint)toIndex >= (uint)_count)
                return;

            var moving = _entries[fromIndex];

            if (fromIndex < toIndex)
            {
                Array.Copy(_entries, fromIndex + 1, _entries, fromIndex, toIndex - fromIndex);
                for (int i = fromIndex; i < toIndex; i++)
                {
                    _idToMasterIndex[_entries[i].Track.Id] = i;
                }
            }
            else
            {
                Array.Copy(_entries, toIndex, _entries, toIndex + 1, fromIndex - toIndex);
                for (int i = toIndex + 1; i <= fromIndex; i++)
                {
                    _idToMasterIndex[_entries[i].Track.Id] = i;
                }
            }

            _entries[toIndex] = moving;
            _idToMasterIndex[moving.Track.Id] = toIndex;
        }
    }

    /// <summary>
    /// Completely resets the index state and clears allocated buffers.
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            Array.Clear(_entries, 0, _count);
            _count = 0;
            _searchBufferLength = 0;
            _searchTextDirty = false;
            _duplicateIds?.Clear();
            _searchProjections?.Clear();
            _searchProjectionScope = null;
            _idToMasterIndex.Clear();
        }
    }

    /// <summary>
    /// Rebinds only the search text projection, never the authoritative indexed track objects.
    /// </summary>
    internal void RebindSearchProjection(object projectionScope, Func<string, TrackInfo?> resolveProjection)
    {
        lock (_lock)
        {
            _searchProjectionScope = projectionScope;
            _searchProjections?.Clear();
            for (int i = 0; i < _count; i++)
            {
                var raw = _entries[i].Track;
                RegisterSearchProjection(raw, resolveProjection(raw.Id));
            }
            _searchTextDirty = true;
        }
    }

    /// <summary>
    /// Invalidates exact indexed or validated current-owner metadata; unrelated copies cannot alter search text.
    /// </summary>
    internal bool InvalidateSearchText(TrackInfo track, object? projectionScope = null, bool isCurrentCanonical = false,
        bool isPublication = false)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_searchProjectionScope, projectionScope) ||
                !_idToMasterIndex.TryGetValue(track.Id, out int index)) return false;
            if (isCurrentCanonical)
            {
                bool projectionChanged = RegisterSearchProjection(_entries[index].Track, track);
                if (isPublication && !projectionChanged) return false;
                _searchTextDirty = true;
                return true;
            }
            if (_searchProjections?.TryGetValue(track.Id, out var projection) == true &&
                !ReferenceEquals(projection, track)) return false;
            if (ReferenceEquals(_entries[index].Track, track))
            {
                _searchTextDirty = true;
                return true;
            }

            // Duplicate IDs can appear in an ordinary queue. Retain all rows and invalidate by reference.
            if (_duplicateIds?.Contains(track.Id) == true)
            {
                for (int i = 0; i < _count; i++)
                {
                    if (!ReferenceEquals(_entries[i].Track, track)) continue;
                    _searchTextDirty = true;
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Rebuilds the existing search buffer at most once per metadata batch, reporting only membership changes.
    /// </summary>
    internal bool RefreshSearchMatches(string query, ref int[] destinationIndices, ref int count)
    {
        lock (_lock)
        {
            if (!_searchTextDirty || string.IsNullOrWhiteSpace(query)) return false;
            count = FilterCore(query, ref destinationIndices, count, out bool changed);
            return changed;
        }
    }

    /// <summary>
    /// Performs a vectorized search over the shared normalized buffer.
    /// Heap memory allocations are 0.
    /// </summary>
    public int Filter(string query, ref int[] destinationIndices)
    {
        lock (_lock)
        {
            return FilterCore(query, ref destinationIndices, -1, out _);
        }
    }

    private int FilterCore(string query, ref int[] destinationIndices, int previousCount, out bool changed)
    {
        changed = false;
        if (destinationIndices.Length < _count)
        {
            destinationIndices = new int[Math.Max(_count, destinationIndices.Length * 2)];
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            for (int i = 0; i < _count; i++)
            {
                destinationIndices[i] = i;
            }
            return _count;
        }

        if (_searchTextDirty)
        {
            _searchBufferLength = 0;
            for (int i = 0; i < _count; i++)
                _entries[i] = WriteSearchText(_entries[i].Track);
            _searchTextDirty = false;
        }

        ReadOnlySpan<char> querySpan = query.AsSpan().Trim();
        Span<char> queryLower = querySpan.Length <= 256
            ? stackalloc char[querySpan.Length]
            : new char[querySpan.Length];

        querySpan.ToLowerInvariant(queryLower);

        int matchCount = 0;
        ReadOnlySpan<char> globalBuffer = _searchBuffer.AsSpan(0, _searchBufferLength);

        for (int i = 0; i < _count; i++)
        {
            ref readonly var entry = ref _entries[i];
            ReadOnlySpan<char> trackText = globalBuffer.Slice(entry.TextOffset, entry.TextLength);

            if (trackText.Contains(queryLower, StringComparison.Ordinal))
            {
                if (matchCount >= previousCount || destinationIndices[matchCount] != i)
                    changed = true;
                destinationIndices[matchCount++] = i;
            }
        }

        changed |= previousCount != matchCount;
        return matchCount;
    }

    private bool RegisterSearchProjection(TrackInfo raw, TrackInfo? projection)
    {
        if (projection == null) return false;
        if (_searchProjections?.TryGetValue(raw.Id, out var previous) == true)
        {
            if (ReferenceEquals(previous, projection)) return false;
            if (ReferenceEquals(raw, projection) && _duplicateIds?.Contains(raw.Id) != true)
                _searchProjections.Remove(raw.Id);
            else
                _searchProjections[raw.Id] = projection;
            return true;
        }
        if (ReferenceEquals(raw, projection)) return false;
        (_searchProjections ??= new(StringComparer.Ordinal))[raw.Id] = projection;
        return true;
    }

    private void AppendTrackInternal(TrackInfo track, TrackInfo? projection)
    {
        if (RegisterSearchProjection(track, projection) && _idToMasterIndex.ContainsKey(track.Id))
            _searchTextDirty = true;
        _entries[_count] = WriteSearchText(track);
        if (!_idToMasterIndex.TryAdd(track.Id, _count))
        {
            _idToMasterIndex[track.Id] = _count;
            (_duplicateIds ??= new(StringComparer.Ordinal)).Add(track.Id);
        }
        _count++;
    }

    private CompactEntry WriteSearchText(TrackInfo track)
    {
        var metadata = _searchProjections?.TryGetValue(track.Id, out var projection) == true ? projection : track;
        string title = metadata.Title ?? string.Empty;
        string author = metadata.Author ?? string.Empty;
        int textLen = title.Length + author.Length + 1;

        EnsureBufferCapacity(_searchBufferLength + textLen);

        int textOffset = _searchBufferLength;
        Span<char> targetSpan = _searchBuffer.AsSpan(textOffset, textLen);

        title.AsSpan().ToLowerInvariant(targetSpan[..title.Length]);
        targetSpan[title.Length] = ' ';
        author.AsSpan().ToLowerInvariant(targetSpan[(title.Length + 1)..]);

        _searchBufferLength += textLen;

        return new CompactEntry(track, textOffset, (ushort)Math.Min(ushort.MaxValue, textLen));
    }

    private void EnsureCapacity(int needed)
    {
        if (needed <= _entries.Length) return;

        int newCap = Math.Max(needed, _entries.Length * 2);
        Array.Resize(ref _entries, newCap);
    }

    private void EnsureBufferCapacity(int needed)
    {
        if (needed <= _searchBuffer.Length) return;

        int newCap = Math.Max(needed, _searchBuffer.Length * 2);
        Array.Resize(ref _searchBuffer, newCap);
    }
}