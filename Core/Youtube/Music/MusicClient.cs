using System.Text.Json;

namespace LMP.Core.Youtube.Music;

public sealed class MusicClient(HttpClient http)
{
    private readonly MusicController _controller = new(http);

    public async Task<List<TrackInfo>> GetLikedTracksAsync(
        CancellationToken cancellationToken = default)
    {
        var allTracks = new List<TrackInfo>(100);
        var response = await _controller.GetBrowseAsync(
            browseId: "VLLM", cancellationToken: cancellationToken);

        ProcessShelves(response.Shelves, allTracks);

        var continuation = response.ContinuationToken;
        int page = 1;

        while (!string.IsNullOrEmpty(continuation))
        {
            if (cancellationToken.IsCancellationRequested) break;

            response = await _controller.GetBrowseAsync(
                continuation: continuation, cancellationToken: cancellationToken);
            var prevCount = allTracks.Count;
            ProcessShelves(response.Shelves, allTracks);

            if (allTracks.Count == prevCount) break;

            continuation = response.ContinuationToken;
            page++;
            if (page > 50) break;
        }

        return allTracks;
    }

    public async Task<List<Playlist>> GetLibraryPlaylistsAsync(
       CancellationToken cancellationToken = default)
    {
        var response = await _controller.GetBrowseAsync(
            browseId: "FEmusic_liked_playlists", cancellationToken: cancellationToken);
        var result = new List<Playlist>();

        foreach (var shelf in response.Shelves)
        {
            foreach (var item in shelf.Items)
            {
                if (item.Type == "Playlist" && !string.IsNullOrEmpty(item.Id))
                {
                    string? bestThumb = ThumbnailUtils.GetBestUrl(item.Thumbnails);

                    result.Add(new Playlist
                    {
                        Id = string.Concat("yt_", item.Id),
                        YoutubeId = item.Id,
                        StoredName = item.Title,
                        // Use localization
                        Author = item.Author ?? LocalizationService.Instance["Track_UnknownAuthor"],
                        ThumbnailUrl = bestThumb,
                        SyncMode = PlaylistSyncMode.TwoWaySync
                    });
                }
            }
        }
        return result;
    }

    private static void ProcessShelves(List<MusicShelf> shelves, List<TrackInfo> targetList)
    {
        for (int s = 0; s < shelves.Count; s++)
        {
            var items = shelves[s].Items;
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item.Type != "Song" || string.IsNullOrEmpty(item.Id))
                    continue;

                string bestThumb = ThumbnailUtils.GetBestUrl(item.Thumbnails)
                    ?? string.Concat("https://i.ytimg.com/vi/", item.Id, "/mqdefault.jpg");

                targetList.Add(new TrackInfo
                {
                    // The identifier is passed without manually adding the "yt_" prefix,
                    // since the Id property of the TrackInfo class guarantees its automatic addition.
                    Id = item.Id,
                    Title = item.Title,
                    Author = item.Author ?? item.Album ?? LocalizationService.Instance["Track_UnknownAuthor"],
                    Duration = item.Duration ?? TimeSpan.Zero,
                    ThumbnailUrl = bestThumb,
                    IsMusic = true,
                    IsLiked = true,
                    Url = string.Concat("https://www.youtube.com/watch?v=", item.Id)
                });
            }
        }
    }

    #region Radio

    /// <summary>
    /// Fetches a YouTube Music radio queue page (<c>RDAMVM</c>, <c>RDAMPL</c>, or filtered <c>RDAT</c>)
    /// via <c>POST /youtubei/v1/next</c>.
    /// </summary>
    public async Task<YtmRadioPage> GetRadioPageAsync(
        YtmRadioRequest request,
        CancellationToken cancellationToken = default) =>
        await _controller.GetRadioNextAsync(
            request.SeedVideoId,
            request.PlaylistId,
            request.Params,
            continuation: null,
            cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Fetches the next page of an active YouTube Music radio queue using its continuation token.
    /// </summary>
    public async Task<YtmRadioPage> GetRadioContinuationAsync(
        string continuationToken,
        CancellationToken cancellationToken = default) =>
        await _controller.GetRadioNextAsync(
            videoId: null,
            playlistId: null,
            paramsValue: null,
            continuation: continuationToken,
            cancellationToken).ConfigureAwait(false);

    #endregion

    #region Track Actions

    public async Task LikeTrackAsync(
        string videoId, bool like, CancellationToken cancellationToken = default)
    {
        var endpoint = like ? "like/like" : "like/removelike";
        await _controller.SendLikeActionAsync(endpoint, videoId, cancellationToken);
    }

    #endregion

    #region Account

    /// <summary>
    /// Gets the account switcher structure containing a list of all brand channels.
    /// </summary>
    public async Task<JsonElement> GetAccountSwitcherAsync(
        CancellationToken cancellationToken = default) =>
        await _controller.GetAccountSwitcherAsync(cancellationToken);

    public async Task<JsonElement> GetAccountMenuAsync(
        CancellationToken cancellationToken = default) =>
        await _controller.GetAccountMenuAsync(cancellationToken);

    #endregion
}