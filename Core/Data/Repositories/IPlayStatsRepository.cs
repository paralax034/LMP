namespace LMP.Core.Data.Repositories;

/// <summary>
/// Persistence contract for factual listening sessions (<c>PlaySessions</c>)
/// and their rebuildable per-track projection (<c>TrackStats</c>).
/// </summary>
public interface IPlayStatsRepository
{
    /// <summary>
    /// Atomically inserts a track snapshot (if missing), records the playback session,
    /// and updates the materialized <c>TrackStats</c> row in a single SQLite transaction.
    /// </summary>
    Task RecordSessionAsync(TrackInfo trackSnapshot, PlaySessionRecord session, CancellationToken ct = default);

    /// <summary>
    /// Sets whether a track is excluded from listening statistics while preserving its historical sessions.
    /// </summary>
    Task SetTrackExcludedAsync(string ownerId, string trackId, bool excluded, CancellationToken ct = default);

    /// <summary>
    /// Deletes sessions for <paramref name="ownerId"/> within <c>[fromUtcMs, toUtcMs]</c>
    /// and atomically rebuilds <c>TrackStats</c> while preserving exclusion and unlike flags.
    /// </summary>
    Task<int> DeleteSessionsInRangeAsync(string ownerId, long fromUtcMs, long toUtcMs, CancellationToken ct = default);

    /// <summary>
    /// Deletes all sessions for a specific track and atomically rebuilds <c>TrackStats</c> for <paramref
    /// name="ownerId"/>.
    /// </summary>
    Task<int> DeleteTrackHistoryAsync(string ownerId, string trackId, CancellationToken ct = default);

    /// <summary>
    /// Deletes all sessions for <paramref name="ownerId"/> and rebuilds <c>TrackStats</c>
    /// while preserving <c>IsExcludedFromStats</c> and <c>LastUnlikedUtcMs</c>.
    /// </summary>
    Task<int> ClearOwnerStatsAsync(string ownerId, CancellationToken ct = default);

    /// <summary>
    /// Recomputes <c>TrackStats</c> for <paramref name="ownerId"/> strictly from <c>PlaySessions</c>,
    /// preserving <c>IsExcludedFromStats</c> and <c>LastUnlikedUtcMs</c>.
    /// </summary>
    Task RebuildTrackStatsAsync(string ownerId, CancellationToken ct = default);

    Task<TrackStatsRecord?> GetTrackStatsAsync(string ownerId, string trackId, CancellationToken ct = default);

    Task<Dictionary<string, TrackStatsRecord>> GetTrackStatsBatchAsync(
        string ownerId,
        IEnumerable<string> trackIds,
        CancellationToken ct = default);

    Task<List<TrackStatsRecord>> GetAllTrackStatsAsync(string ownerId, CancellationToken ct = default);

    Task<List<PlaySessionRecord>> GetRecentSessionsAsync(
        string ownerId,
        int limit = 200,
        CancellationToken ct = default);

    Task<List<PeriodTrackAggregate>> GetPeriodTrackAggregatesAsync(
        string ownerId,
        long fromUtcMs,
        long toUtcMs,
        bool includeExcluded = false,
        CancellationToken ct = default);

    /// <summary>Returns the ranked, eligible radio seed projection for one listening period.</summary>
    Task<List<PeriodTrackAggregate>> GetTopRadioSeedsAsync(
        string ownerId, long fromUtcMs, long toUtcMs, int limit, CancellationToken ct = default);
    Task<List<HourlyListeningBucket>> GetHourlyDistributionAsync(
        string ownerId,
        long fromUtcMs,
        long toUtcMs,
        bool includeExcluded = false,
        CancellationToken ct = default);

    Task<List<DailyListeningBucket>> GetDailyActivityAsync(
        string ownerId,
        long fromUtcMs,
        long toUtcMs,
        bool includeExcluded = false,
        CancellationToken ct = default);
}