using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
namespace LMP.Core.Networking;

/// <summary>
/// Centralized service for managing network client lifecycles and adapter states.
/// </summary>
public sealed partial class NetworkManager : IDisposable
{
    private const int RebuildCooldownMs = 15_000;
    private const int ClientDrainTimeoutSeconds = 30;
    private const int AddressChangeDebounceMs = 3_000;
    private const int AddressEventRearmCooldownMs = 250;

    private readonly Lock _rebuildLock = new();
    private readonly Lock _stateLock = new();
    private readonly OperationLifetime _notificationUsers = new();
    private static uint _cachedBestIfIndex;
    private static IPAddress? _cachedOutboundIp;
    private static string? _cachedOutboundIpStr;
    private static bool _cachedVpnStatus;
    private static readonly Lock _routeCacheLock = new();

    // A rebuild publishes one complete generation, never a partially replaced cluster.
    internal sealed record ClientCluster(HttpClient Audio, HttpClient Api, HttpClient Image,
        HttpClient Probe, HttpClient Update);

    private ClientCluster _clients;
    internal ClientCluster CurrentClients => Volatile.Read(ref _clients);

    private ProxySettings? _currentProxy;
    private static NetworkManager? _activeInstance;
    private InternetProfile _currentProfile = InternetProfile.Medium;
    private string? _lastOutboundIp;
    private bool _isVpnActive;
    private long _lastRebuildTick;
    private long _lastAddressEventTick;
    private int _isEvaluatingRoute;
    private bool _disposed;

    private sealed class WeakAddressChangedSubscription
    {
        private readonly WeakReference<NetworkManager> _weakOwner;
        private int _unsubscribed;

        public WeakAddressChangedSubscription(NetworkManager owner)
        {
            _weakOwner = new WeakReference<NetworkManager>(owner);
            NetworkChange.NetworkAddressChanged += OnAddressChanged;
        }

        private void OnAddressChanged(object? sender, EventArgs e)
        {
            if (_weakOwner.TryGetTarget(out var owner) && !Volatile.Read(ref owner._disposed))
            {
                owner.OnNetworkAddressChanged(sender, e);
            }
            else
            {
                Unsubscribe();
            }
        }

        public void Unsubscribe()
        {
            if (Interlocked.Exchange(ref _unsubscribed, 1) == 0)
            {
                NetworkChange.NetworkAddressChanged -= OnAddressChanged;
            }
        }
    }

    private readonly CancellationTokenSource _cts = new();
    private readonly Timer _addressDebounceTimer;
    private readonly WeakAddressChangedSubscription? _addressSubscription;
    private readonly bool _publishGlobals;
    private readonly Task _watchdogTask;
    public HttpClient AudioClient => CurrentClients.Audio;
    public HttpClient ApiClient => CurrentClients.Api;
    public HttpClient ImageClient => CurrentClients.Image;
    public HttpClient ProbeClient => CurrentClients.Probe;

    /// <summary>
    /// Client for checking and downloading updates with redirect support (GitHub Releases / S3 CDN).
    /// </summary>
    public HttpClient UpdateClient => CurrentClients.Update;

    public ProxySettings? CurrentProxy
    {
        get
        {
            lock (_stateLock) return _currentProxy;
        }
    }

    public InternetProfile CurrentProfile
    {
        get
        {
            lock (_stateLock) return _currentProfile;
        }
    }

    public string? OutboundIp => Volatile.Read(ref _lastOutboundIp);
    public bool IsVpnActive => Volatile.Read(ref _isVpnActive);

    /// <summary>
    /// Dynamically checks whether the active outbound network route belongs to a VPN/TUN tunnel.
    /// </summary>
    public bool CheckIsVpnActive()
    {
        var (_, isVpn) = EvaluateOutboundRoute();
        return isVpn;
    }

    /// <summary>
    /// Checks for the presence and parameters of an active proxy server (explicitly set in the application or OS system proxy).
    /// </summary>
    public (bool IsActive, string Host, int Port, bool IsSystemProxy) GetActiveProxyInfo()
    {
        lock (_stateLock)
        {
            if (_currentProxy is { Enabled: true } custom && !string.IsNullOrWhiteSpace(custom.Host))
            {
                int customPort = custom.Port > 0 ? custom.Port : 8080;
                return (true, custom.Host.Trim(), customPort, false);
            }
        }

        try
        {
            var defaultProxy = HttpClient.DefaultProxy;
            if (defaultProxy != null)
            {
                var targetUri = new Uri("https://music.youtube.com");
                if (!defaultProxy.IsBypassed(targetUri))
                {
                    var proxyUri = defaultProxy.GetProxy(targetUri);
                    if (proxyUri != null && !proxyUri.Equals(targetUri))
                    {
                        return (true, proxyUri.Host, proxyUri.Port, true);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"[NetworkManager] Error querying system proxy: {NetworkErrorHelper.DescribeTransportFailure(ex)}");
        }

        return (false, string.Empty, 0, false);
    }

    /// <summary>
    /// Subscribers admitted before shutdown may finish using the current clients.
    /// No new subscriber is admitted after shutdown, including during reentrant disposal.
    /// </summary>
    public event Action? NetworkRebuilt;

    /// <summary>
    /// Initializes NetworkManager with initial network parameters.
    /// </summary>
    public NetworkManager(ProxySettings? initialProxy = null, InternetProfile initialProfile = InternetProfile.Medium)
        : this(initialProxy, initialProfile, publishGlobals: true) { }

    internal NetworkManager(ProxySettings? initialProxy, InternetProfile initialProfile, bool publishGlobals)
    {
        _publishGlobals = publishGlobals;
        _currentProxy = initialProxy;
        _currentProfile = initialProfile;

        var (outboundIp, isVpn) = publishGlobals ? EvaluateOutboundRoute() : (null, false);
        _lastOutboundIp = outboundIp;
        _isVpnActive = isVpn;

        _clients = CreateClientCluster(_currentProxy);

        _addressDebounceTimer = new Timer(OnAddressDebounceTimerCallback, this, Timeout.Infinite, Timeout.Infinite);
        if (publishGlobals)
        {
            _addressSubscription = new WeakAddressChangedSubscription(this);
            Volatile.Write(ref _activeInstance, this);
        }
        var token = _cts.Token;
        _watchdogTask = Task.Run(() => NetworkWatchdogLoopAsync(token));

        Log.Info($"[NetworkManager] Initialized. Outbound IP: {_lastOutboundIp ?? "(none)"}, VPN: {_isVpnActive}");
    }

    /// <summary>
    /// Updates the active internet streaming profile in a centralized manner.
    /// </summary>
    internal static void ApplyGlobalProfile(InternetProfile profile)
    {
        if (Volatile.Read(ref _activeInstance) is { } instance && !Volatile.Read(ref instance._disposed))
            instance.UpdateProfile(profile);
        else
            AudioSourceFactory.ApplyInternetProfile(profile);
    }

    /// <summary>
    /// Updates the active internet streaming profile for this <see cref="NetworkManager"/> instance.
    /// </summary>
    public void UpdateProfile(InternetProfile profile)
    {
        lock (_stateLock)
        {
            _currentProfile = profile;
        }

        AudioSourceFactory.ApplyInternetProfile(profile);
    }

    public void UpdateProxy(ProxySettings? proxy)
    {
        lock (_stateLock)
        {
            _currentProxy = proxy;
        }

        RebuildAll("Proxy settings updated", force: true);
    }

    public void RebuildAll(string reason, bool force = false)
    {
        long now = Environment.TickCount64;

        if (!force)
        {
            long elapsed = now - Volatile.Read(ref _lastRebuildTick);
            if (elapsed < RebuildCooldownMs)
            {
                Log.Debug(
                    $"[NetworkManager] Rebuild skipped (cooldown: {elapsed}ms < {RebuildCooldownMs}ms). Reason: {reason}");
                return;
            }
        }

        ClientCluster oldClients;

        lock (_rebuildLock)
        {
            if (_disposed) return;
            if (!force)
            {
                long elapsed = Environment.TickCount64 - Volatile.Read(ref _lastRebuildTick);
                if (elapsed < RebuildCooldownMs)
                {
                    Log.Debug(
                        $"[NetworkManager] Rebuild skipped (cooldown: {elapsed}ms < {RebuildCooldownMs}ms). Reason: {reason}");
                    return;
                }
            }

            Volatile.Write(ref _lastRebuildTick, Environment.TickCount64);

            ProxySettings? proxy;
            lock (_stateLock)
            {
                proxy = _currentProxy;
            }

            oldClients = Interlocked.Exchange(ref _clients, CreateClientCluster(proxy));
        }

        try
        {
            if (_publishGlobals)
            {
                DohResolver.InvalidateCache();
                AudioSourceFactory.CdnBlacklist.Clear();
                Audio.Sources.CachingStreamSource.ResetSessionNetworkPriors();
            }
        }
        finally
        {
            ScheduleDrainDisposal(oldClients);
        }

        Log.Info($"[NetworkManager] Network cluster rebuilt. Reason: {reason}, Force: {force}");

        try
        {
            // Call external code without holding the rebuild/state locks. A subscriber may itself
            // dispose the manager; its lease keeps clients alive until it returns.
            foreach (var subscriber in Delegate.EnumerateInvocationList(NetworkRebuilt))
            {
                using var owner = _notificationUsers.Enter();
                if (!owner.IsHeld || Volatile.Read(ref _disposed)) return;
                subscriber();
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[NetworkManager] NetworkRebuilt event handler error: {NetworkErrorHelper.DescribeTransportFailure(ex)}");
        }
    }

    private static SocketsHttpHandler CreateBaseSocketsHandler(
        IWebProxy? effectiveProxy,
        bool hasExplicitProxy,
        TimeSpan connectTimeout) =>
        new()
        {
            ConnectCallback = hasExplicitProxy ? null : SharedHttpClient.ConnectWithKeepAliveAsync,
            Proxy = effectiveProxy,
            UseProxy = true,
            ConnectTimeout = connectTimeout
        };

    private ClientCluster CreateClientCluster(ProxySettings? proxy)
    {
        if (_publishGlobals) AudioSourceFactory.CurrentProxySettings = proxy;
        var customProxy = ProxyHelper.CreateWebProxy(proxy);
        bool hasExplicitProxy = customProxy is not null;

        // If an explicit proxy is set in LMP, use it.
        // Otherwise, allow .NET to use the Windows system proxy (HttpClient.DefaultProxy)
        // or route through the current gateway/TUN adapter.
        var effectiveProxy = hasExplicitProxy ? customProxy : null;

        // 1. Audio CDN Client (HTTP/1.1, KeepAlive, DoH)
        var audioHandler = CreateBaseSocketsHandler(effectiveProxy, hasExplicitProxy, TimeSpan.FromSeconds(6));
        audioHandler.PooledConnectionLifetime = Timeout.InfiniteTimeSpan;
        audioHandler.PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan;
        audioHandler.MaxConnectionsPerServer = 6;
        audioHandler.AutomaticDecompression = DecompressionMethods.All;
        audioHandler.UseCookies = false;
        audioHandler.ResponseDrainTimeout = TimeSpan.FromSeconds(1);

        var audioClient = new HttpClient(audioHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        audioClient.DefaultRequestHeaders.Add("Accept", "*/*");

        // 2. Api Client (HTTP/2, KeepAlive Ping)
        var apiHandler = CreateBaseSocketsHandler(effectiveProxy, hasExplicitProxy, TimeSpan.FromSeconds(6));
        apiHandler.PooledConnectionLifetime = Timeout.InfiniteTimeSpan;
        apiHandler.PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan;
        apiHandler.MaxConnectionsPerServer = 20;
        apiHandler.EnableMultipleHttp2Connections = true;
        apiHandler.KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests;
        apiHandler.KeepAlivePingDelay = TimeSpan.FromSeconds(30);
        apiHandler.KeepAlivePingTimeout = TimeSpan.FromSeconds(10);
        apiHandler.AutomaticDecompression =
            DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli;
        apiHandler.AllowAutoRedirect = false;
        apiHandler.UseCookies = false;

        var apiClient = new HttpClient(apiHandler) { Timeout = Timeout.InfiniteTimeSpan };

        // 3. Image Client (HTTP/2)
        var imageHandler = CreateBaseSocketsHandler(effectiveProxy, hasExplicitProxy, TimeSpan.FromSeconds(6));
        imageHandler.MaxConnectionsPerServer = 8;
        imageHandler.PooledConnectionLifetime = Timeout.InfiniteTimeSpan;
        imageHandler.PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan;
        imageHandler.EnableMultipleHttp2Connections = true;
        imageHandler.KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests;
        imageHandler.KeepAlivePingDelay = TimeSpan.FromSeconds(30);
        imageHandler.KeepAlivePingTimeout = TimeSpan.FromSeconds(10);

        var imageClient = new HttpClient(imageHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };

        // 4. Probe Client (HTTP/1.1, fast timeouts, and timely pool cleanup)
        var probeHandler = CreateBaseSocketsHandler(effectiveProxy, hasExplicitProxy, TimeSpan.FromSeconds(4));
        probeHandler.PooledConnectionLifetime = TimeSpan.FromMinutes(1);
        probeHandler.PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15);
        probeHandler.ResponseDrainTimeout = TimeSpan.FromMilliseconds(250);
        probeHandler.MaxConnectionsPerServer = 4;
        probeHandler.AllowAutoRedirect = false;

        var probeClient = new HttpClient(probeHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };

        // 5. Update Client (HTTP/1.1, explicit redirects and no cookies; only UpdateService uses this client)
        var updateHandler = CreateBaseSocketsHandler(effectiveProxy, hasExplicitProxy, TimeSpan.FromSeconds(10));
        updateHandler.PooledConnectionLifetime = TimeSpan.FromMinutes(2);
        updateHandler.PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30);
        updateHandler.AutomaticDecompression = DecompressionMethods.All;
        updateHandler.AllowAutoRedirect = false;
        updateHandler.UseCookies = false;

        var updateClient = new HttpClient(updateHandler) { Timeout = TimeSpan.FromSeconds(30) };

        return new ClientCluster(audioClient, apiClient, imageClient, probeClient, updateClient);
    }

    private sealed class DrainDisposalState(ClientCluster clients)
    {
        public readonly ClientCluster Clients = clients;
        public Timer? Timer;
    }

    /// <summary>
    /// Non-blocking graceful disposal of old pools. Using a Timer instead of Task.Delay
    /// avoids unnecessary State Machine allocations.
    /// </summary>
    private static void ScheduleDrainDisposal(ClientCluster oldClients)
    {
        var state = new DrainDisposalState(oldClients);
        state.Timer = new Timer(static s =>
        {
            var drain = (DrainDisposalState)s!;
            try { DisposeCluster(drain.Clients, cancelPending: true); }
            finally { drain.Timer?.Dispose(); }
        }, state, TimeSpan.FromSeconds(ClientDrainTimeoutSeconds), Timeout.InfiniteTimeSpan);
    }

    private static void DisposeCluster(ClientCluster clients, bool cancelPending)
    {
        foreach (var client in new[] { clients.Audio, clients.Api, clients.Image, clients.Probe, clients.Update })
        {
            try
            {
                try
                {
                    if (cancelPending) client.CancelPendingRequests();
                }
                finally
                {
                    client.Dispose();
                }
            }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                Log.Debug($"[NetworkManager] Client disposal error: {NetworkErrorHelper.DescribeTransportFailure(ex)}");
            }
        }
    }

    #region Network Watchdog & Address Monitoring

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _disposed)) return;

        long now = Environment.TickCount64;
        long prev = Volatile.Read(ref _lastAddressEventTick);
        if (now - prev < AddressEventRearmCooldownMs)
            return;

        Volatile.Write(ref _lastAddressEventTick, now);

        try
        {
            _addressDebounceTimer.Change(AddressChangeDebounceMs, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void OnAddressDebounceTimerCallback(object? state)
    {
        var self = (NetworkManager)state!;
        self.EvaluateAndRebuildIfRouteChanged(fromWatchdog: false);
    }

    private void EvaluateAndRebuildIfRouteChanged(bool fromWatchdog)
    {
        if (Volatile.Read(ref _disposed)) return;
        if (Interlocked.CompareExchange(ref _isEvaluatingRoute, 1, 0) != 0)
            return;

        try
        {
            var (currentIp, isVpn) = EvaluateOutboundRoute(verifySocketIp: true);
            if (currentIp == null)
            {
                if (!fromWatchdog)
                    Log.Debug("[NetworkManager] Address change ignored — no outbound route");
                return;
            }

            var previousIp = Volatile.Read(ref _lastOutboundIp);
            bool previousVpn = Volatile.Read(ref _isVpnActive);

            if (string.Equals(currentIp, previousIp, StringComparison.Ordinal) && previousVpn == isVpn)
            {
                return;
            }

            Volatile.Write(ref _isVpnActive, isVpn);
            Volatile.Write(ref _lastOutboundIp, currentIp);

            if (fromWatchdog)
            {
                Log.Info(
                    $"[NetworkManager] Watchdog detected unhandled route change: {previousIp ?? "(none)"} (VPN: {previousVpn}) → {currentIp} (VPN: {isVpn})");
            }

            RebuildAll($"Adapter route changed ({previousIp ?? "(none)"} → {currentIp}, VPN: {previousVpn} → {isVpn})",
                force: false);
        }
        catch (Exception ex)
        {
            Log.Warn($"[NetworkManager] Route evaluation failed: {NetworkErrorHelper.DescribeTransportFailure(ex)}");
        }
        finally
        {
            Volatile.Write(ref _isEvaluatingRoute, 0);
        }
    }

    private async Task NetworkWatchdogLoopAsync(CancellationToken token)
    {
        try
        {
            if (!await token.DelayNoThrowAsync(30_000, continueOnCapturedContext: false).ConfigureAwait(false))
                return;

            while (!token.IsCancellationRequested)
            {
                if (!await token.DelayNoThrowAsync(300_000, continueOnCapturedContext: false).ConfigureAwait(false))
                    break;

                EvaluateAndRebuildIfRouteChanged(fromWatchdog: true);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[NetworkManager] Watchdog error: {NetworkErrorHelper.DescribeTransportFailure(ex)}");
        }
    }

    private static (string? OutboundIp, bool IsVpn) EvaluateOutboundRoute(bool verifySocketIp = false)
    {
        // Fast-path on Windows: check the best routing interface index via iphlpapi.dll (0 B allocations, ~1.5 µs).
        // 0x08080808 = 8.8.8.8 (network byte order and little-endian representations are identical).
        uint currentIfIndex = 0;
        if (OperatingSystem.IsWindows())
        {
            if (GetBestInterface(0x08080808u, out uint bestIfIndex) == 0 && bestIfIndex != 0)
            {
                currentIfIndex = bestIfIndex;
                if (!verifySocketIp)
                {
                    lock (_routeCacheLock)
                    {
                        if (currentIfIndex == _cachedBestIfIndex && _cachedOutboundIpStr != null)
                        {
                            return (_cachedOutboundIpStr, _cachedVpnStatus);
                        }
                    }
                }
            }
        }

        var ip = GetOutboundIpAddress();
        if (ip == null)
            return (null, false);

        lock (_routeCacheLock)
        {
            if (ip.Equals(_cachedOutboundIp) && _cachedOutboundIpStr != null)
            {
                _cachedBestIfIndex = currentIfIndex;
                return (_cachedOutboundIpStr, _cachedVpnStatus);
            }

            bool isVpn = DetectVpnRoute(ip);
            string ipStr = ip.ToString();
            _cachedBestIfIndex = currentIfIndex;
            _cachedOutboundIp = ip;
            _cachedOutboundIpStr = ipStr;
            _cachedVpnStatus = isVpn;
            return (ipStr, isVpn);
        }
    }

    private static IPAddress? GetOutboundIpAddress()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect("8.8.8.8", 65530);
            return (socket.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch
        {
            try
            {
                using var socket6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
                socket6.Connect("2001:4860:4860::8888", 65530);
                return (socket6.LocalEndPoint as IPEndPoint)?.Address;
            }
            catch
            {
                return null;
            }
        }
    }

    private static bool DetectVpnRoute(IPAddress outboundIp)
    {
        if (IsSpecialTunIpRange(outboundIp))
            return true;

        var activeInterface = FindInterfaceByIp(outboundIp);
        return activeInterface != null && IsVpnInterface(activeInterface);
    }

    private static bool IsSpecialTunIpRange(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork)
            return false;

        Span<byte> bytes = stackalloc byte[16];
        if (!ip.TryWriteBytes(bytes, out int bytesWritten) || bytesWritten != 4)
            return false;

        // RFC 2544 — Benchmark / Fake-IP (Clash, sing-box, Mihomo, v2ray TUN)
        if (bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19)) return true;

        // RFC 5737 — Documentation ranges used by virtual TUN adapters
        if (bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100) return true;
        if (bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113) return true;

        return false;
    }

    private static NetworkInterface? FindInterfaceByIp(IPAddress targetIp)
    {
        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces();
            for (int i = 0; i < interfaces.Length; i++)
            {
                var iface = interfaces[i];
                if (iface.OperationalStatus != OperationalStatus.Up)
                    continue;

                var unicastAddresses = iface.GetIPProperties().UnicastAddresses;
                for (int j = 0; j < unicastAddresses.Count; j++)
                {
                    if (unicastAddresses[j].Address.Equals(targetIp))
                        return iface;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"[NetworkManager] Failed to query network interfaces: {NetworkErrorHelper.DescribeTransportFailure(ex)}");
        }

        return null;
    }

    private static bool IsVpnInterface(NetworkInterface iface)
    {
        if (iface.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp)
        {
            Log.Debug(
                $"[NetworkManager] Active interface detected as VPN by type: {iface.NetworkInterfaceType} ({iface.Name} / {iface.Description})");
            return true;
        }

        var name = iface.Name;
        var desc = iface.Description;

        if (ContainsVpnKeyword(name) || ContainsVpnKeyword(desc))
        {
            Log.Debug($"[NetworkManager] Active interface detected as VPN by keyword: {name} / {desc}");
            return true;
        }

        return false;
    }

    private static bool ContainsVpnKeyword(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        ReadOnlySpan<char> span = text.AsSpan();

        if (span.Contains("vpn".AsSpan(), StringComparison.OrdinalIgnoreCase))
            return true;

        if (span.Contains("wireguard".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            span.Contains("wintun".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            span.Contains("openvpn".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            span.Contains("sing-box".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            span.Contains("xray".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            span.Contains("v2ray".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            span.Contains("clash".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            span.Contains("mihomo".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            span.Contains("tailscale".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            span.Contains("zerotier".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            span.Contains("nordlynx".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            span.Contains("warp".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            span.Contains("cisco".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            span.Contains("anyconnect".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            span.Contains("shadowsocks".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            span.Contains("fortinet".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            span.Contains("forticlient".AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (span.Contains("tap".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            span.Contains("tun".AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            if (IsTunOrTapIdentifier(span))
                return true;
        }

        return false;
    }

    private static bool IsTunOrTapIdentifier(ReadOnlySpan<char> span)
    {
        for (int i = 0; i <= span.Length - 3; i++)
        {
            var slice = span.Slice(i, 3);
            if (slice.Equals("tap".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                slice.Equals("tun".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                bool beforeOk = i == 0 || !char.IsLetter(span[i - 1]) || (i == 1 && (span[0] == 'u' || span[0] == 'U'));
                bool afterOk = i + 3 >= span.Length || !char.IsLetter(span[i + 3]);
                if (beforeOk && afterOk)
                    return true;
            }
        }

        return false;
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial int GetBestInterface(uint dwDestAddr, out uint pdwBestIfIndex);

    #endregion

    public void Dispose()
    {
        lock (_rebuildLock)
        {
            if (_disposed) return;
            Volatile.Write(ref _disposed, true);
        }
        // No subsequent rebuild can publish a client once admission is closed.
        Interlocked.CompareExchange(ref _activeInstance, null, this);
        _addressSubscription?.Unsubscribe();
        _addressDebounceTimer.Dispose();
        try { _cts.Cancel(); }
        finally
        {
            _ = ReleaseWatchdogSourceAsync();
            _notificationUsers.Close(DisposeClients);
        }
    }

    private void DisposeClients() => DisposeCluster(CurrentClients, cancelPending: false);
    private async Task ReleaseWatchdogSourceAsync()
    {
        try { await _watchdogTask.ConfigureAwait(false); }
        finally { _cts.Dispose(); }
    }

}
