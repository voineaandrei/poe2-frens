using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Poe2Frens.Agent;

sealed class Settings
{
    public string ServerUrl { get; set; } = "";
    public string ApiToken { get; set; } = "";
    public string FriendName { get; set; } = "";
    public bool StartWithWindows { get; set; } = true;
    public int GameRunningIntervalMinutes { get; set; } = 10;
    public int IdleIntervalMinutes { get; set; } = 0;
    public int DelayBetweenCharactersMs { get; set; } = 1500;

    /// <summary>
    /// Comentariile scrise deasupra fiecărei setări în config.json, în ordinea din fișier.
    /// JSON-ul standard nu are comentarii; agentul le acceptă la citire și le rescrie la fiecare salvare.
    /// </summary>
    static readonly (string Name, string[] Comment, Func<Settings, object> Value)[] Fields =
    [
        (nameof(ServerUrl), [
            "Adresa serverului grupului, de ex. http://100.x.y.z:5080.",
            "Gol = agentul îl caută singur printre aparatele din Tailscale (recomandat).",
        ], s => s.ServerUrl),
        (nameof(ApiToken), [
            "Opțional. Token primit de la admin, doar pentru PC-ul serverului sau fără Tailscale.",
            "Gol = serverul te recunoaște după contul Tailscale.",
        ], s => s.ApiToken),
        (nameof(FriendName), [
            "Numele cu care apari pe site. Îl completează agentul din răspunsul serverului; nu se schimbă de aici.",
        ], s => s.FriendName),
        (nameof(StartWithWindows), [
            "true = agentul pornește odată cu Windows. Mai simplu din bifa „Pornește cu Windows” din meniu;",
            "schimbată aici, se aplică la următoarea pornire a agentului.",
        ], s => s.StartWithWindows),
        (nameof(GameRunningIntervalMinutes), [
            "Din câte în câte minute se citesc personajele cât timp PoE2 rulează. 0 = doar la închiderea jocului.",
        ], s => s.GameRunningIntervalMinutes),
        (nameof(IdleIntervalMinutes), [
            "Din câte în câte minute se citesc personajele când jocul e închis. 0 = deloc.",
        ], s => s.IdleIntervalMinutes),
        (nameof(DelayBetweenCharactersMs), [
            "Pauza, în milisecunde, între personaje, ca să nu încărcăm site-ul GGG. Nu coborî mult sub 1000.",
        ], s => s.DelayBetweenCharactersMs),
    ];

    // Diacriticele și ghilimelele rămân lizibile în fișier (e doar local, nu ajunge într-o pagină web).
    static readonly JsonSerializerOptions WriteOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static readonly JsonSerializerOptions ReadOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static Settings Load()
    {
        if (File.Exists(AppPaths.ConfigFile))
        {
            try
            {
                var text = File.ReadAllText(AppPaths.ConfigFile);
                var settings = JsonSerializer.Deserialize<Settings>(text, ReadOptions) ?? new Settings();
                // Fișierele scrise de versiunile vechi n-au comentarii: le adăugăm o dată.
                if (!text.TrimStart().StartsWith("//", StringComparison.Ordinal)) settings.Save();
                return settings;
            }
            catch (Exception ex)
            {
                Log.Error("config.json invalid, folosesc valorile implicite", ex);
                return new Settings();
            }
        }

        var created = new Settings();
        created.Save();
        return created;
    }

    public void Save() => File.WriteAllText(AppPaths.ConfigFile, ToCommentedJson());

    string ToCommentedJson()
    {
        var text = new StringBuilder();
        text.AppendLine("// Setările agentului PoE2 Frens. După o modificare, agentul o citește la următoarea verificare (cel mult 15 secunde).");
        text.AppendLine("{");
        for (var i = 0; i < Fields.Length; i++)
        {
            var (name, comment, value) = Fields[i];
            if (i > 0) text.AppendLine();
            foreach (var line in comment) text.AppendLine($"  // {line}");
            text.Append($"  \"{name}\": {JsonSerializer.Serialize(value(this), WriteOptions)}");
            text.AppendLine(i < Fields.Length - 1 ? "," : "");
        }
        text.AppendLine("}");
        return text.ToString();
    }
}
