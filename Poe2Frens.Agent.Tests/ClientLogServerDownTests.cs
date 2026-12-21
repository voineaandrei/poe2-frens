using System.Globalization;
using System.Net;

namespace Poe2Frens.Agent.Tests;

/// <summary>The game log is followed also while the server is away: only the sending waits.</summary>
[Collection(nameof(ServerApiTests))]   // it swaps ServerApi.Http
public sealed class ClientLogServerDownTests : IDisposable
{
    readonly HttpClient _original = ServerApi.Http;
    readonly string _file = Path.Combine(AppPaths.Root, $"Client-{Guid.NewGuid():N}.txt");
    ClientLog? _log;
    int _asked;

    public void Dispose()
    {
        _log?.Stop();
        ServerApi.Http = _original;
        File.Delete(_file);
        File.Delete(AppPaths.StateFile);
        File.Delete(Path.Combine(AppPaths.Root, "clientlog.json"));
    }

    sealed class Down(Action asked) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            asked();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
        }
    }

    void Write(params string[] texts) => File.AppendAllLines(_file, texts.Select(t =>
        $"{DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture)} {t}"));

    static async Task<bool> Within10s(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(50);
        return done();
    }

    [Fact]
    public async Task TheZoneAndTheGamesStart_AreRead_WhileTheServerIsDown()
    {
        ServerApi.Http = new HttpClient(new Down(() => _asked++)) { Timeout = Timeout.InfiniteTimeSpan };
        File.WriteAllText(AppPaths.StateFile, "{ \"1\": { \"Name\": \"Mira\" } }");
        Write("1 2 [DEBUG Client 3] Generating level 5 area \"First\" with seed 1", "1 2 [INFO Client 3] : Mira (Witch) is now level 12");
        var settings = new Settings { ServerUrl = "http://server", ClientLogPath = _file };
        var starts = 0;
        _log = new ClientLog(() => settings, _ => { }, _ => { });
        _log.GameStarted += () => starts++;
        _log.Start();
        Assert.True(await Within10s(() => _asked > 0), "the level-up wasn't sent");

        Write("***** LOG FILE OPENING *****", "1 2 [DEBUG Client 3] Generating level 6 area \"Second\" with seed 2");
        Assert.True(await Within10s(() => _log.Place?.Area == "Second"), $"still in {_log.Place?.Area}");
        Assert.Equal((1, 1), (starts, _asked));   // read on, without asking the server again before its time
    }
}
