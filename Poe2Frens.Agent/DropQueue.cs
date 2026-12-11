using System.Text.Json;
using System.Text.Json.Nodes;

namespace Poe2Frens.Agent;

/// <summary>A drop the server doesn't have yet. <see cref="Id"/> is the agent's own (a GUID): sent twice, it's
/// stored once. <see cref="At"/> is UTC, "yyyy-MM-ddTHH:mm:ssZ". Character and zone come from the game log.
/// <see cref="Opened"/> is the watcher's own time of the open, to the microsecond (UTC), for <see cref="FilterLoad"/>;
/// null in drops kept by an older agent. The server ignores it.</summary>
sealed record PendingDrop(string Id, string Item, string At, string? Character, string? Area, string? AreaName, DateTime? Opened = null);

/// <summary>
/// The drops the server doesn't have yet, kept in drops.json so none is lost when the server is down, the PC goes off
/// or the agent restarts. Each drop goes in at once; <see cref="SendAsync"/> sends what waits, and removes exactly the
/// ids the server answers it has. If the agent stops between the answer and the save, the drops are sent again and the
/// server ignores the ids it knows. Used on the UI thread only.
/// </summary>
sealed class DropQueue
{
    const int MaxPerRequest = 500;   // the server's limit

    readonly string _file;
    readonly List<PendingDrop> _drops;

    public DropQueue(string? file = null)
    {
        _file = file ?? Path.Combine(AppPaths.Root, "drops.json");
        _drops = Load(_file);
    }

    public int Count => _drops.Count;

    public IReadOnlyList<PendingDrop> Waiting => _drops;

    public void Add(PendingDrop drop)
    {
        _drops.Add(drop);
        Save();
    }

    /// <summary>A new drop of <paramref name="item"/>, now (or at <paramref name="atUtc"/>), where the game log says.</summary>
    public static PendingDrop New(string item, DateTime atUtc, GamePlace? place) =>
        new(Guid.NewGuid().ToString("D"), item, atUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"),
            place?.Character, place?.Area, place?.AreaName, atUtc.ToUniversalTime());

    /// <summary>Takes these drops out of drops.json without sending them (the game loading the filter, not drops).</summary>
    public void Remove(IEnumerable<PendingDrop> drops)
    {
        var ids = drops.Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_drops.RemoveAll(d => ids.Contains(d.Id)) > 0) Save();
    }

    /// <summary>
    /// Sends what waits (at most 500), except the ids in <paramref name="notYet"/>, and removes what the server took.
    /// The reply says how it went: no answer or 5xx, try again later; 4xx, the server won't take this as it is. Returns
    /// null when there was nothing to send.
    /// </summary>
    public async Task<ServerReply?> SendAsync(Settings settings, IReadOnlySet<string>? notYet = null)
    {
        if (settings.ServerUrl.Length == 0) return null;
        var batch = _drops.Where(d => notYet?.Contains(d.Id) != true).Take(MaxPerRequest).ToList();
        if (batch.Count == 0) return null;
        // sentAt: this PC's clock now. The server moves the drops' times by its own clock's difference, so a PC clock that is
        // off doesn't move a drop before or after a bounty (the server README, POST /api/drops).
        var sentAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        var reply = await ServerApi.PostJsonAsync(settings, "/api/drops", new { drops = batch, sentAt }, ServerApi.Default);
        if (!reply.Ok) return reply;
        var received = (reply.Body?["received"] as JsonArray ?? [])
            .Select(n => n?.GetValue<string>()).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_drops.RemoveAll(d => received.Contains(d.Id)) > 0) Save();
        return reply;
    }

    void Save() => AtomicFile.WriteAllText(_file, JsonSerializer.Serialize(_drops, JsonSerializerOptions.Web));

    static List<PendingDrop> Load(string file)
    {
        try
        {
            return File.Exists(file) ? JsonSerializer.Deserialize<List<PendingDrop>>(File.ReadAllText(file), JsonSerializerOptions.Web) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            // Never drop the file's drops silently: keep it aside, start a new one.
            Log.Warn($"drops.json can't be read ({ex.Message}); kept as drops.json.bad, starting a new one.");
            try { File.Copy(file, file + ".bad", overwrite: true); } catch (IOException) { }
            return [];
        }
    }
}
