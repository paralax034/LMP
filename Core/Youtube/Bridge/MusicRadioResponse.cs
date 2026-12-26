using System.Text.Json;
using LMP.Core.Youtube.Channels;
using LMP.Core.Youtube.Music;
using LMP.Core.Youtube.Utils;
using LMP.Core.Youtube.Videos;

namespace LMP.Core.Youtube.Bridge;

/// <summary>
/// AOT-safe single-pass parser for YouTube Music <c>POST /youtubei/v1/next</c> radio and continuation responses.
/// Extracts all fields immediately without retaining <see cref="JsonDocument"/> in memory.
/// </summary>
internal sealed class MusicRadioResponse
{
    public string? ResolvedPlaylistId { get; }
    public bool IsInfinite { get; }
    public string? ContinuationToken { get; }
    public List<TrackInfo> Tracks { get; }
    public IReadOnlyList<YtmRadioChip> Chips { get; }
    public bool IsFallbackQueue { get; }
    public string? VisitorData { get; }

    public MusicRadioResponse(JsonElement root, string? requestedSeedVideoId = null, string? requestedPlaylistId = null)
    {
        VisitorData = root.GetVisitorData();

        JsonElement? queueRenderer = root
            .GetPropertyOrNull(InnerTubeTokens.Contents)
            ?.GetPropertyOrNull(InnerTubeTokens.SingleColumnMusicWatchNextResultsRenderer)
            ?.GetPropertyOrNull(InnerTubeTokens.TabbedRenderer)
            ?.GetPropertyOrNull(InnerTubeTokens.WatchNextTabbedResultsRenderer)
            ?.GetPropertyOrNull(InnerTubeTokens.Tabs)
            ?.EnumerateArrayOrNull() is { } tabs
            ? FindMusicQueueRenderer(tabs)
            : null;

        // A continuation can also contain a shell musicQueueRenderer without a playlist panel.
        var continuationPanel = root.GetPropertyOrNull(InnerTubeTokens.ContinuationContents)
            ?.GetPropertyOrNull(InnerTubeTokens.PlaylistPanelContinuation);
        var panel = continuationPanel ?? queueRenderer?.GetPropertyOrNull(InnerTubeTokens.Content)
            ?.GetPropertyOrNull(InnerTubeTokens.PlaylistPanelRenderer);
        ResolvedPlaylistId = panel?.GetPropertyOrNull(InnerTubeTokens.PlaylistId)?.GetStringOrNull();
        List<YtmFilterToken> active = [];
        if (!YtmRadioPlaylistIdBuilder.TryParseRdatTokens(requestedPlaylistId.AsSpan(), active))
            YtmRadioPlaylistIdBuilder.TryParseRdatTokens(ResolvedPlaylistId.AsSpan(), active);

        // Suggestions can accompany a continuation or be split across both renderers.
        var chips = queueRenderer is { } outer ? ParseChips(outer, active) : [];
        if (panel is { } inner)
        {
            var nested = ParseChips(inner, active);
            if (nested.Count > 0)
            {
                if (!chips.Exists(static chip => !chip.IsDefaultAll)) chips = nested;
                else
                {
                    var seen = chips.Select(static chip => chip.Key).ToHashSet(StringComparer.Ordinal);
                    foreach (var chip in nested)
                        if (seen.Add(chip.Key)) chips.Add(chip);
                }
            }
        }
        Chips = chips;

        if (panel is not { } p)
        {
            Tracks = [];
            IsFallbackQueue = true;
            return;
        }

        IsInfinite = p.GetPropertyOrNull(InnerTubeTokens.IsInfinite)?.ValueKind == JsonValueKind.True;
        ContinuationToken = ExtractRadioContinuation(p);

        var (tracks, nonSeedCount) = ParseTracks(p, requestedSeedVideoId is null
            ? null : YoutubeIdHelper.ExtractRawId(requestedSeedVideoId));
        Tracks = tracks;

        // Invalid filters and guest auth-only filters fall back silently with 0..1 seed track and no continuation.
        // Do NOT inspect subtitle ("Your Queue"): valid RDAMPL responses also carry "Your Queue".
        bool hasContinuationContents = continuationPanel != null &&
            p.GetPropertyOrNull(InnerTubeTokens.Contents) is { ValueKind: JsonValueKind.Array };
        IsFallbackQueue = !hasContinuationContents && ContinuationToken == null && !IsInfinite && nonSeedCount == 0;
    }

    public YtmRadioPage ToPage() => new(
        Tracks,
        ContinuationToken,
        Chips,
        ResolvedPlaylistId,
        IsInfinite,
        IsFallbackQueue);

    public static MusicRadioResponse Parse(string raw, string? requestedSeedVideoId = null)
    {
        using var doc = JsonDocument.Parse(raw);
        return new MusicRadioResponse(doc.RootElement, requestedSeedVideoId);
    }

    public static async ValueTask<MusicRadioResponse> ParseAsync(
        Stream stream,
        string? requestedSeedVideoId = null,
        CancellationToken ct = default)
    {
        using var doc = await JsonDocument.ParseAsync(stream, default, ct).ConfigureAwait(false);
        return new MusicRadioResponse(doc.RootElement, requestedSeedVideoId);
    }

    private static JsonElement? FindMusicQueueRenderer(JsonElement.ArrayEnumerator tabs)
    {
        foreach (var tab in tabs)
        {
            var queueRenderer = tab
                .GetPropertyOrNull(InnerTubeTokens.TabRenderer)
                ?.GetPropertyOrNull(InnerTubeTokens.Content)
                ?.GetPropertyOrNull(InnerTubeTokens.MusicQueueRenderer);

            if (queueRenderer is not null)
                return queueRenderer;
        }

        return null;
    }

    private static string? ExtractRadioContinuation(JsonElement panel)
    {
        if (panel.GetPropertyOrNull(InnerTubeTokens.Continuations) is { ValueKind: JsonValueKind.Array } continuations)
        {
            foreach (var item in continuations.EnumerateArray())
            {
                var token = item.GetPropertyOrNull(InnerTubeTokens.NextRadioContinuationData)
                        ?.GetPropertyOrNull(InnerTubeTokens.Continuation)?.GetStringOrNull()
                    ?? item.GetPropertyOrNull(InnerTubeTokens.NextContinuationData)
                        ?.GetPropertyOrNull(InnerTubeTokens.Continuation)?.GetStringOrNull()
                    ?? item.GetPropertyOrNull(InnerTubeTokens.ReloadContinuationData)
                        ?.GetPropertyOrNull(InnerTubeTokens.Continuation)?.GetStringOrNull();

                if (!string.IsNullOrEmpty(token)) return token;
            }
        }

        if (panel.GetPropertyOrNull(InnerTubeTokens.Contents) is { ValueKind: JsonValueKind.Array } contents)
        {
            foreach (var item in contents.EnumerateArray())
                if (item.GetPropertyOrNull(InnerTubeTokens.ContinuationItemRenderer) is { ValueKind: JsonValueKind.Object } renderer &&
                    BridgeUtils.ExtractContinuationToken(renderer) is { Length: > 0 } token) return token;
        }
        return null;
    }

    private static List<YtmRadioChip> ParseChips(JsonElement queueRenderer, List<YtmFilterToken> active)
    {
        var chipsElement = queueRenderer
            .GetPropertyOrNull(InnerTubeTokens.SubHeaderChipCloud)
            ?.GetPropertyOrNull(InnerTubeTokens.ChipCloudRenderer)
            ?.GetPropertyOrNull(InnerTubeTokens.Chips);

        if (chipsElement is not { ValueKind: JsonValueKind.Array } arr)
            return [];

        int len = arr.GetArrayLength();
        if (len == 0)
            return [];

        var result = new List<YtmRadioChip>(len);
        var parsedTokens = new List<YtmFilterToken>(4);
        Predicate<YtmFilterToken> isContext = IsContextToken;

        for (int i = 0; i < len; i++)
        {
            var chipRenderer = arr[i].GetPropertyOrNull(InnerTubeTokens.ChipCloudChipRenderer);
            if (chipRenderer is not { } chip) continue;

            var label = chip.GetPropertyOrNull(InnerTubeTokens.Text) is { } textEl
                ? textEl.GetPropertyOrNull(InnerTubeTokens.SimpleText)?.GetStringOrNull()
                  ?? YoutubeParsingHelpers.ConcatTextRuns(textEl.GetPropertyOrNull(InnerTubeTokens.Runs))
                : null;

            bool isSelected = chip.GetPropertyOrNull(InnerTubeTokens.IsSelected)?.ValueKind == JsonValueKind.True;

            var watchEndpoint = chip
                .GetPropertyOrNull(InnerTubeTokens.NavigationEndpoint)
                ?.GetPropertyOrNull(InnerTubeTokens.QueueUpdateCommand)
                ?.GetPropertyOrNull(InnerTubeTokens.FetchContentsCommand)
                ?.GetPropertyOrNull(InnerTubeTokens.WatchEndpoint)
                ?? chip.GetPropertyOrNull(InnerTubeTokens.NavigationEndpoint)
                    ?.GetPropertyOrNull(InnerTubeTokens.WatchEndpoint);

            var playlistId = watchEndpoint?.GetPropertyOrNull(InnerTubeTokens.PlaylistId)?.GetStringOrNull();
            if (string.IsNullOrEmpty(playlistId)) continue;

            // The reset endpoint can itself be a filtered RDAT playlist.
            var caption = label.AsSpan().Trim();
            if (caption.Equals("All", StringComparison.OrdinalIgnoreCase)
                || caption.Equals("\u0412\u0441\u0435", StringComparison.OrdinalIgnoreCase)
                || caption.Equals("\u0412\u0441\u0451", StringComparison.OrdinalIgnoreCase)
                || playlistId.StartsWith(YtmRadioPlaylistIdBuilder.TrackMixPrefix, StringComparison.Ordinal)
                || playlistId.StartsWith(YtmRadioPlaylistIdBuilder.PlaylistMixPrefix, StringComparison.Ordinal))
            {
                result.Add(new YtmRadioChip(
                    Key: "all",
                    Token: null,
                    ServerLabel: label,
                    RawPlaylistId: playlistId,
                    IsDefaultAll: true,
                    IsFromServer: true,
                    IsSelected: isSelected));
                continue;
            }

            if (YtmRadioPlaylistIdBuilder.TryParseRdatTokens(playlistId.AsSpan(), parsedTokens))
            {
                // Endpoints describe the target mix. Only one new visible modifier
                // can be attributed to this caption. A subset just clears filters.
                parsedTokens.RemoveAll(isContext);
                if (parsedTokens.Count == 1)
                {
                    var tok = parsedTokens[0];
                    tok = tok with { FallbackLabel = tok.FallbackLabel ?? label };
                    result.Add(new YtmRadioChip(
                        Key: tok.Code,
                        Token: tok,
                        ServerLabel: label,
                        RawPlaylistId: playlistId,
                        IsDefaultAll: false,
                        IsFromServer: true,
                        IsSelected: isSelected));
                }
            }
        }

        return result;

        bool IsContextToken(YtmFilterToken token)
        {
            if (token.Axis == YtmFilterAxis.Hidden) return true;
            foreach (var current in active)
                if (current.Code == token.Code) return true;
            return false;
        }
    }

    private static (List<TrackInfo> Tracks, int NonSeedCount) ParseTracks(
        JsonElement panel,
        string? requestedSeedVideoId)
    {
        var contents = panel.GetPropertyOrNull(InnerTubeTokens.Contents);
        if (contents is not { ValueKind: JsonValueKind.Array } arr)
            return ([], 0);

        int len = arr.GetArrayLength();
        if (len == 0)
            return ([], 0);

        var tracks = new List<TrackInfo>(len);
        var seenIds = new HashSet<string>(len, StringComparer.Ordinal);
        int nonSeedCount = 0;

        for (int i = 0; i < len; i++)
        {
            var item = arr[i];

            if (item.GetPropertyOrNull(InnerTubeTokens.AutomixPreviewVideoRenderer) is not null)
                continue;

            var renderer = item.GetPropertyOrNull(InnerTubeTokens.PlaylistPanelVideoRenderer)
                ?? item.GetPropertyOrNull(InnerTubeTokens.PlaylistPanelVideoWrapperRenderer)
                    ?.GetPropertyOrNull(InnerTubeTokens.PrimaryRenderer)
                    ?.GetPropertyOrNull(InnerTubeTokens.PlaylistPanelVideoRenderer);

            if (renderer is not { } r)
                continue;

            var track = ParseTrack(r);
            if (track == null)
                continue;

            string rawId = track.GetRawId();
            if (!seenIds.Add(rawId))
                continue;

            tracks.Add(track);
            if (string.IsNullOrEmpty(requestedSeedVideoId)
                || !string.Equals(rawId, requestedSeedVideoId, StringComparison.Ordinal))
            {
                nonSeedCount++;
            }
        }

        return (tracks, nonSeedCount);
    }

    private static TrackInfo? ParseTrack(JsonElement renderer)
    {
        var videoId = renderer.GetPropertyOrNull(InnerTubeTokens.VideoId)?.GetStringOrNull();
        if (string.IsNullOrEmpty(videoId) || !VideoId.IsValid(videoId))
            return null;

        var title = renderer.GetPropertyOrNull(InnerTubeTokens.Title) is { } titleEl
            ? titleEl.GetPropertyOrNull(InnerTubeTokens.SimpleText)?.GetStringOrNull()
              ?? YoutubeParsingHelpers.ConcatTextRuns(titleEl.GetPropertyOrNull(InnerTubeTokens.Runs))
              ?? string.Empty
            : string.Empty;

        if (string.IsNullOrWhiteSpace(title)) return null;

        var lengthText = renderer.GetPropertyOrNull(InnerTubeTokens.LengthText) is { } lenEl
            ? lenEl.GetPropertyOrNull(InnerTubeTokens.SimpleText)?.GetStringOrNull()
              ?? YoutubeParsingHelpers.ConcatTextRuns(lenEl.GetPropertyOrNull(InnerTubeTokens.Runs))
            : null;

        var duration = YoutubeClientUtils.DurationParser.Parse(lengthText) ?? TimeSpan.Zero;
        var thumbnailUrl = ExtractBestThumbnailUrl(renderer.GetPropertyOrNull(InnerTubeTokens.Thumbnail))
            ?? string.Concat("https://i.ytimg.com/vi/", videoId, "/mqdefault.jpg");

        var (author, channelId, isOfficialArtist, evidence) = ExtractArtist(renderer);

        var videoType = renderer
            .GetPropertyOrNull(InnerTubeTokens.NavigationEndpoint)
            ?.GetPropertyOrNull(InnerTubeTokens.WatchEndpoint)
            ?.GetPropertyOrNull(InnerTubeTokens.WatchEndpointMusicSupportedConfigs)
            ?.GetPropertyOrNull(InnerTubeTokens.WatchEndpointMusicConfig)
            ?.GetPropertyOrNull(InnerTubeTokens.MusicVideoType)
            ?.GetStringOrNull();

        bool isMusic = string.IsNullOrEmpty(videoType)
            || videoType is "MUSIC_VIDEO_TYPE_ATV" or "MUSIC_VIDEO_TYPE_OFFICIAL_SOURCE_MUSIC";

        return new TrackInfo
        {
            Id = videoId,
            Title = title,
            Author = author,
            ChannelId = channelId,
            Duration = duration,
            ThumbnailUrl = thumbnailUrl,
            Url = string.Concat("https://www.youtube.com/watch?v=", videoId),
            IsOfficialArtist = isOfficialArtist,
            IsMusic = isMusic,
            ArtistEvidence = evidence
        };
    }

    private static (string Author, string? ChannelId, bool IsOfficialArtist, RadioArtistEvidence? Evidence) ExtractArtist(
        JsonElement renderer)
    {
        var longRuns = renderer
            .GetPropertyOrNull(InnerTubeTokens.LongBylineText)
            ?.GetPropertyOrNull(InnerTubeTokens.Runs);

        string? fallbackAuthor = null;

        if (longRuns is { ValueKind: JsonValueKind.Array } runs)
        {
            int len = runs.GetArrayLength();
            for (int i = 0; i < len; i++)
            {
                var run = runs[i];
                var text = run.GetPropertyOrNull(InnerTubeTokens.Text)?.GetStringOrNull();
                if (string.IsNullOrWhiteSpace(text))
                    continue;

                // Stop before views/album/year separator in longBylineText.
                if (text.Contains('•') || text.Contains('·'))
                    break;

                if (IsBylineDelimiter(text)) continue;
                fallbackAuthor = text.Trim();

                var browse = run
                    .GetPropertyOrNull(InnerTubeTokens.NavigationEndpoint)
                    ?.GetPropertyOrNull(InnerTubeTokens.BrowseEndpoint);

                if (browse is { } b)
                {
                    var browseId = b.GetPropertyOrNull(InnerTubeTokens.BrowseId)?.GetStringOrNull();
                    var pageType = b
                        .GetPropertyOrNull(InnerTubeTokens.BrowseEndpointContextSupportedConfigs)
                        ?.GetPropertyOrNull(InnerTubeTokens.BrowseEndpointContextMusicConfig)
                        ?.GetPropertyOrNull(InnerTubeTokens.PageType)
                        ?.GetStringOrNull();

                    if (string.Equals(pageType, InnerTubeConstants.PageTypeArtist, StringComparison.Ordinal)
                        && ChannelId.TryParse(browseId) is { } parsedChannel)
                    {
                        var trimmedName = text.Trim();
                        var evidence = new RadioArtistEvidence(trimmedName, parsedChannel.Value);
                        return (trimmedName, parsedChannel.Value, true, evidence);
                    }
                }
                break;
            }
        }

        if (string.IsNullOrEmpty(fallbackAuthor))
        {
            var shortByline = renderer.GetPropertyOrNull(InnerTubeTokens.ShortBylineText);
            fallbackAuthor = shortByline?.GetPropertyOrNull(InnerTubeTokens.SimpleText)?.GetStringOrNull()
                ?? YoutubeParsingHelpers.ConcatTextRuns(shortByline?.GetPropertyOrNull(InnerTubeTokens.Runs));
        }

        return (
            string.IsNullOrWhiteSpace(fallbackAuthor)
                ? LocalizationService.Instance["Track_UnknownAuthor"]
                : fallbackAuthor.Trim(),
            null,
            false,
            RadioArtistEvidence.Unverified);
    }

    private static bool IsBylineDelimiter(string text)
    {
        var span = text.AsSpan().Trim();
        return span.IsEmpty || span is "&" or "," or "feat." or "ft.";
    }

    private static string? ExtractBestThumbnailUrl(JsonElement? thumbnail)
    {
        var thumbs = thumbnail?.GetPropertyOrNull(InnerTubeTokens.Thumbnails);
        if (thumbs is not { ValueKind: JsonValueKind.Array } arr)
            return null;

        string? bestUrl = null;
        long bestArea = -1;
        int len = arr.GetArrayLength();
        for (int i = 0; i < len; i++)
        {
            var item = arr[i];
            var url = item.GetPropertyOrNull(InnerTubeTokens.Url)?.GetStringOrNull();
            if (string.IsNullOrEmpty(url))
                continue;

            int w = item.GetPropertyOrNull(InnerTubeTokens.Width) is { ValueKind: JsonValueKind.Number } width &&
                width.TryGetInt32(out int widthValue) ? Math.Max(0, widthValue) : 0;
            int h = item.GetPropertyOrNull(InnerTubeTokens.Height) is { ValueKind: JsonValueKind.Number } height &&
                height.TryGetInt32(out int heightValue) ? Math.Max(0, heightValue) : 0;
            long area = (long)w * h;
            if (area >= bestArea)
            {
                bestArea = area;
                bestUrl = url;
            }
        }

        return bestUrl;
    }
}