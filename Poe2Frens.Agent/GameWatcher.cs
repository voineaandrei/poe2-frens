using System.Diagnostics;

namespace Poe2Frens.Agent;

static class GameWatcher
{
    // Process names used by the standalone, Steam and Epic clients.
    static readonly string[] ProcessNames =
    [
        "PathOfExile", "PathOfExile_x64", "PathOfExileSteam", "PathOfExile_x64Steam",
        "PathOfExileEGS", "PathOfExile_x64EGS",
    ];

    /// <summary>True if PoE2 is running. PoE1 uses the same process names, so we also check the folder.</summary>
    public static bool IsPoe2Running()
    {
        foreach (var name in ProcessNames)
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    string? path = null;
                    try { path = process.MainModule?.FileName; }
                    catch { /* no access to the module: assume it's PoE2 */ }

                    if (path is null || path.Contains("Path of Exile 2", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }
        return false;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    /// <summary>True if the window in front belongs to the game (any Path of Exile client).</summary>
    public static bool IsGameInFront()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
        if (pid == 0) return false;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return ProcessNames.Contains(process.ProcessName, StringComparer.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>The game's main window, if a Path of Exile client is running and has one.</summary>
    public static IntPtr GameWindow()
    {
        foreach (var name in ProcessNames)
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    if (process.MainWindowHandle != IntPtr.Zero) return process.MainWindowHandle;
                }
            }
        }
        return IntPtr.Zero;
    }
}
