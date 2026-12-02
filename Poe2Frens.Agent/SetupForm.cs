namespace Poe2Frens.Agent;

/// <summary>
/// The server address, for the rare case when the automatic Tailscale search doesn't find it.
/// Empty = the agent searches by itself.
/// </summary>
sealed class SetupForm : Form
{
    readonly Settings _settings;
    readonly TextBox _server = new() { Width = 340, PlaceholderText = "automat (prin Tailscale)" };
    readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(340, 0) };
    readonly Button _save = new() { Text = "Save", AutoSize = true };

    public SetupForm(Settings settings)
    {
        _settings = settings;
        Text = "PoE2 Frens — server";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);
        Font = new Font("Segoe UI", 10f);

        _server.Text = settings.ServerUrl;
        _status.Text = string.IsNullOrWhiteSpace(settings.FriendName)
            ? "Not connected to the server yet."
            : $"Connected as {settings.FriendName}.";

        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 12, 0, 0) };
        buttons.Controls.AddRange([_save, cancel]);

        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        layout.Controls.Add(new Label
        {
            AutoSize = true,
            MaximumSize = new Size(340, 0),
            Text = "Usually there's nothing to fill in: the agent finds the server through Tailscale by itself. " +
                   "Leave empty for automatic search.",
            Margin = new Padding(0, 0, 0, 12),
        });
        layout.Controls.Add(new Label { Text = "Server address", AutoSize = true });
        layout.Controls.Add(_server);
        layout.Controls.Add(_status);
        layout.Controls.Add(buttons);
        Controls.Add(layout);

        AcceptButton = _save;
        CancelButton = cancel;
        _save.Click += async (_, _) => await SaveAsync();
    }

    async Task SaveAsync()
    {
        var url = _server.Text.Trim().TrimEnd('/');
        if (url.Length > 0 && !url.Contains("://")) url = "http://" + url;

        _save.Enabled = false;
        UseWaitCursor = true;
        _status.ForeColor = SystemColors.ControlText;
        _status.Text = "Verific...";
        try
        {
            _settings.ServerUrl = url;
            var problem = await ServerLink.EnsureAsync(_settings);
            if (problem is null)
            {
                _settings.Save();
                DialogResult = DialogResult.OK;
                return;
            }
            _status.ForeColor = Color.Firebrick;
            _status.Text = problem;
        }
        finally
        {
            _save.Enabled = true;
            UseWaitCursor = false;
        }
    }
}
