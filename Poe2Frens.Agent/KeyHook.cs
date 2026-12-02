using System.Runtime.InteropServices;

namespace Poe2Frens.Agent;

/// <summary>
/// The agent's keys: the share key, the settings key (F9), Esc for the settings. It only listens (a low-level keyboard
/// hook) and normally lets the key through, so a letter like J still types in chat and still does what the game binds to
/// it. Each key works only when its condition holds (usually: the game is the window in front). One press = one action
/// (GGG's rules for third-party tools): the share key presses the game's copy keys once (<see cref="ItemCopy"/>), reads
/// the clipboard once and shares the item.
/// </summary>
sealed class KeyHook : IDisposable
{
    const int WhKeyboardLl = 13;
    const int WmKeyDown = 0x100, WmKeyUp = 0x101, WmSysKeyDown = 0x104, WmSysKeyUp = 0x105;

    delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int idHook, HookProc proc, IntPtr module, uint threadId);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string? name);

    /// <summary>A key combination, when it counts, what it does, and whether the game still gets it.</summary>
    sealed record Binding(Keys Keys, Func<bool> When, Action Action, bool Swallow);

    readonly HookProc _proc;          // kept in a field so the garbage collector doesn't free it while Windows calls it
    readonly SynchronizationContext _ui;
    readonly Dictionary<string, Binding> _bindings = [];
    readonly HashSet<Keys> _down = [];  // keys held: one press acts once, auto-repeat is ignored
    IntPtr _hook;
    Action<string?>? _capture;        // waiting for the player to press a new combination (null = cancelled)

    public KeyHook()
    {
        _proc = OnKey;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _hook = SetWindowsHookEx(WhKeyboardLl, _proc, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero) Log.Warn("Keys: couldn't listen to the keyboard; the share key won't work.");
    }

    /// <summary>Listens for the combination under that name; false if it isn't a valid key combination.</summary>
    public bool Bind(string name, string text, Func<bool> when, Action action, bool swallow = false)
    {
        _bindings.Remove(name);
        if (Parse(text) is not { } keys) return false;
        _bindings[name] = new Binding(keys, when, action, swallow);
        return true;
    }

    public void Unbind(string name) => _bindings.Remove(name);

    /// <summary>The combination listened for under that name ("Ctrl+Shift+S"), or null.</summary>
    public string? Current(string name) => _bindings.TryGetValue(name, out var b) ? Format(b.Keys) : null;

    /// <summary>The next combination the player presses is handed to <paramref name="done"/> instead of doing anything
    /// (and the game doesn't get it). Esc cancels (null).</summary>
    public void CaptureNext(Action<string?> done) => _capture = done;

    IntPtr OnKey(int code, IntPtr wParam, IntPtr lParam)
    {
        // Keys pressed by a program (our own Ctrl+Alt+C included) don't count: only the player's.
        const int Injected = 0x10;
        if (code >= 0 && (Marshal.ReadInt32(lParam, 8) & Injected) == 0)
        {
            var vk = (Keys)Marshal.ReadInt32(lParam);
            var message = (int)wParam;
            var isDown = message is WmKeyDown or WmSysKeyDown;
            if (message is WmKeyUp or WmSysKeyUp) _down.Remove(vk);
            else if (isDown && _down.Add(vk) && !IsModifier(vk))
            {
                if (_capture is { } capture)
                {
                    _capture = null;
                    var chosen = vk == Keys.Escape ? null : Format(vk | HeldModifiers());
                    _ui.Post(_ => capture(chosen), null);
                    return 1;   // the new key is only being chosen: the game doesn't get it
                }
                foreach (var b in _bindings.Values)
                {
                    if ((b.Keys & Keys.KeyCode) != vk || (b.Keys & Keys.Modifiers) != HeldModifiers() || !b.When()) continue;
                    _ui.Post(_ => b.Action(), null);
                    if (b.Swallow) return 1;
                }
            }
        }
        // Pass the key on: the game and chat still get it.
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    static bool IsModifier(Keys vk) => vk is Keys.ControlKey or Keys.LControlKey or Keys.RControlKey or Keys.ShiftKey
        or Keys.LShiftKey or Keys.RShiftKey or Keys.Menu or Keys.LMenu or Keys.RMenu or Keys.LWin or Keys.RWin;

    /// <summary>The modifiers held now (Ctrl, Shift, Alt), as Keys flags.</summary>
    static Keys HeldModifiers()
    {
        static bool Held(Keys key) => (GetAsyncKeyState((int)key) & 0x8000) != 0;
        var result = Keys.None;
        if (Held(Keys.ControlKey)) result |= Keys.Control;
        if (Held(Keys.ShiftKey)) result |= Keys.Shift;
        if (Held(Keys.Menu)) result |= Keys.Alt;
        return result;
    }

    /// <summary>"Ctrl+Shift+S" -> Keys; null if there's no key besides the modifiers.</summary>
    public static Keys? Parse(string text)
    {
        Keys result = Keys.None;
        foreach (var part in text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control": result |= Keys.Control; break;
                case "shift": result |= Keys.Shift; break;
                case "alt": result |= Keys.Alt; break;
                default:
                    if (!Enum.TryParse<Keys>(part, true, out var key) || IsModifier(key)) return null;
                    result |= key;
                    break;
            }
        }
        return (result & Keys.KeyCode) == Keys.None ? null : result;
    }

    public static string Format(Keys keys)
    {
        var parts = new List<string>();
        if (keys.HasFlag(Keys.Control)) parts.Add("Ctrl");
        if (keys.HasFlag(Keys.Shift)) parts.Add("Shift");
        if (keys.HasFlag(Keys.Alt)) parts.Add("Alt");
        parts.Add((keys & Keys.KeyCode).ToString());
        return string.Join("+", parts);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }
}

/// <summary>"Press the new key combination" dialog, from the tray menu.</summary>
sealed class HotkeyForm : Form
{
    readonly Label _keys = new() { AutoSize = false, Height = 40, Dock = DockStyle.Top, TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Segoe UI", 14f, FontStyle.Bold) };
    readonly Button _save = new() { Text = "Save", AutoSize = true, Enabled = false, DialogResult = DialogResult.OK };

    public string? Chosen { get; private set; }

    public HotkeyForm(string current)
    {
        Text = "PoE2 Frens — share hotkey";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        ClientSize = new Size(380, 150);
        Padding = new Padding(12);

        _keys.Text = current;
        var hint = new Label
        {
            Text = "Press the new key or combination. In game, hover an item and press it:\nthe item is copied and shared. Works only while the game is in front.",
            Dock = DockStyle.Top, Height = 44,
        };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 36 };
        buttons.Controls.AddRange([cancel, _save]);
        Controls.AddRange([buttons, _keys, hint]);
        AcceptButton = _save;
        CancelButton = cancel;
        // The buttons mustn't take Space/Enter as the hotkey; we read every key ourselves.
        _save.TabStop = cancel.TabStop = false;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape) return base.ProcessCmdKey(ref msg, keyData);
        var code = keyData & Keys.KeyCode;
        if (code is Keys.ControlKey or Keys.ShiftKey or Keys.Menu or Keys.LWin or Keys.RWin) return true;
        Chosen = KeyHook.Format(keyData);
        _keys.Text = Chosen;
        _save.Enabled = true;
        return true;
    }
}
