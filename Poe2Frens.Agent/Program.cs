namespace Poe2Frens.Agent;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        var updatedFrom = Updater.UpdatedFrom(args);
        using var mutex = new Mutex(true, @"Local\Poe2Frens.Agent", out bool createdNew);
        // Right after an update the previous agent is still closing: wait for it instead of refusing to start.
        if (!createdNew && updatedFrom is not null) createdNew = WaitForPrevious(mutex);
        if (!createdNew)
        {
            MessageBox.Show("PoE2 Frens is already running (see the tray icon).", "PoE2 Frens");
            return;
        }

        AppPaths.Ensure();
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Error("UI exception", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Unhandled exception", e.ExceptionObject as Exception);

        Log.Info($"Agent starting v{Updater.Current}" + (updatedFrom is null ? "" : $" (updated from v{updatedFrom})"));
        Updater.CleanUp();
        Application.Run(new TrayApp(updatedFrom));
    }

    static bool WaitForPrevious(Mutex mutex)
    {
        try { return mutex.WaitOne(TimeSpan.FromSeconds(30)); }
        catch (AbandonedMutexException) { return true; } // the previous agent exited without releasing it: it's ours now
    }
}
