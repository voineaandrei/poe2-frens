namespace Poe2Frens.Agent;

/// <summary>All agent files live in %LOCALAPPDATA%\Poe2Frens.</summary>
static class AppPaths
{
    public static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Poe2Frens");

    /// <summary>The WebView2 profile (the PoE2 session cookies stay only here, on the user's PC).</summary>
    public static string WebViewData => Path.Combine(Root, "WebView2");
    public static string Snapshots => Path.Combine(Root, "snapshots");
    public static string Debug => Path.Combine(Root, "debug");
    public static string Logs => Path.Combine(Root, "logs");
    public static string ConfigFile => Path.Combine(Root, "config.json");
    public static string StateFile => Path.Combine(Root, "state.json");
    /// <summary>Where a new version is downloaded and unpacked; emptied after every update.</summary>
    public static string Update => Path.Combine(Root, "update");

    public static void Ensure()
    {
        foreach (var dir in new[] { Root, WebViewData, Snapshots, Debug, Logs })
            Directory.CreateDirectory(dir);
    }
}
