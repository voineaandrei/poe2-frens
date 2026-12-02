namespace Poe2Frens.Agent;

/// <summary>The agent's icon (app.ico, also the exe's icon), for the tray and the windows.</summary>
static class AppIcon
{
    static Icon? _icon;

    public static Icon Value => _icon ??= Load();

    static Icon Load()
    {
        using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream("app.ico");
        return stream is null ? SystemIcons.Application : new Icon(stream);
    }

    /// <summary>The icon at a given size (the tray wants a small one, crisp rather than scaled down).</summary>
    public static Icon Sized(int size) => new(Value, size, size);
}
