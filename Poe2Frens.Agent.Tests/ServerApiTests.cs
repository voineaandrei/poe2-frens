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

    [Fact]
    public void CharacterSync_ReadsTheServersCharacters_ById()
    {
        var body = System.Text.Json.Nodes.JsonNode.Parse("""
            { "poeAccount": "Someone#1234", "characters": [
              { "id": "a1", "name": "Shooter", "league": "Standard", "level": 90 },
              { "id": "b2", "name": "" },
              { "name": "NoId" } ] }
            """);
        var characters = CharacterSync.Read(body);
        Assert.Equal(["a1"], characters.Keys);
        Assert.Equal("Shooter", characters["a1"].Name);
        Assert.Empty(CharacterSync.Read(null));
    }

    static Settings WithAccount(string account) => new() { ServerUrl = "http://server.test/", ApiToken = "test-token", PoeAccount = account };

    [Fact]
    public async Task PoeAccount_EmptySetting_TakesTheServers_WithoutARequest()
    {
        var fake = Answer(HttpStatusCode.OK, "{}");
        var step = await CharacterSync.SyncPoeAccountAsync(WithAccount(""), "Someone#1234");
        Assert.Equal(new AccountStep(Fill: "Someone#1234"), step);
        Assert.Null(fake.Last);
    }

    [Fact]
    public async Task PoeAccount_SameAsTheServers_SendsNothing()
    {
        var fake = Answer(HttpStatusCode.OK, "{}");
        Assert.Equal(new AccountStep(), await CharacterSync.SyncPoeAccountAsync(WithAccount(" someone#1234 "), "Someone#1234"));
        Assert.Null(fake.Last);
    }

    [Fact]
    public async Task PoeAccount_New_GoesToTheServer()
    {
        var fake = Answer(HttpStatusCode.OK, """{"poeAccount":"Someone#1234","characters":3}""");
        var step = await CharacterSync.SyncPoeAccountAsync(WithAccount("Someone#1234"), null);
        Assert.True(step.Sent);
        Assert.False(step.Problem);
        Assert.Equal("http://server.test/api/my-poe-account", fake.Last!.RequestUri!.ToString());
        Assert.Contains("\"poeAccount\":\"Someone#1234\"", fake.LastBody);
    }

    [Fact]
    public async Task PoeAccount_WithoutCharactersOnPoeNinja_IsSent_ButSaysSo()
    {
        Answer(HttpStatusCode.OK, """{"poeAccount":"Someone#1234","characters":0}""");
        var step = await CharacterSync.SyncPoeAccountAsync(WithAccount("Someone#1234"), null);
        Assert.True(step.Sent);
        Assert.True(step.Problem);
        Assert.Contains("public", step.Message);
    }

    [Fact]
    public async Task PoeAccount_Refused_SaysTheServersReason()
    {
        Answer(HttpStatusCode.Conflict, """{"error":"The PoE account Someone#1234 is already Mihai's on the site"}""");
        var step = await CharacterSync.SyncPoeAccountAsync(WithAccount("Someone#1234"), "Other#0001");
        Assert.False(step.Sent);
        Assert.True(step.Problem);
        Assert.Contains("already Mihai's", step.Message);
    }

    [Fact]
    public async Task PoeAccount_ServerDown_TriesAgainNextRound()
    {
        ServerApi.Http = new HttpClient(new FakeServer((_, _) => throw new HttpRequestException("down"))) { Timeout = Timeout.InfiniteTimeSpan };
        Assert.Equal(new AccountStep(), await CharacterSync.SyncPoeAccountAsync(WithAccount("Someone#1234"), null));
    }

    [Theory]
    [InlineData("Someone#1234", true)]
    [InlineData(" Someone#1234 ", true)]
    [InlineData("Someone", false)]
    [InlineData("Some one#1234", false)]
    [InlineData("Someone#12", false)]
    public async Task PoeAccount_NotNameAndNumber_IsNeverSent(string account, bool valid)
    {
        var fake = Answer(HttpStatusCode.OK, """{"characters":1}""");
        Assert.Equal(valid, CharacterSync.IsPoeAccount(account));
        var step = await CharacterSync.SyncPoeAccountAsync(WithAccount(account), null);
        Assert.Equal(valid, fake.Last is not null);
        Assert.Equal(!valid, step.Problem);
    }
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
}
