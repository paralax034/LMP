using LMP.Core.Youtube.Bridge;
using LMP.Core.Youtube.Music;
using LMP.Core.Youtube.Search;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

public static class RadioQueueTests
{
    private static TrackInfo Track(string id) => new() { Id = "local_" + id, Title = id };

    private static TrackInfo Seed(int id) => new() { Id = id.ToString("D11"), Title = $"seed-{id}" };

    [TestMethod(TestCategory.Unit, "Ribbon: fast and fractional wheel input stays inside the viewport", Group = TestGroups.Playlists)]
    public static Task TestRibbonWheelAsync()
    {
        TestAssert.Equal(96.0, UI.Controls.RibbonWheel.Target(0, 1000, -1));
        TestAssert.Equal(120.0, UI.Controls.RibbonWheel.Target(96, 1000, -0.25));
        TestAssert.Equal(1000.0, UI.Controls.RibbonWheel.Target(120, 1000, -15));
        TestAssert.Equal(0.0, UI.Controls.RibbonWheel.Target(1000, 1000, 15));
        TestAssert.Equal(0.0, UI.Controls.RibbonWheel.Target(100, -1, 1));
        TestAssert.Equal(140.0, UI.Controls.RibbonWheel.Target(0, 1000, -1, 140));
        TestAssert.Equal(420.0, UI.Controls.RibbonWheel.Target(140, 1000, -2, 140));
        TestAssert.Equal(980.0, UI.Controls.RibbonWheel.Target(1000, 1000, 1, 140));
        TestAssert.Equal(35.0, UI.Controls.RibbonWheel.Target(0, 1000, -0.25, 140));
        TestAssert.Equal(0.0, UI.Controls.RibbonWheel.Target(0, 0, -1, 140));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: playlist styles retain the playlist anchor and respect guest availability", Group = TestGroups.Playlists)]
    public static Task TestPlaylistStartingStyleAsync()
    {
        var seed = new TrackInfo { Id = "yt_12345678901", Title = "seed" };
        var local = Track("local");
        var auth = new RadioOwnerContext("fixture", true);
        var guest = new RadioOwnerContext(null, false);
        TestAssert.True(YtmRadioFilterCatalog.TryGetKnown("eY", out var energetic));
        TestAssert.True(YtmRadioFilterCatalog.TryGetKnown("iY", out var familiar));
        var selected = PlaybackController.PreparePlaylistRadio("local-list", "PLfixture", "My list", [local, seed], auth, energetic)!;
        TestAssert.Equal("playlist:local-list", selected.Anchor.DirectionKey);
        TestAssert.Equal("PLfixture", selected.Anchor.YoutubePlaylistId);
        TestAssert.Equal("local-list", selected.Anchor.LocalPlaylistId);
        TestAssert.Equal("My list", selected.Title);
        TestAssert.True(ReferenceEquals(seed, selected.Anchor.SeedTrack));
        TestAssert.Equal("eY", selected.ActiveFilters[0].Code);
        TestAssert.Equal("RDATeYv12345678901", selected.ActivePlaylistId);
        var baseline = PlaybackController.PreparePlaylistRadio("local-list", "PLfixture", "My list", [seed], guest, null)!;
        TestAssert.Equal(YtmRadioPlaylistIdBuilder.PlaylistMixPrefix + "PLfixture", baseline.ActivePlaylistId);
        var denied = PlaybackController.PreparePlaylistRadio("local-list", "PLfixture", "My list", [seed], guest, familiar)!;
        TestAssert.Equal(0, denied.ActiveFilters.Count);
        TestAssert.Equal(baseline.ActivePlaylistId, denied.ActivePlaylistId);
        TestAssert.Equal(1, PlaybackController.PreparePlaylistRadio("local-list", null, "My list", [seed], auth, familiar)!.ActiveFilters.Count);
        TestAssert.True(PlaybackController.PreparePlaylistRadio("empty", null, "Empty", [local], auth, energetic) is null);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: every chip replacement preview agrees with the actual toggle and FIFO limit", Group = TestGroups.Playlists)]
    public static Task TestRadioReplacementPreviewAsync()
    {
        var tokens = YtmRadioFilterCatalog.MergeDisplayChips([], true).Where(c => c.Token.HasValue)
            .Select(c => c.Token!.Value).ToArray();
        List<YtmFilterToken> selection = [];
        foreach (var active in tokens)
        {
            foreach (var option in tokens)
            {
                var next = YtmRadioFilterCatalog.ApplyToggle(selection, option);
                bool remove = selection.Any(v => v.Code == option.Code);
                int gone = remove ? -1 : selection.FindIndex(v => !next.Any(n => n.Code == v.Code));
                TestAssert.Equal(gone, YtmRadioFilterCatalog.PreviewReplacement(selection, option));
            }
            selection = YtmRadioFilterCatalog.ApplyToggle(selection, active);
        }
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: discovery ranks eligible seeds by valid plays and recent ties", Group = TestGroups.Playlists)]
    public static Task TestRadioDiscoveryRankingAsync()
    {
        static PeriodTrackAggregate Row(int id, int plays, long latest) =>
            new(Seed(id).Id, "title", "artist", null, "", 0, 100, 8, plays, 0, 0, latest, false);
        List<PeriodTrackAggregate> rows =
        [
            Row(1, 0, 10), Row(2, 1, 15), Row(3, 5, 1), Row(4, 1, 20),
            Row(5, 7, 10) with { IsExcludedFromStats = true },
            Row(6, 8, 10) with { TrackId = "local_track" }, Row(7, 8, 10) with { Title = "" }
        ];
        ListeningAnalyticsService.RankRadioCandidates(rows);
        TestAssert.Equal(3, rows.Count);
        TestAssert.Equal(Seed(3).Id, rows[0].TrackId);
        TestAssert.Equal(Seed(4).Id, rows[1].TrackId);
        TestAssert.Equal(Seed(2).Id, rows[2].TrackId);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Queue: play next requires an anchor and a different track, including multi-selection", Group = TestGroups.Playlists)]
    public static Task TestCanPlaceNextAsync()
    {
        var current = Seed(2);
        var other = Seed(3);
        TrackInfo[] queue = [Seed(1), current, other];
        TestAssert.True(!PlaybackEngine.CanPlaceNext([], -1, [other]));
        TestAssert.True(!PlaybackEngine.CanPlaceNext(queue, -1, [other]));
        TestAssert.True(!PlaybackEngine.CanPlaceNext(queue, queue.Length, [other]));
        TestAssert.True(!PlaybackEngine.CanPlaceNext(queue, 1, []));
        TestAssert.True(!PlaybackEngine.CanPlaceNext(queue, 1, [current, Seed(2)]));
        TestAssert.False(PlaybackEngine.CanPlaceNext(queue, 1, [Seed(3)]));
        TestAssert.False(PlaybackEngine.CanPlaceNext(queue, 1, [current, other]));
        TestAssert.True(PlaybackEngine.CanPlaceNext(queue, 1, [other, Seed(4)]));
        TestAssert.True(PlaybackEngine.CanPlaceNext(queue, 2, [Seed(1)]));
        TestAssert.True(PlaybackEngine.CanPlaceNext(queue, 1, [Seed(4)]));
        TestAssert.True(!PlaybackEngine.CanPlaceNext(queue, 2, [other]));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Queue: play next preserves current, order and manual promotions", Group = TestGroups.Playlists)]
    public static Task TestPlaceNextAsync()
    {
        var a = Seed(1);
        var current = Seed(2);
        var tail = Seed(3);
        var last = Seed(4);
        var added = Seed(5);
        var index = 1;
        List<TrackInfo> queue = [a, current, last, tail];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { tail, last };
        TestAssert.Equal(3, PlaybackEngine.PlaceNext(queue, ref index, automatic, [added, current, Seed(3), a, added]));
        TestAssert.Equal(0, index);
        TestAssert.True(queue.SequenceEqual([current, added, tail, a, last]));
        TestAssert.True(automatic.SetEquals([last]));
        TestAssert.Equal(0, PlaybackEngine.PlaceNext(queue, ref index, automatic, [current]));
        index = -1;
        queue.Clear();
        TestAssert.Equal(1, PlaybackEngine.PlaceNext(queue, ref index, automatic, [added, added]));
        TestAssert.True(queue.Count == 1 && queue[0] == added);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: preparation rejects stale version and replacement station", Group = TestGroups.Playlists)]
    public static Task TestRadioPreparationIdentityAsync()
    {
        var owner = new RadioOwnerContext("fixture", true);
        var station = new RadioSession(RadioAnchor.ForTrack(Seed(1))) { Owner = owner };
        var intent = new PlaybackController.RadioIntent(7, station, station, owner);
        TestAssert.True(PlaybackController.MatchesRadioPreparation(intent, 7, station));
        TestAssert.True(!PlaybackController.MatchesRadioPreparation(intent, 8, station));
        TestAssert.True(!PlaybackController.MatchesRadioPreparation(intent, 7, new RadioSession(station.Anchor) { Owner = owner }));
        return Task.CompletedTask;
    }
    [TestMethod(TestCategory.Unit, "Radio: preserve manual queue and deduplicate selected tracks", Group = TestGroups.Playlists)]
    public static Task TestRadioPriorityAsync()
    {
        var current = Track("current");
        var manual = Track("manual");
        var old = Track("old");
        var first = Track("first");
        var second = Track("second");
        var next = Track("next");
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { old };
        var queue = PlaybackEngine.ComposeRadio([current, manual, old], 0, QueueSource.EmptyManual,
            automatic, [first, second, Track("manual"), next, Track("next")], 2);
        TestAssert.True(queue.SequenceEqual([first, second, manual, next]));
        TestAssert.True(automatic.SetEquals([next]));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: replace playlist remainder but keep manually added songs", Group = TestGroups.Playlists)]
    public static Task TestRadioPlaylistAsync()
    {
        var seed = Track("seed");
        var old = Track("old");
        var manual = Track("manual");
        var next = Track("next");
        var source = QueueSource.CreatePlaylist("test", "test", [seed.Id, old.Id], 1);
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance);
        var queue = PlaybackEngine.ComposeRadio([seed, old, manual], 0, source, automatic, [seed, next], 1);
        TestAssert.True(queue.SequenceEqual([seed, manual, next]));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: shuffle only future automatic slots", Group = TestGroups.Playlists)]
    public static Task TestRadioShuffleAsync()
    {
        var manual = Track("manual");
        var current = Track("current");
        var a = Track("a");
        var b = Track("b");
        List<TrackInfo> queue = [current, a, manual, b];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { current, a, b };
        for (int i = 0; i < 32; i++)
        {
            PlaybackEngine.ShuffleSuggestions(queue, 0, automatic, new Random(i));
            TestAssert.True(queue[0] == current && queue[2] == manual);
            TestAssert.True(automatic.SetEquals([queue[0], queue[1], queue[3]]));
        }
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: refresh and append cannot supersede foreground work", Group = TestGroups.Playlists)]
    public static Task TestRadioReloadExclusionAsync()
    {
        foreach (var work in new[] { RadioWork.Starting, RadioWork.Editing, RadioWork.Refreshing, RadioWork.Adding })
            TestAssert.True(!PlaybackController.CanReloadRadioWork(work));
        foreach (var work in new[] { RadioWork.Idle, RadioWork.Background, RadioWork.Empty, RadioWork.Failed, RadioWork.Interrupted })
        {
            TestAssert.True(PlaybackController.CanReloadRadioWork(work));
        }
        TestAssert.True(PlaybackController.IsNearRadioEnd(20, 16));
        TestAssert.True(!PlaybackController.IsNearRadioEnd(20, 15));
        TestAssert.True(!PlaybackController.IsNearRadioEnd(0, -1));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: current advance can accept suggestions but stale station/queue cannot", Group = TestGroups.Playlists)]
    public static Task TestRadioTailRebaseAsync()
    {
        var before = Track("before");
        var now = Track("now");
        var manual = Track("manual");
        var old = Track("old-radio");
        var suggestion = Track("new-radio");
        var active = new RadioSession(RadioAnchor.ForTrack(before));
        TestAssert.True(!PlaybackEngine.CanApplyRadioTail(4, 4, active, active, before, now));
        TestAssert.True(PlaybackEngine.CanApplyRadioTail(4, 4, active, active, now, now));
        TestAssert.True(!PlaybackEngine.CanApplyRadioTail(4, 5, active, active, now, now));
        TestAssert.True(!PlaybackEngine.CanApplyRadioTail(4, 4, active, active with { ContinuationToken = "changed" }, now, now));

        List<TrackInfo> queue = [before, now, manual, old];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { now, old };
        HashSet<string> rejected = [Track("rejected").Id];
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 1, QueueSource.EmptyManual, automatic, rejected,
            [Track("now"), Track("manual"), Track("rejected"), suggestion, Track("new-radio")], append: false, reset: false));
        TestAssert.True(queue.SequenceEqual([before, now, manual, suggestion]));
        TestAssert.True(automatic.SetEquals([now, suggestion]));
        TestAssert.True(!PlaybackEngine.ApplyRadioTail(queue, 1, QueueSource.EmptyManual, automatic, rejected,
            [Track("now"), Track("manual"), Track("rejected")], append: false, reset: false));
        TestAssert.True(queue.SequenceEqual([before, now, manual, suggestion]));

        var extra = Track("extra");
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 1, QueueSource.EmptyManual, automatic, rejected,
            [Track("new-radio"), extra], append: true, reset: false));
        TestAssert.True(queue.SequenceEqual([before, now, manual, suggestion, extra]));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: strict replacement preserves manual tracks, current and history", Group = TestGroups.Playlists)]
    public static Task TestStrictRadioTailAsync()
    {
        var history = Track("history");
        var current = Track("current");
        var manual = Track("manual");
        var oldFirst = Track("old-first");
        var oldLast = Track("old-last");
        var suggestion = Track("new-style");
        List<TrackInfo> queue = [history, current, oldFirst, manual, oldLast];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { current, oldFirst, oldLast };
        var source = QueueSource.CreatePlaylist("test", "test", [manual.Id], 1);

        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 1, source, automatic, [],
            [Track("manual"), suggestion], append: false, reset: false, strictReplace: true));
        TestAssert.True(queue.SequenceEqual([history, current, suggestion, manual]));
        TestAssert.True(automatic.SetEquals([current, suggestion]));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: previous filter tail is scoped and readmitted against the live queue", Group = TestGroups.Playlists)]
    public static Task TestPreviousFilterTailAdmissionAsync()
    {
        var owner = new RadioOwnerContext("fixture", true);
        var station = new RadioSession(RadioAnchor.ForTrack(Seed(1))) { Owner = owner, ActivePlaylistId = "RDATpY" };
        var history = Track("played");
        var current = Track("playing");
        var manual = Track("manual");
        var excluded = Track("excluded");
        var radio = Track("other-style");
        var candidate = Track("previous-style");
        var cached = new PlaybackEngine.RadioFilterTail(station, 7, [history, manual, excluded, candidate], 1);
        TestAssert.True(cached.Matches(station with { ContinuationToken = null }, 7));
        TestAssert.True(!cached.Matches(station, 8));
        TestAssert.True(!cached.Matches(station with { Owner = new RadioOwnerContext("other", true) }, 7));
        TestAssert.True(!cached.Matches(station with { StationId = Guid.NewGuid() }, 7));
        TestAssert.True(!cached.Matches(station with { ActivePlaylistId = "RDATpX" }, 7));

        var reserveOnly = cached with { VisibleCount = 0, Station = station with { ContinuationToken = "cached-cursor" } };
        var currentStyle = station with
        {
            ContinuationToken = "current-cursor",
            ServerChips = [LMP.Core.Youtube.Music.YtmRadioFilterCatalog.DefaultAllChip]
        };
        var restored = reserveOnly.RestoreSession(station, currentStyle);
        TestAssert.Equal(PlaybackEngine.RadioPageSize, reserveOnly.RestoreLimit);
        TestAssert.Equal(1, cached.RestoreLimit);
        TestAssert.Equal("cached-cursor", restored.ContinuationToken);
        TestAssert.True(ReferenceEquals(currentStyle.ServerChips, restored.ServerChips));
        TestAssert.True(ReferenceEquals(currentStyle.ServerChips,
            (reserveOnly with { Station = currentStyle }).RestoreSession(station, station).ServerChips));

        List<TrackInfo> queue = [history, current, manual, radio];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { radio };
        TestAssert.True(!PlaybackEngine.ApplyRadioTail(queue, 1, QueueSource.EmptyManual, automatic, [],
            [history, manual, excluded], append: false, reset: false, explicitRejected: [excluded.Id], strictReplace: true));
        TestAssert.True(queue.SequenceEqual([history, current, manual, radio]));
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 1, QueueSource.EmptyManual, automatic, [],
            cached.Candidates, append: false, reset: false, explicitRejected: [excluded.Id], limit: cached.VisibleCount, strictReplace: true));
        TestAssert.True(queue.SequenceEqual([history, current, manual, candidate]));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: a queued start must retain its live epoch, session and token", Group = TestGroups.Playlists)]
    public static Task TestRadioStartAdmissionAsync()
    {
        using var request = new CancellationTokenSource();
        TestAssert.True(PlaybackEngine.CanCommitRadioStart(7, 7, true, request.Token));
        TestAssert.True(!PlaybackEngine.CanCommitRadioStart(7, 8, true, request.Token));
        TestAssert.True(!PlaybackEngine.CanCommitRadioStart(7, 7, false, request.Token));
        request.Cancel();
        TestAssert.True(!PlaybackEngine.CanCommitRadioStart(7, 7, true, request.Token));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: deferred admission rejects replaced transport and canceled radio work", Group = TestGroups.Playlists)]
    public static Task TestRadioDeferredAdmissionAsync()
    {
        var station = new RadioSession(RadioAnchor.ForTrack(Track("source")));
        var old = new PlaybackEngine.RadioStartSnapshot(8, 41, 9, 3, station, "old-track");
        using var request = new CancellationTokenSource();
        TestAssert.True(PlaybackEngine.CanAdmitRadioStart(old, old, request.Token));
        TestAssert.True(!PlaybackEngine.CanAdmitRadioStart(old, old with { Epoch = 9 }, request.Token));
        TestAssert.True(!PlaybackEngine.CanAdmitRadioStart(old, old with { Session = 10 }, request.Token));
        TestAssert.True(!PlaybackEngine.CanAdmitRadioStart(old, old with { ReplaceSequence = 42 }, request.Token));
        TestAssert.True(!PlaybackEngine.CanAdmitRadioStart(old, old with { PauseEpoch = 4 }, request.Token));
        TestAssert.True(!PlaybackEngine.CanAdmitRadioStart(old, old with { Station = station with { ContinuationToken = "changed" } }, request.Token));
        TestAssert.True(!PlaybackEngine.CanAdmitRadioStart(old, old with { TrackId = "next-track" }, request.Token));
        request.Cancel();
        TestAssert.True(!PlaybackEngine.CanAdmitRadioStart(old, old, request.Token));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: queue commit acknowledgment stays pending until admission completes", Group = TestGroups.Playlists)]
    public static async Task TestRadioCommitAcknowledgmentAsync()
    {
        using var request = new CancellationTokenSource();
        using var lifetime = new CancellationTokenSource();
        var completion = new PlaybackEngine.RadioQueueCommit();
        var pending = PlaybackEngine.WaitForRadioCommitAsync(completion, request.Token, lifetime.Token);
        TestAssert.True(!pending.IsCompleted);
        TestAssert.True(completion.TryBeginCommit());
        completion.Complete(true);
        TestAssert.True(await pending);

        completion = new();
        pending = PlaybackEngine.WaitForRadioCommitAsync(completion, request.Token, lifetime.Token);
        TestAssert.True(!pending.IsCompleted);
        request.Cancel();
        TestAssert.True(!await pending);
        TestAssert.True(!completion.TryBeginCommit());

        using var next = new CancellationTokenSource();
        completion = new();
        pending = PlaybackEngine.WaitForRadioCommitAsync(completion, next.Token, lifetime.Token);
        TestAssert.True(completion.TryBeginCommit());
        next.Cancel();
        TestAssert.True(!pending.IsCompleted);
        completion.Complete(true);
        TestAssert.True(await pending);

        using var last = new CancellationTokenSource();
        completion = new();
        pending = PlaybackEngine.WaitForRadioCommitAsync(completion, last.Token, lifetime.Token);
        lifetime.Cancel();
        TestAssert.True(!await pending);
        TestAssert.True(!completion.TryBeginCommit());

        completion = new();
        completion.Cancel(); // Dropped before the actor receives the command.
        TestAssert.True(!await completion.Completion);
        TestAssert.True(!completion.TryBeginCommit());

        var expectedOwner = new RadioOwnerContext("guest", false);
        var currentOwner = expectedOwner;
        var ownerGuarded = new PlaybackEngine.RadioQueueCommit(() => currentOwner == expectedOwner);
        currentOwner = new("guest", true); // Auth changed before queued start reached actor admission.
        TestAssert.True(!ownerGuarded.TryBeginCommit());
        TestAssert.True(!await ownerGuarded.Completion);
        currentOwner = expectedOwner;
        ownerGuarded = new(() => currentOwner == expectedOwner);
        TestAssert.True(ownerGuarded.TryBeginCommit());
        ownerGuarded.Complete(true);
        TestAssert.True(await ownerGuarded.Completion);
    }

    private const string ArtistChannel = "UCaaaaaaaaaaaaaaaaaaaaaa";
    private const string OtherArtistChannel = "UCbbbbbbbbbbbbbbbbbbbbbb";

    [TestMethod(TestCategory.Unit, "Radio: music parser never combines two different artist runs", Group = TestGroups.Playlists)]
    public static Task TestRadioArtistParserIdentityAsync()
    {
        static string Run(string name, string? id, string pageType = "MUSIC_PAGE_TYPE_ARTIST")
        {
            string browseId = id == null ? "" : "\"browseId\":\"" + id + "\",";
            return $$$$$$"""
                {"text":"{{{{{{name}}}}}}","navigationEndpoint":{"browseEndpoint":{ {{{{{{browseId}}}}}}
                    "browseEndpointContextSupportedConfigs":{"browseEndpointContextMusicConfig":{"pageType":"{{{{{{pageType}}}}}}"}}}}}
                """;
        }

        static string Item(string id, string runs) => $$$$$$"""
            {"musicResponsiveListItemRenderer":{
              "playlistItemData":{"videoId":"{{{{{{id}}}}}}"},
              "flexColumns":[
                {"musicResponsiveListItemFlexColumnRenderer":{"text":{"runs":[{"text":"Song"}]}}},
                {"musicResponsiveListItemFlexColumnRenderer":{"text":{"runs":[{{{{{{runs}}}}}}]}}}
              ]
            }}
            """;

        string second = Run("Second artist", OtherArtistChannel);
        string missing = Item("aaaaaaaaaaa", Run("First artist", null) + "," + second);
        string alias = Item("bbbbbbbbbbb", Run("First artist", "UCinvalid") + "," + second);
        string valid = Item("ccccccccccc", Run("First artist", ArtistChannel) + "," + second);
        string untyped = Item("ddddddddddd", Run("Album", ArtistChannel, "MUSIC_PAGE_TYPE_ALBUM"));
        string uploader = Item("eeeeeeeeeee", Run("Uploader", ArtistChannel, "MUSIC_PAGE_TYPE_USER_CHANNEL") + "," + second);
        var response = SearchResponse.Parse("""{"contents":[""" + string.Join(",", missing, alias, valid, untyped, uploader) + "]}");

        var items = new List<ISearchResult>();
        SearchClient.ProcessVideos(response.Videos, items, new HashSet<string>(StringComparer.Ordinal), isMusicContext: true);
        var tracks = items.OfType<TrackInfo>().ToArray();
        TestAssert.Equal(5, tracks.Length);
        TestAssert.Equal("First artist", tracks[0].Author);
        TestAssert.Equal("First artist", tracks[1].Author);
        TestAssert.Null(tracks[0].ChannelId);
        TestAssert.Null(tracks[1].ChannelId);
        TestAssert.Equal(ArtistChannel, tracks[2].ChannelId);
        TestAssert.Equal("Uploader", tracks[4].Author);
        TestAssert.Equal(ArtistChannel, tracks[4].ChannelId);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: exclusion admission is row-exact and removal preserves current, played and manual positions", Group = TestGroups.Playlists)]
    public static Task TestRadioExclusionIdentityAsync()
    {
        var played = Track("played");
        var current = Track("current");
        var manual = Track("bad");
        var automaticBad = Track("bad");
        var next = Track("next");
        var seed = Track("seed");
        var owner = new RadioOwnerContext("guest", false);
        var station = new RadioSession(RadioAnchor.ForTrack(seed)) { Owner = owner };
        List<TrackInfo> queue = [played, current, manual, automaticBad, next, seed];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { played, current, automaticBad, next };
        Dictionary<string, RadioExcludedTrack> rejected = new(StringComparer.Ordinal);
        var ticket = new RadioExclusionTicket(station, automaticBad, automaticBad.Id, 7, owner);
        TestAssert.True(PlaybackEngine.CanExcludeRadioTrack(ticket, station, 7, queue, 1, current, rejected));
        TestAssert.True(!PlaybackEngine.CanExcludeRadioTrack(ticket, station, 8, queue, 1, current, rejected));
        TestAssert.True(!PlaybackEngine.CanExcludeRadioTrack(ticket, station with { ContinuationToken = "changed" }, 7, queue, 1, current, rejected));
        TestAssert.True(!PlaybackEngine.CanExcludeRadioTrack(ticket with { Track = Track("bad") }, station, 7, queue, 1, current, rejected));
        TestAssert.True(!PlaybackEngine.CanExcludeRadioTrack(ticket, station, 7, queue, 1, played, rejected));
        var protectedSeed = new RadioExclusionTicket(station, seed, seed.Id, 7, owner);
        TestAssert.True(!PlaybackEngine.CanExcludeRadioTrack(protectedSeed, station, 7, queue, 1, current, rejected));
        var item = new RadioExcludedTrack(station.StationId, automaticBad, automaticBad.Id, owner, 1);
        rejected.Add(item.TrackId, item);
        TestAssert.True(!PlaybackEngine.CanExcludeRadioTrack(ticket, station, 7, queue, 1, current, rejected));
        TestAssert.True(PlaybackEngine.RemoveExcludedFutureAutomatic(queue, 1, automatic, item.TrackId));
        TestAssert.True(queue.SequenceEqual([played, current, manual, next, seed]));
        TestAssert.True(automatic.SetEquals([played, current, next]));
        TestAssert.True(!PlaybackEngine.RemoveExcludedFutureAutomatic(queue, 1, automatic, current.Id));
        TestAssert.True(!PlaybackEngine.RemoveExcludedFutureAutomatic(queue, 1, automatic, played.Id));
        TestAssert.True(queue.SequenceEqual([played, current, manual, next, seed]));
        TestAssert.True(PlaybackEngine.CanUndoRadioExclusion(item, station with { ContinuationToken = "changed" }, rejected));
        TestAssert.True(!PlaybackEngine.CanUndoRadioExclusion(item with { }, station, rejected));
        TestAssert.True(!PlaybackEngine.CanUndoRadioExclusion(item, new RadioSession(station.Anchor), rejected));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: explicit feedback filters late pages, undo preserves ordinary removals, and committed track source overrides", Group = TestGroups.Playlists)]
    public static Task TestRadioExclusionCommitAsync()
    {
        var current = Track("current");
        var bad = Track("bad");
        var otherBad = Track("other-bad");
        var removedNormally = Track("removed");
        var good = Track("good");
        var owner = new RadioOwnerContext("guest", false);
        var station = new RadioSession(RadioAnchor.ForTrack(current)) { Owner = owner };
        var item = new RadioExcludedTrack(station.StationId, bad, bad.Id, owner, 1);
        Dictionary<string, RadioExcludedTrack> explicitRejected = new(StringComparer.Ordinal)
        {
            [bad.Id] = item,
            [otherBad.Id] = new(station.StationId, otherBad, otherBad.Id, owner, 2)
        };
        HashSet<string> ordinaryRejected = [removedNormally.Id];
        List<TrackInfo> queue = [current];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance);
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 0, QueueSource.EmptyManual, automatic,
            ordinaryRejected, [bad, otherBad, removedNormally, good], append: true, reset: false, explicitRejected.Keys));
        TestAssert.True(queue.SequenceEqual([current, good]));
        TestAssert.True(!PlaybackEngine.ApplyRadioTail(queue, 0, QueueSource.EmptyManual, automatic,
            ordinaryRejected, [bad, otherBad, removedNormally], append: false, reset: false, explicitRejected.Keys));
        TestAssert.True(explicitRejected.ContainsKey(bad.Id)); // No successful source commit yet.
        TestAssert.True(PlaybackEngine.CanUndoRadioExclusion(item, station, explicitRejected));
        explicitRejected.Remove(item.TrackId);
        TestAssert.True(queue.SequenceEqual([current, good])); // Undo permits future suggestions, not insertion.
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 0, QueueSource.EmptyManual, automatic,
            ordinaryRejected, [bad, removedNormally], append: true, reset: false, explicitRejected.Keys));
        TestAssert.True(queue.SequenceEqual([current, good, bad]));
        TestAssert.True(ordinaryRejected.Contains(removedNormally.Id));

        explicitRejected.Add(bad.Id, item);
        PlaybackEngine.CommitRadioExclusions(explicitRejected, new RadioSession(station.Anchor), reset: true);
        TestAssert.Equal(0, explicitRejected.Count);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: displayed station and owner scope resolve canonical row IDs to authoritative queue references", Group = TestGroups.Playlists)]
    public static Task TestRadioExclusionOwnerAndCanonicalAsync()
    {
        var owner = new RadioOwnerContext("guest", false);
        var login = new RadioOwnerContext("guest", true);
        var current = Track("current");
        var raw = Track("raw");
        var canonicalRow = Track("raw");
        var station = new RadioSession(RadioAnchor.ForTrack(current)) { Owner = owner };
        var rejected = new Dictionary<string, RadioExcludedTrack>(StringComparer.Ordinal);
        TrackInfo[] queue = [current, raw];
        var ticket = PlaybackEngine.CreateRadioExclusionTicket(station, station, 7, owner, queue, 0,
            current, rejected, canonicalRow.Id)!;
        TestAssert.True(ticket != null && ReferenceEquals(raw, ticket.Track) && !ReferenceEquals(canonicalRow, ticket.Track));
        TestAssert.True(PlaybackEngine.CanExcludeRadioTrack(ticket, station, 7, queue, 0, current, rejected));
        TestAssert.True(!PlaybackEngine.CanExcludeRadioTrack(ticket, station, 7, [current, canonicalRow], 0, current, rejected));
        TestAssert.True(PlaybackEngine.CreateRadioExclusionTicket(station, station, 7, login, queue, 0,
            current, rejected, canonicalRow.Id) == null);
        var replacement = new RadioSession(station.Anchor) { Owner = owner };
        TestAssert.True(PlaybackEngine.CreateRadioExclusionTicket(replacement, station, 7, owner, queue, 0,
            current, rejected, canonicalRow.Id) == null); // Old displayed queue/hover scope.
        TestAssert.True(!PlaybackEngine.CanExcludeRadioTrack(ticket, replacement, 7, queue, 0, current, rejected));

        var old = new RadioExcludedTrack(station.StationId, raw, raw.Id, owner, 1);
        rejected.Add(raw.Id, old);
        TestAssert.True(PlaybackEngine.ScopedRadioExclusionIds(rejected.Values, station, owner).SequenceEqual([raw.Id]));
        TestAssert.Equal(0, PlaybackEngine.ScopedRadioExclusionIds(rejected.Values, station, login).Count());
        TestAssert.Equal(0, PlaybackEngine.ScopedRadioExclusionIds(rejected.Values, replacement, owner).Count());
        TestAssert.True(!PlaybackEngine.CanUndoRadioExclusion(old, station with { Owner = login }, rejected));
        return Task.CompletedTask;
    }
    [TestMethod(TestCategory.Unit, "Radio: limit follows live filtering and reserve contains only eligible unqueued candidates", Group = TestGroups.Playlists)]
    public static Task TestRadioCandidateLimitAsync()
    {
        var current = Track("live-current");
        var manual = Track("live-manual");
        var blocked = Enumerable.Range(0, 31).Select(i => Track($"blocked-{i}")).ToArray();
        var valid = Enumerable.Range(0, 120).Select(i => Track($"valid-{i}")).ToArray();
        HashSet<string> ordinaryRejected = blocked.Take(15).Select(track => track.Id).ToHashSet(StringComparer.Ordinal);
        HashSet<string> explicitRejected = blocked.Skip(15).Select(track => track.Id).ToHashSet(StringComparer.Ordinal);
        var page = blocked.Concat([current, manual]).Concat(valid).ToList();
        List<TrackInfo> queue = [current, manual];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance);
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 0, QueueSource.EmptyManual, automatic, ordinaryRejected,
            page, append: true, reset: false, explicitRejected));
        TestAssert.True(queue.SequenceEqual(new[] { current, manual }.Concat(valid.Take(PlaybackEngine.RadioPageSize))));
        var reserve = PlaybackEngine.CollectRadioReserve(page, queue, ordinaryRejected, explicitRejected);
        TestAssert.Equal(PlaybackEngine.RadioReserveLimit, reserve.Count);
        TestAssert.True(reserve.SequenceEqual(valid.Skip(PlaybackEngine.RadioPageSize).Take(PlaybackEngine.RadioReserveLimit)));
        TestAssert.True(reserve.All(track => !queue.Any(item => item.Id == track.Id)));

        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: reserve replaces exact future auto slot without moving current or interleaved manual tracks", Group = TestGroups.Playlists)]
    public static Task TestRadioReserveReplacementAsync()
    {
        var played = Track("played");
        var current = Track("current");
        var bad = Track("bad");
        var manual = Track("manual");
        var next = Track("next");
        var spare = Track("spare");
        var blocked = Track("blocked");
        List<TrackInfo> queue = [played, current, bad, manual, next];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { played, current, bad, next };
        List<TrackInfo> reserve = [Track("current"), Track("manual"), blocked, Track("bad"), spare];
        TestAssert.Equal(1, PlaybackEngine.ReplaceExcludedFutureAutomatic(queue, 1, automatic, bad.Id, reserve,
            [blocked.Id], [bad.Id]));
        TestAssert.True(queue.SequenceEqual([played, current, spare, manual, next]));
        TestAssert.True(automatic.SetEquals([played, current, spare, next]));
        TestAssert.True(!reserve.Contains(spare));

        TestAssert.Equal(1, PlaybackEngine.ReplaceExcludedFutureAutomatic(queue, 1, automatic, next.Id, reserve,
            [blocked.Id], [bad.Id, next.Id]));
        TestAssert.True(queue.SequenceEqual([played, current, spare, manual]));
        TestAssert.Equal(0, PlaybackEngine.ReplaceExcludedFutureAutomatic(queue, 1, automatic, current.Id, reserve,
            [blocked.Id], [current.Id]));
        TestAssert.True(queue.SequenceEqual([played, current, spare, manual]));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: short refresh retains filtered reserve for exclusion but source edit and reset discard it", Group = TestGroups.Playlists)]
    public static Task TestRadioShortRefreshReserveAsync()
    {
        var owner = new RadioOwnerContext("profile", true);
        var current = Seed(144);
        var station = new RadioSession(RadioAnchor.ForTrack(current)) { Owner = owner };
        var refreshed = station with { ContinuationToken = "changed" };
        var old = Track("old-radio");
        var manual = Track("manual");
        var second = Track("second-old");
        var fresh = Track("fresh-radio");
        var spare = Track("spare");
        var ordinaryBlocked = Track("ordinary-rejected");
        var explicitBlocked = Track("explicit-rejected");
        List<TrackInfo> queue = [current, old, manual, second];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { old, second };
        HashSet<string> ordinaryRejected = [ordinaryBlocked.Id];
        HashSet<string> explicitRejected = [explicitBlocked.Id];
        List<TrackInfo> previousReserve = [spare, Track("spare"), Track("manual"), fresh, ordinaryBlocked, explicitBlocked];

        List<TrackInfo> page = [fresh];
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 0, QueueSource.EmptyManual, automatic, ordinaryRejected,
            page, append: false, reset: false, explicitRejected, requireNovel: true));
        TestAssert.True(queue.SequenceEqual([current, fresh, manual, second]));

        List<TrackInfo> Reserve(RadioSession next, bool append, bool reset, bool requireNovel, List<TrackInfo> candidates) =>
            PlaybackEngine.CollectRadioReserve(candidates, queue, ordinaryRejected, explicitRejected,
                PlaybackEngine.ShouldRetainRadioReserve(station, next, append, reset, requireNovel) ? previousReserve : null);

        var retained = Reserve(refreshed, append: false, reset: false, requireNovel: true, page);
        TestAssert.True(retained.SequenceEqual([spare]));
        var freshSpare = Track("fresh-spare");
        TestAssert.True(Reserve(refreshed, append: false, reset: false, requireNovel: true, [freshSpare, spare])
            .SequenceEqual([freshSpare, spare]));

        TestAssert.Equal(0, Reserve(new RadioSession(station.Anchor) { Owner = owner },
            append: false, reset: true, requireNovel: true, page).Count);
        TestAssert.Equal(0, Reserve(refreshed with { Owner = new("other", true) },
            append: false, reset: false, requireNovel: true, page).Count);

        explicitRejected.Add(fresh.Id);
        TestAssert.Equal(1, PlaybackEngine.ReplaceExcludedFutureAutomatic(queue, 0, automatic, fresh.Id, retained,
            ordinaryRejected, explicitRejected));
        TestAssert.True(queue.SequenceEqual([current, spare, manual, second]));
        TestAssert.Equal(0, retained.Count);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: partial rebuild preserves manual slots and retains valid old tail; same-only refresh is not new", Group = TestGroups.Playlists)]
    public static Task TestRadioPartialRebuildAsync()
    {
        var past = Track("past");
        var current = Track("current");
        var first = Track("first-old");
        var manual = Track("manual");
        var second = Track("second-old");
        var fresh = Track("fresh");
        List<TrackInfo> queue = [past, current, first, manual, second];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { first, second };
        HashSet<string> rejected = [];
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 1, QueueSource.EmptyManual, automatic, rejected,
            [fresh], append: false, reset: false));
        // A short response rebuilds the first auto slot while retaining another valid old candidate.
        TestAssert.True(queue.SequenceEqual([past, current, fresh, manual, second]));
        TestAssert.True(automatic.SetEquals([fresh, second]));
        TestAssert.True(!PlaybackEngine.ApplyRadioTail(queue, 1, QueueSource.EmptyManual, automatic, rejected,
            [second, fresh, manual], append: false, reset: false, requireNovel: true));
        TestAssert.True(queue.SequenceEqual([past, current, fresh, manual, second]));
        TestAssert.True(!PlaybackEngine.ApplyRadioTail(queue, 1, QueueSource.EmptyManual, automatic, rejected,
            [fresh, second], append: true, reset: false));
        TestAssert.True(queue.SequenceEqual([past, current, fresh, manual, second]));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: refresh admits novel candidate after twenty old IDs and many rejected candidates", Group = TestGroups.Playlists)]
    public static Task TestRadioLateNovelRefreshAsync()
    {
        var current = Track("current");
        var old = Enumerable.Range(0, PlaybackEngine.RadioPageSize).Select(i => Track($"old-{i}")).ToArray();
        var blocked = Enumerable.Range(0, 25).Select(i => Track($"suppressed-{i}")).ToArray();
        var novel = Track("late-novel");
        List<TrackInfo> queue = [current, .. old];
        HashSet<TrackInfo> automatic = new(old, ReferenceEqualityComparer.Instance);
        var rejected = blocked.Select(track => track.Id).ToHashSet(StringComparer.Ordinal);
        // Interleaving pages would otherwise offer twenty old candidates before this sole new one.
        List<TrackInfo> page = [.. old, .. blocked, novel];
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 0, QueueSource.EmptyManual, automatic, rejected,
            page, append: false, reset: false, requireNovel: true));
        TestAssert.True(ReferenceEquals(queue[0], current) && ReferenceEquals(queue[1], novel));
        TestAssert.Equal(PlaybackEngine.RadioPageSize + 1, queue.Count);
        TestAssert.True(queue.Skip(2).SequenceEqual(old.Take(PlaybackEngine.RadioPageSize - 1)));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: only actual queue edits replenish short tail during playing or paused playback", Group = TestGroups.Playlists)]
    public static Task TestRadioQueueEditMaintenanceAsync()
    {
        TestAssert.True(PlaybackController.ShouldMaintainRadioAfterQueueEdit(true, true, false, 18, 17));
        TestAssert.True(PlaybackController.ShouldMaintainRadioAfterQueueEdit(true, false, true, 1, 0));
        TestAssert.True(PlaybackController.ShouldMaintainRadioAfterQueueEdit(true, false, true, 8, 4));
        TestAssert.True(!PlaybackController.ShouldMaintainRadioAfterQueueEdit(false, true, false, 18, 17));
        TestAssert.True(!PlaybackController.ShouldMaintainRadioAfterQueueEdit(true, false, false, 18, 17));
        TestAssert.True(!PlaybackController.ShouldMaintainRadioAfterQueueEdit(true, false, true, 8, 3));
        TestAssert.True(!PlaybackController.ShouldMaintainRadioAfterQueueEdit(true, true, false, 0, -1));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: repeated losses restore a full page rather than targeting the already shrunken list", Group = TestGroups.Playlists)]
    public static Task TestRadioFeedbackRefillFloorAsync()
    {
        TestAssert.Equal(20, PlaybackEngine.GetFeedbackRefillTarget(19, 18));
        TestAssert.Equal(20, PlaybackEngine.GetFeedbackRefillTarget(12, 11));
        TestAssert.Equal(20, PlaybackEngine.GetFeedbackRefillTarget(12, 12));
        TestAssert.Equal(40, PlaybackEngine.GetFeedbackRefillTarget(40, 39));
        TestAssert.Equal(0, PlaybackEngine.GetFeedbackRefillTarget(20, 20));
        TestAssert.Equal(0, PlaybackEngine.GetFeedbackRefillTarget(40, 40));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: partial feedback refill continues only while useful and within round budget", Group = TestGroups.Playlists)]
    public static Task TestRadioFeedbackBoundedContinuationAsync()
    {
        var current = Track("current");
        var old = Enumerable.Range(0, 15).Select(i => Track($"old-{i}")).ToArray();
        List<TrackInfo> queue = [current, .. old];
        HashSet<TrackInfo> automatic = new(old, ReferenceEqualityComparer.Instance);
        var first = new[] { Track("new-a"), Track("new-b") };
        var second = new[] { Track("new-c"), Track("new-d") };
        var last = new[] { Track("new-e"), Track("unused") };
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 0, QueueSource.EmptyManual, automatic, [], first,
            append: true, reset: false, limit: 20 - automatic.Count));
        TestAssert.Equal(17, automatic.Count);
        TestAssert.True(PlaybackController.ShouldContinueFeedbackRefill(20, automatic.Count, 2, true));
        // Two partial pages in the last bounded continuation are admitted with the same target.
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 0, QueueSource.EmptyManual, automatic, [], second,
            append: true, reset: false, limit: 20 - automatic.Count));
        TestAssert.Equal(19, automatic.Count);
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 0, QueueSource.EmptyManual, automatic, [], last,
            append: true, reset: false, limit: 20 - automatic.Count));
        TestAssert.Equal(20, automatic.Count);
        TestAssert.True(!PlaybackController.ShouldContinueFeedbackRefill(20, automatic.Count, 1, true));
        TestAssert.True(!PlaybackController.ShouldContinueFeedbackRefill(20, 17, 1, true));
        // A duplicate-only network response must not spin through more source requests.
        bool applied = PlaybackEngine.ApplyRadioTail(queue, 0, QueueSource.EmptyManual, automatic, [], first,
            append: true, reset: false);
        TestAssert.True(!applied);
        TestAssert.True(!PlaybackController.ShouldContinueFeedbackRefill(21, automatic.Count, 2, applied));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: old option menu cannot terminate replacement or another owner's station", Group = TestGroups.Playlists)]
    public static Task TestRadioGuardedEndAdmissionAsync()
    {
        var owner = new RadioOwnerContext("fixture", true);
        var original = new RadioSession(RadioAnchor.ForTrack(Track("source"))) { Owner = owner };
        var replacement = new RadioSession(original.Anchor) { Owner = owner };
        TestAssert.True(PlaybackEngine.CanEndRadioStation(original, original.StationId, owner));
        TestAssert.True(PlaybackEngine.CanEndRadioStation(original with { ContinuationToken = "changed" }, original.StationId, owner));
        TestAssert.True(!PlaybackEngine.CanEndRadioStation(replacement, original.StationId, owner));
        TestAssert.True(!PlaybackEngine.CanEndRadioStation(original, original.StationId,
            new RadioOwnerContext("other", true)));
        TestAssert.True(!PlaybackEngine.CanEndRadioStation(null, original.StationId, owner));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: numerical feedback debt survives committed edits and canceled drafts, not owner or queue replacement", Group = TestGroups.Playlists)]
    public static Task TestRadioFeedbackDemandRebaseAsync()
    {
        var owner = new RadioOwnerContext("fixture", true);
        var original = new RadioSession(RadioAnchor.ForTrack(Track("source"))) { Owner = owner };
        var edited = original with { ActivePlaylistId = "different" };
        // A filter change retains only the numeric target for the same station and owner.
        TestAssert.True(PlaybackController.CanRebaseFeedbackDemand(original, edited, 7, 7, owner));
        TestAssert.True(PlaybackController.CanRebaseFeedbackDemand(edited, original, 7, 7, owner));
        TestAssert.True(!PlaybackController.CanRebaseFeedbackDemand(original, edited, 7, 8, owner));
        TestAssert.True(!PlaybackController.CanRebaseFeedbackDemand(original, null, 7, 7, owner));
        TestAssert.True(!PlaybackController.CanRebaseFeedbackDemand(original, new(edited.Anchor) { Owner = owner }, 7, 7, owner));
        var otherOwner = new RadioOwnerContext("other", true);
        TestAssert.True(!PlaybackController.CanRebaseFeedbackDemand(original, edited with { Owner = otherOwner }, 7, 7, owner));
        TestAssert.True(!PlaybackController.CanRebaseFeedbackDemand(original, edited, 7, 7, otherOwner));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: automatic maintenance cannot erase a failed manual request or a draft even on explicit feedback", Group = TestGroups.Playlists)]
    public static Task TestRadioDeferredRetryOwnershipAsync()
    {
        TestAssert.True(PlaybackController.CanResumeDeferredRefill(RadioWork.Idle, null, false));
        foreach (var status in new[] { RadioWork.Empty, RadioWork.Failed, RadioWork.Interrupted })
        {
            foreach (var action in new[] { RadioWork.Adding, RadioWork.Refreshing })
            {
                TestAssert.True(!PlaybackController.CanResumeDeferredRefill(status, action, false));
                TestAssert.True(PlaybackController.CanResumeDeferredRefill(status, action, true));
            }
            TestAssert.True(!PlaybackController.CanResumeDeferredRefill(status, RadioWork.Starting, true));
        }
        TestAssert.True(!PlaybackController.CanResumeDeferredRefill(RadioWork.Editing, null, true));
        TestAssert.True(!PlaybackController.CanResumeDeferredRefill(RadioWork.Background, null, true));
        // Exclusion -> newer Refresh -> failure: retain the debt but preserve Refresh's retry.
        bool explicitPrivilege = PlaybackController.KeepFeedbackPrivilegeForRequest(RadioWork.Refreshing, true);
        TestAssert.True(!explicitPrivilege);
        TestAssert.True(!PlaybackController.CanResumeDeferredRefill(RadioWork.Failed, RadioWork.Refreshing, explicitPrivilege));
        TestAssert.True(PlaybackController.KeepFeedbackPrivilegeForRequest(RadioWork.Background, true));
        // Only a new explicit feedback action after Refresh's admission can supersede its retry.
        explicitPrivilege |= true;
        TestAssert.True(PlaybackController.CanResumeDeferredRefill(RadioWork.Failed, RadioWork.Refreshing, explicitPrivilege));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: current exclusion requires the exact automatic occurrence and live transport session", Group = TestGroups.Playlists)]
    public static Task TestRadioCurrentExclusionAdmissionAsync()
    {
        var seed = Track("source");
        var current = Track("current");
        var future = Track("future");
        var manual = Track("manual");
        var owner = new RadioOwnerContext("fixture", true);
        var station = new RadioSession(RadioAnchor.ForTrack(seed)) { Owner = owner };
        List<TrackInfo> queue = [seed, current, future, manual];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { current, future };
        Dictionary<string, RadioExcludedTrack> rejected = new(StringComparer.Ordinal);
        var ticket = PlaybackEngine.CreateRadioExclusionTicket(station, station, 7, owner, queue, 1, current,
            rejected, current.Id, automatic, 12)!;
        TestAssert.True(ticket.WasCurrent && ticket.PlaybackSession == 12);
        TestAssert.True(PlaybackEngine.CanExcludeRadioTrack(ticket, station, 7, queue, 1, current, rejected, automatic, 12));
        TestAssert.True(!PlaybackEngine.CanExcludeRadioTrack(ticket, station, 7, queue, 1, current, rejected, automatic, 13));
        TestAssert.True(!PlaybackEngine.CanExcludeRadioTrack(ticket, station, 8, queue, 1, current, rejected, automatic, 12));
        TestAssert.True(!PlaybackEngine.CanExcludeRadioTrack(ticket, station, 7, queue, 2, future, rejected, automatic, 12));
        TestAssert.True(PlaybackEngine.CreateRadioExclusionTicket(station, station, 7, owner, queue, 0, seed,
            rejected, seed.Id, automatic, 12) == null);
        TestAssert.True(PlaybackEngine.CreateRadioExclusionTicket(station, station, 7, owner, queue, 3, manual,
            rejected, manual.Id, automatic, 12) == null);
        var futureTicket = PlaybackEngine.CreateRadioExclusionTicket(station, station, 7, owner, queue, 1, current,
            rejected, future.Id, automatic, 12)!;
        TestAssert.True(!futureTicket.WasCurrent);
        TestAssert.True(!PlaybackEngine.CanExcludeRadioTrack(futureTicket, station, 7, queue, 2, future,
            rejected, automatic, 12));
        queue.Add(Track("current"));
        TestAssert.True(PlaybackEngine.CreateRadioExclusionTicket(station, station, 7, owner, queue, 1, current,
            rejected, current.Id, automatic, 12) == null);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: current exclusion advances once forward, skips invalid candidates and never wraps or mutates a lonely anchor", Group = TestGroups.Playlists)]
    public static Task TestRadioCurrentExclusionSuccessorAsync()
    {
        var past = Track("past");
        var current = Track("current");
        var bad = Track("bad");
        var failed = Track("failed");
        var manual = Track("manual");
        var future = Track("future");
        List<TrackInfo> queue = [past, current, bad, failed, manual, future];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { current, bad, failed, future };
        HashSet<string> rejected = new(StringComparer.Ordinal) { current.Id, bad.Id };
        int index = 1;
        TestAssert.Equal(4, PlaybackEngine.FindRadioExclusionSuccessor(queue, index, automatic, rejected, failed.Id));
        TestAssert.True(PlaybackEngine.TryMoveAfterCurrentRadioExclusion(queue, ref index, automatic, rejected, failed.Id));
        TestAssert.Equal(3, index);
        TestAssert.True(ReferenceEquals(queue[index], manual));
        TestAssert.True(queue.SequenceEqual([past, bad, failed, manual, future]));
        TestAssert.True(!automatic.Contains(current));
        List<TrackInfo> exhausted = [past, future];
        index = 1;
        TestAssert.Equal(-1, PlaybackEngine.FindRadioExclusionSuccessor(exhausted, index, automatic, rejected, null));
        TestAssert.True(!PlaybackEngine.TryMoveAfterCurrentRadioExclusion(exhausted, ref index, automatic, rejected, null));
        TestAssert.True(exhausted.SequenceEqual([past, future]) && index == 1);
        // A later refill is the only forward successor; play/next must not wrap to past.
        var spare = Track("spare");
        exhausted.Add(spare);
        automatic.Add(spare);
        TestAssert.True(PlaybackEngine.TryMoveAfterCurrentRadioExclusion(exhausted, ref index, automatic, rejected, null));
        TestAssert.True(exhausted.SequenceEqual([past, spare]) && index == 1);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: canonical track replacement preserves automatic occurrence identity", Group = TestGroups.Playlists)]
    public static Task TestRadioCanonicalOccurrenceMembershipAsync()
    {
        var raw = Track("automatic");
        var canonical = Track("automatic");
        var manual = Track("manual");
        var canonicalManual = Track("manual");
        List<TrackInfo> queue = [raw, manual];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { raw };
        PlaybackEngine.ReplaceRadioQueueOccurrence(queue, 0, automatic, canonical);
        TestAssert.True(ReferenceEquals(queue[0], canonical) && automatic.Contains(canonical) && !automatic.Contains(raw));
        PlaybackEngine.ReplaceRadioQueueOccurrence(queue, 1, automatic, canonicalManual);
        TestAssert.True(ReferenceEquals(queue[1], canonicalManual) && !automatic.Contains(canonicalManual));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: committed advance blocks rapid transport only for its exact successor, session and queue", Group = TestGroups.Playlists)]
    public static Task TestRadioPendingAdvanceIdentityAsync()
    {
        var rejected = Track("rejected");
        var successor = Track("successor");
        TestAssert.True(PlaybackEngine.IsRadioAdvanceCurrent(successor, successor, 9, 9, 12, 12));
        TestAssert.True(!PlaybackEngine.IsRadioAdvanceCurrent(successor, rejected, 9, 9, 12, 12));
        TestAssert.True(!PlaybackEngine.IsRadioAdvanceCurrent(successor, Track("successor"), 9, 9, 12, 12));
        TestAssert.True(!PlaybackEngine.IsRadioAdvanceCurrent(successor, successor, 9, 10, 12, 12));
        TestAssert.True(!PlaybackEngine.IsRadioAdvanceCurrent(successor, successor, 9, 9, 12, 13));
        TestAssert.True(PlaybackEngine.CanFastReplayRadioAware(RepeatMode.One, false, false));
        TestAssert.True(!PlaybackEngine.CanFastReplayRadioAware(RepeatMode.One, true, false));
        TestAssert.True(!PlaybackEngine.CanFastReplayRadioAware(RepeatMode.One, false, true));
        TestAssert.True(!PlaybackEngine.CanFastReplayRadioAware(RepeatMode.All, false, false));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: refresh preserves only the current automatic identity; new station reset does not inherit it", Group = TestGroups.Playlists)]
    public static Task TestRadioRefreshCurrentMembershipAsync()
    {
        var played = Track("played");
        var current = Track("current");
        var old = Track("old");
        var next = Track("next");
        List<TrackInfo> queue = [played, current, old];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { played, current, old };
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 1, QueueSource.EmptyManual, automatic, [], [next], false, false));
        TestAssert.True(automatic.SetEquals([current, next]));
        var afterReset = Track("after-reset");
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 1, QueueSource.EmptyManual, automatic, [], [afterReset], false, true));
        TestAssert.True(automatic.SetEquals([afterReset]));
        var further = Track("further");
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 1, QueueSource.EmptyManual, automatic, [], [further], false, false));
        TestAssert.True(automatic.SetEquals([further])); // Manual/direct source is never promoted.
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: filtered selection removes the rejected paused anchor and transfers canonical automatic membership", Group = TestGroups.Playlists)]
    public static Task TestRadioFilteredWaitingAnchorAsync()
    {
        var past = Track("past");
        var excluded = Track("excluded");
        var selectedRaw = Track("selected");
        var selectedCanonical = Track("selected");
        var duplicate = Track("selected");
        var manual = Track("manual");
        List<TrackInfo> queue = [past, excluded, selectedRaw, duplicate, manual];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { excluded, selectedRaw, duplicate };
        int index = 1;
        TestAssert.True(PlaybackEngine.RemoveRejectedAnchorBeforeSelection(queue, ref index, automatic, excluded, selectedCanonical.Id));
        TestAssert.Equal(0, index);
        int prefix = PlaybackEngine.ReorderWithPriorityPrefix(queue, ref index, [excluded, selectedCanonical], selectedCanonical, automatic);
        TestAssert.Equal(1, prefix);
        TestAssert.Equal(0, index);
        TestAssert.True(queue.SequenceEqual([selectedCanonical, past, manual]));
        TestAssert.True(automatic.SetEquals([selectedCanonical]));
        var owner = new RadioOwnerContext("fixture", true);
        var station = new RadioSession(RadioAnchor.ForTrack(past)) { Owner = owner };
        TestAssert.True(PlaybackEngine.CanApplyRadioFilteredSelection(station, station.StationId, owner, 7, 7, queue, selectedCanonical.Id));
        TestAssert.True(!PlaybackEngine.CanApplyRadioFilteredSelection(null, station.StationId, owner, 7, 7, queue, selectedCanonical.Id));
        TestAssert.True(!PlaybackEngine.CanApplyRadioFilteredSelection(new RadioSession(station.Anchor) { Owner = owner },
            station.StationId, owner, 7, 7, queue, selectedCanonical.Id));
        TestAssert.True(!PlaybackEngine.CanApplyRadioFilteredSelection(station, station.StationId,
            new RadioOwnerContext("other", true), 7, 7, queue, selectedCanonical.Id));
        TestAssert.True(!PlaybackEngine.CanApplyRadioFilteredSelection(station, station.StationId, owner, 7, 8, queue, selectedCanonical.Id));
        TestAssert.True(!PlaybackEngine.CanApplyRadioFilteredSelection(station, station.StationId, owner, 7, 7, queue, excluded.Id));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: actual bounded DropOldest resolves a pending exclusion and never clears a newer intent", Group = TestGroups.Playlists)]
    public static async Task TestRadioDroppedCommandCompletionAsync()
    {
        var owner = new RadioOwnerContext("fixture", true);
        var station = new RadioSession(RadioAnchor.ForTrack(Track("source"))) { Owner = owner };
        var firstTrack = Track("first");
        var secondTrack = Track("second");
        var first = new RadioExclusionTicket(station, firstTrack, firstTrack.Id, 7, owner, true, 1);
        var second = new RadioExclusionTicket(station, secondTrack, secondTrack.Id, 7, owner, true, 2);
        RadioExclusionTicket? pending = first;
        var firstCompletion = new TaskCompletionSource<PlaybackEngine.RadioCurrentExclusionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCompletion = new TaskCompletionSource<PlaybackEngine.RadioCurrentExclusionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = System.Threading.Channels.Channel.CreateBounded<(RadioExclusionTicket Ticket,
            TaskCompletionSource<PlaybackEngine.RadioCurrentExclusionResult> Completion)>(
            new System.Threading.Channels.BoundedChannelOptions(1) { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest },
            dropped => PlaybackEngine.CompleteDroppedCurrentRadioExclusion(ref pending, dropped.Ticket, dropped.Completion));
        TestAssert.True(queue.Writer.TryWrite((first, firstCompletion)));
        pending = second;
        TestAssert.True(queue.Writer.TryWrite((second, secondCompletion)));
        TestAssert.True(firstCompletion.Task.IsCompleted && !(await firstCompletion.Task).Accepted);
        TestAssert.True(ReferenceEquals(pending, second) && !secondCompletion.Task.IsCompleted);
        TestAssert.True(!PlaybackEngine.ClearDroppedRadioIntent(ref pending, first));
        TestAssert.True(PlaybackEngine.ClearDroppedRadioIntent(ref pending, second) && pending == null);
        queue.Writer.TryComplete();
    }

    [TestMethod(TestCategory.Unit, "Playback: stale queue objects cannot replace a live canonical owner decision or device settings", Group = TestGroups.Playlists)]
    public static Task TestPlaybackQueueMetadataProjectionAsync()
    {
        var registry = new TrackRegistry();
        var retained = Seed(40);
        retained.IsLiked = true;
        retained.EqualizerPresetId = "old-eq";
        registry.RegisterOrUpdate(retained, hasUserContext: true);
        registry.Clear();

        var fresh = Seed(40);
        fresh.EqualizerPresetId = "current-eq";
        registry.RegisterOrUpdate(fresh, hasUserContext: true);
        retained.Title = "Better descriptive title";
        var projected = PlaybackEngine.ResolvePlaybackTrackProjection(registry, retained, fresh);
        TestAssert.True(ReferenceEquals(projected, fresh));
        TestAssert.Equal("Better descriptive title", projected.Title);
        TestAssert.True(!projected.IsLiked && retained.IsLiked);
        TestAssert.Equal("current-eq", projected.EqualizerPresetId);

        // A stale load may have returned just before the owner invalidation. The current
        // registry generation still wins; a deliberately cleared EQ is not missing metadata.
        fresh.EqualizerPresetId = null;
        TestAssert.True(ReferenceEquals(fresh, PlaybackEngine.ResolvePlaybackTrackProjection(registry, retained, retained)));
        TestAssert.True(!fresh.IsLiked);
        TestAssert.Null(fresh.EqualizerPresetId);
        TestAssert.Equal("old-eq", retained.EqualizerPresetId);

        registry.Clear();
        var cold = PlaybackEngine.ResolvePlaybackTrackProjection(registry, retained, retained);
        TestAssert.True(!ReferenceEquals(cold, retained) && !cold.IsLiked);
        TestAssert.Equal("old-eq", cold.EqualizerPresetId); // Device-wide fields survive a cold projection.
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: only new explicit feedback renews the bounded refill budget", Group = TestGroups.Playlists)]
    public static Task TestRadioFeedbackRefillRenewalAsync()
    {
        TestAssert.Equal(1, PlaybackController.MergeFeedbackRefillRounds(1, 2, false));
        TestAssert.Equal(2, PlaybackController.MergeFeedbackRefillRounds(1, 2, true));
        TestAssert.Equal(2, PlaybackController.MergeFeedbackRefillRounds(2, 2, true));
        TestAssert.Equal(2, PlaybackController.MergeFeedbackRefillRounds(1, 99, true));
        TestAssert.True(PlaybackController.ShouldContinueFeedbackRefill(20, 19, 2, true));
        TestAssert.True(!PlaybackController.ShouldContinueFeedbackRefill(20, 19, 2, false));
        // No-progress does not continue the old wave; only a genuine post-admission
        // gesture enters deferred debt for a fresh bounded wave.
        TestAssert.True(PlaybackController.ShouldDeferCoalescedFeedback(true, true));
        TestAssert.True(!PlaybackController.ShouldDeferCoalescedFeedback(false, true));
        TestAssert.True(!PlaybackController.ShouldDeferCoalescedFeedback(true, false));
        TestAssert.True(!PlaybackController.ShouldContinueFeedbackRefill(20, 19, 1, true));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: stopped natural exhaustion keeps only a live owned queue anchor", Group = TestGroups.Playlists)]
    public static Task TestRadioExhaustedAnchorAsync()
    {
        var last = Seed(30);
        var station = new RadioSession(RadioAnchor.ForTrack(last)) { Owner = new("fixture", true) };
        TestAssert.True(PlaybackEngine.ShouldKeepExhaustedRadioAnchor(true, station, [last], 0, last));
        TestAssert.True(!PlaybackEngine.ShouldKeepExhaustedRadioAnchor(false, station, [last], 0, last));
        TestAssert.True(!PlaybackEngine.ShouldKeepExhaustedRadioAnchor(true, null, [last], 0, last));
        TestAssert.True(!PlaybackEngine.ShouldKeepExhaustedRadioAnchor(true, station with { Owner = null }, [last], 0, last));
        TestAssert.True(!PlaybackEngine.ShouldKeepExhaustedRadioAnchor(true, station, [last], 0, Seed(31)));
        TestAssert.True(!PlaybackEngine.ShouldKeepExhaustedRadioAnchor(true, station, [last], 0, null));
        long replaceSequence = 4;
        long admittedSequence = replaceSequence;
        int pauseEpoch = 5;
        PlaybackEngine.AdvanceStopEpochs(ref pauseEpoch, ref replaceSequence, preserveQueueSequence: true);
        TestAssert.Equal(6, pauseEpoch);
        TestAssert.Equal(admittedSequence, replaceSequence);
        TestAssert.True(PlaybackEngine.CanApplyRadioTail(admittedSequence, replaceSequence, station, station, last, last));
        TestAssert.Equal(1, PlaybackEngine.ComputeNextIndex(0, 2, false, true));
        PlaybackEngine.AdvanceStopEpochs(ref pauseEpoch, ref replaceSequence, preserveQueueSequence: false);
        TestAssert.Equal(7, pauseEpoch);
        TestAssert.Equal(admittedSequence + 1, replaceSequence);
        TestAssert.True(!PlaybackEngine.CanApplyRadioTail(admittedSequence, replaceSequence, station, station, last, last));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: starting on active track replaces the entire queue around it", Group = TestGroups.Playlists)]
    public static Task TestRadioStartReplacesEntireQueueAsync()
    {
        var before = Track("before");
        var current = Track("current");
        var manual = Track("manual");
        var oldAuto = Track("old-auto");
        var next = Track("next");
        var recycled = Track("before");
        var blank = new TrackInfo { Id = "blank", Title = "   " };
        List<TrackInfo> queue = [before, current, manual, oldAuto];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { oldAuto };
        HashSet<string> rejected = ["before", "old-auto"];

        // Empty or blank-only suggestions must not wipe the existing queue.
        TestAssert.True(!PlaybackEngine.ApplyRadioTail(queue, 1, QueueSource.EmptyManual, automatic, rejected,
            [Track("current"), blank], append: false, reset: true, replaceQueue: true));
        TestAssert.True(queue.SequenceEqual([before, current, manual, oldAuto]));
        TestAssert.Equal(2, rejected.Count);

        // Starting radio creates a fresh [current, ..suggestions] queue without keeping old prefix or manual rows.
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 1, QueueSource.EmptyManual, automatic, rejected,
            [Track("current"), blank, next, Track("next"), recycled], append: false, reset: true, replaceQueue: true));
        TestAssert.True(queue.SequenceEqual([current, next, recycled]));
        TestAssert.True(ReferenceEquals(queue[0], current));
        TestAssert.True(automatic.SetEquals([next, recycled]));
        TestAssert.Equal(0, rejected.Count);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: auto re-seed prioritizes liked and early tracks while respecting exclusions and limits", Group = TestGroups.Playlists)]
    public static Task TestRadioAutoReseedSelectionAsync()
    {
        static TrackInfo YtSeed(int id) => new() { Id = $"yt_{id:D11}", Title = $"seed-{id}" };
        var anchor = YtSeed(1);
        var unlikedEarly = YtSeed(2);
        var dislikedLiked = YtSeed(3);
        dislikedLiked.IsLiked = true;
        dislikedLiked.IsDisliked = true;
        var likedPlayed = YtSeed(4);
        likedPlayed.IsLiked = true;
        var excludedEarly = YtSeed(5);
        var likedUpcoming = YtSeed(6);
        likedUpcoming.IsLiked = true;
        var tail = YtSeed(7);
        var station = new RadioSession(RadioAnchor.ForTrack(anchor))
        {
            ActiveFilters = [YtmRadioFilterCatalog.TryGetKnown("eY", out var highEnergy) ? highEnergy : default]
        };
        TrackInfo[] queue = [anchor, unlikedEarly, dislikedLiked, likedPlayed, excludedEarly, likedUpcoming, tail];
        HashSet<string> excluded = [excludedEarly.Id];

        // Liked played track wins over unliked early track and upcoming tracks, preserving active filters.
        var first = PlaybackController.SelectAutoReseedPlan(station, queue, currentIndex: 4, excluded);
        TestAssert.True(first != null);
        TestAssert.Equal(likedPlayed.GetRawId(), first!.Value.SeedVideoId);
        TestAssert.True(first.Value.Plan.ActivePlaylistId.StartsWith(YtmRadioPlaylistIdBuilder.FilteredMixPrefix, StringComparison.Ordinal));
        TestAssert.True(first.Value.Plan.UsedReseedVideoIds.SequenceEqual([likedPlayed.GetRawId()]));

        // After using liked played, liked upcoming wins next.
        var second = PlaybackController.SelectAutoReseedPlan(first.Value.Plan, queue, currentIndex: 4, excluded);
        TestAssert.True(second != null);
        TestAssert.Equal(likedUpcoming.GetRawId(), second!.Value.SeedVideoId);

        // Once likes are exhausted, earliest valid played track wins (not the last track).
        var third = PlaybackController.SelectAutoReseedPlan(second.Value.Plan, queue, currentIndex: 4, excluded);
        TestAssert.True(third != null);
        TestAssert.Equal(unlikedEarly.GetRawId(), third!.Value.SeedVideoId);

        // Respects the per-station auto re-seed cap.
        var capped = station with { UsedReseedVideoIds = Enumerable.Range(0, PlaybackController.MaxAutoReseedsPerStation).Select(i => $"vid{i:D8}").ToArray() };
        TestAssert.True(PlaybackController.SelectAutoReseedPlan(capped, queue, currentIndex: 4, excluded) == null);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: novel candidate detection rejects duplicate, excluded, and blank pages", Group = TestGroups.Playlists)]
    public static Task TestHasNovelRadioCandidateAsync()
    {
        var anchor = Track("anchor");
        var queued = Track("queued");
        var excluded = Track("excluded");
        var blank = new TrackInfo { Id = "local_blank", Title = "   " };
        var novel = Track("novel");
        TrackInfo[] queue = [anchor, queued];
        HashSet<string> excludedIds = [excluded.Id];

        TestAssert.True(!PlaybackController.HasNovelRadioCandidate([], queue, excludedIds, null, anchor.Id, anchor.Id));
        TestAssert.True(!PlaybackController.HasNovelRadioCandidate([anchor, queued, excluded, blank], queue, excludedIds, null, anchor.Id, anchor.Id));
        TestAssert.True(PlaybackController.HasNovelRadioCandidate([anchor, queued, excluded, blank, novel], queue, excludedIds, null, anchor.Id, anchor.Id));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: filtered fallback prioritizes same-artist neighbors and preserves anchor", Group = TestGroups.Playlists)]
    public static async Task TestFilteredNeighborReseedAsync()
    {
        TestAssert.True(YtmRadioFilterCatalog.TryGetKnown("pY", out var popular));
        var anchorTrack = new TrackInfo { Id = "S8YiH5pajQ0", Title = "На луне", Author = "Midix", ChannelId = "UC_MIDIX" };
        var otherArtist = new TrackInfo { Id = "xIozGIl6lxI", Title = "Вечно", Author = "sqaute", ChannelId = "UC_OTHER" };
        var sameArtist = new TrackInfo { Id = "tssIb-YdysY", Title = "Запах крови", Author = "Midix", ChannelId = "UC_MIDIX" };
        var thirdTrack = new TrackInfo { Id = "x57QTKe-f3I", Title = "лицемер", Author = "volhey", ChannelId = "UC_THIRD" };
        var resultTrack = new TrackInfo { Id = "ZhAdNW1lyho", Title = "что тебя гложет", Author = "k0vertessence", ChannelId = "UC_FOURTH" };

        var plan = new RadioSession(RadioAnchor.ForTrack(anchorTrack))
        {
            ActiveFilters = [popular],
            ActivePlaylistId = YtmRadioPlaylistIdBuilder.Build(anchorTrack.Id, null, [popular])
        };

        var ordered = PlaybackController.SelectFilteredFallbackSeeds(
            plan, [anchorTrack, otherArtist, sameArtist, thirdTrack], direction: null, maxSeeds: 3);
        TestAssert.Equal(3, ordered.Count);
        TestAssert.Equal(sameArtist.GetRawId(), ordered[0]);
        TestAssert.Equal(otherArtist.GetRawId(), ordered[1]);
        TestAssert.Equal(thirdTrack.GetRawId(), ordered[2]);

        var provider = new FakeNeighborRadioProvider(req =>
        {
            if (req.PlaylistId == "RDAMVMS8YiH5pajQ0")
                return new YtmRadioPage([anchorTrack, otherArtist, sameArtist, thirdTrack], null, [], req.PlaylistId, true, false);
            if (req.PlaylistId == "RDATpYvtssIb-YdysY")
                return new YtmRadioPage([sameArtist, resultTrack], "next_cur", [], "RDATpYvtssIb-YdysY", false, false);
            return null;
        });

        var hit = await PlaybackController.TryFilteredNeighborReseedAsync(provider, plan, direction: null, CancellationToken.None)
            .ConfigureAwait(false);
        TestAssert.True(hit.HasValue);
        TestAssert.Equal(1, hit!.Value.Attempts);
        TestAssert.Equal("RDATpYvtssIb-YdysY", hit.Value.Plan.ActivePlaylistId);
        TestAssert.Equal(anchorTrack.GetRawId(), hit.Value.Plan.Anchor.SeedVideoId);
        TestAssert.Equal(2, hit.Value.Page.Tracks.Count);
        TestAssert.Equal("next_cur", hit.Value.Updated.ContinuationToken);

        // A neighbor returning mismatched/unfiltered RDAMVM must be rejected.
        var badProvider = new FakeNeighborRadioProvider(req =>
        {
            if (req.PlaylistId == "RDAMVMS8YiH5pajQ0")
                return new YtmRadioPage([anchorTrack, sameArtist], null, [], req.PlaylistId, true, false);
            if (req.PlaylistId == "RDATpYvtssIb-YdysY")
                return new YtmRadioPage([sameArtist, resultTrack], null, [], "RDAMVMtssIb-YdysY", true, false);
            return null;
        });

        var miss = await PlaybackController.TryFilteredNeighborReseedAsync(badProvider, plan, direction: null, CancellationToken.None)
            .ConfigureAwait(false);
        TestAssert.False(miss.HasValue);
    }

    private sealed class FakeNeighborRadioProvider(Func<YtmRadioRequest, YtmRadioPage?> onPage) : IRadioMetadataProvider
    {
        public Task<YtmRadioPage?> GetRadioPageAsync(YtmRadioRequest request, CancellationToken ct) =>
            Task.FromResult(onPage(request));

        public Task<YtmRadioPage?> GetRadioContinuationAsync(string continuationToken, CancellationToken ct) =>
            Task.FromResult<YtmRadioPage?>(null);
    }

}
