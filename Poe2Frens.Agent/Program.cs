namespace Poe2Frens.Agent;

static class Program
{
    [STAThread]
    static void Main()
    {
        using var mutex = new Mutex(true, @"Local\Poe2Frens.Agent", out bool createdNew);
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

        Log.Info($"Agent starting v{Application.ProductVersion}");
        Application.Run(new TrayApp());
    }
}
