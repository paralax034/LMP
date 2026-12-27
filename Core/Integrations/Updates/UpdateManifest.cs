using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LMP.Core.Integrations.Updates;

internal enum UpdateSource { GitHub, Drive }

/// <summary>Immutable identity of a trusted candidate; URLs and credentials never enter the sidecar.</summary>
internal sealed record UpdatePackage(
    UpdateSource Source, string Name, long Size, string Sha256, int CommitCount, string Version,
    Uri? GitHubUri = null, string? DriveId = null, string? ResourceKey = null, string? SignedEnvelope = null)
{
    internal GitHubAssetDto ToDisplayAsset() => new()
    {
        Name = Name, Size = Size, Digest = "sha256:" + Sha256,
        BrowserDownloadUrl = GitHubUri?.AbsoluteUri ?? string.Empty,
    };
}

internal sealed record DriveUpdateSource(string FolderId, string ApiKey, string? ResourceKey);

internal static class UpdateManifest
{
    internal const int ManifestLimit = 96 * 1024;
    internal const int PayloadLimit = 48 * 1024;
    internal const long MaxArchiveSize = 512L * 1024 * 1024;
    private const string KeyResource = "LMP.DriveUpdatePublicKey.spki";
    private const string ConfigResource = "LMP.DriveUpdateSource.json";

    internal static byte[] ReadPublicKey()
    {
        using var stream = typeof(UpdateManifest).Assembly.GetManifestResourceStream(KeyResource)
            ?? throw new InvalidDataException("Update signing key is not configured.");
        using var reader = new StreamReader(stream, Encoding.ASCII);
        return Convert.FromBase64String(reader.ReadToEnd().Trim());
    }

    internal static DriveUpdateSource? LoadDriveSource()
    {
        try
        {
            using var stream = typeof(UpdateManifest).Assembly.GetManifestResourceStream(ConfigResource);
            if (stream == null) return null;
            if (stream.Length is <= 0 or > 8192) throw new InvalidDataException();
            byte[] data = new byte[(int)stream.Length];
            stream.ReadExactly(data);
            return ParseDriveSource(data);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException or InvalidOperationException)
        {
            Log.Warn("[UpdateService] Public Drive update source is not configured correctly; mirror disabled.");
            return null;
        }
    }

    internal static DriveUpdateSource ParseDriveSource(ReadOnlyMemory<byte> data)
    {
        using var doc = JsonDocument.Parse(data);
        var obj = doc.RootElement;
        RequireFields(obj, ["folder_id", "api_key"], ["resource_key"]);
        string folder = String(obj, "folder_id");
        string key = String(obj, "api_key");
        string? resource = OptionalString(obj, "resource_key");
        if (!IsDriveId(folder) || !IsId(key) || key.Length < 16 || (resource != null && !IsId(resource)))
            throw new InvalidDataException("Invalid public Drive source configuration.");
        return new DriveUpdateSource(folder, key, resource);
    }

    internal static UpdatePackage ReadSigned(ReadOnlyMemory<byte> envelope, byte[] publicKey)
    {
        try
        {
            if (envelope.Length is <= 0 or > ManifestLimit) throw new InvalidDataException();
            using var outer = JsonDocument.Parse(envelope);
            RequireFields(outer.RootElement, ["payload", "signature"]);
            byte[] payload = Convert.FromBase64String(String(outer.RootElement, "payload"));
            byte[] signature = Convert.FromBase64String(String(outer.RootElement, "signature"));
            if (payload.Length is <= 0 or > PayloadLimit || signature.Length is <= 0 or > 128)
                throw new InvalidDataException();

            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(publicKey, out int consumed);
            if (consumed != publicKey.Length || ecdsa.KeySize != 256
                || !ecdsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                throw new InvalidDataException();

            // Only authenticated UTF-8 bytes are interpreted as release metadata.
            using var doc = JsonDocument.Parse(payload);
            var obj = doc.RootElement;
            RequireFields(obj, ["schema", "channel", "commit_count", "commit_sha", "version", "created_utc", "assets"]);
            if (obj.GetProperty("schema").GetInt32() != 1 || String(obj, "channel") != "dev")
                throw new InvalidDataException();
            int commit = obj.GetProperty("commit_count").GetInt32();
            string sha = String(obj, "commit_sha");
            string version = String(obj, "version");
            if (commit <= 0 || !IsLowerHex(sha, 40) || !MatchesVersion(version, commit, sha)
                || !String(obj, "created_utc").EndsWith('Z')
                || !obj.GetProperty("created_utc").TryGetDateTimeOffset(out var created) || created.Offset != TimeSpan.Zero)
                throw new InvalidDataException();

            var assets = obj.GetProperty("assets");
            if (assets.ValueKind != JsonValueKind.Array || assets.GetArrayLength() != 2)
                throw new InvalidDataException();
            var names = new HashSet<string>(StringComparer.Ordinal);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            UpdatePackage? result = null;
            string zip = $"LMP-Release-v{version}.zip";
            foreach (var asset in assets.EnumerateArray())
            {
                RequireFields(asset, ["name", "size", "sha256", "drive_id"], ["resource_key"]);
                string name = String(asset, "name");
                long size = asset.GetProperty("size").GetInt64();
                string digest = String(asset, "sha256");
                string id = String(asset, "drive_id");
                string? resource = OptionalString(asset, "resource_key");
                if ((name != zip && name != $"LMP-Release-v{version}.7z")
                    || !names.Add(name) || !ids.Add(id) || !IsDriveId(id) || (resource != null && !IsId(resource))
                    || !IsValidSize(size) || !IsLowerHex(digest, 64))
                    throw new InvalidDataException();
                if (name == zip)
                    result = new UpdatePackage(UpdateSource.Drive, name, size, digest, commit, version,
                        DriveId: id, ResourceKey: resource, SignedEnvelope: Convert.ToBase64String(envelope.Span));
            }
            return result ?? throw new InvalidDataException();
        }
        catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException or InvalidOperationException
            or ArgumentException or OverflowException or IOException or InvalidDataException)
        {
            throw new InvalidDataException("Signed Drive update manifest is invalid or untrusted.");
        }
    }

    internal static UpdatePackage? FromGitHub(GitHubAssetDto asset, int commit, string version, string repo, string tag)
    {
        if (commit <= 0 || !IsValidSize(asset.Size) || !IsGitHubZipName(asset.Name, commit)
            || asset.Digest is not { Length: 71 } digest || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            || !IsLowerHex(digest[7..].ToLowerInvariant(), 64)
            || !IsId(tag) || !Uri.TryCreate($"https://github.com/{repo}/releases/download/{tag}/{asset.Name}", UriKind.Absolute, out var expected)
            || !Uri.TryCreate(asset.BrowserDownloadUrl, UriKind.Absolute, out var supplied) || supplied != expected)
            return null;

        return new UpdatePackage(UpdateSource.GitHub, asset.Name, asset.Size, digest[7..].ToLowerInvariant(),
            commit, version, GitHubUri: expected);
    }

    internal static bool IsGitHubZipName(string? name, int commit)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (name == "LMP-Release-latest.zip") return true;
        string prefix = $"LMP-Release-v{commit.ToString(CultureInfo.InvariantCulture)}-";
        return name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(".zip", StringComparison.Ordinal)
            && name.Length > prefix.Length + 4
            && name.Length - prefix.Length - 4 is >= 7 and <= 40
            && IsLowerHex(name[prefix.Length..^4], name.Length - prefix.Length - 4);
    }

    internal static bool SameContent(UpdatePackage left, UpdatePackage right) =>
        left.CommitCount == right.CommitCount && left.Size == right.Size && left.Sha256 == right.Sha256;

    internal static bool CanUseMirror(UpdatePackage mirror, int floor, UpdatePackage? selected = null) =>
        mirror.Source == UpdateSource.Drive && mirror.CommitCount >= floor
        && (selected == null || mirror.CommitCount > selected.CommitCount || SameContent(mirror, selected));

    internal static bool IsValidSize(long size) => size is > 0 and <= MaxArchiveSize;

    internal static bool IsDriveId(string? value) => value is { Length: >= 10 } && IsId(value);

    internal static bool IsId(string? value)
    {
        if (value == null || value.Length is < 1 or > 200) return false;
        foreach (char c in value)
            if (!char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_') return false;
        return true;
    }

    internal static bool IsLowerHex(string value, int length)
    {
        if (value.Length != length) return false;
        foreach (char c in value)
            if (c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) return false;
        return true;
    }

    private static bool MatchesVersion(string version, int commit, string sha)
    {
        string prefix = commit.ToString(CultureInfo.InvariantCulture) + "-";
        if (!version.StartsWith(prefix, StringComparison.Ordinal)) return false;
        string shortSha = version[prefix.Length..];
        return shortSha.Length is >= 7 and <= 40 && sha.StartsWith(shortSha, StringComparison.Ordinal);
    }

    internal static string String(JsonElement obj, string name) =>
        obj.GetProperty(name).GetString() ?? throw new InvalidDataException("Invalid update metadata field.");

    internal static string? OptionalString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetString() ?? throw new InvalidDataException("Invalid optional update metadata field.")
            : null;

    internal static void RequireFields(JsonElement obj, string[] required, string[]? optional = null)
    {
        if (obj.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid update metadata object.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
        {
            if (!seen.Add(property.Name) || (!required.Contains(property.Name) && !(optional?.Contains(property.Name) ?? false)))
                throw new InvalidDataException("Duplicate or unknown update metadata field.");
        }
        if (!required.All(seen.Contains)) throw new InvalidDataException("Incomplete update metadata.");
    }
}
