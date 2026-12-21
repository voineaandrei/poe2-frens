using System.Runtime.CompilerServices;

namespace Poe2Frens.Agent.Tests;

/// <summary>The tests' own folder instead of %LOCALAPPDATA%\Poe2Frens, so they never touch the settings of an agent in use.</summary>
static class TestFolder
{
    [ModuleInitializer]
    internal static void Use()
    {
        AppPaths.Root = Path.Combine(Path.GetTempPath(), $"poe2frens-agent-tests-{Environment.ProcessId}");
        AppPaths.Ensure();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(AppPaths.Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } };
    }
}
