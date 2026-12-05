using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Poe2Frens.Agent;

/// <summary>How a request to the group server went.</summary>
enum ServerOutcome
{
    /// <summary>2xx.</summary>
    Ok,
    /// <summary>No answer: network, Tailscale, the server is off, or the timeout.</summary>
    Unreachable,
    /// <summary>4xx: the server answered and won't take this request as it is. Sending it again won't help.</summary>
    Rejected,
    /// <summary>5xx: the server failed; usually it works again later.</summary>
    ServerError,
}

/// <summary>The answer of the group server: the outcome, the HTTP status (0 without an answer), the JSON body and,
/// when it failed, why (the server's own <c>error</c> text when it gives one). <see cref="Bytes"/> is the body as it came,
/// only for <see cref="ServerApi.GetBytesAsync"/> (a sound file, not JSON).</summary>
sealed record ServerReply(ServerOutcome Outcome, int Status, JsonNode? Body, string? Error, byte[]? Bytes = null)
{
    public bool Ok => Outcome == ServerOutcome.Ok;

    /// <summary>The same request may work later (the network or the server); a 4xx won't, so it isn't retried soon.</summary>
    public bool Retry => Outcome is ServerOutcome.Unreachable or ServerOutcome.ServerError;
}

/// <summary>
/// Every request from the agent to the group server goes through here: the address, the token, the JSON, the timeout
/// and one rule for what a failure means (<see cref="ServerReply.Retry"/>). The rule everywhere: no answer or 5xx means
/// try again later, with <see cref="Backoff"/>; 4xx means the server refuses that thing, so skip it and say why.
/// (GitHub, for updates, is not the group server: see <see cref="Updater"/>.)
/// </summary>
static class ServerApi
{
    /// <summary>Finding the server and asking who we are: many devices are tried, so a short wait.</summary>
    public static readonly TimeSpan Probe = TimeSpan.FromSeconds(4);
    /// <summary>Someone is waiting for the answer (the item share key).</summary>
    public static readonly TimeSpan Interactive = TimeSpan.FromSeconds(10);
    /// <summary>Everything else: syncs, characters, game log batches, logs.</summary>
    public static readonly TimeSpan Default = TimeSpan.FromSeconds(30);

    // One client for every request; each request gets its own timeout (see SendAsync).
    internal static HttpClient Http { get; set; } = new() { Timeout = Timeout.InfiniteTimeSpan };

    static readonly string UserAgent = $"Poe2Frens-Agent/{Application.ProductVersion}";

    public static Task<ServerReply> GetAsync(Settings settings, string path, TimeSpan timeout, CancellationToken cancel = default) =>
        GetAsync(settings.ServerUrl, path, settings.ApiToken, timeout, cancel);

    /// <summary>A GET to any address (when looking for the server, before it's in the settings).</summary>
    public static Task<ServerReply> GetAsync(string baseUrl, string path, string? token, TimeSpan timeout, CancellationToken cancel = default) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Get, Url(baseUrl, path)), token, timeout, cancel);

    /// <summary>A GET for a file (e.g. a sound): on success the body is in <see cref="ServerReply.Bytes"/>.</summary>
    public static Task<ServerReply> GetBytesAsync(Settings settings, string path, TimeSpan timeout, CancellationToken cancel = default) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Get, Url(settings.ServerUrl, path)), settings.ApiToken, timeout, cancel, bytes: true);

    /// <summary>A POST with <paramref name="payload"/> as JSON (camelCase property names).</summary>
    public static Task<ServerReply> PostJsonAsync(Settings settings, string path, object payload, TimeSpan timeout, CancellationToken cancel = default) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, Url(settings.ServerUrl, path))
        {
            Content = JsonContent.Create(payload, payload.GetType(), options: JsonSerializerOptions.Web),
        }, settings.ApiToken, timeout, cancel);

    public static Task<ServerReply> PostTextAsync(Settings settings, string path, string text, TimeSpan timeout, CancellationToken cancel = default) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, Url(settings.ServerUrl, path))
        {
            Content = new StringContent(text, Encoding.UTF8, "text/plain"),
        }, settings.ApiToken, timeout, cancel);

    /// <summary>The Authorization header value for <paramref name="token"/>, or null without one (then the server
    /// recognizes us by the Tailscale account). The live connection (<see cref="ItemFeed"/>) uses it too.</summary>
    public static string? Authorization(string? token) => string.IsNullOrWhiteSpace(token) ? null : "Bearer " + token.Trim();

    /// <summary>
    /// How long to wait after <paramref name="failures"/> failures in a row (1 or more): <paramref name="first"/>,
    /// then twice as long each time, up to <paramref name="max"/>.
    /// </summary>
    public static TimeSpan Backoff(int failures, TimeSpan first, TimeSpan max)
    {
        if (failures <= 1) return first < max ? first : max;
        var ticks = first.Ticks * Math.Pow(2, Math.Min(failures - 1, 30));
        return ticks >= max.Ticks ? max : TimeSpan.FromTicks((long)ticks);
    }

    static string Url(string baseUrl, string path) => baseUrl.TrimEnd('/') + path;

    static async Task<ServerReply> SendAsync(HttpRequestMessage request, string? token, TimeSpan timeout, CancellationToken cancel, bool bytes = false)
    {
        using (request)
        {
            if (Authorization(token) is { } authorization)
                request.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization);
            request.Headers.UserAgent.ParseAdd(UserAgent);

            using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timer.CancelAfter(timeout);
            try
            {
                using var response = await Http.SendAsync(request, timer.Token);
                var status = (int)response.StatusCode;
                if (bytes && response.IsSuccessStatusCode)
                    return new ServerReply(ServerOutcome.Ok, status, null, null, await response.Content.ReadAsByteArrayAsync(timer.Token));
                var body = TryParse(await response.Content.ReadAsStringAsync(timer.Token));
                if (response.IsSuccessStatusCode) return new ServerReply(ServerOutcome.Ok, status, body, null);
                var error = body is JsonObject o && o["error"] is JsonValue e && e.TryGetValue<string>(out var text) ? text : $"HTTP {status}";
                return new ServerReply(status >= 500 ? ServerOutcome.ServerError : ServerOutcome.Rejected, status, body, error);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                throw;   // the caller is stopping, not a failure of the server
            }
            catch (OperationCanceledException)
            {
                return new ServerReply(ServerOutcome.Unreachable, 0, null, $"no answer in {timeout.TotalSeconds:0} s");
            }
            catch (HttpRequestException ex)
            {
                return new ServerReply(ServerOutcome.Unreachable, 0, null, ex.Message);
            }
        }
    }

    static JsonNode? TryParse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }
}
