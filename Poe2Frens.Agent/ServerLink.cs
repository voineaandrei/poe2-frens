using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Poe2Frens.Agent;

/// <summary>
/// Finds the group server and learns which name the friend has on the site.
/// Friends configure nothing: the agent asks the local Tailscale which devices it sees and looks
/// for a PoE2 Frens server on them. The server recognizes the friend by the Tailscale account.
/// </summary>
static class ServerLink
{
    public const int DefaultPort = 5080;

    /// <summary>Null if the server is found and recognizes us; otherwise, the message for the user. What it learns goes into
    /// the settings in use when it's learned: config.json may have been edited meanwhile, and that edit stays.</summary>
    public static async Task<string?> EnsureAsync(Func<Settings> current)
    {
        var settings = current();
        if (string.IsNullOrWhiteSpace(settings.ServerUrl) || await ProbeAsync(settings.ServerUrl) is { } failure && LogProbe(settings.ServerUrl, failure))
        {
            var found = await DiscoverAsync();
            if (found is null)
                return string.IsNullOrWhiteSpace(settings.ServerUrl)
                    ? "Can't find the group server. Check that Tailscale is running and that you accepted the invite."
                    : "The group server isn't answering. Check that Tailscale is running.";

            Log.Info($"Server found through Tailscale: {found}");
            settings = current();
            settings.ServerUrl = found;
            settings.Save();
        }

        var whoami = await ServerApi.GetAsync(settings, "/api/whoami", ServerApi.Probe);
        var name = whoami.Body?["name"] is JsonValue n && n.TryGetValue<string>(out var text) ? text : null;
        if (name is null) Log.Warn($"The server didn't tell us who we are (whoami: {whoami.Error ?? "no name in the answer"}).");
        if (name is null)
            return whoami.Status == 401
                ? "The server doesn't recognize you. Connect through Tailscale (or ask the admin for a token)."
                : "The group server isn't answering. Check that Tailscale is running.";

        settings = current();
        if (name != settings.FriendName)
        {
            Log.Info($"The server knows us as \"{name}\".");
            settings.FriendName = name;
            settings.Save();
        }
        return null;
    }

    public static async Task<bool> IsServerAsync(string baseUrl) => await ProbeAsync(baseUrl) is null;

    /// <summary>Null if the given address hosts a PoE2 Frens server; otherwise, why not.</summary>
    static async Task<string?> ProbeAsync(string baseUrl)
    {
        var reply = await ServerApi.GetAsync(baseUrl, "/api/health", token: null, ServerApi.Probe);
        if (!reply.Ok) return reply.Outcome == ServerOutcome.Unreachable ? $"isn't answering ({reply.Error})" : reply.Error;
        return reply.Body?["app"] is JsonValue app && app.TryGetValue<string>(out var name) && name == "poe2frens"
            ? null
            : "answers, but isn't a PoE2 Frens server";
    }

    static bool LogProbe(string url, string failure)
    {
        Log.Warn($"Server {url} {failure}. Searching through Tailscale.");
        return true;
    }

    /// <summary>Tries, in parallel, every online Tailscale device on the server port.</summary>
    static async Task<string?> DiscoverAsync()
    {
        var peers = await OnlinePeersAsync();
        Log.Info($"Looking for the server on {peers.Count} online Tailscale devices.");
        if (peers.Count == 0) return null;

        var candidates = peers.Select(ip => $"http://{ip}:{DefaultPort}").ToList();
        var tasks = candidates.Select(async url => await IsServerAsync(url) ? url : null).ToList();
        while (tasks.Count > 0)
        {
            var done = await Task.WhenAny(tasks);
            tasks.Remove(done);
            if (await done is { } url) return url;
        }
        Log.Warn("No Tailscale device answers as a PoE2 Frens server on port " + DefaultPort + ".");
        return null;
    }

    static async Task<List<string>> OnlinePeersAsync()
    {
        var json = await RunTailscaleAsync("status", "--json");
        var result = new List<string>();
        if (json is null) return result;
        try
        {
            if (JsonNode.Parse(json)?["Peer"] is not JsonObject peers) return result;
            foreach (var (_, peer) in peers)
            {
                if (peer?["Online"]?.GetValue<bool>() != true) continue;
                var ipv4 = peer["TailscaleIPs"]?.AsArray().Select(n => n?.GetValue<string>()).FirstOrDefault(a => a?.Contains('.') == true);
                if (ipv4 is not null) result.Add(ipv4);
            }
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
        {
            Log.Warn($"Can't parse the tailscale status output: {ex.Message}");
        }
        return result;
    }

    static async Task<string?> RunTailscaleAsync(params string[] args)
    {
        var cli = FindTailscaleCli();
        if (cli is null) { Log.Warn("Tailscale doesn't seem to be installed."); return null; }
        try
        {
            var psi = new ProcessStartInfo(cli) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var process = Process.Start(psi)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0 ? output : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or OperationCanceledException or InvalidOperationException)
        {
            Log.Warn($"Can't run tailscale: {ex.Message}");
            return null;
        }
    }

    /// <summary>Where the Tailscale service is installed (whatever the folder), then the standard location.</summary>
    static string? FindTailscaleCli()
    {
        var image = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\Tailscale", "ImagePath", null) as string;
        var dir = image is null ? null : Path.GetDirectoryName(image.Trim('"'));
        foreach (var candidate in new[]
        {
            dir is null ? null : Path.Combine(dir, "tailscale.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe"),
        })
        {
            if (candidate is not null && File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
