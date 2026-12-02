using System.Diagnostics;

namespace Poe2Frens.Agent;

/// <summary>The tray app: decides when to sync and provides the menu.</summary>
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
    string? _announcedName;   // name already announced; initially the one from config, so the balloon only shows on the first connection

    public TrayApp()
    {
        _sync = new CharacterSync(_session, () => _settings);
        _announcedName = _settings.FriendName;

        _statusItem = new ToolStripMenuItem("Not synced yet") { Enabled = false };
        _autostartItem = new ToolStripMenuItem("Start with Windows") { CheckOnClick = true, Checked = _settings.StartWithWindows };
        _autostartItem.CheckedChanged += (_, _) =>
        {
            _settings = Settings.Load();
            _settings.StartWithWindows = _autostartItem.Checked;
            _settings.Save();
            Autostart.Apply(_settings.StartWithWindows);
        };
        Autostart.Apply(_settings.StartWithWindows);
        _syncItem = new ToolStripMenuItem("Sync now", null, async (_, _) => await SyncAsync("manual"));
        var menu = new ContextMenuStrip();
        menu.Items.AddRange(
        [
            _statusItem,
            new ToolStripSeparator(),
            _syncItem,
            new ToolStripMenuItem("Login Path of Exile 2...", null, async (_, _) => await _session.ShowLoginWindowAsync()),
            new ToolStripMenuItem("Group server...", null, async (_, _) => { if (ShowSetup()) await SyncAsync("after setting the server"); }),
            new ToolStripMenuItem("Open the data folder", null, (_, _) => OpenPath(AppPaths.Root)),
            new ToolStripMenuItem("Send logs to the server", null, async (_, _) => await SendLogsAsync()),
            new ToolStripMenuItem("Settings (config.json)", null, (_, _) => OpenPath(AppPaths.ConfigFile)),
            _autostartItem,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Exit", null, (_, _) => ExitThread()),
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

        // First sync right after startup.
        _ = StartupAsync();
    }

    async Task StartupAsync()
    {
        await Task.Delay(2000);
        await SyncAsync("startup");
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
            Log.Info(running ? "PoE2 started." : "PoE2 closed.");
            // After the game closes, GGG's servers need a few seconds to save the character.
            if (!running) _syncAfterGameExitUtc = now.AddSeconds(30);
            _gameWasRunning = running;
        }

        if (_syncAfterGameExitUtc is { } exitSync && now >= exitSync)
        {
            _syncAfterGameExitUtc = null;
            await SyncAsync("game closed");
            return;
        }

        var interval = running ? _settings.GameRunningIntervalMinutes : _settings.IdleIntervalMinutes;
        if (interval > 0 && now - _lastSyncUtc >= TimeSpan.FromMinutes(interval))
            await SyncAsync(running ? "periodic (game running)" : "periodic");
    }

    async void OnLoginCompleted()
    {
        _session.HideWindow();
        _tray.ShowBalloonTip(3000, "PoE2 Frens", "Logged in. Syncing characters...", ToolTipIcon.Info);
        await SyncAsync("after login");
    }

    async Task SyncAsync(string reason)
    {
        // Don't use the WebView while the user is logging in with it.
        if (_syncing || _session.IsWindowVisible) return;
        _syncing = true;
        _syncItem.Enabled = false;
        _statusItem.Text = "Syncing...";
        Log.Info($"Sync ({reason})");
        var openLogin = false;
        var started = DateTime.UtcNow;

        try
        {
            var result = await _sync.RunAsync();
            _lastSyncUtc = DateTime.UtcNow;
            switch (result.Status)
            {
                case SyncStatus.Ok:
                    _statusItem.Text = $"Last sync {DateTime.Now:HH:mm}: {result.Characters} characters, {result.Changed} changed";
                    Log.Info($"Done in {(DateTime.UtcNow - started).TotalSeconds:0} s: {result.Characters} characters, {result.Changed} changed, {result.Sent} sent.");
                    break;
                case SyncStatus.NeedsLogin:
                    _statusItem.Text = "You need to log in";
                    _tray.ShowBalloonTip(5000, "PoE2 Frens", "Not logged in on pathofexile2.com. Double-click the icon to log in.", ToolTipIcon.Warning);
                    if (reason == "startup") openLogin = true;
                    break;
                case SyncStatus.NoCharactersFound:
                    _statusItem.Text = "No characters found (see the debug folder)";
                    Log.Warn("Character list not found. See debug/discovery.json.");
                    break;
                default:
                    _statusItem.Text = $"Eroare: {result.Error}";
                    Log.Warn($"Sync failed after {(DateTime.UtcNow - started).TotalSeconds:0} s: {result.Error}");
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

        // On first start without a session, open the login window right away.
        if (openLogin) await _session.ShowLoginWindowAsync();
    }

    async Task SendLogsAsync()
    {
        _settings = Settings.Load();
        var problem = await LogUpload.SendAsync(_settings, "from the menu");
        _tray.ShowBalloonTip(4000, "PoE2 Frens", problem ?? "Logs sent to the group server.",
            problem is null ? ToolTipIcon.Info : ToolTipIcon.Warning);
    }

    /// <summary>Warning icon while the server is down. The balloon only shows on a change, not on every sync.</summary>
    void UpdateServerStatus(string? problem)
    {
        if (problem is not null)
        {
            _statusItem.Text += " · server problem";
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
                _tray.ShowBalloonTip(4000, "PoE2 Frens", $"Connected to the group server as {_settings.FriendName}.", ToolTipIcon.Info);
                _announcedName = _settings.FriendName;
            }
            if (_serverProblem is not null)
            {
                _tray.ShowBalloonTip(3000, "PoE2 Frens", "Connection to the group server is back.", ToolTipIcon.Info);
                Log.Info("Server connection is back.");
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
