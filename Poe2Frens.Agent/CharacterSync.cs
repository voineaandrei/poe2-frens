using System.Text.Json;
using System.Text.Json.Nodes;

namespace Poe2Frens.Agent;

enum SyncStatus { Ok, NoPoeAccount, Failed }

sealed record SyncResult(SyncStatus Status, int Characters = 0, string? Error = null)
{
    /// <summary>Null if the server answered normally (or isn't configured); otherwise, what's wrong, for the user.</summary>
    public string? ServerProblem { get; init; }

    /// <summary>What happened to the PoE account setting this round, for the user (null: nothing new).</summary>
    public string? AccountMessage { get; init; }
    public bool AccountProblem { get; init; }
}

/// <summary>
/// The PoE account step of a sync: <paramref name="Fill"/> = the server's account, for an empty setting;
/// <paramref name="Sent"/> = the server took the setting's account.
/// </summary>
sealed record AccountStep(string? Fill = null, bool Sent = false, string? Message = null, bool Problem = false);

sealed class CharacterState
{
    public string Name { get; set; } = "";
}

/// <summary>
/// One round with the group server: it tells the server the agent is alive (and sends the logs if the admin asked),
/// and learns the account's characters. The server reads the characters themselves (gear, passives, skills) from
/// poe.ninja; the agent only needs their names, to recognize them in the game log.
/// </summary>
sealed class CharacterSync(Func<Settings> settings, Action<string>? resendLog = null)
{
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public async Task<SyncResult> RunAsync()
    {
        // First make sure we know where the server is (searches Tailscale if needed).
        if (await ServerLink.EnsureAsync(settings) is { } problem)
            return new SyncResult(SyncStatus.Failed, Error: problem) { ServerProblem = problem };
        var config = settings();

        var (result, serverAccount) = await FetchCharactersAsync(config);
        if (result.Status != SyncStatus.Failed)
        {
            var account = await SyncPoeAccountAsync(config, serverAccount);
            if (account.Fill is { } fill)
            {
                config = settings();
                config.PoeAccount = fill;   // set by the admin: shown in the settings too
                config.Save();
            }
            // Sent: the server now reads the characters from poe.ninja (at once); their names come next round.
            result = result with
            {
                Status = account.Sent ? SyncStatus.Ok : result.Status,
                AccountMessage = account.Message,
                AccountProblem = account.Problem,
            };
        }
        var (serverProblem, sendLogs, resendSince) = await ReportSyncAsync(config, result);
        if (sendLogs) await LogUpload.SendAsync(config, "requested by the admin");
        // The admin asked to read the game log again, and the request was waiting for this agent (it wasn't connected).
        if (resendSince is not null) resendLog?.Invoke(resendSince);
        return result with { ServerProblem = serverProblem ?? result.ServerProblem };
    }

    /// <summary>The account's characters, from the server; their names are saved for the game log. Also the PoE account the server has.</summary>
    static async Task<(SyncResult Result, string? PoeAccount)> FetchCharactersAsync(Settings config)
    {
        var reply = await ServerApi.GetAsync(config, "/api/my-characters", ServerApi.Default);
        if (!reply.Ok)
        {
            Log.Warn($"Could not get the characters from the server: {reply.Error}");
            return (new SyncResult(SyncStatus.Failed, Error: reply.Error) { ServerProblem = Problem(reply) }, null);
        }

        var characters = Read(reply.Body);
        if (characters.Count > 0) SaveState(characters);
        var account = reply.Body?["poeAccount"] is JsonValue v && v.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;
        return (new SyncResult(account is null ? SyncStatus.NoPoeAccount : SyncStatus.Ok, characters.Count), account);
    }

    /// <summary>"Name#1234", as PoE and poe.ninja show an account (the server checks it the same way).</summary>
    internal static bool IsPoeAccount(string? account) =>
        account is not null && System.Text.RegularExpressions.Regex.IsMatch(account.Trim(), @"^[^#\s/]{2,}#\d{4}$");

    /// <summary>What the server says about a PoE account before the setup window saves it: another friend's name if it is
    /// theirs, and the characters poe.ninja lists for it ("Witchy (lvl 92, Standard)"; empty: poe.ninja doesn't know it;
    /// null: no answer, from the server or poe.ninja, or a server without the check).</summary>
    internal sealed record AccountCheck(string? TakenBy, IReadOnlyList<string>? Characters);

    /// <summary>Asks the server to check a PoE account with poe.ninja (<c>/api/poe-account/check</c>); saves nothing.</summary>
    internal static async Task<AccountCheck> CheckPoeAccountAsync(Settings config, string account)
    {
        var reply = await ServerApi.GetAsync(config, "/api/poe-account/check?account=" + Uri.EscapeDataString(account), ServerApi.Interactive);
        if (!reply.Ok) Log.Warn($"Couldn't check the PoE account {account}: {reply.Error}");
        return reply.Ok ? ReadAccountCheck(reply.Body) : new AccountCheck(null, null);
    }

    /// <summary>The server's check: <c>{ account, takenBy, characters: [{ name, level, league, className }] | null }</c>.</summary>
    internal static AccountCheck ReadAccountCheck(JsonNode? body)
    {
        var takenBy = body?["takenBy"] is JsonValue t && t.TryGetValue<string>(out var owner) && owner.Length > 0 ? owner : null;
        if (body?["characters"] is not JsonArray list) return new AccountCheck(takenBy, null);
        var characters = new List<string>();
        foreach (var c in list)
        {
            if (c?["name"] is not JsonValue n || !n.TryGetValue<string>(out var name) || name.Length == 0) continue;
            var level = c["level"] is JsonValue l && l.TryGetValue<int>(out var lvl) && lvl > 0 ? $"lvl {lvl}" : null;
            var league = c["league"] is JsonValue g && g.TryGetValue<string>(out var lg) && lg.Length > 0 ? lg : null;
            var details = string.Join(", ", new[] { level, league }.OfType<string>());
            characters.Add(details.Length > 0 ? $"{name} ({details})" : name);
        }
        return new AccountCheck(takenBy, characters);
    }

    /// <summary>"poe.ninja has 5 characters for Name#1234: A (lvl 92, Standard), B, C and 2 more." for the setup window.</summary>
    internal static string FoundText(string account, IReadOnlyList<string> characters, int shown = 3)
    {
        var list = string.Join(", ", characters.Take(shown));
        var more = characters.Count > shown ? $" and {characters.Count - shown} more" : "";
        return $"poe.ninja has {characters.Count} {(characters.Count == 1 ? "character" : "characters")} for {account}: {list}{more}.";
    }

    /// <summary>
    /// The setting and the server's account: an empty setting takes the server's (the admin set it); a different one goes
    /// to the server, which reads the characters from poe.ninja with it from then on.
    /// </summary>
    internal static async Task<AccountStep> SyncPoeAccountAsync(Settings config, string? serverAccount)
    {
        var mine = config.PoeAccount.Trim();
        if (mine.Length == 0) return serverAccount is { Length: > 0 } ? new AccountStep(Fill: serverAccount) : new AccountStep();
        if (string.Equals(mine, serverAccount, StringComparison.OrdinalIgnoreCase)) return new AccountStep();
        if (!IsPoeAccount(mine))
            return new AccountStep(Message: $"\"{mine}\" isn't a PoE account: write it as Name#1234, as on pathofexile.com.", Problem: true);

        var reply = await ServerApi.PostJsonAsync(config, "/api/my-poe-account", new { poeAccount = mine }, ServerApi.Default);
        if (reply.Retry) return new AccountStep();   // the server will get it next round
        if (!reply.Ok)
        {
            Log.Warn($"The server refused the PoE account {mine}: {reply.Error}");
            return new AccountStep(Message: $"The server didn't take your PoE account: {reply.Error}", Problem: true);
        }
        Log.Info($"PoE account {mine} sent to the server.");
        var found = reply.Body?["characters"] is JsonValue c && c.TryGetValue<int>(out var count) ? count : (int?)null;
        return found == 0
            ? new AccountStep(Sent: true, Problem: true, Message:
                $"poe.ninja shows no characters for {mine}. Check the name, and that your characters are public on pathofexile.com (My Account, Privacy).")
            : new AccountStep(Sent: true, Message: $"Your characters now come to the site from poe.ninja ({mine}).");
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
    /// Returns the server problem (or null), whether the admin requested the logs, and the time to read the game log
    /// again from, when the admin asked for it.
    /// </summary>
    static async Task<(string? Problem, bool SendLogs, string? ResendSince)> ReportSyncAsync(Settings config, SyncResult result)
    {
        var status = result.Status switch
        {
            SyncStatus.Ok => "ok",
            SyncStatus.NoPoeAccount => "no-poe-account",
            _ => "failed",
        };
        var reply = await ServerApi.PostJsonAsync(config, "/api/sync",
            new { status, agentVersion = Application.ProductVersion, detail = result.Error }, ServerApi.Default);
        if (reply.Ok)
            return (null, reply.Body?["sendLogs"] is JsonValue v && v.TryGetValue<bool>(out var send) && send,
                reply.Body?["resendLogSince"] is JsonValue r && r.TryGetValue<string>(out var since) && since.Length > 0 ? since : null);

        Log.Warn($"Could not notify the server: {reply.Error}");
        return (Problem(reply), false, null);
    }

    static string Problem(ServerReply reply) => reply.Outcome switch
    {
        ServerOutcome.Unreachable => "The group server isn't answering. Check that Tailscale is running.",
        _ when reply.Status == 401 => "The server doesn't recognize you. Connect through Tailscale (or ask the admin for a new token).",
        _ => $"The server answered with an error ({reply.Status}: {reply.Error}).",
    };

    /// <summary>Goes up each time a sync saves the account's characters: the game log then checks its strangers again.</summary>
    public static int NamesVersion => Volatile.Read(ref _namesVersion);
    static int _namesVersion;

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
        Interlocked.Increment(ref _namesVersion);
    }
}
