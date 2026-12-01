using System.Diagnostics;

namespace Poe2Frens.Agent;

/// <summary>Aplicația din tray: decide când se sincronizează și oferă meniul.</summary>
sealed class TrayApp : ApplicationContext
{
    readonly NotifyIcon _tray;
    readonly ToolStripMenuItem _statusItem;
    readonly ToolStripMenuItem _syncItem;
    readonly ToolStripMenuItem _autostartItem;
    readonly PoeSession _session = new();
    readonly CharacterSync _sync;
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 15_000 };

    Settings _settings = Settings.Load();
    DateTime _lastSyncUtc = DateTime.MinValue;
    DateTime? _syncAfterGameExitUtc;
    bool _gameWasRunning;
    bool _syncing;
    string? _serverProblem;
    string? _announcedName;   // numele deja anunțat; inițial cel din config, ca balonul să apară doar la prima conectare

    public TrayApp()
    {
        _sync = new CharacterSync(_session, () => _settings);
        _announcedName = _settings.FriendName;

        _statusItem = new ToolStripMenuItem("Încă nu s-a sincronizat") { Enabled = false };
        _autostartItem = new ToolStripMenuItem("Pornește cu Windows") { CheckOnClick = true, Checked = _settings.StartWithWindows };
        _autostartItem.CheckedChanged += (_, _) =>
        {
            _settings = Settings.Load();
            _settings.StartWithWindows = _autostartItem.Checked;
            _settings.Save();
            Autostart.Apply(_settings.StartWithWindows);
        };
        Autostart.Apply(_settings.StartWithWindows);
        _syncItem = new ToolStripMenuItem("Sincronizează acum", null, async (_, _) => await SyncAsync("manual"));
        var menu = new ContextMenuStrip();
        menu.Items.AddRange(
        [
            _statusItem,
            new ToolStripSeparator(),
            _syncItem,
            new ToolStripMenuItem("Login Path of Exile 2...", null, async (_, _) => await _session.ShowLoginWindowAsync()),
            new ToolStripMenuItem("Serverul grupului...", null, async (_, _) => { if (ShowSetup()) await SyncAsync("după setarea serverului"); }),
            new ToolStripMenuItem("Deschide folderul de date", null, (_, _) => OpenPath(AppPaths.Root)),
            new ToolStripMenuItem("Trimite logurile la server", null, async (_, _) => await SendLogsAsync()),
            new ToolStripMenuItem("Setări (config.json)", null, (_, _) => OpenPath(AppPaths.ConfigFile)),
            _autostartItem,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Ieșire", null, (_, _) => ExitThread()),
        ]);

        _tray = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "PoE2 Frens",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += async (_, _) => await _session.ShowLoginWindowAsync();

        _session.LoginCompleted += OnLoginCompleted;
        _timer.Tick += async (_, _) => await OnTickAsync();
        _timer.Start();

        // Prima sincronizare imediat după pornire.
        _ = StartupAsync();
    }

    async Task StartupAsync()
    {
        await Task.Delay(2000);
        await SyncAsync("pornire");
    }

    bool ShowSetup()
    {
        _settings = Settings.Load();
        using var form = new SetupForm(_settings);
        var ok = form.ShowDialog() == DialogResult.OK;
        return ok;
    }

    async Task OnTickAsync()
    {
        _settings = Settings.Load();
        var running = GameWatcher.IsPoe2Running();
        var now = DateTime.UtcNow;

        if (running != _gameWasRunning)
        {
            Log.Info(running ? "PoE2 a pornit." : "PoE2 s-a închis.");
            // După închiderea jocului, serverele GGG au nevoie de câteva secunde să salveze personajul.
            if (!running) _syncAfterGameExitUtc = now.AddSeconds(30);
            _gameWasRunning = running;
        }

        if (_syncAfterGameExitUtc is { } exitSync && now >= exitSync)
        {
            _syncAfterGameExitUtc = null;
            await SyncAsync("joc închis");
            return;
        }

        var interval = running ? _settings.GameRunningIntervalMinutes : _settings.IdleIntervalMinutes;
        if (interval > 0 && now - _lastSyncUtc >= TimeSpan.FromMinutes(interval))
            await SyncAsync(running ? "periodic (joc pornit)" : "periodic");
    }

    async void OnLoginCompleted()
    {
        _session.HideWindow();
        _tray.ShowBalloonTip(3000, "PoE2 Frens", "Login reușit. Sincronizez personajele...", ToolTipIcon.Info);
        await SyncAsync("după login");
    }

    async Task SyncAsync(string reason)
    {
        // Nu folosim WebView-ul cât timp utilizatorul se loghează în el.
        if (_syncing || _session.IsWindowVisible) return;
        _syncing = true;
        _syncItem.Enabled = false;
        _statusItem.Text = "Se sincronizează...";
        Log.Info($"Sincronizare ({reason})");
        var openLogin = false;
        var started = DateTime.UtcNow;

        try
        {
            var result = await _sync.RunAsync();
            _lastSyncUtc = DateTime.UtcNow;
            switch (result.Status)
            {
                case SyncStatus.Ok:
                    _statusItem.Text = $"Ultima sincronizare {DateTime.Now:HH:mm}: {result.Characters} personaje, {result.Changed} schimbate";
                    Log.Info($"Gata în {(DateTime.UtcNow - started).TotalSeconds:0} s: {result.Characters} personaje, {result.Changed} schimbate, {result.Sent} trimise.");
                    break;
                case SyncStatus.NeedsLogin:
                    _statusItem.Text = "Trebuie să te loghezi";
                    _tray.ShowBalloonTip(5000, "PoE2 Frens", "Nu ești logat pe pathofexile2.com. Dublu-click pe iconiță pentru login.", ToolTipIcon.Warning);
                    if (reason == "pornire") openLogin = true;
                    break;
                case SyncStatus.NoCharactersFound:
                    _statusItem.Text = "Nu am găsit personaje (vezi folderul debug)";
                    Log.Warn("Nu am găsit lista de personaje. Vezi debug/discovery.json.");
                    break;
                default:
                    _statusItem.Text = $"Eroare: {result.Error}";
                    Log.Warn($"Sincronizare eșuată după {(DateTime.UtcNow - started).TotalSeconds:0} s: {result.Error}");
                    break;
            }
            UpdateServerStatus(result.ServerProblem);
        }
        finally
        {
            _session.Release();
            _syncing = false;
            _syncItem.Enabled = true;
        }

        // La prima pornire fără sesiune, deschidem direct fereastra de login.
        if (openLogin) await _session.ShowLoginWindowAsync();
    }

    async Task SendLogsAsync()
    {
        _settings = Settings.Load();
        var problem = await LogUpload.SendAsync(_settings, "din meniu");
        _tray.ShowBalloonTip(4000, "PoE2 Frens", problem ?? "Logurile au fost trimise la serverul grupului.",
            problem is null ? ToolTipIcon.Info : ToolTipIcon.Warning);
    }

    /// <summary>Iconiță de avertizare cât timp serverul nu merge. Balonul apare doar la schimbare, nu la fiecare sincronizare.</summary>
    void UpdateServerStatus(string? problem)
    {
        if (problem is not null)
        {
            _statusItem.Text += " · problemă cu serverul";
            _tray.Icon = SystemIcons.Warning;
            _tray.Text = Truncate($"PoE2 Frens: {problem}", 127);
            if (problem != _serverProblem)
            {
                _tray.ShowBalloonTip(8000, "PoE2 Frens", problem, ToolTipIcon.Warning);
                Log.Warn(problem);
            }
        }
        else
        {
            _tray.Icon = SystemIcons.Application;
            _tray.Text = Truncate($"PoE2 Frens: {_settings.FriendName}", 127);
            if (_settings.FriendName.Length > 0 && _settings.FriendName != _announcedName)
            {
                _tray.ShowBalloonTip(4000, "PoE2 Frens", $"Conectat la serverul grupului ca {_settings.FriendName}.", ToolTipIcon.Info);
                _announcedName = _settings.FriendName;
            }
            if (_serverProblem is not null)
            {
                _tray.ShowBalloonTip(3000, "PoE2 Frens", "Conexiunea cu serverul grupului a revenit.", ToolTipIcon.Info);
                Log.Info("Conexiunea cu serverul a revenit.");
            }
        }
        _serverProblem = problem;
    }

    static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    static void OpenPath(string path) =>
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    protected override void ExitThreadCore()
    {
        _timer.Stop();
        _tray.Visible = false;
        _tray.Dispose();
        _session.Dispose();
        base.ExitThreadCore();
    }
}
