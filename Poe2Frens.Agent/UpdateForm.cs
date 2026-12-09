namespace Poe2Frens.Agent;

/// <summary>
/// The small window "Check for updates" opens: it says what the check found, or shows the download's progress, so the
/// friend always sees an answer (Windows may hide the tray's balloons). Automatic updates don't open it.
/// </summary>
sealed class UpdateForm : Form
{
    readonly Label _text = new() { AutoSize = true, MaximumSize = new Size(360, 0), Margin = new Padding(0, 0, 0, 10) };
    readonly ProgressBar _bar = new() { Width = 360, Height = 18, Minimum = 0, Maximum = 1000 };
    readonly Button _close = new() { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel, Visible = false };

    /// <summary>A check or a download is running (the window shows it); false once it says the answer.</summary>
    public bool Working { get; private set; }

    public UpdateForm()
    {
        Text = "PoE2 Frens — updates";
        Icon = AppIcon.Value;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);
        Font = new Font("Segoe UI", 10f);
        MinimumSize = new Size(420, 0);

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 12, 0, 0) };
        buttons.Controls.Add(_close);
        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        layout.Controls.Add(_text);
        layout.Controls.Add(_bar);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        CancelButton = _close;
        _close.Click += (_, _) => Close();
    }

    /// <summary>Working, with no way to tell how far along (checking, installing).</summary>
    public void Busy(string text)
    {
        if (IsDisposed) return;   // closed by the friend: the update goes on without it
        Working = true;
        _text.Text = text;
        _bar.Style = ProgressBarStyle.Marquee;
        _bar.Visible = true;
        _close.Visible = false;
    }

    /// <summary>The download, from 0 to 1.</summary>
    public void Progress(string text, double done)
    {
        if (IsDisposed) return;
        Working = true;
        _text.Text = text;
        _bar.Style = ProgressBarStyle.Continuous;
        _bar.Value = (int)Math.Clamp(done * _bar.Maximum, 0, _bar.Maximum);
        _bar.Visible = true;
        _close.Visible = false;
    }

    /// <summary>The answer: nothing runs any more, the friend closes the window.</summary>
    public void Done(string text, bool problem = false)
    {
        if (IsDisposed) return;
        Working = false;
        _text.Text = text;
        _text.ForeColor = problem ? Color.Firebrick : SystemColors.ControlText;
        _bar.Visible = false;
        _close.Visible = true;
        _close.Focus();
    }
}
