using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR.Client;

namespace Poe2Frens.Agent;

/// <summary>
/// Listens for the items friends share: keeps one live connection open to the server (SignalR, <c>/hubs/items</c>);
/// the server pushes each item through it as soon as it's shared. Tailscale lets the agent reach the server, not the
/// other way round, so the agent opens the connection and keeps it open (reconnecting by itself when it drops).
/// While item overlays are off there's no connection, so the server doesn't count us as online and senders know we
/// won't see their items. <c>onEvent</c> runs on the UI thread, so it can touch the windows directly.
/// </summary>
sealed class ItemFeed(Func<Settings> settings, Action<JsonObject> onEvent)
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

    /// <summary>Keeps the connection matching the settings: opens it, closes it, or opens a new one when the server or
    /// the token change; tells the server when "Show my own shares" changes.</summary>
    async Task RunAsync(CancellationToken stop)
    {
        HubConnection? connection = null;
        (string Url, string Token) target = ("", "");
        bool? ownSent = null;
        var failures = 0;
        var retryAt = DateTime.MinValue;
        string? problem = null;   // logged once, until the connection works again

        try
        {
            while (!stop.IsCancellationRequested)
            {
                var config = settings();
                var wanted = config.AllowItemOverlays && !string.IsNullOrWhiteSpace(config.ServerUrl)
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
                    Log.Info(wanted.Item1.Length == 0 ? "Item feed: stopped (item overlays are off)." : "Item feed: the server changed; connecting again.");
                }

                if (connection is null && wanted.Item1.Length > 0 && DateTime.UtcNow >= retryAt)
                {
                    var next = Build(wanted.Item1, wanted.Item2);
                    try
                    {
                        await next.StartAsync(stop);
                        connection = next;
                        target = wanted;
                        ownSent = null;
                        Log.Info(problem is null ? "Item feed: listening for shared items." : "Item feed: connected again.");
                        problem = null;
                        failures = 0;
                    }
                    catch (Exception ex) when (!stop.IsCancellationRequested)
                    {
                        await next.DisposeAsync();
                        if (ex.Message != problem) Log.Warn($"Item feed: {ex.Message}. Trying again in a while.");
                        problem = ex.Message;
                        retryAt = DateTime.UtcNow + ServerApi.Backoff(++failures, FirstRetry, MaxRetry);
                    }
                }

                // "Show my own shares": the server sends us our own items too (to try the overlay alone).
                if (connection is { State: HubConnectionState.Connected } && ownSent != config.ShowMyOwnItems)
                {
                    try { await connection.InvokeAsync("Listen", config.ShowMyOwnItems, stop); ownSent = config.ShowMyOwnItems; }
                    catch (Exception ex) when (!stop.IsCancellationRequested) { Log.Warn($"Item feed: couldn't change what we listen to ({ex.Message})."); }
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
                try { if (JsonNode.Parse(e.GetRawText()) is JsonObject ev) onEvent(ev); }
                catch (Exception ex) { Log.Error("Couldn't show a shared item", ex); }
            }, null));
            built.Reconnecting += ex => { Log.Warn($"Item feed: connection lost ({ex?.Message ?? "closed"}); reconnecting."); return Task.CompletedTask; };
            // A new connection on the server: say again whether we want our own items.
            // (Both run on the UI thread, like the loop above, which reads the same variables.)
            built.Reconnected += _ => { _ui.Post(_ => { Log.Info("Item feed: connected again."); ownSent = null; }, null); return Task.CompletedTask; };
            // A closed connection is noticed by the loop above (State == Disconnected), with or without an error.
            return built;
        }
    }

    /// <summary>Reconnects at once, then after 2, 4, 8, 16 s, then every 30 s, for as long as it takes (the server
    /// restarting, sleep, Tailscale down).</summary>
    sealed class Forever : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext context) =>
            context.PreviousRetryCount == 0 ? TimeSpan.Zero : ServerApi.Backoff((int)context.PreviousRetryCount, TimeSpan.FromSeconds(2), MaxRetry);
    }
}
