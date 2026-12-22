namespace Poe2Frens.Agent.Tests;

/// <summary>What the drop watcher service and the agent say to each other (one file, compiled into both).</summary>
public sealed class DropWatchTests
{
    [Fact]
    public void An_open_line_reads_back_the_same()
    {
        var at = new DateTime(2026, 12, 5, 14, 18, 2, 71, DateTimeKind.Utc);
        var line = WatcherProtocol.Write(new WatcherMessage("open", At: at, File: "poe2frens_divine_orb.wav", Pid: 33428));

        Assert.DoesNotContain("\n", line);   // one message per line
        Assert.Equal(new WatcherMessage("open", At: at, File: "poe2frens_divine_orb.wav", Pid: 33428), WatcherProtocol.Read(line));
    }

    [Fact]
    public void A_hello_without_an_error_leaves_it_out()
    {
        var line = WatcherProtocol.Write(new WatcherMessage("hello", Version: "0.1.0"));
        Assert.Equal("""{"type":"hello","version":"0.1.0","pid":0}""", line);
        Assert.Null(WatcherProtocol.Read(line)!.Error);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    public void A_broken_line_is_skipped(string line) => Assert.Null(WatcherProtocol.Read(line));

    [Theory]
    [InlineData("poe2frens_divine_orb.wav", true)]
    [InlineData("POE2FRENS_Orb_of_Alchemy.2.WAV", true)]
    [InlineData("poe2frens_divine_orb.wav.tmp", false)]   // DropFilter writes through a temp file
    [InlineData("AlertSound_06.wav", false)]
    [InlineData("poe2frens.filter", false)]
    public void Only_our_sound_files_are_reported(string file, bool ours) => Assert.Equal(ours, WatcherProtocol.IsOurSoundFile(file));

    [Theory]
    [InlineData(false, false, false, null, "Drop watcher: not installed, so drops aren't counted")]
    [InlineData(true, false, true, null, "Drop watcher: stopped, so drops aren't counted. Reinstall it")]
    [InlineData(true, false, false, null, "Drop watcher: installed, but not answering")]
    [InlineData(true, false, false, "an old error", "Drop watcher: installed, but not answering")]
    [InlineData(true, true, false, "can't listen", "Drop watcher: can't listen")]
    [InlineData(true, true, false, null, "Drop watcher: on (v0.1.1), 1 drop seen")]
    public void The_menu_says_what_is_wrong(bool installed, bool connected, bool stopped, string? error, string text) =>
        Assert.Equal(text, DropWatch.StateText(installed, connected, stopped, error, new Version(0, 1, 1), 1));
}
