namespace LMP.Core.Playback;

public sealed partial class PlaybackController
{
    private readonly HashSet<(Guid StationId, string TrackId)> _pendingRadioNegatives = [];

    public RadioNegativeTicket? CaptureRadioNegative(TrackInfo track, RadioSession? expectedStation)
    {
        lock (_radioGate)
        {
            var owner = RadioOwner;
            var scope = Volatile.Read(ref _lastOwnerProjection);
            if (expectedStation == null || !IsRadioOwnerCurrent(owner, scope) ||
                _pendingRadioNegatives.Contains((expectedStation.StationId, track.Id)))
                return null;
            var live = _audio.CaptureRadioExclusion(track, expectedStation, owner, requireAutomatic: true);
            if (live == null) return null;
            var remembered = CaptureRadioDirectionExclusion(live.Track, expectedStation);
            if (remembered != null && remembered.Live != live) return null;
            return new(live, remembered, scope);
        }
    }

    private bool CanApplyNegativeLocked(RadioNegativeTicket ticket) => IsRadioOwnerCurrent(ticket.Owner, ticket.Scope) &&
        _audio.CaptureRadioExclusion(ticket.Live.Track, ticket.Station, ticket.Owner, requireAutomatic: true) == ticket.Live;

    public async Task<RadioNegativeResult> ApplyRadioNegativeAsync(RadioNegativeTicket ticket)
    {
        var key = (ticket.Station.StationId, ticket.TrackId);
        lock (_radioGate)
            if (!CanApplyNegativeLocked(ticket) || !_pendingRadioNegatives.Add(key)) return RadioNegativeResult.Stale;
        try
        {
            return await RadioNegativePolicy.ApplyAsync(ticket.Remembered is { } remembered ? () => RememberDirectionCoreAsync(remembered, ticket) : null,
                () => ApplyTemporaryNegativeAsync(ticket)).ConfigureAwait(false);
        }
        finally
        {
            lock (_radioGate)
            {
                _pendingRadioNegatives.Remove(key);
                if (!_disposed) PublishRadio();
            }
        }
    }

    private async Task<bool> ApplyTemporaryNegativeAsync(RadioNegativeTicket ticket)
    {
        Task<PlaybackEngine.RadioCurrentExclusionResult> operation;
        lock (_radioGate)
        {
            if (!CanApplyNegativeLocked(ticket)) return false;
            bool IsCurrent() => IsRadioOwnerCurrent(ticket.Owner, ticket.Scope);
            if (!ticket.WasCurrent)
            {
                if (!_audio.TryExcludeRadioTrack(ticket.Live, IsCurrent, out int refillTarget, requireAutomatic: true)) return false;
                CompleteRadioExclusionLocked(ticket.Live, refillTarget);
                return true;
            }
            // A current-track negative is still handled by the existing queue actor, including
            // its live playback-session/next-track checks. The action never starts a new station.
            long intent = _radioIntent;
            operation = _audio.QueueCurrentRadioExclusionAsync(ticket.Live, () => IsCurrent() && intent == Volatile.Read(ref _radioIntent));
        }
        var result = await operation.ConfigureAwait(false);
        lock (_radioGate)
        {
            if (!_disposed)
            {
                if (result.Accepted) CompleteRadioExclusionLocked(ticket.Live, result.RefillTarget);
                else PublishRadio();
            }
        }
        return result.Accepted;
    }

    public RadioNegativeUndoTicket? CaptureRadioNegativeUndo(RadioExcludedTrack? temporary, RadioDirectionExclusion? remembered)
    {
        lock (_radioGate)
        {
            var owner = RadioOwner;
            var scope = Volatile.Read(ref _lastOwnerProjection);
            var station = Station;
            string? id = temporary?.TrackId ?? remembered?.TrackId;
            if (station == null || station.Owner != owner || id == null || !IsRadioOwnerCurrent(owner, scope) ||
                (remembered != null && remembered.TrackId != id) || _pendingRadioNegatives.Contains((station.StationId, id))) return null;
            var actualTemporary = _audio.CaptureRadioUndoTrack(station, owner, id);
            var actualRemembered = CaptureDirectionUndoRowLocked(station, owner, id);
            if (!RadioNegativePolicy.MatchesUndoSnapshot(temporary, remembered, actualTemporary, actualRemembered)) return null;
            // A single displayed row may represent both decisions. Capture both now, not on undo.
            return new(station, owner, scope, actualTemporary, actualRemembered);
        }
    }

    private bool CanApplyNegativeUndoLocked(RadioNegativeUndoTicket ticket) => IsRadioOwnerCurrent(ticket.Owner, ticket.Scope) &&
        Station is { } station && station.StationId == ticket.StationId && station.Owner == ticket.Owner &&
        !_pendingRadioNegatives.Contains((ticket.StationId, ticket.Temporary?.TrackId ?? ticket.Remembered!.TrackId));

    public Task<RadioNegativeUndoResult> UndoRadioNegativeAsync(RadioNegativeUndoTicket ticket) =>
        RadioNegativePolicy.UndoAsync(ticket.Remembered is { } remembered ? () => UndoDirectionCoreAsync(remembered, ticket) : null,
            () => UndoTemporaryNegative(ticket));

    private bool UndoTemporaryNegative(RadioNegativeUndoTicket ticket)
    {
        lock (_radioGate)
        {
            if (ticket.Temporary == null || !CanApplyNegativeUndoLocked(ticket) ||
                !_audio.TryUndoRadioExclusion(ticket.Temporary, () => IsRadioOwnerCurrent(ticket.Owner, ticket.Scope))) return false;
            PublishRadio();
            return true;
        }
    }
}
