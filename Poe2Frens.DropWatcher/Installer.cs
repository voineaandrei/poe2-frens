using System.Reflection;
using System.Security.Principal;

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
            ServiceSwap.Install(Environment.ProcessPath!, InstalledExe, new WindowsService(InstalledExe));
            return Done(resultFile, $"{WatcherProtocol.DisplayName} v{Version} installed and running.");
        }
        catch (Exception ex)
        {
            return Fail(resultFile, ServiceSwap.Why(ex));
        }
    }

    /// <summary>Only starts the installed service: nothing is copied or set up again.</summary>
    public static int Start(string? resultFile)
    {
        if (!IsAdmin()) return Fail(resultFile, "needs admin rights.");
        try
        {
            new WindowsService(InstalledExe).Start();
            return Done(resultFile, $"{WatcherProtocol.DisplayName} running.");
        }
        catch (Exception ex)
        {
            return Fail(resultFile, $"{ServiceSwap.Why(ex)} Reinstall it from the menu.");   // e.g. disabled, or its exe is gone
        }
    }

    public static int Uninstall(string? resultFile)
    {
        if (!IsAdmin()) return Fail(resultFile, "needs admin rights.");
        try
        {
            var service = new WindowsService(InstalledExe);
            if (service.Exists)
            {
                service.Stop();
                service.Delete();
            }
            if (Directory.Exists(Folder)) ServiceSwap.Retry(() => Directory.Delete(Folder, recursive: true));
            return Done(resultFile, $"{WatcherProtocol.DisplayName} removed.");
        }
        catch (Exception ex)
        {
            return Fail(resultFile, ServiceSwap.Why(ex));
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
