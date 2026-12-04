using System.Text.Json.Nodes;

namespace Poe2Frens.Agent;

/// <summary>Sends the copied item text (see <see cref="ItemCopy"/>) to the group server.</summary>
static class ItemShare
{
    /// <summary>True if the text looks like an item copied from the game, not anything else on the clipboard.</summary>
    public static bool LooksLikeItem(string text) =>
        text.Length is > 0 and < 10_000
        && (text.StartsWith("Item Class: ", StringComparison.Ordinal) || text.Contains("\nRarity: ", StringComparison.Ordinal))
        && text.Contains("--------", StringComparison.Ordinal);

    /// <summary>The message for the sender: who got it, or what went wrong.</summary>
    public static async Task<(string Message, bool Ok)> SendAsync(Settings config, string text)
    {
        if (string.IsNullOrWhiteSpace(config.ServerUrl)) return ("The group server isn't found yet, so the item wasn't shared.", false);
        var reply = await ServerApi.PostJsonAsync(config, "/api/items/share", new { text }, ServerApi.Interactive);
        if (!reply.Ok)
        {
            Log.Warn($"Item share: {reply.Error}");
            return (reply.Outcome == ServerOutcome.Unreachable
                ? "The group server isn't answering. Is Tailscale on?"
                : $"The server didn't take the item ({reply.Error}).", false);
        }

        var recipients = (reply.Body?["recipients"] as JsonArray ?? [])
            .Select(n => n is JsonValue v && v.TryGetValue<string>(out var name) ? name : null).OfType<string>().ToList();
        var repeat = reply.Body?["repeat"] is JsonValue r && r.TryGetValue<bool>(out var again) && again;
        Log.Info($"Item share: {(repeat ? "shown again" : "sent")} to {recipients.Count} online friends.");
        // The same item again within a minute isn't shared twice: friends who still see it get its timer restarted.
        if (repeat)
            return (recipients.Count == 0
                ? "You shared this item a moment ago. None of your friends is online."
                : $"Shared a moment ago; timer restarted for {string.Join(", ", recipients)}", true);
        if (recipients.Count == 0) return ("Shared. None of your friends is online right now; it's in the history.", true);
        return ($"Sent to {string.Join(", ", recipients)}", true);
    }
}
