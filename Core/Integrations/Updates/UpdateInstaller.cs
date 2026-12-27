using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LMP.Core.Integrations.Updates;

/// <summary>Local in-place file swap with rollback. This is not a crash-proof filesystem transaction.</summary>
internal static class UpdateInstaller
{
    internal const string JournalName = "install-committed.json";
    private const string BackupPrefix = ".lmp-update-";
    private sealed class Change(string target, string? backup)
    {
        internal readonly string Target = target;
        internal readonly string? Backup = backup;
        internal bool BackedUp;
        internal bool Installed;
    }

    internal static string Extract(VerifiedLocalUpdate local, string installRoot)
    {
        // Stage beside the executable, not on a potentially different cache volume.
        UpdateStaging.RejectReparsePoint(installRoot);
        string extracted = Path.Combine(installRoot, $".lmp-update-stage-{Guid.NewGuid():N}");
        if (Directory.Exists(extracted) || File.Exists(extracted))
            throw new InvalidDataException("Update staging path is already occupied.");
        Directory.CreateDirectory(extracted);
        try
        {
            UpdateStaging.RejectReparsePoint(extracted);
            local.Archive.Position = 0;
            UpdateStaging.ValidateZip(local.Archive);
            local.Archive.Position = 0;
            using var archive = new ZipArchive(local.Archive, ZipArchiveMode.Read, leaveOpen: true);
            byte[] buffer = new byte[81920];
            long total = 0;
            foreach (var entry in archive.Entries)
            {
                bool folder = entry.FullName.EndsWith('/');
                string relative = folder ? entry.FullName[..^1] : entry.FullName;
                string target = UpdateStaging.SafeTarget(extracted, relative);
                if (folder)
                {
                    Directory.CreateDirectory(target);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var input = entry.Open();
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                long remaining = entry.Length;
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (read > remaining || read > UpdateStaging.MaxExpandedSize - total)
                        throw new InvalidDataException("Expanded update entry exceeds declared size.");
                    remaining -= read;
                    total += read;
                    output.Write(buffer, 0, read);
                }
                if (remaining != 0) throw new InvalidDataException("Expanded update entry is incomplete.");
            }
            return extracted;
        }
        catch
        {
            TryRemoveExtraction(extracted);
            throw;
        }
    }

    internal static void TryRemoveExtraction(string path)
    {
        try
        {
            UpdateStaging.RejectReparsePoint(path);
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Log.Warn("[UpdateService] Could not remove this update's temporary extraction directory.");
        }
    }

    /// <summary>Preflight every target before the first move; rollback both replaced and newly created files.</summary>
    internal static void InstallExtracted(string extracted, string baseDir, string updateDir, int commit,
        Action launch, Action<string, string>? move = null)
    {
        move ??= static (from, to) => File.Move(from, to);
        UpdateStaging.RejectReparsePoint(extracted);
        UpdateStaging.RejectReparsePoint(updateDir);
        UpdateStaging.RejectReparsePoint(baseDir);
        string journal = Path.Combine(updateDir, JournalName);
        UpdateStaging.RejectReparsePoint(journal);
        if (File.Exists(journal) || Directory.Exists(journal))
            throw new InvalidDataException("A previous update cleanup is incomplete.");

        string transaction = Guid.NewGuid().ToString("N");
        string suffix = BackupPrefix + transaction + ".old";
        var entries = new List<(string Source, Change Change)>();
        foreach (string file in Directory.EnumerateFiles(extracted, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(extracted, file).Replace(Path.DirectorySeparatorChar, '/');
            string source = UpdateStaging.SafeTarget(extracted, relative);
            string target = UpdateStaging.SafeTarget(baseDir, relative);
            if (Directory.Exists(target)) throw new InvalidDataException("An installed directory conflicts with the update.");

            string? backup = File.Exists(target) ? target + suffix : null;
            if (backup != null)
            {
                UpdateStaging.RejectReparsePoint(backup);
                if (File.Exists(backup) || Directory.Exists(backup))
                    throw new InvalidDataException("Update backup path is already occupied.");
            }
            // Also reject a file occupying any target's would-be parent directory.
            string? parent = Path.GetDirectoryName(target);
            while (parent != null && !Directory.Exists(parent))
            {
                if (File.Exists(parent)) throw new InvalidDataException("An installed file conflicts with the update layout.");
                parent = Path.GetDirectoryName(parent);
            }
            entries.Add((source, new Change(target, backup)));
        }

        if (entries.Count == 0) throw new InvalidDataException("No files to install.");
        var moved = new List<Change>();
        var newDirectories = new List<string>();
        string preparedJournal = Path.Combine(updateDir, $"install-{transaction}.part");
        try
        {
            foreach (var (source, change) in entries)
            {
                EnsureDirectory(Path.GetDirectoryName(change.Target)!, newDirectories);
                moved.Add(change);
                if (change.Backup != null)
                {
                    move(change.Target, change.Backup);
                    change.BackedUp = true;
                }
                move(source, change.Target);
                change.Installed = true;
            }

            // Prepare the cleanup data before launch. Only activate it after launch
            // succeeds; a failed launch/rollback must never authorize backup deletion.
            WriteJournal(preparedJournal, commit, transaction, moved, baseDir);
            launch();
            try { File.Move(preparedJournal, journal); }
            catch (Exception)
            {
                // A new process already owns the installation; preserve backups.
                Log.Warn("[UpdateService] Update launched, but backup cleanup journal could not be activated.");
            }
        }
        catch
        {
            UpdateStaging.TryDeleteOwnedFile(preparedJournal);
            bool restored = true;
            for (int i = moved.Count - 1; i >= 0; i--)
            {
                var change = moved[i];
                try
                {
                    if (change.Installed) File.Delete(change.Target);
                    if (change.BackedUp) move(change.Backup!, change.Target);
                }
                catch (Exception)
                {
                    restored = false;
                    Log.Error("[UpdateService] A file could not be rolled back; its backup was retained.");
                }
            }
            for (int i = newDirectories.Count - 1; i >= 0; i--)
            {
                try { Directory.Delete(newDirectories[i], recursive: false); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            throw new IOException(restored ? "Update could not be installed; previous files restored."
                : "Update installation failed and rollback was incomplete. Update backups were retained.");
        }
    }

    private static void EnsureDirectory(string directory, List<string> created)
    {
        if (Directory.Exists(directory)) return;
        var parent = Path.GetDirectoryName(directory);
        if (parent != null) EnsureDirectory(parent, created);
        Directory.CreateDirectory(directory);
        created.Add(directory);
    }

    private static void WriteJournal(string path, int commit, string transaction, List<Change> moved, string baseDir)
    {
        string temp = path + $".{Guid.NewGuid():N}.part";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = new Utf8JsonWriter(stream))
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("schema", 1);
                    writer.WriteNumber("commit_count", commit);
                    writer.WriteString("transaction", transaction);
                    writer.WriteString("install_root", RootIdentity(baseDir));
                    writer.WriteStartArray("backups");
                    foreach (var change in moved)
                        if (change.BackedUp)
                            writer.WriteStringValue(Path.GetRelativePath(baseDir, change.Backup!)
                                .Replace(Path.DirectorySeparatorChar, '/'));
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path);
        }
        finally { UpdateStaging.TryDeleteOwnedFile(temp); }
    }

    private static string RootIdentity(string root)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (OperatingSystem.IsWindows()) path = path.ToUpperInvariant();
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
    }

    /// <summary>After the new build starts, delete only backups explicitly owned by one committed install.</summary>
    internal static void CleanupCommittedBackups(string baseDir, string updateDir, int installedCommit)
    {
        string path = Path.Combine(updateDir, JournalName);
        if (!File.Exists(path)) return;
        try
        {
            UpdateStaging.RejectReparsePoint(updateDir);
            UpdateStaging.RejectReparsePoint(path);
            byte[] data;
            using (var stream = File.OpenRead(path))
            {
                if (stream.Length is <= 0 or > 1024 * 1024) return;
                data = new byte[(int)stream.Length];
                stream.ReadExactly(data);
            }
            using var doc = JsonDocument.Parse(data);
            var obj = doc.RootElement;
            UpdateManifest.RequireFields(obj, ["schema", "commit_count", "transaction", "install_root", "backups"]);
            if (UpdateManifest.String(obj, "install_root") != RootIdentity(baseDir)) return;
            int commit = obj.GetProperty("commit_count").GetInt32();
            if (obj.GetProperty("schema").GetInt32() != 1 || commit <= 0 || commit != installedCommit) return;
            string transaction = UpdateManifest.String(obj, "transaction");
            if (!UpdateManifest.IsLowerHex(transaction, 32)) return;
            string suffix = BackupPrefix + transaction + ".old";
            var backups = obj.GetProperty("backups");
            if (backups.ValueKind != JsonValueKind.Array || backups.GetArrayLength() > 2048) return;
            var files = new List<string>();
            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var value in backups.EnumerateArray())
            {
                string? relative = value.GetString();
                if (relative == null || !relative.EndsWith(suffix, StringComparison.Ordinal) || !unique.Add(relative))
                    return;
                files.Add(UpdateStaging.SafeTarget(baseDir, relative));
            }

            bool complete = true;
            foreach (var file in files)
            {
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    try { File.Delete(file); break; }
                    catch (IOException) when (attempt < 3) { Thread.Sleep(100 * (attempt + 1)); }
                    catch (IOException) { complete = false; break; }
                    catch (UnauthorizedAccessException) { complete = false; break; }
                }
            }

            if (complete) UpdateStaging.TryDeleteOwnedFile(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException
            or InvalidOperationException or ArgumentException or FormatException)
        {
            Log.Warn("[UpdateService] Previous update cleanup could not be verified; existing files were preserved.");
        }
    }
}
