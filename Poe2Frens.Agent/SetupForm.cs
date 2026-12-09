using System.Diagnostics;

namespace Poe2Frens.Agent;

/// <summary>
/// The PoE account (the server reads the characters from poe.ninja with it) and the server address, for the rare case
/// when the automatic Tailscale search doesn't find it (empty = the agent searches by itself).
/// A new or changed account is checked with poe.ninja (through the server) before it's saved: the window shows the
/// characters found, or warns when poe.ninja doesn't know it and saves only on a second click ("Save anyway"), with a
/// link to the friend's profile on pathofexile.com to check the name.
/// </summary>
sealed class SetupForm : Form
{
    readonly Settings _settings;
    readonly TextBox _account = new() { Width = 340, PlaceholderText = "Name#1234" };
    readonly TextBox _server = new() { Width = 340, PlaceholderText = "automatic (through Tailscale)" };
    readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(340, 0) };
    readonly Button _save = new() { Text = "Save", AutoSize = true };
    readonly Button _cancel = new() { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
    readonly LinkLabel _profile = new() { AutoSize = true, Visible = false, Text = "See your profile on pathofexile.com", Margin = new Padding(0, 4, 0, 0) };
    string? _saveAnyway;   // the account the friend chose to save although poe.ninja doesn't know it
    bool _saved;           // saved, with the characters found on screen: the button only closes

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

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 12, 0, 0) };
        buttons.Controls.AddRange([_save, _cancel]);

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
        layout.Controls.Add(_profile);
        layout.Controls.Add(buttons);
        Controls.Add(layout);

        AcceptButton = _save;
        CancelButton = _cancel;
        _save.Click += async (_, _) => await SaveAsync();
        // Another account typed after a warning: check it again.
        _account.TextChanged += (_, _) =>
        {
            if (_saveAnyway is null) return;
            _saveAnyway = null;
            _save.Text = "Save";
            _profile.Visible = false;
            _status.Text = "";
        };
        _profile.LinkClicked += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(ProfileUrl(_account.Text.Trim())) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Warn($"Couldn't open the profile page: {ex.Message}"); }
        };
    }

    /// <summary>The account's public profile on pathofexile.com ("Profile not found" for a wrong name), opened in the
    /// friend's own browser: the agent itself never asks pathofexile.com.</summary>
    internal static string ProfileUrl(string account) =>
        "https://www.pathofexile.com/account/view-profile/" + Uri.EscapeDataString(account);

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_saved) DialogResult = DialogResult.OK;   // saved already: closing any way still syncs
        base.OnFormClosing(e);
    }

    async Task SaveAsync()
    {
        if (_saved) { DialogResult = DialogResult.OK; return; }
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
        var oldUrl = _settings.ServerUrl;
        try
        {
            // The account goes into the settings only once it's accepted: EnsureAsync may save them (a server found).
            _settings.ServerUrl = url;
            if (await ServerLink.EnsureAsync(_settings) is { } problem)
            {
                _settings.ServerUrl = oldUrl;
                Say(problem, Color.Firebrick);
                return;
            }

            string? found = null;
            var changed = !string.Equals(account, _settings.PoeAccount.Trim(), StringComparison.OrdinalIgnoreCase);
            if (account.Length > 0 && changed && account != _saveAnyway)
            {
                _status.Text = "Checking the account on poe.ninja...";
                var check = await CharacterSync.CheckPoeAccountAsync(_settings, account);
                if (check.TakenBy is { } owner)
                {
                    Say($"{account} is already {owner}'s on the site. Check the name, or ask the admin.", Color.Firebrick);
                    _account.Focus();
                    return;
                }
                if (check.Characters is { Count: 0 })
                {
                    Say($"poe.ninja doesn't know {account}. Check the name (with the #1234), and that your characters are " +
                         "public on pathofexile.com (My Account, Privacy). A new account with nothing played yet looks the same.",
                         Color.Firebrick);
                    _saveAnyway = account;
                    _save.Text = "Save anyway";
                    _profile.Visible = true;
                    return;
                }
                if (check.Characters is { Count: > 0 } characters) found = CharacterSync.FoundText(account, characters);
                // null: the server or poe.ninja didn't answer (or an older server): saved as before, the sync tells later.
            }

            _settings.PoeAccount = account;
            _settings.Save();
            if (found is null)
            {
                DialogResult = DialogResult.OK;
                return;
            }
            // Saved: the characters stay on screen so the friend sees they're theirs.
            _saved = true;
            Say(found + " Saved.", Color.SeaGreen);
            _save.Text = "Close";
            _cancel.Visible = false;
            _profile.Visible = false;
        }
        finally
        {
            _save.Enabled = true;
            UseWaitCursor = false;
        }
    }

    void Say(string text, Color colour)
    {
        _status.ForeColor = colour;
        _status.Text = text;
    }
}
