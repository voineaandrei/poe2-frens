using System.Runtime.InteropServices;

namespace Poe2Frens.Agent;

/// <summary>
/// The item share settings (the settings key, F9 by default, or the tray menu). A plain window of the agent: it works
/// without the group server, because everything here lives in config.json. Every change is saved at once.
/// Only "Change layout" needs the server: the zones are moved on the overlay itself, with sample items drawn like the game.
/// When it closes, the focus goes back to the window that had it (normally the game).
/// </summary>
sealed class SettingsForm : Form
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);

    public sealed record Actions(
        Func<Settings> Current,
        Action<Action<Settings>> Change,
        Action<bool> PauseKeys,   // true while a new key is being chosen: the current keys mustn't act
        Action ChangeLayout,
        Action TestBountySound,
        Action OpenHistory,
        Func<string?> FoundGameLog);   // the Client.txt found automatically, if any

    readonly Actions _do;
    // The key being chosen right here (no second window: it could end up under this always-on-top one).
    (string Which, Label Key, Button Change)? _choosing;
    readonly IntPtr _previousForeground = GetForegroundWindow();
    readonly Label _shareKey = KeyLabel(), _settingsKey = KeyLabel(), _recentKey = KeyLabel(), _duration = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    readonly CheckBox _allow = Check("Show friends' items"), _pinned = Check("Keep items until closed"), _own = Check("Show my own shares"), _bounties = Check("Show the open bounties in game"),
        _firsts = Check("Show when a friend gets somewhere first"), _gameLog = Check("Send my levels, zones and passives (game log)");
    readonly Label _logPath = new() { AutoSize = false, Width = 300, Height = 34, Anchor = AnchorStyles.Left, AutoEllipsis = true };
    readonly Button _logAuto = new() { Text = "Automatic", AutoSize = true };
    readonly ToolTip _tips = new();
    readonly TrackBar _durationBar = new() { Minimum = 3, Maximum = 60, TickFrequency = 3, SmallChange = 1, LargeChange = 5, Width = 200, AutoSize = false, Height = 30 };
    readonly TrackBar _bountyBar = new() { Minimum = 0, Maximum = 100, TickFrequency = 10, SmallChange = 5, LargeChange = 10, Width = 200, AutoSize = false, Height = 30 };
    readonly Label _bounty = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    readonly System.Windows.Forms.Timer _bountyTest = new() { Interval = 400 };   // the slider stopped: play the sound once
    bool _filling;

    public SettingsForm(Actions actions)
    {
        _do = actions;
        Text = "PoE2 Frens — settings";
        Icon = AppIcon.Value;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        TopMost = true;   // over the game (Windowed or Windowed Fullscreen)
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(14);
        KeyPreview = true;

        var grid = new TableLayoutPanel { ColumnCount = 3, AutoSize = true, Dock = DockStyle.Fill };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        AddKeyRow(grid, "Share item", _shareKey, "share");
        AddKeyRow(grid, "Open settings", _settingsKey, "settings");
        AddKeyRow(grid, "Recent shares", _recentKey, "recent");
        AddFullRow(grid, Separator());
        AddFullRow(grid, _allow);
        AddFullRow(grid, _pinned);
        grid.Controls.Add(new Label { Text = "Time on screen", AutoSize = true, Anchor = AnchorStyles.Left });
        grid.Controls.Add(_durationBar);
        grid.Controls.Add(_duration);
        AddFullRow(grid, _own);
        AddFullRow(grid, _bounties);
        grid.Controls.Add(new Label { Text = "Bounty sounds", AutoSize = true, Anchor = AnchorStyles.Left });
        grid.Controls.Add(_bountyBar);
        grid.Controls.Add(_bounty);
        AddFullRow(grid, Separator());
        AddFullRow(grid, _firsts);
        AddFullRow(grid, _gameLog);
        AddGameLogRow(grid);
        AddFullRow(grid, Separator());

        var layout = new Button { Text = "Change layout...", AutoSize = true };
        var history = new Button { Text = "History", AutoSize = true };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        layout.Click += (_, _) => { Close(); _do.ChangeLayout(); };
        history.Click += (_, _) => _do.OpenHistory();
        close.Click += (_, _) => Close();
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
        buttons.Controls.AddRange([layout, history, close]);
        AddFullRow(grid, buttons);
        AddFullRow(grid, new Label
        {
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Text = "Changes are saved at once. \"Change layout\" moves the items on screen\n(it needs the group server, for the sample items).",
        });
        Controls.Add(grid);
        CancelButton = close;

        _allow.CheckedChanged += (_, _) => Save(s => s.AllowItemOverlays = _allow.Checked);
        _pinned.CheckedChanged += (_, _) => Save(s => s.PinItemsByDefault = _pinned.Checked);
        _own.CheckedChanged += (_, _) => Save(s => s.ShowMyOwnItems = _own.Checked);
        _bounties.CheckedChanged += (_, _) => Save(s => s.ShowBounties = _bounties.Checked);
        _firsts.CheckedChanged += (_, _) => Save(s => s.ShowFirsts = _firsts.Checked);
        _gameLog.CheckedChanged += (_, _) => Save(s => s.ReadGameLog = _gameLog.Checked);
        _durationBar.ValueChanged += (_, _) =>
        {
            _duration.Text = $"{_durationBar.Value} s";
            Save(s => s.ItemOverlaySeconds = _durationBar.Value);
        };
        _bountyBar.ValueChanged += (_, _) =>
        {
            _bounty.Text = BountyText();
            Save(s => s.BountyVolume = _bountyBar.Value);
            _bountyTest.Stop();
            if (!_filling && _bountyBar.Value > 0) _bountyTest.Start();
        };
        _bountyTest.Tick += (_, _) => { _bountyTest.Stop(); _do.TestBountySound(); };
        Fill();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Activate();   // opened from a key pressed in game: come to the front with the focus
    }

    /// <summary>While a key is being chosen, the next key pressed here is the new key; Esc cancels.</summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_choosing is not { } choosing) return base.ProcessCmdKey(ref msg, keyData);
        var code = keyData & Keys.KeyCode;
        if (code is Keys.ControlKey or Keys.ShiftKey or Keys.Menu or Keys.LWin or Keys.RWin) return true;   // wait for the key itself
        if (keyData == Keys.Escape) { StopChoosing(); return true; }

        var picked = KeyHook.Format(keyData);
        var s = _do.Current();
        string[] others = choosing.Which switch
        {
            "share" => [s.SettingsHotkey, s.RecentHotkey],
            "settings" => [s.ShareHotkey, s.RecentHotkey],
            _ => [s.ShareHotkey, s.SettingsHotkey],
        };
        if (others.Any(other => KeyHook.Parse(other) is { } otherKeys && KeyHook.Format(otherKeys) == picked))
        {
            choosing.Key.Text = $"{picked} is taken, press another";
            return true;
        }
        _do.Change(c =>
        {
            switch (choosing.Which)
            {
                case "share": c.ShareHotkey = picked; break;
                case "settings": c.SettingsHotkey = picked; break;
                default: c.RecentHotkey = picked; break;
            }
        });
        StopChoosing();
        return true;
    }

    void StartChoosing(string which, Label key, Button change)
    {
        if (_choosing is not null) StopChoosing();
        _choosing = (which, key, change);
        _do.PauseKeys(true);
        key.Text = "Press a key...";
        change.Text = "Cancel";
    }

    void StopChoosing()
    {
        if (_choosing is not { } choosing) return;
        _choosing = null;
        choosing.Change.Text = "Change...";
        _do.PauseKeys(false);
        Fill();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        StopChoosing();   // only keys pressed in this window count; elsewhere (in game) the keys work again
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        StopChoosing();
        _bountyTest.Dispose();
        base.OnFormClosed(e);
        if (_previousForeground != IntPtr.Zero) SetForegroundWindow(_previousForeground);
    }

    /// <summary>config.json was edited by hand while the window is open: show the new values.</summary>
    public void Reload()
    {
        if (_choosing is null) Fill();
    }

    /// <summary>Shows the settings as they are in config.json.</summary>
    void Fill()
    {
        _filling = true;
        var s = _do.Current();
        _shareKey.Text = s.ShareHotkey.Length > 0 ? s.ShareHotkey : "not set";
        _settingsKey.Text = s.SettingsHotkey.Length > 0 ? s.SettingsHotkey : "not set";
        _recentKey.Text = s.RecentHotkey.Length > 0 ? s.RecentHotkey : "not set";
        _allow.Checked = s.AllowItemOverlays;
        _pinned.Checked = s.PinItemsByDefault;
        _own.Checked = s.ShowMyOwnItems;
        _bounties.Checked = s.ShowBounties;
        _firsts.Checked = s.ShowFirsts;
        _gameLog.Checked = s.ReadGameLog;
        FillGameLog(s);
        _durationBar.Value = Math.Clamp(s.ItemOverlaySeconds, _durationBar.Minimum, _durationBar.Maximum);
        _duration.Text = $"{_durationBar.Value} s";
        _bountyBar.Value = Math.Clamp(s.BountyVolume, _bountyBar.Minimum, _bountyBar.Maximum);
        _bounty.Text = BountyText();
        _filling = false;
    }

    string BountyText() => _bountyBar.Value == 0 ? "Off" : $"{_bountyBar.Value}%";

    // ---------- Where Client.txt is ----------

    void AddGameLogRow(TableLayoutPanel grid)
    {
        var browse = new Button { Text = "Browse...", AutoSize = true };
        browse.Click += (_, _) => BrowseGameLog();
        _logAuto.Click += (_, _) => { _do.Change(s => s.ClientLogPath = ""); Fill(); };
        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty, Anchor = AnchorStyles.Left };
        buttons.Controls.AddRange([browse, _logAuto]);
        grid.Controls.Add(new Label { Text = "Client.txt", AutoSize = true, Anchor = AnchorStyles.Left });
        grid.Controls.Add(_logPath);
        grid.Controls.Add(buttons);
    }

    void FillGameLog(Settings s)
    {
        string text;
        if (s.ClientLogPath.Length > 0)
            text = File.Exists(s.ClientLogPath) ? s.ClientLogPath : $"Not found: {s.ClientLogPath}";
        else
            text = _do.FoundGameLog() is { } found ? $"Found automatically: {found}"
                : "Found automatically once the game runs (or choose it with Browse)";
        _logPath.Text = text;
        _logPath.ForeColor = text.StartsWith("Not found") ? Color.Firebrick : SystemColors.ControlText;
        _tips.SetToolTip(_logPath, text);
        _logAuto.Enabled = s.ClientLogPath.Length > 0;
    }

    void BrowseGameLog()
    {
        var current = _do.Current().ClientLogPath is { Length: > 0 } set ? set : _do.FoundGameLog();
        using var dialog = new OpenFileDialog
        {
            Title = "The game's Client.txt (in the \"logs\" folder where Path of Exile 2 is installed)",
            Filter = "Client.txt|Client.txt|Text files (*.txt)|*.txt",
            FileName = "Client.txt",
            InitialDirectory = current is not null && Path.GetDirectoryName(current) is { } folder && Directory.Exists(folder) ? folder : "",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        _do.Change(s => s.ClientLogPath = dialog.FileName);
        Fill();
    }

    void Save(Action<Settings> change)
    {
        if (!_filling) _do.Change(change);
    }

    void AddKeyRow(TableLayoutPanel grid, string name, Label key, string which)
    {
        var change = new Button { Text = "Change...", AutoSize = true };
        change.Click += (_, _) =>
        {
            if (_choosing?.Which == which) StopChoosing();
            else StartChoosing(which, key, change);
        };
        grid.Controls.Add(new Label { Text = name, AutoSize = true, Anchor = AnchorStyles.Left });
        grid.Controls.Add(key);
        grid.Controls.Add(change);
    }

    static void AddFullRow(TableLayoutPanel grid, Control control)
    {
        grid.Controls.Add(control);
        grid.SetColumnSpan(control, 3);
    }

    static Label KeyLabel() => new()
    {
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Font = new Font("Segoe UI", 10f, FontStyle.Bold),
        Padding = new Padding(0, 0, 12, 0),
    };

    static CheckBox Check(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left };

    static Label Separator() => new() { BorderStyle = BorderStyle.Fixed3D, Height = 2, Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 6) };
}
