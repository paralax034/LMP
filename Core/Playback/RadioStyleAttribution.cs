using LMP.Core.Youtube.Music;

namespace LMP.Core.Playback;

/// <summary>One station lifetime, not a process-wide or persisted log of clicks or plays.</summary>
internal sealed class RadioStyleLedger(Guid stationId, RadioOwnerContext owner, TrackRegistry.OwnerScope scope)
{
    internal Guid StationId { get; } = stationId;
    internal RadioOwnerContext Owner { get; } = owner;
    internal TrackRegistry.OwnerScope Scope { get; } = scope;
    internal SemaphoreSlim WriteGate { get; } = new(1, 1);
    internal HashSet<string> Counted { get; } = new(StringComparer.Ordinal);
}

internal sealed class RadioStyleSelection
{
    internal RadioStyleLedger Ledger { get; }
    internal (string Codes, string? Label)[] Entries { get; }
    internal string? RetainedCurrentId { get; }
    private readonly string[] _codes;

    internal RadioStyleSelection(RadioStyleLedger ledger, IReadOnlyList<YtmFilterToken> filters, string? retainedCurrentId)
    {
        Ledger = ledger;
        RetainedCurrentId = retainedCurrentId;
        var canonical = filters.DistinctBy(static f => f.Code, StringComparer.Ordinal)
            .OrderBy(static f => f.Code, StringComparer.Ordinal).ToArray();
        _codes = canonical.Select(static f => f.Code).ToArray();
        Entries = new (string, string?)[canonical.Length + (canonical.Length > 1 ? 1 : 0)];
        for (int i = 0; i < canonical.Length; i++)
            Entries[i] = (canonical[i].Code, canonical[i].LocalizationKey == null ? canonical[i].FallbackLabel : null);
        if (canonical.Length > 1) Entries[^1] = (string.Join(",", _codes), null);
    }

    internal bool Matches(IReadOnlyList<YtmFilterToken> filters) =>
        filters.Count == _codes.Length && filters.All(f => Array.IndexOf(_codes, f.Code) >= 0);
}

/// <summary>Captured from the exact queue occurrence before metadata canonicalization.</summary>
internal sealed record RadioStylePlay(RadioStyleSelection Selection, TrackInfo Occurrence);

/// <summary>Owned by the queue lock. Missing or ambiguous provenance never becomes a preference.</summary>
internal sealed class RadioStyleAttribution
{
    private RadioStyleLedger? _ledger;
    private RadioStyleSelection? _selection;

    internal void Clear()
    {
        _ledger = null;
        _selection = null;
    }

    internal void Commit(RadioSession? station, TrackRegistry.OwnerScope scope, string? verifiedGaiaId,
        bool isAuthenticated, bool futureFullyReissued, string? retainedCurrentId)
    {
        if (station?.Owner is not { } owner) { Clear(); return; }
        if (_ledger == null || _ledger.StationId != station.StationId)
        {
            _ledger = new(station.StationId, owner, scope);
            _selection = null;
        }
        // Switching away and back does not rebind the old station to the new owner's generation.
        if (_ledger.Owner != owner || !ReferenceEquals(_ledger.Scope, scope) ||
            (owner.ProfileId ?? "guest") != scope.OwnerId || owner.IsAuthenticated != isAuthenticated ||
            !RadioDirectionStore.CanUseOwner(owner, verifiedGaiaId))
        {
            _selection = null;
            return;
        }
        if (station.ActiveFilters.Count == 0) _selection = null;
        else if (_selection == null || !_selection.Matches(station.ActiveFilters))
        {
            // A partial edit could retain future rows from the older style. Only strict replacement
            // or a new queue establishes provenance, excluding the previous current occurrence.
            _selection = futureFullyReissued ? new(_ledger, station.ActiveFilters, retainedCurrentId) : null;
        }
    }

    internal RadioStylePlay? Capture(RadioSession? station, IReadOnlyList<TrackInfo> queue,
        HashSet<TrackInfo> automatic, TrackInfo occurrence) =>
        _selection is { } selection && Eligible(selection, station, queue, automatic, occurrence)
            ? new(selection, occurrence) : null;

    internal bool StillAdmitted(RadioStylePlay play, RadioSession? station, IReadOnlyList<TrackInfo> queue,
        HashSet<TrackInfo> automatic) => ReferenceEquals(play.Selection, _selection) &&
        Eligible(play.Selection, station, queue, automatic, play.Occurrence);

    private static bool Eligible(RadioStyleSelection selection, RadioSession? station, IReadOnlyList<TrackInfo> queue,
        HashSet<TrackInfo> automatic, TrackInfo row)
    {
        if (station?.StationId != selection.Ledger.StationId || station.Owner != selection.Ledger.Owner ||
            row.Id == station.Anchor.SeedTrack.Id || row.Id == selection.RetainedCurrentId || !automatic.Contains(row))
            return false;
        int matches = 0;
        for (int i = 0; i < queue.Count; i++)
            if (queue[i].Id == row.Id && (!ReferenceEquals(queue[i], row) || ++matches > 1)) return false;
        return matches == 1;
    }
}
