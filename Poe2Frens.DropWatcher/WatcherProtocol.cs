using System.Text.Json;
using System.Text.Json.Serialization;

namespace Poe2Frens;

/// <summary>
/// What the drop watcher service and the agent say to each other. The agent compiles this same file (linked), so both
/// sides use one definition. The service only talks: one JSON object per line, from the service to the agent, never
/// the other way.
/// </summary>
static class WatcherProtocol
{
    public const string PipeName = "Poe2Frens.DropWatcher";
    public const string ServiceName = "Poe2FrensDropWatcher";
    public const string DisplayName = "PoE2 Frens drop watcher";
    public const string ExeName = "Poe2Frens.DropWatcher.exe";

    /// <summary>Where the service is installed; only admins can change it.</summary>
    public static string InstallFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PoE2 Frens Drop Watcher");
    public static string InstalledExe => Path.Combine(InstallFolder, ExeName);

    /// <summary>The sound files the agent's filter copy plays: poe2frens_divine_orb.wav.</summary>
    public static bool IsOurSoundFile(string fileName) =>
        fileName.StartsWith("poe2frens_", StringComparison.OrdinalIgnoreCase) && fileName.EndsWith(".wav", StringComparison.OrdinalIgnoreCase);

    public static string Write(WatcherMessage message) => JsonSerializer.Serialize(message, WatcherJson.Default.WatcherMessage);

    public static WatcherMessage? Read(string line)
    {
        try { return JsonSerializer.Deserialize(line, WatcherJson.Default.WatcherMessage); }
        catch (JsonException) { return null; }
    }
}

/// <summary>The JSON code, made at build time: the service is trimmed, so no reflection.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WatcherMessage))]
partial class WatcherJson : JsonSerializerContext;

/// <summary>
/// One line from the service. <c>hello</c>: sent when the agent connects and when the service's state changes
/// (<see cref="Version"/>, and <see cref="Error"/> while ETW can't be listened to). <c>open</c>: process
/// <see cref="Pid"/> opened <see cref="File"/> (a file name, no folder) at <see cref="At"/> (UTC).
/// </summary>
sealed record WatcherMessage(string Type, string? Version = null, string? Error = null, DateTime? At = null, string? File = null, int Pid = 0);
