using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Poe2Frens.Agent;

/// <summary>Un răspuns /internal-api/ văzut în timp ce pagina se încarcă (folosit la descoperirea personajelor).</summary>
sealed record CapturedResponse(string Uri, int Status, string? ContentType, Dictionary<string, string> RequestHeaders, string Body);

/// <summary>
/// Ține un WebView2 (motorul Edge) logat pe pathofexile2.com.
/// Cererile către /internal-api/ se fac din interiorul paginii, deci folosesc automat
/// cookie-urile și header-ele browserului. Cookie-urile nu ies niciodată din profilul local.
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

    /// <summary>Se declanșează când, în fereastra de login, utilizatorul ajunge în zona my-account.</summary>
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
            Icon = SystemIcons.Application,
        };
        _window.Resize += (_, _) => { if (_controller is not null) _controller.Bounds = _window.ClientRectangle; };
        _window.FormClosing += (_, e) =>
        {
            // Închiderea ferestrei doar o ascunde; WebView-ul e eliberat separat.
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; _window.Hide(); }
        };
        _ = _window.Handle; // creează HWND-ul fără să arate fereastra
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
        // Popup-urile de login (Steam etc.) se deschid în aceeași fereastră.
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
    /// Pagina my-account se încarcă și fără login (e o aplicație JS), deci verificăm sesiunea
    /// direct pe API: fără login răspunde 401.
    /// </summary>
    async Task<bool> ProbeLoggedInAsync()
    {
        var (status, _, _) = await FetchAsync(LoginProbePath);
        Log.Info($"Verificare login: HTTP {status} (token: {_authorization is not null})");
        return status is not (401 or 403);
    }

    const string LoginProbePath = "/internal-api/my-account/characters?realm=poe2";

    /// <summary>Arată fereastra de login și verifică periodic dacă utilizatorul s-a logat.</summary>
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
                if (await ProbeLoggedInAsync())
                {
                    timer.Stop();
                    LoginCompleted?.Invoke();
                }
            }
            catch { /* pagina încă se încarcă */ }
            finally { _probing = false; }
        };
        return timer;
    }

    public void HideWindow() => _window.Hide();

    /// <summary>
    /// Deschide pagina cu personaje și captează toate răspunsurile /internal-api/ pe care le face pagina.
    /// Returnează null dacă utilizatorul nu e logat.
    /// </summary>
    public async Task<(List<CapturedResponse> Responses, string Html)?> OpenCharactersPageAsync()
    {
        var webView = await EnsureAsync();
        lock (_captured) _captured.Clear();
        _authorization = null; // așteptăm un token proaspăt de la pagină
        _capturing = true;
        try
        {
            await NavigateAsync(webView, CharactersPage);

            // Pagina face singură un flux OAuth intern (/oauth/authorize → /login → /my-account).
            // Așteptăm să se întoarcă pe my-account și să facă primele cereri autentificate.
            var deadline = DateTime.UtcNow.AddSeconds(25);
            while (DateTime.UtcNow < deadline)
            {
                if (!IsCloudflareChallenge && IsOnMyAccount && _authorization is not null) break;
                await Task.Delay(500);
            }
            await Task.Delay(1500); // lăsăm cererile XHR rămase să se termine
            await LogStorageKeysAsync();

            if (IsCloudflareChallenge || !IsOnPoe2Site)
            {
                Log.Warn($"Pagina nu s-a deschis normal (titlu: '{webView.DocumentTitle}', URL: {webView.Source}).");
                return null;
            }
            if (!await ProbeLoggedInAsync())
            {
                Log.Warn("Nu ești logat pe pathofexile2.com (API-ul răspunde 401).");
                return null;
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

    /// <summary>Doar pentru diagnostic: ce chei (nu valori) ține site-ul în storage.</summary>
    async Task LogStorageKeysAsync()
    {
        try
        {
            var keys = await EvaluateAsync(
                "JSON.stringify({ local: Object.keys(localStorage), session: Object.keys(sessionStorage) })");
            Log.Info($"Storage keys: {keys}; URL: {_controller?.CoreWebView2.Source}; token capturat: {_authorization is not null}");
        }
        catch (Exception ex)
        {
            Log.Warn($"Nu am putut citi cheile din storage: {ex.Message}");
        }
    }

    /// <summary>
    /// Face un GET din contextul paginii (aceeași origine, cookie-uri incluse), cu același
    /// header Authorization pe care îl folosește și site-ul.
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

    /// <summary>Evaluează JS prin DevTools Protocol, așteaptă Promise-ul și întoarce rezultatul ca string.</summary>
    async Task<string> EvaluateAsync(string expression)
    {
        var webView = await EnsureAsync();
        var args = JsonSerializer.Serialize(new { expression, awaitPromise = true, returnByValue = true });
        var raw = await webView.CallDevToolsProtocolMethodAsync("Runtime.evaluate", args);
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.TryGetProperty("exceptionDetails", out var error))
            throw new InvalidOperationException("Eroare JS în pagină: " + error);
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
                    // O verificare Cloudflare interactivă nu se rezolvă singură; apelantul o tratează ca „trebuie login”.
                    if (webView.DocumentTitle.Contains("Just a moment", StringComparison.OrdinalIgnoreCase))
                        return webView.Source;
                    throw new TimeoutException($"Pagina {url} nu s-a încărcat la timp.");
                }

                // Pagina de verificare Cloudflare se redirecționează singură; așteptăm următoarea navigare.
                if (!webView.DocumentTitle.Contains("Just a moment", StringComparison.OrdinalIgnoreCase))
                    return webView.Source;
                Log.Info("Verificare Cloudflare, aștept...");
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
                    // Ținem token-ul doar în memorie; în fișierele de debug apare mascat.
                    if (_authorization != header.Value) Log.Info($"Token de acces capturat de la {e.Request.Uri}.");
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
            Log.Warn($"Nu am putut citi răspunsul {e.Request.Uri}: {ex.Message}");
        }
    }

    /// <summary>Închide procesele browserului (economisește RAM cât timp agentul doar așteaptă).</summary>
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
