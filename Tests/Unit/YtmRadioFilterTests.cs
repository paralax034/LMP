using LMP.Core.Youtube.Music;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

public static class YtmRadioFilterTests
{
    [TestMethod(TestCategory.Unit, "YTM Radio menus: default mix, guest and account options", Group = TestGroups.Playlists)]
    public static Task TestRadioMenuFiltersAsync()
    {
        TestAssert.True(YtmRadioFilterCatalog.TryResolveMenuFilter(null, false, out var mix) && mix == null);
        TestAssert.True(YtmRadioFilterCatalog.TryResolveMenuFilter("eX", false, out var energy) && energy?.Code == "eX");
        TestAssert.False(YtmRadioFilterCatalog.TryResolveMenuFilter("iY", false, out _));
        TestAssert.True(YtmRadioFilterCatalog.TryResolveMenuFilter("iY", true, out var familiar) && familiar?.Code == "iY");
        TestAssert.False(YtmRadioFilterCatalog.TryResolveMenuFilter("invalid", true, out _));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "YTM Radio filters: combination replaces the previous selection in a single plan", Group = TestGroups.Playlists)]
    public static Task TestStylePresetAsync()
    {
        var track = new TrackInfo { Id = "yt_fEDDkyMFhJM" };
        var station = new RadioSession(RadioAnchor.ForTrack(track)) { ActiveFilters = [Token("iX")] };
        var result = PlaybackController.BuildRadioFilterEdit(station, null, null, track, preset: [Token("pY"), Token("eX")]);
        TestAssert.Equal("RDATeXpYvfEDDkyMFhJM", result.ActivePlaylistId);
        TestAssert.Equal("iX", station.ActiveFilters.Single().Code);
        TestAssert.Equal(2, result.ActiveFilters.Count);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "YTM Radio filters: canonical 15-axis order and 3-modifier playlistId builder", Group = TestGroups.Playlists)]
    public static Task TestCanonicalOrderAndBuildAsync()
    {
        const string vid = "fEDDkyMFhJM";
        TestAssert.Equal("RDAMVM" + vid, YtmRadioPlaylistIdBuilder.Build(vid, null, []));
        TestAssert.Equal("RDAMPLPL123", YtmRadioPlaylistIdBuilder.Build(vid, "RDAMPLPL123", []));

        var energy = Token("eX");
        var vocals = Token("nX");
        var polarity = Token("hY");
        var micro = Token("G01fszE");
        var genre = Token("gFX");
        var mood = Token("mX");
        var era = Token("d7X");
        var lang = Token("ld");
        var duration = Token("uX");
        var pop = Token("pY");
        var fam = Token("iX");
        var media = Token("oX");
        var variety = Token("rZ");
        var version = Token("kZ");
        var concert = Token("OX");

        // Deliberately reversed order must be sorted into canonical RDAT order.
        TestAssert.Equal($"RDATeXnXpYv{vid}", YtmRadioPlaylistIdBuilder.Build(vid, null, [pop, vocals, energy]));
        TestAssert.Equal($"RDATnXG01fszEpYv{vid}", YtmRadioPlaylistIdBuilder.Build(vid, null, [pop, micro, vocals]));
        TestAssert.Equal($"RDATpYiXOXv{vid}", YtmRadioPlaylistIdBuilder.Build(vid, null, [concert, fam, pop]));
        TestAssert.Equal($"RDATeXnXhYG01fszEgFXmXd7XlduXpYiXoXrZkZOXv{vid}",
            YtmRadioPlaylistIdBuilder.Build(vid, null, [concert, version, variety, media, fam, pop, duration, lang, era, mood, genre, micro, polarity, vocals, energy]));
        // Standalone without videoId.
        TestAssert.Equal("RDATgFXpY", YtmRadioPlaylistIdBuilder.Build(null, null, [pop, genre]));
        TestAssert.Equal("RDATgFXpX", YtmRadioPlaylistIdBuilder.Build(null, null, [Token("pX"), genre]));
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "YTM Radio filters: RDAT tokens, malformed input and optional seed", Group = TestGroups.Playlists)]
    public static Task TestRdatParserAsync()
    {
        const string videoId = "fEDDkyMFhJM";
        var tokens = new List<YtmFilterToken>();
        foreach (var (id, expectedSeed, codes) in new (string, string?, string)[]
        {
            ($"RDATeXG01fszEpYv{videoId}", videoId, "eX G01fszE pY"),
            ($"RDATd0Yv{videoId}", videoId, "d0Y"),
            ("RDATdv", null, "dv"),
            ("RDATgFXrZ", null, "gFX rZ"),
            ("RDATG0v1234567890E", null, "G0v1234567890E"),
            ("RDATgWX", null, "gWX")
        })
        {
            TestAssert.True(YtmRadioPlaylistIdBuilder.TryParseRdatTokens(id, tokens, out var seed), id);
            TestAssert.Equal(expectedSeed, seed, id);
            TestAssert.Equal(codes, string.Join(' ', tokens.Select(token => token.Code)), id);
        }
        foreach (var id in new[] { $"RDAMVM{videoId}", "RDATG01", "RDATG01!E", "RDATG01gEX", "RDATeXzX" })
        {
            TestAssert.False(YtmRadioPlaylistIdBuilder.TryParseRdatTokens(id, tokens, out var seed), id);
            TestAssert.Equal(0, tokens.Count);
            TestAssert.Null(seed);
        }
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "YTM Radio filters: toggle enforces conflict groups, FIFO cap and guest auth hiding", Group = TestGroups.Playlists)]
    public static Task TestToggleAndGuestFilteringAsync()
    {
        var deepCuts = Token("pX");
        var popular = Token("pY");
        var russian = Token("ld");
        var shortSongs = Token("uX");
        var covers = Token("kX");
        var concerts = Token("OX");
        var instrumental = Token("nX");
        var familiar = Token("iY");

        var active = YtmRadioFilterCatalog.ApplyToggle([], deepCuts);
        TestAssert.Equal(1, active.Count);
        // Same axis replaces value.
        active = YtmRadioFilterCatalog.ApplyToggle(active, popular);
        TestAssert.Equal(1, active.Count);
        TestAssert.Equal("pY", active[0].Code);
        // Untested pair {l, u} replaces cleanly.
        active = YtmRadioFilterCatalog.ApplyToggle(active, russian);
        active = YtmRadioFilterCatalog.ApplyToggle(active, shortSongs);
        TestAssert.True(active.All(t => t.Code != "ld") && active.Any(t => t.Code == "uX"));
        // Untested pair {k, O} replaces cleanly.
        active = YtmRadioFilterCatalog.ApplyToggle(active, covers);
        active = YtmRadioFilterCatalog.ApplyToggle(active, concerts);
        TestAssert.True(active.All(t => t.Code != "kX") && active.Any(t => t.Code == "OX"));
        // FIFO eviction when exceeding max 3 filters.
        active = YtmRadioFilterCatalog.ApplyToggle(active, instrumental);
        TestAssert.Equal(3, active.Count);
        TestAssert.Equal("uX", active[0].Code);
        TestAssert.Equal("OX", active[1].Code);
        TestAssert.Equal("nX", active[2].Code);
        var hidden = new YtmFilterToken(YtmFilterAxis.Hidden, "hidden", false, null, null);
        TestAssert.True(YtmRadioFilterCatalog.ApplyToggle(active, hidden).SequenceEqual(active));
        // Clicking active chip toggles it off.
        active = YtmRadioFilterCatalog.ApplyToggle(active, concerts);
        TestAssert.Equal(2, active.Count);

        // Guest mode hides auth-only chips (iY, iZ).
        var serverFamiliar = new YtmRadioChip("iY", familiar, "Familiar", "RDATiYvfEDDkyMFhJM", false, true);
        var guestStrip = YtmRadioFilterCatalog.MergeDisplayChips([serverFamiliar], isAuthenticated: false);
        var authStrip = YtmRadioFilterCatalog.MergeDisplayChips([serverFamiliar], isAuthenticated: true);
        TestAssert.True(guestStrip[0].IsDefaultAll);
        TestAssert.True(guestStrip.All(c => c.Token?.RequiresAuth != true));
        TestAssert.True(authStrip.Any(c => c.Token?.Code == "iY"));
        return Task.CompletedTask;
    }
    [TestMethod(TestCategory.Unit, "YTM Radio filters: rapid edits compose without changing the committed mix or playlist seed", Group = TestGroups.Playlists)]
    public static Task TestPendingFilterCompositionAsync()
    {
        var seed = new TrackInfo { Id = "fEDDkyMFhJM", Title = "Seed" };
        var current = new TrackInfo { Id = "abcDEF12345", Title = "Current" };
        var anchor = new RadioAnchor(seed, "Playlist", "playlist:local", "local", "PLtest");
        var committed = new RadioSession(anchor) { ActivePlaylistId = anchor.BasePlaylistId, ContinuationToken = "old" };

        var first = PlaybackController.BuildRadioFilterEdit(committed, null, Token("pY"), current);
        var second = PlaybackController.BuildRadioFilterEdit(committed, first, Token("eX"), seed);
        TestAssert.Equal("RDATeXpYvabcDEF12345", second.ActivePlaylistId);
        TestAssert.Equal("pY eX", string.Join(' ', second.ActiveFilters.Select(token => token.Code)));
        TestAssert.Equal(first.ActivePlaylistId, PlaybackController.BuildRadioFilterEdit(committed, second, Token("eX"), seed).ActivePlaylistId);
        TestAssert.Equal(committed.ActivePlaylistId, PlaybackController.BuildRadioFilterEdit(committed, second, null, seed).ActivePlaylistId);
        TestAssert.Equal(committed.ActivePlaylistId, PlaybackController.BuildRadioFilterEdit(committed, first, Token("pY"), seed).ActivePlaylistId);
        TestAssert.Equal(0, committed.ActiveFilters.Count);
        TestAssert.Equal("old", committed.ContinuationToken);
        TestAssert.Null(second.ContinuationToken);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "YTM Radio filters: revisiting a playlist style keeps its original seed", Group = TestGroups.Playlists)]
    public static Task TestRevisitPlaylistFilterAsync()
    {
        var seed = new TrackInfo { Id = "fEDDkyMFhJM", Title = "Seed" };
        var current = new TrackInfo { Id = "abcDEF12345", Title = "Current" };
        var anchor = new RadioAnchor(seed, "Playlist", "playlist:local", "local", "PLtest");
        var committed = new RadioSession(anchor) { ActivePlaylistId = anchor.BasePlaylistId };
        var previous = PlaybackController.BuildRadioFilterEdit(committed, null, Token("pY"), seed) with { ContinuationToken = "previous" };

        var restored = PlaybackController.BuildRadioFilterEdit(committed, null, Token("pY"), current, previous);
        TestAssert.Equal(previous.ActivePlaylistId, restored.ActivePlaylistId);
        TestAssert.Equal("RDATpXvabcDEF12345", PlaybackController.BuildRadioFilterEdit(committed, null, Token("pX"), current, previous).ActivePlaylistId);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "YTM Radio filters: deduplicates server chips and preserves selected chips missing from the response", Group = TestGroups.Playlists)]
    public static Task TestDisplayChipDeduplicationAsync()
    {
        var micro = Token("G01fszE") with { FallbackLabel = "Synthpop" };
        var other = Token("G00testE") with { FallbackLabel = "Other" };
        var popular = new YtmRadioChip("pY", Token("pY"), "Hits", "RDATpY", false, true);
        var strip = YtmRadioFilterCatalog.MergeDisplayChips([popular, popular with { ServerLabel = "Duplicate" }],
            isAuthenticated: false, [micro, Token("iY")], [micro, other, Token("iZ")]);
        TestAssert.True(strip.Count > 30);
        TestAssert.Equal(popular, strip[1]);
        TestAssert.Equal(popular, strip.Single(chip => chip.Key == "pY"));
        TestAssert.Equal("Synthpop", strip.Single(chip => chip.Key == micro.Code).ServerLabel);
        TestAssert.Equal("Other", strip.Single(chip => chip.Key == other.Code).ServerLabel);
        TestAssert.False(strip.Any(chip => chip.Token?.RequiresAuth == true));
        return Task.CompletedTask;
    }

    private static YtmFilterToken Token(string code)
    {
        TestAssert.True(YtmRadioFilterCatalog.TryResolveToken(code, out var token), code);
        return token;
    }
}
