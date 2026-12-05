namespace Poe2Frens.Agent;

/// <summary>
/// The PoE account (the server reads the characters from poe.ninja with it) and the server address, for the rare case
/// when the automatic Tailscale search doesn't find it (empty = the agent searches by itself).
/// </summary>
sealed class SetupForm : Form
{
    readonly Settings _settings;
    readonly TextBox _account = new() { Width = 340, PlaceholderText = "Name#1234" };
    readonly TextBox _server = new() { Width = 340, PlaceholderText = "automatic (through Tailscale)" };
    readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(340, 0) };
    readonly Button _save = new() { Text = "Save", AutoSize = true };

    public SetupForm(Settings settings)
    {
        _settings = settings;
        Text = "PoE2 Frens — group server and PoE account";
        Icon = AppIcon.Value;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);
        Font = new Font("Segoe UI", 10f);

        _account.Text = settings.PoeAccount;
        _server.Text = settings.ServerUrl;
        _status.Text = string.IsNullOrWhiteSpace(settings.FriendName)
            ? "Not connected to the server yet."
            : $"Connected as {settings.FriendName}.";

        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 12, 0, 0) };
        buttons.Controls.AddRange([_save, cancel]);

        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        layout.Controls.Add(new Label { Text = "Your PoE account", AutoSize = true });
        layout.Controls.Add(_account);
        layout.Controls.Add(new Label
        {
            AutoSize = true,
            MaximumSize = new Size(340, 0),
            ForeColor = SystemColors.GrayText,
            Text = "With the #1234, as pathofexile.com shows it under My Account. The site gets your characters from poe.ninja with it.",
            Margin = new Padding(0, 2, 0, 16),
        });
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
        var url = Settings.NormalizeServerUrl(_server.Text);
        var account = _account.Text.Trim();
        if (account.Length > 0 && !CharacterSync.IsPoeAccount(account))
        {
            _status.ForeColor = Color.Firebrick;
            _status.Text = "That isn't a PoE account: write it as Name#1234, with the number after #.";
            _account.Focus();
            return;
        }

        _save.Enabled = false;
        UseWaitCursor = true;
        _status.ForeColor = SystemColors.ControlText;
        _status.Text = "Checking...";
        try
        {
            _settings.ServerUrl = url;
            _settings.PoeAccount = account;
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
