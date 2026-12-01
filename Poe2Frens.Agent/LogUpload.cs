using System.Net.Http.Headers;
using System.Text;

namespace Poe2Frens.Agent;

/// <summary>
/// Trimite logul agentului (ultimele zile, fără token-uri) la serverul grupului, ca adminul să poată depana.
/// Pornește din meniul din tray sau când serverul îl cere la sincronizare (comanda request-logs).
/// Doar logul text: niciodată folderul debug, cookie-urile sau snapshot-urile.
/// </summary>
static class LogUpload
{
    const int Days = 3;
    const int MaxChars = 1_500_000;
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>Null dacă a mers; altfel, mesajul pentru utilizator.</summary>
    public static async Task<string?> SendAsync(Settings settings, string reason)
    {
        if (string.IsNullOrWhiteSpace(settings.ServerUrl)) return "Nu știu încă unde e serverul grupului.";

        Log.Info($"Trimit logurile la server ({reason}).");
        var header = $"PoE2 Frens agent v{Application.ProductVersion}, Windows {Environment.OSVersion.Version}, " +
                     $"trimis {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} ({reason}){Environment.NewLine}{Environment.NewLine}";
        var text = header + Log.ReadRecent(Days, MaxChars);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, settings.ServerUrl.TrimEnd('/') + "/api/logs")
            {
                Content = new StringContent(text, Encoding.UTF8, "text/plain"),
            };
            if (!string.IsNullOrWhiteSpace(settings.ApiToken))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiToken);
            using var response = await Http.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                Log.Info($"Logurile au ajuns la server ({text.Length / 1024} KB).");
                return null;
            }
            Log.Warn($"Serverul a refuzat logurile: HTTP {(int)response.StatusCode}.");
            return $"Serverul a refuzat logurile ({(int)response.StatusCode}).";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Log.Warn($"Nu am putut trimite logurile: {ex.Message}");
            return "Serverul grupului nu răspunde. Verifică dacă Tailscale e pornit.";
        }
    }
}
