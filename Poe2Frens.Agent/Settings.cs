using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Poe2Frens.Agent;

sealed class Settings
{
    public string ServerUrl { get; set; } = "";
    public string ApiToken { get; set; } = "";
    public string FriendName { get; set; } = "";
    public string PoeAccount { get; set; } = "";
    public bool StartWithWindows { get; set; } = true;
    public int GameRunningIntervalMinutes { get; set; } = 10;
    public int IdleIntervalMinutes { get; set; } = 0;
    public bool AutoUpdate { get; set; } = true;
    public string ShareHotkey { get; set; } = "Ctrl+Shift+S";
    public bool AllowItemOverlays { get; set; } = true;
    public int ItemOverlaySeconds { get; set; } = 12;
    public bool PinItemsByDefault { get; set; } = false;
    public bool ShowMyOwnItems { get; set; } = false;
    public string SettingsHotkey { get; set; } = "F9";
    public string RecentHotkey { get; set; } = "F10";
    public double OverlayOpacity { get; set; } = 0.9;
    public OverlayLayout Layout { get; set; } = new();
    public bool ShowBounties { get; set; } = true;
    public int BountyVolume { get; set; } = 60;
    public bool ReadGameLog { get; set; } = true;
    public bool ShowFirsts { get; set; } = true;
    public string ClientLogPath { get; set; } = "";
    public bool MakeDropFilter { get; set; } = true;

    /// <summary>
    /// The comments written above each setting in config.json, in file order.
    /// Standard JSON has no comments; the agent accepts them when reading and rewrites them on every save.
    /// </summary>
    static readonly (string Name, string[] Comment, Func<Settings, object> Value)[] Fields =
    [
        (nameof(ServerUrl), [
            "The group server address, e.g. http://100.x.y.z:5080.",
            "Empty = the agent finds it by itself among your Tailscale devices (recommended).",
        ], s => s.ServerUrl),
        (nameof(ApiToken), [
            "Optional. A token from the admin, only for the server's PC or without Tailscale.",
            "Empty = the server recognizes you by your Tailscale account.",
        ], s => s.ApiToken),
        (nameof(FriendName), [
            "Your name on the site. The agent fills it in from the server's answer; changing it here does nothing.",
        ], s => s.FriendName),
        (nameof(PoeAccount), [
            "Your Path of Exile account, as Name#1234 (pathofexile.com shows it under My Account; so does poe.ninja).",
            "The group server reads your characters from poe.ninja with it. Easier from the menu: Settings, 'Modify PoE account...'.",
        ], s => s.PoeAccount),
        (nameof(StartWithWindows), [
            "true = the agent starts with Windows. Easier from the 'Start with Windows' item in the menu;",
            "changed here, it applies the next time the agent starts.",
        ], s => s.StartWithWindows),
        (nameof(GameRunningIntervalMinutes), [
            "How often, in minutes, the agent checks in with the group server while PoE2 is running. 0 = never.",
        ], s => s.GameRunningIntervalMinutes),
        (nameof(IdleIntervalMinutes), [
            "How often, in minutes, the agent checks in with the group server while the game is closed. 0 = never.",
        ], s => s.IdleIntervalMinutes),
        (nameof(AutoUpdate), [
            "true = new versions from GitHub install by themselves (the agent restarts in a second).",
            "false = you only get a notification, and install from 'Check for updates' in the menu.",
        ], s => s.AutoUpdate),
        (nameof(ShareHotkey), [
            "The key that shares the item under the mouse with the friends who are online (in game only; the game still",
            "gets the key). Easier to change from the settings (the settings key, F9).",
        ], s => s.ShareHotkey),
        (nameof(AllowItemOverlays), [
            "true = items your friends share show up on your screen.",
        ], s => s.AllowItemOverlays),
        (nameof(ItemOverlaySeconds), [
            "How many seconds a shared item stays on screen. Hovering the item pauses it.",
        ], s => s.ItemOverlaySeconds),
        (nameof(PinItemsByDefault), [
            "true = shared items stay on screen until you close them (X).",
        ], s => s.PinItemsByDefault),
        (nameof(ShowMyOwnItems), [
            "true = the items you share also show up on your own screen (to try the overlay alone).",
        ], s => s.ShowMyOwnItems),
        (nameof(SettingsHotkey), [
            "The key that opens the item share settings on screen, over the game (the game still gets the key).",
        ], s => s.SettingsHotkey),
        (nameof(RecentHotkey), [
            "The key that shows the last items your friends shared, over the game, to see one again after it went",
            "(the game still gets the key). Press it again to close them.",
        ], s => s.RecentHotkey),
        (nameof(OverlayOpacity), [
            "How opaque shared items and messages are, from 0.3 to 1. Easier from the settings (\"Change layout\").",
        ], s => s.OverlayOpacity),
        (nameof(Layout), [
            "Where shared items and messages appear, and how big. Positions are in screen points from the top-left;",
            "-1 = the default place. Easier from the settings (\"Change layout\").",
        ], s => s.Layout),
        (nameof(ShowBounties), [
            "true = the open bounties and everyone's progress stay on screen while the game is in front.",
        ], s => s.ShowBounties),
        (nameof(BountyVolume), [
            "How loud the sounds of a new or completed bounty are, from 0 to 100. 0 = no sound.",
        ], s => s.BountyVolume),
        (nameof(ReadGameLog), [
            "true = the agent follows the game's log (Client.txt) and sends the server your levels, deaths, zones and passive",
            "points: the site shows your passive tree and who got where first. Chat and other players never leave the PC.",
        ], s => s.ReadGameLog),
        (nameof(ShowFirsts), [
            "true = when a friend is the first to reach a level or a zone, it shows up on your screen (with AllowItemOverlays on).",
        ], s => s.ShowFirsts),
        (nameof(ClientLogPath), [
            "Where the game's Client.txt is. The agent finds it by itself (next to the running game, or in Steam's folders)",
            "and writes it here. Empty, or a file that isn't there = the agent looks for it again.",
        ], s => s.ClientLogPath),
        (nameof(MakeDropFilter), [
            "true = the agent writes a copy of your item filter, \"(Frens)_<name>.filter\", next to it. It looks and sounds",
            "the same, but the items the group counts (e.g. Divine Orb) play a sound file of their own, so the agent knows",
            "what dropped; a counted item your filter hides is shown small and grey instead. Select the copy once in the",
            "game's options. It's rebuilt when your filter changes.",
        ], s => s.MakeDropFilter),
    ];

    // Non-ASCII characters and quotes stay readable in the file (it's local only, never in a web page).
    static readonly JsonSerializerOptions WriteOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static readonly JsonSerializerOptions ReadOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static Settings Load()
    {
        if (File.Exists(AppPaths.ConfigFile))
        {
            try
            {
                var text = File.ReadAllText(AppPaths.ConfigFile);
                var settings = JsonSerializer.Deserialize<Settings>(text, ReadOptions) ?? new Settings();
                settings.ServerUrl = NormalizeServerUrl(settings.ServerUrl);
                lock (WriteGate) _lastWritten = text;   // the file as it is now isn't "a change" for the watcher
                // Files written by old versions have no comments, or lack the newer settings: write them once, so every
                // setting shows up in the file with its explanation (the values read stay as they are).
                if (!text.TrimStart().StartsWith("//", StringComparison.Ordinal) || Fields.Any(f => !text.Contains($"\"{f.Name}\"", StringComparison.Ordinal)))
                    settings.Save();
                return settings;
            }
            catch (Exception ex)
            {
                Log.Error($"config.json can't be read, using defaults; before the agent writes a new one, this one is kept as {Path.GetFileName(AppPaths.ConfigUnreadFile)}", ex);
                lock (WriteGate) _unread = true;
                return new Settings();
            }
        }

        var created = new Settings();
        created.Save();
        return created;
    }

    /// <summary>"localhost:5080/" → "http://localhost:5080". Without a scheme, HttpClient, SignalR and the overlay's
    /// page check would each read "localhost" as the scheme.</summary>
    public static string NormalizeServerUrl(string? url)
    {
        var trimmed = (url ?? "").Trim().TrimEnd('/');
        return trimmed.Length > 0 && !trimmed.Contains("://", StringComparison.Ordinal) ? "http://" + trimmed : trimmed;
    }

    static readonly object WriteGate = new();
    static string? _lastWritten;   // what this agent wrote last: the file watcher ignores its own saves
    static bool _unread;           // config.json holds something this agent couldn't read (a typo): not ours to lose

    public void Save()
    {
        var text = ToCommentedJson();
        lock (WriteGate)
        {
            if (_unread)
            {
                try
                {
                    if (File.Exists(AppPaths.ConfigFile)) File.Copy(AppPaths.ConfigFile, AppPaths.ConfigUnreadFile, overwrite: true);
                    _unread = false;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warn($"config.json isn't saved: it can't be read, and can't be copied first ({ex.Message}).");
                    return;
                }
            }
            // Atomic: a crash mid-save never leaves half a config.json (the file watcher sees the rename and ignores it,
            // since the text is ours).
            AtomicFile.WriteAllText(AppPaths.ConfigFile, text);
            _lastWritten = text;
        }
    }

    /// <summary>
    /// The settings after config.json was changed outside the agent (edited by hand). Null if the file is what the agent
    /// wrote itself, or if it can't be read right now (half-saved, or invalid JSON): then the settings in use stay.
    /// </summary>
    public static Settings? TryReload()
    {
        string text;
        try { text = File.ReadAllText(AppPaths.ConfigFile); }
        catch (IOException) { return null; }   // still being written; the watcher fires again when it's done
        lock (WriteGate) if (text == _lastWritten) return null;
        try
        {
            var settings = JsonSerializer.Deserialize<Settings>(text, ReadOptions);
            if (settings is null) return null;
            settings.ServerUrl = NormalizeServerUrl(settings.ServerUrl);
            lock (WriteGate) (_lastWritten, _unread) = (text, false);
            return settings;
        }
        catch (JsonException ex)
        {
            lock (WriteGate) _unread = true;
            Log.Warn($"config.json was changed but isn't valid JSON, so the previous settings stay: {ex.Message}");
            return null;
        }
    }

    string ToCommentedJson()
    {
        var text = new StringBuilder();
        text.AppendLine("// PoE2 Frens agent settings. The agent watches this file: a change saved here takes effect at once.");
        text.AppendLine("{");
        for (var i = 0; i < Fields.Length; i++)
        {
            var (name, comment, value) = Fields[i];
            if (i > 0) text.AppendLine();
            foreach (var line in comment) text.AppendLine($"  // {line}");
            text.Append($"  \"{name}\": {JsonSerializer.Serialize(value(this), WriteOptions)}");
            text.AppendLine(i < Fields.Length - 1 ? "," : "");
        }
        text.AppendLine("}");
        return text.ToString();
    }
}

/// <summary>Where the overlay's zones are: the shared items, the messages ("Sent to Andrei") and the open bounties.</summary>
sealed class OverlayLayout
{
    public double ItemsX { get; set; } = -1;
    public double ItemsY { get; set; } = -1;
    public double ItemsScale { get; set; } = 1;
    public double ToastsX { get; set; } = -1;
    public double ToastsY { get; set; } = -1;
    public double ToastsScale { get; set; } = 1;
    public double BountiesX { get; set; } = -1;
    public double BountiesY { get; set; } = -1;
}
