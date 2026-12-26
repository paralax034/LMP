using LMP.Core.Data.Repositories;

namespace LMP.Core.Library;

/// <summary>
/// High-level cached read/query facade over listening analytics for future Radio (#29),
/// Statistics UI (#65), and Discord RPC (#66) consumers.
/// </summary>
public sealed class ListeningAnalyticsService : IDisposable
{
    private readonly IPlayStatsRepository _repository;
    private readonly CookieAuthService _auth;
    private readonly PlaybackEngine? _audio;
    private readonly PlaybackSessionTracker? _tracker;

    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, int> _playCountCache = new(StringComparer.Ordinal);
    private string _cachedOwnerId;
    private long _cacheVersion;
    private int _disposed;

    private string CurrentOwnerId => _auth.State.DisplayId;

    /// <summary>
    /// Controls whether the current session suppresses listening history persistence.
    /// </summary>
    public bool IsIncognitoSession
    {
        get => _tracker?.IsIncognitoSession == true;
        set
        {
            _tracker?.IsIncognitoSession = value;
        }
    }

    public ListeningAnalyticsService(
        IPlayStatsRepository repository,
        CookieAuthService auth,
        PlaybackEngine? audio = null,
        PlaybackSessionTracker? tracker = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(auth);

        _repository = repository;
        _auth = auth;
        _audio = audio;
        _tracker = tracker;
        _cachedOwnerId = _auth.State.DisplayId;

        _auth.OnAuthStateChanged += InvalidateCache;
        _tracker?.OnSessionPersisted += HandleSessionPersisted;
    }

    /// <summary>
    /// Returns the cached valid play count for <paramref name="trackId"/> if already warm in memory (zero DB I/O).
    /// </summary>
    public bool TryGetCachedTrackPlayCount(string trackId, out int validPlayCount)
    {
        validPlayCount = 0;
        if (string.IsNullOrEmpty(trackId))
            return false;

        string ownerId = CurrentOwnerId;
        lock (_cacheLock)
        {
            if (!string.Equals(_cachedOwnerId, ownerId, StringComparison.Ordinal))
                return false;

            return _playCountCache.TryGetValue(trackId, out validPlayCount);
        }
    }

    public async Task<int> GetTrackPlayCountAsync(string trackId, CancellationToken ct = default)
    {
        var stats = await GetTrackStatsAsync(trackId, ct).ConfigureAwait(false);
        return stats?.ValidPlayCount ?? 0;
    }

    public async Task<TrackStatsRecord?> GetTrackStatsAsync(string trackId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(trackId))
            return null;

        _audio?.FlushLongPausedSessionIfNeeded();

        string ownerId = CurrentOwnerId;
        long versionSnapshot;

        lock (_cacheLock)
        {
            EnsureCacheOwnerLocked(ownerId);
            versionSnapshot = _cacheVersion;
        }

        var loaded = await _repository.GetTrackStatsAsync(ownerId, trackId, ct).ConfigureAwait(false);

        lock (_cacheLock)
        {
            if (_cacheVersion == versionSnapshot && string.Equals(_cachedOwnerId, ownerId, StringComparison.Ordinal))
                _playCountCache[trackId] = loaded?.ValidPlayCount ?? 0;
        }

        return loaded;
    }

    public async Task<Dictionary<string, TrackStatsRecord>> GetTrackStatsBatchAsync(
        IEnumerable<string> trackIds,
        CancellationToken ct = default)
    {
        _audio?.FlushLongPausedSessionIfNeeded();

        string ownerId = CurrentOwnerId;
        long versionSnapshot;
        lock (_cacheLock)
        {
            EnsureCacheOwnerLocked(ownerId);
            versionSnapshot = _cacheVersion;
        }

        var loaded = await _repository.GetTrackStatsBatchAsync(ownerId, trackIds, ct).ConfigureAwait(false);

        lock (_cacheLock)
        {
            if (_cacheVersion == versionSnapshot && string.Equals(_cachedOwnerId, ownerId, StringComparison.Ordinal))
            {
                foreach (var pair in loaded)
                    _playCountCache[pair.Key] = pair.Value.ValidPlayCount;
            }
        }

        return loaded;
    }

    public Task<List<PlaySessionRecord>> GetRecentSessionsAsync(int limit = 200, CancellationToken ct = default)
    {
        _audio?.FlushLongPausedSessionIfNeeded();
        return _repository.GetRecentSessionsAsync(CurrentOwnerId, limit, ct);
    }

    internal event Action? StatisticsChanged;

    // Radio ranks by valid plays, independently of the listening-time leaderboard.
    internal Task<List<PeriodTrackAggregate>> GetRadioCandidatesAsync(long fromUtcMs, long toUtcMs, CancellationToken ct = default) =>
        _repository.GetTopRadioSeedsAsync(CurrentOwnerId, fromUtcMs, toUtcMs, limit: 20, ct);

#if DEBUG
    // Reference implementation for parity tests and the synthetic before/after benchmark.
    internal static void RankRadioCandidates(List<PeriodTrackAggregate> rows)
    {
        rows.RemoveAll(static row => row.CompletedCount <= 0 || row.IsExcludedFromStats ||
            string.IsNullOrWhiteSpace(row.Title) || !RadioAnchor.IsUsableSeedId(row.TrackId));
        rows.Sort(static (a, b) =>
        {
            int plays = b.CompletedCount.CompareTo(a.CompletedCount);
            if (plays != 0) return plays;
            int recent = b.LastPlayedUtcMs.CompareTo(a.LastPlayedUtcMs);
            return recent != 0 ? recent : string.CompareOrdinal(a.TrackId, b.TrackId);
        });
    }

#endif

    public async Task<List<TrackListeningSummary>> GetTopTracksAsync(
        long fromUtcMs,
        long toUtcMs,
        int limit = 50,
        CancellationToken ct = default)
    {
        if (limit <= 0)
            return [];

        _audio?.FlushLongPausedSessionIfNeeded();
        var aggregates = await _repository
            .GetPeriodTrackAggregatesAsync(CurrentOwnerId, fromUtcMs, toUtcMs, includeExcluded: false, ct)
            .ConfigureAwait(false);

        int count = Math.Min(aggregates.Count, limit);
        var result = new List<TrackListeningSummary>(count);
        for (int i = 0; i < count; i++)
        {
            var a = aggregates[i];
            result.Add(new TrackListeningSummary(
                TrackId: a.TrackId,
                Title: a.Title,
                Author: a.Author,
                ThumbnailUrl: a.ThumbnailUrl,
                TotalPlayedMs: a.TotalPlayedMs,
                CompletedCount: a.CompletedCount,
                SessionCount: a.SessionCount,
                ManualPlayCount: a.ManualPlayCount,
                SeekBackCount: a.SeekBackCount,
                LastPlayedUtcMs: a.LastPlayedUtcMs));
        }

        return result;
    }

    /// <summary>
    /// Computes top artists in C# with Unicode <see cref="StringComparer.OrdinalIgnoreCase"/> folding
    /// and YouTube <c>" - Topic"</c> suffix removal (never using SQLite ASCII-only <c>LOWER()</c>).
    /// </summary>
    public async Task<List<ArtistListeningSummary>> GetTopArtistsAsync(
        long fromUtcMs,
        long toUtcMs,
        int limit = 50,
        CancellationToken ct = default)
    {
        if (limit <= 0)
            return [];

        _audio?.FlushLongPausedSessionIfNeeded();
        var aggregates = await _repository
            .GetPeriodTrackAggregatesAsync(CurrentOwnerId, fromUtcMs, toUtcMs, includeExcluded: false, ct)
            .ConfigureAwait(false);

        return PlaySessionClassifier.AggregateArtists(aggregates, limit);
    }

    /// <summary>
    /// Returns frequently completed tracks that have not been played recently and were not unliked.
    /// </summary>
    public async Task<List<TrackStatsRecord>> GetForgottenGemsAsync(
        int minValidPlays = 3,
        int minDaysSinceLastPlay = 30,
        int limit = 50,
        CancellationToken ct = default)
    {
        if (limit <= 0)
            return [];

        _audio?.FlushLongPausedSessionIfNeeded();
        var allStats = await _repository.GetAllTrackStatsAsync(CurrentOwnerId, ct).ConfigureAwait(false);
        long cutoffUtcMs = DateTimeOffset.UtcNow.AddDays(-minDaysSinceLastPlay).ToUnixTimeMilliseconds();

        var candidates = new List<TrackStatsRecord>();
        for (int i = 0; i < allStats.Count; i++)
        {
            var s = allStats[i];
            if (s.IsExcludedFromStats
                || s.ValidPlayCount < minValidPlays
                || s.LastPlayedUtcMs <= 0
                || s.LastPlayedUtcMs > cutoffUtcMs
                || s.LastUnlikedUtcMs.HasValue)
            {
                continue;
            }

            candidates.Add(s);
        }

        candidates.Sort(static (a, b) =>
        {
            int cmp = b.ValidPlayCount.CompareTo(a.ValidPlayCount);
            if (cmp != 0) return cmp;
            return b.TotalPlayedMs.CompareTo(a.TotalPlayedMs);
        });

        if (candidates.Count > limit)
            candidates.RemoveRange(limit, candidates.Count - limit);

        return candidates;
    }

    /// <summary>
    /// Returns tracks frequently skipped early during automatic queue playback.
    /// </summary>
    public async Task<List<TrackStatsRecord>> GetSkipCandidatesAsync(
        int minAutoEarlySkips = 3,
        int limit = 50,
        CancellationToken ct = default)
    {
        if (limit <= 0)
            return [];

        _audio?.FlushLongPausedSessionIfNeeded();
        var allStats = await _repository.GetAllTrackStatsAsync(CurrentOwnerId, ct).ConfigureAwait(false);

        var candidates = new List<TrackStatsRecord>();
        for (int i = 0; i < allStats.Count; i++)
        {
            var s = allStats[i];
            if (s.IsExcludedFromStats)
                continue;

            if (s.AutoEarlySkipCount >= minAutoEarlySkips || s.ConsecutiveEarlySkips >= 2)
                candidates.Add(s);
        }

        candidates.Sort(static (a, b) =>
        {
            int cmp = b.ConsecutiveEarlySkips.CompareTo(a.ConsecutiveEarlySkips);
            if (cmp != 0) return cmp;
            return b.AutoEarlySkipCount.CompareTo(a.AutoEarlySkipCount);
        });

        if (candidates.Count > limit)
            candidates.RemoveRange(limit, candidates.Count - limit);

        return candidates;
    }

    public Task<List<HourlyListeningBucket>> GetHourlyDistributionAsync(
        long fromUtcMs,
        long toUtcMs,
        CancellationToken ct = default)
    {
        _audio?.FlushLongPausedSessionIfNeeded();
        return _repository.GetHourlyDistributionAsync(CurrentOwnerId, fromUtcMs, toUtcMs, includeExcluded: false, ct);
    }

    public Task<List<DailyListeningBucket>> GetDailyActivityAsync(
        long fromUtcMs,
        long toUtcMs,
        CancellationToken ct = default)
    {
        _audio?.FlushLongPausedSessionIfNeeded();
        return _repository.GetDailyActivityAsync(CurrentOwnerId, fromUtcMs, toUtcMs, includeExcluded: false, ct);
    }

    public async Task SetTrackExcludedAsync(string trackId, bool excluded, CancellationToken ct = default)
    {
        await _repository.SetTrackExcludedAsync(CurrentOwnerId, trackId, excluded, ct).ConfigureAwait(false);
        InvalidateCache();
    }

    public async Task<int> DeleteSessionsInRangeAsync(long fromUtcMs, long toUtcMs, CancellationToken ct = default)
    {
        int deleted = await _repository
            .DeleteSessionsInRangeAsync(CurrentOwnerId, fromUtcMs, toUtcMs, ct)
            .ConfigureAwait(false);
        InvalidateCache();
        return deleted;
    }

    public async Task<int> DeleteTrackHistoryAsync(string trackId, CancellationToken ct = default)
    {
        int deleted = await _repository.DeleteTrackHistoryAsync(CurrentOwnerId, trackId, ct).ConfigureAwait(false);
        InvalidateCache();
        return deleted;
    }

    public async Task<int> ClearOwnerStatsAsync(CancellationToken ct = default)
    {
        int deleted = await _repository.ClearOwnerStatsAsync(CurrentOwnerId, ct).ConfigureAwait(false);
        InvalidateCache();
        return deleted;
    }

    private void HandleSessionPersisted(PlaySessionRecord _) => InvalidateCache();

    private void InvalidateCache()
    {
        lock (_cacheLock)
        {
            _cacheVersion++;
            _playCountCache.Clear();
            _cachedOwnerId = CurrentOwnerId;
        }
        StatisticsChanged?.Invoke();
    }

    private void EnsureCacheOwnerLocked(string ownerId)
    {
        if (!string.Equals(_cachedOwnerId, ownerId, StringComparison.Ordinal))
        {
            _cacheVersion++;
            _playCountCache.Clear();
            _cachedOwnerId = ownerId;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _auth.OnAuthStateChanged -= InvalidateCache;
        _tracker?.OnSessionPersisted -= HandleSessionPersisted;
    }
}