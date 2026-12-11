using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Poe2Frens.Agent.Tests;

/// <summary>drops.json: drops wait there until the server has them, and only the ids it names leave the file.</summary>
[Collection(nameof(ServerApiTests))]   // swaps ServerApi.Http: never alongside other tests that use it
public sealed class DropQueueTests : IDisposable
{
    readonly HttpClient _original = ServerApi.Http;
    readonly string _dir = Directory.CreateTempSubdirectory("poe2frens-drops").FullName;
    string File => Path.Combine(_dir, "drops.json");
    static readonly Settings Config = new() { ServerUrl = "http://server.test" };

    public void Dispose()
    {
        ServerApi.Http = _original;
        Directory.Delete(_dir, recursive: true);
    }

    sealed class FakeServer(Func<JsonObject, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        public List<JsonObject> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancel))!.AsObject();
            Bodies.Add(body);
            var (status, json) = answer(body);
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    FakeServer Serve(Func<JsonObject, (HttpStatusCode, string)> answer)
    {
        var fake = new FakeServer(answer);
        ServerApi.Http = new HttpClient(fake) { Timeout = Timeout.InfiniteTimeSpan };
        return fake;
    }

    static readonly GamePlace Map = new("Witchy", "MapCrypt", "Crypt");

    [Fact]
    public void A_drop_is_on_disk_at_once_and_back_after_a_restart()
    {
        var queue = new DropQueue(File);
        var drop = DropQueue.New("Divine Orb", new DateTime(2026, 12, 5, 14, 0, 50, 969, DateTimeKind.Utc), Map);
        queue.Add(drop);

        Assert.Equal("2026-12-05T14:00:50Z", drop.At);
        Assert.True(Guid.TryParse(drop.Id, out _));
        Assert.Equal([drop], new DropQueue(File).Waiting);
    }

    [Fact]
    public async Task Only_the_ids_the_server_names_leave_the_file()
    {
        var queue = new DropQueue(File);
        var first = DropQueue.New("Divine Orb", DateTime.UtcNow, Map);
        var second = DropQueue.New("Orb of Alchemy", DateTime.UtcNow, null);
        queue.Add(first);
        queue.Add(second);
        var fake = Serve(_ => (HttpStatusCode.OK, $$"""{"ok":true,"stored":1,"received":["{{first.Id}}"]}"""));

        var reply = await queue.SendAsync(Config);

        Assert.True(reply!.Ok);
        var sent = Assert.Single(fake.Bodies)["drops"]!.AsArray();
        Assert.Equal(2, sent.Count);
        Assert.Equal("Divine Orb", sent[0]!["item"]!.GetValue<string>());   // camelCase, as the server reads it
        Assert.Equal("Crypt", sent[0]!["areaName"]!.GetValue<string>());
        Assert.Equal([second], queue.Waiting);
        Assert.Equal([second], new DropQueue(File).Waiting);   // saved
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]   // try again later
    [InlineData(HttpStatusCode.BadRequest, false)]          // the server refuses them as they are
    public async Task A_failed_send_keeps_every_drop(HttpStatusCode status, bool retry)
    {
        var queue = new DropQueue(File);
        queue.Add(DropQueue.New("Divine Orb", DateTime.UtcNow, Map));
        Serve(_ => (status, """{"error":"no"}"""));

        var reply = await queue.SendAsync(Config);

        Assert.False(reply!.Ok);
        Assert.Equal(retry, reply.Retry);
        Assert.Equal(1, new DropQueue(File).Count);
    }

    [Fact]
    public async Task Nothing_waiting_means_no_request()
    {
        var fake = Serve(_ => (HttpStatusCode.OK, "{}"));
        Assert.Null(await new DropQueue(File).SendAsync(Config));
        Assert.Empty(fake.Bodies);
    }

    [Fact]
    public void The_exact_open_time_is_kept_across_a_restart()
    {
        var at = new DateTime(2026, 12, 10, 17, 18, 54, 538, DateTimeKind.Utc).AddTicks(5093);
        new DropQueue(File).Add(DropQueue.New("Divine Orb", at, Map));

        Assert.Equal(at, new DropQueue(File).Waiting[0].Opened);
    }

    [Fact]
    public async Task Drops_not_yet_decided_wait_and_a_filter_load_leaves_unsent()
    {
        var queue = new DropQueue(File);
        var load = DropQueue.New("Vaal Orb", DateTime.UtcNow, Map);
        var young = DropQueue.New("Divine Orb", DateTime.UtcNow, Map);
        var ready = DropQueue.New("Orb of Alchemy", DateTime.UtcNow, Map);
        queue.Add(load);
        queue.Add(young);
        queue.Add(ready);
        var fake = Serve(_ => (HttpStatusCode.OK, $$"""{"ok":true,"stored":1,"received":["{{ready.Id}}"]}"""));

        queue.Remove([load]);
        await queue.SendAsync(Config, notYet: new HashSet<string> { young.Id });

        var sent = Assert.Single(fake.Bodies)["drops"]!.AsArray();
        Assert.Equal(ready.Id, Assert.Single(sent)!["id"]!.GetValue<string>());
        Assert.Equal([young], new DropQueue(File).Waiting);
    }

    [Fact]
    public async Task Only_drops_not_yet_decided_means_no_request()
    {
        var queue = new DropQueue(File);
        var young = DropQueue.New("Divine Orb", DateTime.UtcNow, Map);
        queue.Add(young);
        var fake = Serve(_ => (HttpStatusCode.OK, "{}"));

        Assert.Null(await queue.SendAsync(Config, notYet: new HashSet<string> { young.Id }));
        Assert.Empty(fake.Bodies);
    }

    [Fact]
    public void A_broken_file_is_kept_aside_not_lost()
    {
        System.IO.File.WriteAllText(File, "[ not json");
        Assert.Equal(0, new DropQueue(File).Count);
        Assert.Equal("[ not json", System.IO.File.ReadAllText(File + ".bad"));
    }
}
