namespace Poe2Frens.Agent;

/// <summary>
/// The notice about the drop watcher that stays on screen, also over the game (Windowed or Windowed Fullscreen), until
/// the service is fine or the player hides it: a tray balloon goes away by itself, and Windows may not show it at all.
/// It never takes the focus. It sits at the top middle of the game's screen; dragging moves it.
/// </summary>
sealed class WatcherNoticeForm : Form
{
    const int WsExTopmost = 0x8, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;
    static readonly Color Back = Color.FromArgb(32, 28, 24), Amber = Color.FromArgb(240, 170, 50), Light = Color.FromArgb(235, 228, 215);

    readonly Label _title = new() { AutoSize = true, ForeColor = Amber, Font = new Font("Segoe UI", 10.5f, FontStyle.Bold), Margin = new Padding(0, 0, 0, 4) };
    readonly Label _text = new() { AutoSize = true, MaximumSize = new Size(380, 0), ForeColor = Light, Margin = new Padding(0, 0, 0, 10) };
    readonly Button _do = Button(), _hide = Button();
    Point? _dragFrom;

    /// <summary>The button that solves it (Start, Update).</summary>
    public event Action? Accepted;
    public event Action? HideClicked;

    public WatcherNoticeForm()
    {
        Text = "PoE2 Frens: drop watcher";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Back;
        Font = new Font("Segoe UI", 9.5f);
        Padding = new Padding(16, 12, 16, 12);

        _hide.Text = "Hide";
        var buttons = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty };
        buttons.Controls.AddRange([_do, _hide]);
        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Location = new Point(Padding.Left, Padding.Top) };
        layout.Controls.Add(_title);
        layout.Controls.Add(_text);
        layout.Controls.Add(buttons);
        Controls.Add(layout);

        _do.Click += (_, _) => Accepted?.Invoke();
        _hide.Click += (_, _) => HideClicked?.Invoke();
        foreach (var part in new Control[] { this, layout, _title, _text, buttons }) MakeDraggable(part);
        Paint += (_, e) => ControlPaint.DrawBorder(e.Graphics, ClientRectangle, Amber, ButtonBorderStyle.Solid);
    }

    /// <summary>Shows it, or changes the one on screen. Without <paramref name="action"/> there's nothing to click but Hide.</summary>
    public void Say(string title, string text, string? action, bool busy)
    {
        _title.Text = title;
        _text.Text = text;
        _do.Text = busy ? "Waiting for Windows..." : action ?? "";
        _do.Visible = action is not null;
        _do.Enabled = _hide.Enabled = !busy;
        if (Visible) return;
        var game = GameWatcher.GameWindow();
        var screen = (game != IntPtr.Zero ? Screen.FromHandle(game) : Screen.PrimaryScreen!).WorkingArea;
        Location = new Point(screen.Left + (screen.Width - PreferredSize.Width) / 2, screen.Top + 24);
        Show();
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

    void MakeDraggable(Control part)
    {
        part.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) _dragFrom = new Point(MousePosition.X - Left, MousePosition.Y - Top); };
        part.MouseMove += (_, _) => { if (_dragFrom is { } from) Location = new Point(MousePosition.X - from.X, MousePosition.Y - from.Y); };
        part.MouseUp += (_, _) => _dragFrom = null;
    }

    static Button Button() => new()
    {
        AutoSize = true,
        FlatStyle = FlatStyle.Flat,
        ForeColor = Light,
        BackColor = Color.FromArgb(58, 50, 42),
        Padding = new Padding(6, 1, 6, 1),
        Margin = new Padding(0, 0, 8, 0),
    };
}
