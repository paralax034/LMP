using LMP.Core.Youtube.Music;

namespace LMP.Core.Youtube;

/// <summary>YouTube Music <c>POST /youtubei/v1/next</c> radio metadata provider.</summary>
internal sealed class YoutubeRadioMetadataProvider(YoutubeProvider youtube) : IRadioMetadataProvider
{
    public async Task<YtmRadioPage?> GetRadioPageAsync(YtmRadioRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.PlaylistId) && string.IsNullOrWhiteSpace(request.SeedVideoId))
            return null;

        return await youtube.GetClient().Music
            .GetRadioPageAsync(request, ct)
            .ConfigureAwait(false);
    }

    public async Task<YtmRadioPage?> GetRadioContinuationAsync(string continuationToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(continuationToken))
            return null;

        return await youtube.GetClient().Music
            .GetRadioContinuationAsync(continuationToken, ct)
            .ConfigureAwait(false);
    }
}
