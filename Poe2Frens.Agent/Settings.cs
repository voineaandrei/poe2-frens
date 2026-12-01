using System.Text.Json;

namespace Poe2Frens.Agent;

sealed class Settings
{
    /// <summary>URL-ul serverului grupului. Gol = agentul îl caută singur prin Tailscale.</summary>
    public string ServerUrl { get; set; } = "";

    /// <summary>Opțional: token de la admin, doar dacă nu folosești Tailscale (sau pe aparatul serverului).</summary>
    public string ApiToken { get; set; } = "";

    /// <summary>Numele cu care apari pe site (îl dă serverul, din contul Tailscale). Doar informativ.</summary>
    public string FriendName { get; set; } = "";

    /// <summary>Agentul pornește odată cu Windows.</summary>
    public bool StartWithWindows { get; set; } = true;

    /// <summary>Cât de des se sincronizează cât timp PoE2 rulează.</summary>
    public int GameRunningIntervalMinutes { get; set; } = 10;

    /// <summary>Cât de des se sincronizează când jocul e închis. 0 = deloc.</summary>
    public int IdleIntervalMinutes { get; set; } = 0;

    /// <summary>Pauza între cererile pentru personaje diferite (ca să nu stresăm site-ul GGG).</summary>
    public int DelayBetweenCharactersMs { get; set; } = 1500;

    static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static Settings Load()
    {
        if (File.Exists(AppPaths.ConfigFile))
        {
            try
            {
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(AppPaths.ConfigFile)) ?? new Settings();
            }
            catch (Exception ex)
            {
                Log.Error("config.json invalid, folosesc valorile implicite", ex);
                return new Settings();
            }
        }

        var settings = new Settings();
        settings.Save();
        return settings;
    }

    public void Save() => File.WriteAllText(AppPaths.ConfigFile, JsonSerializer.Serialize(this, Options));
}
