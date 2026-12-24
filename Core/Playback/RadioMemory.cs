namespace LMP.Core.Playback;

public readonly record struct RadioOwnerContext(string? ProfileId, bool IsAuthenticated);

[Flags]
public enum RadioMemoryReason : byte
{
    Removed = 1,
    Liked = 2,
    Repeated = 4
}

public sealed record RadioMemoryItem(Guid StationId, RadioSource Source, RadioMemoryReason Reason);

public sealed record RadioMemorySnapshot(Guid StationId, IReadOnlyList<RadioMemoryItem> RemovedSources,
    IReadOnlyList<RadioMemoryItem> TrackSuggestions, bool CanRestore)
{
    public static RadioMemorySnapshot Empty { get; } = new(Guid.Empty, [], [], false);
}

// Only visible auto suggestions displaced by a successful rebuild are remembered, never fetched
// but unplayed reserve pages. A higher rank is a soft delay, not station feedback or an exclusion.
internal sealed class RadioDiscoveryHistory
{
    private const int BatchLimit = 3;
    private readonly Queue<HashSet<string>> _batches = new(BatchLimit);

    internal int Rank(string trackId)
    {
        int rank = 0, batch = 0;
        foreach (var ids in _batches)
        {
            batch++;
            if (ids.Contains(trackId)) rank = batch;
        }
        return rank;
    }

    internal void CopyRanksTo(Dictionary<string, int> target)
    {
        int rank = 0;
        foreach (var ids in _batches)
        {
            rank++;
            foreach (string id in ids) target[id] = rank;
        }
    }

    internal void Remember(IEnumerable<string> displaced)
    {
        var ids = displaced.Take(PlaybackEngine.RadioPageSize).ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) return;
        if (_batches.Count == BatchLimit) _batches.Dequeue();
        _batches.Enqueue(ids);
    }

    internal void Clear() => _batches.Clear();
}

/// <summary>Ephemeral, bounded evidence for the committed station. All access is serialized by the controller's radio gate.</summary>
internal sealed class RadioMemoryState
{
    private readonly List<RadioMemoryItem> _removed = new(3);
    private readonly List<RadioMemoryItem> _tracks = new(2);
    private readonly Dictionary<string, long> _pendingLikes = new(StringComparer.Ordinal);
    private Guid _stationId;
    private Guid _observedStationId;
    private RadioOwnerContext _owner;
    private long _likeSequence;

    internal readonly record struct LikeTicket(Guid StationId, RadioOwnerContext Owner, string TrackId, long Sequence,
        bool WasCurrent);

    internal bool Synchronize(RadioSession? station, RadioOwnerContext owner)
    {
        Guid id = station?.StationId ?? Guid.Empty;
        if (id == _observedStationId && owner == _owner) return false;
        // An existing station must not acquire memory for a different account during deferred auth notification.
        _stationId = (station?.Owner is { } committedOwner && committedOwner != owner) ||
            (id != Guid.Empty && id == _observedStationId) ? Guid.Empty : id;
        _observedStationId = id;
        _owner = owner;
        _removed.Clear();
        _tracks.Clear();
        _pendingLikes.Clear();
        return true;
    }

    internal void CommitEdit(RadioSession previous, RadioSession committed, RadioOwnerContext owner)
    {
        Synchronize(committed, owner);
        if (_stationId == Guid.Empty || previous.StationId != committed.StationId) return;
        var active = committed.Sources.Select(source => source.Key).ToHashSet(StringComparer.Ordinal);
        _removed.RemoveAll(item => active.Contains(item.Source.Key));
        foreach (var source in previous.Sources.Reverse())
        {
            if (active.Contains(source.Key)) continue;
            _removed.RemoveAll(item => item.Source.Key == source.Key);
            _removed.Insert(0, new(_stationId, source, RadioMemoryReason.Removed));
        }
        if (_removed.Count > 3) _removed.RemoveRange(3, _removed.Count - 3);
        active.UnionWith(_removed.Select(item => item.Source.Key));
        _tracks.RemoveAll(item => active.Contains(item.Source.Key));
    }

    internal RadioMemorySnapshot Snapshot(RadioSession? committed, RadioSession? editing, RadioOwnerContext owner, bool canRestore)
    {
        Synchronize(committed, owner);
        if (committed == null || _stationId == Guid.Empty) return RadioMemorySnapshot.Empty;
        var active = committed.Sources.Select(source => source.Key).ToHashSet(StringComparer.Ordinal);
        if (editing != null && editing.StationId == committed.StationId)
            active.UnionWith(editing.Sources.Select(source => source.Key));

        var removed = _removed.Where(item => !active.Contains(item.Source.Key)).ToArray();
        active.UnionWith(removed.Select(item => item.Source.Key));
        var tracks = _tracks.Where(item => !active.Contains(item.Source.Key)).ToArray();
        return new(_stationId, removed, tracks, canRestore);
    }

    internal bool CanRestore(RadioMemoryItem item, RadioSession? committed, RadioSession? editing,
        RadioOwnerContext owner, bool available)
    {
        var snapshot = Snapshot(committed, editing, owner, available);
        return snapshot.CanRestore && item.StationId == snapshot.StationId &&
            (snapshot.RemovedSources.Any(candidate => ReferenceEquals(candidate, item)) ||
             snapshot.TrackSuggestions.Any(candidate => ReferenceEquals(candidate, item)));
    }

    private static bool IsTrackCandidate(TrackInfo track) =>
        track.Id.StartsWith(Youtube.Utils.YoutubeIdHelper.VideoIdPrefix, StringComparison.Ordinal) &&
        Youtube.Videos.VideoId.IsValid(track.GetRawIdSpan());

    private bool IsAlreadyRepresented(RadioSession station, string trackId) =>
        station.Sources.Any(source => source.Key == trackId) || _removed.Any(item => item.Source.Key == trackId);

    internal LikeTicket? CaptureLike(RadioSession? station, RadioOwnerContext owner, TrackInfo track, string? currentId)
    {
        Synchronize(station, owner);
        if (station == null || _stationId == Guid.Empty || !IsTrackCandidate(track)) return null;
        bool wasCurrent = track.Id == currentId;
        if (!wasCurrent && !_pendingLikes.ContainsKey(track.Id) && !_tracks.Any(item => item.Source.Key == track.Id))
            return null;
        long sequence = ++_likeSequence;
        _pendingLikes[track.Id] = sequence;
        return new(_stationId, _owner, track.Id, sequence, wasCurrent);
    }

    private bool TakeLikeTicket(LikeTicket ticket)
    {
        if (ticket.StationId != _stationId || ticket.Owner != _owner ||
            !_pendingLikes.TryGetValue(ticket.TrackId, out long sequence) || sequence != ticket.Sequence) return false;
        _pendingLikes.Remove(ticket.TrackId);
        return true;
    }

    internal void DropLike(LikeTicket ticket) => TakeLikeTicket(ticket);

    internal bool CompleteLike(LikeTicket ticket, RadioSession? station, RadioOwnerContext owner,
        TrackInfo track, bool requestedLiked, bool actualLiked)
    {
        Synchronize(station, owner);
        if (!TakeLikeTicket(ticket) || track.Id != ticket.TrackId || requestedLiked != actualLiked) return false;
        if (requestedLiked && (!ticket.WasCurrent || station == null || IsAlreadyRepresented(station, track.Id))) return false;
        return SetReason(track, RadioMemoryReason.Liked, requestedLiked);
    }

    internal bool RecordRepeat(RadioSession? station, RadioOwnerContext owner, TrackInfo track)
    {
        Synchronize(station, owner);
        return station != null && _stationId != Guid.Empty && IsTrackCandidate(track) &&
            !IsAlreadyRepresented(station, track.Id) && SetReason(track, RadioMemoryReason.Repeated, true);
    }

    internal void SuppressTrack(RadioSession? station, RadioOwnerContext owner, string trackId)
    {
        Synchronize(station, owner);
        _tracks.RemoveAll(item => item.Source.Key == trackId);
        _pendingLikes.Remove(trackId);
    }

    // Reported after a successful library/liked-playlist operation. Only revoke evidence; never infer a like.
    internal bool RevokeUnliked(RadioSession? station, RadioOwnerContext owner, TrackInfo? updated = null)
    {
        Synchronize(station, owner);
        bool changed = false;
        foreach (var item in _tracks.ToArray())
        {
            if ((item.Reason & RadioMemoryReason.Liked) == 0 || _pendingLikes.ContainsKey(item.Source.Key)) continue;
            var track = item.Source.Tracks[0];
            if (updated != null && updated.Id != track.Id) continue;
            if (!(updated ?? track).IsLiked)
                changed |= SetReason(track, RadioMemoryReason.Liked, false);
        }
        return changed;
    }

    private bool SetReason(TrackInfo track, RadioMemoryReason reason, bool enabled)
    {
        int index = _tracks.FindIndex(item => item.Source.Key == track.Id);
        var existing = index < 0 ? null : _tracks[index];
        RadioMemoryReason old = existing?.Reason ?? 0;
        var combined = enabled ? old | reason : old & ~reason;
        if (combined == old) return false;
        if (index >= 0) _tracks.RemoveAt(index);
        if (combined != 0)
            _tracks.Insert(0, new(_stationId, RadioSource.Single(track), combined));
        if (_tracks.Count > 2) _tracks.RemoveAt(2);
        return true;
    }
}
