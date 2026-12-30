using System.Diagnostics;
using AsyncImageLoader;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using LMP.Core.Audio.Cache;
using LMP.UI.Features.Shell;
using Microsoft.Extensions.DependencyInjection;

namespace LMP;

public partial class App : Application
{
    private static readonly TimeSpan ShutdownWatchdogTimeout = TimeSpan.FromSeconds(10);

    private SplashWindow? _splash;
    private readonly CancellationTokenSource _appLifetimeCts = new();
    private int _shutdownInitiated;
    private volatile bool _statsLoaded;
    private volatile bool _uiShown;
    private LibraryService? _library;
    private PlaybackEngine? _audioEngine;
    private PlaybackSessionTracker? _playbackSessionTracker;
    private AudioCacheManager? _audioCacheManager;
    private MainWindowViewModel? _mainWindowVM;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        Log.Info("Framework initialization completed.");
        // The flag is raised from within the loop: synchronous theme, localization, and splash prevent false 400ms SPIKE pings
        Dispatcher.UIThread.Post(Core.Diagnostics.ProcessFlightRecorder.MarkUiDispatcherReady, DispatcherPriority.Background);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Theme
            var themeManager = AppEntry.Services.GetRequiredService<ThemeManagerService>();
            themeManager.LoadAndApplyThemeOnStartup();

            // Localization
            var bootstrap = AppEntry.Services.GetRequiredService<BootstrapSettings>();
            LocalizationService.Instance.Initialize(bootstrap.LanguageCode);
            LocalizationService.Instance.UpdateApplicationResources();
            Log.Info($"Localization: {bootstrap.LanguageCode}");

#if DEBUG
            if (AppEntry.IsTestUiMode)
            {
                Log.Info("[Startup] Launching directly into DebugWindow (--test-ui mode, zero background warmup).");
                var debugWindow = new UI.Features.Debug.DebugWindow(AppEntry.CommandLineArgs);
                desktop.MainWindow = debugWindow;
                debugWindow.Show();
                base.OnFrameworkInitializationCompleted();
                return;
            }
#endif

            desktop.ShutdownRequested += OnShutdownRequested;

            if (!AppEntry.IsFastStartup)
            {
                // Splash Screen
                _splash = new SplashWindow();
                desktop.MainWindow = _splash;
                _splash.Show();
            }

            // Allow the UI thread to render the splash (or start initialization immediately in --fast mode)
            Dispatcher.UIThread.Post(() => { _ = InitializeAppAsync(desktop); }, DispatcherPriority.Background);
        }

        if (!OperatingSystem.IsWindows())
        {
            InitializeTrayIcon();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void InitializeTrayIcon()
    {
        var trayIcon = new TrayIcon
        {
            // In Avalonia 11+, icons are loaded via AssetLoader
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://LMP/Assets/app.ico"))),
            ToolTipText = LocalizationService.Instance["Common_AppName"],
            IsVisible = false
        };

        var trayIcons = new TrayIcons { trayIcon };
        TrayIcon.SetIcons(this, trayIcons);
    }

    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        // Cancel immediate synchronous OS process termination on first and duplicate requests
        e.Cancel = true;
        if (Interlocked.Exchange(ref _shutdownInitiated, 1) != 0)
            return;

        // Hard watchdog on a dedicated background thread (immune to ThreadPool starvation and UI deadlocks)
        var watchdog = new Thread(static () =>
        {
            Thread.Sleep(ShutdownWatchdogTimeout);
            try
            {
                Log.Warn($"[App] Graceful shutdown timed out after {ShutdownWatchdogTimeout.TotalSeconds:0}s. Forcing exit.");
                Core.Diagnostics.ProcessFlightRecorder.ShutdownGlobal();
                Log.Shutdown();
            }
            catch
            {
            }

            Environment.Exit(0);
        })
        {
            IsBackground = true,
            Name = "LMP-ShutdownWatchdog"
        };
        watchdog.Start();

        // Redirect cleanup execution to the UI thread queue tracking the Task (without async void)
        _ = Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try
            {
                Log.Info("Starting graceful shutdown...");

                // Save statistics only if they were actually loaded (avoids overwriting files on early splash exit)
                if (_statsLoaded)
                {
                    CdnHostStatsStore.Save();
                    SessionCacheStore.Save();
                }

                // Dispose UI ViewModels/timers on UI thread BEFORE any ConfigureAwait(false)
                Volatile.Read(ref _mainWindowVM)?.Dispose();

                // Only resolve optional DI singletons if startup completed (GetService<T> instantiates uncreated singletons)
                if (_uiShown)
                {
                    var discordRpcToDispose = AppEntry.Services.GetService<DiscordRpcService>();
                    if (discordRpcToDispose != null)
                    {
                        await discordRpcToDispose.DisposeAsync().ConfigureAwait(false);
                    }
                    AppEntry.Services.GetService<MediaTransportCoordinator>()?.Dispose();
                    AppEntry.Services.GetService<PlaybackController>()?.Dispose();
                    var playlistSyncToDispose = AppEntry.Services.GetService<PlaylistSyncService>();
                    if (playlistSyncToDispose is not null)
                    {
                        await playlistSyncToDispose.DisposeAsync().ConfigureAwait(false);
                    }
                    AppEntry.Services.GetService<PlaybackErrorOrchestrator>()?.Dispose();
                }

                var audioEngineToDispose = Volatile.Read(ref _audioEngine);
                if (audioEngineToDispose != null)
                {
                    await audioEngineToDispose.DisposeAsync().ConfigureAwait(false);
                }

                // Drain listening analytics AFTER PlaybackEngine emits its final AppExit session and BEFORE LibraryService
                // closes.
                var trackerToDispose = Volatile.Read(ref _playbackSessionTracker);
                if (trackerToDispose != null)
                {
                    await trackerToDispose.DisposeAsync().ConfigureAwait(false);
                }

                if (_uiShown)
                {
                    AppEntry.Services.GetService<ListeningAnalyticsService>()?.Dispose();
                }

                if (_uiShown)
                {
                    AppEntry.Services.GetService<NetworkManager>()?.Dispose();
                    AppEntry.Services.GetService<YoutubeProvider>()?.Dispose();
                    AppEntry.Services.GetService<ImageCacheService>()?.Dispose();
                }

                var cacheToDispose = Volatile.Read(ref _audioCacheManager)
                    ?? AudioSourceFactory.TryGetInitializedGlobalCache();
                if (cacheToDispose != null)
                {
                    await cacheToDispose.DisposeAsync().ConfigureAwait(false);
                }

                var libraryToDispose = Volatile.Read(ref _library);
                if (libraryToDispose != null)
                {
                    await libraryToDispose.DisposeAsync().ConfigureAwait(false);
                }

                LocalAuthServer.DisposeIfCreated();
                MemoryCleanupHelper.Dispose();

                // Cancel global token after graceful resource release (not disposed right before Environment.Exit)
                _appLifetimeCts.Cancel();
            }
            catch (Exception ex)
            {
                Log.Error($"Shutdown error during async cleanup: {ex.Message}");
            }
            finally
            {
                Core.Diagnostics.ProcessFlightRecorder.ShutdownGlobal();
                Log.Info("Shutdown complete. Exiting with code 0.");
                Log.Shutdown();

                Environment.Exit(0);
            }
        }, DispatcherPriority.Normal);
    }

    private async Task InitializeAppAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var stopwatch = Stopwatch.StartNew();
        var L = LocalizationService.Instance;

        try
        {
            bool isFast = AppEntry.IsFastStartup;

            if (!isFast)
            {
                // Prioritize UI so the Splash renders instantly
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            }

            _splash?.SetProgress(5);
            _splash?.UpdateStatus(L["Splash_Initializing"]);

            // Auth init first: LibraryService.InitializeAsync depends on CurrentOwnerId
            var auth = AppEntry.Services.GetRequiredService<CookieAuthService>();
            await auth.InitializeAsync().ConfigureAwait(false);
            _splash?.SetProgress(10);

            // Library Service initialized before AudioCacheManager so Settings.Storage.AudioCacheLimitMb is honored
            _splash?.UpdateStatus(L["Splash_LoadingLibrary"]);
            var library = AppEntry.Services.GetRequiredService<LibraryService>();
            await library.InitializeAsync().ConfigureAwait(false);
            Volatile.Write(ref _library, library);
            if (Volatile.Read(ref _shutdownInitiated) != 0) return;
            _splash?.SetProgress(30);

            // Resolve PlaybackEngine after LibraryService initialization so saved volume and profile are applied
            Volatile.Write(ref _audioEngine, AppEntry.Services.GetRequiredService<PlaybackEngine>());
            Volatile.Write(ref _playbackSessionTracker, AppEntry.Services.GetRequiredService<PlaybackSessionTracker>());

            // LANGUAGE SYNCHRONIZATION
            var savedLang = library.Settings.LanguageCode;
            var currentLang = L.CurrentLanguageCode;

            if (!string.IsNullOrEmpty(savedLang) && savedLang != currentLang)
            {
                if (savedLang == "en" && currentLang != "en")
                {
                    Log.Info($"First run: saving auto-detected '{currentLang}' to DB (was default 'en')");
                    library.UpdateSettings(s => s.LanguageCode = currentLang);
                }
                else if (savedLang != "en")
                {
                    Log.Info($"Applying saved language from DB: {savedLang}");
                    await Dispatcher.UIThread.InvokeAsync(() => L.CurrentLanguage = savedLang);
                }
            }

            if (!isFast)
            {
                var networkManager = AppEntry.Services.GetRequiredService<NetworkManager>();

                // Audio Cache (resolved after LibraryService so configured AudioCacheLimitMb is active)
                _splash?.UpdateStatus(L["Splash_InitAudioCache"]);
                var audioCacheTask = Task.Run(() =>
                    AppEntry.Services.GetRequiredService<AudioCacheManager>());

                var statsLoadTask = Task.Run(() =>
                {
                    CdnHostStatsStore.Load();
                    SessionCacheStore.Load();
                    _statsLoaded = true;
                });

                await Task.WhenAll(audioCacheTask, statsLoadTask).ConfigureAwait(false);

                Volatile.Write(ref _audioCacheManager, audioCacheTask.Result);

                // Fire-and-forget: warm up top CDN clusters while UI continues initialization
                _ = CdnHostStatsStore.PreWarmTopClustersAsync(
                    networkManager.AudioClient,
                    _appLifetimeCts.Token);
            }
            else
            {
                _ = Task.Run(() =>
                {
                    CdnHostStatsStore.Load();
                    SessionCacheStore.Load();
                    _statsLoaded = true;
                });
            }

            _splash?.SetProgress(45);

            _ = Task.Run(async () =>
            {
                try
                {
                    using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
                    while (await timer.WaitForNextTickAsync(_appLifetimeCts.Token).ConfigureAwait(false))
                    {
                        CdnHostStatsStore.Save();
                        SessionCacheStore.Save();
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Log.Warn($"[App] Periodic stats save failed: {ex.Message}");
                }
            });

            // Memory Monitor
            MemoryCleanupHelper.StartAutoCleanup();
            Log.Info("[Startup] Memory auto-cleanup scheduled");
            _splash?.SetProgress(50);

            // CRITICAL: NotificationService after LibraryService
            var notifications = AppEntry.Services.GetRequiredService<NotificationService>();
            await notifications.InitializeAsync();
            Log.Info("[Startup] NotificationService history loaded");
            _splash?.SetProgress(55);

            // PlaybackErrorOrchestrator after NotificationService
            _ = AppEntry.Services.GetRequiredService<PlaybackErrorOrchestrator>();
            Log.Info("[Startup] PlaybackErrorOrchestrator ready");
            _splash?.SetProgress(60);

            // Image Cache
            _splash?.UpdateStatus(L["Splash_PreparingImages"]);
            var imageCache = AppEntry.Services.GetRequiredService<ImageCacheService>();

            var oldLoader = ImageLoader.AsyncImageLoader;
            ImageLoader.AsyncImageLoader = new CachedImageLoader(imageCache);
            if (oldLoader is IDisposable disposableLoader)
                disposableLoader.Dispose();

            _splash?.SetProgress(70);

            if (!isFast)
            {
                // YouTube Provider (in --fast mode initialized lazily only on the first actual request)
                _splash?.UpdateStatus(L["Splash_ConnectingYouTube"]);
                var youtube = AppEntry.Services.GetRequiredService<YoutubeProvider>();

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await youtube.InitializeAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"[YouTube] Background init failed: {ex.Message}");
                    }
                });

                _splash?.SetProgress(80);
                _splash?.UpdateStatus(L["Splash_BuildingInterface"]);
            }
            else
            {
                Log.Info("[Startup] Fast mode active: YouTube/PoToken warmup and page prewarm deferred until needed.");
            }

            if (Volatile.Read(ref _shutdownInitiated) != 0) return;

            MainWindow? mainWindow = null;
            MainWindowViewModel? mainWindowVM = null;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (Volatile.Read(ref _shutdownInitiated) != 0) return;

                mainWindowVM = AppEntry.Services.GetRequiredService<MainWindowViewModel>();
                Volatile.Write(ref _mainWindowVM, mainWindowVM);
                if (!isFast)
                {
                    mainWindowVM.InitializeShellPages();
                }
                mainWindow = new MainWindow { DataContext = mainWindowVM };
            });
            _splash?.SetProgress(96);

            // Ready!
            _splash?.UpdateStatus(L["Splash_Ready"]);
            _splash?.SetProgress(100);

            // Switch Windows - Without artificial MinSplashTimeMs delay!
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (Volatile.Read(ref _shutdownInitiated) != 0) return;

                desktop.MainWindow = mainWindow;
                mainWindow?.Show();
                mainWindowVM?.NotifyWindowShown();
                _uiShown = true;
                _splash?.Close();
                _splash = null;

                // If migrated from an older version (v1/v2) to v3
                if (AppEntry.WasMigratedFromLegacy)
                {
                    try
                    {
                        var dialogService = AppEntry.Services.GetRequiredService<DialogService>();

                        // Send a warning Toast via the already declared notifications instance
                        await notifications.ShowToastAsync(
                            "Dialog_Warning_Title",
                            "Library_LegacyPlaylists_Message",
                            NotificationSeverity.Warning,
                            durationMs: 12000);

                        // Block the UI with a modal overlay
                        await dialogService.ShowLegacyMigrationAlertAsync(30);
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"[Startup] Failed to show legacy warning: {ex.Message}");
                    }
                }
            });

            Log.Info($"Main window ready. Total splash time: {stopwatch.ElapsedMilliseconds}ms");

            // Start Discord Rich Presence in background after UI is already visible (0 ms splash overhead)
            var discordRpc = AppEntry.Services.GetRequiredService<DiscordRpcService>();
            discordRpc.Start();

            // Update check and notification
            if (BootstrapSettings.Current.AppUpdatedThisRun)
            {
                Log.Info(
                    $"[App] Detected successful version upgrade to v{G.Build.DisplayVersion}. Dispatching success toast.");
                _ = notifications.ShowToastAsync(
                    titleKey: "Dialog_Done_Title",
                    messageKey: "Update_InstalledToast_Message",
                    severity: NotificationSeverity.Success,
                    durationMs: 7000,
                    messageArgs: [G.Build.DisplayVersion]);
            }
            else if (!isFast && library.Settings.Updates.AutoCheckUpdates)
            {
                var updateService = AppEntry.Services.GetRequiredService<UpdateService>();

                static async Task ShowUpdateAvailableToastAsync(NotificationService notif, string versionName)
                {
                    await notif.ShowToastAsync(
                        titleKey: "Update_Available_Title",
                        messageKey: "Update_Available_Toast",
                        severity: NotificationSeverity.Info,
                        durationMs: 8000,
                        messageArgs: [versionName]).ConfigureAwait(false);
                }

                // Background startup check without waiting for cooldown (15s timeout to prevent hanging)
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(_appLifetimeCts.Token);
                        startupCts.CancelAfter(TimeSpan.FromSeconds(15));

                        var checkResult = await updateService
                            .CheckForUpdatesAsync(manual: false, ignoreCooldown: true, startupCts.Token)
                            .ConfigureAwait(false);
                        if (checkResult.HasUpdate)
                        {
                            Log.Info(
                                $"[App] Startup check detected new update '{checkResult.VersionName}'. Dispatching info toast.");
                            await ShowUpdateAvailableToastAsync(notifications, checkResult.VersionName).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (Exception ex)
                    {
                        Log.Debug($"[App] Startup background update check ignored: {ex.Message}");
                    }
                });

                // Periodic background update check respecting the user interval
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var periodicTimer = new PeriodicTimer(TimeSpan.FromHours(1));
                        while (await periodicTimer.WaitForNextTickAsync(_appLifetimeCts.Token).ConfigureAwait(false))
                        {
                            if (!library.Settings.Updates.AutoCheckUpdates) continue;

                            var periodicResult = await updateService
                                .CheckForUpdatesAsync(manual: false, ignoreCooldown: false, _appLifetimeCts.Token)
                                .ConfigureAwait(false);
                            if (periodicResult.HasUpdate)
                            {
                                Log.Info(
                                    $"[App] Periodic background check detected new update '{periodicResult.VersionName}'. Dispatching info toast.");
                                await ShowUpdateAvailableToastAsync(notifications, periodicResult.VersionName).ConfigureAwait(false);
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (Exception ex)
                    {
                        Log.Debug($"[App] Periodic update watchdog loop error: {ex.Message}");
                    }
                });
            }

            // Post-Startup GC Compaction
            _ = Task.Run(async () =>
            {
                try
                {
                    using var compactionTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(2500));
                    if (!await compactionTimer.WaitForNextTickAsync(_appLifetimeCts.Token).ConfigureAwait(false))
                        return;

                    GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: false);
                    Log.Info("[Memory] Post-startup GC compaction complete. Cold memory reclaimed.");
                }
                catch (OperationCanceledException)
                {
                }
            });

#if DEBUG
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                mainWindow?.KeyDown += (s, e) =>
                {
                    if (e.Key == Avalonia.Input.Key.F9)
                        new UI.Features.Debug.DebugWindow().Show();
                };
            });
#endif
        }
        catch (Exception ex)
        {
            Log.Fatal($"Initialization failed: {ex.Message}\n{ex.StackTrace}");
            Log.Shutdown();

            await Dispatcher.UIThread.InvokeAsync(() => { _splash?.UpdateStatus(L["Splash_Error_Title"]); });

            OsNotificationHelper.ShowFatalError(
                "LMP Startup Error",
                ex.Message,
                ex.ToString());

            Environment.Exit(1);
        }
    }
}
