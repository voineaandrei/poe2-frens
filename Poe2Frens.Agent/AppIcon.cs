using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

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

    /// <summary>The icon at a given size with a small warning triangle in the bottom-right corner (server problems).</summary>
    public static Icon WithWarning(int size)
    {
        using var bitmap = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            using (var icon = Sized(size)) g.DrawIcon(icon, new Rectangle(0, 0, size, size));

            var badge = (float)Math.Round(size * 0.62);
            var left = size - badge;
            var top = size - badge;
            PointF[] triangle = [new(left + badge / 2, top), new(size - 0.5f, size - 0.5f), new(left + 0.5f, size - 0.5f)];
            using (var fill = new SolidBrush(Color.FromArgb(255, 196, 0))) g.FillPolygon(fill, triangle);
            using (var outline = new Pen(Color.FromArgb(60, 40, 0), Math.Max(1f, size / 16f))) g.DrawPolygon(outline, triangle);

            // The "!": a bar and a dot on whole pixels, so it stays sharp at 16 px.
            g.SmoothingMode = SmoothingMode.None;
            var mark = Math.Max(1, (int)Math.Round(badge / 6f));
            var x = (int)Math.Round(left + badge / 2 - mark / 2f);
            var barTop = (int)Math.Round(top + badge * 0.34f);
            var dotTop = (int)Math.Round(top + badge * 0.72f);
            using var black = new SolidBrush(Color.Black);
            g.FillRectangle(black, x, barTop, mark, Math.Max(1, dotTop - barTop - Math.Max(1, mark / 2)));
            g.FillRectangle(black, x, dotTop, mark, mark);
        }
        var handle = bitmap.GetHicon();
        try { return (Icon)Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);
}
