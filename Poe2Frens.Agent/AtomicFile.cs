using System.Text;

namespace Poe2Frens.Agent;

/// <summary>
/// Writes the files the agent reads back (config.json, state.json, clientlog.json) so a crash or a power cut in the
/// middle never leaves half a file: the text goes to a temporary file next to it, which then replaces the old one.
/// Logs and debug files don't need this.
/// </summary>
static class AtomicFile
{
    public static void WriteAllText(string path, string text)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, path, overwrite: true);
    }
}
