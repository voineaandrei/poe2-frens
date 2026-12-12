using System.Runtime.InteropServices;

namespace Poe2Frens.Agent;

/// <summary>
/// Says when PoE2 comes to the front and when it leaves it, from Windows' own event (the window in front changed), not by
/// looking every few moments. One of the agent's own windows in front (the overlay while the player types a stake, the
/// settings) changes nothing. Create and dispose it on the UI thread; <see cref="Changed"/> comes there.
/// </summary>
sealed class FrontWatcher : IDisposable
{
    delegate void WinEventProc(IntPtr hook, uint type, IntPtr window, int objectId, int childId, uint thread, uint time);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    const uint EventSystemForeground = 3, OutOfContext = 0;

    readonly WinEventProc _proc;   // kept: Windows calls it as long as the hook lives
    readonly IntPtr _hook;
    // Alt+Tab passes through a window or two: the answer is read once it settles.
    readonly System.Windows.Forms.Timer _settle = new() { Interval = 150 };

    public bool GameInFront { get; private set; }

    public event Action? Changed;

    public FrontWatcher()
    {
        _settle.Tick += (_, _) => { _settle.Stop(); Look(); };
        _proc = (_, _, _, _, _, _, _) => { _settle.Stop(); _settle.Start(); };
        _hook = SetWinEventHook(EventSystemForeground, EventSystemForeground, IntPtr.Zero, _proc, 0, 0, OutOfContext);
        if (_hook == IntPtr.Zero) Log.Warn("Can't follow the window in front: the open bounties won't show in game.");
        GameInFront = GameWatcher.IsGameInFront();
    }

    void Look()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out var process);
        if (process == 0 || process == Environment.ProcessId) return;
        var now = GameWatcher.IsGameInFront();
        if (now == GameInFront) return;
        GameInFront = now;
        Changed?.Invoke();
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) UnhookWinEvent(_hook);
        _settle.Dispose();
    }
}
