using System.Net;
using System.Text;
using Poe2Frens.Agent;

namespace Poe2Frens.Agent.Tests;

/// <summary>One rule for what a server answer means, and what each part of the agent does with it.</summary>
[Collection(nameof(ServerApiTests))]   // they swap ServerApi.Http: never alongside other tests that use it
public sealed class ServerApiTests : IDisposable
{
    readonly HttpClient _original = ServerApi.Http;
    public void Dispose() => ServerApi.Http = _original;

    sealed class FakeServer(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }
        public string? LastBody { get; private set; }   // read here: the request is disposed once it's answered
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Last = request;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancel);
            return await answer(request, cancel);
        }
    }

    static readonly Settings Config = new() { ServerUrl = "http://server.test/", ApiToken = "test-token" };

    FakeServer Answer(HttpStatusCode status, string? json = null)
    {
        var fake = new FakeServer((_, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(json ?? "", Encoding.UTF8, "application/json"),
        }));
        ServerApi.Http = new HttpClient(fake) { Timeout = Timeout.InfiniteTimeSpan };
        return fake;
    }

    [Fact]
    public async Task A2xx_IsOk_WithTheBody_AndTheRequestCarriesTokenAndAgentName()
    {
        var fake = Answer(HttpStatusCode.OK, """{"stored":true}""");

        var reply = await ServerApi.PostJsonAsync(Config, "/api/snapshots", new { CapturedAt = "now" }, ServerApi.Default);

        Assert.Equal(ServerOutcome.Ok, reply.Outcome);
        Assert.True(reply.Body!["stored"]!.GetValue<bool>());
        Assert.Equal("http://server.test/api/snapshots", fake.Last!.RequestUri!.ToString());
        Assert.Equal("Bearer test-token", fake.Last.Headers.Authorization!.ToString());
        Assert.StartsWith("Poe2Frens-Agent/", fake.Last.Headers.UserAgent.ToString());
        Assert.Contains("\"capturedAt\"", fake.LastBody);   // camelCase, like the server reads it
    }

    [Fact]
    public async Task A4xx_IsRejected_WithTheServersOwnReason()
    {
        Answer(HttpStatusCode.Conflict, """{"error":"The character belongs to another friend"}""");
        var reply = await ServerApi.GetAsync(Config, "/api/x", ServerApi.Default);
        Assert.Equal((ServerOutcome.Rejected, 409, "The character belongs to another friend", false), (reply.Outcome, reply.Status, reply.Error, reply.Retry));
    }

    [Fact]
    public async Task A5xx_IsAServerError_ToTryAgain()
    {
        Answer(HttpStatusCode.BadGateway, "<html>not json</html>");
        var reply = await ServerApi.GetAsync(Config, "/api/x", ServerApi.Default);
        Assert.Equal((ServerOutcome.ServerError, 502, "HTTP 502", true), (reply.Outcome, reply.Status, reply.Error, reply.Retry));
    }

    [Fact]
    public async Task NoAnswer_IsUnreachable_ToTryAgain()
    {
        ServerApi.Http = new HttpClient(new FakeServer((_, _) => throw new HttpRequestException("connection refused")));
        var reply = await ServerApi.GetAsync(Config, "/api/x", ServerApi.Default);
        Assert.Equal((ServerOutcome.Unreachable, 0, "connection refused", true), (reply.Outcome, reply.Status, reply.Error, reply.Retry));
    }

    [Fact]
    public async Task TheTimeout_IsUnreachable_ButTheCallerStopping_IsNotAFailure()
    {
        ServerApi.Http = new HttpClient(new FakeServer(async (_, cancel) =>
        {
            await Task.Delay(Timeout.Infinite, cancel);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        var reply = await ServerApi.GetAsync(Config, "/api/x", TimeSpan.FromMilliseconds(50));
        Assert.Equal(ServerOutcome.Unreachable, reply.Outcome);

        using var stop = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ServerApi.GetAsync(Config, "/api/x", ServerApi.Default, stop.Token));
    }

    [Fact]
    public async Task NoToken_SendsNoAuthorization()
    {
        var fake = Answer(HttpStatusCode.OK);
        await ServerApi.GetAsync("http://server.test", "/api/health", token: " ", ServerApi.Probe);
        Assert.Null(fake.Last!.Headers.Authorization);
        Assert.Null(ServerApi.Authorization(null));
        Assert.Equal("Bearer abc", ServerApi.Authorization(" abc "));
    }

    [Theory]
    [InlineData(ServerOutcome.Ok, AfterSend.Sent)]
    [InlineData(ServerOutcome.Rejected, AfterSend.SkipCharacter)]    // that character only: the rest still go
    [InlineData(ServerOutcome.ServerError, AfterSend.StopRound)]      // the rest wait for the next sync
    [InlineData(ServerOutcome.Unreachable, AfterSend.StopRound)]
    internal void CharacterSync_SkipsRefusedCharacters_AndStopsWhenTheServerIsDown(ServerOutcome outcome, AfterSend expected) =>
        Assert.Equal(expected, CharacterSync.Decide(new ServerReply(outcome, 0, null, null)));
}

public sealed class BackoffTests
{
    [Theory]
    [InlineData(0, 30)]
    [InlineData(1, 30)]
    [InlineData(2, 60)]
    [InlineData(3, 120)]
    [InlineData(4, 240)]
    [InlineData(5, 300)]       // capped
    [InlineData(1000, 300)]    // no overflow after a long outage
    public void DoublesUpToTheMax(int failures, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), ServerApi.Backoff(failures, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5)));
}

public sealed class FileAndTextTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("poe2frens-test-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void AtomicFile_ReplacesTheFile_WithoutABom_AndLeavesNoTempFile()
    {
        var path = Path.Combine(_dir, "config.json");
        AtomicFile.WriteAllText(path, "old");
        AtomicFile.WriteAllText(path, "{ \"name\": \"Mira €é\" }");

        Assert.Equal("{ \"name\": \"Mira €é\" }", File.ReadAllText(path));
        Assert.NotEqual(0xEF, File.ReadAllBytes(path)[0]);
        Assert.Equal(["config.json"], Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    [Fact]
    public void KeepLastBytes_KeepsTheNewestLines_AndNeverCutsACharacter()
    {
        Assert.Equal("short", LogUpload.KeepLastBytes("short", 100));

        var text = string.Concat(Enumerable.Range(0, 200).Select(i => $"line {i} €é✓\n"));
        var kept = LogUpload.KeepLastBytes(text, 300);

        Assert.True(Encoding.UTF8.GetByteCount(kept) <= 300);
        Assert.StartsWith("[…start cut…]", kept);
        Assert.EndsWith("line 199 €é✓\n", kept);
        Assert.DoesNotContain('\uFFFD', kept);   // no half character
    }

    [Theory]
    [InlineData(@"C:\Program Files (x86)\Grinding Gear Games\Path of Exile 2\PathOfExile.exe", true)]
    [InlineData(@"D:\SteamLibrary\steamapps\common\Path of Exile 2\PathOfExileSteam.exe", true)]
    [InlineData(@"C:\Program Files (x86)\Grinding Gear Games\Path of Exile\PathOfExile.exe", false)]   // PoE1
    [InlineData(null, true)]   // the path can't be read: counts as PoE2, everywhere
    public void GameWatcher_HasOneRuleForPoe2(string? exePath, bool poe2) => Assert.Equal(poe2, GameWatcher.IsPoe2(exePath));

    [Fact]
    public void GameWatcher_ReadsAProcesssExePath()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        Assert.Equal(Environment.ProcessPath, GameWatcher.ExePath(self), ignoreCase: true);
    }

    [Theory]
    [InlineData(200, PoeSession.LoginState.LoggedIn)]
    [InlineData(401, PoeSession.LoginState.LoggedOut)]
    [InlineData(403, PoeSession.LoginState.LoggedOut)]
    [InlineData(0, PoeSession.LoginState.Unknown)]     // no answer
    [InlineData(429, PoeSession.LoginState.Unknown)]   // rate limited: not a login
    [InlineData(503, PoeSession.LoginState.Unknown)]
    internal void PoeSession_OnlyA200IsALogin(int status, PoeSession.LoginState expected) => Assert.Equal(expected, PoeSession.Login(status));
}
