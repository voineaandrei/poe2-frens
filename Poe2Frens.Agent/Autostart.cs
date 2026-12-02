using Microsoft.Win32;

namespace Poe2Frens.Agent;

/// <summary>Starting the agent with Windows (current user only, no admin rights).</summary>
static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "Poe2Frens";

    /// <summary>Brings the registry to the desired state; also updates the path if the exe was moved.</summary>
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
            Log.Warn($"Could not set start with Windows: {ex.Message}");
        }
    }
}
