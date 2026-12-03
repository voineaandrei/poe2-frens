using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Poe2Frens.Agent;

sealed record CharacterRef(string Id, string Name);

enum SyncStatus { Ok, NeedsLogin, NoCharactersFound, Failed }

sealed record SyncResult(SyncStatus Status, int Characters = 0, int Changed = 0, int Sent = 0, string? Error = null)
{
    /// <summary>Null if the server answered normally (or isn't configured); otherwise, what's wrong, for the user.</summary>
    public string? ServerProblem { get; init; }
}

sealed class CharacterState
{
    public string Name { get; set; } = "";
    public string? LastHash { get; set; }
    public string? LastSentHash { get; set; }
}

/// <summary>Discovers the account's characters, fetches each one's equipment and sends what changed.</summary>
sealed partial class CharacterSync(PoeSession session, Func<Settings> settings)
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    // Candidates for the character list endpoint, tried if the page doesn't request it by itself.
    static readonly string[] ListEndpointCandidates =
    [
        "/internal-api/my-account/characters?realm=poe2",
        "/internal-api/my-account/character?realm=poe2",
    ];

    static string DetailPath(string id) => $"/internal-api/my-account/character/{Uri.EscapeDataString(id)}?realm=poe2";

    public async Task<SyncResult> RunAsync()
    {
        // First make sure we know where the server is (searches Tailscale if needed).
        var config = settings();
        var problem = await ServerLink.EnsureAsync(config);
        var result = await RunCoreAsync(serverReady: problem is null);
        if (problem is not null) return result with { ServerProblem = problem };

        var (serverProblem, sendLogs) = await ReportSyncAsync(config, result);
        if (sendLogs) await LogUpload.SendAsync(config, "requested by the admin");
        return result with { ServerProblem = serverProblem };
    }

    /// <summary>Tells the server the agent is alive, so the site shows the last sync even when nothing changed.</summary>
    /// <summary>Returns the server problem (or null) and whether the admin requested the logs.</summary>
    static async Task<(string? Problem, bool SendLogs)> ReportSyncAsync(Settings config, SyncResult result)
    {
        var status = result.Status switch
        {
            SyncStatus.Ok => "ok",
            SyncStatus.NeedsLogin => "needs-login",
            SyncStatus.NoCharactersFound => "no-characters",
            _ => "failed",
        };
        try
        {
            var payload = new JsonObject { ["status"] = status, ["agentVersion"] = Application.ProductVersion, ["detail"] = result.Error };
            using var request = new HttpRequestMessage(HttpMethod.Post, config.ServerUrl.TrimEnd('/') + "/api/sync")
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            // Without a token, the server recognizes us by the Tailscale account.
            if (!string.IsNullOrWhiteSpace(config.ApiToken))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiToken);
            using var response = await Http.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync());
                return (null, answer?["sendLogs"]?.GetValue<bool>() == true);
            }
            Log.Warn($"Server answered {(int)response.StatusCode} to the sync notice.");
            return (response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                ? "The server rejects the token in config.json. Ask for a new token."
                : $"The server answered with an error ({(int)response.StatusCode}).", false);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not notify the server: {ex.Message}");
            return ("The group server isn't answering. Check that Tailscale is running.", false);
        }
    }

    async Task<SyncResult> RunCoreAsync(bool serverReady)
    {
        try
        {
            var page = await session.OpenCharactersPageAsync();
            if (page is null) return new SyncResult(SyncStatus.NeedsLogin);

            var refs = await DiscoverCharactersAsync(page.Value.Responses, page.Value.Html);
            if (refs.Count == 0) return new SyncResult(SyncStatus.NoCharactersFound);

            var state = LoadState();
            int changed = 0, sent = 0, fetchErrors = 0;
            var serverReachable = serverReady;   // after the first failed send we stop trying this round
            var config = settings();

            foreach (var character in refs)
            {
                var (status, _, body) = await session.FetchAsync(DetailPath(character.Id));
                if (status != 200)
                {
                    fetchErrors++;
                    Log.Warn($"{character.Name} ({character.Id}): pathofexile2.com answered HTTP {status}" + status switch
                    {
                        0 => " (no response: network, or the page didn't load)",
                        401 or 403 => " (sesiunea PoE a expirat?)",
                        429 => " (too many requests: GGG is rate limiting us)",
                        >= 500 => " (error on GGG's servers)",
                        _ => "",
                    });
                    if (status == 429) break;
                    continue;
                }

                var data = JsonNode.Parse(body)?["data"];
                if (data is null) { Log.Warn($"{character.Name}: response without 'data'"); continue; }

                var name = data["name"]?.GetValue<string>() ?? character.Name;
                var hash = ComputeHash(data);
                var entry = state.TryGetValue(character.Id, out var existing) ? existing : state[character.Id] = new CharacterState();
                entry.Name = name;

                if (entry.LastHash != hash)
                {
                    SaveSnapshot(name, data);
                    entry.LastHash = hash;
                    changed++;
                    Log.Info($"{name}: s-a schimbat (nivel {data["level"]}).");
                }

                if (serverReachable && !string.IsNullOrWhiteSpace(config.ServerUrl) && entry.LastSentHash != hash)
                {
                    if (await SendAsync(config, data))
                    {
                        entry.LastSentHash = hash;
                        sent++;
                    }
                    else serverReachable = false;
                }

                await Task.Delay(config.DelayBetweenCharactersMs);
            }

            SaveState(state);
            if (fetchErrors > 0) Log.Warn($"{fetchErrors} of {refs.Count} characters could not be read from pathofexile2.com.");
            if (serverReady && !serverReachable) Log.Warn("Sending to the server stopped after the first error; retrying at the next sync.");
            return new SyncResult(SyncStatus.Ok, refs.Count, changed, sent, fetchErrors > 0 ? $"{fetchErrors} characters unread" : null);
        }
        catch (Exception ex)
        {
            Log.Error("Sync failed", ex);
            return new SyncResult(SyncStatus.Failed, Error: ex.Message);
        }
    }

    async Task<List<CharacterRef>> DiscoverCharactersAsync(List<CapturedResponse> responses, string html)
    {
        WriteDiscoveryDebug(responses, html);

        // 1) A JSON response the page requested by itself.
        foreach (var response in responses)
        {
            var found = ExtractCharacterRefs(response.Body);
            if (found.Count > 0)
            {
                Log.Info($"Character list comes from {response.Uri} ({found.Count} characters).");
                return found;
            }
        }

        // 2) Candidate endpoints.
        foreach (var path in ListEndpointCandidates)
        {
            var (status, _, body) = await session.FetchAsync(path);
            var found = status == 200 ? ExtractCharacterRefs(body) : [];
            Log.Info($"Trying {path}: HTTP {status}, {found.Count} characters.");
            if (found.Count > 0) return found;
        }

        // 3) IDs from the HTML, checked one by one through the details endpoint.
        var verified = new List<CharacterRef>();
        foreach (var id in CharacterIdInHtml().Matches(html).Select(m => m.Groups[1].Value).Distinct().Take(30))
        {
            var (status, _, body) = await session.FetchAsync(DetailPath(id));
            var name = status == 200 ? JsonNode.Parse(body)?["data"]?["name"]?.GetValue<string>() : null;
            if (name is not null) verified.Add(new CharacterRef(id, name));
        }
        Log.Info($"From HTML: {verified.Count} characters verified.");
        return verified;
    }

    [GeneratedRegex(@"character[s]?[/=""':\s]+([0-9a-f]{8})\b", RegexOptions.IgnoreCase)]
    private static partial Regex CharacterIdInHtml();

    /// <summary>Searches the JSON anywhere for objects that look like a character: id + name + level.</summary>
    static List<CharacterRef> ExtractCharacterRefs(string json)
    {
        var result = new List<CharacterRef>();
        JsonNode? root;
        try { root = JsonNode.Parse(json); } catch { return result; }

        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    if (obj["id"] is JsonValue id && id.TryGetValue<string>(out var idText)
                        && obj["name"] is JsonValue n && n.TryGetValue<string>(out var nameText)
                        && obj["level"] is JsonValue level && level.TryGetValue<int>(out _))
                    {
                        if (!result.Any(r => r.Id == idText)) result.Add(new CharacterRef(idText, nameText));
                        return;
                    }
                    foreach (var child in obj) Walk(child.Value);
                    break;
                case JsonArray array:
                    foreach (var child in array) Walk(child);
                    break;
            }
        }

        Walk(root);
        return result;
    }

    /// <summary>Hash only what matters (not lastLoginTime), so we only send real changes.</summary>
    static string ComputeHash(JsonNode data)
    {
        var relevant = new JsonObject
        {
            ["level"] = data["level"]?.DeepClone(),
            ["class"] = data["class"]?.DeepClone(),
            ["league"] = data["league"]?.DeepClone(),
            ["equipment"] = data["equipment"]?.DeepClone(),
        };
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(relevant.ToJsonString())));
    }

    static void SaveSnapshot(string name, JsonNode data)
    {
        var safeName = string.Concat(name.Split(Path.GetInvalidFileNameChars()));
        var dir = Path.Combine(AppPaths.Snapshots, safeName);
        Directory.CreateDirectory(dir);
        var json = data.ToJsonString(Indented);
        File.WriteAllText(Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}.json"), json);
        File.WriteAllText(Path.Combine(dir, "latest.json"), json);
    }

    static async Task<bool> SendAsync(Settings config, JsonNode data)
    {
        try
        {
            var payload = new JsonObject
            {
                ["capturedAt"] = DateTimeOffset.UtcNow.ToString("O"),
                ["agentVersion"] = Application.ProductVersion,
                ["character"] = data.DeepClone(),
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, config.ServerUrl.TrimEnd('/') + "/api/snapshots")
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            // Without a token, the server recognizes us by the Tailscale account.
            if (!string.IsNullOrWhiteSpace(config.ApiToken))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiToken);
            using var response = await Http.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                var stored = JsonNode.Parse(await response.Content.ReadAsStringAsync())?["stored"]?.GetValue<bool>() == true;
                Log.Info($"{data["name"]}: sent to the server ({(stored ? "new snapshot" : "already existed")}).");
                return true;
            }
            Log.Warn($"Server answered {(int)response.StatusCode} for {data["name"]}" +
                     (response.StatusCode == System.Net.HttpStatusCode.Conflict ? " (the character belongs to another friend)." : "."));
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not send {data["name"]} to the server: {ex.Message}");
        }
        return false;
    }

    /// <summary>Saves locally what the page saw, so we can debug character discovery. No cookies.</summary>
    static void WriteDiscoveryDebug(List<CapturedResponse> responses, string html)
    {
        try
        {
            var summary = responses.Select(r => new
            {
                r.Uri,
                r.Status,
                r.ContentType,
                r.RequestHeaders,
                BodyPreview = r.Body.Length > 2000 ? r.Body[..2000] + "…" : r.Body,
            });
            File.WriteAllText(Path.Combine(AppPaths.Debug, "discovery.json"), JsonSerializer.Serialize(summary, Indented));
            File.WriteAllText(Path.Combine(AppPaths.Debug, "characters-page.html"), html);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not write the debug files: {ex.Message}");
        }
    }

    /// <summary>The names of the account's characters seen at the last syncs (the game log only names them).</summary>
    public static IEnumerable<string> KnownNames() =>
        LoadState().Values.Select(c => c.Name).Where(n => n.Length > 0);

    static Dictionary<string, CharacterState> LoadState()
    {
        try
        {
            if (File.Exists(AppPaths.StateFile))
                return JsonSerializer.Deserialize<Dictionary<string, CharacterState>>(File.ReadAllText(AppPaths.StateFile)) ?? [];
        }
        catch (Exception ex)
        {
            Log.Warn($"invalid state.json, starting from scratch: {ex.Message}");
        }
        return [];
    }

    static void SaveState(Dictionary<string, CharacterState> state) =>
        File.WriteAllText(AppPaths.StateFile, JsonSerializer.Serialize(state, Indented));
}
