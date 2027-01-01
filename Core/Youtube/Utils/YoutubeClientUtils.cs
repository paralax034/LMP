using System.Globalization;
using System.Runtime.CompilerServices;
namespace LMP.Core.Youtube.Utils;

/// <summary>
/// Centralized string identifiers for InnerTube API clients.
/// </summary>
internal static class YoutubeClientNames
{
	public const string AndroidVr = "ANDROID_VR";
	public const string AndroidMusic = "ANDROID_MUSIC";
	public const string WebRemix = "WEB_REMIX";
	public const string Web = "WEB";
	public const string TvSamsung = "TVHTML5";
	public const string VisionOs = "VISIONOS";
	public const string Tv = "TVHTML5_SIMPLY_EMBEDDED_PLAYER";
	public const string Ios = "IOS";
	public const string AndroidTestSuite = "ANDROID_TESTSUITE";
}

internal static class YoutubeClientUtils
{
	public static YoutubeClientProfile CurrentProfile { get; set; } = YoutubeClientProfile.AndroidVR;

	private const string DefaultVisitorData = "CgtsZG1ySnZiQUkSbyiMjuGSBg%3D%3D";

	/// <summary>
	/// Suppression time for repeated requests to <c>sw.js_data</c> after a network failure (ms),
	/// during which the fallback <see cref="DefaultVisitorData"/> is used.
	/// </summary>
	private const long VisitorDataFailureCooldownMs = 60_000;

	/// <summary>
	/// Maximum time to wait for a response from <c>sw.js_data</c> when resolving VisitorData.
	/// </summary>
	private static readonly TimeSpan SwDataFetchTimeout = TimeSpan.FromSeconds(5);

	private static string _visitorData = DefaultVisitorData;
	private static long _lastFailedFetchTick;
	private static long _visitorDataGeneration;
	private static Task<string>? _fetchTask;
	private static string _guestVisitorData = DefaultVisitorData;
	private static long _lastGuestFailedFetchTick;
	private static long _guestVisitorDataGeneration;
	private static Task<string>? _guestFetchTask;
	private static CookieAuthService? _authService;
	private static Func<HttpClient>? _httpClientProvider;
	private static Func<bool>? _vpnActiveCheck;
	private static readonly Lock _visitorDataLock = new();
	private static readonly Lock _guestVisitorDataLock = new();

	private const string InvariantHlJson = "\"en\"";
	private const string InvariantGlJson = "\"US\"";

	/// <summary>
	/// Declarative capability profile for an InnerTube player client.
	/// Single source of truth replacing scattered client-name switches.
	/// </summary>
	internal readonly record struct ClientCapabilities(
		bool IsGuest,
		bool UsesPerClientCooldown,
		bool SkipPoToken,
		bool RequiresNTokenDecryption,
		bool RequiresSts,
		bool SetsVisitorDataOption);

	private const string YoutubeReferer = YoutubeHttpHandler.YoutubeOrigin + "/";
	private const string MusicReferer = YoutubeHttpHandler.MusicOrigin + "/";

	/// <summary>
	/// Returns the capability descriptor for an InnerTube player client.
	/// </summary>
	internal static ClientCapabilities GetClientCapabilities(string clientName) => clientName switch
	{
		YoutubeClientNames.WebRemix => new(IsGuest: false, UsesPerClientCooldown: false, SkipPoToken: false, RequiresNTokenDecryption: true, RequiresSts: true, SetsVisitorDataOption: true),
		YoutubeClientNames.Web => new(IsGuest: false, UsesPerClientCooldown: false, SkipPoToken: false, RequiresNTokenDecryption: true, RequiresSts: true, SetsVisitorDataOption: true),
		YoutubeClientNames.TvSamsung => new(IsGuest: true, UsesPerClientCooldown: true, SkipPoToken: true, RequiresNTokenDecryption: true, RequiresSts: true, SetsVisitorDataOption: true),
		YoutubeClientNames.VisionOs => new(IsGuest: true, UsesPerClientCooldown: true, SkipPoToken: true, RequiresNTokenDecryption: false, RequiresSts: false, SetsVisitorDataOption: false),
		YoutubeClientNames.AndroidVr => new(IsGuest: true, UsesPerClientCooldown: true, SkipPoToken: true, RequiresNTokenDecryption: false, RequiresSts: false, SetsVisitorDataOption: false),
		YoutubeClientNames.Tv => new(IsGuest: true, UsesPerClientCooldown: false, SkipPoToken: false, RequiresNTokenDecryption: true, RequiresSts: true, SetsVisitorDataOption: false),
		YoutubeClientNames.Ios or YoutubeClientNames.AndroidMusic or YoutubeClientNames.AndroidTestSuite =>
			new(IsGuest: true, UsesPerClientCooldown: false, SkipPoToken: false, RequiresNTokenDecryption: false, RequiresSts: false, SetsVisitorDataOption: false),
		_ => default
	};

	/// <summary>
	/// Returns <c>true</c> for guest/unauthenticated player clients that must never receive
	/// authenticated cookies or account-bound <see cref="VisitorData"/>.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static bool IsGuestStreamClient(string clientName) =>
		GetClientCapabilities(clientName).IsGuest;

	/// <summary>
	/// Indicates whether a VPN/TUN route is active according to the network manager.
	/// </summary>
	public static bool IsVpnActive => _vpnActiveCheck?.Invoke() ?? false;

	/// <summary>
	/// Initializes the static provider of auth cookies, HTTP client, and VPN detector for VisitorData and client selection.
	/// </summary>
	public static void Initialize(
		CookieAuthService authService,
		Func<HttpClient>? httpClientProvider = null,
		Func<bool>? vpnActiveCheck = null)
	{
		_authService = authService;
		_httpClientProvider = httpClientProvider;
		_vpnActiveCheck = vpnActiveCheck;
	}

	internal static (CookieAuthService? Auth, Func<HttpClient>? HttpProvider, Func<bool>? VpnCheck) CaptureProvidersForTest() =>
		(_authService, _httpClientProvider, _vpnActiveCheck);

	internal static void RestoreProvidersForTest(
		(CookieAuthService? Auth, Func<HttpClient>? HttpProvider, Func<bool>? VpnCheck) snapshot)
	{
		_authService = snapshot.Auth;
		_httpClientProvider = snapshot.HttpProvider;
		_vpnActiveCheck = snapshot.VpnCheck;
	}

	/// <summary>
	/// Unified, globally synchronized VisitorData token for authenticated web YouTube clients.
	/// Prevents duplicate network requests to sw.js_data on hot playback paths.
	/// </summary>
	public static string VisitorData
	{
		get { lock (_visitorDataLock) return _visitorData; }
		set
		{
			if (string.IsNullOrWhiteSpace(value)) return;
			lock (_visitorDataLock)
			{
				_visitorData = value;
				_lastFailedFetchTick = 0;
			}
		}
	}

	/// <summary>
	/// Isolated anonymous VisitorData token for guest stream clients (VISIONOS, TVHTML5, ANDROID_VR, etc.).
	/// Never populated from authenticated cookies so account A/B experiments (e.g. SABR/fexp 60s cutoff)
	/// cannot leak into guest playback URLs.
	/// </summary>
	public static string GuestVisitorData
	{
		get { lock (_guestVisitorDataLock) return _guestVisitorData; }
		set
		{
			if (string.IsNullOrWhiteSpace(value)) return;
			lock (_guestVisitorDataLock)
			{
				_guestVisitorData = value;
				_lastGuestFailedFetchTick = 0;
			}
		}
	}

	/// <summary>
	/// Resets both authenticated and guest VisitorData caches and clears any in-flight fetches.
	/// Call on account transition, network rebuild, or route change.
	/// </summary>
	public static void InvalidateVisitorData()
	{
		lock (_visitorDataLock)
		{
			_visitorDataGeneration++;
			_visitorData = DefaultVisitorData;
			_lastFailedFetchTick = 0;
			_fetchTask = null;
		}

		lock (_guestVisitorDataLock)
		{
			_guestVisitorDataGeneration++;
			_guestVisitorData = DefaultVisitorData;
			_lastGuestFailedFetchTick = 0;
			_guestFetchTask = null;
		}
	}

	/// <summary>
	/// Ensures the presence of fresh VisitorData.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <paramref name="ct"/> is used to cancel **waiting** for the result,
	/// but does not cancel the network request itself — the fetch lives independently of the calling operation.
	/// This prevents a situation where cancelling a single track corrupts the global VisitorData cache.
	/// </para>
	/// </remarks>
	/// <param name="forceRefresh">Forces a refresh even if an up-to-date value exists.</param>
	/// <param name="ct">Cancellation token for waiting.</param>
	public static Task<string> EnsureVisitorDataAsync(bool forceRefresh = false, CancellationToken ct = default)
	{
		lock (_visitorDataLock)
		{
			if (!forceRefresh && !string.Equals(_visitorData, DefaultVisitorData, StringComparison.Ordinal))
				return Task.FromResult(_visitorData);

			// If there was a recent network error fetching sw.js_data, immediately return DefaultVisitorData,
			// without blocking each /player request for an extra 5-10 second timeout.
			long now = Environment.TickCount64;
			if (!forceRefresh && _lastFailedFetchTick != 0 && (now - _lastFailedFetchTick) < VisitorDataFailureCooldownMs)
				return Task.FromResult(_visitorData);

			// Reuse active pending task — deduplication of concurrent calls
			if (!forceRefresh && _fetchTask is { IsCompleted: false } activeTask)
				return ct.CanBeCanceled ? activeTask.WaitAsync(ct) : activeTask;

			// Replace completed task (including faulted/cancelled) with a new one
			long expectedGen = _visitorDataGeneration;
			_fetchTask = FetchVisitorDataInternalAsync(expectedGen, CancellationToken.None);
			return ct.CanBeCanceled ? _fetchTask.WaitAsync(ct) : _fetchTask;
		}
	}

	/// <summary>
	/// Ensures the presence of a fresh anonymous VisitorData token fetched without cookies.
	/// </summary>
	/// <remarks>
	/// Concurrent callers (including concurrent <paramref name="forceRefresh"/> requests) share the single in-flight fetch.
	/// </remarks>
	/// <param name="forceRefresh">Forces a refresh even if a cached anonymous token exists.</param>
	/// <param name="ct">Cancellation token for waiting.</param>
	public static Task<string> EnsureGuestVisitorDataAsync(bool forceRefresh = false, CancellationToken ct = default)
	{
		lock (_guestVisitorDataLock)
		{
			if (!forceRefresh && !string.Equals(_guestVisitorData, DefaultVisitorData, StringComparison.Ordinal))
				return Task.FromResult(_guestVisitorData);

			long now = Environment.TickCount64;
			if (!forceRefresh && _lastGuestFailedFetchTick != 0 && (now - _lastGuestFailedFetchTick) < VisitorDataFailureCooldownMs)
				return Task.FromResult(_guestVisitorData);

			// Share any active in-flight fetch even for concurrent forceRefresh callers.
			if (_guestFetchTask is { IsCompleted: false } activeTask)
				return ct.CanBeCanceled ? activeTask.WaitAsync(ct) : activeTask;

			long expectedGen = _guestVisitorDataGeneration;
			_guestFetchTask = FetchGuestVisitorDataInternalAsync(expectedGen, CancellationToken.None);
			return ct.CanBeCanceled ? _guestFetchTask.WaitAsync(ct) : _guestFetchTask;
		}
	}

	/// <summary>
	/// Centralized method for executing network requests to sw.js_data.
	/// Returns VisitorData and new cookie headers for the session.
	/// </summary>
	public static async Task<(string? VisitorData, IEnumerable<string>? SetCookieHeaders, bool IsSuccess)> FetchSwDataAsync(
		string? cookiesHeader, CancellationToken ct)
	{
		try
		{
			using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.youtube.com/sw.js_data")
			{
				Version = System.Net.HttpVersion.Version11 // Exclude slow HTTP/3 UDP handshakes at startup
			};
			request.Headers.TryAddWithoutValidation("User-Agent", UaWeb);
			request.Headers.TryAddWithoutValidation("Referer", YoutubeReferer);

			if (!string.IsNullOrEmpty(cookiesHeader))
			{
				request.Headers.TryAddWithoutValidation("Cookie", cookiesHeader);
			}

			using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
			cts.CancelAfter(SwDataFetchTimeout);

			var client = _httpClientProvider?.Invoke() ?? SharedHttpClient.Instance;

			using var response = await client.SendAsync(
					request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);

			if (!response.IsSuccessStatusCode)
			{
				return (null, null, false);
			}

			using var buffer = new InnerTubeStreamBuffer(16 * 1024);
			await using (var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
			{
				await buffer.ReadAllAsync(stream, cts.Token).ConfigureAwait(false);
			}

			var memory = buffer.WrittenMemory;
			if (memory.Span.StartsWith(")]}'"u8))
				memory = memory[4..];

			using var doc = System.Text.Json.JsonDocument.Parse(memory);
			var value = doc.RootElement[0][2][0][0][13].GetStringOrNull();

			response.Headers.TryGetValues("Set-Cookie", out var setCookies);

			return (value, setCookies, true);
		}
		catch (Exception ex)
		{
			Log.Warn($"[YoutubeClientUtils] Failed to fetch sw.js_data: {ex.Message}");
			return (null, null, false);
		}
	}

	private static async Task<string> FetchVisitorDataInternalAsync(long expectedGeneration, CancellationToken ct)
	{
		var auth = _authService;
		long? generation = auth?.SessionGeneration;
		long expectedGuestGen;
		lock (_guestVisitorDataLock)
			expectedGuestGen = _guestVisitorDataGeneration;

		var cookies = auth?.GetCookieHeader();
		var (visitorData, setCookies, isSuccess) = await FetchSwDataAsync(cookies, ct).ConfigureAwait(false);

		if (isSuccess && !string.IsNullOrWhiteSpace(visitorData))
		{
			lock (_visitorDataLock)
			{
				if (_visitorDataGeneration != expectedGeneration)
					return _visitorData;

				_visitorData = visitorData;
				_lastFailedFetchTick = 0;
			}

			if (setCookies != null && auth != null)
			{
				auth.UpdateCookies(setCookies, generation, out _);
			}

			// Avoid a duplicate anonymous /sw.js_data fetch when the session itself is unauthenticated.
			if (string.IsNullOrEmpty(cookies))
			{
				lock (_guestVisitorDataLock)
				{
					if (_guestVisitorDataGeneration == expectedGuestGen
						&& string.Equals(_guestVisitorData, DefaultVisitorData, StringComparison.Ordinal))
					{
						_guestVisitorData = visitorData;
						_lastGuestFailedFetchTick = 0;
					}
				}
			}

			return visitorData;
		}

		lock (_visitorDataLock)
		{
			if (_visitorDataGeneration == expectedGeneration)
				_lastFailedFetchTick = Environment.TickCount64;
			return _visitorData;
		}
	}

	private static async Task<string> FetchGuestVisitorDataInternalAsync(long expectedGeneration, CancellationToken ct)
	{
		// Strictly anonymous: never send cookies or persist Set-Cookie headers.
		var (visitorData, _, isSuccess) = await FetchSwDataAsync(cookiesHeader: null, ct).ConfigureAwait(false);

		if (isSuccess && !string.IsNullOrWhiteSpace(visitorData))
		{
			lock (_guestVisitorDataLock)
			{
				if (_guestVisitorDataGeneration != expectedGeneration)
					return _guestVisitorData;

				_guestVisitorData = visitorData;
				_lastGuestFailedFetchTick = 0;
			}
			return visitorData;
		}

		lock (_guestVisitorDataLock)
		{
			if (_guestVisitorDataGeneration == expectedGeneration)
				_lastGuestFailedFetchTick = Environment.TickCount64;
			return _guestVisitorData;
		}
	}

	// User-Agents
	public const string UaVr = "com.google.android.apps.youtube.vr.oculus/1.61.48 (Linux; U; Android 12; en_US; Quest 3; Build/SQ3A.220605.009.A1; Cronet/132.0.6808.3)";
	public const string UaTv = "Mozilla/5.0 (PlayStation; PlayStation 4/12.02) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/15.4 Safari/605.1.15";
	public const string UaTvSamsung = "Mozilla/5.0 (SMART-TV; LINUX; Tizen 7.0) AppleWebKit/537.36 (KHTML, like Gecko) 94.0.4606.31/7.0 TV Safari/537.36";
	public const string UaVisionOs = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/26.0 Safari/605.1.15";
	public const string UaWeb = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36";
	public const string UaWebRemix = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36";
	public const string UaAndroidMusic = "com.google.android.apps.youtube.music/7.27.52 (Linux; U; Android 14; en_US; Pixel 8 Pro; Build/AP2A.240805.005)";
	public const string UaIos = "com.google.ios.youtube/20.10.4 (iPhone16,2; U; CPU iOS 18_2 like Mac OS X;)";

	public static string UserAgent => CurrentProfile switch
	{
		YoutubeClientProfile.AndroidVR => UaVr,
		YoutubeClientProfile.TV => UaTv,
		YoutubeClientProfile.Web => UaWeb,
		YoutubeClientProfile.WebRemix => UaWebRemix,
		_ => UaWebRemix
	};

	public static bool RequiresAuth => CurrentProfile is YoutubeClientProfile.Web or YoutubeClientProfile.WebRemix;

	/// <summary>
	/// Default clients for retrieving stream URLs (guest and authenticated).
	/// TVHTML5 and VISIONOS require no PoToken and are the most stable 2026 audio transports;
	/// ANDROID_VR acts as a mobile fallback, followed by WEB_REMIX and WEB.
	/// </summary>
	public static readonly string[] StreamFallbackClientsDefault =
	[
		YoutubeClientNames.TvSamsung,
		YoutubeClientNames.VisionOs,
		YoutubeClientNames.AndroidVr,
		YoutubeClientNames.WebRemix,
		YoutubeClientNames.Web,
	];

	/// <summary>
	/// Stream fallback when WEB_REMIX is explicitly prioritized (e.g. warmed BotGuard context).
	/// </summary>
	public static readonly string[] StreamFallbackClientsWebPriority =
	[
		YoutubeClientNames.WebRemix,
		YoutubeClientNames.TvSamsung,
		YoutubeClientNames.VisionOs,
		YoutubeClientNames.AndroidVr,
		YoutubeClientNames.Web,
	];

	/// <summary>
	/// Returns a list of clients for retrieving stream URLs taking into account explicit WEB_REMIX priority.
	/// </summary>
	public static string[] GetStreamFallbackClients(bool isAuthenticated, bool preferWebRemix = false)
	{
		_ = isAuthenticated;
		return preferWebRemix ? StreamFallbackClientsWebPriority : StreamFallbackClientsDefault;
	}

	/// <summary>
	/// Backward compatibility — without authorization context.
	/// </summary>
	public static string[] StreamFallbackClients => StreamFallbackClientsDefault;

	/// <summary>
	/// Client ordering after CDN HTTP 403 on previously issued URLs.
	/// TVHTML5 and VISIONOS come first (no PoToken), followed by WEB, WEB_REMIX, and ANDROID_VR last.
	/// </summary>
	public static readonly string[] StreamFallbackClientsAfterCdnForbidden =
	[
		YoutubeClientNames.TvSamsung,
		YoutubeClientNames.VisionOs,
		YoutubeClientNames.Web,
		YoutubeClientNames.WebRemix,
		YoutubeClientNames.AndroidVr,
	];

	/// <summary>
	/// Returns the fallback chain after CDN 403 excluding clients whose URLs for this track have already been rejected by the CDN.
	/// </summary>
	/// <param name="excludedClients">API names of clients (<c>c</c> parameter value in stream URL) that received CDN 403.</param>
	/// <returns>A new array of clients in order of priority; empty if all are excluded.</returns>
	public static string[] GetStreamFallbackClientsAfterCdnForbidden(IReadOnlyList<string> excludedClients)
	{
		ArgumentNullException.ThrowIfNull(excludedClients);

		var result = new List<string>(StreamFallbackClientsAfterCdnForbidden.Length);
		foreach (var client in StreamFallbackClientsAfterCdnForbidden)
		{
			bool isExcluded = false;
			for (int i = 0; i < excludedClients.Count; i++)
			{
				if (string.Equals(excludedClients[i], client, StringComparison.OrdinalIgnoreCase))
				{
					isExcluded = true;
					break;
				}
			}

			if (!isExcluded)
				result.Add(client);
		}

		return result.ToArray();
	}

	/// <summary>
	/// Returns the string identifier of the client for YouTube API.
	/// Enum.ToString() yields "AndroidVR", whereas the API expects "ANDROID_VR" — direct
	/// conversion via switch prevents errors when adding new clients.
	/// </summary>
	public static string GetClientApiName(YoutubeClientProfile profile) => profile switch
	{
		YoutubeClientProfile.AndroidVR => YoutubeClientNames.AndroidVr,
		YoutubeClientProfile.AndroidMusic => YoutubeClientNames.AndroidMusic,
		YoutubeClientProfile.WebRemix => YoutubeClientNames.WebRemix,
		YoutubeClientProfile.Web => YoutubeClientNames.Web,
		YoutubeClientProfile.TV => YoutubeClientNames.Tv,
		YoutubeClientProfile.Ios => YoutubeClientNames.Ios,
		_ => YoutubeClientNames.WebRemix,
	};

	/// <summary>
	/// Configures specific InnerTube API headers for the outgoing player request.
	/// </summary>
	public static void ConfigurePlayerRequest(HttpRequestMessage request, string clientName, string? visitorData = null)
	{
		request.Headers.TryAddWithoutValidation("User-Agent", GetUserAgentForClient(clientName));

		(string origin, string referer, string name, string version)? webProfile = clientName switch
		{
			YoutubeClientNames.Web => (YoutubeHttpHandler.YoutubeOrigin, YoutubeReferer, YoutubeHttpHandler.WebClientName, YoutubeHttpHandler.WebClientVersion),
			YoutubeClientNames.WebRemix => (YoutubeHttpHandler.MusicOrigin, MusicReferer, YoutubeHttpHandler.MusicClientName, YoutubeHttpHandler.MusicClientVersion),
			YoutubeClientNames.TvSamsung => (YoutubeHttpHandler.YoutubeOrigin, YoutubeReferer, YoutubeHttpHandler.TvClientName, YoutubeHttpHandler.TvClientVersion),
			_ => null
		};

		if (webProfile is var (origin, referer, name, version))
		{
			request.Headers.TryAddWithoutValidation("Origin", origin);
			request.Headers.TryAddWithoutValidation("Referer", referer);
			request.Headers.TryAddWithoutValidation("X-YouTube-Client-Name", name);
			request.Headers.TryAddWithoutValidation("X-YouTube-Client-Version", version);
			request.Headers.TryAddWithoutValidation("X-Goog-Api-Format-Version", YoutubeHttpHandler.ApiFormatVersion);
			if (!string.IsNullOrEmpty(visitorData))
			{
				request.Headers.Remove("X-Goog-Visitor-Id");
				request.Headers.TryAddWithoutValidation("X-Goog-Visitor-Id", visitorData);
			}
		}
	}

	/// <summary>
	/// Returns the player endpoint URL for the specified client.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static string GetPlayerEndpoint(string clientName)
	{
		var origin = string.Equals(clientName, YoutubeClientNames.WebRemix, StringComparison.Ordinal)
			? YoutubeHttpHandler.MusicOrigin
			: YoutubeHttpHandler.YoutubeOrigin;

		return origin + "/youtubei/v1/player?prettyPrint=false";
	}

	/// <summary>
	/// Generates the player context for the current client profile.
	/// </summary>
	public static string GeneratePlayerContext(string videoId, string? visitorData)
	{
		return GeneratePlayerContextForClient(
			GetClientApiName(CurrentProfile),
			videoId,
			visitorData);
	}

	/// <summary>
	/// Generates context for a specific client with minimal string allocations.
	/// </summary>
	public static string GeneratePlayerContextForClient(string clientName, string videoId, string? visitorData, string? signatureTimestamp = null)
	{
		var vidJson = Json.Serialize(videoId);
		var vdJson = Json.Serialize(visitorData);

		var playbackContextJson = signatureTimestamp != null
			? $@", ""playbackContext"": {{ ""contentPlaybackContext"": {{ ""signatureTimestamp"": {Json.Serialize(signatureTimestamp)} }} }}"
			: "";

		return clientName switch
		{
			YoutubeClientNames.WebRemix => $$"""
			{
				"videoId": {{vidJson}},
				"contentCheckOk": true,
				"racyCheckOk": true,
				"context": {
					"client": {
						"clientName": "WEB_REMIX",
						"clientVersion": "{{YoutubeHttpHandler.MusicClientVersion}}",
						"visitorData": {{vdJson}},
						"hl": {{InvariantHlJson}},
						"gl": {{InvariantGlJson}},
						"utcOffsetMinutes": 0
					}
				}{{playbackContextJson}}
			}
			""",

			YoutubeClientNames.AndroidVr => $$"""
			{
				"videoId": {{vidJson}},
				"contentCheckOk": true,
				"racyCheckOk": true,
				"context": {
					"client": {
						"clientName": "ANDROID_VR",
						"clientVersion": "1.61.48",
						"deviceMake": "Oculus",
						"deviceModel": "Quest 3",
						"osName": "Android",
						"osVersion": "12",
						"androidSdkVersion": "32",
						"platform": "MOBILE",
						"visitorData": {{vdJson}},
						"hl": {{InvariantHlJson}},
						"gl": {{InvariantGlJson}},
						"utcOffsetMinutes": 0
					}
				}
			}
			""",

			YoutubeClientNames.AndroidMusic => $$"""
			{
				"videoId": {{vidJson}},
				"contentCheckOk": true,
				"racyCheckOk": true,
				"context": {
					"client": {
						"clientName": "ANDROID_MUSIC",
						"clientVersion": "7.27.52",
						"androidSdkVersion": "34",
						"osName": "Android",
						"osVersion": "14",
						"platform": "MOBILE",
						"visitorData": {{vdJson}},
						"hl": {{InvariantHlJson}},
						"gl": {{InvariantGlJson}},
						"utcOffsetMinutes": 0
					}
				}
			}
			""",

			YoutubeClientNames.Web => $$"""
			{
				"videoId": {{vidJson}},
				"contentCheckOk": true,
				"racyCheckOk": true,
				"context": {
					"client": {
						"clientName": "WEB",
						"clientVersion": "{{YoutubeHttpHandler.WebClientVersion}}",
						"visitorData": {{vdJson}},
						"hl": {{InvariantHlJson}},
						"gl": {{InvariantGlJson}},
						"utcOffsetMinutes": 0
					}
				}{{playbackContextJson}}
			}
			""",

			YoutubeClientNames.Ios => $$"""
			{
				"videoId": {{vidJson}},
				"contentCheckOk": true,
				"racyCheckOk": true,
				"context": {
					"client": {
						"clientName": "IOS",
						"clientVersion": "20.10.4",
						"deviceMake": "Apple",
						"deviceModel": "iPhone16,2",
						"osName": "iOS",
						"osVersion": "18.2",
						"platform": "MOBILE",
						"visitorData": {{vdJson}},
						"hl": {{InvariantHlJson}},
						"gl": {{InvariantGlJson}},
						"utcOffsetMinutes": 0
					}
				}
			}
			""",

			YoutubeClientNames.TvSamsung => $$"""
			{
				"videoId": {{vidJson}},
				"contentCheckOk": true,
				"racyCheckOk": true,
				"context": {
					"client": {
						"clientName": "TVHTML5",
						"clientVersion": "{{YoutubeHttpHandler.TvClientVersion}}",
						"userAgent": "{{UaTvSamsung}}",
						"platform": "TV",
						"visitorData": {{vdJson}},
						"hl": {{InvariantHlJson}},
						"gl": {{InvariantGlJson}},
						"utcOffsetMinutes": 0
					}
				}{{playbackContextJson}}
			}
			""",

			YoutubeClientNames.VisionOs => $$"""
			{
				"videoId": {{vidJson}},
				"contentCheckOk": true,
				"racyCheckOk": true,
				"context": {
					"client": {
						"clientName": "VISIONOS",
						"clientVersion": "1.02",
						"deviceMake": "Apple",
						"deviceModel": "RealityDevice17,1",
						"osName": "visionOS",
						"osVersion": "26.5",
						"platform": "MOBILE",
						"visitorData": {{vdJson}},
						"hl": {{InvariantHlJson}},
						"gl": {{InvariantGlJson}},
						"utcOffsetMinutes": 0
					}
				}
			}
			""",

			YoutubeClientNames.Tv => $$"""
			{
				"videoId": {{vidJson}},
				"context": {
					"client": {
						"clientName": "TVHTML5_SIMPLY_EMBEDDED_PLAYER",
						"clientVersion": "2.0",
						"visitorData": {{vdJson}},
						"hl": {{InvariantHlJson}},
						"gl": {{InvariantGlJson}},
						"utcOffsetMinutes": 0,
						"platform": "TV"
					},
					"thirdParty": {
						"embedUrl": "https://www.youtube.com"
					}
				}{{playbackContextJson}}
			}
			""",

			_ => GeneratePlayerContextForClient(YoutubeClientNames.WebRemix, videoId, visitorData, signatureTimestamp)
		};
	}

	/// <summary>
	/// Returns the User-Agent for a specific client without allocating on canonical or mixed-case names.
	/// </summary>
	public static string GetUserAgentForClient(string clientName) => clientName switch
	{
		YoutubeClientNames.WebRemix => UaWebRemix,
		YoutubeClientNames.TvSamsung => UaTvSamsung,
		YoutubeClientNames.VisionOs => UaVisionOs,
		YoutubeClientNames.AndroidVr => UaVr,
		YoutubeClientNames.AndroidMusic => UaAndroidMusic,
		YoutubeClientNames.Web => UaWeb,
		YoutubeClientNames.Ios => UaIos,
		YoutubeClientNames.Tv => UaTv,
		_ => ResolveUserAgentCaseInsensitive(clientName)
	};

	private static string ResolveUserAgentCaseInsensitive(string clientName)
	{
		if (clientName.Equals(YoutubeClientNames.WebRemix, StringComparison.OrdinalIgnoreCase)) return UaWebRemix;
		if (clientName.Equals(YoutubeClientNames.TvSamsung, StringComparison.OrdinalIgnoreCase)) return UaTvSamsung;
		if (clientName.Equals(YoutubeClientNames.VisionOs, StringComparison.OrdinalIgnoreCase)) return UaVisionOs;
		if (clientName.Equals(YoutubeClientNames.AndroidVr, StringComparison.OrdinalIgnoreCase)) return UaVr;
		if (clientName.Equals(YoutubeClientNames.AndroidMusic, StringComparison.OrdinalIgnoreCase)) return UaAndroidMusic;
		if (clientName.Equals(YoutubeClientNames.Web, StringComparison.OrdinalIgnoreCase)) return UaWeb;
		if (clientName.Equals(YoutubeClientNames.Ios, StringComparison.OrdinalIgnoreCase)) return UaIos;
		if (clientName.Equals(YoutubeClientNames.Tv, StringComparison.OrdinalIgnoreCase)) return UaTv;
		return UaWebRemix;
	}

	/// <summary>
	/// High-performance duration parser for YouTube media files.
	/// Eliminates string allocations and is optimized for common time formats.
	/// </summary>
	public static class DurationParser
	{
		private static readonly string[] DurationFormats =
			[@"m\:ss", @"mm\:ss", @"h\:mm\:ss", @"hh\:mm\:ss"];

		/// <summary>
		/// Performs fast Span-based reading and parsing of the time format.
		/// </summary>
		/// <param name="text">Time string from the InnerTube API.</param>
		/// <returns>Parsed time span, or null.</returns>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static TimeSpan? Parse(string? text)
		{
			if (string.IsNullOrWhiteSpace(text)) return null;

			var span = text.AsSpan().Trim();
			int colonCount = 0;
			int firstColon = -1, secondColon = -1;

			for (int i = 0; i < span.Length; i++)
			{
				if (span[i] == ':')
				{
					colonCount++;
					if (colonCount == 1) firstColon = i;
					else if (colonCount == 2) secondColon = i;
				}
			}

			if (colonCount == 1 && firstColon > 0)
			{
				if (int.TryParse(span[..firstColon], out var m) &&
				int.TryParse(span[(firstColon + 1)..], out var s))
				{
					return new TimeSpan(0, m, s);
				}
			}
			else if (colonCount == 2 && firstColon > 0 && secondColon > firstColon)
			{
				if (int.TryParse(span[..firstColon], out var h) &&
				int.TryParse(span[(firstColon + 1)..secondColon], out var m) &&
				int.TryParse(span[(secondColon + 1)..], out var s))
				{
					return new TimeSpan(h, m, s);
				}
			}

			if (TimeSpan.TryParseExact(text, DurationFormats, CultureInfo.InvariantCulture, out var ts))
			{
				return ts;
			}

			return null;
		}
	}
}