using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace LMP.Core.Integrations.Updates;

internal sealed record StagedUpdate(UpdatePackage Package, string PartPath) : IDisposable
{
    internal void Promote(string directory)
    {
        string payload = UpdateStaging.PayloadPath(directory);
        string marker = UpdateStaging.MarkerPath(directory);
        UpdateStaging.RejectReparsePoint(payload);
        UpdateStaging.RejectReparsePoint(marker);
        string tempMarker = Path.Combine(directory, $"marker-{Guid.NewGuid():N}.part");
        bool markerCreated = false;
        try
        {
            using (var stream = new FileStream(tempMarker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                markerCreated = true;
                UpdateStaging.WriteMarker(stream, Package);
                stream.Flush(flushToDisk: true);
            }
            // Both moves stay on the same volume. A crash between them leaves a
            // mismatched pair that cannot pass the next verification.
            File.Move(PartPath, payload, overwrite: true);
            File.Move(tempMarker, marker, overwrite: true);
        }
        finally { if (markerCreated) UpdateStaging.TryDeleteOwnedFile(tempMarker); }
    }

    public void Dispose() => UpdateStaging.TryDeleteOwnedFile(PartPath);
}

internal sealed record VerifiedLocalUpdate(UpdatePackage Package, FileStream Archive) : IDisposable
{
    public void Dispose() => Archive.Dispose();
}

/// <summary>One download/verification path for both update sources.</summary>
internal static class UpdateStaging
{
    internal const int MarkerLimit = 256 * 1024;
    internal const long MaxExpandedSize = 2L * 1024 * 1024 * 1024;
    private const int MaxEntries = 2048;

    // Must match REQUIRED_RUNTIME_FILES in Tools/publish_dev.py.
    internal static readonly string[] RequiredRuntimeFiles =
    [
        "LMP.exe",
        "quickjs_bridge.dll",
        "opus.dll",
        "av_libglesv2.dll",
        "e_sqlite3.dll",
        "libHarfBuzzSharp.dll",
        "libSkiaSharp.dll"
    ];

    internal static string PayloadPath(string directory) => Path.Combine(directory, "update_payload.zip");
    internal static string MarkerPath(string directory) => Path.Combine(directory, "update_payload.verified.json");

    internal static async Task<StagedUpdate> StageAsync(string directory, UpdatePackage package,
        HttpResponseMessage response, IProgress<double>? progress, CancellationToken ct)
    {
        if (!UpdateManifest.IsValidSize(package.Size) || !UpdateManifest.IsLowerHex(package.Sha256, 64)
            || (response.Content.Headers.ContentLength is { } length && length != package.Size))
            throw new InvalidDataException("Update download size does not match verified metadata.");

        Directory.CreateDirectory(directory);
        RejectReparsePoint(directory);
        string part = Path.Combine(directory, $"update-{Guid.NewGuid():N}.part");
        bool completed = false;
        bool partCreated = false;
        try
        {
            await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 81920, useAsync: true))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                partCreated = true;
                byte[] buffer = new byte[81920];
                long total = 0;
                int read;
                while (true)
                {
                    idle.CancelAfter(UpdateFeedClient.IdleTimeout);
                    read = await input.ReadAsync(buffer.AsMemory(), idle.Token).ConfigureAwait(false);
                    idle.CancelAfter(Timeout.InfiniteTimeSpan);
                    if (read == 0) break;
                    total += read;
                    if (total > package.Size) throw new InvalidDataException("Update exceeds declared size.");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    progress?.Report(total * 100.0 / package.Size);
                }
                if (total != package.Size || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(),
                        Convert.FromHexString(package.Sha256)))
                    throw new InvalidDataException("Update content failed size or SHA-256 verification.");
                await output.FlushAsync(ct).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }

            ct.ThrowIfCancellationRequested();
            using (var stream = File.OpenRead(part))
                ValidateZip(stream);
            completed = true;
            return new StagedUpdate(package, part);
        }
        finally
        {
            if (partCreated && !completed) TryDeleteOwnedFile(part);
        }
    }

    internal static VerifiedLocalUpdate OpenVerified(string directory, byte[] publicKey, int installedCommit,
        UpdatePackage? trustedGitHub = null)
    {
        RejectReparsePoint(directory);
        string payload = PayloadPath(directory);
        string marker = MarkerPath(directory);
        RejectReparsePoint(payload);
        RejectReparsePoint(marker);
        var package = ReadMarker(marker, publicKey);
        if (package.Source == UpdateSource.GitHub)
        {
            // A local, unsigned marker is not authority: it can only identify bytes
            // confirmed by an exact trusted HTTPS GitHub candidate in this process.
            if (trustedGitHub is not { Source: UpdateSource.GitHub } || package.Name != trustedGitHub.Name
                || !UpdateManifest.SameContent(package, trustedGitHub))
                throw new InvalidDataException("A fresh GitHub metadata check is required for this stored update.");
            package = trustedGitHub;
        }
        if (package.CommitCount <= installedCommit)
            throw new InvalidDataException("Downloaded update is not newer than the running build.");

        var stream = new FileStream(payload, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (stream.Length != package.Size || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(stream),
                    Convert.FromHexString(package.Sha256)))
                throw new InvalidDataException("Stored update failed size or SHA-256 verification.");
            stream.Position = 0;
            ValidateZip(stream);
            stream.Position = 0;
            return new VerifiedLocalUpdate(package, stream);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static void WriteMarker(Stream stream, UpdatePackage package)
    {
        using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartObject();
        writer.WriteNumber("schema", 1);
        writer.WriteString("source", package.Source == UpdateSource.Drive ? "drive" : "github");
        writer.WriteString("name", package.Name);
        writer.WriteNumber("size", package.Size);
        writer.WriteString("sha256", package.Sha256);
        writer.WriteNumber("commit_count", package.CommitCount);
        writer.WriteString("version", package.Version);
        if (package.SignedEnvelope != null) writer.WriteString("signed_envelope", package.SignedEnvelope);
        writer.WriteEndObject();
    }

    private static UpdatePackage ReadMarker(string path, byte[] publicKey)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > MarkerLimit) throw new InvalidDataException("Invalid update verification marker.");
        byte[] bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        using var doc = JsonDocument.Parse(bytes);
        var obj = doc.RootElement;
        UpdateManifest.RequireFields(obj, ["schema", "source", "name", "size", "sha256", "commit_count", "version"],
            ["signed_envelope"]);
        if (obj.GetProperty("schema").GetInt32() != 1) throw new InvalidDataException("Invalid update marker schema.");
        string source = UpdateManifest.String(obj, "source");
        string name = UpdateManifest.String(obj, "name");
        string digest = UpdateManifest.String(obj, "sha256");
        string version = UpdateManifest.String(obj, "version");
        int commit = obj.GetProperty("commit_count").GetInt32();
        long size = obj.GetProperty("size").GetInt64();
        string? signed = UpdateManifest.OptionalString(obj, "signed_envelope");
        if (commit <= 0 || !UpdateManifest.IsValidSize(size) || !UpdateManifest.IsLowerHex(digest, 64)
            || !UpdateManifest.IsGitHubZipName(name, commit) || version.Length > 256)
            throw new InvalidDataException("Invalid update verification marker.");
        if (source == "drive" && signed != null)
        {
            var trusted = UpdateManifest.ReadSigned(Convert.FromBase64String(signed), publicKey);
            if (trusted.Name != name || trusted.CommitCount != commit || trusted.Size != size
                || trusted.Sha256 != digest || trusted.Version != version)
                throw new InvalidDataException("Stored Drive update does not match its signed manifest.");
            return trusted;
        }
        if (source == "github" && signed == null)
            return new UpdatePackage(UpdateSource.GitHub, name, size, digest, commit, version);
        throw new InvalidDataException("Missing or invalid update provenance.");
    }

    internal static void ValidateZip(Stream stream)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count is < 1 or > MaxEntries) throw new InvalidDataException("Invalid update ZIP entry count.");

        var explicitEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nonEmptyRootFiles = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            string name = entry.FullName;
            bool folder = name.EndsWith('/');
            if (folder) name = name[..^1];
            ValidateRelativePath(name);
            if (!explicitEntries.Add(name) || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0
                || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidDataException("Duplicate or linked entry in update archive.");

            for (int i = name.LastIndexOf('/'); i >= 0; i = name.LastIndexOf('/', i - 1))
            {
                string parent = name[..i];
                if (files.Contains(parent)) throw new InvalidDataException("Conflicting update archive paths.");
                directories.Add(parent);
            }

            if (folder)
            {
                if (files.Contains(name) || entry.Length != 0)
                    throw new InvalidDataException("Conflicting update directory entry.");
                directories.Add(name);
            }
            else
            {
                if (directories.Contains(name) || entry.Length < 0 || entry.Length > MaxExpandedSize - total)
                    throw new InvalidDataException("Update archive exceeds safe expansion limits.");
                total += entry.Length;
                files.Add(name);
                if (entry.Length > 0 && !name.Contains('/'))
                    nonEmptyRootFiles.Add(name);
            }
        }
        foreach (string required in RequiredRuntimeFiles)
        {
            if (!nonEmptyRootFiles.Contains(required))
                throw new InvalidDataException($"Update archive is missing required runtime file: {required}");
        }
    }

    internal static void ValidateRelativePath(string name)
    {
        if (name.Length is < 1 or > 240 || name.Contains('\\') || name.Contains(':'))
            throw new InvalidDataException("Unsafe update archive path.");
        foreach (string segment in name.Split('/'))
        {
            if (segment.Length is < 1 or > 255 || segment is "." or ".." || segment.EndsWith('.') || segment.EndsWith(' '))
                throw new InvalidDataException("Unsafe update archive path.");
            foreach (char c in segment)
                if (char.IsControl(c) || c is '"' or '<' or '>' or '|' or '?' or '*')
                    throw new InvalidDataException("Unsafe update archive path.");
            string stem = segment.Split('.')[0].TrimEnd(' ', '.').ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
                || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                    && (stem[3] is >= '1' and <= '9' or '\u00b9' or '\u00b2' or '\u00b3')))
                throw new InvalidDataException("Reserved update archive path.");
        }
    }

    internal static string SafeTarget(string root, string relative)
    {
        ValidateRelativePath(relative);
        string basePath = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        RejectReparsePoint(root);
        string current = basePath.TrimEnd(Path.DirectorySeparatorChar);
        foreach (string part in relative.Split('/'))
        {
            current = Path.Combine(current, part);
            RejectReparsePoint(current);
        }
        string full = Path.GetFullPath(current);
        if (!full.StartsWith(basePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Update path escapes its destination.");
        return full;
    }

    internal static void RejectReparsePoint(string path)
    {
        // File.Exists/Directory.Exists can hide a dangling symbolic link.
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Linked update paths are not permitted.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    internal static void TryDeleteOwnedFile(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
