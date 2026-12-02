using System.Net.Http.Headers;
using System.Text;

namespace Poe2Frens.Agent;

/// <summary>
/// Sends the agent log (last few days, no tokens) to the group server, so the admin can debug.
/// Started from the tray menu, or when the server asks for it during a sync (the request-logs command).
/// Only the text log: never the debug folder, cookies or snapshots.
/// </summary>
static class LogUpload
{
    const int Days = 3;
    const int MaxChars = 1_500_000;
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>Null on success; otherwise, the message for the user.</summary>
    public static async Task<string?> SendAsync(Settings settings, string reason)
    {
        if (string.IsNullOrWhiteSpace(settings.ServerUrl)) return "I don't know where the group server is yet.";

        Log.Info($"Sending logs to the server ({reason}).");
        var header = $"PoE2 Frens agent v{Application.ProductVersion}, Windows {Environment.OSVersion.Version}, " +
                     $"sent {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} ({reason}){Environment.NewLine}{Environment.NewLine}";
        var text = header + Log.ReadRecent(Days, MaxChars);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, settings.ServerUrl.TrimEnd('/') + "/api/logs")
            {
                Content = new StringContent(text, Encoding.UTF8, "text/plain"),
            };
            if (!string.IsNullOrWhiteSpace(settings.ApiToken))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiToken);
            using var response = await Http.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                Log.Info($"Logs reached the server ({text.Length / 1024} KB).");
                return null;
            }
            Log.Warn($"Server refused the logs: HTTP {(int)response.StatusCode}.");
            return $"The server refused the logs ({(int)response.StatusCode}).";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Log.Warn($"Could not send the logs: {ex.Message}");
            return "The group server isn't answering. Check that Tailscale is running.";
        }
    }
}
