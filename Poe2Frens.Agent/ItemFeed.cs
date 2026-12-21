using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR.Client;

namespace Poe2Frens.Agent;

/// <summary>
/// Listens for the items friends share: keeps one live connection open to the server (SignalR, <c>/hubs/items</c>);
/// the server pushes each item through it as soon as it's shared. Tailscale lets the agent reach the server, not the
/// other way round, so the agent opens the connection and keeps it open (reconnecting by itself when it drops).
/// The connection stays open while the agent runs, with item overlays on or off: the agent tells the server
/// (<c>ShowItems</c>) whether it shows friends' items, so with them off the server neither sends them nor counts us
/// as online, and senders know we won't see their items. It also tells the server whether PoE2 is running
/// (<c>InGame</c>, from <see cref="GameMonitor"/>): the bounty board counts the friends in the game, not every open agent.
/// <c>onEvent</c> runs on the UI thread, so it can touch the windows directly.
/// The same connection brings typed messages (<c>live</c>, <see cref="AgentTypes"/>) to <c>onLive</c> (type and data), and
/// <c>onConnected</c> runs after each (re)connection, when the agent reads again what it may have missed.
/// </summary>
sealed class ItemFeed(Func<Settings> settings, Func<bool> inGame, Action<JsonObject> onEvent, Action<string, JsonNode?> onLive, Action onConnected)
{
    static readonly TimeSpan CheckSettingsEvery = TimeSpan.FromSeconds(3);
    // Connecting again after a failure: 5 s, 10 s, 20 s, then every 30 s (ServerApi.Backoff, like every other request).
    static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(5);
    static readonly TimeSpan MaxRetry = TimeSpan.FromSeconds(30);

    readonly SynchronizationContext _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
    CancellationTokenSource? _stop;

    public void Start()
    {
        if (_stop is not null) return;
        _stop = new CancellationTokenSource();
        _ = RunAsync(_stop.Token);
    }

    public void Stop()
    {
        _stop?.Cancel();
        _stop = null;
    }

    /// <summary>Keeps the connection matching the settings: opens it, or opens a new one when the server or the token
    /// change; tells the server when "Show friends' items" or "Show my own shares" changes, and when the game starts or closes.</summary>
    async Task RunAsync(CancellationToken stop)
    {
        HubConnection? connection = null;
        (string Url, string Token) target = ("", "");
        bool? ownSent = null, itemsSent = null, gameSent = null;
        var failures = 0;
        var retryAt = DateTime.MinValue;
        string? problem = null;   // logged once, until the connection works again

        try
        {
            while (!stop.IsCancellationRequested)
            {
                var config = settings();
                var wanted = !string.IsNullOrWhiteSpace(config.ServerUrl)
                    ? (config.ServerUrl.TrimEnd('/'), config.ApiToken ?? "")
                    : ("", "");

                // Closed for good: Forever never gives up, so this is the server ending the connection (e.g. a clean
                // close when it stops, which doesn't trigger a reconnect) or a failed reconnect. Start over.
                if (connection is { State: HubConnectionState.Disconnected })
                {
                    await connection.DisposeAsync();
                    connection = null;
                    retryAt = DateTime.UtcNow + FirstRetry;
                    Log.Warn($"Item feed: the connection was closed; connecting again in {FirstRetry.TotalSeconds:0} s.");
                }

                if (connection is not null && wanted != target)
                {
                    await connection.DisposeAsync();
                    connection = null;
                    Log.Info(wanted.Item1.Length == 0 ? "Item feed: stopped (no server address)." : "Item feed: the server changed; connecting again.");
                }

                if (connection is null && wanted.Item1.Length > 0 && DateTime.UtcNow >= retryAt)
                {
                    HubConnection? next = null;
                    try
                    {
                        next = Build(wanted.Item1, wanted.Item2);   // throws for an address that isn't one: said, and tried again
                        await next.StartAsync(stop);
                        connection = next;
                        target = wanted;
                        ownSent = itemsSent = gameSent = null;
                        Log.Info(problem is null ? "Item feed: connected to the server." : "Item feed: connected again.");
                        problem = null;
                        failures = 0;
                        onConnected();
                    }
                    catch (Exception ex) when (!stop.IsCancellationRequested)
                    {
                        if (next is not null) await next.DisposeAsync();
                        if (ex.Message != problem) Log.Warn($"Item feed: {ex.Message}. Trying again in a while.");
                        problem = ex.Message;
                        retryAt = DateTime.UtcNow + ServerApi.Backoff(++failures, FirstRetry, MaxRetry);
                    }
                }

                // "Show friends' items": off, the server sends no items and doesn't count us as online. A server older
                // than this has no ShowItems: it counts it as on, and onEvent's check below drops the items.
                if (connection is { State: HubConnectionState.Connected } && itemsSent != config.AllowItemOverlays)
                {
                    try { await connection.InvokeAsync("ShowItems", config.AllowItemOverlays, stop); }
                    catch (Exception ex) when (!stop.IsCancellationRequested) { Log.Warn($"Item feed: couldn't say whether we show items ({ex.Message})."); }
                    itemsSent = config.AllowItemOverlays;   // also after a failure: an older server would refuse it every time
                }

                // "Show my own shares": the server sends us our own items too (to try the overlay alone).
                if (connection is { State: HubConnectionState.Connected } && ownSent != config.ShowMyOwnItems)
                {
                    try { await connection.InvokeAsync("Listen", config.ShowMyOwnItems, stop); ownSent = config.ShowMyOwnItems; }
                    catch (Exception ex) when (!stop.IsCancellationRequested) { Log.Warn($"Item feed: couldn't change what we listen to ({ex.Message})."); }
                }

                // Whether PoE2 is running: the bounty board counts the friends in the game (Ed, 11 Dec). A server older than
                // this has no InGame: it refuses it once per connection and goes on counting the agent as in the game.
                var playing = inGame();
                if (connection is { State: HubConnectionState.Connected } && gameSent != playing)
                {
                    try { await connection.InvokeAsync("InGame", playing, stop); }
                    catch (Exception ex) when (!stop.IsCancellationRequested) { Log.Warn($"Item feed: couldn't say whether the game runs ({ex.Message})."); }
                    gameSent = playing;   // also after a failure, like ShowItems
                }

                await Task.Delay(CheckSettingsEvery, stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            if (connection is not null) await connection.DisposeAsync();
        }

        HubConnection Build(string server, string token)
        {
            var built = new HubConnectionBuilder()
                .WithUrl(server + "/hubs/items", options =>
                {
                    // The token for the agent on the server's PC; friends are recognized by their Tailscale address.
                    if (ServerApi.Authorization(token) is { } authorization) options.Headers["Authorization"] = authorization;
                })
                .WithAutomaticReconnect(new Forever())
                .Build();
            built.On<JsonElement>("item", e => _ui.Post(_ =>
            {
                if (!settings().AllowItemOverlays) return;   // "Show friends' items" off (an older server still sends them)
                try { if (JsonNode.Parse(e.GetRawText()) is JsonObject ev) onEvent(ev); }
                catch (Exception ex) { Log.Error("Couldn't show a shared item", ex); }
            }, null));
            built.Reconnecting += ex => { Log.Warn($"Item feed: connection lost ({ex?.Message ?? "closed"}); reconnecting."); return Task.CompletedTask; };
            // A new connection on the server: say again whether we want our own items, and whether the game runs.
            // (Both run on the UI thread, like the loop above, which reads the same variables.)
            built.Reconnected += _ => { _ui.Post(_ => { Log.Info("Item feed: connected again."); ownSent = itemsSent = gameSent = null; onConnected(); }, null); return Task.CompletedTask; };
            built.On<JsonElement>("live", e => _ui.Post(_ =>
            {
                try { if (LiveMessage(e.GetRawText()) is var (type, data)) onLive(type, data); }
                catch (Exception ex) { Log.Error("Couldn't handle a message from the server", ex); }
            }, null));
            // A closed connection is noticed by the loop above (State == Disconnected), with or without an error.
            return built;
        }
    }

    /// <summary>The type of a <c>live</c> message (<c>{ type, data }</c>); null when it has none.</summary>
    internal static string? LiveType(string json) => LiveMessage(json)?.Type;

    /// <summary>A <c>live</c> message's type and data (<c>{ type, data }</c>); null when it has no type.</summary>
    internal static (string Type, JsonNode? Data)? LiveMessage(string json) =>
        JsonNode.Parse(json) is JsonObject o && o["type"] is JsonValue v && v.TryGetValue<string>(out var type) && type.Length > 0
            ? (type, o["data"]?.DeepClone()) : null;

    /// <summary>Reconnects at once, then after 2, 4, 8, 16 s, then every 30 s, for as long as it takes (the server
    /// restarting, sleep, Tailscale down).</summary>
    sealed class Forever : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext context) =>
            context.PreviousRetryCount == 0 ? TimeSpan.Zero : ServerApi.Backoff((int)context.PreviousRetryCount, TimeSpan.FromSeconds(2), MaxRetry);
    }
}

/// <summary>The typed messages the server sends on the item connection (<c>live</c>), a closed list: the same as the
/// server's AgentTypes.</summary>
static class AgentTypes
{
    /// <summary>The counted drops changed: ask for them again and rebuild the filter copy.</summary>
    public const string DropItems = "drop-items";
    /// <summary>The admin asked for the logs: send them now.</summary>
    public const string SendLogs = "send-logs";
    /// <summary>The admin asked to read the game log again (data: <c>{ since }</c>, UTC): <see cref="ClientLog.Reread"/>.</summary>
    public const string ResendLog = "resend-log";
}
