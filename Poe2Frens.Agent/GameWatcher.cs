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
}
