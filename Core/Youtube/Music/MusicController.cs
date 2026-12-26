using System.Buffers;
using System.Net.Http.Headers;
using System.Text.Json;
using LMP.Core.Youtube.Exceptions;
using LMP.Core.Youtube.Utils;

namespace LMP.Core.Youtube.Music;

internal class MusicController(HttpClient http)
{
    private const string ApiUrl = "https://music.youtube.com/youtubei/v1";

    private static readonly MediaTypeHeaderValue JsonContentType = new("application/json");

    private static void WriteContext(Utf8JsonWriter writer)
    {
        writer.WritePropertyName(InnerTubeTokens.Context);
        writer.WriteStartObject();

        writer.WritePropertyName(InnerTubeTokens.Client);
        writer.WriteStartObject();
        writer.WriteString(InnerTubeTokens.ClientName, InnerTubeTokens.WebRemix);
        writer.WriteString(InnerTubeTokens.ClientVersion, YoutubeHttpHandler.MusicClientVersion);
        writer.WriteString(InnerTubeTokens.Hl, YoutubeHttpHandler.GetHl());
        writer.WriteString(InnerTubeTokens.Gl, YoutubeHttpHandler.GetGl());

        var visitorData = YoutubeClientUtils.VisitorData;
        if (!string.IsNullOrEmpty(visitorData))
            writer.WriteString(InnerTubeTokens.VisitorData, visitorData);
        else
            writer.WriteNull(InnerTubeTokens.VisitorData);

        writer.WriteEndObject(); // client

        writer.WriteEndObject(); // context
    }

    private static void UpdateVisitorData(JsonElement root)
    {
        var newVisitorData = root.GetPropertyOrNull(InnerTubeTokens.ResponseContext)
            ?.GetPropertyOrNull(InnerTubeTokens.VisitorData)
            ?.GetStringOrNull();

        // Directly update global VisitorData
        if (!string.IsNullOrWhiteSpace(newVisitorData) && newVisitorData != YoutubeClientUtils.VisitorData)
        {
            YoutubeClientUtils.VisitorData = newVisitorData;
        }
    }

    private static void AttachVisitorDataToRequest(HttpRequestMessage request)
    {
        var visitorData = YoutubeClientUtils.VisitorData;
        if (!string.IsNullOrEmpty(visitorData))
        {
            request.Options.Set(YoutubeHttpHandler.VisitorDataKey, visitorData);
        }
    }

    /// <summary>
    /// Creates HTTP content using ReadOnlyMemoryContent to reduce GC pressure.
    /// </summary>
    private static ReadOnlyMemoryContent CreateJsonContent(Action<Utf8JsonWriter> writeBody)
    {
        var bufferWriter = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(bufferWriter))
        {
            writer.WriteStartObject();
            WriteContext(writer);
            writeBody(writer);
            writer.WriteEndObject();
        }

        var content = new ReadOnlyMemoryContent(bufferWriter.WrittenMemory);
        content.Headers.ContentType = JsonContentType;
        return content;
    }

    private async Task<JsonElement> PostAsync(
        string endpoint,
        Action<Utf8JsonWriter> writeBody,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ApiUrl}/{endpoint}?prettyPrint=false");
        AttachVisitorDataToRequest(request);
        request.Content = CreateJsonContent(writeBody);

        using var response = await http.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var jsonDoc = await Json.ParseAsync(stream, cancellationToken);
        UpdateVisitorData(jsonDoc);

        return jsonDoc;
    }

    private async Task PostFireAndForgetAsync(
        string endpoint,
        Action<Utf8JsonWriter> writeBody,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ApiUrl}/{endpoint}?prettyPrint=false");
        AttachVisitorDataToRequest(request);
        request.Content = CreateJsonContent(writeBody);

        using var response = await http.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        try
        {
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            UpdateVisitorData(doc.RootElement);
        }
        catch { /* best effort */ }
    }

    #region Browse

    public async ValueTask<MusicBrowseResponse> GetBrowseAsync(
        string? browseId = null,
        string? continuation = null,
        CancellationToken cancellationToken = default)
    {
        var jsonDoc = await PostAsync("browse", writer =>
        {
            if (!string.IsNullOrEmpty(continuation))
                writer.WriteString(InnerTubeTokens.Continuation, continuation);
            else if (!string.IsNullOrEmpty(browseId))
                writer.WriteString(InnerTubeTokens.BrowseId, browseId);
        }, cancellationToken);

        return new MusicBrowseResponse(jsonDoc);
    }

    #endregion

    #region Radio Next

    private static void WriteRadioContext(Utf8JsonWriter writer)
    {
        writer.WritePropertyName(InnerTubeTokens.Context);
        writer.WriteStartObject();

        writer.WritePropertyName(InnerTubeTokens.Client);
        writer.WriteStartObject();
        writer.WriteString(InnerTubeTokens.ClientName, InnerTubeTokens.WebRemix);
        writer.WriteString(InnerTubeTokens.ClientVersion, YoutubeHttpHandler.MusicClientVersion);
        writer.WriteString(InnerTubeTokens.Hl, YoutubeHttpHandler.GetHl());
        writer.WriteString(InnerTubeTokens.Gl, YoutubeHttpHandler.GetGl());
        writer.WriteNumber(InnerTubeTokens.UtcOffsetMinutes, 0);

        var visitorData = YoutubeClientUtils.VisitorData;
        if (!string.IsNullOrEmpty(visitorData))
            writer.WriteString(InnerTubeTokens.VisitorData, visitorData);
        else
            writer.WriteNull(InnerTubeTokens.VisitorData);

        writer.WriteEndObject();

        writer.WritePropertyName(InnerTubeTokens.User);
        writer.WriteStartObject();
        writer.WriteBoolean(InnerTubeTokens.LockedSafetyMode, false);
        writer.WriteEndObject();

        writer.WritePropertyName(InnerTubeTokens.Request);
        writer.WriteStartObject();
        writer.WriteBoolean(InnerTubeTokens.UseSsl, true);
        writer.WriteEndObject();

        writer.WriteEndObject();
    }

    private static ReadOnlyMemoryContent CreateRadioJsonContent(
        string? videoId,
        string? playlistId,
        string? paramsValue,
        string? continuation)
    {
        var bufferWriter = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(bufferWriter))
        {
            writer.WriteStartObject();
            WriteRadioContext(writer);
            if (!string.IsNullOrEmpty(continuation))
            {
                writer.WriteString(InnerTubeTokens.Continuation, continuation);
            }
            else
            {
                if (!string.IsNullOrEmpty(videoId))
                    writer.WriteString(InnerTubeTokens.VideoId, videoId);
                if (!string.IsNullOrEmpty(playlistId))
                    writer.WriteString(InnerTubeTokens.PlaylistId, playlistId);
                if (!string.IsNullOrEmpty(paramsValue))
                    writer.WriteString(InnerTubeTokens.Params, paramsValue);
            }
            writer.WriteBoolean(InnerTubeTokens.IsAudioOnly, true);
            writer.WriteString(InnerTubeTokens.TunerSettingValue, InnerTubeTokens.AutomixSettingNormal);
            writer.WriteBoolean(InnerTubeTokens.EnablePersistentPlaylistPanel, true);
            writer.WriteEndObject();
        }

        var content = new ReadOnlyMemoryContent(bufferWriter.WrittenMemory);
        content.Headers.ContentType = JsonContentType;
        return content;
    }

    public async ValueTask<YtmRadioPage> GetRadioNextAsync(
        string? videoId,
        string? playlistId,
        string? paramsValue,
        string? continuation,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ApiUrl}/next?prettyPrint=false");
        AttachVisitorDataToRequest(request);
        request.Content = CreateRadioJsonContent(videoId, playlistId, paramsValue, continuation);

        using var response = await http.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, default, cancellationToken).ConfigureAwait(false);
        UpdateVisitorData(doc.RootElement);

        return new Bridge.MusicRadioResponse(doc.RootElement, videoId, playlistId).ToPage();
    }

    #endregion

    #region Like

    public async Task SendLikeActionAsync(
        string endpoint, string videoId, CancellationToken cancellationToken)
    {
        await PostFireAndForgetAsync(endpoint, writer =>
        {
            writer.WritePropertyName(InnerTubeTokens.Target);
            writer.WriteStartObject();
            writer.WriteString(InnerTubeTokens.VideoId, videoId);
            writer.WriteEndObject();
        }, cancellationToken);
    }

    #endregion

    #region Account

    /// <summary>
    /// Asynchronically retrieves the account switcher structure.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="LoginRequiredException">Thrown when the authorization session is invalid or expired.</exception>
    public async Task<JsonElement> GetAccountSwitcherAsync(
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://music.youtube.com/getAccountSwitcherEndpoint");
        AttachVisitorDataToRequest(request);

        using var response = await http.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        // Intercept 302/307 redirect (indicates expired session/cookies)
        if (response.StatusCode is System.Net.HttpStatusCode.Redirect or System.Net.HttpStatusCode.Found)
        {
            Log.Warn("[MusicController] Switcher returned 302 Found redirect. Session is expired.");

            // Return the exact reason — SessionExpired
            throw new LoginRequiredException(
                "Authentication is required. Current session has expired.",
                string.Empty,
                LoginRequiredReason.SessionExpired);
        }

        response.EnsureSuccessStatusCode();

        using var buffer = new InnerTubeStreamBuffer(16 * 1024);
        await using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        {
            await buffer.ReadAllAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        var memory = buffer.WrittenMemory;
        if (memory.Span.StartsWith(")]}'"u8))
        {
            memory = memory[4..];
        }

        return Json.Parse(memory);
    }

    public async Task<JsonElement> GetAccountMenuAsync(
        CancellationToken cancellationToken = default)
    {
        return await PostAsync("account/account_menu", _ => { }, cancellationToken);
    }

    #endregion
}