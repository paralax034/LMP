using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using LMP.UI.Features.Shell;

namespace LMP.UI.Dialogs;

/// <summary>
/// View model for the browser extension authorization dialog.
/// </summary>
public sealed partial class AuthDialogViewModel : ViewModelBase
{
    private readonly CookieAuthService _auth;
    private readonly YoutubeUserDataService _userData;
    private readonly LocalAuthServer _localServer;

    [ObservableProperty]
    public partial string CookiesText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSpinnerActive))]
    public partial bool IsAuthenticating { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsError { get; set; }

    private int _attemptCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSpinnerActive))]
    public partial bool IsExtensionDownloading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLoginPanelVisible))]
    public partial bool IsExtensionReady { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExtensionUpdateText))]
    public partial bool IsExtensionUpdateAvailable { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExtensionUpdateText))]
    public partial string RemoteExtensionVersion { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFirefoxWarningVisible))]
    [NotifyPropertyChangedFor(nameof(IsLoginPanelVisible))]
    public partial bool IsGuideExpanded { get; set; } = true;

    [ObservableProperty]
    public partial bool IsManualInputExpanded { get; set; }

    [ObservableProperty]
    public partial string ExtensionFolderPath { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFirefoxWarningVisible))]
    public partial int SelectedBrowserTabIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExtensionVersionText))]
    public partial string InstalledExtensionVersion { get; set; } = "—";

    /// <summary>
    /// Gets a text representation of the installed extension version based on the current localization.
    /// </summary>
    public string ExtensionVersionText
    {
        get
        {
            var format = SL["Auth_Extension_Version_Format"];
            if (string.IsNullOrEmpty(format) || !format.Contains("{0}"))
            {
                format = "Extension: v{0}";
            }
            return string.Format(format, InstalledExtensionVersion);
        }
    }

    public string ExtensionUpdateText
    {
        get
        {
            var format = SL["Auth_Extension_UpdateAvailable"];
            if (string.IsNullOrEmpty(format) || !format.Contains("{0}"))
            {
                return $"Extension update v{RemoteExtensionVersion} available";
            }
            return string.Format(format, RemoteExtensionVersion);
        }
    }

    public bool IsFirefoxWarningVisible => IsGuideExpanded && SelectedBrowserTabIndex == 2;
    public bool IsLoginPanelVisible => !IsExtensionReady || !IsGuideExpanded;

    /// <summary>
    /// Gets a value indicating whether a network operation is currently in progress.
    /// </summary>
    public bool IsSpinnerActive => IsAuthenticating || IsExtensionDownloading;

    public Action<bool>? OnResult { get; set; }

    public IRelayCommand StartBrowserAuthCommand { get; }
    public IAsyncRelayCommand AuthenticateCommand { get; }
    public IAsyncRelayCommand DownloadExtensionCommand { get; }
    public IAsyncRelayCommand CopyPathCommand { get; }
    public IAsyncRelayCommand<string> CopyLinkCommand { get; }
    public IRelayCommand ToggleGuideCommand { get; }
    public IRelayCommand ToggleManualInputCommand { get; }
    public IRelayCommand CloseCommand { get; }

    private readonly CancellationTokenSource _cts = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="AuthDialogViewModel"/> class.
    /// </summary>
    public AuthDialogViewModel(
        CookieAuthService auth,
        YoutubeUserDataService userData,
        LocalAuthServer localServer)
    {
        _auth = auth;
        _userData = userData;
        _localServer = localServer;

        StartBrowserAuthCommand = new RelayCommand(StartBrowserAuth);
        AuthenticateCommand = new AsyncRelayCommand(AuthenticateAsync);
        DownloadExtensionCommand = new AsyncRelayCommand(DownloadExtensionAsync);
        CopyPathCommand = new AsyncRelayCommand(CopyPathToClipboardAsync);
        CopyLinkCommand = new AsyncRelayCommand<string>(CopyLinkAsync);
        ToggleGuideCommand = new RelayCommand(() => IsGuideExpanded = !IsGuideExpanded);
        ToggleManualInputCommand = new RelayCommand(() => IsManualInputExpanded = !IsManualInputExpanded);
        CloseCommand = new RelayCommand(() => OnResult?.Invoke(false));

        StatusText = SL["Dialog_Login_WaitingStatus"];

        _ = StartListeningAsync(_cts.Token);
        _ = CheckExtensionVersionAsync(_cts.Token);
    }

    /// <summary>
    /// Dynamically computes and retrieves the current MainWindowViewModel singleton for TitleBar locks.
    /// </summary>
    private static MainWindowViewModel? GetMainWindowViewModel()
    {
        try
        {
            return Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                .GetRequiredService<MainWindowViewModel>(AppEntry.Services);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Performs an automatic check to verify compatibility between local and remote extension versions.
    /// </summary>
    private async Task CheckExtensionVersionAsync(CancellationToken ct)
    {
        var localVersionStr = await GetLocalExtensionVersionAsync(ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
            return;

        if (string.IsNullOrEmpty(localVersionStr))
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                InstalledExtensionVersion = "—";
                IsExtensionReady = false;
                IsExtensionUpdateAvailable = false;
                IsGuideExpanded = true;
            });
            return;
        }

        var extractedFolder = Path.Combine(G.Folder.Extension, "LMP-Auth-main");
        var folderPath = Directory.Exists(extractedFolder) ? extractedFolder : G.Folder.Extension;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ExtensionFolderPath = folderPath;
            InstalledExtensionVersion = localVersionStr;
            IsExtensionReady = true;
            IsGuideExpanded = false;
        });

        try
        {
            using var response = await SharedHttpClient.Instance.GetAsync(
                G.AuthExtensionManifestUrl,
                HttpCompletionOption.ResponseContentRead,
                ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("version", out var remoteVerProp))
            {
                var remoteVersionStr = remoteVerProp.GetString();
                if (!string.IsNullOrEmpty(remoteVersionStr) &&
                    Version.TryParse(localVersionStr, out var localVer) &&
                    Version.TryParse(remoteVersionStr, out var remoteVer) &&
                    localVer < remoteVer)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        RemoteExtensionVersion = remoteVersionStr;
                        IsExtensionUpdateAvailable = true;
                    });
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warn($"[Auth] Automatic extension version check failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Gets the version of the extension detected in the local application directory.
    /// </summary>
    private static async Task<string?> GetLocalExtensionVersionAsync(CancellationToken ct)
    {
        try
        {
            var extractedFolder = Path.Combine(G.Folder.Extension, "LMP-Auth-main");
            var folder = Directory.Exists(extractedFolder) ? extractedFolder : G.Folder.Extension;
            var manifestPath = Path.Combine(folder, "manifest.json");

            if (!File.Exists(manifestPath)) return null;

            var json = await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("version", out var versionProp))
            {
                return versionProp.GetString();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warn($"[Auth] Failed to read local extension version: {ex.Message}");
        }
        return null;
    }

    private void StartBrowserAuth()
    {
        if (!_localServer.IsRunning)
        {
            SetStatus($"{SL["Dialog_Error_Title"]}: {_localServer.LastStartError ?? "Local server is not running"}", isError: true);
            return;
        }

        try
        {
            var url = $"http://127.0.0.1:{LocalAuthServer.Port}/api/start-auth?t={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
            using var process = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            SetStatus(SL["Auth_BrowserWaitingStatus"], isError: false);
        }
        catch (Exception ex)
        {
            Log.Warn($"[Auth] Failed to open browser: {ex.Message}");
            SetStatus($"{SL["Dialog_Error_Title"]}: {ex.Message}", isError: true);
        }
    }

    private static void BringMainWindowToFront()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is
            IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow window })
        {
            window.BringToFront();
        }
    }

    private async Task StartListeningAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var cookies = await _localServer.WaitForCookiesAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                    break;

                if (cookies is null)
                {
                    if (!_localServer.IsRunning)
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                            SetStatus($"{SL["Dialog_Error_Title"]}: {_localServer.LastStartError ?? "Local auth server failed to start"}", isError: true));
                    }
                    break;
                }

                if (string.IsNullOrWhiteSpace(cookies))
                    continue;

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (IsAuthenticating)
                        return;

                    BringMainWindowToFront();
                    CookiesText = cookies;
                    AuthenticateCommand.Execute(null);
                });
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Warn($"[Auth] Listener loop error: {ex.Message}");
                await Dispatcher.UIThread.InvokeAsync(() =>
                    SetStatus($"{SL["Dialog_Error_Title"]}: {ex.Message}", isError: true));
                break;
            }
        }
    }

    private async Task AuthenticateAsync()
    {
        if (string.IsNullOrWhiteSpace(CookiesText))
        {
            SetStatus(SL["Dialog_Login_WaitingStatus"], isError: true);
            return;
        }

        IsAuthenticating = true;
        _attemptCount++;
        SetStatus($"{SL["Splash_ConnectingYouTube"]} ({_attemptCount})", isError: false);

        var mainWindow = GetMainWindowViewModel();
        mainWindow?.LockNavigation(SL["Splash_ConnectingYouTube"]);

        bool wasAuthenticatedBefore = _auth.IsAuthenticated;
        long? submittedGeneration = null;
        bool authCompleted = false;

        try
        {
            submittedGeneration = _auth.SaveCookiesAndGetGeneration(CookiesText, validateInBackground: false);

            if (submittedGeneration is null || !_auth.IsAuthenticated)
            {
                SetStatus(SL["Auth_LoginError_SAPISID"], isError: true);
                return;
            }

            SetStatus(SL["Nav_PleaseWait"], isError: false);

            var (isValid, error, isNetworkError) = await _auth.ValidateSessionAsync(_cts.Token, applyProfile: false, expectedGeneration: submittedGeneration.Value);
            if (!isValid)
            {
                if (isNetworkError)
                {
                    SetStatus($"{SL["Search_NetworkError"]} ({error})", isError: true);
                    if (!wasAuthenticatedBefore)
                        await _auth.LogoutIfCurrentAsync(submittedGeneration.Value);
                }
                else
                {
                    SetStatus(SL["Auth_SessionExpired_Message"], isError: true);
                    await _auth.LogoutIfCurrentAsync(submittedGeneration.Value);
                }
                return;
            }

            var accounts = await _userData.GetAvailableAccountsAsync();
            string finalName, finalEmail, finalAvatar, finalGaiaId;

            if (accounts.Count > 1)
            {
                IsAuthenticating = false;
                mainWindow?.UnlockNavigation();

                var dialogService = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                                     .GetRequiredService<DialogService>(AppEntry.Services);

                var selectedAccount = await dialogService.ShowAccountSelectionDialogAsync(accounts);

                if (selectedAccount == null)
                {
                    SetStatus(SL["Common_Cancel"], isError: true);
                    await _auth.LogoutIfCurrentAsync(submittedGeneration.Value);
                    return;
                }

                submittedGeneration = _auth.TrySetAuthUser(selectedAccount.AuthUser, submittedGeneration.Value);
                if (submittedGeneration is null) return;
                IsAuthenticating = true;
                mainWindow?.LockNavigation(SL["Splash_ConnectingYouTube"]);

                // GET DATA FROM THE SELECTED ACCOUNT instead of re-requesting it
                finalName = selectedAccount.Name;
                finalEmail = selectedAccount.Email;
                finalAvatar = selectedAccount.AvatarUrl;
                finalGaiaId = selectedAccount.GaiaId;
            }
            else
            {
                var singleAccount = accounts.FirstOrDefault();
                submittedGeneration = _auth.TrySetAuthUser(singleAccount?.AuthUser ?? AuthState.DefaultAuthUser, submittedGeneration.Value);
                if (submittedGeneration is null) return;

                // If there is only one account, try getting the data directly from it
                if (singleAccount != null && !string.IsNullOrEmpty(singleAccount.Name))
                {
                    finalName = singleAccount.Name;
                    finalEmail = singleAccount.Email;
                    finalAvatar = singleAccount.AvatarUrl;
                    finalGaiaId = singleAccount.GaiaId;
                }
                else
                {
                    // Otherwise fallback to a network request
                    var (Name, Email, AvatarUrl, GaiaId) = await _userData.GetAccountInfoAsync();
                    finalName = Name;
                    finalEmail = Email;
                    finalAvatar = AvatarUrl;
                    finalGaiaId = GaiaId;
                }
            }

            if (string.IsNullOrEmpty(finalName) || (finalName.Equals("User", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(finalAvatar)))
            {
                SetStatus(SL["Auth_ProfileLoadError_Message"], isError: true);
                await _auth.LogoutIfCurrentAsync(submittedGeneration.Value);
                return;
            }

            if (!_auth.TryPublishProfile(submittedGeneration.Value, new(finalName, finalEmail, finalAvatar, finalGaiaId), forceNotify: true))
                return;
            authCompleted = true;

            SetStatus($"{SL["Dialog_Success"]}! {finalName}", isError: false);
            await Task.Delay(1000, _cts.Token);

            OnResult?.Invoke(true);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            if (submittedGeneration.HasValue && !authCompleted && !wasAuthenticatedBefore)
                await _auth.LogoutIfCurrentAsync(submittedGeneration.Value);
        }
        catch (Exception ex)
        {
            if (submittedGeneration.HasValue && !authCompleted && !wasAuthenticatedBefore)
                await _auth.LogoutIfCurrentAsync(submittedGeneration.Value);
            SetStatus(SL["Dialog_Error_Title"] + ": " + ex.Message, isError: true);
        }
        finally
        {
            IsAuthenticating = false;
            mainWindow?.UnlockNavigation();
        }
    }

    private async Task DownloadExtensionAsync()
    {
        try
        {
            IsExtensionDownloading = true;
            SetStatus(SL["Splash_Initializing"], isError: false);

            using var response = await SharedHttpClient.Instance.GetAsync(
                G.AuthExtensionDownloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
                _cts.Token).ConfigureAwait(false);

            response.EnsureSuccessStatusCode();

            var contentLength = response.Content.Headers.ContentLength;

            byte[] buffer = ArrayPool<byte>.Shared.Rent(8192);
            try
            {
                await using var downloadStream = await response.Content.ReadAsStreamAsync(_cts.Token).ConfigureAwait(false);
                await using var fs = new FileStream(G.FilePath.TempAuthExtensionZipFile, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true);
                long totalBytesRead = 0;
                int bytesRead;

                while ((bytesRead = await downloadStream.ReadAsync(buffer.AsMemory(0, 8192), _cts.Token).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, bytesRead), _cts.Token).ConfigureAwait(false);
                    totalBytesRead += bytesRead;

                    if (contentLength.HasValue && contentLength.Value > 0)
                    {
                        var progressPercent = Math.Clamp((double)totalBytesRead / contentLength.Value * 100, 0, 100);
                        var totalMb = (double)totalBytesRead / (1024 * 1024);
                        var contentMb = (double)contentLength.Value / (1024 * 1024);
                        var progressText = string.Format(SL["Extension_Install_Downloading_Progress"], progressPercent, totalMb, contentMb);
                        Dispatcher.UIThread.Post(() => SetStatus(progressText, isError: false));
                    }
                    else
                    {
                        var totalMb = (double)totalBytesRead / (1024 * 1024);
                        var progressText = string.Format(SL["Extension_Install_Downloading_Indeterminate"], totalMb);
                        Dispatcher.UIThread.Post(() => SetStatus(progressText, isError: false));
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            Dispatcher.UIThread.Post(() => SetStatus(SL["Splash_PreparingImages"], isError: false));

            SafeDeleteDirectory(G.Folder.Extension);
            Directory.CreateDirectory(G.Folder.Extension);
            ZipFile.ExtractToDirectory(G.FilePath.TempAuthExtensionZipFile, G.Folder.Extension);

            var extractedFolder = Path.Combine(G.Folder.Extension, "LMP-Auth-main");
            var installedVersion = await GetLocalExtensionVersionAsync(_cts.Token).ConfigureAwait(false) ?? "—";

            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                ExtensionFolderPath = Directory.Exists(extractedFolder) ? extractedFolder : G.Folder.Extension;
                InstalledExtensionVersion = installedVersion;
                IsExtensionReady = true;
                IsExtensionUpdateAvailable = false;
                IsGuideExpanded = true;
                SetStatus(SL["Dialog_Login_WaitingStatus"], isError: false);
                await CopyPathToClipboardAsync();
            });
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
                SetStatus(SL["Extension_Install_DownloadError"], isError: true));
        }
        finally
        {
            Dispatcher.UIThread.Post(() => IsExtensionDownloading = false);
            try { if (File.Exists(G.FilePath.TempAuthExtensionZipFile)) File.Delete(G.FilePath.TempAuthExtensionZipFile); } catch { /* ignore */ }
        }
    }

    private async Task CopyPathToClipboardAsync()
    {
        if (string.IsNullOrEmpty(ExtensionFolderPath)) return;
        await Clipboard.SetTextAsync(ExtensionFolderPath);
        CopyHintService.Instance.Show(SL["Extension_Path_Copied_Toast"], CopyHintKind.Success);
    }

    private async Task CopyLinkAsync(string? url)
    {
        if (string.IsNullOrEmpty(url)) return;
        await Clipboard.SetTextAsync(url);
        CopyHintService.Instance.Show(SL["Extension_Link_Copied_Toast"], CopyHintKind.Success);
    }

    private void SetStatus(string text, bool isError)
    {
        StatusText = text;
        IsError = isError;
    }

    private static void SafeDeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        try { Directory.Delete(path, true); }
        catch (IOException)
        {
            try
            {
                var tempPath = path + "_deleted_" + Path.GetRandomFileName();
                Directory.Move(path, tempPath);
                _ = Task.Run(() => { try { Directory.Delete(tempPath, true); } catch { } });
            }
            catch { }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cts.Cancel();
            _cts.Dispose();
        }
        base.Dispose(disposing);
    }
}