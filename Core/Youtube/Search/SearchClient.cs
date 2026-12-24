using System.Runtime.CompilerServices;
using static LMP.Core.Youtube.Bridge.SearchResponse;

namespace LMP.Core.Youtube.Search;

public sealed class SearchClient(HttpClient http)
{
    private readonly SearchController _controller = new(http);

    internal static IReadOnlyList<MusicArtistResult> ReadMusicArtists(IReadOnlyList<ChannelData> channels,
        HashSet<string> seen)
    {
        var artists = new List<MusicArtistResult>(channels.Count);
        foreach (var channel in channels)
        {
            if (!channel.IsMusicArtist || string.IsNullOrWhiteSpace(channel.Title) ||
                string.IsNullOrEmpty(channel.Id) || !channel.Id.StartsWith("UC", StringComparison.Ordinal) ||
                Channels.ChannelId.TryParse(channel.Id) is not { } id || id.Value != channel.Id ||
                !seen.Add(id.Value)) continue;
            artists.Add(new(id.Value, channel.Title, channel.Subtitle, ThumbnailUtils.GetBestUrl(channel.Thumbnails)));
        }
        return artists;
    }

    /// <summary>Reads one music-song search page without following continuation tokens.</summary>
    internal async Task<List<TrackInfo>> GetMusicSongPageAsync(string query, CancellationToken ct)
    {
        var response = await _controller.GetSearchResponseAsync(query, SearchFilter.MusicSong, null, ct)
            .ConfigureAwait(false);
        var items = new List<ISearchResult>(response.Videos.Count);
        ProcessVideos(response.Videos, items, new HashSet<string>(StringComparer.Ordinal), isMusicContext: true);
        return items.OfType<TrackInfo>().ToList();
    }

    /// <summary>
    /// Returns batches of search results.
    /// </summary>
    public IAsyncEnumerable<Batch<ISearchResult>> GetResultBatchesAsync(
        string searchQuery,
        SearchFilter searchFilter,
        CancellationToken cancellationToken = default) =>
        GetResultBatchesAsync(searchQuery, searchFilter, initialContinuationToken: null, cancellationToken);

    /// <summary>
    /// Returns batches of search results supporting resumption via a continuation token.
    /// </summary>
    public async IAsyncEnumerable<Batch<ISearchResult>> GetResultBatchesAsync(
        string searchQuery,
        SearchFilter searchFilter,
        string? initialContinuationToken,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var encounteredIds = new HashSet<string>(64, StringComparer.Ordinal);
        string? continuationToken = initialContinuationToken;

        // Music context check has been refactored to use an existing extension method,
        // eliminating duplicate enum mapping logic.
        bool isMusicContext = searchFilter.IsMusicContext();

        bool processVideos = ShouldProcessVideos(searchFilter);
        bool processPlaylists = ShouldProcessPlaylists(searchFilter);

        do
        {
            var searchResults = await _controller.GetSearchResponseAsync(
                searchQuery, searchFilter, continuationToken, cancellationToken);

            int estimatedCount = (processVideos ? searchResults.Videos.Count : 0) +
                                 (processPlaylists ? searchResults.Playlists.Count : 0);
            var batchItems = new List<ISearchResult>(estimatedCount);

            if (processVideos)
            {
                ProcessVideos(searchResults.Videos, batchItems, encounteredIds, isMusicContext);
            }

            if (processPlaylists)
            {
                ProcessPlaylists(searchResults.Playlists, batchItems, encounteredIds);
            }

            if (searchFilter == SearchFilter.MusicArtist)
                batchItems.AddRange(ReadMusicArtists(searchResults.Channels, encounteredIds));

            continuationToken = searchResults.ContinuationToken;

            if (batchItems.Count > 0)
                yield return Batch.Create(batchItems, continuationToken);

        } while (!string.IsNullOrEmpty(continuationToken));
    }

    /// <summary>
    /// Extracted into a separate method for better inlining.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ProcessVideos(
         IReadOnlyList<VideoData> videos,
         List<ISearchResult> batchItems,
         HashSet<string> encounteredIds,
         bool isMusicContext)
    {
        for (int i = 0; i < videos.Count; i++)
        {
            var videoData = videos[i];
            if (videoData.IsShort) continue;

            var videoId = videoData.Id;
            if (string.IsNullOrEmpty(videoId) || !encounteredIds.Add(videoId))
                continue;

            string thumbUrl = ThumbnailUtils.GetBestUrl(videoData.Thumbnails, videoId);
            bool isMusic = isMusicContext || videoData.IsMusicItem;

            batchItems.Add(new TrackInfo
            {
                Id = videoId,
                Title = videoData.Title ?? "",
                Author = videoData.Author ?? LocalizationService.Instance["Track_UnknownAuthor"],
                ChannelId = videoData.ChannelId,
                ArtistEvidence = videoData.ArtistEvidence,
                Duration = videoData.Duration ?? TimeSpan.Zero,
                ThumbnailUrl = thumbUrl,
                IsOfficialArtist = videoData.IsOfficialArtist,
                IsMusic = isMusic,
                Url = isMusicContext
                    ? $"https://music.youtube.com/watch?v={videoId}"
                    : $"https://www.youtube.com/watch?v={videoId}"
            });
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ProcessPlaylists(
        IReadOnlyList<PlaylistData> playlists,
        List<ISearchResult> batchItems,
        HashSet<string> encounteredIds)
    {
        for (int i = 0; i < playlists.Count; i++)
        {
            var playlistData = playlists[i];
            var playlistId = playlistData.Id;
            if (string.IsNullOrEmpty(playlistId) || !encounteredIds.Add(playlistId))
                continue;

            string thumbUrl = ThumbnailUtils.GetBestUrl(playlistData.Thumbnails);

            batchItems.Add(new Playlist
            {
                Id = $"yt_pl_{playlistId}",
                YoutubeId = playlistId,
                StoredName = playlistData.Title ?? "Unknown Playlist",
                Author = playlistData.Author,
                ThumbnailUrl = thumbUrl,
                SyncMode = PlaylistSyncMode.CloudPublic
            });
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShouldProcessVideos(SearchFilter filter) =>
        filter is SearchFilter.None
            or SearchFilter.Video
            or SearchFilter.Music
            or SearchFilter.MusicSong
            or SearchFilter.MusicVideo;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShouldProcessPlaylists(SearchFilter filter) =>
        filter is SearchFilter.None
            or SearchFilter.Playlist
            or SearchFilter.MusicPlaylist;

    public IAsyncEnumerable<TrackInfo> GetVideosAsync(string query, CancellationToken ct = default) =>
            GetResultBatchesAsync(query, SearchFilter.Video, ct).FlattenAsync().OfTypeAsync<TrackInfo>(ct);
}
