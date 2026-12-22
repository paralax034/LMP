using System.Text;
using LMP.Core.Youtube.Utils;
using LMP.Core.Youtube.Videos;

namespace LMP.UI.Features.Shared;

/// <summary>Fields available in the track menu's Copy submenu.</summary>
public enum TrackCopyField { Title, Author, FullTitle, Link }

internal static class TrackCopyText
{
    /// <summary>Builds one nonempty line per track, preserving the selection order.</summary>
    internal static string Format(IReadOnlyList<TrackInfo> tracks, TrackCopyField field, out int copied)
    {
        var text = new StringBuilder(Math.Min(tracks.Count, 128) * 48);
        copied = 0;
        for (int i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            int start = text.Length;
            switch (field)
            {
                case TrackCopyField.Title:
                    text.Append(SingleLine(track.Title));
                    break;
                case TrackCopyField.Author:
                    text.Append(SingleLine(track.Author));
                    break;
                case TrackCopyField.FullTitle:
                    var author = SingleLine(track.Author);
                    var title = SingleLine(track.Title);
                    text.Append(author);
                    if (!author.IsEmpty && !title.IsEmpty) text.Append(" — ");
                    text.Append(title);
                    break;
                case TrackCopyField.Link:
                    string url = track.Url.Trim().ReplaceLineEndings("\n");
                    if (!url.Contains('\n') && Uri.TryCreate(url, UriKind.Absolute, out var saved)
                        && saved.Scheme is "http" or "https" && saved.IsWellFormedOriginalString())
                    {
                        text.Append(url);
                    }
                    else if (track.Id.StartsWith(YoutubeIdHelper.VideoIdPrefix, StringComparison.Ordinal)
                             && !track.Id.StartsWith(YoutubeIdHelper.PlaylistIdPrefix, StringComparison.Ordinal))
                    {
                        var id = track.GetRawIdSpan();
                        if (VideoId.IsValid(id))
                            text.Append("https://www.youtube.com/watch?v=").Append(id);
                    }
                    break;
            }

            if (text.Length == start) continue;
            text.AppendLine();
            copied++;
        }

        if (copied > 0) text.Length -= Environment.NewLine.Length;
        return text.ToString();
    }

    private static ReadOnlySpan<char> SingleLine(string value) =>
        value.ReplaceLineEndings(" ").AsSpan().Trim();
}
