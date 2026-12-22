using System.ServiceProcess;
using Poe2Frens;
using Poe2Frens.DropWatcher;

// The PoE2 Frens drop watcher.
//
// The agent makes a copy ("(Frens)_<name>.filter") of the player's item filter where each counted item (e.g. Divine Orb)
// plays a sound file of its own, poe2frens_<item>.wav. The game opens that file every time it plays it, so each open is a drop.
// Windows reports every file open through ETW (Microsoft-Windows-Kernel-File), but listening to it needs more rights
// than the agent has; this small service listens instead, and tells the agent each time a process opens one of our
// files: the file name, the process id and the time. Nothing else leaves it: it drops every other file open as soon
// as it sees the name. It never touches the game, and the game never waits for it.
//
// It runs as LocalService (few rights), from Program Files (only admins can change it), and only talks: the agent
// connects to its named pipe and reads; the service reads nothing from it. It doesn't update itself: the agent offers
// the update, and the user approves it (admin prompt).
//
// Usage:
//   install [result file]     copy this exe to Program Files and install or update the service (admin)
//   start [result file]       start the installed service, as it is (admin)
//   uninstall [result file]   stop and remove the service and its folder (admin)
//   (the result file gets how it went: the agent starts this elevated and can't read the console)
//   console     listen and print, for testing (admin)
//   service     what Windows starts

switch (args.FirstOrDefault())
{
    case "service":
        ServiceBase.Run(new WatcherService());
        return 0;
    case "install":
        return Installer.Install(args.ElementAtOrDefault(1));
    case "start":
        return Installer.Start(args.ElementAtOrDefault(1));
    case "uninstall":
        return Installer.Uninstall(args.ElementAtOrDefault(1));
    case "console":
        using (var watcher = new FileOpenWatcher(Console.WriteLine, error => Console.WriteLine(error is null ? "ETW: listening." : $"ETW: {error}")))
        {
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; watcher.Dispose(); };
            Console.WriteLine($"{WatcherProtocol.DisplayName} v{Installer.Version}: listening, Ctrl+C to stop.");
            watcher.Run(CancellationToken.None);
        }
        return 0;
    default:
        Console.WriteLine($"{WatcherProtocol.DisplayName} v{Installer.Version}. Usage: install | start | uninstall | console");
        return 2;
}

/// <summary>The Windows service: ETW on one thread, the pipe for the agents on another.</summary>
sealed class WatcherService : ServiceBase
{
    readonly CancellationTokenSource _stop = new();
    PipeServer? _pipe;
    FileOpenWatcher? _watcher;

    public WatcherService() => ServiceName = WatcherProtocol.ServiceName;

    protected override void OnStart(string[] args)
    {
        _pipe = new PipeServer();
        _watcher = new FileOpenWatcher(_pipe.Broadcast, error => _pipe.SetError(error));
        _ = Task.Run(() => _pipe.RunAsync(_stop.Token));
        new Thread(() => _watcher.Run(_stop.Token)) { IsBackground = true, Name = "ETW" }.Start();
    }

    protected override void OnStop()
    {
        _stop.Cancel();
        _watcher?.Dispose();
        _pipe?.Dispose();
    }
}
