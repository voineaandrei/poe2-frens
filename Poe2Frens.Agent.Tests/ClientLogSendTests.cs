namespace Poe2Frens.Agent.Tests;

/// <summary>Sending the game log's events: one the server refuses doesn't hold back the others.</summary>
public sealed class ClientLogSendTests
{
    static List<LogEvent> Events(int count) => [.. Enumerable.Range(0, count).Select(i => new LogEvent("Mira", "level", "2026-12-21T10:00:00Z", $"{i}", null, i))];
    static readonly ServerReply Taken = new(ServerOutcome.Ok, 200, null, null);
    static readonly ServerReply Wrong = new(ServerOutcome.Rejected, 400, null, "wrong");

    [Fact]
    public async Task OnlyTheRefusedEvents_AreLeftOut()
    {
        var stored = new HashSet<string>();
        var asked = 0;
        var (reply, refused) = await ClientLog.SendSplitAsync(Events(500), part =>
        {
            asked++;
            if (part.Any(e => e.Value is "7" or "300")) return Task.FromResult(Wrong);
            stored.UnionWith(part.Select(e => e.Value));
            return Task.FromResult(Taken);
        });
        Assert.True(reply.Ok);
        Assert.Equal(["7", "300"], refused.Select(r => r.Event.Value));
        Assert.Equal(498, stored.Count);
        Assert.InRange(asked, 1, 45);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(500)]
    public async Task AServerThatRefusesEverything_LosesNothing(int count)
    {
        var asked = 0;
        var (reply, refused) = await ClientLog.SendSplitAsync(Events(count), _ => { asked++; return Task.FromResult(Wrong); });
        Assert.Equal((false, 0), (reply.Ok, refused.Count));
        Assert.InRange(asked, 1, 40);
    }

    [Theory]
    [InlineData(ServerOutcome.Unreachable, 0)]
    [InlineData(ServerOutcome.ServerError, 500)]
    [InlineData(ServerOutcome.Rejected, 401)]
    [InlineData(ServerOutcome.Rejected, 404)]
    public async Task AnyOtherProblem_IsForTheWholeBatch_AtOnce(object outcome, int status)
    {
        var asked = 0;
        var (reply, refused) = await ClientLog.SendSplitAsync(Events(500), _ => { asked++; return Task.FromResult(new ServerReply((ServerOutcome)outcome, status, null, "no")); });
        Assert.Equal((status, 0, 1), (reply.Status, refused.Count, asked));
    }
}
