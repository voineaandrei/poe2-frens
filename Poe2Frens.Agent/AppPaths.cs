namespace Poe2Frens.Agent;

/// <summary>Toate fișierele agentului stau în %LOCALAPPDATA%\Poe2Frens.</summary>
static class AppPaths
{
    public static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Poe2Frens");

    /// <summary>Profilul WebView2 (cookie-urile sesiunii PoE2 rămân doar aici, pe PC-ul utilizatorului).</summary>
    public static string WebViewData => Path.Combine(Root, "WebView2");
    public static string Snapshots => Path.Combine(Root, "snapshots");
    public static string Debug => Path.Combine(Root, "debug");
    public static string Logs => Path.Combine(Root, "logs");
    public static string ConfigFile => Path.Combine(Root, "config.json");
    public static string StateFile => Path.Combine(Root, "state.json");

    public static void Ensure()
    {
        foreach (var dir in new[] { Root, WebViewData, Snapshots, Debug, Logs })
            Directory.CreateDirectory(dir);
    }
}
