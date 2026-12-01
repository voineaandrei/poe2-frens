using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Poe2Frens.Agent;

/// <summary>
/// Găsește serverul grupului și află cu ce nume apare prietenul pe site.
/// Prietenii nu configurează nimic: agentul întreabă Tailscale-ul local ce aparate vede și caută
/// pe ele un server PoE2 Frens. Serverul îl recunoaște după contul Tailscale.
/// </summary>
static class ServerLink
{
    public const int DefaultPort = 5080;
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4) };

    /// <summary>Null dacă serverul e găsit și ne recunoaște; altfel, mesajul pentru utilizator.</summary>
    public static async Task<string?> EnsureAsync(Settings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ServerUrl) || await ProbeAsync(settings.ServerUrl) is { } failure && LogProbe(settings.ServerUrl, failure))
        {
            var found = await DiscoverAsync();
            if (found is null)
                return string.IsNullOrWhiteSpace(settings.ServerUrl)
                    ? "Nu găsesc serverul grupului. Verifică dacă Tailscale e pornit și ai acceptat invitația."
                    : "Serverul grupului nu răspunde. Verifică dacă Tailscale e pornit.";

            Log.Info($"Server găsit prin Tailscale: {found}");
            settings.ServerUrl = found;
            settings.Save();
        }

        var (name, status) = await WhoAmIAsync(settings);
        if (name is null) Log.Warn($"Serverul nu ne-a spus cine suntem (whoami: {(status == 0 ? "fără răspuns" : $"HTTP {status}")}).");
        if (name is null)
            return status == 401
                ? "Serverul nu te recunoaște. Conectează-te prin Tailscale (sau cere un token adminului)."
                : "Serverul grupului nu răspunde. Verifică dacă Tailscale e pornit.";

        if (name != settings.FriendName)
        {
            Log.Info($"Serverul ne recunoaște ca „{name}”.");
            settings.FriendName = name;
            settings.Save();
        }
        return null;
    }

    public static async Task<bool> IsServerAsync(string baseUrl) => await ProbeAsync(baseUrl) is null;

    /// <summary>Null dacă la adresa dată e un server PoE2 Frens; altfel, de ce nu.</summary>
    static async Task<string?> ProbeAsync(string baseUrl)
    {
        try
        {
            var body = JsonNode.Parse(await Http.GetStringAsync(baseUrl.TrimEnd('/') + "/api/health"));
            return body?["app"]?.GetValue<string>() == "poe2frens" ? null : "răspunde, dar nu e un server PoE2 Frens";
        }
        catch (TaskCanceledException) { return "nu răspunde (timeout)"; }
        catch (HttpRequestException ex) { return ex.StatusCode is { } code ? $"HTTP {(int)code}" : ex.Message; }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException) { return "răspuns invalid"; }
    }

    static bool LogProbe(string url, string failure)
    {
        Log.Warn($"Serverul {url} {failure}. Îl caut prin Tailscale.");
        return true;
    }

    static async Task<(string? Name, int Status)> WhoAmIAsync(Settings settings)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, settings.ServerUrl.TrimEnd('/') + "/api/whoami");
            if (!string.IsNullOrWhiteSpace(settings.ApiToken))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiToken);
            using var response = await Http.SendAsync(request);
            if (!response.IsSuccessStatusCode) return (null, (int)response.StatusCode);
            return (JsonNode.Parse(await response.Content.ReadAsStringAsync())?["name"]?.GetValue<string>(), 200);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            return (null, 0);
        }
    }

    /// <summary>Încearcă, în paralel, toate aparatele online din Tailscale pe portul serverului.</summary>
    static async Task<string?> DiscoverAsync()
    {
        var peers = await OnlinePeersAsync();
        Log.Info($"Caut serverul pe {peers.Count} aparate Tailscale online.");
        if (peers.Count == 0) return null;

        var candidates = peers.Select(ip => $"http://{ip}:{DefaultPort}").ToList();
        var tasks = candidates.Select(async url => await IsServerAsync(url) ? url : null).ToList();
        while (tasks.Count > 0)
        {
            var done = await Task.WhenAny(tasks);
            tasks.Remove(done);
            if (await done is { } url) return url;
        }
        Log.Warn("Niciun aparat din Tailscale nu răspunde ca server PoE2 Frens pe portul " + DefaultPort + ".");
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
            Log.Warn($"Nu înțeleg răspunsul tailscale status: {ex.Message}");
        }
        return result;
    }

    static async Task<string?> RunTailscaleAsync(params string[] args)
    {
        var cli = FindTailscaleCli();
        if (cli is null) { Log.Warn("Tailscale nu pare instalat."); return null; }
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
            Log.Warn($"Nu pot rula tailscale: {ex.Message}");
            return null;
        }
    }

    /// <summary>Locul în care e instalat serviciul Tailscale (oricare ar fi folderul), apoi locația standard.</summary>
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
