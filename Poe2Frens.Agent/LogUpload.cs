using System.Text;

namespace Poe2Frens.Agent;

/// <summary>
/// Sends the agent log (last few days, no tokens) to the group server, so the admin can debug.
/// Started from the tray menu, or when the server asks for it (the request-logs command, a bug report): at once on
/// the item connection, or during a sync.
/// Only the text log: never the debug folder, cookies or snapshots.
/// </summary>
static class LogUpload
{
    const int Days = 3;
    /// <summary>What we send, in bytes (UTF-8, as it travels): under the server's 2 MB (AgentLogStore.MaxBytes).</summary>
    internal const int MaxBytes = 1_900_000;

    static int _sending;   // 1 while an upload runs: a request from the server and one from a sync don't send twice

    /// <summary>Null on success; otherwise, the message for the user.</summary>
    public static async Task<string?> SendAsync(Settings settings, string reason)
    {
        if (string.IsNullOrWhiteSpace(settings.ServerUrl)) return "I don't know where the group server is yet.";
        if (Interlocked.Exchange(ref _sending, 1) == 1) { Log.Info($"Logs: already being sent ({reason})."); return null; }
        try { return await UploadAsync(settings, reason); }
        finally { Volatile.Write(ref _sending, 0); }
    }

    static async Task<string?> UploadAsync(Settings settings, string reason)
    {
        Log.Info($"Sending logs to the server ({reason}).");
        var header = $"PoE2 Frens agent v{Application.ProductVersion}, Windows {Environment.OSVersion.Version}, " +
                     $"sent {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} ({reason}){Environment.NewLine}{Environment.NewLine}";
        var text = header + KeepLastBytes(Log.ReadRecent(Days, int.MaxValue), MaxBytes - Encoding.UTF8.GetByteCount(header));

        var reply = await ServerApi.PostTextAsync(settings, "/api/logs", text, ServerApi.Default);
        if (reply.Ok)
        {
            Log.Info($"Logs reached the server ({Encoding.UTF8.GetByteCount(text) / 1024} KB).");
            return null;
        }
        Log.Warn($"Could not send the logs: {reply.Error}");
        return reply.Outcome == ServerOutcome.Unreachable
            ? "The group server isn't answering. Check that Tailscale is running."
            : $"The server refused the logs ({reply.Error}).";
    }

    /// <summary>The end of <paramref name="text"/> (the newest lines) that fits in <paramref name="maxBytes"/> bytes of
    /// UTF-8, never cutting a character in two; with a mark where the start was cut.</summary>
    internal static string KeepLastBytes(string text, int maxBytes)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes) return text;
        var mark = "[…start cut…]" + Environment.NewLine;
        var start = bytes.Length - (maxBytes - Encoding.UTF8.GetByteCount(mark));
        while (start < bytes.Length && (bytes[start] & 0xC0) == 0x80) start++;   // not in the middle of a character
        return mark + Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
    }
}
