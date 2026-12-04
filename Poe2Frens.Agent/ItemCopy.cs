using System.Runtime.InteropServices;

namespace Poe2Frens.Agent;

/// <summary>
/// Copies the item under the mouse: presses the game's own "copy item" keys (Ctrl+Alt+C, the advanced copy with
/// tiers) once, then reads the clipboard once. It only runs from the share key, so one key press does one copy.
/// What the user had on the clipboard (text, files or a picture) is put back afterwards.
/// </summary>
static class ItemCopy
{
    const uint InputKeyboard = 1, KeyEventKeyUp = 0x2;
    static readonly TimeSpan WaitForCopy = TimeSpan.FromMilliseconds(600);
    static readonly TimeSpan StepDelay = TimeSpan.FromMilliseconds(25);

    [StructLayout(LayoutKind.Sequential)] struct Input { public uint Type; public InputUnion U; }
    [StructLayout(LayoutKind.Explicit)] struct InputUnion { [FieldOffset(0)] public MouseInput Mouse; [FieldOffset(0)] public KeyboardInput Keyboard; }
    [StructLayout(LayoutKind.Sequential)] struct MouseInput { public int Dx, Dy; public uint MouseData, Flags, Time; public IntPtr ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] struct KeyboardInput { public ushort Vk, Scan; public uint Flags, Time; public IntPtr ExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();

    /// <summary>The copied item's text, or null if nothing new reached the clipboard (no item under the mouse).</summary>
    public static async Task<string?> CopyHoveredItemAsync()
    {
        var saved = await SaveClipboardAsync();
        var before = GetClipboardSequenceNumber();
        // Shift or Win held for the share key would turn the game's Ctrl+Alt+C into another combination: let them go.
        var release = new List<Input>();
        foreach (var held in new[] { Keys.LShiftKey, Keys.RShiftKey, Keys.LWin, Keys.RWin })
            if ((GetAsyncKeyState((int)held) & 0x8000) != 0) release.Add(Key(held, up: true));
        // The press goes in one go, as before (Alt down alone for a moment pins the tooltip and the copy no longer works);
        // the release goes one key at a time: sent all at once, the game misses Alt coming back up, thinks it's still
        // held, and keeps the item's tooltip pinned on screen.
        if (!Press([.. release, Key(Keys.ControlKey), Key(Keys.Menu), Key(Keys.C)])) return null;
        await Task.Delay(StepDelay);
        Press([Key(Keys.C, up: true)]);
        await Task.Delay(StepDelay);
        Press([Key(Keys.Menu, up: true)]);
        await Task.Delay(StepDelay);
        Press([Key(Keys.ControlKey, up: true)]);

        // The game puts the text on the clipboard a moment later.
        var deadline = DateTime.UtcNow + WaitForCopy;
        while (GetClipboardSequenceNumber() == before)
        {
            if (DateTime.UtcNow > deadline) { Log.Info("Item share: the game put nothing on the clipboard."); return null; }
            await Task.Delay(20);
        }
        var copied = GetClipboardSequenceNumber();
        var text = await TryClipboardAsync(() => Clipboard.ContainsText() ? Clipboard.GetText() : null);
        // Put back what the user had, unless something else changed the clipboard since the game's copy.
        if (saved is not null && GetClipboardSequenceNumber() == copied)
            await TryClipboardAsync(() => { Clipboard.SetDataObject(saved, copy: true); return true; });
        return text;
    }

    /// <summary>A copy of the clipboard's text, files or picture, or null when it holds none of them.</summary>
    static Task<DataObject?> SaveClipboardAsync() => TryClipboardAsync(() =>
    {
        var saved = new DataObject();
        if (Clipboard.ContainsText()) saved.SetText(Clipboard.GetText());
        else if (Clipboard.ContainsFileDropList()) saved.SetFileDropList(Clipboard.GetFileDropList());
        else if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } image) saved.SetImage(image);
        else return null;
        return saved;
    });

    /// <summary>Another program (the game, right after its copy) may hold the clipboard for a moment: try a few times.</summary>
    static async Task<T?> TryClipboardAsync<T>(Func<T?> use)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try { return use(); }
            catch (ExternalException) { await Task.Delay(30); }
        }
        Log.Info("Item share: the clipboard stayed busy.");
        return default;
    }

    static bool Press(Input[] keys)
    {
        if (SendInput((uint)keys.Length, keys, Marshal.SizeOf<Input>()) == keys.Length) return true;
        Log.Warn($"Item share: couldn't press the copy keys (error {Marshal.GetLastWin32Error()}).");
        return false;
    }

    static Input Key(Keys key, bool up = false) => new()
    {
        Type = InputKeyboard,
        // The scan code too: games often read it instead of the virtual key.
        U = new InputUnion { Keyboard = new KeyboardInput { Vk = (ushort)key, Scan = (ushort)MapVirtualKey((uint)key, 0), Flags = up ? KeyEventKeyUp : 0 } },
    };
}
