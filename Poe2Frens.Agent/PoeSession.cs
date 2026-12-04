using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Poe2Frens.Agent;

/// <summary>An /internal-api/ response seen while the page loads (used for character discovery).</summary>
sealed record CapturedResponse(string Uri, int Status, string? ContentType, Dictionary<string, string> RequestHeaders, string Body);

/// <summary>
/// Keeps a WebView2 (the Edge engine) logged in on pathofexile2.com.
/// Requests to /internal-api/ are made from inside the page, so they automatically use
/// the browser's cookies and headers. Cookies never leave the local profile.
/// </summary>
sealed class PoeSession : IDisposable
{
    public const string Origin = "https://pathofexile2.com";
    public const string CharactersPage = Origin + "/my-account/characters";

    readonly Form _window;
    CoreWebView2Environment? _environment;
    CoreWebView2Controller? _controller;
    readonly List<CapturedResponse> _captured = [];
    bool _capturing;
    string? _authorization;

    /// <summary>Fires when the user reaches the my-account area in the login window.</summary>
    public event Action? LoginCompleted;

    public bool IsWindowVisible => _window.Visible;

    public PoeSession()
    {
        _window = new Form
        {
            Text = "PoE2 Frens – login Path of Exile 2",
            Width = 1100,
            Height = 850,
            StartPosition = FormStartPosition.CenterScreen,
            Icon = AppIcon.Value,
        };
        _window.Resize += (_, _) => { if (_controller is not null) _controller.Bounds = _window.ClientRectangle; };
        _window.FormClosing += (_, e) =>
        {
            // Closing the window only hides it; the WebView is disposed separately.
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; _window.Hide(); }
        };
        _ = _window.Handle; // creates the HWND without showing the window
    }

    async Task<CoreWebView2> EnsureAsync()
    {
        if (_controller is not null) return _controller.CoreWebView2;

        _environment ??= await CoreWebView2Environment.CreateAsync(null, AppPaths.WebViewData);
        _controller = await _environment.CreateCoreWebView2ControllerAsync(_window.Handle);
        _controller.Bounds = _window.ClientRectangle;
        _controller.IsVisible = true;

        var webView = _controller.CoreWebView2;
        webView.Settings.IsStatusBarEnabled = false;
        // Login popups (Steam etc.) open in the same window.
        webView.NewWindowRequested += (_, e) => { e.Handled = true; webView.Navigate(e.Uri); };
        webView.WebResourceResponseReceived += OnResponseReceived;
        return webView;
    }

    bool IsOnPoe2Site =>
        _controller is not null
        && Uri.TryCreate(_controller.CoreWebView2.Source, UriKind.Absolute, out var uri)
        && uri.Host.EndsWith("pathofexile2.com", StringComparison.OrdinalIgnoreCase);

    bool IsCloudflareChallenge =>
        _controller is not null
        && _controller.CoreWebView2.DocumentTitle.Contains("Just a moment", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The my-account page loads even without a login (it's a JS app), so we check the session
    /// directly against the API and return its HTTP status: 200 is logged in, 401/403 is not, anything else
    /// (0 without an answer, 429 rate limited, 5xx) says nothing about the login (see <see cref="Login"/>).
    /// </summary>
    async Task<int> ProbeLoginAsync()
    {
        var (status, _, _) = await FetchAsync(LoginProbePath);
        Log.Info($"Login check: HTTP {status} (token: {_authorization is not null})");
        return status;
    }

    internal enum LoginState { LoggedIn, LoggedOut, Unknown }

    /// <summary>What the login probe's status says: only a 200 is a login, only a 401/403 is a missing one.</summary>
    internal static LoginState Login(int status) => status switch
    {
        200 => LoginState.LoggedIn,
        401 or 403 => LoginState.LoggedOut,
        _ => LoginState.Unknown,
    };

    const string LoginProbePath = "/internal-api/my-account/characters?realm=poe2";

    /// <summary>Shows the login window and checks periodically whether the user has logged in.</summary>
    public async Task ShowLoginWindowAsync()
    {
        var webView = await EnsureAsync();
        _window.Show();
        _window.Activate();
        webView.Navigate(CharactersPage);

        _loginTimer ??= CreateLoginTimer();
        _loginTimer.Start();
    }

    System.Windows.Forms.Timer? _loginTimer;
    bool _probing;

    System.Windows.Forms.Timer CreateLoginTimer()
    {
        var timer = new System.Windows.Forms.Timer { Interval = 3000 };
        timer.Tick += async (_, _) =>
        {
            if (!_window.Visible) { timer.Stop(); return; }
            if (_probing || !IsOnPoe2Site || IsCloudflareChallenge) return;
            _probing = true;
            try
            {
                // Not a 200 (rate limited, GGG down): keep the window open and ask again at the next tick.
                if (Login(await ProbeLoginAsync()) == LoginState.LoggedIn)
                {
                    timer.Stop();
                    LoginCompleted?.Invoke();
                }
            }
            catch { /* page still loading */ }
            finally { _probing = false; }
        };
        return timer;
    }

    public void HideWindow() => _window.Hide();

    /// <summary>
    /// Opens the characters page and captures every /internal-api/ response the page makes.
    /// Returns null if the user isn't logged in; throws when pathofexile2.com can't say (no answer, 429, 5xx).
    /// </summary>
    public async Task<(List<CapturedResponse> Responses, string Html)?> OpenCharactersPageAsync()
    {
        var webView = await EnsureAsync();
        lock (_captured) _captured.Clear();
        _authorization = null; // wait for a fresh token from the page
        _capturing = true;
        try
        {
            await NavigateAsync(webView, CharactersPage);

            // The page runs an internal OAuth flow by itself (/oauth/authorize → /login → /my-account).
            // Wait for it to return to my-account and make its first authenticated requests.
            var deadline = DateTime.UtcNow.AddSeconds(25);
            while (DateTime.UtcNow < deadline)
            {
                if (!IsCloudflareChallenge && IsOnMyAccount && _authorization is not null) break;
                await Task.Delay(500);
            }
            await Task.Delay(1500); // let the remaining XHR requests finish
            await LogStorageKeysAsync();

            if (IsCloudflareChallenge || !IsOnPoe2Site)
            {
                Log.Warn($"The page didn't open normally (title: '{webView.DocumentTitle}', URL: {webView.Source}).");
                return null;
            }
            var status = await ProbeLoginAsync();
            switch (Login(status))
            {
                case LoginState.LoggedOut:
                    Log.Warn($"Not logged in on pathofexile2.com (the API answers {status}).");
                    return null;
                case LoginState.Unknown:
                    // Not a login problem: asking the user to log in again wouldn't help. The sync fails and is retried.
                    throw new InvalidOperationException(status switch
                    {
                        0 => "pathofexile2.com didn't answer; trying again at the next sync",
                        429 => "pathofexile2.com is rate limiting us (HTTP 429); trying again at the next sync",
                        _ => $"pathofexile2.com answered HTTP {status}; trying again at the next sync",
                    });
            }
            var html = await EvaluateAsync("document.documentElement.outerHTML");
            lock (_captured) return ([.. _captured], html);
        }
        finally
        {
            _capturing = false;
        }
    }

    bool IsOnMyAccount =>
        IsOnPoe2Site
        && new Uri(_controller!.CoreWebView2.Source).AbsolutePath.StartsWith("/my-account", StringComparison.OrdinalIgnoreCase);

    /// <summary>Diagnostics only: which keys (not values) the site keeps in storage.</summary>
    async Task LogStorageKeysAsync()
    {
        try
        {
            var keys = await EvaluateAsync(
                "JSON.stringify({ local: Object.keys(localStorage), session: Object.keys(sessionStorage) })");
            Log.Info($"Storage keys: {keys}; URL: {_controller?.CoreWebView2.Source}; token captured: {_authorization is not null}");
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read the storage keys: {ex.Message}");
        }
    }

    /// <summary>
    /// Makes a GET from the page context (same origin, cookies included), with the same
    /// Authorization header the site itself uses.
    /// </summary>
    public async Task<(int Status, string? ContentType, string Body)> FetchAsync(string path)
    {
        var headers = new Dictionary<string, string> { ["Accept"] = "application/json" };
        if (_authorization is not null) headers["Authorization"] = _authorization;
        var script =
            "(async () => { const r = await fetch(" + JsonSerializer.Serialize(path) +
            ", { credentials: 'include', headers: " + JsonSerializer.Serialize(headers) + " });" +
            " return JSON.stringify({ status: r.status, ct: r.headers.get('content-type'), body: await r.text() }); })()";
        var json = await EvaluateAsync(script);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        return (root.GetProperty("status").GetInt32(),
                root.GetProperty("ct").ValueKind == JsonValueKind.String ? root.GetProperty("ct").GetString() : null,
                root.GetProperty("body").GetString() ?? "");
    }

    /// <summary>Evaluates JS through the DevTools Protocol, awaits the Promise and returns the result as a string.</summary>
    async Task<string> EvaluateAsync(string expression)
    {
        var webView = await EnsureAsync();
        var args = JsonSerializer.Serialize(new { expression, awaitPromise = true, returnByValue = true });
        var raw = await webView.CallDevToolsProtocolMethodAsync("Runtime.evaluate", args);
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.TryGetProperty("exceptionDetails", out var error))
            throw new InvalidOperationException("JS error in page: " + error);
        return doc.RootElement.GetProperty("result").GetProperty("value").GetString() ?? "";
    }

    static async Task<string> NavigateAsync(CoreWebView2 webView, string url)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCompleted(object? s, CoreWebView2NavigationCompletedEventArgs e) => completed.TrySetResult();

        webView.NavigationCompleted += OnCompleted;
        try
        {
            webView.Navigate(url);
            while (true)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero || await Task.WhenAny(completed.Task, Task.Delay(remaining)) != completed.Task)
                {
                    // An interactive Cloudflare check doesn't resolve by itself; the caller treats it as "login needed".
                    if (webView.DocumentTitle.Contains("Just a moment", StringComparison.OrdinalIgnoreCase))
                        return webView.Source;
                    throw new TimeoutException($"Page {url} didn't load in time.");
                }

                // The Cloudflare check page redirects by itself; wait for the next navigation.
                if (!webView.DocumentTitle.Contains("Just a moment", StringComparison.OrdinalIgnoreCase))
                    return webView.Source;
                Log.Info("Cloudflare check, waiting...");
                completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        finally
        {
            webView.NavigationCompleted -= OnCompleted;
        }
    }

    async void OnResponseReceived(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        if (!e.Request.Uri.Contains("/internal-api/", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var headers = new Dictionary<string, string>();
            foreach (var header in e.Request.Headers)
            {
                if (header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)) continue;
                if (header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                {
                    // The token is kept only in memory; in the debug files it is masked.
                    if (_authorization != header.Value) Log.Info($"Access token captured from {e.Request.Uri}.");
                    _authorization = header.Value;
                    headers[header.Key] = header.Value.Split(' ')[0] + " ***";
                    continue;
                }
                headers[header.Key] = header.Value;
            }
            if (!_capturing) return;

            string body = "";
            using (var stream = await e.Response.GetContentAsync())
                if (stream is not null)
                    body = await new StreamReader(stream).ReadToEndAsync();

            var contentType = e.Response.Headers.Contains("Content-Type") ? e.Response.Headers.GetHeader("Content-Type") : null;
            lock (_captured) _captured.Add(new CapturedResponse(e.Request.Uri, e.Response.StatusCode, contentType, headers, body));
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read the response {e.Request.Uri}: {ex.Message}");
        }
    }

    /// <summary>Closes the browser processes (saves RAM while the agent is just waiting).</summary>
    public void Release()
    {
        if (_window.Visible || _controller is null) return;
        _controller.Close();
        _controller = null;
    }

    public void Dispose()
    {
        _loginTimer?.Dispose();
        _controller?.Close();
        _window.Dispose();
    }
}
