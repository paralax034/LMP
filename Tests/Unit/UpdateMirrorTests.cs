using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

/// <summary>Software update fixtures only: ephemeral signing keys, synthetic ZIPs and an in-memory HTTP transport.</summary>
public static class UpdateMirrorTests
{
    private static readonly string CommitSha = new('a', 40);
    private static readonly string Hash = new('b', 64);
    private const int Commit = 42;
    private const string Version = "42-aaaaaaa";
    private const string ZipName = "LMP-Release-v42-aaaaaaa.zip";
    private static readonly DriveUpdateSource Source = new("fixture-folder-id", "synthetic-public-api-key", "parent-resource");

    [TestMethod(TestCategory.Unit, "Updates: signed Drive manifest requires authentic exact payload and unique artifacts", Group = TestGroups.System)]
    public static Task TestSignedManifestAsync()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var wrong = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] publicKey = key.ExportSubjectPublicKeyInfo();
        byte[] payload = Payload(Commit, Hash, 4096);
        byte[] signed = Envelope(key, payload);
        var verified = UpdateManifest.ReadSigned(signed, publicKey);
        TestAssert.Equal(Commit, verified.CommitCount);
        TestAssert.Equal(ZipName, verified.Name);
        TestAssert.Equal(Hash, verified.Sha256);
        TestAssert.Equal("fixture-zip-id", verified.DriveId);
        using (var embedded = ECDsa.Create())
        {
            var bytes = UpdateManifest.ReadPublicKey();
            embedded.ImportSubjectPublicKeyInfo(bytes, out var consumed);
            TestAssert.Equal(bytes.Length, consumed);
            TestAssert.Equal(256, embedded.KeySize);
        }

        Reject(() => UpdateManifest.ReadSigned(signed, wrong.ExportSubjectPublicKeyInfo()));
        Reject(() => UpdateManifest.ReadSigned(Envelope(key, Payload(Commit, Hash, 4096), payloadToSign: Payload(43, Hash, 4096)), publicKey));
        Reject(() => UpdateManifest.ReadSigned(Encoding.UTF8.GetBytes("{}"), publicKey));
        Reject(() => UpdateManifest.ReadSigned(Envelope(key, Payload(Commit, Hash, 4096, firstName: "../LMP.exe")), publicKey));
        Reject(() => UpdateManifest.ReadSigned(Envelope(key, Payload(Commit, Hash, 4096, duplicate: true)), publicKey));
        Reject(() => UpdateManifest.ReadSigned(Envelope(key, Payload(Commit, Hash, 4096, date: "2026-12-27T00:00:00+05:00")), publicKey));
        Reject(() => UpdateManifest.ReadSigned(Envelope(key, Payload(Commit, Hash, 4096, date: "2026-12-27T00:00:00+00:00")), publicKey));
        Reject(() => UpdateManifest.ParseDriveSource(Encoding.UTF8.GetBytes(
            """{"folder_id":"fixture-folder-id","api_key":"synthetic-public-api-key","oauth_token":"forbidden"}""")));
        TestAssert.Equal(Source.FolderId, UpdateManifest.ParseDriveSource(Encoding.UTF8.GetBytes(
            """{"folder_id":"fixture-folder-id","api_key":"synthetic-public-api-key","resource_key":"parent-resource"}""")).FolderId);

        var github = GitHubPackage(4096, Hash);
        TestAssert.True(UpdateManifest.CanUseMirror(verified, Commit, github));
        TestAssert.False(UpdateManifest.CanUseMirror(verified with { CommitCount = Commit - 1 }, Commit, github));
        TestAssert.False(UpdateManifest.CanUseMirror(verified with { Sha256 = new string('c', 64) }, Commit, github));
        TestAssert.True(UpdateManifest.CanUseMirror(verified with { CommitCount = Commit + 1 }, Commit, github));
        TestAssert.True(UpdateManifest.FromGitHub(new GitHubAssetDto
        {
            Name = "LMP-Release-latest.zip", Size = 4096,
            BrowserDownloadUrl = "https://github.com/owner/project/releases/download/dev/LMP-Release-latest.zip"
        }, Commit, Version, "owner/project", "dev") == null, "An unsigned legacy asset must not auto-install");
        TestAssert.True(UpdateManifest.FromGitHub(new GitHubAssetDto
        {
            Name = "other.zip", Size = 4096, Digest = "sha256:" + Hash,
            BrowserDownloadUrl = "https://github.com/owner/project/releases/download/dev/other.zip"
        }, Commit, Version, "owner/project", "dev") == null);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Updates: GitHub rate-limit cooldown and fixed-origin signed Drive read", Group = TestGroups.Network)]
    public static async Task TestDriveFallbackTransportAsync()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var signed = Envelope(key, Payload(Commit, Hash, 4096));
        int githubCalls = 0, driveCalls = 0, redirects = 0;
        using var handler = new FakeHandler((request, _) =>
        {
            var uri = request.RequestUri!;
            if (uri.Host == "api.github.com")
            {
                githubCalls++;
                var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(2));
                return Task.FromResult(limited);
            }
            if (uri.Host == "www.googleapis.com")
            {
                driveCalls++;
                TestAssert.True(uri.Query.Contains("key=synthetic-public-api-key", StringComparison.Ordinal));
                TestAssert.Null(request.Headers.Authorization);
                TestAssert.False(request.Headers.Contains("Cookie"));
                var resource = request.Headers.GetValues("X-Goog-Drive-Resource-Keys").Single();
                if (uri.AbsolutePath == "/drive/v3/files")
                {
                    TestAssert.Equal("fixture-folder-id/parent-resource", resource);
                    return Task.FromResult(Response(Encoding.UTF8.GetBytes(
                        """{"files":[{"id":"fixture-manifest-id","name":"latest.signed.json","resourceKey":"manifest-key"}]}""")));
                }
                TestAssert.Equal("/drive/v3/files/fixture-manifest-id", uri.AbsolutePath);
                TestAssert.True(resource.Contains("fixture-manifest-id/manifest-key", StringComparison.Ordinal));
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://drive.usercontent.google.com/download?ticket=fixture");
                return Task.FromResult(redirect);
            }
            TestAssert.Equal("drive.usercontent.google.com", uri.Host);
            TestAssert.False(request.Headers.Contains("X-Goog-Drive-Resource-Keys"));
            TestAssert.False(uri.Query.Contains("key=", StringComparison.Ordinal));
            redirects++;
            return Task.FromResult(Response(signed));
        });
        using var http = new HttpClient(handler);
        var feed = new UpdateFeedClient(() => http, Source, key.ExportSubjectPublicKeyInfo());
        await RejectAsync(() => feed.ReadGitHubReleasesAsync("owner/project", default)).ConfigureAwait(false);
        await RejectAsync(() => feed.ReadGitHubReleasesAsync("owner/project", default)).ConfigureAwait(false);
        TestAssert.Equal(1, githubCalls, "Rate limited route must not be retried immediately.");
        var mirror = await feed.ReadDriveLatestAsync(default).ConfigureAwait(false);
        TestAssert.Equal(Commit, mirror.CommitCount);
        TestAssert.Equal(2, driveCalls);
        TestAssert.Equal(1, redirects);
        var now = DateTimeOffset.UtcNow;
        using var limited = new HttpResponseMessage(HttpStatusCode.Forbidden);
        limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
        TestAssert.Equal(TimeSpan.FromSeconds(120), UpdateFeedClient.RetryDelay(limited, now));
        limited.Headers.TryAddWithoutValidation("X-RateLimit-Reset", now.AddMinutes(10).ToUnixTimeSeconds().ToString());
        TestAssert.True(UpdateFeedClient.RetryDelay(limited, now) >= TimeSpan.FromMinutes(9));
        Reject(() => UpdateFeedClient.ParseDriveListing(Encoding.UTF8.GetBytes(
            """{"nextPageToken":"next","files":[{"id":"fixture-manifest-id","name":"latest.signed.json"}]}""")));
        Reject(() => UpdateFeedClient.ParseDriveListing(Encoding.UTF8.GetBytes(
            """{"files":[{"id":"fixture-manifest-id","name":"latest.signed.json"},{"id":"fixture-another-id","name":"latest.signed.json"}]}""")));
    }

    [TestMethod(TestCategory.Unit, "Updates: caller cancellation is not a timeout and unsafe redirects never leave the approved hosts", Group = TestGroups.Network)]
    public static async Task TestUpdateCancellationAndRedirectAsync()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var transport = new FakeHandler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }
            return Response("[]"u8.ToArray());
        });
        using var client = new HttpClient(transport);
        var feed = new UpdateFeedClient(() => client, Source, key.ExportSubjectPublicKeyInfo());
        using var cancel = new CancellationTokenSource();
        var pending = feed.ReadGitHubReleasesAsync("owner/project", cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        cancel.Cancel();
        bool cancelled = false;
        try { await pending.ConfigureAwait(false); }
        catch (OperationCanceledException) { cancelled = true; }
        TestAssert.True(cancelled);
        await feed.ReadGitHubReleasesAsync("owner/project", default).ConfigureAwait(false);
        TestAssert.Equal(2, calls, "Caller cancellation must not poison route cooldown.");

        int redirects = 0;
        using var badRedirect = new FakeHandler((_, _) =>
        {
            redirects++;
            var moved = new HttpResponseMessage(HttpStatusCode.Found);
            moved.Headers.Location = new Uri("https://offline.invalid/private?key=synthetic-secret");
            return Task.FromResult(moved);
        });
        using var redirectClient = new HttpClient(badRedirect);
        var rejecting = new UpdateFeedClient(() => redirectClient, Source, key.ExportSubjectPublicKeyInfo());
        await RejectAsync(() => rejecting.ReadDriveLatestAsync(default)).ConfigureAwait(false);
        TestAssert.Equal(1, redirects, "Untrusted redirect must not be sent.");
        TestAssert.False(UpdateFeedClient.IsAllowedDestination(UpdateSource.GitHub, new Uri("http://github.com"), false));
        TestAssert.True(UpdateFeedClient.IsAllowedDestination(UpdateSource.GitHub, new Uri("https://release-assets.githubusercontent.com/file"), false));

        using var failed = new FakeHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new TaskCanceledException("synthetic-secret")));
        using var failedClient = new HttpClient(failed);
        var timeoutFeed = new UpdateFeedClient(() => failedClient, Source, key.ExportSubjectPublicKeyInfo());
        bool timedOut = false;
        try { await timeoutFeed.ReadGitHubReleasesAsync("owner/project", default).ConfigureAwait(false); }
        catch (UpdateFeedException ex)
        {
            timedOut = ex.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase);
            TestAssert.False(ex.Message.Contains("synthetic-secret", StringComparison.Ordinal));
        }
        TestAssert.True(timedOut);
    }

    private static byte[] RuntimeZip(params (string Name, string Data)[] extras)
    {
        return Zip([.. RuntimeEntries(), .. extras]);
    }

    private static (string Name, string Data)[] RuntimeEntries() =>
        [
            ("LMP.exe", "synthetic-body"),
            ("quickjs_bridge.dll", "qjs"),
            ("opus.dll", "opus"),
            ("av_libglesv2.dll", "gles"),
            ("e_sqlite3.dll", "sqlite"),
            ("libHarfBuzzSharp.dll", "hb"),
            ("libSkiaSharp.dll", "skia")
        ];

    [TestMethod(TestCategory.Unit, "Updates: verified staging rejects partial, oversized, tampered and unsigned restart packages", Group = TestGroups.Storage)]
    public static async Task TestStagingAndRestartAsync()
    {
        string directory = TempDirectory();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] publicKey = key.ExportSubjectPublicKeyInfo();
        byte[] zip = RuntimeZip(("data/config.txt", "fixture"));
        string sha = Convert.ToHexStringLower(SHA256.HashData(zip));
        var github = GitHubPackage(zip.Length, sha);
        try
        {
            string payload = UpdateStaging.PayloadPath(directory);
            // Old code treated this exact >1 MiB incomplete download as ready.
            File.WriteAllBytes(payload, new byte[1024 * 1024 + 8]);
            Reject(() => UpdateStaging.OpenVerified(directory, publicKey, Commit - 1).Dispose());

            using (var shortResponse = Response(zip[..^1], zip.Length))
                await RejectAsync(async () => { using var part = await UpdateStaging.StageAsync(directory, github, shortResponse, null, default); }).ConfigureAwait(false);
            using (var largeResponse = Response([.. zip, 1], zip.Length))
                await RejectAsync(async () => { using var part = await UpdateStaging.StageAsync(directory, github, largeResponse, null, default); }).ConfigureAwait(false);
            var damaged = zip.ToArray();
            damaged[0] ^= 0x11;
            using (var corruptResponse = Response(damaged, zip.Length))
                await RejectAsync(async () => { using var part = await UpdateStaging.StageAsync(directory, github, corruptResponse, null, default); }).ConfigureAwait(false);
            TestAssert.Equal(1024L * 1024 + 8, new FileInfo(payload).Length);
            TestAssert.False(File.Exists(UpdateStaging.MarkerPath(directory)));

            using (var response = Response(zip))
            using (var part = await UpdateStaging.StageAsync(directory, github, response, null, default).ConfigureAwait(false))
                part.Promote(directory);

            // Unsigned local markers are never sufficient after restarting. Only fresh trusted
            // GitHub metadata matching this exact archive can authorize installation.
            Reject(() => UpdateStaging.OpenVerified(directory, publicKey, Commit - 1).Dispose());
            using (var reopened = UpdateStaging.OpenVerified(directory, publicKey, Commit - 1, github))
                TestAssert.Equal(Commit, reopened.Package.CommitCount);
            Reject(() => UpdateStaging.OpenVerified(directory, publicKey, Commit, github).Dispose());
            Reject(() => UpdateStaging.OpenVerified(directory, publicKey, Commit - 1, github with { Sha256 = Hash }).Dispose());

            // A signed Drive package can be restored offline without trusting local provenance flags.
            var mirror = UpdateManifest.ReadSigned(Envelope(key, Payload(Commit, sha, zip.Length)), publicKey);
            using (var response = Response(zip))
            using (var part = await UpdateStaging.StageAsync(directory, mirror, response, null, default).ConfigureAwait(false))
                part.Promote(directory);
            using (var reopened = UpdateStaging.OpenVerified(directory, publicKey, Commit - 1))
                TestAssert.Equal(UpdateSource.Drive, reopened.Package.Source);

            // Changing the provenance to github does not make an unsigned marker admissible.
            using (var marker = File.Create(UpdateStaging.MarkerPath(directory)))
                UpdateStaging.WriteMarker(marker, github);
            Reject(() => UpdateStaging.OpenVerified(directory, publicKey, Commit - 1).Dispose());

            using (var marker = File.Create(UpdateStaging.MarkerPath(directory)))
                UpdateStaging.WriteMarker(marker, mirror with { Sha256 = Hash });
            Reject(() => UpdateStaging.OpenVerified(directory, publicKey, Commit - 1).Dispose());
            using (var marker = File.Create(UpdateStaging.MarkerPath(directory)))
                UpdateStaging.WriteMarker(marker, mirror);
            File.WriteAllBytes(payload, damaged);
            Reject(() => UpdateStaging.OpenVerified(directory, publicKey, Commit - 1).Dispose());
            TestAssert.Equal(0, Directory.GetFiles(directory, "*.part").Length);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [TestMethod(TestCategory.Unit, "Updates: unsafe ZIP layout is rejected before extraction", Group = TestGroups.Storage)]
    public static Task TestUnsafeZipAsync()
    {
        const string unsafePath = "Unsafe update archive path.";
        const string missingRuntime = "Update archive is missing required runtime file: ";
        RejectLayout(RuntimeZip(("../outside", "bad")), unsafePath);
        RejectLayout(RuntimeZip(("C:/outside", "bad")), unsafePath);
        RejectLayout(RuntimeZip(("CON.txt", "bad")), "Reserved update archive path.");
        RejectLayout(RuntimeZip(("file:stream", "bad")), unsafePath);
        RejectLayout(RuntimeZip(("LMP.exe.", "bad")), unsafePath);
        RejectLayout(RuntimeZip(("lmp.EXE", "duplicate")), "Duplicate or linked entry in update archive.");
        RejectLayout(RuntimeZip(("one", "file"), ("one/two", "conflict")), "Conflicting update archive paths.");

        // One independent defect per otherwise complete runtime package.
        var missingExe = RuntimeEntries().Where(e => e.Name != "LMP.exe").ToArray();
        RejectLayout(Zip([.. missingExe, ("other.exe", "fixture")]), missingRuntime + "LMP.exe");
        var missingDll = RuntimeEntries().Where(e => e.Name != "opus.dll").ToArray();
        RejectLayout(Zip(missingDll), missingRuntime + "opus.dll");
        RejectLayout(Zip([.. missingDll, ("opus.dll", "")]), missingRuntime + "opus.dll");
        var misplacedDll = RuntimeEntries().Where(e => e.Name != "quickjs_bridge.dll").ToArray();
        RejectLayout(Zip([.. misplacedDll, ("sub/quickjs_bridge.dll", "qjs")]), missingRuntime + "quickjs_bridge.dll");
        using var valid = new MemoryStream(RuntimeZip(("sub/file.txt", "data")));
        UpdateStaging.ValidateZip(valid);
        return Task.CompletedTask;
    }

    private static void RejectLayout(byte[] zip, string expectedMessage)
    {
        using var stream = new MemoryStream(zip);
        try
        {
            UpdateStaging.ValidateZip(stream);
        }
        catch (InvalidDataException ex)
        {
            TestAssert.Equal(expectedMessage, ex.Message);
            return;
        }
        TestAssert.True(false, $"ZIP guard did not reject: {expectedMessage}");
    }

    [TestMethod(TestCategory.Unit, "Updates: failed move or launch rolls back existing and newly added files", Group = TestGroups.Storage)]
    public static Task TestInstallRollbackAsync()
    {
        foreach (bool failMove in new[] { true, false })
        {
            string root = TempDirectory();
            try
            {
                string app = Path.Combine(root, "app");
                string staging = Path.Combine(app, ".fixture-stage");
                string cache = Path.Combine(root, "cache");
                Directory.CreateDirectory(staging);
                Directory.CreateDirectory(cache);
                File.WriteAllText(Path.Combine(app, "LMP.exe"), "old");
                File.WriteAllText(Path.Combine(app, "unrelated.old"), "user");
                File.WriteAllText(Path.Combine(staging, "LMP.exe"), "new");
                File.WriteAllText(Path.Combine(staging, "fresh.dll"), "added");
                Directory.CreateDirectory(Path.Combine(staging, "sub"));
                File.WriteAllText(Path.Combine(staging, "sub", "added.txt"), "added");

                bool launched = false;
                Reject(() => UpdateInstaller.InstallExtracted(staging, app, cache, Commit, () =>
                {
                    launched = true;
                    throw new IOException("Synthetic launch failure.");
                }, (from, to) =>
                {
                    if (failMove && from == Path.Combine(staging, "fresh.dll"))
                        throw new IOException("Synthetic move failure.");
                    File.Move(from, to);
                }));
                TestAssert.Equal(!failMove, launched);
                TestAssert.Equal("old", File.ReadAllText(Path.Combine(app, "LMP.exe")));
                TestAssert.False(File.Exists(Path.Combine(app, "fresh.dll")));
                TestAssert.False(File.Exists(Path.Combine(app, "sub", "added.txt")));
                TestAssert.Equal("user", File.ReadAllText(Path.Combine(app, "unrelated.old")));
                TestAssert.False(File.Exists(Path.Combine(cache, UpdateInstaller.JournalName)));
                TestAssert.Equal(0, Directory.GetFiles(app, "*.lmp-update-*.old").Length);
            }
            finally { Directory.Delete(root, recursive: true); }
        }
        return Task.CompletedTask;
    }

    private static string TempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "LMP-offline-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static byte[] Zip(params (string Name, string Data)[] entries)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, data) in entries)
            {
                using var output = archive.CreateEntry(name).Open();
                output.Write(Encoding.UTF8.GetBytes(data));
            }
        return memory.ToArray();
    }

    private static UpdatePackage GitHubPackage(long size, string sha) =>
        UpdateManifest.FromGitHub(new GitHubAssetDto
        {
            Name = "LMP-Release-latest.zip", Size = size, Digest = "sha256:" + sha,
            BrowserDownloadUrl = "https://github.com/owner/project/releases/download/dev/LMP-Release-latest.zip"
        }, Commit, Version, "owner/project", "dev") ?? throw new InvalidOperationException("Bad fixture asset");

    private static byte[] Payload(int commit, string sha, long size, string? firstName = null,
        bool duplicate = false, string date = "2026-12-27T00:00:00Z")
    {
        string version = $"{commit}-aaaaaaa";
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schema", 1);
            writer.WriteString("channel", "dev");
            writer.WriteNumber("commit_count", commit);
            writer.WriteString("commit_sha", CommitSha);
            writer.WriteString("version", version);
            writer.WriteString("created_utc", date);
            writer.WriteStartArray("assets");
            Asset(firstName ?? $"LMP-Release-v{version}.zip", "fixture-zip-id");
            Asset(duplicate ? $"LMP-Release-v{version}.zip" : $"LMP-Release-v{version}.7z", "fixture-7z-id");
            writer.WriteEndArray();
            writer.WriteEndObject();

            void Asset(string name, string id)
            {
                writer.WriteStartObject();
                writer.WriteString("name", name);
                writer.WriteNumber("size", size);
                writer.WriteString("sha256", sha);
                writer.WriteString("drive_id", id);
                writer.WriteString("resource_key", "fixture-resource");
                writer.WriteEndObject();
            }
        }
        return output.ToArray();
    }

    private static byte[] Envelope(ECDsa key, byte[] payload, byte[]? payloadToSign = null)
    {
        var signature = key.SignData(payloadToSign ?? payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            writer.WriteBase64String("payload", payload);
            writer.WriteBase64String("signature", signature);
            writer.WriteEndObject();
        }
        return output.ToArray();
    }

    private static HttpResponseMessage Response(byte[] bytes, long? declaredSize = null)
    {
        var content = new ByteArrayContent(bytes);
        if (declaredSize.HasValue) content.Headers.ContentLength = declaredSize;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static void Reject(Action action)
    {
        bool rejected = false;
        try { action(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or FormatException or ArgumentException)
        { rejected = true; }
        TestAssert.True(rejected, "Unsafe update fixture was accepted.");
    }

    private static async Task RejectAsync(Func<Task> action)
    {
        bool rejected = false;
        try { await action().ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or FormatException or ArgumentException)
        { rejected = true; }
        TestAssert.True(rejected, "Unsafe update fixture was accepted.");
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }
}
