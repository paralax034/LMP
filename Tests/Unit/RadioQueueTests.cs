using LMP.Core.Youtube.Bridge;
using LMP.Core.Youtube.Search;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

public static class RadioQueueTests
{
    [TestMethod(TestCategory.Unit, "Radio: draft edits preserve active sources and rotate requests", Group = TestGroups.Playlists)]
    public static Task TestRadioSourceEditAsync()
    {
        var items = new[] { Seed(1), Seed(2), Seed(3), Seed(4) };
        var original = new RadioSession(items.Select(RadioSource.Single).ToArray());
        var changed = original.Edit([RadioSource.Single(items[0])], true)!;
        TestAssert.Equal(4, original.Sources.Count);
        TestAssert.Equal(3, changed.Sources.Count);
        TestAssert.True(changed.Edit(changed.Sources, true) == null);
        TestAssert.True(original.Seeds().SequenceEqual(items[..3]));
        TestAssert.True((original with { Round = 1 }).Seeds().SequenceEqual(items[1..]));
        TestAssert.Equal(4, changed.Edit(original.Sources, false)!.Sources.Count);
        return Task.CompletedTask;
    }

    private static TrackInfo Track(string id) => new() { Id = "local_" + id, Title = id };

    private static TrackInfo Seed(int id) => new() { Id = id.ToString("D11"), Title = $"seed-{id}" };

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

    [TestMethod(TestCategory.Unit, "Radio: only identical ordered source snapshots cancel a draft", Group = TestGroups.Playlists)]
    public static Task TestRadioDraftRestorationAsync()
    {
        var a = RadioSource.Single(Track("a"));
        var b = RadioSource.Single(Track("b"));
        var active = new RadioSession([a], Round: 7);
        var draft = active.Edit([b], false)!;
        var restored = draft.Edit([b], true)!;
        TestAssert.True(restored.HasSameSources(active));
        TestAssert.True(!draft.HasSameSources(active));
        TestAssert.True(!new RadioSession([a, b]).HasSameSources(new([b, a])));
        var playlist = new RadioSource("playlist:p", "playlist", [Track("a"), Track("b")], RadioSourceKind.Playlist);
        var changedPlaylist = new RadioSource("playlist:p", "playlist", [Track("b"), Track("a")], RadioSourceKind.Playlist);
        TestAssert.True(!new RadioSession([playlist]).HasSameSources(new([changedPlaylist])));
        var ticket = new PlaybackController.RadioIntent(12, active, active);
        TestAssert.True(PlaybackController.MatchesRadioPreparation(ticket, 12, active with { Round = 8 }));
        TestAssert.True(!PlaybackController.MatchesRadioPreparation(ticket, 13, active));
        TestAssert.True(!PlaybackController.MatchesRadioPreparation(ticket, 12, draft));
        TestAssert.True(PlaybackController.MatchesCommittedRadioPlan(ticket, active));
        TestAssert.True(!PlaybackController.MatchesCommittedRadioPlan(ticket, draft));
        TestAssert.True(!PlaybackController.MatchesCommittedRadioPlan(ticket, active with { Round = 8 }));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: refresh and append cannot supersede foreground work", Group = TestGroups.Playlists)]
    public static Task TestRadioReloadExclusionAsync()
    {
        foreach (var work in new[] { RadioWork.Starting, RadioWork.Editing, RadioWork.Refreshing, RadioWork.Adding })
            TestAssert.True(!PlaybackController.CanReloadRadioWork(work, false));
        foreach (var work in new[] { RadioWork.Idle, RadioWork.Background, RadioWork.Empty, RadioWork.Failed, RadioWork.Interrupted })
        {
            TestAssert.True(PlaybackController.CanReloadRadioWork(work, false));
            TestAssert.True(!PlaybackController.CanReloadRadioWork(work, true));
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
        var active = new RadioSession([RadioSource.Single(before)]);
        TestAssert.True(!PlaybackEngine.CanApplyRadioTail(4, 4, active, active, before, now));
        TestAssert.True(PlaybackEngine.CanApplyRadioTail(4, 4, active, active, now, now));
        TestAssert.True(!PlaybackEngine.CanApplyRadioTail(4, 5, active, active, now, now));
        TestAssert.True(!PlaybackEngine.CanApplyRadioTail(4, 4, active, active with { Round = 1 }, now, now));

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

    [TestMethod(TestCategory.Unit, "Radio: stale playlist menu actions cannot invert their meaning", Group = TestGroups.Playlists)]
    public static Task TestPlaylistRadioActionAsync()
    {
        var a = new RadioSource("playlist:a", "a", [Track("a")], RadioSourceKind.Playlist);
        var b = new RadioSource("playlist:b", "b", [Track("b")], RadioSourceKind.Playlist);
        var session = new RadioSession([a, b]);
        var single = new RadioSession([a]);
        TestAssert.True(UI.Features.Library.LibraryViewModel.IsPlaylistRadioActionValid(UI.Features.Library.PlaylistRadioAction.Remove, session, a.Key));
        TestAssert.True(!UI.Features.Library.LibraryViewModel.IsPlaylistRadioActionValid(UI.Features.Library.PlaylistRadioAction.Remove, single, a.Key));
        TestAssert.True(!UI.Features.Library.LibraryViewModel.IsPlaylistRadioActionValid(UI.Features.Library.PlaylistRadioAction.Remove, single, b.Key));
        TestAssert.True(!UI.Features.Library.LibraryViewModel.IsPlaylistRadioActionValid(UI.Features.Library.PlaylistRadioAction.Add, session, a.Key));
        TestAssert.True(UI.Features.Library.LibraryViewModel.IsPlaylistRadioActionValid(UI.Features.Library.PlaylistRadioAction.Add, single, b.Key));
        TestAssert.True(!UI.Features.Library.LibraryViewModel.IsPlaylistRadioActionValid(UI.Features.Library.PlaylistRadioAction.Add, null, b.Key));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: deferred admission rejects replaced transport and canceled radio work", Group = TestGroups.Playlists)]
    public static Task TestRadioDeferredAdmissionAsync()
    {
        var station = new RadioSession([RadioSource.Single(Track("source"))]);
        var old = new PlaybackEngine.RadioStartSnapshot(8, 41, 9, 3, station, "old-track");
        using var request = new CancellationTokenSource();
        TestAssert.True(PlaybackEngine.CanAdmitRadioStart(old, old, request.Token));
        TestAssert.True(!PlaybackEngine.CanAdmitRadioStart(old, old with { Epoch = 9 }, request.Token));
        TestAssert.True(!PlaybackEngine.CanAdmitRadioStart(old, old with { Session = 10 }, request.Token));
        TestAssert.True(!PlaybackEngine.CanAdmitRadioStart(old, old with { ReplaceSequence = 42 }, request.Token));
        TestAssert.True(!PlaybackEngine.CanAdmitRadioStart(old, old with { PauseEpoch = 4 }, request.Token));
        TestAssert.True(!PlaybackEngine.CanAdmitRadioStart(old, old with { Station = station with { Round = 1 } }, request.Token));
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

    private static TrackInfo ArtistTrack(string id, string? channel = ArtistChannel, bool official = true, bool music = true) =>
        new()
        {
            Id = id,
            Title = id,
            Author = "Same artist name",
            ChannelId = channel,
            IsOfficialArtist = official,
            IsMusic = music,
            ArtistEvidence = new("Same artist name", channel)
        };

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
        TestAssert.True(tracks[0].ChannelId == null && RadioSource.Artist(tracks[0]) == null);
        TestAssert.True(tracks[1].ChannelId == null && RadioSource.Artist(tracks[1]) == null);
        TestAssert.Equal(ArtistChannel, tracks[2].ChannelId);
        TestAssert.Equal("artist:" + ArtistChannel, RadioSource.Artist(tracks[2])!.Key);
        TestAssert.Equal("First artist", RadioSource.Artist(tracks[2])!.Title);
        TestAssert.True(RadioSource.Artist(tracks[3]) == null);
        TestAssert.Equal("Uploader", tracks[4].Author);
        TestAssert.Equal(ArtistChannel, tracks[4].ChannelId);
        TestAssert.True(RadioSource.Artist(tracks[4]) == null);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: legacy and mismatched merged metadata cannot supply artist identity", Group = TestGroups.Playlists)]
    public static Task TestRadioArtistEvidenceMergeAsync()
    {
        var legacy = ArtistTrack("aaaaaaaaaaa");
        legacy.ArtistEvidence = null;
        TestAssert.True(RadioSource.Artist(legacy) == null);
        var verified = ArtistTrack("aaaaaaaaaaa");
        legacy.UpdateMetadata(verified);
        TestAssert.True(RadioSource.Artist(legacy) != null);

        var conflicting = ArtistTrack("aaaaaaaaaaa", OtherArtistChannel);
        conflicting.ArtistEvidence = null;
        legacy.UpdateMetadata(conflicting);
        TestAssert.True(RadioSource.Artist(legacy) == null);
        legacy.UpdateMetadata(verified);
        TestAssert.True(RadioSource.Artist(legacy) != null);

        var ambiguous = ArtistTrack("aaaaaaaaaaa");
        ambiguous.ChannelId = null;
        ambiguous.ArtistEvidence = RadioArtistEvidence.Unverified;
        legacy.UpdateMetadata(ambiguous);
        TestAssert.Equal(ArtistChannel, legacy.ChannelId); // Existing metadata merge may retain the channel.
        TestAssert.True(RadioSource.Artist(legacy) == null); // But the fresh lookup revoked evidence.
        var mismatch = ArtistTrack("aaaaaaaaaaa");
        mismatch.Author = "Different artist";
        TestAssert.True(RadioSource.Artist(mismatch) == null);
        legacy.UpdateMetadata(mismatch);
        TestAssert.True(RadioSource.Artist(legacy) == null);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: artist identity needs a known music channel and keeps the selected recording", Group = TestGroups.Playlists)]
    public static Task TestRadioArtistIdentityAsync()
    {
        var selected = ArtistTrack("aaaaaaaaaaa");
        var other = ArtistTrack("bbbbbbbbbbb");
        var source = RadioSource.Artist(selected)!;
        TestAssert.Equal(RadioSourceKind.Artist, source.Kind);
        TestAssert.Equal("artist:" + ArtistChannel, source.Key);
        TestAssert.Equal(source.Key, RadioSource.Artist(other)!.Key);
        TestAssert.True(RadioSource.Artist(ArtistTrack("ccccccccccc", OtherArtistChannel))!.Key != source.Key);
        TestAssert.True(RadioSource.Artist(ArtistTrack("ddddddddddd", null)) == null);
        TestAssert.True(RadioSource.Artist(ArtistTrack("eeeeeeeeeee", "not-a-channel")) == null);
        TestAssert.True(RadioSource.Artist(ArtistTrack("ffffffffff", ArtistChannel)) == null);
        TestAssert.True(RadioSource.Artist(ArtistTrack("ggggggggggg", official: false)) == null);
        TestAssert.True(RadioSource.Artist(ArtistTrack("hhhhhhhhhhh", music: false)) == null);

        var resolved = source.ResolveArtistSeeds([other, selected, ArtistTrack("ccccccccccc", OtherArtistChannel)]);
        TestAssert.True(resolved.Tracks.SequenceEqual([selected, other]));
        TestAssert.True(resolved.ArtistSeedsResolved);
        TestAssert.True(source.ResolveArtistSeeds([]).Tracks.SequenceEqual([selected]));
        TestAssert.True(new RadioSession([source]).HasSameSources(new([resolved])));
        TestAssert.True(!new RadioSession([source]).HasSameSources(new([RadioSource.Single(selected)])));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: mixed sources share seed pages but receive separate turns", Group = TestGroups.Playlists)]
    public static Task TestRadioMixedSourceFairnessAsync()
    {
        var recording = ArtistTrack("aaaaaaaaaaa");
        var recording2 = ArtistTrack("bbbbbbbbbbb");
        var artist = RadioSource.Artist(recording)!.ResolveArtistSeeds([recording2]);
        var playlistTrack = ArtistTrack("ccccccccccc", OtherArtistChannel);
        var playlist = new RadioSource("playlist:p", "playlist", [playlistTrack], RadioSourceKind.Playlist);
        var station = new RadioSession([artist, RadioSource.Single(recording), playlist]);
        var seeds = station.SeedGroups().ToArray();
        TestAssert.Equal(3, seeds.Length);
        TestAssert.True(seeds.Select(seed => seed.SourceIndex).SequenceEqual([0, 1, 2]));
        TestAssert.Equal(2, seeds.Select(seed => seed.Track.Id).Distinct().Count());

        var common = Track("common");
        var a = Track("a");
        var b = Track("b");
        var c = Track("c");
        Dictionary<string, List<TrackInfo>> pages = new()
        {
            [recording.Id] = [common, a, b],
            [playlistTrack.Id] = [common, c]
        };
        var suggestions = RadioSession.MixSuggestions(seeds, pages, new(StringComparer.Ordinal));
        TestAssert.True(suggestions.SequenceEqual([common, a, c, b]));

        var two = new RadioSession([artist, playlist]);
        var twoSeeds = two.SeedGroups().ToArray();
        TestAssert.True(twoSeeds.Select(seed => seed.SourceIndex).SequenceEqual([0, 1, 0]));
        TestAssert.Equal(3, twoSeeds.Select(seed => seed.Track.Id).Distinct().Count());
        var many = new RadioSession([artist, playlist, RadioSource.Single(recording), RadioSource.Single(Seed(5)), RadioSource.Single(Seed(6))]);
        var seen = Enumerable.Range(0, 5).SelectMany(round => (many with { Round = round }).SeedGroups())
            .Select(seed => seed.SourceIndex).Distinct().ToArray();
        TestAssert.Equal(5, seen.Length);
        TestAssert.True(Enumerable.Range(0, 5).All(round => (many with { Round = round }).SeedGroups().Count() <= 3));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: stale artist menu actions cannot invert intent or remove the last source", Group = TestGroups.Playlists)]
    public static Task TestRadioArtistActionAsync()
    {
        var artist = RadioSource.Artist(ArtistTrack("aaaaaaaaaaa"))!;
        var song = RadioSource.Single(Track("song"));
        var active = new RadioSession([artist, song]);
        var onlyArtist = new RadioSession([artist]);
        var onlyTrack = new RadioSession([song]);
        TestAssert.True(PlaybackController.IsArtistRadioActionValid(PlaybackController.ArtistRadioAction.Start, null, artist.Key));
        TestAssert.True(PlaybackController.IsArtistRadioActionValid(PlaybackController.ArtistRadioAction.Add, onlyTrack, artist.Key));
        TestAssert.True(!PlaybackController.IsArtistRadioActionValid(PlaybackController.ArtistRadioAction.Add, active, artist.Key));
        TestAssert.True(!PlaybackController.IsArtistRadioActionValid(PlaybackController.ArtistRadioAction.Add, null, artist.Key));
        TestAssert.True(PlaybackController.IsArtistRadioActionValid(PlaybackController.ArtistRadioAction.Remove, active, artist.Key));
        TestAssert.True(!PlaybackController.IsArtistRadioActionValid(PlaybackController.ArtistRadioAction.Remove, onlyArtist, artist.Key));
        TestAssert.True(!PlaybackController.IsArtistRadioActionValid(PlaybackController.ArtistRadioAction.Remove, onlyTrack, artist.Key));
        var ticket = new PlaybackController.RadioIntent(3, active, active);
        TestAssert.True(!PlaybackController.MatchesRadioPreparation(ticket, 4, onlyTrack));
        TestAssert.True(!PlaybackController.MatchesCommittedRadioPlan(ticket, onlyTrack));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: station memory records only committed source removals and bounds history", Group = TestGroups.Playlists)]
    public static Task TestRadioMemoryCommittedEditAsync()
    {
        var sources = new[] { "a", "b", "c", "d", "e" }.Select(id => RadioSource.Single(Track(id))).ToArray();
        var station = new RadioSession(sources);
        var owner = new RadioOwnerContext("guest", false);
        var memory = new RadioMemoryState();
        memory.Synchronize(station, owner);
        var draft = station.Edit(sources[..4], true)!;
        TestAssert.Equal(station.StationId, draft.StationId);
        TestAssert.Equal(station.StationId, (station with { Round = 4 }).StationId);
        TestAssert.True(station.StationId != new RadioSession(sources).StationId);
        TestAssert.True(!PlaybackController.MatchesRadioPreparation(new(3, station, station, owner), 3, new(sources)));
        TestAssert.Equal(0, memory.Snapshot(station, draft, owner, false).RemovedSources.Count);
        TestAssert.Equal(0, memory.Snapshot(station, station, owner, true).RemovedSources.Count); // Canceled draft.

        memory.CommitEdit(station, draft, owner);
        var snapshot = memory.Snapshot(draft, draft, owner, true);
        TestAssert.Equal(3, snapshot.RemovedSources.Count);
        TestAssert.True(snapshot.RemovedSources.Select(item => item.Source).SequenceEqual(sources[..3]));
        var token = snapshot.RemovedSources[0];
        TestAssert.True(memory.CanRestore(token, draft, draft, owner, true));
        TestAssert.True(!memory.CanRestore(token with { }, draft, draft, owner, true)); // A copied/stale token is not authority.
        TestAssert.True(!memory.CanRestore(token, draft, draft, owner, false));
        var restoreDraft = draft.Edit([token.Source], false)!;
        TestAssert.True(!memory.CanRestore(token, draft, restoreDraft, owner, true));
        TestAssert.True(memory.CanRestore(token, draft, draft, owner, true)); // Failed restore did not consume it.
        memory.CommitEdit(draft, restoreDraft, owner);
        TestAssert.True(!memory.CanRestore(token, restoreDraft, restoreDraft, owner, true));
        TestAssert.Equal(2, memory.Snapshot(restoreDraft, restoreDraft, owner, true).RemovedSources.Count);

        var removeAgain = restoreDraft.Edit([token.Source], true)!;
        memory.CommitEdit(restoreDraft, removeAgain, owner);
        var newToken = memory.Snapshot(removeAgain, removeAgain, owner, true).RemovedSources[0];
        TestAssert.True(newToken.Source == token.Source && !ReferenceEquals(token, newToken));
        TestAssert.True(!memory.CanRestore(token, removeAgain, removeAgain, owner, true));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: station memory tracks only explicit current-track events and ordered local like completions", Group = TestGroups.Playlists)]
    public static Task TestRadioMemoryExplicitEvidenceAsync()
    {
        var a = ArtistTrack("aaaaaaaaaaa");
        var b = ArtistTrack("bbbbbbbbbbb");
        var c = ArtistTrack("ccccccccccc");
        var station = new RadioSession([RadioSource.Single(ArtistTrack("ddddddddddd"))]);
        var owner = new RadioOwnerContext("guest", false);
        var memory = new RadioMemoryState();
        a.IsLiked = true;
        TestAssert.Equal(0, memory.Snapshot(station, station, owner, true).TrackSuggestions.Count);
        TestAssert.True(memory.CaptureLike(station, owner, a, b.Id) == null);
        var failed = memory.CaptureLike(station, owner, a, a.Id)!.Value;
        memory.DropLike(failed);
        TestAssert.True(!memory.CompleteLike(failed, station, owner, a, true, true));

        var old = memory.CaptureLike(station, owner, a, a.Id)!.Value;
        var newer = memory.CaptureLike(station, owner, a, a.Id)!.Value;
        TestAssert.True(!memory.CompleteLike(old, station, owner, a, true, false));
        TestAssert.True(!memory.CompleteLike(newer, station, owner, a, false, false));
        var like = memory.CaptureLike(station, owner, a, a.Id)!.Value;
        TestAssert.True(memory.CompleteLike(like, station with { Round = 2 }, owner, a, true, true));
        var liked = memory.Snapshot(station, station, owner, true).TrackSuggestions[0];
        TestAssert.Equal(RadioMemoryReason.Liked, liked.Reason);
        TestAssert.True(memory.RecordRepeat(station, owner, a));
        TestAssert.True(!memory.CanRestore(liked, station, station, owner, true)); // Reason changed; old token is stale.
        var unlike = memory.CaptureLike(station, owner, a, b.Id)!.Value;
        TestAssert.True(memory.CompleteLike(unlike, station, owner, a, false, false));
        TestAssert.Equal(RadioMemoryReason.Repeated, memory.Snapshot(station, station, owner, true).TrackSuggestions[0].Reason);

        TestAssert.True(memory.RecordRepeat(station, owner, b));
        TestAssert.True(memory.RecordRepeat(station, owner, c));
        var bounded = memory.Snapshot(station, station, owner, true).TrackSuggestions;
        TestAssert.True(bounded.Select(item => item.Source.Key).SequenceEqual([c.Id, b.Id]));
        var seed = station.Sources[0].Tracks[0];
        TestAssert.True(!memory.RecordRepeat(station, owner, seed));
        var seedLike = memory.CaptureLike(station, owner, seed, seed.Id)!.Value;
        TestAssert.True(!memory.CompleteLike(seedLike, station, owner, seed, true, true));
        TestAssert.True(memory.Snapshot(station, station, owner, true).TrackSuggestions
            .Select(item => item.Source.Key).SequenceEqual([c.Id, b.Id]));
        var active = station.Edit([RadioSource.Single(c)], false)!;
        TestAssert.Equal(1, memory.Snapshot(station, active, owner, false).TrackSuggestions.Count);
        TestAssert.Equal(2, memory.Snapshot(station, station, owner, true).TrackSuggestions.Count); // Failed add keeps evidence.
        memory.CommitEdit(station, active, owner);
        TestAssert.True(memory.Snapshot(active, active, owner, true).TrackSuggestions.All(item => item.Source.Key != c.Id));
        TestAssert.True(memory.RecordRepeat(active, owner, a));
        TestAssert.True(memory.Snapshot(active, active, owner, true).TrackSuggestions
            .Select(item => item.Source.Key).SequenceEqual([a.Id, b.Id]));
        var removed = active.Edit([RadioSource.Single(c)], true)!;
        memory.CommitEdit(active, removed, owner);
        TestAssert.True(!memory.RecordRepeat(removed, owner, c));
        var afterRemoval = memory.Snapshot(removed, removed, owner, true);
        TestAssert.Equal(c.Id, afterRemoval.RemovedSources[0].Source.Key);
        TestAssert.True(afterRemoval.TrackSuggestions.Select(item => item.Source.Key).SequenceEqual([a.Id, b.Id]));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: newly committed queue must match the captured playback track before recording evidence", Group = TestGroups.Playlists)]
    public static Task TestRadioMemoryCurrentCaptureAsync()
    {
        var old = ArtistTrack("aaaaaaaaaaa");
        var next = ArtistTrack("bbbbbbbbbbb");
        var station = new RadioSession([RadioSource.Single(next)]);
        TrackInfo[] queue = [next, old];
        TestAssert.True(!PlaybackEngine.IsRadioMemoryCurrent(station, queue, 0, old));
        TestAssert.True(!PlaybackEngine.IsRadioMemoryCurrent(station, queue, -1, next));
        TestAssert.True(!PlaybackEngine.IsRadioMemoryCurrent(station, queue, 2, next));
        TestAssert.True(!PlaybackEngine.IsRadioMemoryCurrent(station, queue, 0, null));
        TestAssert.True(!PlaybackEngine.IsRadioMemoryCurrent(null, queue, 0, next));
        TestAssert.True(PlaybackEngine.IsRadioMemoryCurrent(station, queue, 0, next));
        TestAssert.True(PlaybackEngine.IsRadioMemoryCurrent(station, queue, 1, old));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: confirmed external unlike revokes only the recorded like, never repeat", Group = TestGroups.Playlists)]
    public static Task TestRadioMemoryExternalUnlikeAsync()
    {
        var a = ArtistTrack("aaaaaaaaaaa");
        var b = ArtistTrack("bbbbbbbbbbb");
        var station = new RadioSession([RadioSource.Single(b)]);
        var owner = new RadioOwnerContext("guest", false);
        var memory = new RadioMemoryState();
        a.IsLiked = true;
        TestAssert.True(!memory.RevokeUnliked(station, owner, a)); // Passive positive state never creates evidence.
        var like = memory.CaptureLike(station, owner, a, a.Id)!.Value;
        TestAssert.True(memory.CompleteLike(like, station, owner, a, true, true));
        TestAssert.True(memory.RecordRepeat(station, owner, a));
        var pending = memory.CaptureLike(station, owner, a, a.Id)!.Value;
        a.IsLiked = false;
        TestAssert.True(!memory.RevokeUnliked(station, owner)); // Do not observe optimism while explicit local write is pending.
        memory.DropLike(pending);
        TestAssert.True(!memory.RevokeUnliked(station, owner, b)); // Unrelated track notification.
        TestAssert.True(memory.RevokeUnliked(station, owner)); // A confirmed liked-playlist removal.
        TestAssert.Equal(RadioMemoryReason.Repeated, memory.Snapshot(station, station, owner, true).TrackSuggestions[0].Reason);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: station memory rejects old accounts, ended stations and pending like tickets", Group = TestGroups.Playlists)]
    public static Task TestRadioMemoryContextAsync()
    {
        var a = ArtistTrack("aaaaaaaaaaa");
        var seed = RadioSource.Single(ArtistTrack("bbbbbbbbbbb"));
        var station = new RadioSession([seed]);
        var guest = new RadioOwnerContext("guest", false);
        var loggingIn = new RadioOwnerContext("guest", true);
        TestAssert.True(guest != loggingIn); // Profile can still be guest while actual authorization changes.
        var memory = new RadioMemoryState();
        memory.RecordRepeat(station, guest, a);
        var token = memory.Snapshot(station, station, guest, true).TrackSuggestions[0];
        var like = memory.CaptureLike(station, guest, a, a.Id)!.Value;
        TestAssert.True(!memory.CanRestore(token, station, station, loggingIn, true));
        TestAssert.True(!memory.CompleteLike(like, station, loggingIn, a, true, true));
        TestAssert.True(!memory.RecordRepeat(station, loggingIn, a));
        TestAssert.Equal(Guid.Empty, memory.Snapshot(station, station, loggingIn, true).StationId);

        var newStation = new RadioSession([seed]);
        TestAssert.True(memory.RecordRepeat(newStation, loggingIn, a));
        var second = memory.Snapshot(newStation, newStation, loggingIn, true).TrackSuggestions[0];
        TestAssert.True(!memory.CanRestore(token, newStation, newStation, loggingIn, true));
        TestAssert.True(memory.CanRestore(second, newStation, newStation, loggingIn, true));
        memory.Synchronize(null, loggingIn);
        TestAssert.Equal(Guid.Empty, memory.Snapshot(null, null, loggingIn, true).StationId);
        TestAssert.True(!memory.CanRestore(second, null, null, loggingIn, true));
        var third = new RadioSession([seed]);
        TestAssert.Equal(0, memory.Snapshot(third, third, loggingIn, true).TrackSuggestions.Count);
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
        var station = new RadioSession([RadioSource.Single(seed)]) { Owner = owner };
        List<TrackInfo> queue = [played, current, manual, automaticBad, next, seed];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { played, current, automaticBad, next };
        Dictionary<string, RadioExcludedTrack> rejected = new(StringComparer.Ordinal);
        var ticket = new RadioExclusionTicket(station, automaticBad, automaticBad.Id, 7, owner);
        TestAssert.True(PlaybackEngine.CanExcludeRadioTrack(ticket, station, 7, queue, 1, current, rejected));
        TestAssert.True(!PlaybackEngine.CanExcludeRadioTrack(ticket, station, 8, queue, 1, current, rejected));
        TestAssert.True(!PlaybackEngine.CanExcludeRadioTrack(ticket, station with { Round = 1 }, 7, queue, 1, current, rejected));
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
        TestAssert.True(PlaybackEngine.CanUndoRadioExclusion(item, station with { Round = 2 }, rejected));
        TestAssert.True(!PlaybackEngine.CanUndoRadioExclusion(item with { }, station, rejected));
        TestAssert.True(!PlaybackEngine.CanUndoRadioExclusion(item, new RadioSession(station.Sources), rejected));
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
        var station = new RadioSession([RadioSource.Single(current)]) { Owner = owner };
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
        var playlist = new RadioSource("playlist:p", "playlist", [bad], RadioSourceKind.Playlist);
        PlaybackEngine.CommitRadioExclusions(explicitRejected, station.Edit([playlist], false), reset: false);
        TestAssert.True(explicitRejected.ContainsKey(bad.Id)); // A group is not an explicit direct-track override.
        TestAssert.True(PlaybackEngine.CanUndoRadioExclusion(item, station, explicitRejected));
        explicitRejected.Remove(item.TrackId);
        TestAssert.True(queue.SequenceEqual([current, good])); // Undo permits future suggestions, not insertion.
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 0, QueueSource.EmptyManual, automatic,
            ordinaryRejected, [bad, removedNormally], append: true, reset: false, explicitRejected.Keys));
        TestAssert.True(queue.SequenceEqual([current, good, bad]));
        TestAssert.True(ordinaryRejected.Contains(removedNormally.Id));

        explicitRejected.Add(bad.Id, item);
        var draft = station.Edit([RadioSource.Single(bad)], false)!;
        TestAssert.True(explicitRejected.ContainsKey(bad.Id)); // A failed/canceled draft does not override.
        PlaybackEngine.CommitRadioExclusions(explicitRejected, draft, reset: false);
        TestAssert.True(!explicitRejected.ContainsKey(bad.Id) && explicitRejected.ContainsKey(otherBad.Id));
        TestAssert.True(ordinaryRejected.Contains(removedNormally.Id));
        PlaybackEngine.CommitRadioExclusions(explicitRejected, new RadioSession(station.Sources), reset: true);
        TestAssert.Equal(0, explicitRejected.Count);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: station exclusion removes positive memory evidence and invalidates a pending like", Group = TestGroups.Playlists)]
    public static Task TestRadioExclusionMemoryAsync()
    {
        var selected = ArtistTrack("aaaaaaaaaaa");
        var station = new RadioSession([RadioSource.Single(ArtistTrack("bbbbbbbbbbb"))]);
        var owner = new RadioOwnerContext("guest", false);
        var memory = new RadioMemoryState();
        TestAssert.True(memory.RecordRepeat(station, owner, selected));
        var token = memory.Snapshot(station, station, owner, true).TrackSuggestions[0];
        var like = memory.CaptureLike(station, owner, selected, selected.Id)!.Value;
        memory.SuppressTrack(station, owner, selected.Id);
        TestAssert.True(!memory.CanRestore(token, station, station, owner, true));
        TestAssert.True(!memory.CompleteLike(like, station, owner, selected, true, true));
        TestAssert.Equal(0, memory.Snapshot(station, station, owner, true).TrackSuggestions.Count);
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
        var station = new RadioSession([RadioSource.Single(current)]) { Owner = owner };
        var rejected = new Dictionary<string, RadioExcludedTrack>(StringComparer.Ordinal);
        TrackInfo[] queue = [current, raw];
        var ticket = PlaybackEngine.CreateRadioExclusionTicket(station, station, 7, owner, queue, 0,
            current, rejected, canonicalRow.Id)!;
        TestAssert.True(ticket != null && ReferenceEquals(raw, ticket.Track) && !ReferenceEquals(canonicalRow, ticket.Track));
        TestAssert.True(PlaybackEngine.CanExcludeRadioTrack(ticket, station, 7, queue, 0, current, rejected));
        TestAssert.True(!PlaybackEngine.CanExcludeRadioTrack(ticket, station, 7, [current, canonicalRow], 0, current, rejected));
        TestAssert.True(PlaybackEngine.CreateRadioExclusionTicket(station, station, 7, login, queue, 0,
            current, rejected, canonicalRow.Id) == null);
        var replacement = new RadioSession(station.Sources) { Owner = owner };
        TestAssert.True(PlaybackEngine.CreateRadioExclusionTicket(replacement, station, 7, owner, queue, 0,
            current, rejected, canonicalRow.Id) == null); // Old displayed queue/hover scope.
        TestAssert.True(!PlaybackEngine.CanExcludeRadioTrack(ticket, replacement, 7, queue, 0, current, rejected));

        var old = new RadioExcludedTrack(station.StationId, raw, raw.Id, owner, 1);
        rejected.Add(raw.Id, old);
        TestAssert.True(PlaybackEngine.ScopedRadioExclusionIds(rejected.Values, station, owner).SequenceEqual([raw.Id]));
        TestAssert.Equal(0, PlaybackEngine.ScopedRadioExclusionIds(rejected.Values, station, login).Count());
        TestAssert.Equal(0, PlaybackEngine.ScopedRadioExclusionIds(rejected.Values, replacement, owner).Count());
        TestAssert.True(!PlaybackEngine.CanUndoRadioExclusion(old, station with { Owner = login }, rejected));
        TestAssert.Equal(owner, station.Edit([RadioSource.Single(raw)], false)!.Owner);
        TestAssert.Equal(owner, (station with { Round = 4 }).Owner);
        var memory = new RadioMemoryState();
        TestAssert.Equal(Guid.Empty, memory.Snapshot(station, station, login, true).StationId); // Even first observation cannot bind old station to new owner.
        return Task.CompletedTask;
    }
    [TestMethod(TestCategory.Unit, "Radio: independent source visit cursors cover aligned groups and skip excluded group recordings", Group = TestGroups.Playlists)]
    public static Task TestRadioIndependentVisitsAsync()
    {
        var groups = Enumerable.Range(0, 4)
            .Select(i => new RadioSource($"playlist:{i}", $"playlist {i}",
                Enumerable.Range(0, 4).Select(j => Seed(i * 4 + j)).ToArray(), RadioSourceKind.Playlist)).ToArray();
        var station = new RadioSession(groups);
        for (int i = 0; i < groups.Length; i++)
        {
            var seen = Enumerable.Range(0, 16)
                .SelectMany(round => (station with { Round = round }).SeedGroups())
                .Where(seed => seed.SourceIndex == i).Select(seed => seed.Track.Id).ToHashSet(StringComparer.Ordinal);
            TestAssert.True(seen.SetEquals(groups[i].Tracks.Select(track => track.Id)));
        }

        HashSet<string> rejected = [groups[0].Tracks[0].Id, groups[0].Tracks[1].Id];
        TestAssert.True(Enumerable.Range(0, 16).SelectMany(round => (station with { Round = round }).SeedGroups(rejected))
            .All(seed => !rejected.Contains(seed.Track.Id)));
        var anchor = station.Edit([RadioSource.Single(groups[0].Tracks[0])], remove: false)!;
        TestAssert.Equal(station.StationId, anchor.StationId);
        TestAssert.True(anchor.SeedGroups(rejected).Any(seed => seed.SourceIndex == 0 && seed.Track.Id == groups[0].Tracks[0].Id));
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

        // The controller must keep candidates after the original page-size cutoff for final admission.
        var seed = RadioSource.Single(Seed(1));
        var station = new RadioSession([seed]);
        Dictionary<string, List<TrackInfo>> pages = new() { [seed.Key] = page };
        var pooled = RadioSession.MixSuggestions(station.SeedGroups(), pages, [], int.MaxValue);
        TestAssert.True(pooled.SequenceEqual(page));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: same metadata yields bounded, repeatable discovery across station starts and refreshes", Group = TestGroups.Playlists)]
    public static Task TestRadioDiscoveryBandsAsync()
    {
        var seed = Seed(140);
        var ranked = Enumerable.Range(0, 24).Select(i => Track($"rank-{i}")).ToArray();
        var station = new RadioSession([RadioSource.Single(seed)]) { StationId = Guid.Empty };

        List<TrackInfo> Mix(RadioSession plan, RadioWork work)
        {
            var page = ranked.ToList();
            plan.VaryDiscoveryPage(page, seed.Id, work);
            Dictionary<string, List<TrackInfo>> pages = new() { [seed.Id] = page };
            var round = new RadioFetchedRound(plan.SeedGroups().ToArray(), pages, new HashSet<string> { seed.Id }, []);
            var mixed = round.Mix(plan, new HashSet<string>());
            TestAssert.True(round.Mix(plan, new HashSet<string>()).SequenceEqual(mixed));
            return mixed;
        }

        var first = Mix(station, RadioWork.Starting);
        TestAssert.True(first.SequenceEqual(Mix(station, RadioWork.Starting)));
        TestAssert.True(first.ToHashSet().SetEquals(ranked));
        HashSet<TrackInfo> lead = [];
        for (int i = 0; i < 6; i++)
        {
            var next = Mix(station with { Round = i }, RadioWork.Refreshing);
            TestAssert.True(lead.Add(next[0]));
            for (int j = 0; j < next.Count; j++)
                TestAssert.Equal(j / 6, Array.IndexOf(ranked, next[j]) / 6);
        }

        // Six-wide rank bands straddle the real twenty-slot cutoff, not just rearrange the same top twenty.
        var autos = new HashSet<TrackInfo>(ReferenceEqualityComparer.Instance);
        var initial = PlaybackEngine.ComposeRadio([], -1, QueueSource.EmptyManual, autos, [seed, .. first], 1);
        TestAssert.True(ReferenceEquals(seed, initial[0]));
        var initialIds = initial.Skip(1).ToHashSet();
        bool differentSelection = false;
        for (int i = 1; i <= 8; i++)
        {
            var other = station with { StationId = new Guid(i, 0, 0, new byte[8]) };
            var otherQueue = PlaybackEngine.ComposeRadio([], -1, QueueSource.EmptyManual, autos, [seed, .. Mix(other, RadioWork.Starting)], 1);
            TestAssert.Equal(PlaybackEngine.RadioPageSize + 1, otherQueue.Count);
            TestAssert.True(ReferenceEquals(seed, otherQueue[0]));
            differentSelection |= !initialIds.SetEquals(otherQueue.Skip(1));
        }
        TestAssert.True(differentSelection);
        foreach (var work in new[] { RadioWork.Adding, RadioWork.Background, RadioWork.Editing })
            TestAssert.True(Mix(station, work).SequenceEqual(ranked));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: repeated identical pages reach new cohorts without cycling or shrinking a small pool", Group = TestGroups.Playlists)]
    public static Task TestRadioDiscoveryHistoryAsync()
    {
        var seed = Seed(141);
        var station = new RadioSession([RadioSource.Single(seed)]) { StationId = Guid.Empty };
        var pool = Enumerable.Range(0, 80).Select(i => Track($"candidate-{i}")).ToArray();
        var past = Track("past");
        var manual = Track("manual");
        var blocked = Track("station-rejected");
        var source = QueueSource.EmptyManual;
        HashSet<TrackInfo> automatic = new(pool.Take(20), ReferenceEqualityComparer.Instance);
        List<TrackInfo> queue = [past, seed, pool[0], manual, .. pool.Skip(1).Take(19)];
        HashSet<string> rejected = [blocked.Id];
        var history = new RadioDiscoveryHistory();
        var seen = automatic.ToHashSet();
        for (int i = 1; i <= 3; i++)
        {
            var plan = station with { Round = i };
            List<TrackInfo> page = [seed, manual, blocked, .. pool, pool[22]];
            plan.VaryDiscoveryPage(page, seed.Id, RadioWork.Refreshing);
            var round = new RadioFetchedRound(plan.SeedGroups().ToArray(),
                new Dictionary<string, List<TrackInfo>> { [seed.Id] = page }, new HashSet<string> { seed.Id }, []);
            var mixed = round.Mix(plan, rejected);
            TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 1, source, automatic, rejected, mixed,
                append: false, reset: false, requireNovel: true, discovery: history));
            TestAssert.True(automatic.All(seen.Add));
            TestAssert.True(queue[0] == past && queue[1] == seed && queue[3] == manual);
            TestAssert.Equal(23, queue.Count);
            TestAssert.True(!queue.Contains(blocked));
        }

        TestAssert.Equal(80, seen.Count);
        Dictionary<string, int> ranks = new(StringComparer.Ordinal);
        history.CopyRanksTo(ranks);
        TestAssert.Equal(60, ranks.Count);
        TestAssert.True(automatic.All(track => history.Rank(track.Id) == 0));
        TestAssert.True(!ranks.ContainsKey(manual.Id) && !ranks.ContainsKey(seed.Id) && !ranks.ContainsKey(past.Id));
        var retained = queue.ToArray();
        TestAssert.True(!PlaybackEngine.ApplyRadioTail(queue, 1, source, automatic, rejected, retained,
            append: false, reset: false, requireNovel: true, discovery: history));
        TestAssert.True(queue.SequenceEqual(retained));
        // A recently offered recording is still eligible if it is the only one available outside the live queue.
        var returning = pool.First(track => history.Rank(track.Id) > 0);
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 1, source, automatic, rejected, [blocked, returning],
            append: false, reset: false, requireNovel: true, discovery: history));
        TestAssert.Equal(retained.Length, queue.Count);
        TestAssert.True(automatic.Contains(returning) && !queue.Contains(blocked) && queue[3] == manual);
        // Only the three latest successful replacement batches survive, even after the pool is exhausted.
        ranks.Clear();
        history.CopyRanksTo(ranks);
        TestAssert.True(ranks.Count is > 0 and <= 60);
        history.Clear();
        TestAssert.True(pool.All(track => history.Rank(track.Id) == 0));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: discovery interleaves artist, track and playlist, retaining unique eligible metadata", Group = TestGroups.Playlists)]
    public static Task TestRadioDiscoverySourceMixAsync()
    {
        var artist = RadioSource.Artist(ArtistTrack("aaaaaaaaaaa"))!;
        var track = RadioSource.Single(Seed(142));
        var playlist = new RadioSource("playlist:p", "playlist", [Seed(143)], RadioSourceKind.Playlist);
        var station = new RadioSession([artist, track, playlist]) { StationId = Guid.Empty };
        var seeds = station.SeedGroups().ToArray();
        var blocked = Track("blocked");
        var common = Track("shared");
        var eligible = Enumerable.Range(0, 3)
            .Select(g => Enumerable.Range(0, 12).Select(i => Track($"group-{g}-{i}")).ToArray()).ToArray();
        var pages = new Dictionary<string, List<TrackInfo>>(StringComparer.Ordinal);
        foreach (var seed in seeds)
        {
            List<TrackInfo> page = [.. eligible[seed.SourceIndex], common, blocked, common, seed.Track];
            station.VaryDiscoveryPage(page, seed.Track.Id, RadioWork.Starting);
            pages.Add(seed.Track.Id, page);
        }
        TestAssert.Equal(3, pages.Count);
        var round = new RadioFetchedRound(seeds, pages, seeds.Select(s => s.Track.Id).ToHashSet(StringComparer.Ordinal), []);
        var mixed = round.Mix(station, new HashSet<string> { blocked.Id });
        for (int i = 0; i < 18; i++) TestAssert.True(eligible[i % 3].Contains(mixed[i]));
        TestAssert.Equal(37, mixed.Count);
        TestAssert.Equal(1, mixed.Count(candidate => candidate == common));
        TestAssert.True(!mixed.Contains(blocked) && seeds.All(seed => !mixed.Contains(seed.Track)));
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
        var station = new RadioSession([RadioSource.Single(current)]) { Owner = owner };
        var refreshed = station with { Round = 1 };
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

        var edited = station.Edit([RadioSource.Single(Seed(145))], remove: false)!;
        TestAssert.Equal(0, Reserve(edited, append: false, reset: false, requireNovel: false, page).Count);
        TestAssert.Equal(0, Reserve(edited, append: false, reset: false, requireNovel: true, page).Count);
        TestAssert.Equal(0, Reserve(new RadioSession(station.Sources) { Owner = owner },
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

    [TestMethod(TestCategory.Unit, "Radio: failed or empty round advances the next attempt without altering the committed station", Group = TestGroups.Playlists)]
    public static Task TestRadioAttemptProgressAsync()
    {
        var owner = new RadioOwnerContext("fixture", true);
        var station = new RadioSession([RadioSource.Single(Track("a")), RadioSource.Single(Track("b"))], Round: 2)
            { Owner = owner };
        TestAssert.Equal(3, PlaybackController.NextRadioRound(station, Guid.Empty, 99));
        TestAssert.Equal(6, PlaybackController.NextRadioRound(station, station.StationId, 5));
        TestAssert.Equal(2, station.Round);
        var anchor = RadioSource.Single(Track("positive"));
        var tuned = station.Edit([anchor], remove: false)!;
        TestAssert.True(tuned.StationId == station.StationId && tuned.Owner == owner &&
            tuned.Sources[0] == anchor && tuned.Sources.Count == 3 && tuned.Round == 0);
        var captured = new PlaybackController.RadioIntent(7, station, station, owner);
        TestAssert.True(PlaybackController.MatchesRadioPreparation(captured, 7, station with { Round = 3 }));
        TestAssert.True(!PlaybackController.MatchesRadioPreparation(captured, 8, station));
        TestAssert.True(!PlaybackController.MatchesRadioPreparation(captured, 7, new(station.Sources)));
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

    [TestMethod(TestCategory.Unit, "Radio: hidden fallback prefers station evidence, avoids repeats, blocked/local/manual rows, then exhausts", Group = TestGroups.Playlists)]
    public static Task TestRadioFallbackSeedSelectionAsync()
    {
        var played = ArtistTrack("yt_aaaaaaaaaaa");
        var current = ArtistTrack("yt_bbbbbbbbbbb");
        var ordinary = ArtistTrack("yt_ccccccccccc");
        var favorite = ArtistTrack("yt_ddddddddddd");
        var manual = ArtistTrack("yt_eeeeeeeeeee");
        var local = Track("local");
        List<TrackInfo> queue = [played, current, local, ordinary, manual, favorite];
        HashSet<TrackInfo> automatic = new(ReferenceEqualityComparer.Instance) { played, ordinary, local, favorite };
        HashSet<string> blocked = new(StringComparer.Ordinal) { played.Id };
        HashSet<string> preferred = new(StringComparer.Ordinal) { favorite.Id, manual.Id };
        TestAssert.True(ReferenceEquals(favorite,
            PlaybackEngine.SelectRadioFallbackSeed(queue, 1, automatic, blocked, preferred)));
        blocked.Add(favorite.Id);
        TestAssert.True(ReferenceEquals(ordinary,
            PlaybackEngine.SelectRadioFallbackSeed(queue, 1, automatic, blocked, preferred)));
        blocked.Add(ordinary.Id);
        TestAssert.True(PlaybackEngine.SelectRadioFallbackSeed(queue, 1, automatic, blocked, preferred) == null);
        blocked.Clear();
        blocked.Add(favorite.Id);
        blocked.Add(ordinary.Id);
        TestAssert.True(ReferenceEquals(played,
            PlaybackEngine.SelectRadioFallbackSeed(queue, 1, automatic, blocked, preferred)));
        TestAssert.True(PlaybackEngine.SelectRadioFallbackSeed(queue, -1, automatic, blocked, preferred) == null);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: fallback append restores repeated exclusions without duplicate, manual or current mutation", Group = TestGroups.Playlists)]
    public static Task TestRadioFallbackRestorationAsync()
    {
        var current = Track("current");
        var manual = Track("manual");
        var future = Enumerable.Range(0, 20).Select(i => Track($"auto-{i}")).ToArray();
        List<TrackInfo> queue = [current, .. future.Take(5), manual, .. future.Skip(5)];
        HashSet<TrackInfo> automatic = new(future, ReferenceEqualityComparer.Instance);
        var rejected = future.Take(9).Select(track => track.Id).ToHashSet(StringComparer.Ordinal);
        List<TrackInfo> reserve = [];
        foreach (var id in rejected)
            TestAssert.Equal(1, PlaybackEngine.ReplaceExcludedFutureAutomatic(queue, 0, automatic, id, reserve, [], rejected));
        TestAssert.Equal(11, automatic.Count);
        TestAssert.Equal(20, PlaybackEngine.GetFeedbackRefillTarget(12, 11));
        var fresh = Enumerable.Range(0, 25).Select(i => Track($"new-{i}")).ToArray();
        List<TrackInfo> repeatedPrimary = [.. future, current, manual];
        TestAssert.True(!PlaybackEngine.ApplyRadioTail(queue, 0, QueueSource.EmptyManual, automatic, [], repeatedPrimary,
            append: true, reset: false, rejected, limit: 9));
        List<TrackInfo> fallbackPage = [.. repeatedPrimary, .. fresh, fresh[0]];
        TestAssert.True(PlaybackEngine.ApplyRadioTail(queue, 0, QueueSource.EmptyManual, automatic, [], fallbackPage,
            append: true, reset: false, rejected, limit: 9));
        TestAssert.Equal(20, automatic.Count);
        TestAssert.True(ReferenceEquals(queue[0], current) && ReferenceEquals(queue[1], manual));
        TestAssert.True(queue.Skip(2).Take(11).SequenceEqual(future.Skip(9)));
        TestAssert.True(queue.Skip(13).SequenceEqual(fresh.Take(9)));
        TestAssert.True(!queue.Any(track => rejected.Contains(track.Id)));
        TestAssert.Equal(queue.Count, queue.Select(track => track.Id).Distinct().Count());
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: multiple history restores remain admissible in one same-owner draft without duplicate or stale actions", Group = TestGroups.Playlists)]
    public static Task TestRadioMultipleMemoryRestoresAsync()
    {
        var owner = new RadioOwnerContext("fixture", true);
        var anchor = RadioSource.Single(Track("anchor"));
        var first = RadioSource.Single(Track("first"));
        var second = RadioSource.Single(Track("second"));
        var original = new RadioSession([anchor, first, second]) { Owner = owner };
        var committed = original.Edit([first, second], remove: true)!;
        var memory = new RadioMemoryState();
        memory.Synchronize(original, owner);
        memory.CommitEdit(original, committed, owner);
        var snapshot = memory.Snapshot(committed, committed, owner, true);
        var firstItem = snapshot.RemovedSources.Single(item => item.Source.Key == first.Key);
        var secondItem = snapshot.RemovedSources.Single(item => item.Source.Key == second.Key);
        TestAssert.True(memory.CanRestore(firstItem, committed, committed, owner, true));
        var pending = committed.Edit([firstItem.Source], remove: false)!;
        bool canRestore = PlaybackController.CanRestoreRadioMemoryDuringEdit(RadioWork.Editing, committed, pending, owner);
        TestAssert.True(canRestore);
        TestAssert.True(!memory.CanRestore(firstItem, committed, pending, owner, canRestore));
        TestAssert.True(memory.CanRestore(secondItem, committed, pending, owner, canRestore));
        var combined = pending.Edit([secondItem.Source], remove: false)!;
        TestAssert.Equal(3, combined.Sources.Count);
        TestAssert.Equal(committed.StationId, combined.StationId);
        TestAssert.True(!PlaybackController.CanRestoreRadioMemoryDuringEdit(RadioWork.Failed, committed, pending, owner));
        TestAssert.True(!PlaybackController.CanRestoreRadioMemoryDuringEdit(RadioWork.Starting, committed, pending, owner));
        TestAssert.True(!PlaybackController.CanRestoreRadioMemoryDuringEdit(RadioWork.Editing, committed,
            new RadioSession([anchor]) { Owner = owner }, owner));
        TestAssert.True(!PlaybackController.CanRestoreRadioMemoryDuringEdit(RadioWork.Editing, committed, pending,
            new RadioOwnerContext("other", true)));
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
        var original = new RadioSession([RadioSource.Single(Track("source"))]) { Owner = owner };
        var replacement = new RadioSession(original.Sources) { Owner = owner };
        TestAssert.True(PlaybackEngine.CanEndRadioStation(original, original.StationId, owner));
        TestAssert.True(PlaybackEngine.CanEndRadioStation(original with { Round = 4 }, original.StationId, owner));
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
        var original = new RadioSession([RadioSource.Single(Track("source"))]) { Owner = owner };
        var edited = original.Edit([RadioSource.Single(Track("another"))], remove: false)!;
        TestAssert.True(!original.HasSameSources(edited));
        // A successful source edit reuses only the numeric target; a canceled draft goes back
        // to the original committed sources, also retaining that target.
        TestAssert.True(PlaybackController.CanRebaseFeedbackDemand(original, edited, 7, 7, owner));
        TestAssert.True(PlaybackController.CanRebaseFeedbackDemand(edited, original, 7, 7, owner));
        TestAssert.True(!PlaybackController.CanRebaseFeedbackDemand(original, edited, 7, 8, owner));
        TestAssert.True(!PlaybackController.CanRebaseFeedbackDemand(original, null, 7, 7, owner));
        TestAssert.True(!PlaybackController.CanRebaseFeedbackDemand(original, new(edited.Sources) { Owner = owner }, 7, 7, owner));
        var otherOwner = new RadioOwnerContext("other", true);
        TestAssert.True(!PlaybackController.CanRebaseFeedbackDemand(original, edited with { Owner = otherOwner }, 7, 7, owner));
        TestAssert.True(!PlaybackController.CanRebaseFeedbackDemand(original, edited, 7, 7, otherOwner));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: automatic maintenance cannot erase a failed manual request or a draft even on explicit feedback", Group = TestGroups.Playlists)]
    public static Task TestRadioDeferredRetryOwnershipAsync()
    {
        TestAssert.True(PlaybackController.CanResumeDeferredRefill(RadioWork.Idle, false, null, false));
        foreach (var status in new[] { RadioWork.Empty, RadioWork.Failed, RadioWork.Interrupted })
        {
            foreach (var action in new[] { RadioWork.Adding, RadioWork.Refreshing })
            {
                TestAssert.True(!PlaybackController.CanResumeDeferredRefill(status, false, action, false));
                TestAssert.True(PlaybackController.CanResumeDeferredRefill(status, false, action, true));
            }
            TestAssert.True(!PlaybackController.CanResumeDeferredRefill(status, true, RadioWork.Editing, false));
            TestAssert.True(!PlaybackController.CanResumeDeferredRefill(status, true, RadioWork.Editing, true));
            TestAssert.True(!PlaybackController.CanResumeDeferredRefill(status, false, RadioWork.Starting, true));
        }
        TestAssert.True(!PlaybackController.CanResumeDeferredRefill(RadioWork.Editing, true, null, true));
        TestAssert.True(!PlaybackController.CanResumeDeferredRefill(RadioWork.Background, false, null, true));
        // Exclusion -> newer Refresh -> failure: retain the debt but preserve Refresh's retry.
        bool explicitPrivilege = PlaybackController.KeepFeedbackPrivilegeForRequest(RadioWork.Refreshing, true);
        TestAssert.True(!explicitPrivilege);
        TestAssert.True(!PlaybackController.CanResumeDeferredRefill(RadioWork.Failed, false, RadioWork.Refreshing, explicitPrivilege));
        TestAssert.True(PlaybackController.KeepFeedbackPrivilegeForRequest(RadioWork.Background, true));
        // Only a new explicit feedback action after Refresh's admission can supersede its retry.
        explicitPrivilege |= true;
        TestAssert.True(PlaybackController.CanResumeDeferredRefill(RadioWork.Failed, false, RadioWork.Refreshing, explicitPrivilege));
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
        var station = new RadioSession([RadioSource.Single(seed)]) { Owner = owner };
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

    [TestMethod(TestCategory.Unit, "Radio: background request planning stops at actual novel gap, deduplicates recent primary success and retries failures", Group = TestGroups.Playlists)]
    public static Task TestRadioBackgroundRequestPlanningAsync()
    {
        const long now = 10_000;
        var current = Track("current");
        var existing = Track("existing");
        var excluded = Track("excluded");
        var novelA = Track("novel-a");
        var novelB = Track("novel-b");
        List<TrackInfo> queue = [current, existing];
        int requests = 0;
        // Reserve filled the target, so background source lookup is not needed.
        if (PlaybackController.ShouldFetchBackgroundPrimary(0, 0, now, null)) requests++;
        TestAssert.Equal(0, requests);
        var primary = new[] { novelA, novelB };
        if (PlaybackController.ShouldFetchBackgroundPrimary(2, 0, now, null)) requests++;
        int eligible = PlaybackEngine.CollectRadioReserve(primary, queue, [], [excluded.Id]).Count;
        if (PlaybackController.ShouldFetchBackgroundPrimary(2, eligible, now, null)) requests++;
        TestAssert.Equal(1, requests);
        var duplicates = new[] { current, existing, excluded, Track("excluded") };
        TestAssert.Equal(0, PlaybackEngine.CollectRadioReserve(duplicates, queue, [], [excluded.Id]).Count);
        TestAssert.True(PlaybackController.ShouldFetchBackgroundPrimary(2, 0, now, null)); // No successful cache admits another source.
        TestAssert.True(!PlaybackController.ShouldFetchBackgroundPrimary(2, 0, now, now - 1_000)); // Same recent successful seed.
        TestAssert.True(PlaybackController.ShouldFetchBackgroundPrimary(2, 0, now, now - 5_000));
        TestAssert.True(PlaybackController.ShouldFetchBackgroundPrimary(2, 1, now, null)); // Failed lookup never enters recent history.
        TestAssert.Equal(1, PlaybackEngine.CollectRadioReserve([novelA, novelA, existing, excluded], queue, [], [excluded.Id]).Count);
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
        var station = new RadioSession([RadioSource.Single(past)]) { Owner = owner };
        TestAssert.True(PlaybackEngine.CanApplyRadioFilteredSelection(station, station.StationId, owner, 7, 7, queue, selectedCanonical.Id));
        TestAssert.True(!PlaybackEngine.CanApplyRadioFilteredSelection(null, station.StationId, owner, 7, 7, queue, selectedCanonical.Id));
        TestAssert.True(!PlaybackEngine.CanApplyRadioFilteredSelection(new RadioSession(station.Sources) { Owner = owner },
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
        var station = new RadioSession([RadioSource.Single(Track("source"))]) { Owner = owner };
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

    [TestMethod(TestCategory.Unit, "Radio: reordering moves exact source objects and schedules next round from the new first source", Group = TestGroups.Playlists)]
    public static Task TestRadioSourceReorderPlanAsync()
    {
        var owner = new RadioOwnerContext("fixture", true);
        var first = RadioSource.Single(Seed(1));
        var second = new RadioSource("playlist:p", "Playlist", [Seed(2), Seed(3)], RadioSourceKind.Playlist);
        var third = RadioSource.Single(Seed(4));
        var fourth = RadioSource.Single(Seed(5));
        var station = new RadioSession([first, second, third, fourth], Round: 7) { Owner = owner };
        var reordered = station.MoveSource(fourth.Key, 0)!;
        TestAssert.True(reordered.Sources.SequenceEqual([fourth, first, second, third]));
        TestAssert.True(ReferenceEquals(reordered.Sources[2], second));
        TestAssert.True(ReferenceEquals(reordered.Sources[2].Tracks, second.Tracks));
        TestAssert.True(station.Sources.SequenceEqual([first, second, third, fourth]));
        TestAssert.Equal(station.StationId, reordered.StationId);
        TestAssert.Equal(owner, reordered.Owner!.Value);
        TestAssert.Equal(7, station.Round);
        TestAssert.Equal(0, reordered.Round);
        TestAssert.True(reordered.Title.StartsWith(fourth.Title, StringComparison.Ordinal));
        var last = reordered.MoveSource(fourth.Key, 3)!;
        TestAssert.True(last.Sources.SequenceEqual([first, second, third, fourth]));
        TestAssert.True(station.MoveSource(first.Key, 0) == null);
        TestAssert.True(station.MoveSource("missing", 0) == null);
        TestAssert.True(station.MoveSource(first.Key, -1) == null);
        TestAssert.True(station.MoveSource(first.Key, 4) == null);
        TestAssert.Equal(0, PlaybackController.NextRadioRoundAfterReorder(reordered, reordered, station.StationId, 7));
        TestAssert.True(reordered.Seeds().Select(track => track.Id).SequenceEqual(
            new[] { fourth.Tracks[0].Id, first.Tracks[0].Id, second.Tracks[0].Id }));
        TestAssert.Equal(1, PlaybackController.NextRadioRoundAfterReorder(reordered, null, reordered.StationId, 0));
        TestAssert.Equal(8, PlaybackController.NextRadioRoundAfterReorder(station, reordered, station.StationId, 7));
        TestAssert.True(PlaybackController.CanRebaseFeedbackDemand(station, reordered, 12, 12, owner));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: source reorder is local and admissible only for exact idle station owner/version/queue", Group = TestGroups.Playlists)]
    public static Task TestRadioSourceReorderAdmissionAsync()
    {
        var owner = new RadioOwnerContext("fixture", true);
        var other = new RadioOwnerContext("other", true);
        var source = RadioSource.Single(Track("source"));
        var second = RadioSource.Single(Track("second"));
        var station = new RadioSession([source, second]) { Owner = owner };
        TestAssert.True(PlaybackController.CanReorderRadioSourcesCore(station, owner, RadioWork.Idle, false, false, false));
        foreach (RadioWork work in Enum.GetValues<RadioWork>())
            if (work != RadioWork.Idle)
                TestAssert.True(!PlaybackController.CanReorderRadioSourcesCore(station, owner, work, false, false, false));
        TestAssert.True(!PlaybackController.CanReorderRadioSourcesCore(station, owner, RadioWork.Idle, true, false, false));
        TestAssert.True(!PlaybackController.CanReorderRadioSourcesCore(station, owner, RadioWork.Idle, false, true, false));
        TestAssert.True(!PlaybackController.CanReorderRadioSourcesCore(station, owner, RadioWork.Idle, false, false, true));
        TestAssert.True(!PlaybackController.CanReorderRadioSourcesCore(station, other, RadioWork.Idle, false, false, false));
        TestAssert.True(!PlaybackController.CanReorderRadioSourcesCore(new([source]) { Owner = owner },
            owner, RadioWork.Idle, false, false, false));
        TestAssert.True(PlaybackEngine.CanReorderRadioSourcePlan(station, station, 7, 7, owner));
        TestAssert.True(!PlaybackEngine.CanReorderRadioSourcePlan(station, station, 7, 8, owner));
        TestAssert.True(!PlaybackEngine.CanReorderRadioSourcePlan(station, station, 7, 7, other));
        TestAssert.True(!PlaybackEngine.CanReorderRadioSourcePlan(station, station with { Round = 1 }, 7, 7, owner));
        TestAssert.True(!PlaybackEngine.CanReorderRadioSourcePlan(station, null, 7, 7, owner));
        var reordered = station.MoveSource(second.Key, 0)!;
        TestAssert.True(!PlaybackEngine.CanReorderRadioSourcePlan(station, reordered, 7, 7, owner));
        TestAssert.True(PlaybackEngine.CanReorderRadioSourcePlan(reordered, reordered, 7, 7, owner));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: unusable and exhausted sources do not consume seed turns", Group = TestGroups.Playlists)]
    public static Task TestRadioEligibleSourceSchedulingAsync()
    {
        var excluded = Seed(10);
        var a = Seed(11);
        var b = Seed(12);
        var c = Seed(13);
        var d = Seed(14);
        var mixed = new RadioSource("playlist:mixed", "mixed",
            [Track("local-first"), a, new TrackInfo { Id = "yt_x", Title = "invalid" }, b, Track("local-last"), c],
            RadioSourceKind.Playlist);
        var station = new RadioSession([RadioSource.Single(Track("local-only")),
            new RadioSource("playlist:exhausted", "exhausted", [excluded], RadioSourceKind.Playlist),
            mixed, RadioSource.Single(d)]);
        HashSet<string> rejected = [excluded.Id];
        var seeds = station.SeedGroups(rejected).ToArray();
        TestAssert.True(seeds.Select(seed => seed.SourceIndex).SequenceEqual([2, 3, 2]));
        TestAssert.True(seeds.Select(seed => seed.Track).SequenceEqual([a, d, b]));
        TestAssert.True((station with { Round = 1 }).SeedGroups(rejected).Select(seed => seed.SourceIndex)
            .SequenceEqual([3, 2, 2]));
        var seen = Enumerable.Range(0, 6).SelectMany(round => (station with { Round = round }).SeedGroups(rejected))
            .Select(seed => seed.Track.Id).ToHashSet(StringComparer.Ordinal);
        TestAssert.True(seen.SetEquals([a.Id, b.Id, c.Id, d.Id]));
        var anchored = new RadioSession([RadioSource.Single(excluded), mixed]);
        TestAssert.True(anchored.SeedGroups(rejected).Any(seed => seed.Track == excluded));
        TestAssert.True(!new RadioSession([RadioSource.Single(Track("local"))]).SeedGroups().Any());
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: late exclusion discards its representative page before deduplication", Group = TestGroups.Playlists)]
    public static Task TestRadioLateRepresentativeExclusionAsync()
    {
        var rejectedSeed = Seed(20);
        var liveSeed = Seed(21);
        var common = Track("common");
        var rejectedOnly = Track("rejected-only");
        var liveOnly = Track("live-only");
        var fallbackOnly = Track("fallback");
        var fallbackSeed = Seed(22);
        var plan = new RadioSession([
            new RadioSource("playlist:p", "playlist", [rejectedSeed], RadioSourceKind.Playlist),
            RadioSource.Single(liveSeed)]);
        var pages = new Dictionary<string, List<TrackInfo>>
        {
            [rejectedSeed.Id] = [rejectedOnly, common],
            [liveSeed.Id] = [common, liveOnly],
        };
        var round = new RadioFetchedRound(plan.SeedGroups().ToArray(), pages,
            new HashSet<string>(StringComparer.Ordinal), [(fallbackSeed, [fallbackOnly])]);
        HashSet<string> rejected = [rejectedSeed.Id];
        TestAssert.True(round.Mix(plan, rejected, _ => false).SequenceEqual([common, liveOnly]));
        TestAssert.True(round.Mix(plan, rejected, seed => seed == fallbackSeed).SequenceEqual([common, liveOnly, fallbackOnly]));
        // A newly selected direct track explicitly overrides its own feedback; a playlist membership does not.
        var anchored = plan.Edit([RadioSource.Single(rejectedSeed)], remove: false)!;
        TestAssert.True(round.Mix(anchored, rejected).Contains(rejectedOnly));
        TestAssert.Equal(0, round.Excluded.Count);
        return Task.CompletedTask;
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
        var station = new RadioSession([RadioSource.Single(last)]) { Owner = new("fixture", true) };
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

}