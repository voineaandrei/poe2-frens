using System.Diagnostics;
using System.Reflection;

namespace Poe2Frens.Agent;

/// <summary>
/// The tray's About box: which build runs (version and the git commit it was built from), since when, from where, and
/// the agent's state. The text can be copied with Ctrl+C, like any Windows message box.
/// </summary>
static class About
{
    /// <summary>The commit the build came from: the .NET SDK adds it to the informational version
    /// ("0.5.1+2349a5f117..."). Null when the build had none (not built from a git checkout).</summary>
    public static string? Commit { get; } =
        CommitOf(typeof(About).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    internal static string? CommitOf(string? informationalVersion)
    {
        var plus = informationalVersion?.IndexOf('+') ?? -1;
        if (plus < 0) return null;
        var hash = informationalVersion![(plus + 1)..].Trim();
        return hash.Length >= 7 && hash.All(Uri.IsHexDigit) ? hash.ToLowerInvariant() : null;
    }

    /// <summary>The lines of the box; <paramref name="state"/> are the tray's own status lines (sync, drops).</summary>
    public static string Text(Settings settings, IEnumerable<string> state)
    {
        var exe = Environment.ProcessPath ?? "";
        var exeDate = File.Exists(exe) ? File.GetLastWriteTime(exe).ToString("yyyy-MM-dd HH:mm") : "?";
        string[] lines =
        [
            $"PoE2 Frens agent v{Updater.Current.ToString(3)}",
            Commit is { } c ? $"Commit: {c[..7]} ({c})" : "Commit: unknown (not built from git)",
            $"Running since: {Process.GetCurrentProcess().StartTime:yyyy-MM-dd HH:mm}",
            $"Exe: {exe} ({exeDate})",
            $"Data folder: {AppPaths.Root}",
            "",
            $"Friend: {(settings.FriendName.Length > 0 ? settings.FriendName : "not connected yet")}",
            $"Group server: {(settings.ServerUrl.Length > 0 ? settings.ServerUrl : "not set")}",
            .. state,
            "",
            $".NET {Environment.Version}, Windows {Environment.OSVersion.Version}",
        ];
        return string.Join(Environment.NewLine, lines);
    }
}
