using LMP.Core.Youtube.Bridge;
using LMP.Core.Youtube.Search;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

public static class RadioArtistSearchTests
{
    private const string First = "UCaaaaaaaaaaaaaaaaaaaaaa";
    private const string Second = "UCbbbbbbbbbbbbbbbbbbbbbb";

    private static string Card(string channel, string pageType)
    {
        const string fixture = """
            {"musicResponsiveListItemRenderer":{
              "channelId":"UCbbbbbbbbbbbbbbbbbbbbbb",
              "navigationEndpoint":{"browseEndpoint":{"browseId":"$id","browseEndpointContextSupportedConfigs":{
                "browseEndpointContextMusicConfig":{"pageType":"$type"}}}},
              "flexColumns":[{"musicResponsiveListItemFlexColumnRenderer":{"text":{"runs":[{"text":"Same name"}]}}},
                             {"musicResponsiveListItemFlexColumnRenderer":{"text":{"runs":[{"text":"Artist"}]}}}]
            }}
            """;
        return fixture.Replace("$id", channel, StringComparison.Ordinal).Replace("$type", pageType, StringComparison.Ordinal);
    }

    [TestMethod(TestCategory.Unit, "Radio: only typed canonical artist cards reach artist search", Group = TestGroups.Playlists)]
    public static Task TestRadioArtistCardsAsync()
    {
        string[] cards = [
            Card(First, "MUSIC_PAGE_TYPE_ARTIST"), Card(First, "MUSIC_PAGE_TYPE_ARTIST"),
            Card(Second, "MUSIC_PAGE_TYPE_ARTIST"),
            Card("https://www.youtube.com/channel/" + First, "MUSIC_PAGE_TYPE_ARTIST"),
            Card(First, "MUSIC_PAGE_TYPE_USER_CHANNEL"), Card("one-album", "MUSIC_PAGE_TYPE_ALBUM"),
            """{"channelRenderer":{"channelId":"UCcccccccccccccccccccccc","title":{"simpleText":"Same name"}}}"""
        ];
        var page = SearchResponse.Parse("{\"contents\":[" + string.Join(',', cards) + "]}");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var artists = SearchClient.ReadMusicArtists(page.Channels, seen);
        TestAssert.Equal(2, artists.Count);
        TestAssert.Equal(First, artists[0].ChannelId);
        TestAssert.Equal(Second, artists[1].ChannelId);
        TestAssert.Equal(artists[0].Title, artists[1].Title);
        TestAssert.Equal(1, page.Playlists.Count);
        TestAssert.Equal("one-album", page.Playlists[0].Id);
        TestAssert.Equal(0, SearchClient.ReadMusicArtists(page.Channels, seen).Count);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Radio: tune controls and admission share the same usable seed rule", Group = TestGroups.Playlists)]
    public static Task TestRadioTuneSeedEligibilityAsync()
    {
        TestAssert.False(RadioSource.IsUsableSeed(null));
        TestAssert.False(RadioSource.IsUsableSeed(new() { Id = "local_aaaaaaaaaaa" }));
        TestAssert.False(RadioSource.IsUsableSeed(new() { Id = "bad-id" }));
        TestAssert.True(RadioSource.IsUsableSeed(new() { Id = "aaaaaaaaaaa" }));
        return Task.CompletedTask;
    }

    private static TrackInfo Song(string id, string channel, bool credited = true) => new()
    {
        Id = id, Title = id, Author = "Same name", ChannelId = channel, IsMusic = true, IsOfficialArtist = true,
        ArtistEvidence = credited ? new("Same name", channel) : RadioArtistEvidence.Unverified
    };

    [TestMethod(TestCategory.Unit, "Radio: artist sources admit only matching typed songs, never a matching uploader name", Group = TestGroups.Playlists)]
    public static Task TestRadioArtistSearchIdentityAsync()
    {
        var other = Song("aaaaaaaaaaa", Second);
        var unverified = Song("bbbbbbbbbbb", First, credited: false);
        var matching = Song("ccccccccccc", First);
        var another = Song("ddddddddddd", First);
        var duplicate = Song("ddddddddddd", First);

        var source = RadioSource.Artist(matching) ?? throw new InvalidOperationException("Verified artist source was rejected.");
        TestAssert.True(source is { Kind: RadioSourceKind.Artist, ArtistSeedsResolved: false } &&
            source.Key == "artist:" + First);
        TestAssert.True(RadioSource.Artist(unverified) == null);
        TestAssert.True(RadioSource.Artist(other)?.Key == "artist:" + Second);

        var unchanged = source.ResolveArtistSeeds([other, unverified]);
        TestAssert.True(unchanged.ArtistSeedsResolved && unchanged.Tracks.SequenceEqual([matching]));

        var resolved = source.ResolveArtistSeeds([other, unverified, matching, another, duplicate]);
        TestAssert.True(resolved.ArtistSeedsResolved && resolved.Key == source.Key);
        TestAssert.True(resolved.Tracks.SequenceEqual([matching, another]));
        return Task.CompletedTask;
    }
}
