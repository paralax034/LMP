using LMP.Core.Youtube.Music;

namespace LMP.Core.Playback;

/// <summary>Radio candidate metadata only. Playback and queue admission remain separate.</summary>
public interface IRadioMetadataProvider
{
    /// <summary>
    /// Fetches a YouTube Music radio page (<c>RDAMVM</c>, <c>RDAMPL</c>, or filtered <c>RDAT</c>).
    /// Returns null when no valid request identity is supplied.
    /// </summary>
    Task<YtmRadioPage?> GetRadioPageAsync(YtmRadioRequest request, CancellationToken ct);

    /// <summary>
    /// Fetches the next page for an active YouTube Music radio queue via <c>nextRadioContinuationData</c>.
    /// </summary>
    Task<YtmRadioPage?> GetRadioContinuationAsync(string continuationToken, CancellationToken ct);
}
