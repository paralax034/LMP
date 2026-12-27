using System.Runtime.CompilerServices;
using LMP.Tests.Framework;

namespace LMP.Tests.Unit;

/// <summary>Local ownership and persistence tests. Cookies use only a temporary synthetic profile.</summary>
public static class NetworkAndCookieLifetimeTests
{
    [TestMethod(TestCategory.Unit, "Network lifetime: forced rebuild after dispose cannot publish clients", Group = TestGroups.Network)]
    public static Task TestNetworkClusterClosedAsync()
    {
        using var manager = new NetworkManager(null, InternetProfile.Medium, publishGlobals: false);
        var last = manager.ApiClient;
        int notifications = 0;
        manager.NetworkRebuilt += () => notifications++;
        manager.Dispose();
        manager.RebuildAll("offline lifetime test", force: true);
        TestAssert.True(ReferenceEquals(last, manager.ApiClient), "Post-dispose rebuild published a client");
        TestAssert.Equal(0, notifications);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Network lifetime: concurrent disposal drains current callback and skips later callbacks", Group = TestGroups.Network)]
    public static async Task TestNetworkNotificationShutdownAsync()
    {
        using var manager = new NetworkManager(null, InternetProfile.Medium, publishGlobals: false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim(false);
        int notifications = 0;
        bool firstClientAlive = false;
        manager.NetworkRebuilt += () =>
        {
            entered.TrySetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(4))) return;
            // Reentrant Dispose also must not block or invalidate the admitted callback's client.
            manager.Dispose();
            manager.ApiClient.CancelPendingRequests();
            firstClientAlive = true;
        };
        manager.NetworkRebuilt += () => notifications++;
        var publishing = Task.Run(() => manager.RebuildAll("offline publication test", force: true));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            await Task.Run(manager.Dispose).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        finally
        {
            resume.Set();
            await publishing.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
        }
        TestAssert.True(firstClientAlive, "Client was released inside a still-running callback");
        TestAssert.Equal(0, notifications, "A new subscriber ran after disposal");
        bool released = false;
        try { manager.ApiClient.CancelPendingRequests(); }
        catch (ObjectDisposedException) { released = true; }
        TestAssert.True(released, "Final callback did not release its resources");
    }

    [TestMethod(TestCategory.Unit, "Network lifetime: callback may initiate disposal without deadlock", Group = TestGroups.Network)]
    public static async Task TestNetworkNotificationReentrantShutdownAsync()
    {
        using var manager = new NetworkManager(null, InternetProfile.Medium, publishGlobals: false);
        bool disposedInHandler = false;
        int notifications = 0;
        manager.NetworkRebuilt += () =>
        {
            manager.Dispose();
            manager.RebuildAll("closed reentrant rebuild", force: true);
            manager.ApiClient.CancelPendingRequests();
            disposedInHandler = true;
        };
        manager.NetworkRebuilt += () => notifications++;
        await Task.Run(() => manager.RebuildAll("reentrant test", force: true))
            .WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        TestAssert.True(disposedInHandler);
        TestAssert.Equal(0, notifications);
        bool released = false;
        try { manager.ApiClient.CancelPendingRequests(); }
        catch (ObjectDisposedException) { released = true; }
        TestAssert.True(released);
    }

    [TestMethod(TestCategory.Unit, "Cookie lifetime: logout is idempotent on a never-created profile directory", Group = TestGroups.Storage)]
    public static async Task TestLogoutMissingDirectoryAsync()
    {
        string dir = Path.Combine(Path.GetTempPath(), "LMP-empty-profile-" + Guid.NewGuid().ToString("N"));
        var auth = new CookieAuthService(Path.Combine(dir, "cookies.txt"), Path.Combine(dir, "profile.json"));
        await auth.LogoutAsync().ConfigureAwait(false);
        await auth.LogoutAsync().ConfigureAwait(false);
        TestAssert.False(Directory.Exists(dir), "Logout must not create an empty profile directory");
        TestAssert.False(auth.IsAuthenticated);
    }

    [TestMethod(TestCategory.Unit, "Cookie lifetime: logout reports an actual deletion failure", Group = TestGroups.Storage)]
    public static async Task TestLogoutDeletionFailureAsync()
    {
        string dir = Path.Combine(Path.GetTempPath(), "LMP-blocked-profile-" + Guid.NewGuid().ToString("N"));
        // A directory occupying the backup-file path cannot be deleted with File.Delete.
        string blocked = Path.Combine(dir, "cookies.txt.bak");
        Directory.CreateDirectory(blocked);
        try
        {
            var auth = new CookieAuthService(Path.Combine(dir, "cookies.txt"), Path.Combine(dir, "profile.json"));
            bool failed = false;
            try { await auth.LogoutAsync().ConfigureAwait(false); }
            catch (UnauthorizedAccessException) { failed = true; }
            catch (IOException) { failed = true; }
            TestAssert.True(failed, "Logout silently swallowed an actual deletion failure");
            TestAssert.True(Directory.Exists(blocked), "Logout deleted an unexpected directory");
        }
        finally
        {
            Directory.Delete(blocked);
            Directory.Delete(dir);
        }
    }

    [TestMethod(TestCategory.Unit, "Cookie lifetime: deletion survives reopen and unchanged values keep the header", Group = TestGroups.Storage)]
    public static async Task TestCookieRemovalAndNoopAsync()
    {
        string dir = Path.Combine(Path.GetTempPath(), "LMP-cookie-unit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string cookiePath = Path.Combine(dir, "cookies.txt");
        var auth = new CookieAuthService(cookiePath, Path.Combine(dir, "profile.json"));
        try
        {
            auth.SaveCookies("SAPISID=offline-sentinel; theme=dark", validateInBackground: false);
            await DrainSavesAsync(auth).ConfigureAwait(false);
            auth.UpdateUserProfile("Offline user", "user@example.invalid", "", "synthetic-owner");
            int stateEvents = 0;
            auth.OnAuthStateChanged += () => stateEvents++;
            var cached = auth.GetCookieHeader();
            TestAssert.False(auth.UpdateCookies(["theme=dark; Path=/"]));
            TestAssert.True(ReferenceEquals(cached, auth.GetCookieHeader()), "Unchanged cookies rebuilt the header");

            TestAssert.True(auth.UpdateCookies(["theme=deleted; Path=/"]));
            await DrainSavesAsync(auth).ConfigureAwait(false);
            TestAssert.False((await File.ReadAllTextAsync(cookiePath).ConfigureAwait(false)).Contains("theme=", StringComparison.Ordinal));
            TestAssert.True(auth.UpdateCookies(["SAPISID=; Path=/"]));
            await DrainSavesAsync(auth).ConfigureAwait(false);
            TestAssert.False(auth.IsAuthenticated);
            TestAssert.Equal("guest", auth.State.DisplayId);
            TestAssert.Equal("", auth.State.ActiveGaiaId);
            TestAssert.Equal(1, stateEvents);
            TestAssert.Equal("", auth.GetCookieHeader());
            TestAssert.False(File.Exists(cookiePath), "Revoked session persisted");
            TestAssert.False(File.Exists(cookiePath + ".bak"), "Backup could restore revoked cookies");
            var reopened = new CookieAuthService(cookiePath, Path.Combine(dir, "profile.json"));
            await LoadCookieFileAsync(reopened).ConfigureAwait(false);
            TestAssert.False(reopened.IsAuthenticated);

            auth.SaveCookies("SAPISID=offline-sentinel-2", validateInBackground: false);
            await DrainSavesAsync(auth).ConfigureAwait(false);
            var held = CookieSaveGate(auth);
            await held.WaitAsync().ConfigureAwait(false);
            Task loggedOut;
            try
            {
                auth.UpdateCookies(["palette=blue"]);
                loggedOut = auth.LogoutAsync();
                TestAssert.False(loggedOut.IsCompleted, "Logout returned before durable removal");
                TestAssert.False(auth.IsAuthenticated);
            }
            finally { held.Release(); }
            await loggedOut.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            TestAssert.False(File.Exists(cookiePath) || File.Exists(cookiePath + ".bak"));
            TestAssert.False(File.Exists(Path.Combine(dir, "profile.json")));
        }
        finally
        {
            await DrainSavesAsync(auth).ConfigureAwait(false);
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod(TestCategory.Unit, "Cookie lifetime: a delayed HTTP response cannot undo logout", Group = TestGroups.Storage)]
    public static async Task TestResponseAfterLogoutAsync()
    {
        string dir = Path.Combine(Path.GetTempPath(), "LMP-stale-cookie-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var cookie = Path.Combine(dir, "cookies.txt");
        var auth = new CookieAuthService(cookie, Path.Combine(dir, "profile.json"));
        using var delayed = new DelayedCookieHandler();
        using var inner = new HttpClient(delayed);
        using var client = new HttpClient(new YoutubeHttpHandler(inner, auth));
        try
        {
            auth.SaveCookies("SAPISID=offline-before", validateInBackground: false);
            var sending = client.GetAsync("https://offline.invalid/page", HttpCompletionOption.ResponseHeadersRead);
            await delayed.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            await auth.LogoutAsync().ConfigureAwait(false);
            delayed.Resume.TrySetResult();
            using var response = await sending.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            await DrainSavesAsync(auth).ConfigureAwait(false);
            TestAssert.False(auth.IsAuthenticated);
            TestAssert.False(File.Exists(cookie));
        }
        finally
        {
            delayed.Resume.TrySetResult();
            await DrainSavesAsync(auth).ConfigureAwait(false);
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod(TestCategory.Unit, "Account privacy: a delayed profile or dialog cannot overwrite or log out its replacement", Group = TestGroups.Storage)]
    public static async Task TestStaleProfilePublicationAsync()
    {
        string dir = Path.Combine(Path.GetTempPath(), "LMP-stale-profile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var auth = new CookieAuthService(Path.Combine(dir, "cookies.txt"), Path.Combine(dir, "profile.json"));
        try
        {
            var alice = new CookieAuthService.ProfileFields("Alice", "a@example.invalid", "", "owner-a");
            var bob = new CookieAuthService.ProfileFields("Bob", "b@example.invalid", "", "owner-b");
            List<YoutubeAccountItem> aList = [new() { GaiaId = "owner-a" }];
            List<YoutubeAccountItem> bList = [new() { GaiaId = "owner-b" }];
            long original = auth.SaveCookiesAndGetGeneration("SAPISID=synthetic-fixture", false)!.Value;
            TestAssert.True(auth.TryPublishProfile(original, alice, aList));

            // First replace only the selected account. Then replace the entire session.
            for (int i = 0; i < 2; i++)
            {
                long staleGeneration = auth.SessionGeneration;
                var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                async Task<bool> PublishLateAsync()
                {
                    await resume.Task.ConfigureAwait(false);
                    return auth.TryPublishProfile(staleGeneration, alice, aList, forceNotify: true);
                }
                Task<bool> late = PublishLateAsync();
                if (i == 0)
                    TestAssert.True(auth.TryPublishProfile(staleGeneration, bob, bList, selectedAuthUser: "1"));
                else
                {
                    await auth.LogoutAsync().ConfigureAwait(false);
                    long replacement = auth.SaveCookiesAndGetGeneration("SAPISID=synthetic-new", false)!.Value;
                    TestAssert.True(auth.TryPublishProfile(replacement, bob, bList));
                }
                int notifications = 0;
                void OnChanged() => notifications++;
                auth.OnAuthStateChanged += OnChanged;
                try
                {
                    resume.SetResult();
                    TestAssert.False(await late.ConfigureAwait(false));
                    TestAssert.False(auth.TrySetAuthUser("0", staleGeneration).HasValue);
                    await auth.LogoutIfCurrentAsync(staleGeneration).ConfigureAwait(false);
                    TestAssert.True(auth.IsAuthenticated);
                    TestAssert.Equal("owner-b", auth.State.DisplayId);
                    TestAssert.Equal("owner-b", auth.State.CachedAccounts.Single().GaiaId);
                    TestAssert.Equal(i == 0 ? "1" : AuthState.DefaultAuthUser, auth.State.AuthUser);
                    TestAssert.Equal(0, notifications);
                }
                finally { auth.OnAuthStateChanged -= OnChanged; }
            }
        }
        finally
        {
            await auth.LogoutAsync().ConfigureAwait(false);
            await DrainSavesAsync(auth).ConfigureAwait(false);
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod(TestCategory.Unit, "Account privacy: a stale validation cannot cancel or mark a replacement profile", Group = TestGroups.Storage)]
    public static async Task TestValidationGenerationOwnershipAsync()
    {
        string dir = Path.Combine(Path.GetTempPath(), "LMP-validation-owner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var auth = new CookieAuthService(Path.Combine(dir, "cookies.txt"), Path.Combine(dir, "profile.json"));
        CancellationTokenSource? prior = null;
        CancellationTokenSource? current = null;
        try
        {
            long a = auth.SaveCookiesAndGetGeneration("SAPISID=offline-prior", false)!.Value;
            prior = BeginValidation(auth, a);
            TestAssert.True(prior is not null);
            await auth.LogoutAsync().ConfigureAwait(false);
            long invalidation = auth.SessionGeneration;
            TestAssert.True(prior!.IsCancellationRequested);

            long b = auth.SaveCookiesAndGetGeneration("SAPISID=offline-replacement", false)!.Value;
            current = BeginValidation(auth, b);
            TestAssert.True(current is not null);
            int profileEvents = 0;
            auth.OnAuthStateChanged += () => profileEvents++;
            TestAssert.True(auth.TryPublishProfile(b, new("Current", "", "", "current-owner"),
                accounts: [new() { GaiaId = "current-owner" }]));
            TestAssert.Equal(1, profileEvents);
            var activeProfile = auth.State;

            // Replay the two delayed actions after a replacement session has started.
            CancelPriorValidation(auth, invalidation);
            TestAssert.True(BeginValidation(auth, a) is null, "Old work was admitted for a new session");
            TestAssert.False(current!.IsCancellationRequested, "Old logout or admission cancelled the new validation");
            int events = 0;
            auth.OnAuthStateChanged += () => events++;
            TestAssert.False(PublishValidationFailure(auth, a, "stale failure"));
            TestAssert.False(auth.HasProfileLoadError);
            TestAssert.Equal(0, events);
            TestAssert.True(ReferenceEquals(activeProfile, auth.State));

            // A current validation failure may report an error, but cannot pretend to refresh a profile.
            TestAssert.True(PublishValidationFailure(auth, b, "synthetic failure"));
            TestAssert.True(auth.HasProfileLoadError);
            TestAssert.True(ReferenceEquals(activeProfile, auth.State));
            TestAssert.Equal(activeProfile.LastUpdated, auth.State.LastUpdated);
            TestAssert.True(auth.TryPublishProfile(b, new("Current", "", "", "current-owner")));
            TestAssert.False(auth.HasProfileLoadError, "Successful current profile left a stale error");

            // Old cleanup must not dispose or detach the replacement.
            FinishValidation(auth, prior!);
            prior = null;
            await auth.LogoutAsync().ConfigureAwait(false);
            TestAssert.True(current!.IsCancellationRequested);
        }
        finally
        {
            if (prior is not null) FinishValidation(auth, prior);
            if (current is not null) FinishValidation(auth, current);
            await auth.LogoutAsync().ConfigureAwait(false);
            await DrainSavesAsync(auth).ConfigureAwait(false);
            Directory.Delete(dir, recursive: true);
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "TryBeginValidation")]
    private static extern CancellationTokenSource? BeginValidation(CookieAuthService service, long generation);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CancelValidationBefore")]
    private static extern void CancelPriorValidation(CookieAuthService service, long generation);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "FinishValidation")]
    private static extern void FinishValidation(CookieAuthService service, CancellationTokenSource cts);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "PublishValidationFailure")]
    private static extern bool PublishValidationFailure(CookieAuthService service, long generation, string? error);

    private sealed class DelayedCookieHandler : HttpMessageHandler
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Resume.Task.ConfigureAwait(false);
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            response.Headers.TryAddWithoutValidation("Set-Cookie", "SAPISID=offline-late; Path=/");
            return response;
        }
    }

    private static async Task DrainSavesAsync(CookieAuthService service)
    {
        var cookies = CookieSaveGate(service);
        await cookies.WaitAsync().ConfigureAwait(false);
        cookies.Release();
        var profile = ProfileSaveGate(service);
        await profile.WaitAsync().ConfigureAwait(false);
        profile.Release();
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_cookieSaveSemaphore")]
    private static extern ref SemaphoreSlim CookieSaveGate(CookieAuthService service);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_authSaveSemaphore")]
    private static extern ref SemaphoreSlim ProfileSaveGate(CookieAuthService service);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "LoadCookiesAsync")]
    private static extern Task LoadCookieFileAsync(CookieAuthService service);
}
