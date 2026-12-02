using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Poe2Frens.Agent;

sealed class Settings
{
    public string ServerUrl { get; set; } = "";
    public string ApiToken { get; set; } = "";
    public string FriendName { get; set; } = "";
    public bool StartWithWindows { get; set; } = true;
    public int GameRunningIntervalMinutes { get; set; } = 10;
    public int IdleIntervalMinutes { get; set; } = 0;
    public int DelayBetweenCharactersMs { get; set; } = 1500;
    public bool AutoUpdate { get; set; } = true;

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
        (nameof(StartWithWindows), [
            "true = the agent starts with Windows. Easier from the 'Start with Windows' item in the menu;",
            "changed here, it applies the next time the agent starts.",
        ], s => s.StartWithWindows),
        (nameof(GameRunningIntervalMinutes), [
            "How often, in minutes, characters are read while PoE2 is running. 0 = only when the game closes.",
        ], s => s.GameRunningIntervalMinutes),
        (nameof(IdleIntervalMinutes), [
            "How often, in minutes, characters are read while the game is closed. 0 = never.",
        ], s => s.IdleIntervalMinutes),
        (nameof(DelayBetweenCharactersMs), [
            "Pause between characters, in milliseconds, so we don't load GGG's site. Don't go much below 1000.",
        ], s => s.DelayBetweenCharactersMs),
        (nameof(AutoUpdate), [
            "true = new versions from GitHub install by themselves (the agent restarts in a second).",
            "false = you only get a notification, and install from 'Check for updates' in the menu.",
        ], s => s.AutoUpdate),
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
                // Files written by old versions have no comments: add them once.
                if (!text.TrimStart().StartsWith("//", StringComparison.Ordinal)) settings.Save();
                return settings;
            }
            catch (Exception ex)
            {
                Log.Error("invalid config.json, using defaults", ex);
                return new Settings();
            }
        }

        var created = new Settings();
        created.Save();
        return created;
    }

    public void Save() => File.WriteAllText(AppPaths.ConfigFile, ToCommentedJson());

    string ToCommentedJson()
    {
        var text = new StringBuilder();
        text.AppendLine("// PoE2 Frens agent settings. After a change, the agent picks it up at its next check (within 15 seconds).");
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
