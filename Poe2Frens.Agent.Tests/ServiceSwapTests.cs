using Poe2Frens.DropWatcher;

namespace Poe2Frens.Agent.Tests;

/// <summary>Installing the drop watcher's exe: whatever step fails, the one that worked runs again.</summary>
public sealed class ServiceSwapTests : IDisposable
{
    static readonly TimeSpan NoWait = TimeSpan.FromMilliseconds(300);

    readonly string _folder = Directory.CreateDirectory(Path.Combine(AppPaths.Root, $"swap-{Guid.NewGuid():N}")).FullName;
    string New => Path.Combine(_folder, "zip.exe");
    string Installed => Path.Combine(_folder, "Program Files", "watcher.exe");

    /// <summary>A service that runs whatever is in its exe, and fails where the test says.</summary>
    sealed class FakeService(string exe) : IWatcherService
    {
        public bool Exists { get; set; }
        public string? Running { get; set; }
        public Func<string, Exception?> FailStart { get; set; } = _ => null;
        public Exception? FailStop { get; set; }
        public Exception? FailConfigure { get; set; }
        public bool SlowStart { get; set; }
        public List<string> Steps { get; } = [];

        public void Stop()
        {
            Steps.Add("stop");
            if (FailStop is { } ex) { FailStop = null; throw ex; }
            Running = null;
        }

        public void Configure()
        {
            Steps.Add("configure");
            if (FailConfigure is { } ex) throw ex;
            Exists = true;
        }

        public void Start()
        {
            Steps.Add("start");
            if (Running is not null) return;
            var content = File.ReadAllText(exe);
            var fail = FailStart(content);
            if (fail is null || SlowStart) Running = content;
            if (fail is not null) throw fail;
        }
    }

    FakeService Before(string? installed)
    {
        File.WriteAllText(New, "new");
        if (installed is null) return new FakeService(Installed);
        Directory.CreateDirectory(Path.GetDirectoryName(Installed)!);
        File.WriteAllText(Installed, installed);
        return new FakeService(Installed) { Exists = true, Running = installed };
    }

    void AssertOnlyTheExeIsLeft() => Assert.Equal([Installed], Directory.GetFiles(Path.GetDirectoryName(Installed)!));

    [Fact]
    public void A_first_install_starts_the_new_one()
    {
        var service = Before(null);
        ServiceSwap.Install(New, Installed, service, NoWait);
        Assert.Equal("new", service.Running);
        Assert.Equal(["configure", "start"], service.Steps);
        AssertOnlyTheExeIsLeft();
    }

    [Fact]
    public void An_update_replaces_the_old_one()
    {
        var service = Before("old");
        ServiceSwap.Install(New, Installed, service, NoWait);
        Assert.Equal("new", service.Running);
        AssertOnlyTheExeIsLeft();
    }

    [Fact]
    public void A_stopped_service_is_started_by_a_reinstall()
    {
        var service = Before("new");
        service.Running = null;
        ServiceSwap.Install(New, Installed, service, NoWait);
        Assert.Equal("new", service.Running);
    }

    [Fact]
    public void An_exe_that_cant_be_copied_doesnt_stop_the_service()
    {
        var service = Before("old");
        using (File.Open(New, FileMode.Open, FileAccess.Read, FileShare.None))   // an antivirus holds it
            Assert.Throws<InvalidOperationException>(() => ServiceSwap.Install(New, Installed, service, NoWait));
        Assert.DoesNotContain("stop", service.Steps);
        Assert.Equal("old", service.Running);
    }

    [Fact]
    public void A_locked_old_exe_is_started_again()
    {
        var service = Before("old");
        using (File.Open(Installed, FileMode.Open, FileAccess.Read, FileShare.Read))   // can be read, not moved
        {
            var ex = Assert.Throws<InvalidOperationException>(() => ServiceSwap.Install(New, Installed, service, NoWait));
            Assert.EndsWith("The previous one runs again.", ex.Message);
        }
        Assert.Equal("old", service.Running);
        AssertOnlyTheExeIsLeft();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // it did start, after the installer gave up waiting
    public void A_new_one_that_doesnt_start_gives_its_place_back(bool slow)
    {
        var service = Before("old");
        service.SlowStart = slow;
        service.FailStart = content => content == "new" ? new InvalidOperationException("Cannot start service.", new IOException("blocked")) : null;
        var ex = Assert.Throws<InvalidOperationException>(() => ServiceSwap.Install(New, Installed, service, NoWait));
        Assert.Equal("blocked The previous one runs again.", ex.Message);   // the reason, not "cannot start"
        Assert.Equal("old", service.Running);
        AssertOnlyTheExeIsLeft();
    }

    [Fact]
    public void A_service_that_cant_be_set_up_runs_the_old_one_again()
    {
        var service = Before("old");
        service.FailConfigure = new InvalidOperationException("sc config failed");
        Assert.Throws<InvalidOperationException>(() => ServiceSwap.Install(New, Installed, service, NoWait));
        Assert.Equal("old", service.Running);
        AssertOnlyTheExeIsLeft();
    }

    [Fact]
    public void A_service_that_doesnt_stop_in_time_is_left_with_its_exe()
    {
        var service = Before("old");
        service.FailStop = new InvalidOperationException("the service didn't stop within 30 seconds.");
        Assert.Throws<InvalidOperationException>(() => ServiceSwap.Install(New, Installed, service, NoWait));
        Assert.Equal("old", service.Running);
        AssertOnlyTheExeIsLeft();
    }

    [Fact]
    public void When_nothing_starts_it_says_what_to_do_and_keeps_the_old_exe()
    {
        var service = Before("old");
        service.FailStart = _ => new InvalidOperationException("disabled");
        var ex = Assert.Throws<InvalidOperationException>(() => ServiceSwap.Install(New, Installed, service, NoWait));
        Assert.Contains("Restart the PC", ex.Message);
        Assert.Equal("old", File.ReadAllText(Installed));
        AssertOnlyTheExeIsLeft();
    }

    /// <summary>A real encrypted file would need an encryption key in the user's account; what else File.Copy brings
    /// along (other attributes, the "downloaded" mark) shows the same.</summary>
    [Fact]
    public void Only_the_exes_content_is_installed()
    {
        var service = Before("old");
        File.WriteAllText(New + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3");
        File.SetAttributes(New, FileAttributes.Hidden);
        ServiceSwap.Install(New, Installed, service, NoWait);
        Assert.Equal("new", service.Running);
        Assert.False(File.GetAttributes(Installed).HasFlag(FileAttributes.Hidden));
        Assert.False(File.Exists(Installed + ":Zone.Identifier"));
    }

    [Fact]
    public void Installing_from_its_own_place_keeps_the_exe()
    {
        var service = Before("old");
        ServiceSwap.Install(Installed, Installed, service, NoWait);
        Assert.Equal("old", service.Running);
        AssertOnlyTheExeIsLeft();
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
