using Microsoft.Win32;

namespace Poe2Frens.Agent;

/// <summary>Pornirea agentului odată cu Windows (doar pentru utilizatorul curent, fără drepturi de admin).</summary>
static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "Poe2Frens";

    /// <summary>Aduce registrul la starea dorită; actualizează și calea, dacă exe-ul a fost mutat.</summary>
    public static void Apply(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled && Environment.ProcessPath is { } exe)
            {
                var command = $"\"{exe}\"";
                if (key.GetValue(ValueName) as string != command) key.SetValue(ValueName, command);
            }
            else if (!enabled && key.GetValue(ValueName) is not null)
            {
                key.DeleteValue(ValueName);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Nu am putut seta pornirea cu Windows: {ex.Message}");
        }
    }
}
