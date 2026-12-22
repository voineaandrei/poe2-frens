namespace Poe2Frens.Agent.Tests;

/// <summary>When the drop watcher's notice is on screen, and what it says.</summary>
public sealed class WatcherNoticeTests
{
    static readonly DateTime Start = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
    static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    readonly WatcherNotices _notices = new();
    DateTime _now = Start;

    WatcherNotice Look(TimeSpan later, bool stopped = false, bool outdated = false, bool busy = false, bool playing = false) =>
        _notices.Update(stopped, outdated, busy, playing, _now += later);

    void Stop()
    {
        Look(Second, stopped: true);
        Assert.Equal(WatcherNotice.Stopped, Look(WatcherNotices.Grace, stopped: true));
    }

    [Fact]
    public void A_stopped_service_is_said_after_the_grace_and_stays()
    {
        Assert.Equal(WatcherNotice.None, Look(Second, stopped: true));
        Assert.Equal(_now + WatcherNotices.Grace, _notices.LookAgainAt);
        Assert.Equal(WatcherNotice.Stopped, Look(WatcherNotices.Grace, stopped: true));
        Assert.Null(_notices.LookAgainAt);
        Assert.Equal(WatcherNotice.Stopped, Look(TimeSpan.FromHours(5), stopped: true));
        Assert.Equal(WatcherNotice.Stopped, Look(Second, stopped: true, playing: true));
    }

    [Fact]
    public void It_goes_away_when_the_service_runs()
    {
        Stop();
        Assert.Equal(WatcherNotice.None, Look(Second));
    }

    [Fact]
    public void A_short_stop_isnt_said()
    {
        Look(Second, stopped: true);
        Assert.Equal(WatcherNotice.None, Look(Second));
        Assert.Equal(WatcherNotice.None, Look(WatcherNotices.Grace, stopped: true));   // a new stop, counted from now
    }

    [Fact]
    public void An_install_that_stops_the_service_isnt_said()
    {
        Look(Second, stopped: true);
        Assert.Equal(WatcherNotice.None, Look(WatcherNotices.Grace, stopped: true, busy: true));
        Assert.Null(_notices.LookAgainAt);
        Assert.Equal(WatcherNotice.None, Look(Second, stopped: true));   // just ended: the grace starts now
        Assert.Equal(WatcherNotice.None, Look(Second));
    }

    [Fact]
    public void A_notice_stays_as_it_is_during_an_install()
    {
        Look(Second, outdated: true);
        Assert.Equal(WatcherNotice.Outdated, Look(WatcherNotices.Grace, stopped: true, outdated: true, busy: true));
        Assert.Equal(WatcherNotice.None, Look(Second));
    }

    [Fact]
    public void An_update_that_failed_leaves_its_notice_on()
    {
        Look(Second, outdated: true);
        Look(Second, stopped: true, outdated: true, busy: true);
        Assert.Equal(WatcherNotice.Outdated, Look(Second, stopped: true, outdated: true));   // the old one is just starting
        Assert.Equal(WatcherNotice.Outdated, Look(Second, outdated: true));
    }

    [Fact]
    public void A_start_that_failed_leaves_the_warning_on()
    {
        Stop();
        Look(Second, stopped: true, busy: true);
        Assert.Equal(WatcherNotice.Stopped, Look(Second, stopped: true));
    }

    [Fact]
    public void Hidden_it_comes_back_only_after_the_service_ran()
    {
        Stop();
        _notices.Hide();
        Assert.Equal(WatcherNotice.None, Look(TimeSpan.FromHours(5), stopped: true));
        Assert.Null(_notices.LookAgainAt);
        Look(Second);
        Stop();
    }

    [Fact]
    public void An_update_waits_for_the_games_end()
    {
        Assert.Equal(WatcherNotice.None, Look(Second, outdated: true, playing: true));
        Assert.Equal(WatcherNotice.Outdated, Look(Second, outdated: true));
        Assert.Equal(WatcherNotice.None, Look(Second));
    }

    [Fact]
    public void A_hidden_update_isnt_asked_again()
    {
        Look(Second, outdated: true);
        _notices.Hide();
        Assert.Equal(WatcherNotice.None, Look(TimeSpan.FromHours(5), outdated: true));
        Stop();   // a stopped one is still said
    }

    [Theory]
    [InlineData("0.1.2", "0.1.1", true)]
    [InlineData("0.1.1", "0.1.1", false)]
    [InlineData("0.1.0", "0.1.1", false)]   // never a step back
    [InlineData(null, "0.1.1", false)]
    [InlineData("0.1.1", null, false)]      // not installed
    public void Only_a_newer_service_is_an_update(string? bundled, string? installed, bool newer) =>
        Assert.Equal(newer, DropWatch.IsNewer(Parse(bundled), Parse(installed)));

    [Theory]
    [InlineData("0.1.1", "0.1.1", "Start")]
    [InlineData("0.1.2", "0.1.1", "Update and start")]
    [InlineData(null, "0.1.1", null)]   // nothing to start it with
    public void The_warnings_button_does_what_is_needed(string? bundled, string installed, string? action)
    {
        var words = WatcherNotices.Words(WatcherNotice.Stopped, Parse(bundled), Parse(installed), null);
        Assert.Equal("The drop watcher isn't running", words.Title);
        Assert.Equal(action, words.Action);
    }

    [Fact]
    public void An_update_says_both_versions_and_why_it_failed()
    {
        var words = WatcherNotices.Words(WatcherNotice.Outdated, new Version(0, 1, 2), new Version(0, 1, 1), "you said no to the admin prompt.");
        Assert.Contains("v0.1.2", words.Text);
        Assert.Contains("v0.1.1", words.Text);
        Assert.EndsWith("you said no to the admin prompt.", words.Text);
        Assert.Equal("Update", words.Action);
    }

    static Version? Parse(string? version) => version is null ? null : Version.Parse(version);
}
