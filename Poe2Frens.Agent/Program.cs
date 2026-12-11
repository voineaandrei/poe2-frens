using System.Diagnostics;

namespace Poe2Frens.Agent;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        AppPaths.Ensure();
        var updatedFrom = Updater.UpdatedFrom(args);
        using var mutex = new Mutex(true, @"Local\Poe2Frens.Agent", out bool createdNew);
        // Right after an update the previous agent is still closing: wait for it instead of refusing to start.
        if (!createdNew && updatedFrom is not null) createdNew = TakeOverFromPrevious(mutex);
        if (!createdNew)
        {
            // Started by an update, nobody clicked the exe: no window, just the log.
            if (updatedFrom is not null) Log.Warn($"Update: the previous agent (v{updatedFrom}) is still running; this one exits.");
            else MessageBox.Show("PoE2 Frens is already running (see the tray icon).", "PoE2 Frens");
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Error("UI exception", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Unhandled exception", e.ExceptionObject as Exception);

        Log.Info($"Agent starting v{Updater.Current}" + (updatedFrom is null ? "" : $" (updated from v{updatedFrom})"));
        Updater.CleanUp();
        Application.Run(new TrayApp(updatedFrom));
    }

    /// <summary>
    /// Waits for the agent that installed this one to exit. If it is still running after 30 s, it is stuck (agents
    /// up to 0.6.6 could fail while closing after an update): it is closed, and this agent takes its place.
    /// </summary>
    static bool TakeOverFromPrevious(Mutex mutex)
    {
        if (Wait(mutex, TimeSpan.FromSeconds(30))) return true;

        using var self = Process.GetCurrentProcess();
        foreach (var previous in Process.GetProcessesByName(self.ProcessName))
        {
            using (previous)
            {
                if (previous.Id == self.Id || previous.SessionId != self.SessionId) continue;
                try
                {
                    Log.Warn($"Update: the previous agent (pid {previous.Id}) didn't close in 30 s; closing it.");
                    previous.Kill();
                    previous.WaitForExit(5000);
                }
                catch (Exception ex)
                {
                    Log.Warn($"Update: could not close the previous agent (pid {previous.Id}): {ex.Message}");
                }
            }
        }
        return Wait(mutex, TimeSpan.FromSeconds(5));
    }

    static bool Wait(Mutex mutex, TimeSpan timeout)
    {
        try { return mutex.WaitOne(timeout); }
        catch (AbandonedMutexException) { return true; } // the previous agent exited without releasing it: it's ours now
    }
}
