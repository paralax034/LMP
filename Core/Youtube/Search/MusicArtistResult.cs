namespace LMP.Core.Youtube.Search;

/// <summary>A typed artist search card. Its ID, not its display name, identifies the artist.</summary>
public sealed record MusicArtistResult(string ChannelId, string Title, string? Subtitle, string ThumbnailUrl) : ISearchResult
{
    public string Url => $"https://music.youtube.com/channel/{ChannelId}";
    public string Detail => string.IsNullOrWhiteSpace(Subtitle) ? ChannelId : Subtitle;
}
