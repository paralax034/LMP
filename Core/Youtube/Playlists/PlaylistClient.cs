using System.Runtime.CompilerServices;
using LMP.Core.Youtube.Bridge;
using LMP.Core.Youtube.Exceptions;

namespace LMP.Core.Youtube.Playlists;

public sealed class PlaylistClient(HttpClient http)
{
    private readonly PlaylistController _controller = new(http);

    private static readonly string[] MusicKeywords =
    [
        "official video", "official music", "official audio", "music video",
        "lyrics", "lyric video", "(audio)", "[audio]", "ft.", "feat.",
        "official mv", "m/v", "visualizer", "acoustic", "remix", "cover",
        "live performance", "official lyric", "audio only"
    ];

    private static readonly string[] NonMusicKeywords =
    [
        "tutorial", "how to", "review", "unboxing", "gameplay", "walkthrough",
        "podcast", "interview", "news", "trailer", "teaser", "behind the scenes",
        "making of", "reaction", "compilation", "best of", "highlights",
        "episode", "ep.", "part ", "chapter", "lecture", "course"
    ];

    /// <summary>
    /// Gets the playlist metadata.
    /// </summary>
    public async ValueTask<Playlist> GetAsync(
        PlaylistId playlistId,
        CancellationToken cancellationToken = default)
    {
        var response = await _controller.GetPlaylistResponseAsync(playlistId, cancellationToken);

        var title = response.Title
            ?? throw new YoutubeExplodeException("Failed to extract playlist title.");

        return new Playlist
        {
            Id = $"yt_{playlistId.Value}",
            YoutubeId = playlistId.Value,
            StoredName = title,
            Author = response.Author,
            Description = response.Description,
            ThumbnailUrl = ThumbnailUtils.GetBestUrl(response.Thumbnails),
            SyncMode = PlaylistSyncMode.CloudPublic
        };
    }

    /// <summary>
    /// Unified playlist import: metadata and full track list in a single initial HTTP request.
    /// Eliminates the duplicate browse request caused by separate calls to
    /// <see cref="GetAsync"/> and <see cref="GetVideosAsync"/>.
    /// Automatically falls back to the Next response if the browse response is empty.
    /// Supports pagination via continuation token.
    /// </summary>
    /// <param name="playlistId">The playlist ID.</param>
    /// <param name="cancellationToken">Cancellation token for the operation.</param>
    /// <returns>Playlist metadata and full ordered track list.</returns>
    public async Task<PlaylistImportResult> ImportAsync(
        PlaylistId playlistId,
        CancellationToken cancellationToken = default)
    {
        PlaylistBrowseResponse? browseResponse;
        try
        {
            browseResponse = await _controller.GetPlaylistBrowseResponseAsync(
                playlistId, cancellationToken).ConfigureAwait(false);
        }
        catch (PlaylistUnavailableException)
        {
            // Browse unavailable — complete fallback to Next for metadata and tracks
            var nextResponse = await _controller.GetPlaylistNextResponseAsync(
                playlistId, null, 0, null, cancellationToken).ConfigureAwait(false);

            var fallbackMappings = new List<(string TrackId, string SetVideoId)>();
            var fallbackTracks = CollectTracks(
                nextResponse.Videos,
                new HashSet<string>(StringComparer.Ordinal),
                fallbackMappings);

            return new PlaylistImportResult(
                BuildPlaylistFromData(playlistId, nextResponse),
                fallbackTracks,
                fallbackMappings);
        }

        var playlist = BuildPlaylistFromData(playlistId, browseResponse);

        var encounteredIds = new HashSet<string>(
            browseResponse.Count ?? 64, StringComparer.Ordinal);

        IReadOnlyList<PlaylistVideoData> firstPage = browseResponse.Videos;
        string? continuationToken = browseResponse.ContinuationToken;
        string? visitorData = browseResponse.VisitorData;

        // Browse returned 0 videos — fallback to Next for tracks only
        if (firstPage.Count == 0)
        {
            Log.Info($"[PlaylistClient] Browse returned 0 videos for '{playlistId}', attempting Next fallback");
            try
            {
                var nextFallback = await _controller.GetPlaylistNextResponseAsync(
                    playlistId, null, 0, visitorData, cancellationToken).ConfigureAwait(false);

                firstPage = nextFallback.Videos;
                visitorData ??= nextFallback.VisitorData;
                continuationToken = null;

                Log.Info($"[PlaylistClient] Next fallback: {firstPage.Count} videos");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warn($"[PlaylistClient] Next fallback failed for '{playlistId}': {ex.Message}");
            }
        }

        Log.Debug($"[PlaylistClient] Import initial page: {firstPage.Count} videos, " +
                  $"has continuation: {continuationToken != null}");

        var setVideoIdMappings = new List<(string TrackId, string SetVideoId)>(firstPage.Count);
        var allTracks = CollectTracks(firstPage, encounteredIds, setVideoIdMappings);

        // Pagination via continuation token
        while (!string.IsNullOrEmpty(continuationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var contResp = await _controller.GetPlaylistContinuationAsync(
                    continuationToken, visitorData, cancellationToken).ConfigureAwait(false);

                var contVideos = contResp.Videos;
                Log.Debug($"[PlaylistClient] Import continuation: {contVideos.Count} videos, " +
                          $"has more: {contResp.ContinuationToken != null}");

                if (contVideos.Count == 0) break;

                AppendTracks(contVideos, encounteredIds, allTracks, setVideoIdMappings);
                visitorData ??= contResp.VisitorData;
                continuationToken = contResp.ContinuationToken;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log.Warn($"[PlaylistClient] Import pagination error for '{playlistId}': {ex.Message}");
                break;
            }
        }

        Log.Info($"[PlaylistClient] Import complete: '{playlistId}' → {allTracks.Count} tracks");
        return new PlaylistImportResult(playlist, allTracks, setVideoIdMappings);
    }

    /// <summary>
    /// Asynchronously gets playlist videos in batches.
    /// Performs fallback to Next response if browse result is empty.
    /// </summary>
    private async IAsyncEnumerable<Batch<TrackInfo>> GetVideoBatchesAsync(
        PlaylistId playlistId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var encounteredIds = new HashSet<string>(StringComparer.Ordinal);
        string? continuationToken = null;
        string? visitorData = null;
        bool isFirstRequest = true;

        do
        {
            IReadOnlyList<PlaylistVideoData> videos;

            if (isFirstRequest)
            {
                var browseResponse = await _controller.GetPlaylistBrowseResponseAsync(
                    playlistId, cancellationToken);

                videos = browseResponse.Videos;
                continuationToken = browseResponse.ContinuationToken;
                visitorData = browseResponse.VisitorData;
                isFirstRequest = false;

                Log.Debug($"[PlaylistClient] Initial browse: {videos.Count} videos, " +
                          $"has continuation: {continuationToken != null}");

                // Fallback: browse returned 0 videos — trying Next response
                if (videos.Count == 0)
                {
                    Log.Info($"[PlaylistClient] Browse returned 0 videos for '{playlistId}', " +
                             $"attempting Next fallback");
                    try
                    {
                        var nextResponse = await _controller.GetPlaylistNextResponseAsync(
                            playlistId, null, 0, visitorData, cancellationToken);

                        if (nextResponse.IsAvailable)
                        {
                            videos = nextResponse.Videos;
                            visitorData ??= nextResponse.VisitorData;
                            continuationToken = null;

                            Log.Info($"[PlaylistClient] Next fallback: {videos.Count} videos");
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.Warn($"[PlaylistClient] Next fallback failed for '{playlistId}': {ex.Message}");
                    }
                }
            }
            else if (!string.IsNullOrEmpty(continuationToken))
            {
                var contResponse = await _controller.GetPlaylistContinuationAsync(
                    continuationToken, visitorData, cancellationToken);

                videos = contResponse.Videos;
                continuationToken = contResponse.ContinuationToken;
                visitorData ??= contResponse.VisitorData;

                Log.Debug($"[PlaylistClient] Continuation: {videos.Count} videos, " +
                          $"has more: {continuationToken != null}");
            }
            else
            {
                break;
            }

            var batch = new List<TrackInfo>(videos.Count);
            AppendTracks(videos, encounteredIds, batch);

            if (batch.Count > 0)
                yield return Batch.Create(batch);

            if (string.IsNullOrEmpty(continuationToken) && batch.Count == 0)
                break;

        } while (!string.IsNullOrEmpty(continuationToken));
    }

    /// <summary>
    /// Constructs a playlist model from API response data.
    /// Populates owner metadata, cloud count, and visibility for subsequent DB persistence.
    /// </summary>
    private static Playlist BuildPlaylistFromData(PlaylistId playlistId, IPlaylistData data)
    {
        string? bestThumb = null;

        if (data.Thumbnails.Count > 0)
        {
            var domainThumbs = new List<Thumbnail>(data.Thumbnails.Count);
            for (int i = 0; i < data.Thumbnails.Count; i++)
            {
                var t = data.Thumbnails[i];
                domainThumbs.Add(new Thumbnail(t.Url!, new Resolution(t.Width ?? 0, t.Height ?? 0)));
            }
            bestThumb = ThumbnailUtils.GetBestUrl(domainThumbs);
        }

        var playlist = new Playlist
        {
            Id = $"yt_{playlistId.Value}",
            YoutubeId = playlistId.Value,
            StoredName = data.Title ?? string.Empty,
            Author = data.Author,
            Description = data.Description,
            ThumbnailUrl = bestThumb,
            OwnerChannelId = data.ChannelId,
            CloudTrackCount = data.Count,
            SyncMode = PlaylistSyncMode.CloudPublic
        };

        if (data is PlaylistBrowseResponse browseResponse)
        {
            playlist.Visibility = browseResponse.Visibility;
            playlist.ViewCount = browseResponse.ViewCount;
            playlist.ReleaseDate = browseResponse.ReleaseDate;
        }

        return playlist;
    }

    /// <summary>
    /// Reads one watch-panel page without importing a playlist.
    /// </summary>
    internal async Task<List<TrackInfo>> GetRadioPageAsync(string id, CancellationToken ct)
    {
        if (!Videos.VideoId.IsValid(id)) return [];
        var page = await _controller.GetPlaylistNextResponseAsync(
            new PlaylistId("RD" + id), new Videos.VideoId(id), cancellationToken: ct).ConfigureAwait(false);
        return CollectTracks(page.Videos, new HashSet<string>(StringComparer.Ordinal) { id });
    }

    private static List<TrackInfo> CollectTracks(
        IReadOnlyList<PlaylistVideoData> videos,
        HashSet<string> encounteredIds,
        List<(string TrackId, string SetVideoId)>? setVideoIdMappings = null)
    {
        var result = new List<TrackInfo>(videos.Count);
        AppendTracks(videos, encounteredIds, result, setVideoIdMappings);
        return result;
    }

    /// <summary>
    /// Adds tracks from <paramref name="videos"/> to <paramref name="target"/>
    /// deduplicating via <paramref name="encounteredIds"/>.
    /// </summary>
    private static void AppendTracks(
        IReadOnlyList<PlaylistVideoData> videos,
        HashSet<string> encounteredIds,
        List<TrackInfo> target,
        List<(string TrackId, string SetVideoId)>? setVideoIdMappings = null)
    {
        for (int i = 0; i < videos.Count; i++)
        {
            var videoData = videos[i];
            var videoId = videoData.Id;
            if (string.IsNullOrEmpty(videoId) || !encounteredIds.Add(videoId))
                continue;

            var title = videoData.Title ?? string.Empty;
            var author = videoData.Author ?? LocalizationService.Instance["Track_UnknownAuthor"];

            var track = new TrackInfo
            {
                // ID is passed in raw form. TrackInfo.Id setter automatically
                // applies cached "yt_" prefixing, eliminating unnecessary string allocations.
                Id = videoId,
                Title = title,
                Author = author,
                ChannelId = videoData.ChannelId,
                Duration = videoData.Duration ?? TimeSpan.Zero,
                ThumbnailUrl = ThumbnailUtils.GetBestUrl(videoData.Thumbnails, videoId),
                Url = $"https://www.youtube.com/watch?v={videoId}",
                IsMusic = DetectIfMusic(videoData, title, author)
            };

            target.Add(track);

            if (setVideoIdMappings != null && !string.IsNullOrEmpty(videoData.SetVideoId))
            {
                setVideoIdMappings.Add((track.Id, videoData.SetVideoId));
            }
        }
    }

    /// <summary>
    /// Performs deterministic music classification based on InnerTube API structural markers
    /// and channel/title metadata, avoiding fragile duration checks.
    /// </summary>
    private static bool DetectIfMusic(PlaylistVideoData videoData, string title, string author)
    {
        if (videoData.IsMusic)
            return true;

        if (author.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase) ||
            author.EndsWith("VEVO", StringComparison.OrdinalIgnoreCase))
            return true;

        if (ContainsNonMusicKeywords(title)) return false;
        if (ContainsMusicKeywords(title)) return true;

        return false;
    }

    private static bool ContainsMusicKeywords(string title)
    {
        for (int i = 0; i < MusicKeywords.Length; i++)
            if (title.Contains(MusicKeywords[i], StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static bool ContainsNonMusicKeywords(string title)
    {
        for (int i = 0; i < NonMusicKeywords.Length; i++)
            if (title.Contains(NonMusicKeywords[i], StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>
    /// Returns all playlist videos as a flat <see cref="TrackInfo"/> stream.
    /// </summary>
    public IAsyncEnumerable<TrackInfo> GetVideosAsync(
        PlaylistId playlistId,
        CancellationToken cancellationToken = default
    ) => GetVideoBatchesAsync(playlistId, cancellationToken).FlattenAsync();
}

/// <summary>
/// Result of unified playlist import: metadata and full track list
/// without duplicate browse requests.
/// </summary>
/// <param name="Playlist">Playlist metadata retrieved from API.</param>
/// <param name="Tracks">Full track list including all pagination pages.</param>
public sealed record PlaylistImportResult(
    Playlist Playlist,
    List<TrackInfo> Tracks,
    IReadOnlyList<(string TrackId, string SetVideoId)>? SetVideoIdMappings = null);