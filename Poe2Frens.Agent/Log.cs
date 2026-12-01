using System.Text;
using System.Text.RegularExpressions;

namespace Poe2Frens.Agent;

/// <summary>
/// Log local, câte un fișier pe zi: logs/agent-2026-12-01.log, păstrat <see cref="KeepDays"/> zile.
/// Token-urile (PoE și server) nu ajung niciodată în log.
/// </summary>
static partial class Log
{
    const int KeepDays = 14;
    static readonly object Gate = new();
    static string? _currentDay;

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message}: {ex}");

    static void Write(string level, string message)
    {
        var now = DateTime.Now;
        var line = $"{now:yyyy-MM-dd HH:mm:ss} [{level}] {Redact(message)}";
        System.Diagnostics.Debug.WriteLine(line);
        lock (Gate)
        {
            try
            {
                var day = now.ToString("yyyy-MM-dd");
                if (day != _currentDay)
                {
                    _currentDay = day;
                    DeleteOld(now);
                }
                File.AppendAllText(Path.Combine(AppPaths.Logs, $"agent-{day}.log"), line + Environment.NewLine);
            }
            catch { /* logul nu trebuie să oprească agentul */ }
        }
    }

    static void DeleteOld(DateTime now)
    {
        foreach (var file in Directory.EnumerateFiles(AppPaths.Logs, "agent*.log"))
            if (File.GetLastWriteTime(file) < now.AddDays(-KeepDays)) File.Delete(file);
    }

    /// <summary>
    /// Ultimele zile de log, pentru trimis la server: cel mult <paramref name="maxChars"/> caractere (cele mai noi),
    /// fără token-uri și fără numele contului Windows din căi.
    /// </summary>
    public static string ReadRecent(int days, int maxChars)
    {
        var text = new StringBuilder();
        lock (Gate)
        {
            var files = Directory.EnumerateFiles(AppPaths.Logs, "agent*.log")
                .Where(f => File.GetLastWriteTime(f) >= DateTime.Now.AddDays(-days))
                .OrderBy(File.GetLastWriteTime);
            foreach (var file in files)
            {
                try { text.Append(File.ReadAllText(file)); }
                catch (IOException) { }
            }
        }

        var result = Redact(text.ToString());
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 3) result = result.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        result = result.Replace(Environment.MachineName, "%COMPUTERNAME%", StringComparison.OrdinalIgnoreCase);
        return result.Length <= maxChars ? result : "[…început tăiat…]" + Environment.NewLine + result[^maxChars..];
    }

    static string Redact(string text) => TokenPattern().Replace(text, m => m.Groups[1].Value + "***");

    // "Bearer <orice>", token-urile serverului (p2f_...) și valori de tip access_token=...
    [GeneratedRegex(@"(Bearer\s+|p2f_|access_token[=:""\s]+|refresh_token[=:""\s]+)[A-Za-z0-9\-_\.~+/=]{6,}", RegexOptions.IgnoreCase)]
    private static partial Regex TokenPattern();
}
