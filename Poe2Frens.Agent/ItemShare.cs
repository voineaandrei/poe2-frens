using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Poe2Frens.Agent;

/// <summary>Sends the copied item text (see <see cref="ItemCopy"/>) to the group server.</summary>
static class ItemShare
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    /// <summary>True if the text looks like an item copied from the game, not anything else on the clipboard.</summary>
    public static bool LooksLikeItem(string text) =>
        text.Length is > 0 and < 10_000
        && (text.StartsWith("Item Class: ", StringComparison.Ordinal) || text.Contains("\nRarity: ", StringComparison.Ordinal))
        && text.Contains("--------", StringComparison.Ordinal);

    /// <summary>The message for the sender: who got it, or what went wrong.</summary>
    public static async Task<(string Message, bool Ok)> SendAsync(Settings config, string text)
    {
        if (string.IsNullOrWhiteSpace(config.ServerUrl)) return ("The group server isn't found yet, so the item wasn't shared.", false);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, config.ServerUrl.TrimEnd('/') + "/api/items/share")
            {
                Content = new StringContent(new JsonObject { ["text"] = text }.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrWhiteSpace(config.ApiToken))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiToken);
            using var response = await Http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                Log.Warn($"Item share: the server answered {(int)response.StatusCode}.");
                return ($"The server didn't take the item (error {(int)response.StatusCode}).", false);
            }

            var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync());
            var recipients = (answer?["recipients"] as JsonArray ?? []).Select(n => n?.GetValue<string>()).OfType<string>().ToList();
            var repeat = answer?["repeat"]?.GetValue<bool>() == true;
            Log.Info($"Item share: {(repeat ? "shown again" : "sent")} to {recipients.Count} online friends.");
            // The same item again within a minute isn't shared twice: friends who still see it get its timer restarted.
            if (repeat)
                return (recipients.Count == 0
                    ? "You shared this item a moment ago. None of your friends is online."
                    : $"Shared a moment ago; timer restarted for {string.Join(", ", recipients)}", true);
            if (recipients.Count == 0) return ("Shared. None of your friends is online right now; it's in the history.", true);
            return ($"Sent to {string.Join(", ", recipients)}", true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Log.Warn($"Item share: {ex.Message}");
            return ("The group server isn't answering. Is Tailscale on?", false);
        }
    }
}
