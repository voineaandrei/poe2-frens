using System.Diagnostics;

namespace Poe2Frens.Agent;

static class GameWatcher
{
    // Numele de proces folosite de clientul standalone, Steam și Epic.
    static readonly string[] ProcessNames =
    [
        "PathOfExile", "PathOfExile_x64", "PathOfExileSteam", "PathOfExile_x64Steam",
        "PathOfExileEGS", "PathOfExile_x64EGS",
    ];

    /// <summary>True dacă rulează PoE2. PoE1 are aceleași nume de proces, așa că verificăm și folderul.</summary>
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
                    catch { /* fără acces la modul: presupunem că e PoE2 */ }

                    if (path is null || path.Contains("Path of Exile 2", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }
        return false;
    }
}
