using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Poe2Frens.Agent;

/// <summary>
/// The tray app: decides when to sync with the group server and provides the menu. Nothing runs on a fixed tick: each
/// job has its own alarm (the next periodic sync, the next update check, the drops upload), and the game's start and end
/// come as events (GameMonitor). The characters themselves reach the server from poe.ninja; no PoE login here.
/// </summary>
sealed class TrayApp : ApplicationContext
{
    readonly NotifyIcon _tray;
    readonly ToolStripMenuItem _statusItem;
    readonly ToolStripMenuItem _dropItem, _watchItem, _watchStartItem, _watchInstallItem, _watchRemoveItem;
    readonly DropFilter _dropFilter;
    readonly DropWatch _dropWatch = new();
    readonly DropQueue _dropQueue = new();   // drops.json: the drops the server doesn't have yet
    int _dropsSeen;   // since the agent started
    readonly HashSet<string> _loggedGroups = [];   // big groups of drops already logged (by their first drop's id)
    int _dropUploadFailures;
    bool _sendingDrops;
    readonly ToolStripMenuItem _autostartItem;
    readonly CharacterSync _sync;
    readonly GameMonitor _game;
    FrontWatcher? _front;   // only while the game runs: the open bounties show while it's in front
    // One alarm per job; each is set for when its job is due, then set again.
    readonly System.Windows.Forms.Timer _periodicSync = new(), _updateCheck = new(), _dropsUpload = new();
    readonly ItemOverlay _overlay;
    readonly ItemFeed _feed;
    readonly ClientLog _gameLog;
    readonly SynchronizationContext _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
    DateTime _lastNewCharacterSyncUtc = DateTime.MinValue;
    readonly KeyHook _keys = new();
    readonly Icon _trayIcon = AppIcon.Sized(SystemInformation.SmallIconSize.Width);
    readonly Icon _trayWarningIcon = AppIcon.WithWarning(SystemInformation.SmallIconSize.Width);
    readonly ToolStripMenuItem _panelItem;
    readonly HashSet<string> _failedKeys = [];   // combinations that can't be used, so we warn only once
    SettingsForm? _settingsForm;                 // the item share settings, while open
    UpdateForm? _updateForm;                     // the window of "Check for updates", while open
    bool _keysPaused;                            // a new key is being chosen in the settings: the keys don't act

    // Read once at startup and kept in memory; FileWatcher reloads it when config.json is edited by hand.
    Settings _settings = Settings.Load();
    readonly FileWatcher _configWatcher;
    bool _applyingSettings;
    DateTime _lastSyncUtc = DateTime.MinValue;
    bool _syncing;
    string? _serverProblem;
    string? _announcedName;   // name already announced; initially the one from config, so the balloon only shows on the first connection
    readonly Version? _updatedFrom;
    bool _updating;
    Version? _announcedUpdate;   // with AutoUpdate off, each new version is announced once
    bool _announcedNoAccount;    // the server has no PoE account for us: said once
    string? _accountMessage;     // the last word about the PoE account setting (each one said once)
    const string AccountBalloon = "PoE2 Frens: PoE account";   // its balloons open the setup window when clicked

    static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(6);
    static readonly TimeSpan UpdateRetryInterval = TimeSpan.FromHours(1);
    static readonly TimeSpan BusyRetry = TimeSpan.FromMinutes(1);
    // Short, so the site and the bounties hear of a drop almost at once; drops within it still go in one request.
    static readonly TimeSpan DropsDelay = TimeSpan.FromSeconds(3);
    static readonly TimeSpan DropsRetryFirst = TimeSpan.FromSeconds(30);   // the server didn't answer: then longer each time
    static readonly TimeSpan DropsRetryMax = TimeSpan.FromMinutes(10);

    public TrayApp(Version? updatedFrom)
    {
        _updatedFrom = updatedFrom;
        _sync = new CharacterSync(() => _settings, since => _gameLog?.Reread(since, "asked at a sync"));
        _announcedName = _settings.FriendName;

        _statusItem = new ToolStripMenuItem("Not synced yet") { Enabled = false };
        // The copy of the item filter ("(Frens)_<name>.filter"), which lets the agent know when a counted item
        // (e.g. Divine Orb) drops.
        _dropFilter = new DropFilter(() => _settings);
        _dropItem = new ToolStripMenuItem(_dropFilter.Status) { Enabled = false };
        _dropFilter.StatusChanged += () => _dropItem.Text = _dropFilter.Status;
        // The drop watcher service tells the agent when the game opens one of the copy's sound files: a drop.
        _watchItem = new ToolStripMenuItem("Drop watcher: ...") { Enabled = false };
        _watchInstallItem = new ToolStripMenuItem("Install the drop watcher (asks for admin)...", null, async (_, _) => await RunWatcherAsync("install"));
        _watchStartItem = new ToolStripMenuItem("Start the drop watcher (asks for admin)...", null, async (_, _) => await RunWatcherAsync("start"));
        _watchRemoveItem = new ToolStripMenuItem("Uninstall the drop watcher (asks for admin)...", null, async (_, _) => await RunWatcherAsync("uninstall"));
        var dropsMenu = new ToolStripMenuItem("Drops");
        dropsMenu.DropDownItems.AddRange([_dropItem, _watchItem, new ToolStripSeparator(), _watchStartItem, _watchInstallItem, _watchRemoveItem]);
        dropsMenu.DropDownOpening += (_, _) => UpdateWatchMenu();
        _dropWatch.StateChanged += () => { UpdateWatchMenu(); UpdateWatchNotice(); };
        _watchNoticeCheck.Tick += (_, _) => { _watchNoticeCheck.Stop(); UpdateWatchNotice(); };
        _dropWatch.GameOpened += OnDrop;
        UpdateWatchMenu();
        _autostartItem = new ToolStripMenuItem("Start with Windows") { CheckOnClick = true, Checked = _settings.StartWithWindows };
        _autostartItem.CheckedChanged += (_, _) =>
        {
            if (_applyingSettings) return;
            _settings.StartWithWindows = _autostartItem.Checked;
            _settings.Save();
            Autostart.Apply(_settings.StartWithWindows);
        };
        Autostart.Apply(_settings.StartWithWindows);

        // Item share: the overlay that shows friends' items, the feed that brings them, the key that shares yours.
        // The settings (on screen, over the game) hold the rest: what to show, for how long, where and how big.
        _overlay = new ItemOverlay(() => _settings, ChangeSettings, _keys);
        _overlay.LayoutDone += () => ToggleSettings(open: true);   // back to the settings the layout was opened from
        _feed = new ItemFeed(() => _settings, () => _game!.Running, OnSharedEvent, OnServerMessage, OnFeedConnected);
        _gameLog = new ClientLog(() => _settings, names => _ui.Post(_ => OnUnknownCharacters(names), null),
            path => _ui.Post(_ => ChangeSettings(s => s.ClientLogPath = path), null));
        _panelItem = new ToolStripMenuItem("Settings...", null, (_, _) => ToggleSettings(open: true));
        var itemsMenu = new ToolStripMenuItem("Item share");
        itemsMenu.DropDownItems.AddRange(
        [
            _panelItem,
            new ToolStripMenuItem("History of shared items", null, (_, _) => OpenHistory()),
            new ToolStripMenuItem("Hide the overlay now", null, (_, _) => _overlay.HideNow()),
        ]);

        // The group server is found through Tailscale by the agent itself; its address stays in config.json only.
        var settingsMenu = new ToolStripMenuItem("Settings");
        settingsMenu.DropDownItems.AddRange(
        [
            new ToolStripMenuItem("Open config.json", null, (_, _) => OpenPath(AppPaths.ConfigFile)),
            new ToolStripMenuItem("Modify PoE account...", null, async (_, _) => await SetupAndSyncAsync()),
        ]);

        // The site opens with a double-click on the icon; the admin asks for the logs from the server.
        var menu = new ContextMenuStrip();
        menu.Items.AddRange(
        [
            _statusItem,
            new ToolStripSeparator(),
            itemsMenu,
            dropsMenu,
            settingsMenu,
            new ToolStripMenuItem("Open the data folder", null, (_, _) => OpenPath(AppPaths.Root)),
            new ToolStripMenuItem($"Check for updates (you have v{Updater.Current.ToString(3)})", null, async (_, _) => await CheckForUpdateAsync(manual: true)),
            _autostartItem,
            new ToolStripSeparator(),
            new ToolStripMenuItem("About...", null, (_, _) => MessageBox.Show(
                About.Text(_settings, [_statusItem.Text ?? "", _dropFilter.Status, _watchItem.Text ?? ""]),
                "About PoE2 Frens", MessageBoxButtons.OK, MessageBoxIcon.Information)),
            new ToolStripMenuItem("Exit", null, (_, _) => ExitThread()),
        ]);

        _tray = new NotifyIcon
        {
            Icon = _trayIcon,
            Text = "PoE2 Frens",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => OpenSite();
        _tray.BalloonTipClicked += async (_, _) => { if (_tray.BalloonTipTitle == AccountBalloon) await SetupAndSyncAsync(); };
        _overlay.PageFailed += message => _tray.ShowBalloonTip(6000, "PoE2 Frens", message, ToolTipIcon.Warning);
        _dropFilter.CopyNotSelected += name => _tray.ShowBalloonTip(10000, "PoE2 Frens",
            $"Made the item filter \"{name}\": it looks and sounds like yours, and lets the group count drops. Select it once in the game's options (Game, Item Filter)."
            + (DropWatch.Installed ? "" : " Then install the drop watcher (menu, Drops)."),
            ToolTipIcon.Info);
        // Over the game, where the filter was just changed (a tray balloon without a server).
        _dropFilter.PickCopyReminder += name =>
            _ = NotifyAsync($"Don't forget to pick the filter with (Frens): \"{name}\" (Options, Game, Item Filter).", warn: true);

        Directory.CreateDirectory(AppPaths.Root);
        _configWatcher = new FileWatcher(AppPaths.Root, [Path.GetFileName(AppPaths.ConfigFile)], OnConfigFileChanged);
        RegisterKeys();

        _game = new GameMonitor(() => _settings.ReadGameLog && _gameLog.Following);
        _game.Changed += OnGameChanged;
        _periodicSync.Tick += (_, _) => Due(_periodicSync, _game.Running ? "periodic (game running)" : "periodic");
        _updateCheck.Tick += async (_, _) => { _updateCheck.Stop(); await CheckForUpdateAsync(manual: false); };
        _dropsUpload.Tick += async (_, _) => { _dropsUpload.Stop(); await SendDropsAsync(); };
        _gameLog.GameStarted += () => _ui.Post(_ => _game.LogSaysStarted(), null);
        _gameLog.Start();
        _game.Start();
        _feed.Start();   // after the game monitor: the feed tells the server whether the game runs
        _dropFilter.Start();
        _dropWatch.Start();
        UpdateWatchNotice();

        // First sync right after startup.
        _ = StartupAsync();
    }

    async Task StartupAsync()
    {
        await Task.Delay(2000);
        if (_updatedFrom is not null)
            _tray.ShowBalloonTip(4000, "PoE2 Frens", $"Updated to v{Updater.Current.ToString(3)}.", ToolTipIcon.Info);
        Updater.CleanUp();   // again, in case the previous agent was still closing when we started
        ForgetPoeSession();
        await SyncAsync("startup");
        Arm(_updateCheck, TimeSpan.Zero);
    }

    // ---------- When to sync ----------

    /// <summary>Sets an alarm (a one-shot timer) to go off after the given time.</summary>
    static void Arm(System.Windows.Forms.Timer alarm, TimeSpan wait)
    {
        alarm.Stop();
        alarm.Interval = (int)Math.Clamp(wait.TotalMilliseconds, 1000, int.MaxValue);
        alarm.Start();
    }

    /// <summary>A sync alarm went off. If the agent is busy (another sync, an update), it tries again in a minute.</summary>
    async void Due(System.Windows.Forms.Timer alarm, string reason)
    {
        alarm.Stop();
        if (!await SyncAsync(reason)) Arm(alarm, BusyRetry);
    }

    /// <summary>The next periodic sync: every GameRunningIntervalMinutes while playing, IdleIntervalMinutes otherwise
    /// (0 = none), counted from the last sync.</summary>
    void SchedulePeriodicSync()
    {
        var minutes = _game.Running ? _settings.GameRunningIntervalMinutes : _settings.IdleIntervalMinutes;
        if (minutes <= 0) { _periodicSync.Stop(); return; }
        Arm(_periodicSync, _lastSyncUtc + TimeSpan.FromMinutes(minutes) - DateTime.UtcNow);
    }

    void OnGameChanged(bool running)
    {
        SchedulePeriodicSync();
        ShowBounties();
        UpdateWatchNotice();   // a drop watcher update waits for the game's end
    }

    /// <summary>The open bounties stay on screen while the game is in front, if the setting is on.</summary>
    void ShowBounties()
    {
        if (_settings.ShowBounties && _game.Running)
        {
            if (_front is null) { _front = new FrontWatcher(); _front.Changed += ShowBounties; }
        }
        else { _front?.Dispose(); _front = null; }
        _overlay.SetBounties(_front?.GameInFront == true);
    }

    /// <summary>
    /// Agents up to 0.4 logged in to pathofexile2.com in their own browser profile (the WebView2 folder). Nothing uses
    /// that session any more, so its cookies don't stay on the PC.
    /// </summary>
    static void ForgetPoeSession()
    {
        try
        {
            if (!Directory.Exists(AppPaths.OldPoeSession)) return;
            Directory.Delete(AppPaths.OldPoeSession, recursive: true);
            Log.Info("Removed the old pathofexile2.com login (no longer needed: characters come from poe.ninja).");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Could not remove the old pathofexile2.com login folder: {ex.Message}");
        }
    }

    /// <summary>config.json was edited by hand: the new settings take effect now.</summary>
    void OnConfigFileChanged()
    {
        if (Settings.TryReload() is not { } fresh) return;
        var accountChanged = fresh.PoeAccount.Trim().Length > 0 && !string.Equals(fresh.PoeAccount.Trim(), _settings.PoeAccount.Trim(), StringComparison.OrdinalIgnoreCase);
        _settings = fresh;
        Log.Info("config.json changed: settings reloaded.");
        _applyingSettings = true;
        try
        {
            _autostartItem.Checked = _settings.StartWithWindows;
            Autostart.Apply(_settings.StartWithWindows);
        }
        finally { _applyingSettings = false; }
        RegisterKeys();
        _overlay.PushSettings();
        _settingsForm?.Reload();
        SchedulePeriodicSync();   // the intervals may have changed
        _game.Recheck();          // the game log may have been turned on or off
        ShowBounties();
        _ = _dropFilter.RefreshAsync("settings changed");   // it may have been turned on or off
        if (accountChanged) _ = SyncAsync("the PoE account changed");   // the server reads the characters with it
    }

    bool ShowSetup()
    {
        using var form = new SetupForm(() => _settings);
        var ok = form.ShowDialog() == DialogResult.OK;
        return ok;
    }

    async Task SetupAndSyncAsync()
    {
        if (ShowSetup()) await SyncAsync("after the setup window");
    }

    /// <summary>
    /// Looks for a newer release and, if allowed, installs it and restarts. Never runs during a sync
    /// (the restart would cut it short).
    /// </summary>
    async Task CheckForUpdateAsync(bool manual)
    {
        // From the menu, a window always answers (Windows may hide the balloons); the automatic check stays quiet.
        var window = manual ? ShowUpdateWindow() : null;
        if (_updating)
        {
            // The window already shows that check, or this one says the automatic check is running.
            if (window is { Working: false })
                window.Done("An update is already being checked or installed; the agent restarts by itself if there's a new version.");
            return;
        }
        if (_syncing)
        {
            if (manual) window!.Done("Busy syncing with the server; try again in a moment.");
            else Arm(_updateCheck, BusyRetry);
            return;
        }
        _updating = true;
        Arm(_updateCheck, UpdateCheckInterval);
        window?.Busy("Checking for updates...");
        try
        {
            var release = await Updater.FindNewerAsync();
            if (release is null)
            {
                window?.Done($"You have the latest version (v{Updater.Current.ToString(3)}).");
                return;
            }

            Log.Info($"Update: {release.Tag} is available (running v{Updater.Current}).");
            if (!Updater.CanInstall)
            {
                window?.Done($"{release.Tag} is available. This is a dev build, so it doesn't update itself.");
                return;
            }
            if (!manual && !_settings.AutoUpdate)
            {
                if (release.Version != _announcedUpdate)
                    _tray.ShowBalloonTip(8000, "PoE2 Frens", $"{release.Tag} is available. Install it from 'Check for updates' in the menu.", ToolTipIcon.Info);
                _announcedUpdate = release.Version;
                return;
            }

            _statusItem.Text = $"Downloading {release.Tag}...";
            window?.Progress($"Downloading {release.Tag}...", 0);
            var progress = window is null ? null
                : new Progress<double>(done => window.Progress($"Downloading {release.Tag}... {done:P0}", done));
            var folder = await Updater.DownloadAsync(release, progress);
            Log.Info($"Update: {release.Tag} downloaded and verified; restarting.");
            window?.Busy($"Installing {release.Tag}; the agent restarts in a moment.");
            window?.Refresh();
            // An install or a start of the drop watcher runs from the exe the update replaces: let it end.
            await _watcherRun;
            Updater.Install(folder);
            // Out at once, without the usual cleanup: the exe on disk is the new one now, and a single-file app loads
            // its assemblies lazily from its own path, so any code not loaded yet (WebView2 in the overlay's
            // Dispose, say) would fail and keep this agent running. Windows closes the handles, the drops are already
            // in drops.json, and the new agent waits for this one (see Program.cs).
            _tray.Visible = false;
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            Log.Error("Update failed", ex);
            Arm(_updateCheck, UpdateRetryInterval);
            _statusItem.Text = "Update failed (see the log)";
            window?.Done($"The update failed: {ex.Message}", problem: true);
        }
        finally
        {
            _updating = false;
        }
    }

    /// <summary>The "Check for updates" window: the one already open, brought to the front, or a new one.</summary>
    UpdateForm ShowUpdateWindow()
    {
        if (_updateForm is null || _updateForm.IsDisposed)
        {
            _updateForm = new UpdateForm();
            _updateForm.FormClosed += (_, _) => { _updateForm?.Dispose(); _updateForm = null; };
            _updateForm.Show();
        }
        _updateForm.Activate();
        return _updateForm;
    }

    /// <summary>Syncs with the group server; false if it couldn't start now (busy).</summary>
    async Task<bool> SyncAsync(string reason)
    {
        if (_syncing || _updating) return false;
        _syncing = true;
        _statusItem.Text = "Syncing...";
        Log.Info($"Sync ({reason})");
        var started = DateTime.UtcNow;

        try
        {
            var result = await _sync.RunAsync();
            switch (result.Status)
            {
                case SyncStatus.Ok:
                    _statusItem.Text = $"Last sync {DateTime.Now:HH:mm}: {result.Characters} characters on the site";
                    Log.Info($"Done in {(DateTime.UtcNow - started).TotalSeconds:0} s: {result.Characters} characters on the server.");
                    _ = _dropFilter.RefreshAsync("after a sync", fetchItems: true);   // the counted items may have changed
                    _ = SendDropsAsync();   // the server is there: whatever waits goes now
                    break;
                case SyncStatus.NoPoeAccount:
                    // The server reads the characters from poe.ninja by the PoE account: the setting, sent each round.
                    _statusItem.Text = "Your characters aren't on the site yet: set your PoE account";
                    Log.Warn("No PoE account yet: set it in Settings, 'Modify PoE account...' (or PoeAccount in config.json).");
                    if (!_announcedNoAccount && result.AccountMessage is null)
                        _tray.ShowBalloonTip(10000, AccountBalloon,
                            "Your characters come to the site from poe.ninja. Click here to enter your PoE account (Name#1234).", ToolTipIcon.Info);
                    _announcedNoAccount = true;
                    _ = _dropFilter.RefreshAsync("after a sync", fetchItems: true);
                    _ = SendDropsAsync();
                    break;
                default:
                    _statusItem.Text = $"Error: {result.Error}";
                    Log.Warn($"Sync failed after {(DateTime.UtcNow - started).TotalSeconds:0} s: {result.Error}");
                    break;
            }
            if (result.AccountMessage is { } message && message != _accountMessage)
                _tray.ShowBalloonTip(10000, AccountBalloon, message, result.AccountProblem ? ToolTipIcon.Warning : ToolTipIcon.Info);
            if (result.AccountMessage is not null) _accountMessage = result.AccountMessage;
            UpdateServerStatus(result.ServerProblem);
        }
        catch (Exception ex)
        {
            _statusItem.Text = $"Error: {ex.Message}";
            Log.Error("Sync failed", ex);
        }
        finally
        {
            // A failed sync counts too, so the next alarm waits a full interval instead of retrying at once.
            _lastSyncUtc = DateTime.UtcNow;
            _syncing = false;
            SchedulePeriodicSync();   // counted from this sync, whatever started it
        }
        return true;
    }

    /// <summary>The icon with a warning badge while the server is down. The balloon only shows on a change, not on every sync.</summary>
    void UpdateServerStatus(string? problem)
    {
        if (problem is not null)
        {
            _statusItem.Text += " · server problem";
            _tray.Icon = _trayWarningIcon;
            _tray.Text = Truncate($"PoE2 Frens: {problem}", 127);
            if (problem != _serverProblem)
            {
                _tray.ShowBalloonTip(8000, "PoE2 Frens", problem, ToolTipIcon.Warning);
                Log.Warn(problem);
            }
        }
        else
        {
            _tray.Icon = _trayIcon;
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

    // ---------- Drops ----------

    /// <summary>The game opened one of the copy's sound files: an item the group counts dropped (or was dropped from
    /// the inventory; both count, on trust).</summary>
    void OnDrop(string file, DateTime atUtc)
    {
        var item = _dropFilter.ItemFor(file);
        if (item is null) { Log.Info($"Drop watcher: the game opened {file}, which the filter copy doesn't use (any more)."); return; }
        _dropsSeen++;
        var place = _gameLog.Place;
        Log.Info($"Drop: {item} at {atUtc:HH:mm:ss.fff} UTC ({file}), {place?.AreaName ?? place?.Area ?? "zone unknown"}.");
        _dropQueue.Add(DropQueue.New(item, atUtc, place));
        if (!_dropsUpload.Enabled && !_sendingDrops) Arm(_dropsUpload, DropsDelay);
        UpdateWatchMenu();
    }

    /// <summary>Sends the drops that wait in drops.json. First the game loading the filter copy leaves the file unsent
    /// (<see cref="FilterLoad"/>), and drops too young to tell wait for the next round. No answer or 5xx: again later,
    /// waiting longer each time; 4xx: again in 10 minutes (the server refuses them as they are; they stay in the file).</summary>
    async Task SendDropsAsync()
    {
        if (_sendingDrops) return;
        _sendingDrops = true;
        try
        {
            var items = _dropFilter.ItemsWithSound;
            var sorting = FilterLoad.Sort(_dropQueue.Waiting, items, DateTime.UtcNow);
            foreach (var load in sorting.Loads)
            {
                _dropQueue.Remove(load);
                _dropsSeen = Math.Max(0, _dropsSeen - load.Count);
                Log.Info($"Drops: the game opened the sounds of {FilterLoad.Kinds(load)} of the copy's {items} items at once " +
                    $"({load.Count} files from {load[0].Opened:HH:mm:ss.fff} UTC): it loaded the filter. Those {load.Count} aren't drops; removed.");
            }
            foreach (var group in sorting.BigGroups.Where(g => _loggedGroups.Add(g[0].Id)))
                Log.Info($"Drops: {FilterLoad.Kinds(group)} different items at once (of {items}): {string.Join(", ", group.Select(d => d.Item))}.");
            if (sorting.Young.Count > 0) Arm(_dropsUpload, TimeSpan.FromSeconds(1));   // decided at the next round

            var before = _dropQueue.Count;
            if (await _dropQueue.SendAsync(_settings, sorting.Young) is not { } reply) return;
            if (reply.Ok)
            {
                _dropUploadFailures = 0;
                Log.Info($"Drops: {before - _dropQueue.Count} sent to the server, {_dropQueue.Count} still waiting.");
                if (_dropQueue.Count > 0) Arm(_dropsUpload, TimeSpan.FromSeconds(1));   // more than one request's worth
                return;
            }
            _dropUploadFailures++;
            var wait = reply.Retry ? ServerApi.Backoff(_dropUploadFailures, DropsRetryFirst, DropsRetryMax) : DropsRetryMax;
            Log.Warn($"Drops: not sent ({reply.Error}); {_dropQueue.Count} wait in drops.json, next try in {wait.TotalSeconds:0} s.");
            Arm(_dropsUpload, wait);
        }
        catch (Exception ex)
        {
            Log.Error("Drops: sending failed", ex);
            Arm(_dropsUpload, DropsRetryMax);
        }
        finally
        {
            _sendingDrops = false;
            UpdateWatchMenu();
        }
    }

    void UpdateWatchMenu()
    {
        var installed = DropWatch.Installed;
        var bundled = DropWatch.Bundled;
        var outdated = DropWatch.IsNewer(bundled, DropWatch.InstalledVersion);
        var stopped = installed && _dropWatch.Stopped;
        _watchItem.Text = Truncate(DropWatch.StateText(installed, _dropWatch.Connected, stopped,
            _dropWatch.ServiceError, _dropWatch.ServiceVersion, _dropsSeen), 120);
        if (_dropQueue.Count > 0) _watchItem.Text += $", {_dropQueue.Count} waiting to be sent";
        _watchInstallItem.Text = outdated
            ? $"Update the drop watcher to v{bundled!.ToString(3)} (asks for admin)..."
            : installed ? "Reinstall the drop watcher (asks for admin)..." : "Install the drop watcher (asks for admin)...";
        _watchInstallItem.Enabled = bundled is not null && !_watcherBusy;
        _watchRemoveItem.Enabled = !_watcherBusy;
        _watchStartItem.Visible = stopped;
        _watchStartItem.Enabled = bundled is not null && !_watcherBusy;
        _watchRemoveItem.Visible = installed;
    }

    readonly WatcherNotices _watchNotices = new();
    readonly System.Windows.Forms.Timer _watchNoticeCheck = new();
    WatcherNoticeForm? _watchNoticeForm;   // while a notice is on screen
    string? _watcherProblem;               // why the last install or start failed

    /// <summary>The notice that stays on screen while the drop watcher is stopped, or older than the one this agent
    /// brought. Its button asks for admin; the agent never does it by itself, so no prompt comes out of nowhere.</summary>
    void UpdateWatchNotice()
    {
        var bundled = DropWatch.Bundled;
        var installed = DropWatch.InstalledVersion;
        var before = _watchNotices.Current;
        var notice = _watchNotices.Update(DropWatch.Installed && _dropWatch.Stopped, DropWatch.IsNewer(bundled, installed), _watcherBusy, _game.Running, DateTime.UtcNow);
        if (_watchNotices.LookAgainAt is { } at) Arm(_watchNoticeCheck, at - DateTime.UtcNow);
        else _watchNoticeCheck.Stop();
        if (notice != before) Log.Info($"Drop watcher: notice on screen: {notice}.");
        if (notice == WatcherNotice.None)
        {
            _watcherProblem = null;
            _watchNoticeForm?.Dispose();
            _watchNoticeForm = null;
            return;
        }
        if (_watchNoticeForm is null)
        {
            _watchNoticeForm = new WatcherNoticeForm();
            _watchNoticeForm.Accepted += async () =>
                await RunWatcherAsync(DropWatch.IsNewer(DropWatch.Bundled, DropWatch.InstalledVersion) ? "install" : "start");
            _watchNoticeForm.HideClicked += () => { _watchNotices.Hide(); UpdateWatchNotice(); };
        }
        var (title, text, action) = WatcherNotices.Words(notice, bundled, installed, _watcherProblem);
        _watchNoticeForm.Say(title, text, action, _watcherBusy);
    }

    bool _watcherBusy;   // an install, start or uninstall runs: not a second one at the same time
    Task _watcherRun = Task.CompletedTask;

    /// <summary>Installs, updates, starts or removes the service: the user approves the admin prompt.</summary>
    Task RunWatcherAsync(string verb) => _watcherBusy ? _watcherRun : _watcherRun = RunWatcherOnceAsync(verb);

    async Task RunWatcherOnceAsync(string verb)
    {
        _watcherBusy = true;
        UpdateWatchMenu();
        UpdateWatchNotice();
        Log.Info($"Drop watcher: {verb} (asking for admin).");
        string? problem;
        try { problem = await DropWatch.RunAsAdminAsync(verb); }
        catch (Exception ex) { problem = ex.Message; }
        _watcherBusy = false;
        _watcherProblem = problem;
        if (problem is null) Log.Info($"Drop watcher: {verb} done.");
        else Log.Warn($"Drop watcher: {verb} failed: {problem}");
        _tray.ShowBalloonTip(5000, "PoE2 Frens", problem is null
                ? verb switch
                {
                    "install" => "The drop watcher is installed: drops are counted.",
                    "start" => "The drop watcher runs again: drops are counted.",
                    _ => "The drop watcher is removed.",
                }
                : $"The drop watcher's {verb} failed: {problem}",
            problem is null ? ToolTipIcon.Info : ToolTipIcon.Warning);
        _dropWatch.Start();
        UpdateWatchMenu();
        UpdateWatchNotice();
    }

    // ---------- Item share ----------

    /// <summary>An event from the server: a friend's item to show, or the same item again (restart its countdown).</summary>
    /// <summary>A typed message from the server on the item connection (UI thread): what the agent used to learn only at
    /// its next sync.</summary>
    void OnServerMessage(string type, JsonNode? data)
    {
        switch (type)
        {
            case AgentTypes.DropItems:
                _ = _dropFilter.RefreshAsync("the server's counted drops changed", fetchItems: true);
                break;
            case AgentTypes.SendLogs:
                _ = LogUpload.SendAsync(_settings, "requested by the admin");
                break;
            case AgentTypes.ResendLog:
                if (data?["since"] is JsonValue v && v.TryGetValue<string>(out var since)) _gameLog.Reread(since, "requested by the admin");
                else Log.Warn("Item feed: a re-read request without a time; ignored.");
                break;
            default:
                Log.Info($"Item feed: a message this version doesn't know ({type}).");
                break;
        }
    }

    /// <summary>The item connection opened (again): the counted drops may have changed while it was down.</summary>
    void OnFeedConnected() => _ = _dropFilter.RefreshAsync("connected to the server", fetchItems: true);

    void OnSharedEvent(JsonObject e)
    {
        var itemId = e["itemId"]?.GetValue<long>() ?? 0;
        switch (e["type"]?.GetValue<string>())
        {
            case "item":
                var from = e["from"]?.GetValue<string>() ?? "A friend";
                Log.Info($"Item share: {from} shared item #{itemId}.");
                Run(() => _overlay.ShowItemAsync(itemId, from, e["text"]?.GetValue<string>() ?? "", from == _settings.FriendName));
                break;
            case "refresh":
                Run(() => _overlay.RefreshAsync(itemId));
                break;
            case "first":
                // A friend got somewhere first (a level or a zone); the server sends it to everyone.
                if (!_settings.ShowFirsts) break;
                var text = e["text"]?.GetValue<string>() ?? "";
                Log.Info($"First: {text}");
                if (text.Length > 0) Run(() => _overlay.ToastAsync(text, false));
                break;
        }
    }

    /// <summary>The game log names a character this agent doesn't know yet (new or renamed): a sync asks the server,
    /// which finds it on poe.ninja within minutes.</summary>
    async void OnUnknownCharacters(IReadOnlyList<string> names)
    {
        if (DateTime.UtcNow - _lastNewCharacterSyncUtc < TimeSpan.FromMinutes(10)) return;
        _lastNewCharacterSyncUtc = DateTime.UtcNow;
        var ran = await SyncAsync($"new character in the game log ({string.Join(", ", names)})");
        // Busy, or no server: it didn't ask, so the next events may in a minute.
        if (!ran || _serverProblem is not null) _lastNewCharacterSyncUtc = DateTime.UtcNow - TimeSpan.FromMinutes(9);
    }

    /// <summary>The share key: copies the item under the mouse (the game's Ctrl+Alt+C) and sends it.</summary>
    async Task ShareItemAsync()
    {
        var text = await ItemCopy.CopyHoveredItemAsync() ?? "";
        if (!ItemShare.LooksLikeItem(text))
        {
            Log.Info("Item share: no item under the mouse.");
            await NotifyAsync("No item under the mouse. Hover an item, then press the key.", warn: true);
            return;
        }
        var (message, ok) = await ItemShare.SendAsync(_settings, text);
        await NotifyAsync(message, warn: !ok);
    }

    /// <summary>A short message for the player, in the overlay (seen over the game); a tray balloon without a server.</summary>
    async Task NotifyAsync(string text, bool warn)
    {
        if (string.IsNullOrWhiteSpace(_settings.ServerUrl))
            _tray.ShowBalloonTip(4000, "PoE2 Frens", text, warn ? ToolTipIcon.Warning : ToolTipIcon.Info);
        else
            await _overlay.ToastAsync(text, warn);
    }

    /// <summary>The share key and the settings key from the settings (at startup and whenever they change).
    /// The settings key works in game, and also closes the settings window while it's open.</summary>
    void RegisterKeys()
    {
        if (_keysPaused)
        {
            _keys.Unbind("share");
            _keys.Unbind("settings");
            _keys.Unbind("recent");
            return;
        }
        Bind("share", _settings.ShareHotkey, GameWatcher.IsGameInFront, () => Run(ShareItemAsync));
        Bind("settings", _settings.SettingsHotkey, () => GameWatcher.IsGameInFront() || _settingsForm is not null, () => ToggleSettings());
        Bind("recent", _settings.RecentHotkey, GameWatcher.IsGameInFront, () => Run(_overlay.ToggleRecentAsync));
        _panelItem.Text = $"Settings ({_keys.Current("settings") ?? "no key"}, share: {_keys.Current("share") ?? "not set"})...";
    }

    /// <summary>Opens or closes the item share settings window (the settings key, or the tray menu).</summary>
    void ToggleSettings(bool? open = null)
    {
        if (_settingsForm is { } current)
        {
            if (open == true) current.Activate();
            else current.Close();
            return;
        }
        if (open == false) return;

        var form = new SettingsForm(new SettingsForm.Actions(
            Current: () => _settings,
            Change: ChangeSettings,
            PauseKeys: paused => { _keysPaused = paused; RegisterKeys(); },
            ChangeLayout: () => Run(_overlay.StartLayoutAsync),
            TestBountySound: () => Run(_overlay.TestBountySoundAsync),
            OpenHistory: OpenHistory,
            FoundGameLog: () => _gameLog.FoundPath));
        form.FormClosed += (_, _) => { _settingsForm = null; form.Dispose(); };
        _settingsForm = form;
        form.Show();
    }

    void Bind(string name, string text, Func<bool> when, Action action)
    {
        var wanted = KeyHook.Parse(text) is { } keys ? KeyHook.Format(keys) : text;
        if (_keys.Current(name) == wanted) return;
        if (_keys.Bind(name, wanted, when, action))
        {
            _failedKeys.Remove(wanted);
            Log.Info($"Key for {name}: {wanted}");
        }
        else if (_failedKeys.Add(wanted))
        {
            Log.Warn($"Key for {name} \"{wanted}\" can't be used (not a valid key combination).");
            _tray.ShowBalloonTip(6000, "PoE2 Frens", $"The key {wanted} ({name}) can't be used. Choose another one in the settings.", ToolTipIcon.Warning);
        }
    }

    void ChangeSettings(Action<Settings> change)
    {
        change(_settings);
        _settings.Save();
        RegisterKeys();   // a key changed in the settings works at once
        _overlay.PushSettings();
        SchedulePeriodicSync();
        _game.Recheck();
        ShowBounties();
    }

    /// <summary>The group's site (double-click on the icon).</summary>
    void OpenSite()
    {
        if (string.IsNullOrWhiteSpace(_settings.ServerUrl))
            _tray.ShowBalloonTip(4000, "PoE2 Frens", "The group server isn't found yet.", ToolTipIcon.Warning);
        else
            OpenPath(_settings.ServerUrl.TrimEnd('/') + "/");
    }

    void OpenHistory()
    {
        if (string.IsNullOrWhiteSpace(_settings.ServerUrl))
            _tray.ShowBalloonTip(4000, "PoE2 Frens", "The group server isn't found yet.", ToolTipIcon.Warning);
        else
            OpenPath(_settings.ServerUrl.TrimEnd('/') + "/#shared");
    }

    /// <summary>Starts a task from a UI event and logs it if it fails.</summary>
    static async void Run(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { Log.Error("Item share failed", ex); }
    }

    static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    static void OpenPath(string path) =>
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    protected override void ExitThreadCore()
    {
        foreach (var alarm in new[] { _periodicSync, _updateCheck, _dropsUpload, _watchNoticeCheck }) alarm.Dispose();
        _watchNoticeForm?.Dispose();
        _front?.Dispose();
        _game.Dispose();
        _configWatcher.Dispose();
        _dropFilter.Dispose();
        _dropWatch.Dispose();
        _feed.Stop();
        _gameLog.Stop();
        _keys.Dispose();
        _overlay.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        base.ExitThreadCore();
    }
}
