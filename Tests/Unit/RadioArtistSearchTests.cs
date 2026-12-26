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

    [TestMethod(TestCategory.Unit, "Radio: anchor eligibility accepts only valid video seeds", Group = TestGroups.Playlists)]
    public static Task TestRadioAnchorSeedEligibilityAsync()
    {
        TestAssert.False(RadioAnchor.IsUsableSeed(null));
        TestAssert.False(RadioAnchor.IsUsableSeed(new() { Id = "local_aaaaaaaaaaa" }));
        TestAssert.False(RadioAnchor.IsUsableSeed(new() { Id = "bad-id" }));
        TestAssert.True(RadioAnchor.IsUsableSeed(new() { Id = "aaaaaaaaaaa" }));
        return Task.CompletedTask;
    }
}
