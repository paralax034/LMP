namespace LMP.Core.Models;

/// <summary>
/// Reason why a playback session started.
/// </summary>
public enum PlayStartReason : byte
{
    ManualClick = 0,
    AutoNext = 1,
    Prev = 2,
    Repeat = 3,
    Restored = 4
}

/// <summary>
/// Reason why a playback session ended.
/// </summary>
public enum PlayEndReason : byte
{
    NaturalEnd = 0,
    UserNext = 1,
    UserPrev = 2,
    UserSwitch = 3,
    UserStop = 4,
    AppExit = 5,
    LongPause = 6,
    Error = 7
}

/// <summary>
/// Classified factual outcome of a playback session.
/// </summary>
public enum PlayOutcome : byte
{
    Completed = 0,
    SkippedEarly = 1,
    SkippedMid = 2,
    Interrupted = 3,
    Error = 4
}

/// <summary>
/// High-level surface or context from which playback originated.
/// </summary>
public enum PlaySource : byte
{
    Unknown = 0,
    Liked = 1,
    Playlist = 2,
    Search = 3,
    Radio = 4,
    Queue = 5,
    History = 6,
    Local = 7,
    Stats = 8
}

/// <summary>
/// Underlying media delivery medium used for playback.
/// </summary>
public enum PlaybackMedium : byte
{
    Network = 0,
    DiskCache = 1,
    LocalFile = 2
}

/// <summary>
/// Bitmask flags attached to a recorded playback session.
/// </summary>
[Flags]
public enum PlaySessionFlags : int
{
    None = 0,
    HadPositiveAction = 1 << 0,
    WasBurstNavigation = 1 << 1,
    IsLiveStream = 1 << 2
}

/// <summary>
/// Immutable factual record stored in the <c>PlaySessions</c> table.
/// </summary>
public sealed record PlaySessionRecord
{
    public long Id { get; init; }
    public string OwnerId { get; init; } = string.Empty;
    public string TrackId { get; init; } = string.Empty;
    public long StartedAtUnixMs { get; init; }
    public long EndedAtUnixMs { get; init; }
    public int LocalOffsetMinutes { get; init; }
    public long PlayedMs { get; init; }
    public long DurationMs { get; init; }
    public long MaxPositionMs { get; init; }
    public int SeekBackCount { get; init; }
    public PlayStartReason StartReason { get; init; }
    public PlayEndReason EndReason { get; init; }
    public PlayOutcome Outcome { get; init; }
    public PlaySource Source { get; init; }
    public string? SourceId { get; init; }
    public PlaybackMedium PlaybackMedium { get; init; }
    public PlaySessionFlags Flags { get; init; }
}

/// <summary>
/// Purely factual materialized projection per <c>(OwnerId, TrackId)</c> stored in <c>TrackStats</c>.
/// </summary>
public sealed record TrackStatsRecord
{
    public string OwnerId { get; init; } = string.Empty;
    public string TrackId { get; init; } = string.Empty;
    public long TotalPlayedMs { get; init; }
    public int ValidPlayCount { get; init; }
    public int ManualPlayCount { get; init; }
    public int AutoEarlySkipCount { get; init; }
    public int ConsecutiveEarlySkips { get; init; }
    public int TotalSeekBacks { get; init; }
    public long FirstPlayedUtcMs { get; init; }
    public long LastPlayedUtcMs { get; init; }
    public long? LastCompletedUtcMs { get; init; }
    public long? LastSkippedUtcMs { get; init; }
    public long? LastUnlikedUtcMs { get; init; }
    public bool IsExcludedFromStats { get; init; }
}

/// <summary>
/// Aggregated per-track listening facts for a UTC time period joined with <c>Tracks</c> metadata.
/// </summary>
public sealed record PeriodTrackAggregate(
    string TrackId,
    string Title,
    string Author,
    string? ChannelId,
    string ThumbnailUrl,
    long DurationTicks,
    long TotalPlayedMs,
    int SessionCount,
    int CompletedCount,
    int ManualPlayCount,
    int SeekBackCount,
    long LastPlayedUtcMs,
    bool IsExcludedFromStats);

/// <summary>
/// Local-hour listening distribution bucket (0–23).
/// </summary>
public readonly record struct HourlyListeningBucket(
    int LocalHour,
    long TotalPlayedMs,
    int SessionCount,
    int CompletedCount);

/// <summary>
/// Local-calendar-day listening activity bucket (<c>YYYY-MM-DD</c>).
/// </summary>
public sealed record DailyListeningBucket(
    string LocalDate,
    long TotalPlayedMs,
    int SessionCount,
    int CompletedCount);

/// <summary>
/// C#-folded artist listening summary normalized with <see cref="StringComparer.OrdinalIgnoreCase"/>
/// and stripped of YouTube <c>" - Topic"</c> suffixes.
/// </summary>
public sealed record ArtistListeningSummary(
    string NormalizedKey,
    string DisplayName,
    long TotalPlayedMs,
    int CompletedCount,
    int SessionCount,
    int UniqueTrackCount,
    long LastPlayedUtcMs);

/// <summary>
/// Top-track listening summary for a selected time window.
/// </summary>
public sealed record TrackListeningSummary(
    string TrackId,
    string Title,
    string Author,
    string ThumbnailUrl,
    long TotalPlayedMs,
    int CompletedCount,
    int SessionCount,
    int ManualPlayCount,
    int SeekBackCount,
    long LastPlayedUtcMs);