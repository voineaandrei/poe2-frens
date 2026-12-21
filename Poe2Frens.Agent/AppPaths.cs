namespace Poe2Frens.Agent;

/// <summary>All agent files live in %LOCALAPPDATA%\Poe2Frens.</summary>
static class AppPaths
{
    public static string Root { get; internal set; } = Path.Combine(   // the tests have their own (TestFolder)
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Poe2Frens");

    /// <summary>Where agents up to 0.4 kept their pathofexile2.com login (WebView2 profile); removed at startup.</summary>
    public static string OldPoeSession => Path.Combine(Root, "WebView2");
    public static string Logs => Path.Combine(Root, "logs");
    public static string ConfigFile => Path.Combine(Root, "config.json");
    /// <summary>A config.json the agent couldn't read, kept as it was before the agent writes a new one.</summary>
    public static string ConfigUnreadFile => Path.Combine(Root, "config.unread.json");
    public static string StateFile => Path.Combine(Root, "state.json");
    /// <summary>Where a new version is downloaded and unpacked; emptied after every update.</summary>
    public static string Update => Path.Combine(Root, "update");

    public static void Ensure()
    {
        foreach (var dir in new[] { Root, Logs })
            Directory.CreateDirectory(dir);
    }
}
