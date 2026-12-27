using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace LMP.Core.Integrations.Updates;

/// <summary>
/// Result of the update check operation.
/// </summary>
public sealed record UpdateCheckResult(
    bool IsSuccess,
    bool HasUpdate,
    int RemoteCommitCount,
    string VersionName,
    string? ReleaseNotes,
    GitHubAssetDto? Asset,
    string? ErrorMessage)
{
    internal UpdatePackage? Package { get; init; }
}

/// <summary>
/// Service for checking, downloading, and seamlessly applying application updates.
/// All network operations are performed through the centralized <see cref="NetworkManager"/>.
/// </summary>
public sealed partial class UpdateService : IDisposable
{
    [GeneratedRegex(@"\|\s*Commit Number\s*\|\s*`?(\d+)`?", RegexOptions.IgnoreCase)]
    private static partial Regex CommitNumberRegex();

    [GeneratedRegex(@"dev-(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex SnapshotTagRegex();

    private readonly LibraryService _library;
    private readonly NetworkManager _networkManager;
    private readonly Lock _syncLock = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly byte[] _publicKey;
    private readonly UpdateFeedClient _feed;
    private readonly Task _restoreTask;
    private UpdatePackage? _pendingPackage;
    private UpdatePackage? _readyPackage;
    private UpdatePackage? _highestVerifiedPackage;
    private int _highestCandidate;
    private bool _isInstalling;
    private bool _shutdownCancellationFinished;

    private Task<UpdateCheckResult>? _inFlightCheckTask;
    private bool _disposed;

    public event Action? StateChanged;

    public UpdateCheckResult? LastCheckResult { get; private set; }
    public GitHubAssetDto? PendingAsset { get; private set; }
    public int DownloadedCommitCount { get; private set; }

    public bool IsChecking { get; private set; }
    public bool IsDownloading { get; private set; }
    public bool IsUpdateAvailable { get; private set; }
    public bool IsUpdateReadyToInstall { get; private set; }
    public double DownloadProgress { get; private set; }

#if DEBUG
    /// <summary>
    /// Emulated local commit number for debugging updates in Debug builds.
    /// </summary>
    public static int DebugSimulatedCommitCount { get; set; }
#endif

    public UpdateService(LibraryService library, NetworkManager networkManager)
    {
        _library = library;
        _networkManager = networkManager;

        _publicKey = UpdateManifest.ReadPublicKey();
        _feed = new UpdateFeedClient(() => _networkManager.UpdateClient, UpdateManifest.LoadDriveSource(), _publicKey);
        // Verifying an existing archive can read tens of MB; never do that on the UI thread.
        _restoreTask = Task.Run(CheckExistingDownloadedPackage);
        Log.Debug($"[UpdateService] Initialized. Current commit: #{G.Build.CommitCount}");
    }

    private static int InstalledCommit
    {
        get
        {
#if DEBUG
            // An emulated newer version can suppress a test update, but cannot authorize a downgrade.
            return Math.Max(G.Build.CommitCount, DebugSimulatedCommitCount);
#else
            return G.Build.CommitCount;
#endif
        }
    }

    private void CheckExistingDownloadedPackage()
    {
        if (!File.Exists(G.FilePath.UpdatePayloadZip)) return;
        try
        {
            using var local = UpdateStaging.OpenVerified(G.Folder.Update, _publicKey, InstalledCommit);
            lock (_syncLock)
            {
                if (_disposed) return;
                if (!ObservePackage(local.Package)) return;
                _readyPackage = local.Package;
                DownloadedCommitCount = local.Package.CommitCount;
                IsUpdateReadyToInstall = true;
                IsUpdateAvailable = false;
            }
            Log.Info("[UpdateService] Found a verified ready-to-install update.");
            NotifyStateChanged();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or FormatException or ArgumentException or InvalidOperationException)
        {
            // An archive without a matching verification marker is not installable. Do not
            // delete the user's staging directory or their previous package on startup.
            Log.Warn("[UpdateService] Existing update package is unverified or stale; installation disabled.");
        }
    }

    /// <summary>
    /// Fetches GitHub repository metadata (stars, forks, issues) via the centralized network stack.
    /// </summary>
    public async Task<GitHubRepoInfoDto?> GetRepositoryInfoAsync(CancellationToken ct = default)
    {
        try
        {
            string url = $"https://api.github.com/repos/{G.RepoSlug}";
            using var request = CreateGitHubRequest(HttpMethod.Get, url);
            using var response = await _networkManager.UpdateClient.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return await JsonSerializer.DeserializeAsync(
                stream,
                AppJsonContext.Default.GitHubRepoInfoDto,
                ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            Log.Debug("[UpdateService] Repository information is unavailable.");
            return null;
        }
    }

    /// <summary>
    /// Checks for updates via the GitHub Releases API with support for the 'dev' rolling release and snapshots.
    /// Guarantees deduplication of concurrent network requests and an isolated timeout.
    /// </summary>
    public async Task<UpdateCheckResult> CheckForUpdatesAsync(
        bool manual = false,
        bool ignoreCooldown = false,
        CancellationToken ct = default)
    {
        await _restoreTask.WaitAsync(ct).ConfigureAwait(false);
        Task<UpdateCheckResult>? taskToAwait;
        bool isInitiator = false;

        lock (_syncLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsDownloading || _isInstalling)
                return LastCheckResult ?? new UpdateCheckResult(true, false, 0, string.Empty, null, null, null);
            if (_inFlightCheckTask != null)
            {
                Log.Info("[UpdateService] Update check already in progress. Reusing in-flight task.");
                taskToAwait = _inFlightCheckTask;
            }
            else
            {
                var settings = _library.Settings.Updates;
                if (!manual)
                {
                    if (!settings.AutoCheckUpdates)
                    {
                        Log.Debug("[UpdateService] Auto-check is disabled in settings. Skipping.");
                        return LastCheckResult ?? new UpdateCheckResult(true, false, 0, string.Empty, null, null, null);
                    }

                    if (!ignoreCooldown && settings.LastUpdateCheckUtc.HasValue)
                    {
                        var elapsed = DateTime.UtcNow - settings.LastUpdateCheckUtc.Value;
                        if (elapsed < TimeSpan.FromHours(settings.UpdateCheckIntervalHours))
                        {
                            Log.Info($"[UpdateService] Update check skipped by cooldown: {elapsed.TotalHours:F1}h elapsed < {settings.UpdateCheckIntervalHours}h interval.");
                            return LastCheckResult ?? new UpdateCheckResult(true, false, 0, string.Empty, null, null, null);
                        }
                    }
                }

                IsChecking = true;
                isInitiator = true;
                taskToAwait = ExecuteCheckForUpdatesInternalAsync(ct);
                _inFlightCheckTask = taskToAwait;
            }
        }

        if (isInitiator)
            NotifyStateChanged();

        try
        {
            return await taskToAwait.WaitAsync(isInitiator ? CancellationToken.None : ct).ConfigureAwait(false);
        }
        finally
        {
            if (isInitiator)
            {
                lock (_syncLock)
                {
                    IsChecking = false;
                    _inFlightCheckTask = null;
                    ReleaseShutdownIfIdle();
                }
                NotifyStateChanged();
            }
        }
    }

    private async Task<UpdateCheckResult> ExecuteCheckForUpdatesInternalAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        var token = linked.Token;
        UpdateCheckResult result;
        try
        {
            result = await ResolveUpdateAsync(token).ConfigureAwait(false);
            if (result.IsSuccess)
                _library.UpdateSettings(s => s.Updates.LastUpdateCheckUtc = DateTime.UtcNow);
        }
        catch (OperationCanceledException)
        {
            result = Failure("Update check cancelled.");
        }
        catch (Exception)
        {
            result = Failure("Update check failed.");
        }
        ApplyCheckResult(result);
        return result;
    }

    private async Task<UpdateCheckResult> ResolveUpdateAsync(CancellationToken ct)
    {
        int installed = InstalledCommit;
        string failure = "GitHub update metadata is unavailable.";
        try
        {
            var releases = await _feed.ReadGitHubReleasesAsync(G.RepoSlug, ct).ConfigureAwait(false);
            var candidate = releases == null ? null : ResolveCandidateRelease(releases);
            if (candidate is { } resolved)
            {
                var (release, commit) = resolved;
                string version = string.IsNullOrWhiteSpace(release.Name) ? release.TagName : release.Name;
                if (version.Length > 256) version = $"Build #{commit}";
                ObserveCandidate(commit);
                int floor = CandidateFloor();
                if (commit < floor)
                    failure = "GitHub returned an older update than one already observed.";
                else if (commit <= installed)
                    return new UpdateCheckResult(true, false, commit, version, release.Body, null, null);
                else
                {
                    foreach (var asset in release.Assets ?? [])
                    {
                        if (asset == null) continue;
                        var package = UpdateManifest.FromGitHub(asset, commit, version, G.RepoSlug, release.TagName);
                        if (package != null && ObservePackage(package))
                        {
                            ConfirmStoredGitHubPackage(package);
                            return Available(package, release.Body);
                        }
                    }
                    // Old releases without an API digest remain available manually, never for auto-install.
                    var manualAsset = release.Assets?.FirstOrDefault(a => a != null && UpdateManifest.IsGitHubZipName(a.Name, commit));
                    string link = manualAsset != null && UpdateManifest.IsId(release.TagName)
                        ? $"https://github.com/{G.RepoSlug}/releases/download/{release.TagName}/{manualAsset.Name}"
                        : $"https://github.com/{G.RepoSlug}/releases";
                    failure = $"No verified update ZIP is available from GitHub. Manual download: {link}";
                }
            }
        }
        catch (UpdateFeedException ex) { failure = ex.Message; }

        ct.ThrowIfCancellationRequested();
        if (_feed.HasDrive)
        {
            try
            {
                var mirror = await _feed.ReadDriveLatestAsync(ct).ConfigureAwait(false);
                int floor = CandidateFloor();
                if (UpdateManifest.CanUseMirror(mirror, floor) && ObservePackage(mirror))
                {
                    if (mirror.CommitCount > installed) return Available(mirror, null);
                    return new UpdateCheckResult(true, false, mirror.CommitCount, mirror.Version, null, null, null);
                }
                failure += " Drive has an older update.";
            }
            catch (UpdateFeedException ex) { failure += " " + ex.Message; }
        }
        return Failure(failure);
    }

    private int CandidateFloor()
    {
        lock (_syncLock) return Math.Max(_highestCandidate, InstalledCommit);
    }

    private void ObserveCandidate(int commit)
    {
        lock (_syncLock) _highestCandidate = Math.Max(_highestCandidate, commit);
    }

    private bool ObservePackage(UpdatePackage package)
    {
        lock (_syncLock)
        {
            if (package.CommitCount < _highestCandidate
                || (_highestVerifiedPackage is { } known && known.CommitCount == package.CommitCount
                    && !UpdateManifest.SameContent(known, package)))
                return false;
            _highestCandidate = package.CommitCount;
            _highestVerifiedPackage = package;
            return true;
        }
    }

    private void ConfirmStoredGitHubPackage(UpdatePackage trusted)
    {
        if (!File.Exists(G.FilePath.UpdatePayloadZip)) return;
        try
        {
            using var local = UpdateStaging.OpenVerified(G.Folder.Update, _publicKey, InstalledCommit, trusted);
            if (local.Package.Source != UpdateSource.GitHub) return;
            lock (_syncLock)
            {
                if (_disposed) return;
                _readyPackage = local.Package;
                DownloadedCommitCount = local.Package.CommitCount;
                IsUpdateReadyToInstall = true;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or JsonException or FormatException or ArgumentException or InvalidOperationException)
        {
            // A previous or incomplete package cannot be promoted by a metadata check.
        }
    }

    private static UpdateCheckResult Available(UpdatePackage package, string? notes) =>
        new(true, true, package.CommitCount, package.Version, notes, package.ToDisplayAsset(), null) { Package = package };

    private static UpdateCheckResult Failure(string error) =>
        new(false, false, 0, string.Empty, null, null, error);

    private void ApplyCheckResult(UpdateCheckResult result)
    {
        lock (_syncLock)
        {
            if (_disposed) return;
            LastCheckResult = result;
            _pendingPackage = result.Package;
            PendingAsset = result.Package != null ? result.Asset : null;

            // Do not delete the previous verified package here. A later successful
            // download replaces it, and a failed download never turns partial bytes into Ready.
            if (_readyPackage is { } ready && (ready.CommitCount < _highestCandidate
                || (result.Package is { } newer && newer.CommitCount == ready.CommitCount
                    && (newer.Size != ready.Size || newer.Sha256 != ready.Sha256))))
            {
                _readyPackage = null;
                IsUpdateReadyToInstall = false;
                DownloadedCommitCount = 0;
            }

            IsUpdateAvailable = _pendingPackage != null && !IsUpdateReadyToInstall;
        }
    }

    /// <summary>Downloads the exact checked package, with authenticated-content fallback.</summary>
    public async Task<string> DownloadUpdateAsync(GitHubAssetDto asset, IProgress<double>? progress,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(asset);
        await _restoreTask.WaitAsync(ct).ConfigureAwait(false);
        UpdatePackage package;
        lock (_syncLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsDownloading || IsChecking || _isInstalling)
                throw new InvalidOperationException("Another update operation is in progress.");
            if (!ReferenceEquals(asset, PendingAsset) || _pendingPackage is not { } current
                || current.CommitCount <= InstalledCommit || current.CommitCount < _highestCandidate)
                throw new InvalidOperationException("Update selection is missing or stale.");
            package = current;
            IsDownloading = true;
            DownloadProgress = 0;
        }
        NotifyStateChanged();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        var token = linked.Token;
        try
        {
            StagedUpdate staged;
            var reporter = new UpdateProgress(this, progress);
            try
            {
                staged = await _feed.DownloadAsync(package, G.Folder.Update, reporter, token).ConfigureAwait(false);
            }
            catch (UpdateFeedException) when (package.Source == UpdateSource.GitHub && _feed.HasDrive
                && !token.IsCancellationRequested)
            {
                var mirror = await _feed.ReadDriveLatestAsync(token).ConfigureAwait(false);
                if (!UpdateManifest.CanUseMirror(mirror, Math.Max(package.CommitCount, CandidateFloor()), package)
                    || !ObservePackage(mirror))
                    throw new UpdateFeedException("Drive mirror is older or conflicts with the selected GitHub update.");

                package = mirror;
                token.ThrowIfCancellationRequested();
                lock (_syncLock)
                {
                    if (_disposed) throw new OperationCanceledException(token);
                    _pendingPackage = mirror;
                    LastCheckResult = Available(mirror, null);
                    PendingAsset = LastCheckResult.Asset;
                }
                reporter.Report(0);
                staged = await _feed.DownloadAsync(package, G.Folder.Update, reporter, token).ConfigureAwait(false);
            }

            using (staged)
            {
                token.ThrowIfCancellationRequested();
                lock (_syncLock)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (package.CommitCount <= InstalledCommit || package.CommitCount < _highestCandidate)
                        throw new InvalidOperationException("Update was superseded before verification finished.");
                    // Only a fully verified, current package can enter the ready state.
                    staged.Promote(G.Folder.Update);
                    _readyPackage = package;
                    DownloadedCommitCount = package.CommitCount;
                    IsUpdateReadyToInstall = true;
                    IsUpdateAvailable = false;
                    DownloadProgress = 100;
                }
            }
            return G.FilePath.UpdatePayloadZip;
        }
        finally
        {
            lock (_syncLock)
            {
                IsDownloading = false;
                ReleaseShutdownIfIdle();
            }
            NotifyStateChanged();
        }
    }

    private sealed class UpdateProgress(UpdateService owner, IProgress<double>? external) : IProgress<double>
    {
        public void Report(double value)
        {
            // Reserve 100% for verified, promoted bytes rather than the last untrusted read.
            value = Math.Clamp(value, 0, 99.9);
            owner.DownloadProgress = value;
            external?.Report(value);
            owner.NotifyStateChanged();
        }
    }

    /// <summary>Revalidates the stored package and rolls back a failed file swap or launch.</summary>
    public void ApplyUpdateAndRestart()
    {
        UpdatePackage ready;
        lock (_syncLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsDownloading || IsChecking || _isInstalling || !IsUpdateReadyToInstall || _readyPackage is not { } selected)
                throw new InvalidOperationException("No verified, ready update is available.");
            ready = selected;
            _isInstalling = true;
        }

        string? extraction = null;
        try
        {
            VerifiedLocalUpdate local;
            try
            {
                local = UpdateStaging.OpenVerified(G.Folder.Update, _publicKey, InstalledCommit,
                    ready.Source == UpdateSource.GitHub ? ready : null);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                or JsonException or ArgumentException or FormatException or InvalidOperationException)
            {
                InvalidateReady();
                throw new InvalidDataException("Local update verification failed. Download the update again.");
            }
            using (local)
            {
                if (local.Package.CommitCount < CandidateFloor() || local.Package.Name != ready.Name
                    || local.Package.CommitCount != ready.CommitCount || local.Package.Sha256 != ready.Sha256
                    || local.Package.Size != ready.Size || local.Package.Source != ready.Source)
                {
                    InvalidateReady();
                    throw new InvalidDataException("Stored update no longer matches the checked package.");
                }

                string baseDir = AppContext.BaseDirectory;
                extraction = UpdateInstaller.Extract(local, baseDir);
                string currentExe = Environment.ProcessPath ?? Path.Combine(baseDir, "LMP.exe");
                UpdateInstaller.InstallExtracted(extraction, baseDir, G.Folder.Update, local.Package.CommitCount, () =>
                {
                    using var process = Process.Start(new ProcessStartInfo
                    {
                        FileName = currentExe,
                        Arguments = $"--wait-pid={Environment.ProcessId}",
                        WorkingDirectory = baseDir,
                        UseShellExecute = false,
                    }) ?? throw new IOException("Unable to start updated process.");
                });
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                    desktop.Shutdown();
                else Environment.Exit(0);
            });
        }
        finally
        {
            if (extraction != null) UpdateInstaller.TryRemoveExtraction(extraction);
            lock (_syncLock) _isInstalling = false;
            NotifyStateChanged();
        }
    }

    private void InvalidateReady()
    {
        lock (_syncLock)
        {
            _readyPackage = null;
            IsUpdateReadyToInstall = false;
            DownloadedCommitCount = 0;
            IsUpdateAvailable = _pendingPackage != null;
        }
    }

    /// <summary>Only clean backups named by a prior successfully launched update.</summary>
    public static void CleanupPendingOldFiles() =>
        CleanupPendingOldFiles(AppContext.BaseDirectory, G.Folder.Update, G.Build.CommitCount);

    public static void CleanupPendingOldFiles(string baseDir, string updateDir) =>
        CleanupPendingOldFiles(baseDir, updateDir, G.Build.CommitCount);

    public static void CleanupPendingOldFiles(string baseDir, string updateDir, int installedCommit) =>
        UpdateInstaller.CleanupCommittedBackups(baseDir, updateDir, installedCommit);

    private static HttpRequestMessage CreateGitHubRequest(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("LMP-Client", G.Build.Version));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.v3+json"));
        return request;
    }

    private static (GitHubReleaseDto Release, int CommitCount)? ResolveCandidateRelease(List<GitHubReleaseDto> releases)
    {
        GitHubReleaseDto? bestRelease = null;
        int highestCommit = 0;

        foreach (var release in releases)
        {
            if (release == null) continue;
            int commit = ExtractCommitCountFromRelease(release);
            if (commit > highestCommit)
            {
                highestCommit = commit;
                bestRelease = release;
            }
        }

        if (bestRelease is not null)
            return (bestRelease, highestCommit);

        return null;
    }

    public static int ExtractCommitCountFromRelease(GitHubReleaseDto release)
    {
        int fromTag = ParseCommitCountFromTag(release.TagName);
        if (fromTag > 0) return fromTag;

        if (!string.IsNullOrEmpty(release.Body))
        {
            var match = CommitNumberRegex().Match(release.Body);
            if (match.Success && int.TryParse(match.Groups[1].Value, out int fromBody))
                return fromBody;

            var snapshotMatch = SnapshotTagRegex().Match(release.Body);
            if (snapshotMatch.Success && int.TryParse(snapshotMatch.Groups[1].Value, out int fromSnapshot))
                return fromSnapshot;
        }

        if (!string.IsNullOrEmpty(release.Name))
        {
            int fromTitle = ParseCommitCountFromTag(release.Name);
            if (fromTitle > 0) return fromTitle;
        }

        return 0;
    }

    public static int ParseCommitCountFromTag(ReadOnlySpan<char> tag)
    {
        tag = tag.Trim();
        if (tag.IsEmpty) return 0;

        if (tag.StartsWith("dev-", StringComparison.OrdinalIgnoreCase))
            tag = tag[4..];
        else if (tag.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            tag = tag[1..];
        else if (tag.StartsWith("#"))
            tag = tag[1..];

        int lastDot = tag.LastIndexOf('.');
        if (lastDot >= 0 && lastDot < tag.Length - 1)
            tag = tag[(lastDot + 1)..];

        int plusIndex = tag.IndexOf('+');
        if (plusIndex >= 0)
            tag = tag[..plusIndex];

        int dashIndex = tag.IndexOf('-');
        if (dashIndex >= 0)
            tag = tag[..dashIndex];

        if (int.TryParse(tag, out int commitCount))
            return commitCount;

        return 0;
    }

    private void NotifyStateChanged()
    {
        StateChanged?.Invoke();
    }

    private void ReleaseShutdownIfIdle()
    {
        if (_shutdownCancellationFinished && !IsChecking && !IsDownloading)
            _shutdown.Dispose();
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try { _shutdown.Cancel(); }
        finally
        {
            lock (_syncLock)
            {
                _shutdownCancellationFinished = true;
                ReleaseShutdownIfIdle();
            }
        }
    }
}
