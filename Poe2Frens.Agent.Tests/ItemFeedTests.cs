using Poe2Frens.Agent;

namespace Poe2Frens.Agent.Tests;

/// <summary>The server's typed messages on the item connection (<c>live</c>, <c>{ type, data }</c>).</summary>
public sealed class ItemFeedTests
{
    [Theory]
    [InlineData("""{"type":"drop-items","data":null}""", AgentTypes.DropItems)]
    [InlineData("""{"type":"send-logs","data":null}""", AgentTypes.SendLogs)]
    [InlineData("""{"type":"something-newer","data":{"x":1}}""", "something-newer")]   // a newer server: logged, ignored
    [InlineData("""{"type":"","data":null}""", null)]
    [InlineData("""{"data":null}""", null)]
    [InlineData("""{"type":3}""", null)]
    [InlineData("""[]""", null)]
    public void LiveType_ReadsTheMessageType(string json, string? expected) =>
        Assert.Equal(expected, ItemFeed.LiveType(json));

    [Fact]
    public void LiveMessage_CarriesItsData()
    {
        var (type, data) = ItemFeed.LiveMessage("""{"type":"resend-log","data":{"since":"2026-12-11T19:00:00Z"}}""")!.Value;
        Assert.Equal(AgentTypes.ResendLog, type);
        Assert.Equal("2026-12-11T19:00:00Z", data?["since"]?.GetValue<string>());
    }
}
