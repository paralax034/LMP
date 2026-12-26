using System.Security.Cryptography;
using System.Text;

namespace LMP.Core.Playback;

internal readonly record struct RadioDirectionPair(string SourceKey, string TrackId);

/// <summary>Immutable owner-local explicit feedback. A pair is a decision, not a counted vote.</summary>
internal sealed class RadioDirectionSnapshot(Dictionary<RadioDirectionPair, string> entries)
{
    internal static readonly RadioDirectionSnapshot Empty = new([]);
    internal IReadOnlyDictionary<RadioDirectionPair, string> Entries => entries;

    internal bool Blocks(string? sourceKey, string trackId) => sourceKey != null && entries.ContainsKey(new(sourceKey, trackId));

    internal RadioDirectionSnapshot Remember(string directionKey, string trackId, string title)
    {
        var next = new Dictionary<RadioDirectionPair, string>(entries);
        next.TryAdd(new(directionKey, trackId), title);
        return next.Count == entries.Count ? this : new(next);
    }

    internal RadioDirectionSnapshot Forget(string directionKey, string trackId)
    {
        var next = new Dictionary<RadioDirectionPair, string>(entries);
        next.Remove(new(directionKey, trackId));
        return next.Count == entries.Count ? this : new(next);
    }
}

/// <summary>One separate atomic preferences file per owner, without credentials or raw account IDs.</summary>
internal sealed class RadioDirectionStore(string directory)
{
    private const int Version = 1;
    private const int EntryLimit = 20_000;
    private const int FileLimit = 16 * 1024 * 1024;

    internal static bool CanUseOwner(RadioOwnerContext owner, string? verifiedGaiaId) => owner.IsAuthenticated
        ? !string.IsNullOrWhiteSpace(verifiedGaiaId) && verifiedGaiaId != "guest" && owner.ProfileId == verifiedGaiaId
        : owner.ProfileId is null or "guest";

    internal string? GetPath(RadioOwnerContext owner, string? verifiedGaiaId)
    {
        if (!CanUseOwner(owner, verifiedGaiaId)) return null;
        if (!owner.IsAuthenticated)
            return Path.Combine(directory, "guest.bin");
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("radio-direction:" + owner.ProfileId)));
        return Path.Combine(directory, key + ".bin");
    }

    // Null means unreadable, not empty: never write new preferences over an unreadable file.
    internal async Task<RadioDirectionSnapshot?> ReadAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (new FileInfo(path).Length > FileLimit) throw new InvalidDataException("Radio direction memory is too large.");
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            return Decode(bytes);
        }
        catch (FileNotFoundException) { return RadioDirectionSnapshot.Empty; }
        catch (DirectoryNotFoundException) { return RadioDirectionSnapshot.Empty; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or FormatException)
        {
            ct.ThrowIfCancellationRequested();
            Log.Warn($"[Radio] Direction preferences unavailable: {ex.GetType().Name}");
            return null;
        }
    }

    internal Task WriteAsync(string path, RadioDirectionSnapshot snapshot) =>
        AtomicFile.WriteBytesAsync(path, Encode(snapshot), createBackup: false);

    internal static byte[] Encode(RadioDirectionSnapshot snapshot)
    {
        if (snapshot.Entries.Count > EntryLimit) throw new InvalidDataException("Radio direction memory limit reached.");
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        writer.Write(Version);
        writer.Write(snapshot.Entries.Count);
        foreach (var (pair, title) in snapshot.Entries)
        {
            writer.Write(pair.SourceKey);
            writer.Write(pair.TrackId);
            writer.Write(title);
        }
        writer.Flush();
        if (buffer.Length > FileLimit) throw new InvalidDataException("Radio direction memory limit reached.");
        return buffer.ToArray();
    }

    internal static RadioDirectionSnapshot Decode(byte[] bytes)
    {
        if (bytes.Length > FileLimit) throw new InvalidDataException("Radio direction memory is too large.");
        using var buffer = new MemoryStream(bytes, writable: false);
        using var reader = new BinaryReader(buffer, Encoding.UTF8);
        if (reader.ReadInt32() != Version) throw new InvalidDataException("Unsupported radio direction memory format.");
        int count = reader.ReadInt32();
        if (count is < 0 or > EntryLimit) throw new InvalidDataException("Invalid radio direction memory count.");
        var entries = new Dictionary<RadioDirectionPair, string>();
        for (int i = 0; i < count; i++)
        {
            string key = reader.ReadString(), id = reader.ReadString(), title = reader.ReadString();
            if (string.IsNullOrEmpty(key) || !id.StartsWith(Youtube.Utils.YoutubeIdHelper.VideoIdPrefix, StringComparison.Ordinal) || !Youtube.Videos.VideoId.IsValid(Youtube.Utils.YoutubeIdHelper.ExtractRawIdSpan(id)) || !entries.TryAdd(new(key, id), title))
                throw new InvalidDataException("Invalid radio direction memory entry.");
        }
        if (buffer.Position != buffer.Length) throw new InvalidDataException("Invalid radio direction memory data.");
        return new(entries);
    }
}

internal sealed class RadioDirectionExclusionTicket
{
    internal RadioDirectionExclusionTicket(TrackRegistry.OwnerScope scope, string directionKey, RadioExclusionTicket live)
    {
        Scope = scope; DirectionKey = directionKey; Live = live;
    }

    internal RadioSession Station => Live.Station;
    internal TrackRegistry.OwnerScope Scope { get; }
    internal TrackInfo Track => Live.Track;
    internal string TrackId => Live.TrackId;
    internal string DirectionKey { get; }
    internal RadioExclusionTicket Live { get; }
}

public sealed class RadioDirectionExclusion
{
    internal RadioDirectionExclusion(RadioSession station, TrackRegistry.OwnerScope scope, TrackInfo track, string directionKey, string directionTitle)
    {
        Station = station; Scope = scope; Track = track; TrackId = track.Id; DirectionKey = directionKey; SourceTitles = [directionTitle];
    }

    internal RadioSession Station { get; }
    internal TrackRegistry.OwnerScope Scope { get; }
    internal string DirectionKey { get; }
    public TrackInfo Track { get; }
    public string TrackId { get; }
    public string Title => Track.Title;
    public IReadOnlyList<string> SourceTitles { get; }
}

public enum RadioNegativeResult { Stale, Temporary, Remembered, TemporaryAfterWriteFailure, WriteFailed }
public enum RadioNegativeUndoResult { Stale, Restored, WriteFailed }
internal enum RadioDirectionCommitResult { Stale, Saved, Failed }

/// <summary>One negative gesture, with optional proven durable lineage.</summary>
public sealed class RadioNegativeTicket
{
    internal RadioNegativeTicket(RadioExclusionTicket live, RadioDirectionExclusionTicket? remembered,
        TrackRegistry.OwnerScope? scope)
    {
        Live = live; Remembered = remembered; Scope = scope;
    }

    internal RadioExclusionTicket Live { get; }
    internal RadioDirectionExclusionTicket? Remembered { get; }
    internal TrackRegistry.OwnerScope? Scope { get; }
    public RadioSession Station => Live.Station;
    public RadioOwnerContext Owner => Live.Owner;
    public string TrackId => Live.TrackId;
    public bool WasCurrent => Live.WasCurrent;
    public bool CanRemember => Remembered != null;
}

/// <summary>Exact records captured from a single merged history row; never a new lookup on click.</summary>
public sealed class RadioNegativeUndoTicket
{
    internal RadioNegativeUndoTicket(RadioSession station, RadioOwnerContext owner, TrackRegistry.OwnerScope? scope,
        RadioExcludedTrack? temporary, RadioDirectionExclusion? remembered)
    {
        StationId = station.StationId; Owner = owner; Scope = scope; Temporary = temporary; Remembered = remembered;
    }

    internal Guid StationId { get; }
    internal RadioOwnerContext Owner { get; }
    internal TrackRegistry.OwnerScope? Scope { get; }
    internal RadioExcludedTrack? Temporary { get; }
    internal RadioDirectionExclusion? Remembered { get; }
}

internal static class RadioNegativePolicy
{
    // Null is part of the displayed scope. A newly arrived counterpart must first be visible
    // to the user rather than being silently included in a stale row's undo gesture.
    internal static bool MatchesUndoSnapshot(RadioExcludedTrack? displayedTemporary, RadioDirectionExclusion? displayedRemembered,
        RadioExcludedTrack? actualTemporary, RadioDirectionExclusion? actualRemembered) =>
        ReferenceEquals(displayedTemporary, actualTemporary) && ReferenceEquals(displayedRemembered, actualRemembered) &&
        (actualTemporary != null || actualRemembered != null);

    internal static async Task<RadioNegativeResult> ApplyAsync(Func<Task<RadioDirectionCommitResult>>? remember,
        Func<Task<bool>> excludeExact)
    {
        if (remember == null)
            return await excludeExact().ConfigureAwait(false) ? RadioNegativeResult.Temporary : RadioNegativeResult.Stale;
        var saved = await remember().ConfigureAwait(false);
        if (saved == RadioDirectionCommitResult.Stale) return RadioNegativeResult.Stale;
        // A successful durable write is accepted even if navigation revoked the old occurrence meanwhile.
        bool excluded = await excludeExact().ConfigureAwait(false);
        return saved == RadioDirectionCommitResult.Saved ? RadioNegativeResult.Remembered :
            excluded ? RadioNegativeResult.TemporaryAfterWriteFailure : RadioNegativeResult.WriteFailed;
    }

    internal static async Task<RadioNegativeUndoResult> UndoAsync(Func<Task<RadioDirectionCommitResult>>? forget,
        Func<bool> undoExact)
    {
        if (forget == null) return undoExact() ? RadioNegativeUndoResult.Restored : RadioNegativeUndoResult.Stale;
        var saved = await forget().ConfigureAwait(false);
        if (saved == RadioDirectionCommitResult.Stale) return RadioNegativeUndoResult.Stale;
        if (saved == RadioDirectionCommitResult.Failed) return RadioNegativeUndoResult.WriteFailed;
        // The temporary record may already have expired. Never discover and undo a replacement record.
        undoExact();
        return RadioNegativeUndoResult.Restored;
    }
}
