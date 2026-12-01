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
    /// <summary>Null dacă serverul a răspuns normal (sau nu e configurat); altfel, ce nu merge, pentru utilizator.</summary>
    public string? ServerProblem { get; init; }
}

sealed class CharacterState
{
    public string Name { get; set; } = "";
    public string? LastHash { get; set; }
    public string? LastSentHash { get; set; }
}

/// <summary>Descoperă personajele contului, ia echipamentul fiecăruia și trimite ce s-a schimbat.</summary>
sealed partial class CharacterSync(PoeSession session, Func<Settings> settings)
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    // Candidați pentru endpoint-ul cu lista de personaje, încercați dacă pagina nu-l cere singură.
    static readonly string[] ListEndpointCandidates =
    [
        "/internal-api/my-account/characters?realm=poe2",
        "/internal-api/my-account/character?realm=poe2",
    ];

    static string DetailPath(string id) => $"/internal-api/my-account/character/{Uri.EscapeDataString(id)}?realm=poe2";

    public async Task<SyncResult> RunAsync()
    {
        // Întâi ne asigurăm că știm unde e serverul (îl caută prin Tailscale dacă e nevoie).
        var config = settings();
        var problem = await ServerLink.EnsureAsync(config);
        var result = await RunCoreAsync(serverReady: problem is null);
        if (problem is not null) return result with { ServerProblem = problem };

        var (serverProblem, sendLogs) = await ReportSyncAsync(config, result);
        if (sendLogs) await LogUpload.SendAsync(config, "cerut de admin");
        return result with { ServerProblem = serverProblem };
    }

    /// <summary>Anunță serverul că agentul e activ, ca site-ul să arate ultima sincronizare și când nu s-a schimbat nimic.</summary>
    /// <summary>Întoarce problema cu serverul (sau null) și dacă adminul a cerut logurile.</summary>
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
            // Fără token, serverul ne recunoaște după contul Tailscale.
            if (!string.IsNullOrWhiteSpace(config.ApiToken))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiToken);
            using var response = await Http.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync());
                return (null, answer?["sendLogs"]?.GetValue<bool>() == true);
            }
            Log.Warn($"Serverul a răspuns {(int)response.StatusCode} la anunțul de sincronizare.");
            return (response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                ? "Serverul nu acceptă token-ul din config.json. Cere un token nou."
                : $"Serverul a răspuns cu eroare ({(int)response.StatusCode}).", false);
        }
        catch (Exception ex)
        {
            Log.Warn($"Nu am putut anunța serverul: {ex.Message}");
            return ("Serverul grupului nu răspunde. Verifică dacă Tailscale e pornit.", false);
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
            var serverReachable = serverReady;   // după prima trimitere eșuată nu mai încercăm în runda asta
            var config = settings();

            foreach (var character in refs)
            {
                var (status, _, body) = await session.FetchAsync(DetailPath(character.Id));
                if (status != 200)
                {
                    fetchErrors++;
                    Log.Warn($"{character.Name} ({character.Id}): pathofexile2.com a răspuns HTTP {status}" + status switch
                    {
                        0 => " (fără răspuns: rețea sau pagina nu s-a încărcat)",
                        401 or 403 => " (sesiunea PoE a expirat?)",
                        429 => " (prea multe cereri: GGG ne limitează)",
                        >= 500 => " (eroare pe serverele GGG)",
                        _ => "",
                    });
                    if (status == 429) break;
                    continue;
                }

                var data = JsonNode.Parse(body)?["data"];
                if (data is null) { Log.Warn($"{character.Name}: răspuns fără 'data'"); continue; }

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
            if (fetchErrors > 0) Log.Warn($"{fetchErrors} din {refs.Count} personaje nu s-au putut citi de pe pathofexile2.com.");
            if (serverReady && !serverReachable) Log.Warn("Trimiterea la server s-a oprit după prima eroare; reîncerc la următoarea sincronizare.");
            return new SyncResult(SyncStatus.Ok, refs.Count, changed, sent, fetchErrors > 0 ? $"{fetchErrors} personaje necitite" : null);
        }
        catch (Exception ex)
        {
            Log.Error("Sincronizarea a eșuat", ex);
            return new SyncResult(SyncStatus.Failed, Error: ex.Message);
        }
    }

    async Task<List<CharacterRef>> DiscoverCharactersAsync(List<CapturedResponse> responses, string html)
    {
        WriteDiscoveryDebug(responses, html);

        // 1) Un răspuns JSON pe care pagina l-a cerut singură.
        foreach (var response in responses)
        {
            var found = ExtractCharacterRefs(response.Body);
            if (found.Count > 0)
            {
                Log.Info($"Lista de personaje vine din {response.Uri} ({found.Count} personaje).");
                return found;
            }
        }

        // 2) Endpoint-uri candidate.
        foreach (var path in ListEndpointCandidates)
        {
            var (status, _, body) = await session.FetchAsync(path);
            var found = status == 200 ? ExtractCharacterRefs(body) : [];
            Log.Info($"Încercare {path}: HTTP {status}, {found.Count} personaje.");
            if (found.Count > 0) return found;
        }

        // 3) ID-uri din HTML, verificate unul câte unul prin endpoint-ul de detalii.
        var verified = new List<CharacterRef>();
        foreach (var id in CharacterIdInHtml().Matches(html).Select(m => m.Groups[1].Value).Distinct().Take(30))
        {
            var (status, _, body) = await session.FetchAsync(DetailPath(id));
            var name = status == 200 ? JsonNode.Parse(body)?["data"]?["name"]?.GetValue<string>() : null;
            if (name is not null) verified.Add(new CharacterRef(id, name));
        }
        Log.Info($"Din HTML: {verified.Count} personaje verificate.");
        return verified;
    }

    [GeneratedRegex(@"character[s]?[/=""':\s]+([0-9a-f]{8})\b", RegexOptions.IgnoreCase)]
    private static partial Regex CharacterIdInHtml();

    /// <summary>Caută oriunde în JSON obiecte care arată a personaj: id + name + level.</summary>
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

    /// <summary>Hash doar pe ce contează (nu pe lastLoginTime), ca să trimitem doar schimbările reale.</summary>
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
            // Fără token, serverul ne recunoaște după contul Tailscale.
            if (!string.IsNullOrWhiteSpace(config.ApiToken))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiToken);
            using var response = await Http.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                var stored = JsonNode.Parse(await response.Content.ReadAsStringAsync())?["stored"]?.GetValue<bool>() == true;
                Log.Info($"{data["name"]}: trimis la server ({(stored ? "snapshot nou" : "deja exista")}).");
                return true;
            }
            Log.Warn($"Serverul a răspuns {(int)response.StatusCode} pentru {data["name"]}" +
                     (response.StatusCode == System.Net.HttpStatusCode.Conflict ? " (personajul e al altui prieten)." : "."));
        }
        catch (Exception ex)
        {
            Log.Warn($"Nu am putut trimite {data["name"]} la server: {ex.Message}");
        }
        return false;
    }

    /// <summary>Salvează local ce a văzut pagina, ca să putem depana descoperirea personajelor. Fără cookie-uri.</summary>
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
            Log.Warn($"Nu am putut scrie fișierele de debug: {ex.Message}");
        }
    }

    static Dictionary<string, CharacterState> LoadState()
    {
        try
        {
            if (File.Exists(AppPaths.StateFile))
                return JsonSerializer.Deserialize<Dictionary<string, CharacterState>>(File.ReadAllText(AppPaths.StateFile)) ?? [];
        }
        catch (Exception ex)
        {
            Log.Warn($"state.json invalid, încep de la zero: {ex.Message}");
        }
        return [];
    }

    static void SaveState(Dictionary<string, CharacterState> state) =>
        File.WriteAllText(AppPaths.StateFile, JsonSerializer.Serialize(state, Indented));
}
