namespace LMP.Core.Services;

/// <summary>
/// Pure, deterministic classification and artist-folding rules for playback analytics.
/// Contains zero database, clock, or UI dependencies.
/// </summary>
public static class PlaySessionClassifier
{
    public const long MinPersistPlayedMs = 3_000;
    public const long LiveCompletedThresholdMs = 30_000;
    public const long ShortTrackMaxDurationMs = 30_000;
    public const long ShortTrackMinCompletedMs = 5_000;
    public const long LongTrackMaxCompletedThresholdMs = 240_000;
    public const long EarlySkipMaxPlayedMs = 20_000;

    private const int ShortTrackCompletedPct = 80;
    private const long LongTrackMinCompletedMs = ShortTrackMaxDurationMs * ShortTrackCompletedPct / 100;

    /// <summary>
    /// Determines whether a finished playback session should be persisted to <c>PlaySessions</c>.
    /// </summary>
    public static bool ShouldPersist(
        long startedAtUnixMs,
        long playedMs,
        bool isIncognito)
    {
        if (startedAtUnixMs <= 0 || isIncognito)
            return false;

        if (playedMs < MinPersistPlayedMs)
            return false;

        return true;
    }

    /// <summary>
    /// Evaluates whether the session crossed the completion threshold strictly by actual <paramref name="playedMs"/>.
    /// </summary>
    public static bool IsCompleted(long playedMs, long durationMs)
    {
        if (playedMs <= 0)
            return false;

        if (durationMs <= 0)
            return playedMs >= LiveCompletedThresholdMs;

        if (durationMs < ShortTrackMaxDurationMs)
        {
            if (durationMs < ShortTrackMinCompletedMs)
                return playedMs >= durationMs;

            long required = Math.Max(durationMs * ShortTrackCompletedPct / 100, ShortTrackMinCompletedMs);
            return playedMs >= required;
        }

        long threshold = Math.Clamp(durationMs / 2, LongTrackMinCompletedMs, LongTrackMaxCompletedThresholdMs);
        return playedMs >= threshold;
    }

    /// <summary>
    /// Classifies a playback session outcome using the factual decision hierarchy.
    /// </summary>
    public static PlayOutcome Classify(
        long playedMs,
        long durationMs,
        PlayEndReason endReason,
        PlaySessionFlags flags)
    {
        if (IsCompleted(playedMs, durationMs))
            return PlayOutcome.Completed;

        if (endReason == PlayEndReason.Error)
            return PlayOutcome.Error;

        if (endReason is PlayEndReason.AppExit or PlayEndReason.UserStop or PlayEndReason.LongPause)
            return PlayOutcome.Interrupted;

        if (flags.HasFlag(PlaySessionFlags.HadPositiveAction) || endReason == PlayEndReason.UserPrev)
            return PlayOutcome.Interrupted;

        return playedMs <= EarlySkipMaxPlayedMs
            ? PlayOutcome.SkippedEarly
            : PlayOutcome.SkippedMid;
    }

    /// <summary>
    /// Returns <see langword="true"/> when a session counts as a penalized automatic early skip.
    /// </summary>
    public static bool IsAutoEarlySkip(
        PlayOutcome outcome,
        PlayStartReason startReason,
        PlaySource source,
        PlaySessionFlags flags) =>
        outcome == PlayOutcome.SkippedEarly
        && startReason == PlayStartReason.AutoNext
        && source != PlaySource.Search
        && !flags.HasFlag(PlaySessionFlags.HadPositiveAction)
        && !flags.HasFlag(PlaySessionFlags.WasBurstNavigation);

    /// <summary>
    /// Returns <see langword="true"/> when a session counts toward <c>ValidPlayCount</c>.
    /// </summary>
    public static bool IsValidPlay(PlayOutcome outcome) => outcome == PlayOutcome.Completed;

    /// <summary>
    /// Returns <see langword="true"/> when a session counts toward <c>ManualPlayCount</c>.
    /// </summary>
    public static bool IsManualValidPlay(PlayOutcome outcome, PlayStartReason startReason) =>
        outcome == PlayOutcome.Completed && startReason == PlayStartReason.ManualClick;

    /// <summary>
    /// Returns <see langword="true"/> when a session records a skip timestamp in <c>TrackStats.LastSkippedUtcMs</c>.
    /// </summary>
    public static bool IsSkipOutcome(PlayOutcome outcome) =>
        outcome is PlayOutcome.SkippedEarly or PlayOutcome.SkippedMid;

    /// <summary>
    /// Cleans a YouTube artist/channel display name by trimming whitespace and removing trailing <c>" - Topic"</c>.
    /// </summary>
    public static string NormalizeArtistName(string? author)
    {
        if (string.IsNullOrWhiteSpace(author))
            return string.Empty;

        string trimmed = author.Trim();
        const string topicSuffix = " - Topic";
        if (trimmed.Length > topicSuffix.Length
            && trimmed.EndsWith(topicSuffix, StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^topicSuffix.Length].TrimEnd();
        }

        return trimmed;
    }

    /// <summary>
    /// Folds per-track aggregates into artist summaries in C# using Unicode-aware
    /// <see cref="StringComparer.OrdinalIgnoreCase"/> and <c>" - Topic"</c> normalization.
    /// </summary>
    public static List<ArtistListeningSummary> AggregateArtists(
        IReadOnlyList<PeriodTrackAggregate> trackAggregates,
        int limit = 50)
    {
        if (trackAggregates.Count == 0 || limit <= 0)
            return [];

        var groups = new Dictionary<string, ArtistAccumulator>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < trackAggregates.Count; i++)
        {
            var agg = trackAggregates[i];
            string cleaned = NormalizeArtistName(agg.Author);
            if (string.IsNullOrEmpty(cleaned))
                continue;

            if (!groups.TryGetValue(cleaned, out var acc))
            {
                acc = new ArtistAccumulator(cleaned);
                groups[cleaned] = acc;
            }

            acc.Add(cleaned, agg);
        }

        if (groups.Count == 0)
            return [];

        var results = new List<ArtistListeningSummary>(groups.Count);
        foreach (var pair in groups)
        {
            results.Add(pair.Value.ToSummary());
        }

        results.Sort(static (a, b) =>
        {
            int cmp = b.TotalPlayedMs.CompareTo(a.TotalPlayedMs);
            if (cmp != 0) return cmp;
            cmp = b.CompletedCount.CompareTo(a.CompletedCount);
            if (cmp != 0) return cmp;
            return string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
        });

        if (results.Count > limit)
            results.RemoveRange(limit, results.Count - limit);

        return results;
    }

    private sealed class ArtistAccumulator
    {
        private readonly string _key;
        private string _displayName;
        private long _displayNameWeight;
        private long _totalPlayedMs;
        private int _completedCount;
        private int _sessionCount;
        private int _uniqueTrackCount;
        private long _lastPlayedUtcMs;

        public ArtistAccumulator(string initialDisplayName)
        {
            _key = initialDisplayName;
            _displayName = initialDisplayName;
        }

        public void Add(string cleanedName, PeriodTrackAggregate agg)
        {
            _totalPlayedMs += agg.TotalPlayedMs;
            _completedCount += agg.CompletedCount;
            _sessionCount += agg.SessionCount;
            _uniqueTrackCount++;
            if (agg.LastPlayedUtcMs > _lastPlayedUtcMs)
                _lastPlayedUtcMs = agg.LastPlayedUtcMs;

            bool preferCandidate = agg.TotalPlayedMs > _displayNameWeight
                || (agg.TotalPlayedMs == _displayNameWeight
                    && HasMixedCase(cleanedName) && !HasMixedCase(_displayName));

            if (preferCandidate)
            {
                _displayName = cleanedName;
                _displayNameWeight = agg.TotalPlayedMs;
            }
        }

        public ArtistListeningSummary ToSummary() => new(
            NormalizedKey: _key,
            DisplayName: _displayName,
            TotalPlayedMs: _totalPlayedMs,
            CompletedCount: _completedCount,
            SessionCount: _sessionCount,
            UniqueTrackCount: _uniqueTrackCount,
            LastPlayedUtcMs: _lastPlayedUtcMs);

        private static bool HasMixedCase(string value)
        {
            bool hasUpper = false;
            bool hasLower = false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (char.IsUpper(c)) hasUpper = true;
                else if (char.IsLower(c)) hasLower = true;

                if (hasUpper && hasLower)
                    return true;
            }

            return false;
        }
    }
}