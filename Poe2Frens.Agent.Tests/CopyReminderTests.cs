using Poe2Frens.Agent;
using Say = Poe2Frens.Agent.CopyReminder.Say;

namespace Poe2Frens.Agent.Tests;

/// <summary>What the player is told after each rebuild of the copy: a reminder when they change to a filter that isn't a
/// (Frens) copy, nothing when they pick the copy, and never the same thing twice.</summary>
public sealed class CopyReminderTests
{
    const string Mapping = "Endgame Mapping.filter", MappingCopy = "(Frens)_Endgame Mapping.filter";
    const string Strict = "Strict.filter", StrictCopy = "(Frens)_Strict.filter";
    const string Online = "zXzYzXTz", OnlineCopy = "(Frens)_NeverSink.filter";   // an online filter (an id, no extension)

    [Fact]
    public void TheFirstRebuild_WithoutTheCopy_GetsTheTrayMessage_NotTheReminder()
    {
        var r = new CopyReminder();
        Assert.Equal(Say.Announce, r.After(Mapping, MappingCopy, inUse: false));
    }

    [Fact]
    public void TheFirstRebuild_WithTheCopy_SaysNothing()
    {
        var r = new CopyReminder();
        Assert.Equal(Say.Nothing, r.After(MappingCopy, MappingCopy, inUse: true));
    }

    [Fact]
    public void ChangingFromTheCopy_ToAFilterWithoutFrens_Reminds()
    {
        var r = new CopyReminder();
        r.After(MappingCopy, MappingCopy, inUse: true);
        Assert.Equal(Say.Remind, r.After(Strict, StrictCopy, inUse: false));
    }

    [Fact]
    public void ChangingToAnOnlineFilter_Reminds()
    {
        var r = new CopyReminder();
        r.After(MappingCopy, MappingCopy, inUse: true);
        Assert.Equal(Say.Remind, r.After(Online, OnlineCopy, inUse: false));
    }

    [Fact]
    public void ChangingToTheCopy_SaysNothing()
    {
        var r = new CopyReminder();
        r.After(Mapping, MappingCopy, inUse: false);
        Assert.Equal(Say.Nothing, r.After(MappingCopy, MappingCopy, inUse: true));
    }

    [Fact]
    public void ChangingToAnotherCopy_SaysNothing()
    {
        var r = new CopyReminder();
        r.After(MappingCopy, MappingCopy, inUse: true);
        Assert.Equal(Say.Nothing, r.After(StrictCopy, StrictCopy, inUse: true));
    }

    [Fact]
    public void RebuildsWithoutAChange_DontRemindAgain()
    {
        // A sync, a new item list or another of the game's settings rebuilds the copy with the same filter.
        var r = new CopyReminder();
        r.After(MappingCopy, MappingCopy, inUse: true);
        Assert.Equal(Say.Remind, r.After(Strict, StrictCopy, inUse: false));
        Assert.Equal(Say.Nothing, r.After(Strict, StrictCopy, inUse: false));
        Assert.Equal(Say.Nothing, r.After(Strict, StrictCopy, inUse: false));
    }

    [Fact]
    public void EachChangeAwayFromTheCopy_RemindsAgain()
    {
        var r = new CopyReminder();
        r.After(MappingCopy, MappingCopy, inUse: true);
        Assert.Equal(Say.Remind, r.After(Mapping, MappingCopy, inUse: false));
        Assert.Equal(Say.Nothing, r.After(MappingCopy, MappingCopy, inUse: true));
        Assert.Equal(Say.Remind, r.After(Mapping, MappingCopy, inUse: false));
    }

    [Fact]
    public void ChangingBetweenTwoFiltersWithoutFrens_RemindsEachTime()
    {
        var r = new CopyReminder();
        Assert.Equal(Say.Announce, r.After(Mapping, MappingCopy, inUse: false));
        Assert.Equal(Say.Remind, r.After(Strict, StrictCopy, inUse: false));
        Assert.Equal(Say.Remind, r.After(Mapping, MappingCopy, inUse: false));
    }

    [Fact]
    public void AfterAReminder_TheTrayMessageForThatCopyNeverFollows()
    {
        var r = new CopyReminder();
        r.After(MappingCopy, MappingCopy, inUse: true);
        Assert.Equal(Say.Remind, r.After(Strict, StrictCopy, inUse: false));
        r.After(StrictCopy, StrictCopy, inUse: true);
        Assert.Equal(Say.Remind, r.After(Strict, StrictCopy, inUse: false));
    }

    [Fact]
    public void TheSameFilter_InAnotherCase_IsNoChange()
    {
        var r = new CopyReminder();
        r.After(Mapping, MappingCopy, inUse: false);
        Assert.Equal(Say.Nothing, r.After("endgame mapping.filter", MappingCopy, inUse: false));
    }
}
