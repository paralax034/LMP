namespace LMP.Core.Playback;

public sealed partial class PlaybackController
{
    private readonly RadioDirectionStore _directionStore = new(Path.Combine(G.Folder.Data, "RadioDirection"));
    private readonly SemaphoreSlim _directionIo = new(1, 1);
    private RadioDirectionSnapshot? _directionSnapshot;
    private TrackRegistry.OwnerScope? _directionScope;
    private RadioOwnerContext _directionOwner;
    private RadioSession? _directionDisplayStation;
    private RadioDirectionSnapshot? _directionDisplaySnapshot;
    private IReadOnlyList<RadioDirectionExclusion> _directionDisplay = [];
    private Dictionary<string, RadioDirectionExclusion> _directionDisplayByTrack = new(StringComparer.Ordinal);

    // DisplayId can temporarily be the email fallback. Do not create another durable identity for it.
    private bool DirectionOwnerResolved(RadioOwnerContext owner) => RadioDirectionStore.CanUseOwner(owner, _auth?.State.ActiveGaiaId);

    private TrackRegistry.OwnerScope? DirectionScopeLocked(RadioOwnerContext owner)
    {
        var scope = Volatile.Read(ref _lastOwnerProjection);
        return owner == RadioOwner && scope != null && (owner.ProfileId ?? "guest") == scope.OwnerId &&
            IsOwnerProjectionCurrent(scope) && DirectionOwnerResolved(owner) ? scope : null;
    }

    private bool HasDirectionReadResultLocked(RadioOwnerContext owner) =>
        _directionScope != null && _directionOwner == owner && ReferenceEquals(_directionScope, DirectionScopeLocked(owner));

    private RadioDirectionSnapshot? DirectionSnapshotLocked(RadioOwnerContext owner) =>
        HasDirectionReadResultLocked(owner) ? _directionSnapshot : null;

    private void ClearDirectionMemory()
    {
        lock (_radioGate)
        {
            _directionScope = null;
            Volatile.Write(ref _directionSnapshot, null);
            _directionDisplayStation = null;
            _directionDisplaySnapshot = null;
            _directionDisplay = [];
            _directionDisplayByTrack.Clear();
        }
    }

    // Load only this explicit radio owner's preferences, outside queue/radio locks.
    private async Task<bool> LoadDirectionMemoryAsync(RadioOwnerContext owner, CancellationToken ct)
    {
        lock (_radioGate)
        {
            if (HasDirectionReadResultLocked(owner)) return true;
            if (!DirectionOwnerResolved(owner)) return true;
        }
        string? path = _directionStore.GetPath(owner, _auth?.State.ActiveGaiaId);
        if (path == null) return true; // An unresolved login cannot use any owner's feedback.
        await _directionIo.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            TrackRegistry.OwnerScope? scope;
            lock (_radioGate)
            {
                scope = DirectionScopeLocked(owner);
                if (scope == null) return false;
                if (HasDirectionReadResultLocked(owner)) return true;
            }
            var snapshot = await Task.Run(() => _directionStore.ReadAsync(path, ct), ct).ConfigureAwait(false);
            lock (_radioGate)
            {
                if (ct.IsCancellationRequested || !ReferenceEquals(scope, DirectionScopeLocked(owner))) return false;
                _directionScope = scope;
                _directionOwner = owner;
                Volatile.Write(ref _directionSnapshot, snapshot);
                return true;
            }
        }
        finally { _directionIo.Release(); }
    }

    private IReadOnlyList<RadioDirectionExclusion> CaptureDirectionRowsLocked(RadioSession? station, RadioOwnerContext owner)
    {
        var snapshot = DirectionSnapshotLocked(owner);
        var scope = _directionScope;
        if (station == null || station.Owner != owner || scope == null || snapshot == null || snapshot.Entries.Count == 0)
            return [];
        if (ReferenceEquals(snapshot, _directionDisplaySnapshot) && _directionDisplayStation is { } displayStation &&
            displayStation.StationId == station.StationId && displayStation.Anchor.DirectionKey == station.Anchor.DirectionKey) return _directionDisplay;
        var anchor = station.Anchor;
        _directionDisplay = snapshot.Entries.Where(entry => entry.Key.SourceKey == anchor.DirectionKey)
            .Select(entry => new RadioDirectionExclusion(station, scope,
                new TrackInfo { Id = entry.Key.TrackId, Title = entry.Value }, anchor.DirectionKey, anchor.Title)).ToArray();
        _directionDisplayStation = station;
        _directionDisplaySnapshot = snapshot;
        _directionDisplayByTrack = _directionDisplay.ToDictionary(item => item.TrackId, StringComparer.Ordinal);
        return _directionDisplay;
    }

    private RadioDirectionExclusion? CaptureDirectionUndoRowLocked(RadioSession? station, RadioOwnerContext owner, string trackId) =>
        CaptureDirectionRowsLocked(station, owner).Count == 0 ? null : _directionDisplayByTrack.GetValueOrDefault(trackId);

    private RadioDirectionExclusionTicket? CaptureRadioDirectionExclusion(TrackInfo track, RadioSession? expectedStation)
    {
        lock (_radioGate)
        {
            var owner = RadioOwner;
            var scope = DirectionScopeLocked(owner);
            var snapshot = DirectionSnapshotLocked(owner);
            if (_disposed || expectedStation == null || scope == null || snapshot == null ||
                !RadioAnchor.IsUsableSeed(track)) return null;
            var live = _audio.CaptureRadioExclusion(track, expectedStation, owner, requireAutomatic: true);
            string key = expectedStation.Anchor.DirectionKey;
            return live == null || snapshot.Blocks(key, track.Id) ? null : new(scope, key, live);
        }
    }

    private async Task<RadioDirectionCommitResult> RememberDirectionCoreAsync(RadioDirectionExclusionTicket ticket,
        RadioNegativeTicket unified)
    {
        await _directionIo.WaitAsync().ConfigureAwait(false);
        bool persisted = false;
        try
        {
            RadioDirectionSnapshot next;
            RadioOwnerContext owner;
            string path;
            lock (_radioGate)
            {
                owner = RadioOwner;
                var current = CaptureRadioDirectionExclusion(ticket.Track, ticket.Station);
                if (!CanApplyNegativeLocked(unified) || current == null || ticket.Track.Id != ticket.TrackId ||
                    !ReferenceEquals(ticket.Scope, current.Scope) || !ReferenceEquals(ticket.Track, current.Track) ||
                    ticket.Live != current.Live || ticket.DirectionKey != current.DirectionKey)
                    return RadioDirectionCommitResult.Stale;
                var target = _directionStore.GetPath(owner, _auth?.State.ActiveGaiaId);
                if (target == null) return RadioDirectionCommitResult.Stale;
                path = target;
                next = DirectionSnapshotLocked(owner)!.Remember(ticket.DirectionKey, ticket.TrackId, ticket.Track.Title);
            }
            // This accepted decision belongs to the captured owner even if the user switches while I/O completes.
            await Task.Run(() => _directionStore.WriteAsync(path, next)).ConfigureAwait(false);
            persisted = true;
            lock (_radioGate)
            {
                if (ReferenceEquals(ticket.Scope, DirectionScopeLocked(owner)))
                {
                    _directionScope = ticket.Scope;
                    _directionOwner = owner;
                    Volatile.Write(ref _directionSnapshot, next);
                    _audio.UpdateDirectionMemory(owner, next, () => owner == RadioOwner && IsOwnerProjectionCurrent(ticket.Scope));
                    PublishRadio();
                }
            }
            return RadioDirectionCommitResult.Saved;
        }
        catch (Exception ex)
        {
            Log.Warn($"[Radio] Direction preference {(persisted ? "publication" : "write")} failed: {ex.GetType().Name}");
            return persisted ? RadioDirectionCommitResult.Saved : RadioDirectionCommitResult.Failed;
        }
        finally { _directionIo.Release(); }
    }

    private async Task<RadioDirectionCommitResult> UndoDirectionCoreAsync(RadioDirectionExclusion item,
        RadioNegativeUndoTicket unified)
    {
        await _directionIo.WaitAsync().ConfigureAwait(false);
        bool persisted = false;
        try
        {
            RadioDirectionSnapshot next;
            RadioOwnerContext owner;
            string path;
            lock (_radioGate)
            {
                owner = RadioOwner;
                if (_disposed || !ReferenceEquals(item.Scope, DirectionScopeLocked(owner)) ||
                    !CanApplyNegativeUndoLocked(unified) ||
                    !ReferenceEquals(CaptureDirectionUndoRowLocked(Station, owner, item.TrackId), item)) return RadioDirectionCommitResult.Stale;
                var target = _directionStore.GetPath(owner, _auth?.State.ActiveGaiaId);
                if (target == null) return RadioDirectionCommitResult.Stale;
                path = target;
                next = DirectionSnapshotLocked(owner)!.Forget(item.DirectionKey, item.TrackId);
            }
            await Task.Run(() => _directionStore.WriteAsync(path, next)).ConfigureAwait(false);
            persisted = true;
            lock (_radioGate)
            {
                if (ReferenceEquals(item.Scope, DirectionScopeLocked(owner)))
                {
                    _directionScope = item.Scope;
                    _directionOwner = owner;
                    Volatile.Write(ref _directionSnapshot, next);
                    _audio.UpdateDirectionMemory(owner, next, () => owner == RadioOwner && IsOwnerProjectionCurrent(item.Scope));
                    PublishRadio();
                }
            }
            return RadioDirectionCommitResult.Saved;
        }
        catch (Exception ex)
        {
            Log.Warn($"[Radio] Direction preference undo {(persisted ? "publication" : "write")} failed: {ex.GetType().Name}");
            return persisted ? RadioDirectionCommitResult.Saved : RadioDirectionCommitResult.Failed;
        }
        finally { _directionIo.Release(); }
    }
}
