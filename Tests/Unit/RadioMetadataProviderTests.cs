using LMP.Core.Youtube.Music;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

public static class RadioMetadataProviderTests
{
    private static TrackInfo Track(int id) => new() { Id = id.ToString("D11"), Title = $"synthetic-{id}" };

    private sealed class FakeRadioProvider : IRadioMetadataProvider
    {
        internal List<YtmRadioRequest> Requests { get; } = [];
        internal List<string> Cursors { get; } = [];
        internal CancellationToken LastToken { get; private set; }
        internal YtmRadioPage? FirstPage { get; set; }
        internal YtmRadioPage? ContinuationPage { get; set; }
        internal bool ThrowOnFirstPage { get; set; }

        public Task<YtmRadioPage?> GetRadioPageAsync(YtmRadioRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            LastToken = ct;
            if (ThrowOnFirstPage) throw new InvalidOperationException("Synthetic provider failure");
            return Task.FromResult(FirstPage);
        }

        public Task<YtmRadioPage?> GetRadioContinuationAsync(string continuationToken, CancellationToken ct)
        {
            Cursors.Add(continuationToken);
            LastToken = ct;
            return Task.FromResult(ContinuationPage);
        }
    }

    [TestMethod(TestCategory.Unit, "Radio: refresh after auto-reseed keeps the transport seed paired with its mix", Group = TestGroups.Playlists)]
    public static async Task TestRefreshReseedIdentityAsync()
    {
        var anchor = RadioAnchor.ForTrack(Track(701));
        var next = Track(702);
        var provider = new FakeRadioProvider();
        var station = new RadioSession(anchor) { ActivePlaylistId = anchor.BasePlaylistId };
        foreach (bool filtered in new[] { false, true })
        {
            TestAssert.True(YtmRadioFilterCatalog.TryGetKnown("pY", out var filter));
            var selected = station with { ActiveFilters = filtered ? [filter] : [] };
            var reseed = PlaybackController.SelectAutoReseedPlan(selected, [anchor.SeedTrack, next], 0);
            TestAssert.True(reseed.HasValue);
            var (plan, expectedSeed) = reseed.GetValueOrDefault();
            await PlaybackController.ReadAnchoredRadioPageAsync(provider, plan, RadioWork.Refreshing, default).ConfigureAwait(false);
            TestAssert.Equal(next.GetRawId(), expectedSeed);
            TestAssert.Equal(expectedSeed, provider.Requests[^1].SeedVideoId);
            TestAssert.Equal(plan.ActivePlaylistId, provider.Requests[^1].PlaylistId);
            TestAssert.True(ReferenceEquals(plan.Anchor, anchor));
            if (filtered)
            {
                var mismatch = new YtmRadioPage([Track(703)], null, [], YtmRadioPlaylistIdBuilder.Build(expectedSeed, null, []), true, false);
                TestAssert.Null(plan.WithRadioPage(mismatch));
                TestAssert.True(plan.ActiveFilters.SequenceEqual(selected.ActiveFilters));
            }
        }
    }

    [TestMethod(TestCategory.Unit, "Radio: duplicate-only refill consumes validated transport and failed seeds are not repeated", Group = TestGroups.Playlists)]
    public static async Task TestEmptyRefillTransportAsync()
    {
        var seed = Track(711);
        var first = Track(712);
        var second = Track(713);
        var third = Track(714);
        var unique = Track(715);
        var owner = new RadioOwnerContext("guest", false);
        var anchor = RadioAnchor.ForTrack(seed);
        TestAssert.True(YtmRadioFilterCatalog.TryGetKnown("pY", out var filter));
        var active = new RadioSession(anchor)
        {
            Owner = owner,
            ActiveFilters = [filter],
            ActivePlaylistId = YtmRadioPlaylistIdBuilder.Build(anchor.SeedVideoId, anchor.BasePlaylistId, [filter]),
            ServerChips = [YtmRadioFilterCatalog.DefaultAllChip],
            ContinuationToken = "old-cursor"
        };
        List<TrackInfo> queue = [seed, first, second, third];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { first, second, third };
        var (firstPlan, _) = PlaybackController.SelectAutoReseedPlan(active, queue, 0)!.Value;
        var provider = new FakeRadioProvider
        {
            FirstPage = new([first, third], "first-cursor", [], firstPlan.ActivePlaylistId, true, false)
        };
        var firstPage = TestAssert.NotNull(await PlaybackController.ReadAnchoredRadioPageAsync(
            provider, firstPlan, RadioWork.Refreshing, default));
        TestAssert.Equal(first.GetRawId(), provider.Requests[^1].SeedVideoId);
        TestAssert.True(!PlaybackController.HasNovelRadioCandidate(firstPage.Tracks, queue, null, null, seed.Id, anchor.DirectionKey));
        TestAssert.True(!PlaybackEngine.ApplyRadioTail(queue, 0, QueueSource.EmptyManual, automatic, [],
            firstPage.Tracks, append: true, reset: false));
        var accepted = TestAssert.NotNull(firstPlan.WithRadioPage(firstPage));
        var pending = active.ObserveReseedAttempt(firstPlan, accepted);
        var (secondPlan, secondSeed) = PlaybackController.SelectAutoReseedPlan(pending, queue, 0)!.Value;
        provider.FirstPage = null;
        provider.ThrowOnFirstPage = true;
        TestAssert.Null(await PlaybackController.ReadAutoReseedPageAsync(provider, secondSeed, secondPlan, default));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        bool propagated = false;
        try { await PlaybackController.ReadAutoReseedPageAsync(provider, secondSeed, secondPlan, canceled.Token); }
        catch (InvalidOperationException) { propagated = true; }
        TestAssert.True(propagated);
        provider.ThrowOnFirstPage = false;
        TestAssert.Null(await PlaybackController.ReadAutoReseedPageAsync(provider, secondSeed, secondPlan, default));
        pending = pending.ObserveReseedAttempt(secondPlan, null);
        const long sequence = 7;

        RadioSession? Advance(RadioSession proposed, RadioSession? expectedStation, RadioSession? activeStation,
            long observedSequence = sequence, bool ownerCurrent = true) =>
            PlaybackEngine.AdvanceEmptyRadioTransport(sequence, observedSequence, expectedStation, activeStation,
                seed, seed, proposed, owner, ownerCurrent);

        TestAssert.Null(Advance(pending, active, active, ownerCurrent: false));
        TestAssert.Null(Advance(pending, active, active, observedSequence: 8));
        TestAssert.Null(Advance(pending, active, active with { ContinuationToken = "concurrent" }));
        TestAssert.Null(Advance(pending with { Owner = new("other", true) }, active, active));
        TestAssert.Null(Advance(pending with { ActiveFilters = [] }, active, active));
        var committed = TestAssert.NotNull(Advance(pending, active, active));
        TestAssert.Equal(firstPlan.ActivePlaylistId, committed.ActivePlaylistId);
        TestAssert.Equal("first-cursor", committed.ContinuationToken);
        TestAssert.True(committed.UsedReseedVideoIds.SequenceEqual([first.GetRawId(), second.GetRawId()]));
        TestAssert.True(ReferenceEquals(active.ServerChips, committed.ServerChips));
        TestAssert.True(ReferenceEquals(active.ActiveFilters, committed.ActiveFilters));
        TestAssert.True(queue.SequenceEqual([seed, first, second, third]));
        TestAssert.True(automatic.SetEquals([first, second, third]));
        TestAssert.Null(Advance(committed, committed, committed));
        TestAssert.Null(Advance(committed with { UsedReseedVideoIds = [] }, committed, committed));
        provider.ContinuationPage = firstPage with { ContinuationToken = null, ResolvedPlaylistId = null };
        var terminalPage = TestAssert.NotNull(await PlaybackController.ReadAnchoredRadioPageAsync(provider, committed,
            RadioWork.Adding, default));
        TestAssert.True(provider.Cursors.SequenceEqual(["first-cursor"]));
        committed = TestAssert.NotNull(Advance(committed.WithRadioPage(terminalPage, isContinuation: true)!,
            committed, committed));
        TestAssert.Null(committed.ContinuationToken);
        var (thirdPlan, thirdSeed) = PlaybackController.SelectAutoReseedPlan(committed, queue, 0)!.Value;
        TestAssert.Equal(third.GetRawId(), thirdSeed);
        provider.FirstPage = new([unique], null, [], thirdPlan.ActivePlaylistId, true, false);
        var novelPage = TestAssert.NotNull(await PlaybackController.ReadAnchoredRadioPageAsync(
            provider, thirdPlan, RadioWork.Refreshing, default));
        TestAssert.True(PlaybackController.HasNovelRadioCandidate(novelPage.Tracks, queue, null, null, seed.Id, anchor.DirectionKey));
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 0, QueueSource.EmptyManual, automatic, [],
            novelPage.Tracks, append: true, reset: false));
        TestAssert.True(queue.SequenceEqual([seed, first, second, third, unique]));

        // Exhausted reseeds with no cursor still remember attempts (null -> null is not no progress).
        var exhausted = committed.ObserveReseedAttempt(thirdPlan, null);
        exhausted = TestAssert.NotNull(Advance(exhausted, committed, committed));
        TestAssert.True(PlaybackController.SelectAutoReseedPlan(exhausted, [seed, first, second, third], 0) == null);
        var cached = new PlaybackEngine.RadioFilterTail(active, sequence, [first], 1);
        TestAssert.True(cached.RestoreSession(active, exhausted).UsedReseedVideoIds.SequenceEqual(exhausted.UsedReseedVideoIds));
    }

    [TestMethod(TestCategory.Unit, "Radio: missing page, fallback and unconfirmed filters differ from a valid empty page", Group = TestGroups.Playlists)]
    public static Task TestRadioPageReasonsAsync()
    {
        var anchor = RadioAnchor.ForTrack(Track(799));
        TestAssert.True(YtmRadioFilterCatalog.TryGetKnown("pY", out var filter));
        var plan = new RadioSession(anchor) { ActiveFilters = [filter],
            ActivePlaylistId = YtmRadioPlaylistIdBuilder.Build(anchor.SeedVideoId, null, [filter]) };
        var empty = new YtmRadioPage([], null, [], plan.ActivePlaylistId, true, false);
        TestAssert.Equal(RadioIssue.Unavailable, PlaybackController.ValidateRadioPage(plan, null, false, false, out _));
        TestAssert.Equal(RadioIssue.Fallback, PlaybackController.ValidateRadioPage(plan,
            empty with { IsFallbackQueue = true }, true, false, out var rejected));
        TestAssert.Null(rejected);
        TestAssert.Equal(RadioIssue.StyleMismatch, PlaybackController.ValidateRadioPage(plan,
            empty with { ResolvedPlaylistId = anchor.BasePlaylistId }, false, false, out _));
        TestAssert.Equal(RadioIssue.StyleMismatch, PlaybackController.ValidateRadioPage(plan,
            empty with { ResolvedPlaylistId = null }, false, true, out _));
        TestAssert.Equal(RadioIssue.None, PlaybackController.ValidateRadioPage(plan, empty, false, true, out var accepted));
        TestAssert.NotNull(accepted);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "YTM radio: a transient reseed is retryable exactly once per explicit request", Group = TestGroups.Playlists)]
    public static Task TestTransientReseedEligibilityAsync()
    {
        var a = Track(700);
        var b = Track(701);
        var anchor = RadioAnchor.ForTrack(a);
        var station = new RadioSession(anchor) { ActivePlaylistId = anchor.BasePlaylistId,
            UsedReseedVideoIds = [b.GetRawId()] };
        var queue = new[] { a, b };

        // Automatic requests cannot recycle a failed seed at the end of their bounded wave.
        TestAssert.True(PlaybackController.SelectAutoReseedPlan(station, queue, 0) == null);
        var retry = PlaybackController.SelectAutoReseedPlan(station, queue, 0, retrySeed: b.GetRawId());
        TestAssert.True(retry.HasValue);
        TestAssert.Equal(b.GetRawId(), retry!.Value.SeedVideoId);
        TestAssert.True(retry.Value.Plan.UsedReseedVideoIds.SequenceEqual(station.UsedReseedVideoIds));
        TestAssert.True(PlaybackController.SelectAutoReseedPlan(station, [a], 0, retrySeed: b.GetRawId()) == null);
        TestAssert.True(PlaybackController.SelectAutoReseedPlan(station, queue, 0,
            new HashSet<string>(StringComparer.Ordinal) { b.Id }, retrySeed: b.GetRawId()) == null);
        var exhausted = station with { UsedReseedVideoIds = Enumerable.Range(701, 24).Select(i => Track(i).GetRawId()).ToArray() };
        TestAssert.True(PlaybackController.SelectAutoReseedPlan(exhausted, queue, 0) == null);
        TestAssert.True(PlaybackController.SelectAutoReseedPlan(exhausted, queue, 0, retrySeed: b.GetRawId()).HasValue);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "YTM radio: an explicit fallback mix cannot commit as a requested filter", Group = TestGroups.Playlists)]
    public static Task TestExplicitFilterMismatchAsync()
    {
        var anchor = RadioAnchor.ForTrack(Track(799));
        var station = new RadioSession(anchor) { ActivePlaylistId = "RDATeXpYv00000000799" };
        var page = new YtmRadioPage([Track(800)], "next", [], anchor.BasePlaylistId, true, false);

        TestAssert.Null(station.WithRadioPage(page));
        TestAssert.Null(station.WithRadioPage(page with { ResolvedPlaylistId = "RDATpXv00000000799" }));
        TestAssert.NotNull(station.WithRadioPage(page with { ResolvedPlaylistId = "RDATpYeX" }));
        TestAssert.NotNull(station.WithRadioPage(page with { ResolvedPlaylistId = null }));
        var playing = station with { ContinuationToken = "next" };
        TestAssert.Null(TestAssert.NotNull(playing.WithRadioPage(page, isContinuation: true)).ContinuationToken);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "YTM radio: an empty continuation does not hide a successful reserve append", Group = TestGroups.Playlists)]
    public static Task TestPartialReserveStatusAsync()
    {
        TestAssert.Equal(RadioWork.Empty, PlaybackController.RadioNoSuggestionsResult(reserveAppended: false));
        TestAssert.Equal(RadioWork.Idle, PlaybackController.RadioNoSuggestionsResult(reserveAppended: true));
        TestAssert.Equal(RadioWork.Idle, PlaybackController.RadioNoSuggestionsResult(reserveAppended: true, unavailable: true));
        TestAssert.Equal(RadioWork.Failed, PlaybackController.RadioNoSuggestionsResult(reserveAppended: false, unavailable: true));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "YTM radio: anchored page routing, cached chips and continuation cursors", Group = TestGroups.Playlists)]
    public static async Task TestAnchoredRadioPagingAsync()
    {
        var seed = Track(799);
        var anchor = new RadioAnchor(seed, "Playlist", "playlist:local", "local", "PLtest");
        var station = new RadioSession(anchor)
        {
            ActivePlaylistId = anchor.BasePlaylistId,
            ServerChips = [YtmRadioFilterCatalog.DefaultAllChip]
        };
        var provider = new FakeRadioProvider
        {
            FirstPage = new([], "first", [], anchor.BasePlaylistId, true, false),
            ContinuationPage = new([], "second", [], null, true, false)
        };
        using var request = new CancellationTokenSource();
        var first = await PlaybackController.ReadAnchoredRadioPageAsync(provider, station, RadioWork.Starting, request.Token).ConfigureAwait(false);
        TestAssert.Equal("RDAMPLPLtest", provider.Requests[0].PlaylistId);
        TestAssert.Equal(request.Token, provider.LastToken);
        var opened = station.WithRadioPage(first!)!;
        TestAssert.True(ReferenceEquals(station.ServerChips, opened.ServerChips));
        TestAssert.Equal("first", opened.ContinuationToken);
        var filtered = opened with { ActivePlaylistId = "RDATpYv00000000799", ContinuationToken = null };
        provider.FirstPage = TestAssert.NotNull(first) with { ResolvedPlaylistId = filtered.ActivePlaylistId };
        var chipPage = TestAssert.NotNull(await PlaybackController.ReadAnchoredRadioPageAsync(provider, filtered, RadioWork.Editing, default).ConfigureAwait(false));
        TestAssert.Equal(filtered.ActivePlaylistId, provider.Requests[1].PlaylistId);
        TestAssert.True(ReferenceEquals(station.ServerChips, TestAssert.NotNull(filtered.WithRadioPage(chipPage)).ServerChips));
        TestAssert.Null(filtered.WithRadioPage(chipPage with { IsFallbackQueue = true }));
        TestAssert.Equal("RDAMPLPLtest", opened.ActivePlaylistId);
        foreach (var action in new[] { RadioWork.Adding, RadioWork.Background, RadioWork.Refreshing })
        {
            var page = await PlaybackController.ReadAnchoredRadioPageAsync(provider, opened, action, default).ConfigureAwait(false);
            TestAssert.Equal("second", opened.WithRadioPage(page!)!.ContinuationToken);
        }
        TestAssert.True(provider.Cursors.SequenceEqual(["first", "first", "first"]));
        TestAssert.Null(await PlaybackController.ReadAnchoredRadioPageAsync(provider, station, RadioWork.Adding, default).ConfigureAwait(false));
        TestAssert.Null(await PlaybackController.ReadAnchoredRadioPageAsync(provider, station, RadioWork.Background, default).ConfigureAwait(false));
        await PlaybackController.ReadAnchoredRadioPageAsync(provider, station, RadioWork.Refreshing, default).ConfigureAwait(false);
        TestAssert.Equal(3, provider.Requests.Count);
    }
}
