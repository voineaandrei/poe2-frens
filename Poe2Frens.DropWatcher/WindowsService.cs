using System.Diagnostics;
using System.ServiceProcess;

namespace Poe2Frens.DropWatcher;

/// <summary>The drop watcher's service in Windows (admin only, see <see cref="Installer"/>).</summary>
sealed class WindowsService(string exe) : IWatcherService
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    public bool Exists
    {
        get { using var service = Find(); return service is not null; }
    }

    public void Stop()
    {
        using var service = Find();
        if (service is null || service.Status == ServiceControllerStatus.Stopped) return;
        if (service.Status != ServiceControllerStatus.StopPending) service.Stop();
        WaitFor(service, ServiceControllerStatus.Stopped, "stop");
    }

    public void Configure()
    {
        string[] what = ["binPath=", $"\"{exe}\" service", "start=", "auto", "obj=", @"NT AUTHORITY\LocalService", "password=", ""];
        if (Exists) Sc(["config", WatcherProtocol.ServiceName, .. what]);
        else Sc(["create", WatcherProtocol.ServiceName, .. what, "DisplayName=", WatcherProtocol.DisplayName]);
        Sc("description", WatcherProtocol.ServiceName,
            "Tells the PoE2 Frens agent when Path of Exile 2 plays one of its filter's sound files (a drop the group counts). Reads nothing else.");
        Sc("failure", WatcherProtocol.ServiceName, "reset=", "86400", "actions=", "restart/60000/restart/60000//");
    }

    public void Start()
    {
        using var service = Find() ?? throw new InvalidOperationException("the service isn't installed.");
        if (service.Status == ServiceControllerStatus.Running) return;
        if (service.Status == ServiceControllerStatus.StopPending) WaitFor(service, ServiceControllerStatus.Stopped, "stop");
        if (service.Status != ServiceControllerStatus.StartPending) service.Start();
        WaitFor(service, ServiceControllerStatus.Running, "start");
    }

    public void Delete() => Sc("delete", WatcherProtocol.ServiceName);

    static ServiceController? Find() =>
        ServiceController.GetServices().FirstOrDefault(s => s.ServiceName.Equals(WatcherProtocol.ServiceName, StringComparison.OrdinalIgnoreCase));

    static void WaitFor(ServiceController service, ServiceControllerStatus status, string verb)
    {
        try { service.WaitForStatus(status, Patience); }
        catch (System.ServiceProcess.TimeoutException) { throw new InvalidOperationException($"the service didn't {verb} within {Patience.TotalSeconds:0} seconds."); }
    }

    static void Sc(params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var sc = Process.Start(start)!;
        var output = sc.StandardOutput.ReadToEnd() + sc.StandardError.ReadToEnd();
        sc.WaitForExit();
        if (sc.ExitCode != 0) throw new InvalidOperationException($"sc {args[0]} failed ({sc.ExitCode}): {output.Trim()}");
    }
}
