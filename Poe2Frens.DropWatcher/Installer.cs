using System.Diagnostics;
using System.Reflection;
using System.Security.Principal;
using System.ServiceProcess;

namespace Poe2Frens.DropWatcher;

/// <summary>
/// Installs, updates and removes the service. Run by the agent with an admin prompt the user approves; never in the
/// background. The exe is copied to Program Files, where only admins can change it, since Windows runs it as a service.
/// </summary>
static class Installer
{
    public static string Version { get; } = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PoE2 Frens Drop Watcher");
    static string InstalledExe => Path.Combine(Folder, WatcherProtocol.ExeName);

    /// <param name="resultFile">Where to write how it went (the agent runs this elevated and can't read its console).</param>
    public static int Install(string? resultFile)
    {
        if (!IsAdmin()) return Fail(resultFile, "needs admin rights.");
        try
        {
            var existing = Find();
            if (existing is not null) Stop(existing);

            Directory.CreateDirectory(Folder);
            var self = Environment.ProcessPath!;
            if (!Path.GetFullPath(self).Equals(Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase))
                Retry(() => File.Copy(self, InstalledExe, overwrite: true));

            var binPath = $"\"{InstalledExe}\" service";
            if (existing is null)
                Sc("create", WatcherProtocol.ServiceName, "binPath=", binPath, "start=", "auto", "obj=", @"NT AUTHORITY\LocalService",
                    "password=", "", "DisplayName=", WatcherProtocol.DisplayName);
            else
                Sc("config", WatcherProtocol.ServiceName, "binPath=", binPath, "start=", "auto", "obj=", @"NT AUTHORITY\LocalService", "password=", "");
            Sc("description", WatcherProtocol.ServiceName,
                "Tells the PoE2 Frens agent when Path of Exile 2 plays one of its filter's sound files (a drop the group counts). Reads nothing else.");
            Sc("failure", WatcherProtocol.ServiceName, "reset=", "86400", "actions=", "restart/60000/restart/60000//");

            using var service = Find()!;
            service.Start();
            service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            return Done(resultFile, $"{WatcherProtocol.DisplayName} v{Version} installed and running.");
        }
        catch (Exception ex)
        {
            return Fail(resultFile, ex.Message);
        }
    }

    public static int Uninstall(string? resultFile)
    {
        if (!IsAdmin()) return Fail(resultFile, "needs admin rights.");
        try
        {
            if (Find() is { } existing)
            {
                Stop(existing);
                existing.Dispose();
                Sc("delete", WatcherProtocol.ServiceName);
            }
            if (Directory.Exists(Folder)) Retry(() => Directory.Delete(Folder, recursive: true));
            return Done(resultFile, $"{WatcherProtocol.DisplayName} removed.");
        }
        catch (Exception ex)
        {
            return Fail(resultFile, ex.Message);
        }
    }

    static ServiceController? Find() =>
        ServiceController.GetServices().FirstOrDefault(s => s.ServiceName.Equals(WatcherProtocol.ServiceName, StringComparison.OrdinalIgnoreCase));

    static void Stop(ServiceController service)
    {
        service.Refresh();
        if (service.Status == ServiceControllerStatus.Stopped) return;
        service.Stop();
        service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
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

    /// <summary>A file the stopped service just let go of can stay locked for a moment.</summary>
    static void Retry(Action action)
    {
        for (var i = 0; ; i++)
        {
            try { action(); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && i < 10) { Thread.Sleep(500); }
        }
    }

    static bool IsAdmin() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    static int Done(string? resultFile, string message)
    {
        Console.WriteLine(message);
        Write(resultFile, message);
        return 0;
    }

    static int Fail(string? resultFile, string why)
    {
        Console.Error.WriteLine($"{WatcherProtocol.DisplayName}: {why}");
        Write(resultFile, why);
        return 1;
    }

    static void Write(string? resultFile, string text)
    {
        if (resultFile is null) return;
        try { File.WriteAllText(resultFile, text); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
