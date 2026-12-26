namespace LMP.Core.Playback;

/// <summary>The station and seed captured at menu open. Only queue targets protect an occurrence.</summary>
public sealed record RadioTuneTarget(PlaybackController.RadioIntent Intent, TrackInfo Occurrence, string TrackId,
    long ReplaceSequence, int? PlayingSession)
{
    internal bool IsExternal { get; init; }
    internal TrackInfo? ProtectedOccurrence => IsExternal ? null : Occurrence;
    internal TrackRegistry.OwnerScope? OwnerScope { get; init; }

    internal bool IsLive(RadioSession? station, long sequence, IReadOnlyList<TrackInfo> queue,
        int currentIndex, string? playingId, int playbackSession)
    {
        if (sequence != ReplaceSequence || !ReferenceEquals(Intent.CommittedStation, station) ||
            station == null || station.Owner != Intent.Owner || Occurrence.Id != TrackId ||
            (uint)currentIndex >= (uint)queue.Count || queue[currentIndex].Id != playingId) return false;
        // A playlist/search seed is metadata only. It must never pin a queue row by matching ID.
        if (IsExternal) return PlayingSession == null && RadioAnchor.IsUsableSeed(Occurrence);
        if (PlayingSession is { } session && (session != playbackSession ||
            !ReferenceEquals(queue[currentIndex], Occurrence))) return false;
        int matches = 0;
        for (int i = 0; i < queue.Count; i++)
            if (ReferenceEquals(queue[i], Occurrence) && ++matches > 1) return false;
        return matches == 1;
    }

    // A projected row can differ from the raw queue object. Only capture by ID if unique;
    // after capture, never resolve the ID again or substitute a new row on a late click.
    internal static TrackInfo? ResolveOccurrence(TrackInfo displayed, IReadOnlyList<TrackInfo> queue)
    {
        TrackInfo? candidate = null;
        int byId = 0, byReference = 0;
        for (int i = 0; i < queue.Count; i++)
        {
            var row = queue[i];
            if (row.Id != displayed.Id) continue;
            byId++;
            candidate = row;
            if (ReferenceEquals(row, displayed)) byReference++;
        }
        return byReference == 1 ? displayed : byId == 1 ? candidate : null;
    }
}

internal enum RadioTuneState { Unavailable, Ready, AlreadySeed, StationOnlyStyle }
