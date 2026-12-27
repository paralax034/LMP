using System.Globalization;
using System.Security.Cryptography;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LMP.Core.Integrations.Updates;

/// <summary>Safe-to-display error without any request URL, response body or credential.</summary>
internal sealed class UpdateFeedException(string message) : IOException(message);

/// <summary>Only the dedicated software-update HTTP client is used; redirects are explicit.</summary>
internal sealed class UpdateFeedClient(Func<HttpClient> client, DriveUpdateSource? drive, byte[] signingKey)
{
    private long _githubRetryUtcTicks;
    private long _driveRetryUtcTicks;
    internal bool HasDrive => drive != null;
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

    internal Task<List<GitHubReleaseDto>?> ReadGitHubReleasesAsync(string repo, CancellationToken ct) =>
        QueryAsync(UpdateSource.GitHub, MetadataTimeout, ct, async token =>
        {
            using var response = await SendAsync(UpdateSource.GitHub,
                new Uri($"https://api.github.com/repos/{repo}/releases?per_page=10"), metadata: true, null, token).ConfigureAwait(false);
            byte[] data = await ReadBoundedAsync(response, 2 * 1024 * 1024, token).ConfigureAwait(false);
            return JsonSerializer.Deserialize(data, AppJsonContext.Default.ListGitHubReleaseDto);
        });

    internal async Task<UpdatePackage> ReadDriveLatestAsync(CancellationToken ct)
    {
        if (drive == null) throw new UpdateFeedException("Public Drive updates are not configured.");
        return await QueryAsync(UpdateSource.Drive, MetadataTimeout, ct, async token =>
        {
            string query = $"'{drive.FolderId}' in parents and name = 'latest.signed.json' and trashed = false";
            var listUri = new Uri("https://www.googleapis.com/drive/v3/files?q=" + Uri.EscapeDataString(query)
                + "&pageSize=2&fields=nextPageToken%2Cfiles(id%2Cname%2CresourceKey)&key=" + Uri.EscapeDataString(drive.ApiKey));
            using var listing = await SendAsync(UpdateSource.Drive, listUri, metadata: true,
                ResourceKeys(drive, null, null), token).ConfigureAwait(false);
            var (id, resourceKey) = ParseDriveListing(await ReadBoundedAsync(listing, 16 * 1024, token).ConfigureAwait(false));
            using var response = await SendAsync(UpdateSource.Drive, DriveMediaUri(drive, id), metadata: false,
                ResourceKeys(drive, id, resourceKey), token).ConfigureAwait(false);
            var envelope = await ReadBoundedAsync(response, UpdateManifest.ManifestLimit, token).ConfigureAwait(false);
            return UpdateManifest.ReadSigned(envelope, signingKey);
        }).ConfigureAwait(false);
    }

    internal async Task<StagedUpdate> DownloadAsync(UpdatePackage package, string directory,
        IProgress<double>? progress, CancellationToken ct)
    {
        Uri uri;
        string? resourceKeys = null;
        if (package.Source == UpdateSource.Drive)
        {
            if (drive == null || package.DriveId == null || !UpdateManifest.IsDriveId(package.DriveId))
                throw new UpdateFeedException("Public Drive update is unavailable.");
            uri = DriveMediaUri(drive, package.DriveId);
            resourceKeys = ResourceKeys(drive, package.DriveId, package.ResourceKey);
        }
        else
        {
            uri = package.GitHubUri ?? throw new UpdateFeedException("GitHub update asset is unavailable.");
        }

        return await QueryAsync(package.Source, DownloadTimeout, ct, async token =>
        {
            using var response = await SendAsync(package.Source, uri, metadata: false, resourceKeys, token).ConfigureAwait(false);
            return await UpdateStaging.StageAsync(directory, package, response, progress, token).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private async Task<T> QueryAsync<T>(UpdateSource source, TimeSpan timeout, CancellationToken ct,
        Func<CancellationToken, Task<T>> operation)
    {
        ct.ThrowIfCancellationRequested();
        string label = Label(source);
        long retry = source == UpdateSource.GitHub ? Volatile.Read(ref _githubRetryUtcTicks)
            : Volatile.Read(ref _driveRetryUtcTicks);
        if (retry > DateTime.UtcNow.Ticks)
            throw new UpdateFeedException($"{label} updates are temporarily unavailable (cooldown).");

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            var result = await operation(limit.Token).ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (UpdateFeedException)
        {
            Backoff(source, TimeSpan.FromMinutes(2));
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException
            or JsonException or ArgumentException or InvalidOperationException or CryptographicException)
        {
            ct.ThrowIfCancellationRequested();
            Backoff(source, TimeSpan.FromMinutes(2));
            throw new UpdateFeedException(ex is OperationCanceledException
                ? $"{label} update request timed out." : $"{label} update request or verification failed.");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(UpdateSource source, Uri initial, bool metadata,
        string? resourceKeys, CancellationToken ct)
    {
        Uri current = initial;
        for (int hop = 0; hop <= 5; hop++)
        {
            if (!IsAllowedDestination(source, current, metadata))
                throw new UpdateFeedException($"{Label(source)} update redirected outside the trusted HTTPS endpoints.");
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("LMP-Client", G.Build.Version));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(metadata ? "application/json" : "application/octet-stream"));
            // Google resource keys belong only to the initial fixed API origin, never CDN redirects.
            if (hop == 0 && source == UpdateSource.Drive && resourceKeys != null && current.Host == "www.googleapis.com")
                request.Headers.TryAddWithoutValidation("X-Goog-Drive-Resource-Keys", resourceKeys);

            HttpResponseMessage response = await client().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                Uri? location = response.Headers.Location;
                response.Dispose();
                if (hop == 5 || location == null || !Uri.TryCreate(current, location, out var redirected))
                    throw new UpdateFeedException($"{Label(source)} update redirect is invalid.");
                current = redirected;
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                int status = (int)response.StatusCode;
                TimeSpan delay = status is 403 or 429 ? RetryDelay(response, DateTimeOffset.UtcNow) : TimeSpan.FromMinutes(2);
                response.Dispose();
                Backoff(source, delay);
                throw new UpdateFeedException($"{Label(source)} update returned HTTP {status}.");
            }

            return response;
        }
        throw new UpdateFeedException($"{Label(source)} update redirect limit exceeded.");
    }

    internal static bool IsAllowedDestination(UpdateSource source, Uri uri, bool metadata)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0) return false;
        string host = uri.IdnHost.ToLowerInvariant();
        if (source == UpdateSource.GitHub)
        {
            if (metadata) return host == "api.github.com";
            return host is "github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"
                or "github-releases.githubusercontent.com" or "github-production-release-asset-2e65be.s3.amazonaws.com";
        }

        if (host == "www.googleapis.com") return true;
        return !metadata && (host is "drive.usercontent.google.com" or "storage.googleapis.com"
            || host.EndsWith(".googleusercontent.com", StringComparison.Ordinal));
    }

    private static string Label(UpdateSource source) => source == UpdateSource.GitHub ? "GitHub" : "Google Drive";

    internal static TimeSpan RetryDelay(HttpResponseMessage response, DateTimeOffset now)
    {
        var delay = response.Headers.RetryAfter?.Delta
            ?? (response.Headers.RetryAfter?.Date is { } date ? date - now : TimeSpan.FromMinutes(5));
        if (response.Headers.TryGetValues("X-RateLimit-Reset", out var resets)
            && long.TryParse(resets.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out long seconds))
        {
            try
            {
                TimeSpan reset = DateTimeOffset.FromUnixTimeSeconds(seconds) - now;
                if (reset > delay) delay = reset;
            }
            catch (ArgumentOutOfRangeException) { }
        }
        return TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 30, 86400));
    }

    private void Backoff(UpdateSource source, TimeSpan delay)
    {
        ref long until = ref (source == UpdateSource.GitHub ? ref _githubRetryUtcTicks : ref _driveRetryUtcTicks);
        long next = DateTime.UtcNow.Add(delay).Ticks;
        long before;
        do
        {
            before = Volatile.Read(ref until);
            if (before >= next) return;
        } while (Interlocked.CompareExchange(ref until, next, before) != before);
    }

    internal static (string Id, string? ResourceKey) ParseDriveListing(ReadOnlyMemory<byte> data)
    {
        using var document = JsonDocument.Parse(data);
        var obj = document.RootElement;
        UpdateManifest.RequireFields(obj, ["files"], ["nextPageToken"]);
        if (obj.TryGetProperty("nextPageToken", out var next) && next.ValueKind != JsonValueKind.Null
            && (next.ValueKind != JsonValueKind.String || next.GetString() != string.Empty))
            throw new InvalidDataException("Drive update listing was paginated.");
        var files = obj.GetProperty("files");
        if (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() != 1)
            throw new InvalidDataException("Drive update manifest was missing or ambiguous.");
        var file = files[0];
        UpdateManifest.RequireFields(file, ["id", "name"], ["resourceKey"]);
        string id = UpdateManifest.String(file, "id");
        string? key = UpdateManifest.OptionalString(file, "resourceKey");
        if (UpdateManifest.String(file, "name") != "latest.signed.json" || !UpdateManifest.IsDriveId(id)
            || (key != null && !UpdateManifest.IsId(key))) throw new InvalidDataException("Invalid Drive update file metadata.");
        return (id, key);
    }

    private static Uri DriveMediaUri(DriveUpdateSource source, string id) =>
        new($"https://www.googleapis.com/drive/v3/files/{id}?alt=media&key={Uri.EscapeDataString(source.ApiKey)}");

    private static string? ResourceKeys(DriveUpdateSource source, string? id, string? key)
    {
        string? parent = source.ResourceKey == null ? null : $"{source.FolderId}/{source.ResourceKey}";
        string? file = id == null || key == null ? null : $"{id}/{key}";
        return parent == null ? file : file == null ? parent : parent + "," + file;
    }

    internal static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, int limit, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Update metadata exceeds its size limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var result = new MemoryStream();
        byte[] buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            if (result.Length + read > limit) throw new InvalidDataException("Update metadata exceeds its size limit.");
            result.Write(buffer, 0, read);
        }
        return result.ToArray();
    }
}
