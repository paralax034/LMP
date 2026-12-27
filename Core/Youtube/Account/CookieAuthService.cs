using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using LMP.Core.Youtube.Utils;

namespace LMP.Core.Youtube.Account;

public class CookieAuthService
{
    // Two independent semaphores: auth.json and cookies.txt can be saved in parallel
    private readonly SemaphoreSlim _authSaveSemaphore = new(1, 1);
    private readonly SemaphoreSlim _cookieSaveSemaphore = new(1, 1);
    private CancellationTokenSource? _validateCts;
    private long _validationGeneration;
    private readonly Lock _validateLock = new();

    private readonly Lock _lock = new();
    private readonly Dictionary<string, string> _cookieMap = new(32, StringComparer.Ordinal);
    private string _cachedHeaderString = "";
    private readonly string _authDataPath;
    private readonly string _cookiePath;

    private string? _profileLoadError;
    public bool HasProfileLoadError => _profileLoadError != null;

    private volatile AuthState _state = new();
    private bool _deleteProfileFile;
    private bool _deleteCookieFile;
    private long _cookieRevocations;
    private long _sessionGeneration;
    internal long SessionGeneration => Volatile.Read(ref _sessionGeneration);
    private long _persistedRevocations;
    public AuthState State => _state;

    public bool IsAuthenticated
    {
        get
        {
            lock (_lock) return _cookieMap.ContainsKey("SAPISID");
        }
    }

    public event Action? OnAuthStateChanged;

    /// <summary>
    /// Initializes the service without file I/O.
    /// File operations are performed in <see cref="InitializeAsync"/>.
    /// </summary>
    public CookieAuthService() : this(G.FilePath.Cookie, G.FilePath.AuthData) { }

    internal CookieAuthService(string cookiePath, string authDataPath)
    {
        _cookiePath = cookiePath;
        _authDataPath = authDataPath;
    }

    /// <summary>
    /// Performs startup file I/O: loading cookies, profile, and one-time migration.
    /// Must be called from <c>App.axaml.cs</c> before <c>LibraryService.InitializeAsync</c>.
    /// </summary>
    public async Task InitializeAsync()
    {
        await LoadCookiesAsync().ConfigureAwait(false);
        await LoadAuthDataAsync().ConfigureAwait(false);
        UpdateStateAuthStatus();
        await MigrateLegacyAuthFileAsync().ConfigureAwait(false);
    }

    private async Task LoadCookiesAsync()
    {
        try
        {
            var (raw, recovered) = await AtomicFile.ReadTextWithFallbackAsync(_cookiePath).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                if (recovered)
                    Log.Warn("[Auth] Recovered auth cookies from backup (.bak)");

                ParseAndSetCookies(raw);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[Auth] Failed to load cookies: {ex.Message}");
        }
    }

    private async Task LoadAuthDataAsync()
    {
        try
        {
            var (text, recovered) = await AtomicFile.ReadTextWithFallbackAsync(_authDataPath).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(text))
            {
                if (recovered)
                    Log.Warn("[Auth] Recovered auth profile from backup (.bak)");

                var loadedState = JsonSerializer.Deserialize(text, AppJsonContext.DefaultPretty.AuthState);
                if (loadedState != null)
                {
                    lock (_lock) _state = loadedState;
                    Log.Info($"[Auth] Profile restored from cache: {State.UserName}");
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            _profileLoadError = ex.Message;
            Log.Error($"[Auth] Failed to load auth data: {ex.Message}");
        }
    }

    private async Task MigrateLegacyAuthFileAsync()
    {
        try
        {
            var legacyPath = Path.Combine(AppContext.BaseDirectory, "auth.json");
            if (!File.Exists(legacyPath)) return;

            if (!File.Exists(_authDataPath) || new FileInfo(_authDataPath).Length == 0)
            {
                // File.Copy: BCL does not provide an async counterpart; Task.Run is redundant for a <10 KB file
                File.Copy(legacyPath, _authDataPath, overwrite: true);
                Log.Info($"[Auth] Migrated auth.json to {_authDataPath}");
                await LoadAuthDataAsync().ConfigureAwait(false);
            }
            File.Delete(legacyPath);
        }
        catch (Exception ex)
        {
            Log.Warn($"[Auth] Failed to migrate legacy auth.json: {ex.Message}");
        }
    }

    /// <summary>
    /// Updates the user profile and raises the authentication change event
    /// only when the data actually changes.
    /// </summary>
    /// <param name="name">User name.</param>
    /// <param name="email">User email.</param>
    /// <param name="avatarUrl">User avatar URL.</param>
    /// <param name="activeGaiaId">Gaia ID of the active account.</param>
    public void UpdateUserProfile(
        string name,
        string email,
        string avatarUrl,
        string activeGaiaId,
        bool forceNotify = false) =>
        TryPublishProfile(null, new(name, email, avatarUrl, activeGaiaId), forceNotify: forceNotify);

    internal readonly record struct ProfileFields(string Name, string Email, string AvatarUrl, string OwnerId);

    /// <summary>Publish all fields of one response only while its session is current.</summary>
    internal bool TryPublishProfile(long? expectedGeneration, ProfileFields? profile,
        List<YoutubeAccountItem>? accounts = null, string? selectedAuthUser = null, bool forceNotify = false)
    {
        bool changed = false;
        lock (_lock)
        {
            if (expectedGeneration is { } generation && generation != _sessionGeneration) return false;
            bool authenticated = _cookieMap.ContainsKey("SAPISID");
            if (!authenticated && _deleteProfileFile) return false;

            var previous = _state;
            var next = previous.Copy();
            if (selectedAuthUser != null && (!string.Equals(previous.AuthUser, selectedAuthUser, StringComparison.Ordinal)
                || (profile is { } selected && !string.Equals(previous.ActiveGaiaId, selected.OwnerId, StringComparison.Ordinal))))
            {
                _sessionGeneration++;
                next.AuthUser = selectedAuthUser;
                changed = true;
            }
            if (accounts != null) next.CachedAccounts = accounts;
            if (profile is { } fields)
            {
                changed |= previous.IsAuthenticated != authenticated
                    || !string.Equals(previous.IsAuthenticated ? previous.UserName : string.Empty, fields.Name, StringComparison.Ordinal)
                    || !string.Equals(previous.UserEmail, fields.Email, StringComparison.Ordinal)
                    || !string.Equals(previous.AvatarUrl, fields.AvatarUrl, StringComparison.Ordinal)
                    || !string.Equals(previous.ActiveGaiaId, fields.OwnerId, StringComparison.Ordinal);
                next.IsAuthenticated = authenticated;
                next.UserName = fields.Name;
                next.UserEmail = fields.Email;
                next.AvatarUrl = fields.AvatarUrl;
                next.ActiveGaiaId = fields.OwnerId;
                next.LastUpdated = DateTime.UtcNow;
                _deleteProfileFile = false;
                if (authenticated) _profileLoadError = null;
            }
            _state = next;
        }
        SaveAuthData();
        if (changed || forceNotify) OnAuthStateChanged?.Invoke();
        return true;
    }

    private void UpdateStateAuthStatus()
    {
        lock (_lock)
        {
            bool currentAuth = _cookieMap.ContainsKey("SAPISID");
            if (_state.IsAuthenticated == currentAuth) return;
            var next = _state.Copy();
            next.IsAuthenticated = currentAuth;
            _state = next;
            if (currentAuth) _deleteProfileFile = false;
        }
        if (!HasProfileLoadError) SaveAuthData();
    }

    /// <summary>
    /// Universal text extractor supporting both flat simpleText format
    /// and complex structures with a runs array.
    /// </summary>
    private static string? GetStringValue(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Undefined) return null;

        // 1. Check for direct simpleText
        if (element.TryGetProperty("simpleText", out var simpleTextProp))
        {
            return simpleTextProp.GetString();
        }

        // 2. Check for formatted runs array
        if (element.TryGetProperty("runs", out var runsProp) && runsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var run in runsProp.EnumerateArray())
            {
                if (run.TryGetProperty("text", out var textProp))
                {
                    return textProp.GetString();
                }
            }
        }

        return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
    }

    /// <summary>
    /// Validates the current session on YouTube servers.
    /// Parses a single switcher response to simultaneously extract the current profile and the list of all multi-account channels.
    /// Automatically terminates the session (Logout) upon receiving a confirmed refusal from Google to avoid infinite 401 errors.
    /// </summary>
    /// <param name="ct">Cancellation token for the asynchronous operation.</param>
    /// <returns>A tuple containing session validity flag, error string, and network error flag in case of failure.</returns>
    public async Task<(bool IsValid, string? Error, bool IsNetworkError)> ValidateSessionAsync(
        CancellationToken ct = default,
        bool applyProfile = true, long? expectedGeneration = null)
    {
        long generation = expectedGeneration ?? SessionGeneration;
        if (generation != SessionGeneration) return (false, "Session changed", false);
        if (!IsAuthenticated)
            return (false, "Not authenticated", false);

        try
        {
            var cookiesHeader = GetCookieHeader();
            var sapisid = GetCookieValue("SAPISID");

            var mainOrigin = "https://www.youtube.com";
            var authHeader = YoutubeHttpHandler.GetAuthHeader(sapisid, mainOrigin);

            // Use the standard GET switcher endpoint
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.youtube.com/getAccountSwitcherEndpoint");
            request.Headers.UserAgent.ParseAdd(YoutubeClientUtils.UaWeb);
            request.Headers.Add("Cookie", cookiesHeader);
            request.Headers.Add("Origin", mainOrigin);
            request.Headers.Add("X-Origin", mainOrigin);
            request.Headers.Add("Referer", mainOrigin + "/");

            if (!string.IsNullOrEmpty(authHeader))
                request.Headers.Add("Authorization", authHeader);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            using var response = await SharedHttpClient.Instance.SendAsync(
                request, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);

            // If an explicit 401 is returned, the session is guaranteed dead. Force logout from account
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                Log.Warn("[Auth] 401 Unauthorized received during session validation. Session expired. Automatically logging out...");
                await LogoutCoreAsync(generation).ConfigureAwait(false);
                return (false, "Unauthorized", false);
            }

            if (response.StatusCode == System.Net.HttpStatusCode.OK)
            {
                if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
                    UpdateCookies(setCookies, generation, out _);

                var rawJson = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);

                // XSSI defense: Strip the )]}' prefix before parsing JSON
                int jsonStart = rawJson.IndexOf('{');
                if (jsonStart >= 0)
                {
                    rawJson = rawJson[jsonStart..];
                }

                using var jsonDoc = JsonDocument.Parse(rawJson);

                var results = new List<YoutubeAccountItem>();
                bool hasActiveAccount = false;
                string? activeName = null, activeEmail = null, activeAvatar = null, activeGaiaId = null;

                // getAccountSwitcherEndpoint wraps the entire InnerTube response in the "data" property
                var dataElement = jsonDoc.RootElement.GetPropertyOrNull("data") ?? jsonDoc.RootElement;

                // Unified parsing of the switcher menu structure
                var menu = dataElement.GetPropertyOrNull("actions")
                    ?.EnumerateArrayOrNull()?.FirstOrDefault()
                    .GetPropertyOrNull("getMultiPageMenuAction")?.GetPropertyOrNull("menu")?.GetPropertyOrNull("multiPageMenuRenderer")
                    ?? dataElement.GetPropertyOrNull("actions")
                    ?.EnumerateArrayOrNull()?.FirstOrDefault()
                    .GetPropertyOrNull("openPopupAction")?.GetPropertyOrNull("popup")?.GetPropertyOrNull("multiPageMenuRenderer");

                // Local function for parsing an individual account wrapper to avoid duplication
                void ProcessWrap(JsonElement wrap, string sectionEmail)
                {
                    var accountItem = wrap.GetPropertyOrNull("accountItem");
                    if (accountItem == null) return;

                    var nameEl = accountItem.Value.GetPropertyOrNull("accountName");
                    var name = nameEl.HasValue ? GetStringValue(nameEl.Value) ?? "Unknown" : "Unknown";

                    var avatar = accountItem.Value.GetPropertyOrNull("accountPhoto")?.GetPropertyOrNull("thumbnails")?.EnumerateArrayOrNull()?.LastOrDefault().GetPropertyOrNull("url")?.GetStringOrNull() ?? "";
                    bool isSelected = accountItem.Value.GetPropertyOrNull("isSelected")?.GetBoolean() ?? false;

                    string gaiaId = "";

                    var handleEl = accountItem.Value.GetPropertyOrNull("channelHandle");
                    string handle = handleEl.HasValue ? GetStringValue(handleEl.Value) ?? "" : "";

                    string parsedAuthUser = AuthState.DefaultAuthUser;

                    var tokens = accountItem.Value.GetPropertyOrNull("serviceEndpoint")?.GetPropertyOrNull("selectActiveIdentityEndpoint")?.GetPropertyOrNull("supportedTokens")?.EnumerateArrayOrNull();
                    if (tokens != null)
                    {
                        foreach (var token in tokens.Value)
                        {
                            var stateToken = token.GetPropertyOrNull("accountStateToken");
                            if (stateToken != null) gaiaId = stateToken.Value.GetPropertyOrNull("obfuscatedGaiaId")?.GetStringOrNull() ?? gaiaId;

                            var signinToken = token.GetPropertyOrNull("accountSigninToken");
                            if (signinToken != null)
                            {
                                var signinUrl = signinToken.Value.GetPropertyOrNull("signinUrl")?.GetStringOrNull();
                                if (!string.IsNullOrEmpty(signinUrl))
                                {
                                    int targetIdx = signinUrl.IndexOf("authuser=", StringComparison.Ordinal);
                                    if (targetIdx >= 0)
                                    {
                                        var remaining = signinUrl[(targetIdx + 9)..];
                                        int ampIdx = remaining.IndexOf('&');
                                        parsedAuthUser = ampIdx >= 0 ? remaining[..ampIdx] : remaining;
                                    }
                                }
                            }
                        }
                    }

                    results.Add(new YoutubeAccountItem
                    {
                        Index = results.Count + 1,
                        Name = name,
                        Email = sectionEmail,
                        AvatarUrl = avatar,
                        GaiaId = gaiaId,
                        Handle = handle,
                        AuthUser = parsedAuthUser,
                        IsSelected = isSelected
                    });

                    if (isSelected)
                    {
                        hasActiveAccount = true;
                        activeName = name;
                        activeEmail = sectionEmail;
                        activeAvatar = avatar;
                        activeGaiaId = gaiaId;
                    }
                }

                var sections = menu?.GetPropertyOrNull("sections")?.EnumerateArrayOrNull();
                if (sections != null)
                {
                    foreach (var section in sections.Value)
                    {
                        var accountSection = section.GetPropertyOrNull("accountSectionListRenderer");
                        if (accountSection == null) continue;

                        string sectionEmail = "";

                        var header = accountSection.Value.GetPropertyOrNull("header");
                        if (header != null)
                        {
                            var googleHeader = header.Value.GetPropertyOrNull("googleAccountHeaderRenderer");
                            if (googleHeader != null)
                            {
                                var emailEl = googleHeader.Value.GetPropertyOrNull("email");
                                sectionEmail = emailEl.HasValue ? GetStringValue(emailEl.Value) ?? "" : "";
                            }
                            else
                            {
                                var itemHeader = header.Value.GetPropertyOrNull("accountItemSectionHeaderRenderer");
                                if (itemHeader != null)
                                {
                                    var titleEl = itemHeader.Value.GetPropertyOrNull("title");
                                    sectionEmail = titleEl.HasValue ? GetStringValue(titleEl.Value) ?? "" : "";
                                }
                            }
                        }

                        var contents = accountSection.Value.GetPropertyOrNull("contents")?.EnumerateArrayOrNull();
                        if (contents == null) continue;

                        foreach (var itemWrap in contents.Value)
                        {
                            var accItemSection = itemWrap.GetPropertyOrNull("accountItemSectionRenderer");
                            var subItems = accItemSection?.GetPropertyOrNull("contents")?.EnumerateArrayOrNull();

                            if (subItems != null)
                            {
                                foreach (var subItemWrap in subItems.Value)
                                {
                                    ProcessWrap(subItemWrap, sectionEmail);
                                }
                            }
                            else
                            {
                                ProcessWrap(itemWrap, sectionEmail);
                            }
                        }
                    }
                }

                if (generation != SessionGeneration) return (false, "Session changed", false);
                if (hasActiveAccount)
                {
                    ProfileFields? profile = applyProfile
                        ? new(activeName ?? "User", activeEmail ?? "", activeAvatar ?? "", activeGaiaId ?? "")
                        : null;
                    return TryPublishProfile(generation, profile, accounts: results)
                        ? (true, null, false) : (false, "Session changed", false);
                }

                // Google successfully returned 200 OK, but it contains no active account (guest menu).
                // This means the session was invalidated by the server. Force logout!
                Log.Warn("[Auth] Validation returned guest configuration. Session expired. Automatically logging out...");
                await LogoutCoreAsync(generation).ConfigureAwait(false);
                return (false, "Session expired or returned guest menu configuration.", false);
            }

            return (false, $"Validation returned status {response.StatusCode}", true);
        }
        catch (OperationCanceledException)
        {
            // External cancellation — rethrow so the caller can distinguish
            // user cancel from internal timeout
            if (ct.IsCancellationRequested)
                throw;

            // Internal CancelAfter(8s) triggered — this is a network timeout, not a user cancel
            Log.Warn("[Auth] Session validation timed out (8s internal deadline)");
            return (false, "Connection timed out", true);
        }
        catch (Exception ex)
        {
            // Important: On network timeouts we do NOT call Logout(),
            // as cookies may still be valid, connection is just temporarily lost.
            Log.Error($"[Auth] Session validation exception: {ex.Message}");
            return (false, ex.Message, true);
        }
    }

    /// <summary>
    /// Sets the active Google multi-session index.
    /// The change event is published only when the value actually changes.
    /// </summary>
    /// <param name="authUser">Active authuser index.</param>
    public void SetAuthUser(string authUser, bool notify = true) => TrySetAuthUser(authUser, null, notify);

    internal long? TrySetAuthUser(string authUser, long? expectedGeneration, bool notify = false)
    {
        long generation;
        lock (_lock)
        {
            if (expectedGeneration is { } expected && _sessionGeneration != expected) return null;
            if (string.Equals(_state.AuthUser, authUser, StringComparison.Ordinal)) return _sessionGeneration;
            generation = ++_sessionGeneration;
            var next = _state.Copy();
            next.AuthUser = authUser;
            _state = next;
        }

        SaveAuthData();
        if (notify)
            OnAuthStateChanged?.Invoke();
        return generation;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string GetCookieHeader()
    {
        lock (_lock) return _cachedHeaderString;
    }

    internal string? GetCookieValue(string key)
    {
        lock (_lock)
            return _cookieMap.TryGetValue(key, out var val) ? val : null;
    }

    /// <summary>
    /// Saves cookies received from the browser extension and updates the authentication state.
    /// <para>
    /// On fresh login (unauth → auth), <see cref="OnAuthStateChanged"/> <b>does not fire</b>,
    /// since <see cref="AuthState.ActiveGaiaId"/> is not set yet and the library's <c>CurrentOwnerId</c>
    /// will return <c>"guest"</c>. Instead, it launches background session validation,
    /// upon completion of which <see cref="UpdateUserProfile"/> sets the correct profile
    /// and fires <see cref="OnAuthStateChanged"/> with the correct owner context.
    /// </para>
    /// </summary>
    public void SaveCookies(string cookies, bool validateInBackground = true) =>
        SaveCookiesAndGetGeneration(cookies, validateInBackground);

    internal long? SaveCookiesAndGetGeneration(string cookies, bool validateInBackground)
    {
        if (string.IsNullOrWhiteSpace(cookies)) return null;

        var span = cookies.AsSpan().Trim().Trim('"');
        if (span.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
            span = span[7..].TrimStart();
        var clean = span.ToString().Replace("\r", "").Replace("\n", "");

        if (!clean.Contains("SAPISID", StringComparison.Ordinal))
        {
            Log.Warn("[Auth] Attempt to save cookies without SAPISID. Ignoring.");
            return null;
        }

        bool wasAuthenticated;
        lock (_lock)
        {
            wasAuthenticated = _cookieMap.ContainsKey("SAPISID");
        }

        long generation = ParseAndSetCookies(clean);
        SaveCookiesToFile();
        UpdateStateAuthStatus();

        bool isFreshLogin = !wasAuthenticated && IsAuthenticated;

        if (isFreshLogin)
        {
            if (validateInBackground)
            {
                // Fresh login: ActiveGaiaId is not set yet → CurrentOwnerId = "guest".
                // Do NOT fire OnAuthStateChanged — otherwise LibraryService hydrates for "guest".
                // Launch background validation → UpdateUserProfile → OnAuthStateChanged with correct GaiaId.
                Log.Info("[Auth] Fresh authentication detected. Deferring auth state notification until profile is validated.");
                _ = ValidateAndNotifyAsync(generation);
            }
        }
        else if (validateInBackground)
        {
            // Cookie update for an existing session — profile is already set
            OnAuthStateChanged?.Invoke();
        }

        Log.Info($"[Auth] Cookies saved. Fresh login: {isFreshLogin}.");
        return generation;
    }

    /// <summary>
    /// Performs deferred session validation after a fresh login.
    /// Previous pending call is canceled via <see cref="_validateCts"/>.
    /// On network error, displays an informative notification to the user.
    /// </summary>
    private async Task ValidateAndNotifyAsync(long generation)
    {
        var cts = TryBeginValidation(generation);
        if (cts is null) return;

        try
        {
            var (_, error, isNetworkError) = await ValidateSessionAsync(cts.Token, expectedGeneration: generation).ConfigureAwait(false);
            if (isNetworkError && !cts.IsCancellationRequested)
                PublishValidationFailure(generation, error);
            // Successful profile publication and confirmed logout already raise OnAuthStateChanged.
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
                PublishValidationFailure(generation, ex.Message);
        }
        finally { FinishValidation(cts); }
    }

    private CancellationTokenSource? TryBeginValidation(long generation)
    {
        lock (_validateLock)
        {
            if (generation != SessionGeneration) return null;
            _validateCts?.Cancel();
            _validationGeneration = generation;
            return _validateCts = new CancellationTokenSource();
        }
    }

    private void FinishValidation(CancellationTokenSource cts)
    {
        lock (_validateLock)
        {
            if (ReferenceEquals(_validateCts, cts)) _validateCts = null;
            cts.Dispose();
        }
    }

    private bool PublishValidationFailure(long generation, string? error)
    {
        lock (_lock)
        {
            if (generation != _sessionGeneration) return false;
            _profileLoadError = error;
        }
        Log.Warn("[Auth] Deferred session validation failed. Firing fallback auth state change.");
        OnAuthStateChanged?.Invoke();
        return true;
    }

    public bool UpdateCookies(IEnumerable<string> setCookieHeaders) => UpdateCookies(setCookieHeaders, null, out _);

    internal bool UpdateCookies(IEnumerable<string> setCookieHeaders, long? expectedGeneration, out bool receivedNewValue)
    {
        receivedNewValue = false;
        bool changed = false;
        bool revokedSession;
        long invalidationGeneration = 0;
        lock (_lock)
        {
            if (expectedGeneration is { } expected && expected != _sessionGeneration) return false;
            bool authenticated = _cookieMap.ContainsKey("SAPISID");
            var map = _cookieMap.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (var header in setCookieHeaders)
            {
                var field = header.AsSpan();
                int separator = field.IndexOf(';');
                if (separator >= 0) field = field[..separator];
                int equals = field.IndexOf('=');
                if (equals <= 0) continue;

                var key = field[..equals].Trim();
                if (key.IsEmpty) continue;
                var value = field[(equals + 1)..].Trim();
                if (value.IsEmpty || value.Equals("deleted", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("expired", StringComparison.OrdinalIgnoreCase))
                {
                    if (map.Remove(key))
                    {
                        _cookieRevocations++;
                        if (key.SequenceEqual("SAPISID")) _deleteCookieFile = true;
                        changed = true;
                    }
                }
                else if (!map.TryGetValue(key, out var existing) || !value.SequenceEqual(existing))
                {
                    map[key] = value.ToString();
                    if (key.SequenceEqual("SAPISID")) _deleteCookieFile = false;
                    receivedNewValue = true;
                    changed = true;
                }
            }

            revokedSession = authenticated && !_cookieMap.ContainsKey("SAPISID");
            if (revokedSession)
            {
                ClearSessionLocked();
                invalidationGeneration = _sessionGeneration;
                receivedNewValue = false;
            }
            else if (changed) RebuildHeaderString();
        }

        if (revokedSession)
        {
            CancelValidationBefore(invalidationGeneration);
            SaveCookiesToFile();
            SaveAuthData();
            OnAuthStateChanged?.Invoke();
        }
        else if (changed)
        {
            SaveCookiesToFile();
            UpdateStateAuthStatus();
        }
        return changed;
    }

    /// <summary>Synchronous compatibility for startup / recovery code outside the UI.</summary>
    public void Logout() => LogoutAsync().GetAwaiter().GetResult();

    /// <summary>Closes the session immediately, then waits for serialized removal of persisted state.</summary>
    public Task LogoutAsync() => LogoutCoreAsync(null);

    internal Task LogoutIfCurrentAsync(long generation) => LogoutCoreAsync(generation);

    private async Task LogoutCoreAsync(long? expectedGeneration)
    {
        long invalidationGeneration;
        lock (_lock)
        {
            if (expectedGeneration is { } expected && expected != _sessionGeneration) return;
            ClearSessionLocked();
            invalidationGeneration = _sessionGeneration;
        }
        CancelValidationBefore(invalidationGeneration);
        var removal = Task.WhenAll(WriteCookiesToFileAsync(throwOnFailure: true), WriteAuthDataAsync(throwOnFailure: true));
        try { OnAuthStateChanged?.Invoke(); }
        finally { await removal.ConfigureAwait(false); }
    }

    private void ClearSessionLocked()
    {
        _sessionGeneration++;
        _cookieMap.Clear();
        _cachedHeaderString = "";
        _cookieRevocations++;
        _deleteCookieFile = true;
        _state = new AuthState();
        _deleteProfileFile = true;
    }

    private void CancelValidationBefore(long generation)
    {
        lock (_validateLock)
        {
            if (_validationGeneration >= generation) return;
            _validateCts?.Cancel();
            _validateCts = null;
        }
    }

    private long ParseAndSetCookies(string raw)
    {
        lock (_lock)
        {
            _sessionGeneration++;
            _cookieMap.Clear();
            var remaining = raw.AsSpan();

            while (remaining.Length > 0)
            {
                int semicolonIdx = remaining.IndexOf(';');
                ReadOnlySpan<char> part;

                if (semicolonIdx >= 0)
                {
                    part = remaining[..semicolonIdx];
                    remaining = remaining[(semicolonIdx + 1)..];
                }
                else
                {
                    part = remaining;
                    remaining = [];
                }

                int equalIdx = part.IndexOf('=');
                if (equalIdx <= 0) continue;

                var key = part[..equalIdx].Trim();
                var value = part[(equalIdx + 1)..].Trim();

                if (key.Length > 0)
                    _cookieMap[key.ToString()] = value.ToString();
            }

            if (_cookieMap.ContainsKey("SAPISID")) _deleteCookieFile = false;
            RebuildHeaderString();
            return _sessionGeneration;
        }
    }

    private void RebuildHeaderString()
    {
        if (_cookieMap.Count == 0)
        {
            _cachedHeaderString = "";
            return;
        }

        int estimatedLen = _cookieMap.Count * 40;
        var sb = new StringBuilder(estimatedLen);

        foreach (var kvp in _cookieMap)
        {
            if (sb.Length > 0) sb.Append("; ");
            sb.Append(kvp.Key);
            sb.Append('=');
            sb.Append(kvp.Value);
        }

        _cachedHeaderString = sb.ToString();
    }

    // --- Non-blocking Save ---

    private void SaveAuthData() => _ = WriteAuthDataAsync();

    private async Task WriteAuthDataAsync(bool throwOnFailure = false)
    {
        await _authSaveSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            AuthState? snapshot;
            lock (_lock) snapshot = _deleteProfileFile ? null : _state;
            if (snapshot is null)
            {
                DeleteSessionFile(_authDataPath);
                return;
            }
            string json = JsonSerializer.Serialize(snapshot, AppJsonContext.DefaultPretty.AuthState);
            await AtomicFile.WriteTextAsync(_authDataPath, json, createBackup: false).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error($"[Auth] Failed to save auth data: {ex.Message}");
            if (throwOnFailure) throw;
        }
        finally
        {
            _authSaveSemaphore.Release();
        }
    }

    private void SaveCookiesToFile() => _ = WriteCookiesToFileAsync();

    private async Task WriteCookiesToFileAsync(bool throwOnFailure = false)
    {
        await _cookieSaveSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            // Snapshot only after entering the writer. An older queued save can never resurrect a revoked value.
            string? content;
            long revocations;
            lock (_lock)
            {
                content = _cookieMap.ContainsKey("SAPISID") ? _cachedHeaderString : null;
                if (content is null && !_deleteCookieFile) return;
                revocations = _cookieRevocations;
            }
            if (content is null)
            {
                DeleteSessionFile(_cookiePath);
            }
            else
            {
                bool revoked = revocations != _persistedRevocations;
                if (revoked) DeleteIfPresent(_cookiePath + ".bak");
                await AtomicFile.WriteTextAsync(_cookiePath, content, createBackup: !revoked).ConfigureAwait(false);
            }
            _persistedRevocations = revocations;
        }
        catch (Exception ex)
        {
            Log.Error($"[Auth] Failed to save updated cookies: {ex.Message}");
            if (throwOnFailure) throw;
        }
        finally
        {
            _cookieSaveSemaphore.Release();
        }
    }

    private static void DeleteSessionFile(string path)
    {
        // Remove the fallback first, so a restart cannot restore stale credentials from it.
        DeleteIfPresent(path + ".bak");
        DeleteIfPresent(path);
    }

    private static void DeleteIfPresent(string path)
    {
        try { File.Delete(path); }
        catch (DirectoryNotFoundException) { }
        catch (FileNotFoundException) { }
    }
}
