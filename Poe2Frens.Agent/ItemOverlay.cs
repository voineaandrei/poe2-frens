using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Poe2Frens.Agent;

/// <summary>
/// The window on top of the game that shows shared items, the messages for the sender, and the layout mode
/// (moving the zones). The settings themselves are a window of the agent (<see cref="SettingsForm"/>), so they work
/// without the server.
/// It covers the screen the game is on, but Windows cuts it down to the rectangles the page reports (the item, the
/// messages, the panel): outside them the window doesn't exist, so the game shows and gets the clicks there.
/// Until the page reports anything, nothing of the window is left.
/// It hosts the server's overlay.html (the item is drawn there, like on the site) and passes it messages.
/// The window never takes focus by itself; after a click on it, focus goes back to the window that had it (the game).
/// The one exception: while the page's stake field is in use (the crafting gamble's own stake), the window keeps the
/// keyboard, so the keys go to the field and not to the game, until the page says the typing ended.
/// It shows over the game only in Windowed or Windowed Fullscreen mode, not in Exclusive Fullscreen.
/// </summary>
sealed class ItemOverlay : Form
{
    const string BountiesMessage = "{\"type\":\"bounties\"}";
    const int WsExTopmost = 0x8, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;
    static readonly TimeSpan ReleaseAfter = TimeSpan.FromMinutes(2), BountiesRetry = TimeSpan.FromMinutes(1);

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);

    readonly Func<Settings> _settings;
    readonly Action<Action<Settings>> _change;
    readonly KeyHook _keys;
    readonly List<string> _pending = [];
    readonly System.Windows.Forms.Timer _releaseTimer = new() { Interval = (int)ReleaseAfter.TotalMilliseconds };
    readonly System.Windows.Forms.Timer _bountiesRetry = new() { Interval = (int)BountiesRetry.TotalMilliseconds };
    CoreWebView2Environment? _environment;
    CoreWebView2Controller? _controller;
    string? _pageServer;
    Uri? _pageUri;                    // the only page the overlay may show and take orders from
    Task? _loading;                   // the page being created: messages arriving meanwhile wait for the same one
    int _pageNumber;                  // which page is current: one created before a Release is thrown away
    bool _ready;
    IntPtr _previousForeground;
    bool _layoutMode;                 // the zones are being moved: the overlay keeps the clicks and the focus
    bool _typing;                     // the page's stake field is in use: the overlay keeps the keyboard
    bool _bounties;                   // the open bounties may show now (the game is in front)

    /// <summary>The page couldn't be loaded (the server is down or unreachable): a message for the player.</summary>
    public event Action<string>? PageFailed;

    /// <summary>The layout mode ended (saved or cancelled): the settings window can come back.</summary>
    public event Action? LayoutDone;

    public ItemOverlay(Func<Settings> settings, Action<Action<Settings>> change, KeyHook keys)
    {
        _settings = settings;
        _change = change;
        _keys = keys;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Color.FromArgb(5, 4, 3);
        Region = new Region(Rectangle.Empty);
        Opacity = Math.Clamp(settings().OverlayOpacity, 0.3, 1);
        // While nothing is shown, the browser processes are closed to save memory.
        _releaseTimer.Tick += (_, _) => { _releaseTimer.Stop(); if (!Visible) Release(); };
        _bountiesRetry.Tick += (_, _) => { _bountiesRetry.Stop(); if (_bounties && !Visible) WakeForBounties(); };
        _ = Handle;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WsExTopmost | WsExToolWindow | WsExNoActivate;
            return cp;
        }
    }

    /// <summary>A shared item from the server's feed.</summary>
    public Task ShowItemAsync(long itemId, string from, string text, bool own) =>
        SendAsync(new { type = "item", itemId, from, text, own });

    public Task RefreshAsync(long itemId) => SendAsync(new { type = "refresh", itemId }, showIfHidden: false);

    public Task ToastAsync(string text, bool warn) => SendAsync(new { type = "toast", text, warn });

    /// <summary>The "Recent shares" key: the page opens the last shared items, or closes them if they're open.</summary>
    public Task ToggleRecentAsync() => SendAsync(new { type = "recent" });

    /// <summary>The bounty volume changed in the settings window: the page plays a bounty sound once, to hear it.</summary>
    public Task TestBountySoundAsync() => SendAsync(new { type = "bountySound" });

    /// <summary>
    /// The game came to the front (or left it): the open bounties show (or go). Unlike the items they stay, so the page
    /// stays open as long as they may show. Without the server the page is tried again every minute, with no message.
    /// </summary>
    public void SetBounties(bool show)
    {
        if (_bounties == show) return;
        _bounties = show;
        _bountiesRetry.Stop();
        if (show) WakeForBounties();
        else PushSettings();   // the page answers "empty" when nothing else is on screen
    }

    async void WakeForBounties()
    {
        try { await SendAsync(new { type = "bounties" }); }   // the settings go with it, and say that they may show
        catch (Exception ex) { Log.Error("Item overlay: the open bounties can't show", ex); }
    }

    /// <summary>"Change layout": the page shows sample items, and the player drags and resizes the zones.</summary>
    public Task StartLayoutAsync()
    {
        _layoutMode = true;
        return SendAsync(new { type = "layoutMode" });
    }

    /// <summary>A setting changed in the settings window: the page uses it at once, if it's open.</summary>
    public void PushSettings()
    {
        if (_ready && _controller is not null) _controller.CoreWebView2.PostWebMessageAsJson(SettingsMessage(_settings()));
    }

    /// <summary>Hides everything at once (tray menu), whatever the page shows.</summary>
    public void HideNow()
    {
        _layoutMode = false;
        Hide();
        SetRegion([]);
        Release();   // the page starts clean next time
    }

    async Task SendAsync(object message, bool showIfHidden = true)
    {
        var config = _settings();
        if (string.IsNullOrWhiteSpace(config.ServerUrl)) return;
        if (!Visible && !showIfHidden) return;
        await EnsurePageAsync(config.ServerUrl);

        var json = JsonSerializer.Serialize(message);
        if (_ready)
        {
            _controller!.CoreWebView2.PostWebMessageAsJson(SettingsMessage(config));
            _controller.CoreWebView2.PostWebMessageAsJson(json);
        }
        else _pending.Add(json);   // the settings go first, once the page is ready

        // The window to give focus back to: normally the game.
        var foreground = GetForegroundWindow();
        if (foreground != Handle && foreground != IntPtr.Zero) _previousForeground = foreground;

        if (!Visible)
        {
            // The screen the game is on; without the game, the main screen.
            var game = GameWatcher.GameWindow();
            var screen = game != IntPtr.Zero ? Screen.FromHandle(game) : Screen.PrimaryScreen!;
            Bounds = screen.Bounds;
            if (_controller is not null) _controller.Bounds = ClientRectangle;
            SetRegion([]);   // nothing until the page says what it draws
            Opacity = Math.Clamp(config.OverlayOpacity, 0.3, 1);
            Show();
            // Showing it must never take the focus from the game (the game would stop following the mouse and its
            // item tooltip would stay frozen on screen). If it did anyway, give it back.
            BeginInvoke(() => KeepGameFocused("shown"));
        }
        _releaseTimer.Stop();
    }

    /// <summary>Everything the page needs to know from config.json.</summary>
    string SettingsMessage(Settings config) => JsonSerializer.Serialize(new
    {
        type = "settings",
        duration = Math.Max(3, config.ItemOverlaySeconds),
        pinned = config.PinItemsByDefault,
        allow = config.AllowItemOverlays,
        own = config.ShowMyOwnItems,
        opacity = Math.Clamp(config.OverlayOpacity, 0.3, 1),
        layout = config.Layout,
        bountyVolume = Math.Clamp(config.BountyVolume, 0, 100),
        bounties = _bounties,
        shareKey = _keys.Current("share") ?? config.ShareHotkey,
        settingsKey = _keys.Current("settings") ?? config.SettingsHotkey,
    });

    /// <summary>Creates the page once. The item and the "Sent to..." message often come at the same moment: both must
    /// wait for the same page, or a second, empty browser ends up on top of the first and hides it.</summary>
    Task EnsurePageAsync(string server)
    {
        if (_pageServer == server && (_controller is not null || _loading is not null)) return _loading ?? Task.CompletedTask;
        Release();
        _pageServer = server;
        return _loading = LoadPageAsync(server, ++_pageNumber);
    }

    async Task LoadPageAsync(string server, int number)
    {
        try
        {
            _environment ??= await CoreWebView2Environment.CreateAsync(null, Path.Combine(AppPaths.Root, "WebView2-overlay"),
                // Without it the browser keeps the page silent until the player clicks on it: no bounty sounds.
                new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required"));
            var controller = await _environment.CreateCoreWebView2ControllerAsync(Handle);
            if (number != _pageNumber) { controller.Close(); return; }   // released in the meantime
            SetUpPage(controller, server);
        }
        finally { if (number == _pageNumber) _loading = null; }
    }

    void SetUpPage(CoreWebView2Controller controller, string server)
    {
        _controller = controller;
        _controller.DefaultBackgroundColor = BackColor;
        _controller.Bounds = ClientRectangle;
        var webView = _controller.CoreWebView2;
        webView.Settings.AreDefaultContextMenusEnabled = false;
        webView.Settings.IsStatusBarEnabled = false;
        webView.Settings.IsZoomControlEnabled = false;
        webView.Settings.AreDevToolsEnabled = false;
        webView.WebMessageReceived += OnPageMessage;
        // The overlay only ever shows the server's overlay page: links, redirects or scripts can't take it anywhere else,
        // in this window or a new one. Together with the check in OnPageMessage, no other page can give the agent orders
        // (change settings, or "capture the next key", which would tell that page what the player types).
        _pageUri = new Uri(server.TrimEnd('/') + "/overlay.html");
        webView.NewWindowRequested += (_, e) => e.Handled = true;
        webView.NavigationStarting += (_, e) =>
        {
            if (IsOurPage(e.Uri)) return;
            e.Cancel = true;
            Log.Warn($"Item overlay: blocked a navigation away from the overlay page ({e.Uri}).");
        };
        webView.NavigationCompleted += (_, e) =>
        {
            if (e.IsSuccess) { Log.Info("Item overlay: page loaded."); return; }
            Log.Warn($"Item overlay: the page didn't load ({e.WebErrorStatus}, HTTP {e.HttpStatusCode}).");
            // Without the page nothing can show, not even the settings. Close everything, or the settings would stay
            // "open" with nothing on screen and keep swallowing the game's Esc. The next message tries the page again.
            BeginInvoke(() =>
            {
                var quiet = _pending.Count > 0 && _pending.All(m => m == BountiesMessage);   // the player asked for nothing
                HideNow();
                _pending.Clear();
                if (_bounties) _bountiesRetry.Start();
                if (quiet) return;
                PageFailed?.Invoke(e.HttpStatusCode > 0
                    ? $"The overlay page didn't load from the group server (HTTP {e.HttpStatusCode})."
                    : "The group server isn't answering, so the overlay and its settings (F9) can't open.");
            });
        };
        // The browser may take the focus by itself (e.g. when the page loads): give it back unless the player
        // is clicking on the overlay (pin, X, the settings).
        _controller.GotFocus += (_, _) => { if (MouseButtons == MouseButtons.None) BeginInvoke(() => KeepGameFocused("page took focus")); };
        _controller.IsVisible = true;
        _ready = false;
        webView.Navigate(_pageUri.AbsoluteUri);
    }

    /// <summary>The server's overlay.html (any query string or #fragment), nothing else.</summary>
    bool IsOurPage(string? uri) =>
        _pageUri is not null && Uri.TryCreate(uri, UriKind.Absolute, out var actual)
        && Uri.Compare(actual, _pageUri, UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    void OnPageMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!IsOurPage(e.Source))
        {
            Log.Warn($"Item overlay: ignored a message from another page ({e.Source}).");
            return;
        }
        using var doc = JsonDocument.Parse(e.WebMessageAsJson);
        var root = doc.RootElement;
        var type = root.GetProperty("type").GetString();
        if (type != "region") Log.Info($"Item overlay: page says {type}.");
        switch (type)
        {
            case "ready":
                _ready = true;
                _controller!.CoreWebView2.PostWebMessageAsJson(SettingsMessage(_settings()));
                foreach (var json in _pending) _controller.CoreWebView2.PostWebMessageAsJson(json);
                _pending.Clear();
                break;
            case "region":
                // What the page draws, in page pixels: the only parts of the window that stay.
                var scale = _controller?.RasterizationScale ?? 1;
                SetRegion(root.GetProperty("rects").EnumerateArray().Select(r => Rectangle.FromLTRB(
                    (int)Math.Floor(r[0].GetDouble() * scale), (int)Math.Floor(r[1].GetDouble() * scale),
                    (int)Math.Ceiling(r[2].GetDouble() * scale), (int)Math.Ceiling(r[3].GetDouble() * scale))).ToList());
                break;
            case "refocus":
                _typing = false;
                GiveFocusBack();
                break;
            case "typing":
                // The page's stake field took or lost the focus: the keys go to it, then back to the game.
                _typing = root.TryGetProperty("on", out var on) && on.ValueKind == JsonValueKind.True;
                if (_typing) TakeKeyboard(); else GiveFocusBack();
                break;
            case "empty":
                if (_layoutMode) break;
                _typing = false;
                Hide();
                GiveFocusBack();
                _releaseTimer.Start();
                break;
            case "opacity":
                // While moving the slider in the layout mode: shown at once, saved with the layout.
                Opacity = Math.Clamp(root.GetProperty("value").GetDouble(), 0.3, 1);
                break;
            case "layout":
                var layout = root.GetProperty("layout").Deserialize<OverlayLayout>() ?? new OverlayLayout();
                var opacity = Math.Clamp(root.GetProperty("opacity").GetDouble(), 0.3, 1);
                _change(s => { s.Layout = layout; s.OverlayOpacity = opacity; });
                Opacity = opacity;
                Log.Info($"Item overlay: layout saved (items {layout.ItemsX:0},{layout.ItemsY:0} x{layout.ItemsScale:0.##}, messages {layout.ToastsX:0},{layout.ToastsY:0} x{layout.ToastsScale:0.##}, opacity {opacity:0.##}).");
                break;
            case "layoutDone":
                _layoutMode = false;
                GiveFocusBack();
                LayoutDone?.Invoke();
                break;
        }
    }

    void SetRegion(List<Rectangle> rects)
    {
        var region = new Region(Rectangle.Empty);
        foreach (var rect in rects) region.Union(rect);
        var old = Region;
        Region = region;
        old?.Dispose();
    }

    /// <summary>If the overlay has the focus now, gives it back to the game (and says so in the log).</summary>
    void KeepGameFocused(string why)
    {
        if (GetForegroundWindow() != Handle || _layoutMode || _typing) return;
        Log.Info($"Item overlay: had the focus ({why}); giving it back.");
        GiveFocusBack();
    }

    /// <summary>
    /// The overlay takes the keyboard from the game while the player types in the page (the stake field). Windows lets
    /// it: the click on the field was the last input, and it came to this window.
    /// </summary>
    void TakeKeyboard()
    {
        var foreground = GetForegroundWindow();
        if (foreground != Handle && foreground != IntPtr.Zero) _previousForeground = foreground;
        if (foreground != Handle && !SetForegroundWindow(Handle))
        {
            Log.Warn("Item overlay: Windows refused the keyboard for the stake field.");
            _typing = false;
            return;
        }
        _controller?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
    }

    /// <summary>The player clicked the game (or another window) while typing: the keyboard went with the click.</summary>
    protected override void OnDeactivate(EventArgs e)
    {
        _typing = false;
        base.OnDeactivate(e);
    }

    void GiveFocusBack()
    {
        if (_previousForeground != IntPtr.Zero && GetForegroundWindow() == Handle) SetForegroundWindow(_previousForeground);
    }

    void Release()
    {
        _controller?.Close();
        _controller = null;
        _pageServer = null;
        _loading = null;
        _pageNumber++;
        _ready = false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _releaseTimer.Dispose();
            _bountiesRetry.Dispose();
            Release();
        }
        base.Dispose(disposing);
    }
}
