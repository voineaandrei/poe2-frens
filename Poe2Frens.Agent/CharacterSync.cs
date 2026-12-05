using System.Text.Json;
using System.Text.Json.Nodes;

namespace Poe2Frens.Agent;

enum SyncStatus { Ok, NoPoeAccount, Failed }

sealed record SyncResult(SyncStatus Status, int Characters = 0, string? Error = null)
{
    /// <summary>Null if the server answered normally (or isn't configured); otherwise, what's wrong, for the user.</summary>
    public string? ServerProblem { get; init; }
}

sealed class CharacterState
{
    public string Name { get; set; } = "";
}

/// <summary>
/// One round with the group server: it tells the server the agent is alive (and sends the logs if the admin asked),
/// and learns the account's characters. The server reads the characters themselves (gear, passives, skills) from
/// poe.ninja; the agent only needs their names, to recognize them in the game log.
/// </summary>
sealed class CharacterSync(Func<Settings> settings)
{
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public async Task<SyncResult> RunAsync()
    {
        // First make sure we know where the server is (searches Tailscale if needed).
        var config = settings();
        if (await ServerLink.EnsureAsync(config) is { } problem)
            return new SyncResult(SyncStatus.Failed, Error: problem) { ServerProblem = problem };

        var result = await FetchCharactersAsync(config);
        var (serverProblem, sendLogs) = await ReportSyncAsync(config, result);
        if (sendLogs) await LogUpload.SendAsync(config, "requested by the admin");
        return result with { ServerProblem = serverProblem ?? result.ServerProblem };
    }

    /// <summary>The account's characters, from the server; their names are saved for the game log.</summary>
    static async Task<SyncResult> FetchCharactersAsync(Settings config)
    {
        var reply = await ServerApi.GetAsync(config, "/api/my-characters", ServerApi.Default);
        if (!reply.Ok)
        {
            Log.Warn($"Could not get the characters from the server: {reply.Error}");
            return new SyncResult(SyncStatus.Failed, Error: reply.Error) { ServerProblem = Problem(reply) };
        }

        var characters = Read(reply.Body);
        if (characters.Count > 0) SaveState(characters);
        var hasAccount = reply.Body?["poeAccount"] is JsonValue v && v.TryGetValue<string>(out var account) && account.Length > 0;
        return new SyncResult(hasAccount ? SyncStatus.Ok : SyncStatus.NoPoeAccount, characters.Count);
    }

    /// <summary>The server's list, by id: <c>{ characters: [{ id, name, league, level }] }</c>.</summary>
    internal static Dictionary<string, CharacterState> Read(JsonNode? body)
    {
        var result = new Dictionary<string, CharacterState>();
        foreach (var c in body?["characters"] as JsonArray ?? [])
            if (c?["id"] is JsonValue id && id.TryGetValue<string>(out var idText)
                && c["name"] is JsonValue name && name.TryGetValue<string>(out var nameText) && nameText.Length > 0)
                result[idText] = new CharacterState { Name = nameText };
        return result;
    }

    /// <summary>
    /// Tells the server the agent is alive, so the site shows the last sync even when nothing changed.
    /// Returns the server problem (or null) and whether the admin requested the logs.
    /// </summary>
    static async Task<(string? Problem, bool SendLogs)> ReportSyncAsync(Settings config, SyncResult result)
    {
        var status = result.Status switch
        {
            SyncStatus.Ok => "ok",
            SyncStatus.NoPoeAccount => "no-poe-account",
            _ => "failed",
        };
        var reply = await ServerApi.PostJsonAsync(config, "/api/sync",
            new { status, agentVersion = Application.ProductVersion, detail = result.Error }, ServerApi.Default);
        if (reply.Ok) return (null, reply.Body?["sendLogs"] is JsonValue v && v.TryGetValue<bool>(out var send) && send);

        Log.Warn($"Could not notify the server: {reply.Error}");
        return (Problem(reply), false);
    }

    static string Problem(ServerReply reply) => reply.Outcome switch
    {
        ServerOutcome.Unreachable => "The group server isn't answering. Check that Tailscale is running.",
        _ when reply.Status == 401 => "The server doesn't recognize you. Connect through Tailscale (or ask the admin for a new token).",
        _ => $"The server answered with an error ({reply.Status}: {reply.Error}).",
    };

    /// <summary>The names of the account's characters, from the last sync (the game log only names them).</summary>
    public static IEnumerable<string> KnownNames() =>
        LoadState().Values.Select(c => c.Name).Where(n => n.Length > 0);

    /// <summary>state.json: id → name. Versions up to 0.4 kept more per character; the names still read the same.</summary>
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

    /// <summary>Adds the server's characters to the saved ones (a deleted character's old log lines still name it).</summary>
    static void SaveState(Dictionary<string, CharacterState> characters)
    {
        var state = LoadState();
        foreach (var (id, c) in characters) state[id] = c;
        AtomicFile.WriteAllText(AppPaths.StateFile, JsonSerializer.Serialize(state, Indented));
    }
}
