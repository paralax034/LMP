using System.Buffers;
using System.Net;
using System.Text;

namespace LMP.Core.Youtube.Account;

/// <summary>
/// Long-lived HTTP server (singleton) for receiving cookies from the browser extension.
/// The listener starts lazily on the first call to <see cref="WaitForCookiesAsync"/>
/// and runs until <see cref="Dispose"/>.
/// Multiple calls to <see cref="WaitForCookiesAsync"/> safely replace each other.
/// </summary>
public sealed class LocalAuthServer : IDisposable
{
    public const int Port = 40340;
    private static readonly byte[] PongResponse = "pong"u8.ToArray();
    private static readonly byte[] StartAuthHtmlResponse =
        """
        <!DOCTYPE html>
        <html>
        <head>
        <meta charset="utf-8">
        <title>LMP Auth</title>
        <style>
        body{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;background:#0F0B15;color:#F8F8F2;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',system-ui,sans-serif;padding:24px}
        .card{max-width:400px;width:100%;background:#1A1625;border:1px solid #322A45;border-radius:12px;padding:24px;text-align:center}
        .logo{width:36px;height:36px;margin:0 auto 12px;border-radius:8px;background:rgba(138,43,226,.16);display:flex;align-items:center;justify-content:center}
        h2{margin:0 0 8px;font-size:17px;color:#F8F8F2}
        p{margin:0;font-size:13px;line-height:1.5;color:#BFB6D3}
        </style>
        </head>
        <body>
        <div class="card">
        <div class="logo"><svg width="20" height="20" viewBox="0 0 24 24" fill="none"><path d="M6 5L16.5 12L6 19V5Z" fill="#8A2BE2"/><path d="M16 12L19 15L16 18" stroke="#A560F0" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"/><path d="M19.5 12L22.5 15L19.5 18" stroke="#A560F0" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"/></svg></div>
        <h2 id="t"></h2>
        <p id="m"></p>
        </div>
        <script>
        const ru = (navigator.language || '').toLowerCase().startsWith('ru');
        const t = document.getElementById('t');
        const m = document.getElementById('m');
        t.textContent = ru ? 'Открываем YouTube...' : 'Opening YouTube...';
        m.textContent = ru ? 'Сейчас появится приватное окно.' : 'A private window will open in a moment.';
        setTimeout(() => {
          t.textContent = ru ? 'Расширение не ответило' : 'Extension did not respond';
          m.textContent = ru ? 'Включи «LMP Auth» здесь — или нажми его иконку в том браузере, где оно стоит.' : 'Enable «LMP Auth» here — or click its icon in the browser where you installed it.';
        }, 1800);
        </script>
        </body>
        </html>
        """u8.ToArray();

    private static string Prefix => $"http://127.0.0.1:{Port}/api/";

    private static LocalAuthServer? _createdInstance;

    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _serverCts = new();
    private readonly Lock _lock = new();

    /// <summary>Pending call to WaitForCookiesAsync waiting for a result.</summary>
    private TaskCompletionSource<string?>? _pendingTcs;

    private bool _isStarted;
    private bool _isDisposed;

    private const int MaxAuthBodyBytes = 64 * 1024;

    public bool IsRunning
    {
        get
        {
            lock (_lock) return _isStarted && !_isDisposed;
        }
    }

    public string? LastStartError { get; private set; }

    /// <summary>
    /// Initializes the server object without starting the listener.
    /// The actual start occurs lazily on the first cookie wait.
    /// </summary>
    public LocalAuthServer()
    {
        _listener.Prefixes.Add(Prefix);
        _createdInstance = this;
    }

    /// <summary>
    /// Disposes a previously created server instance if it was initialized.
    /// Does not trigger service creation via DI.
    /// </summary>
    public static void DisposeIfCreated()
    {
        _createdInstance?.Dispose();
    }

    /// <summary>
    /// Waits for cookies from the extension. On repeated calls, the previous wait is canceled.
    /// Canceling <paramref name="ct"/> cancels the wait without stopping the server.
    /// </summary>
    /// <param name="ct">Cancellation token for the wait operation.</param>
    /// <returns>A cookie string or <c>null</c> if the wait was canceled.</returns>
    public Task<string?> WaitForCookiesAsync(CancellationToken ct)
    {
        if (!EnsureStarted())
            return Task.FromResult<string?>(null);

        TaskCompletionSource<string?> tcs;

        lock (_lock)
        {
            if (_isDisposed)
                return Task.FromResult<string?>(null);

            _pendingTcs?.TrySetResult(null);

            tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingTcs = tcs;
        }

        return WaitForCookiesCoreAsync(tcs, ct);
    }

    /// <summary>
    /// Lazily starts the listener and background loop on first actual use.
    /// </summary>
    /// <returns><c>true</c> if the server is running or was already running.</returns>
    private bool EnsureStarted()
    {
        lock (_lock)
        {
            if (_isDisposed)
                return false;

            if (_isStarted)
                return true;

            try
            {
                _listener.Start();
                _isStarted = true;
                LastStartError = null;
                Log.Debug($"[LocalAuthServer] Listening on {Prefix}");
            }
            catch (HttpListenerException ex)
            {
                LastStartError = ex.Message;
                Log.Error($"[LocalAuthServer] Failed to start (port busy?): {ex.Message}");
                return false;
            }
            catch (Exception ex)
            {
                LastStartError = ex.Message;
                Log.Error($"[LocalAuthServer] Unexpected start error: {ex.Message}");
                return false;
            }
        }

        _ = RunLoopAsync(_serverCts.Token);
        return true;
    }

    /// <summary>
    /// Binds a user cancellation token to a specific cookie wait operation.
    /// </summary>
    private async Task<string?> WaitForCookiesCoreAsync(TaskCompletionSource<string?> tcs, CancellationToken ct)
    {
        using var registration = ct.Register(static state =>
        {
            var waiter = (CookieWaiterState)state!;
            waiter.Server.CancelPendingWait(waiter.Tcs);
        }, new CookieWaiterState(this, tcs));

        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Cancels the cookie wait for the specified waiter if it is still active.
    /// </summary>
    private void CancelPendingWait(TaskCompletionSource<string?> tcs)
    {
        lock (_lock)
        {
            if (_pendingTcs == tcs)
            {
                _pendingTcs = null;
                tcs.TrySetResult(null);
            }
        }
    }

    /// <summary>
    /// Main HTTP request processing loop. Runs until <see cref="_serverCts"/> is canceled.
    /// </summary>
    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (HttpListenerException ex)
            {
                Log.Warn($"[LocalAuthServer] GetContext error: {ex.Message}");
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = HandleContextAsync(context, ct);
        }

        Log.Debug("[LocalAuthServer] Loop stopped.");
    }

    /// <summary>
    /// Processes a single HTTP request.
    /// </summary>
    private async Task HandleContextAsync(HttpListenerContext context, CancellationToken ct)
    {
        var request = context.Request;
        var response = context.Response;

        try
        {
            var origin = request.Headers["Origin"];
            if (!IsAllowedOrigin(origin))
            {
                response.StatusCode = 403;
                return;
            }

            if (!string.IsNullOrEmpty(origin))
            {
                response.Headers.Add("Access-Control-Allow-Origin", origin);
                response.Headers.Add("Vary", "Origin");
            }
            response.Headers.Add("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
            response.Headers.Add("Access-Control-Allow-Headers", "Content-Type, X-Extension-Version");
            response.Headers.Add("Access-Control-Expose-Headers", "X-Auth-Waiting");

            var path = request.Url?.AbsolutePath ?? "";

            if (request.HttpMethod == "OPTIONS")
            {
                response.StatusCode = 204;
                return;
            }

            if (request.HttpMethod == "GET" &&
                path.Equals("/api/ping", StringComparison.OrdinalIgnoreCase))
            {
                bool isWaiting;
                lock (_lock)
                    isWaiting = _pendingTcs != null;

                response.Headers.Add("X-Auth-Waiting", isWaiting ? "true" : "false");
                response.StatusCode = 200;
                response.ContentType = "text/plain";
                response.ContentLength64 = PongResponse.Length;
                await response.OutputStream.WriteAsync(PongResponse, ct).ConfigureAwait(false);
                return;
            }

            if (request.HttpMethod == "GET" &&
                path.Equals("/api/start-auth", StringComparison.OrdinalIgnoreCase))
            {
                response.Headers.Add("Cache-Control", "no-store");
                response.StatusCode = 200;
                response.ContentType = "text/html; charset=utf-8";
                response.ContentLength64 = StartAuthHtmlResponse.Length;
                await response.OutputStream.WriteAsync(StartAuthHtmlResponse, ct).ConfigureAwait(false);
                return;
            }

            if (request.HttpMethod == "POST" &&
                path.StartsWith("/api/auth", StringComparison.OrdinalIgnoreCase))
            {
                if (request.ContentLength64 > MaxAuthBodyBytes)
                {
                    response.StatusCode = 413;
                    return;
                }

                var (cookies, tooLarge) = await ReadBoundedBodyAsync(request.InputStream, ct).ConfigureAwait(false);
                if (tooLarge)
                {
                    response.StatusCode = 413;
                    return;
                }

                TaskCompletionSource<string?>? pending;
                lock (_lock)
                {
                    pending = _pendingTcs;
                    if (pending != null)
                        _pendingTcs = null;
                }

                if (pending != null)
                {
                    response.StatusCode = 200;
                    pending.TrySetResult(cookies);
                }
                else
                {
                    Log.Warn("[LocalAuthServer] Received cookies but no auth dialog is waiting.");
                    response.StatusCode = 409;
                }

                return;
            }

            response.StatusCode = 405;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Warn($"[LocalAuthServer] HandleContext error: {ex.Message}");
            try { response.StatusCode = 500; } catch { }
        }
        finally
        {
            try { response.Close(); } catch { }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_isDisposed)
                return;

            _isDisposed = true;
        }

        _serverCts.Cancel();

        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }

        lock (_lock)
        {
            _pendingTcs?.TrySetResult(null);
            _pendingTcs = null;
        }

        _serverCts.Dispose();
        Log.Debug("[LocalAuthServer] Disposed.");
    }

    private static bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrEmpty(origin))
            return true;

        return origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
            || origin.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase)
            || origin.Equals($"http://127.0.0.1:{Port}", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(string Body, bool TooLarge)> ReadBoundedBodyAsync(Stream stream, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxAuthBodyBytes + 1);
        try
        {
            int total = 0;
            while (total <= MaxAuthBodyBytes)
            {
                int read = await stream.ReadAsync(
                    buffer.AsMemory(total, MaxAuthBodyBytes + 1 - total),
                    ct).ConfigureAwait(false);
                if (read == 0)
                    break;
                total += read;
            }

            if (total > MaxAuthBodyBytes)
                return (string.Empty, true);

            return (Encoding.UTF8.GetString(buffer, 0, total), false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    /// <summary>
    /// Allocation-free struct for passing cancellation state.
    /// </summary>
    private readonly record struct CookieWaiterState(
        LocalAuthServer Server,
        TaskCompletionSource<string?> Tcs);
}