namespace Poe2Frens.Agent;

static class Program
{
    [STAThread]
    static void Main()
    {
        using var mutex = new Mutex(true, @"Local\Poe2Frens.Agent", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show("PoE2 Frens rulează deja (vezi iconița din tray).", "PoE2 Frens");
            return;
        }

        AppPaths.Ensure();
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Error("Excepție UI", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Excepție netratată", e.ExceptionObject as Exception);

        Log.Info($"Pornire agent v{Application.ProductVersion}");
        Application.Run(new TrayApp());
    }
}
