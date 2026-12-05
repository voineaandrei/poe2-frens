using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Poe2Frens.Agent;

/// <summary>
/// Finds the running game. Every question (is it running, where is it, is it in front, its window) uses the same rule,
/// <see cref="IsPoe2"/>, so PoE1 (which uses the same process names) never counts as PoE2 anywhere.
/// </summary>
static class GameWatcher
{
    // Process names used by the standalone, Steam and Epic clients, of PoE1 and PoE2 alike.
    static readonly string[] ProcessNames =
    [
        "PathOfExile", "PathOfExile_x64", "PathOfExileSteam", "PathOfExile_x64Steam",
        "PathOfExileEGS", "PathOfExile_x64EGS",
    ];

    /// <summary>
    /// The one rule: a Path of Exile process is PoE2 when its exe is in a "Path of Exile 2" folder. When its path
    /// can't be read (<paramref name="exePath"/> null: no rights), it counts as PoE2, since that's the game the agent
    /// is for; only a path that says otherwise rules it out.
    /// </summary>
    internal static bool IsPoe2(string? exePath) =>
        exePath is null || exePath.Contains("Path of Exile 2", StringComparison.OrdinalIgnoreCase);

    /// <summary>The running PoE2 process (the caller disposes it), or null.</summary>
    public static Process? FindPoe2()
    {
        var running = RunningPoe2();
        foreach (var (other, _) in running.Skip(1)) other.Dispose();
        return running.Count > 0 ? running[0].Process : null;
    }

    /// <summary>The folders PoE2 runs from right now (where its logs folder is). Only processes whose path can be read.</summary>
    public static List<string> Poe2Folders()
    {
        var result = new List<string>();
        foreach (var (process, path) in RunningPoe2())
        {
            using (process)
                if (Path.GetDirectoryName(path) is { Length: > 0 } dir) result.Add(dir);
        }
        return result;
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    /// <summary>True if the window in front belongs to PoE2.</summary>
    public static bool IsGameInFront()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
        if (pid == 0) return false;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return ProcessNames.Contains(process.ProcessName, StringComparer.OrdinalIgnoreCase) && IsPoe2(ExePath(process));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;   // it exited in the meantime
        }
    }

    /// <summary>True if process <paramref name="pid"/> is PoE2 (for the drop watcher, which reports process ids).</summary>
    public static bool IsPoe2Process(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return ProcessNames.Contains(process.ProcessName, StringComparer.OrdinalIgnoreCase) && IsPoe2(ExePath(process));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;   // it exited in the meantime
        }
    }

    /// <summary>PoE2's main window, if it's running and has one.</summary>
    public static IntPtr GameWindow()
    {
        var window = IntPtr.Zero;
        foreach (var (process, _) in RunningPoe2())
        {
            using (process)
                if (window == IntPtr.Zero) window = process.MainWindowHandle;
        }
        return window;
    }

    /// <summary>Every running PoE2 process (by <see cref="IsPoe2"/>), with its exe path when it can be read. The caller
    /// disposes them.</summary>
    static List<(Process Process, string? Path)> RunningPoe2()
    {
        var result = new List<(Process, string?)>();
        foreach (var name in ProcessNames)
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                var path = ExePath(process);
                if (IsPoe2(path)) result.Add((process, path));
                else process.Dispose();
            }
        }
        return result;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    const uint QueryLimitedInformation = 0x1000;

    /// <summary>
    /// The process's exe path, or null if it can't be read. It asks with the least rights (query limited information),
    /// which Windows grants even for a game started as administrator; Process.MainModule needs more and fails there.
    /// </summary>
    internal static string? ExePath(Process process)
    {
        var handle = OpenProcess(QueryLimitedInformation, false, process.Id);
        if (handle == IntPtr.Zero) return null;   // it exited, or no rights at all
        try
        {
            var name = new StringBuilder(1024);
            var size = name.Capacity;
            return QueryFullProcessImageName(handle, 0, name, ref size) ? name.ToString(0, size) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }
}
