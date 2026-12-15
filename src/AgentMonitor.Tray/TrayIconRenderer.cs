using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using AgentMonitor.Core.Status;

namespace AgentMonitor.Tray;

/// <summary>Renders the traffic-light tray icons once at startup and caches them.</summary>
internal sealed class TrayIconRenderer : IDisposable
{
    private readonly Dictionary<TrayColor, Icon> _icons = new();
    private readonly List<IntPtr> _handles = new();

    public TrayIconRenderer()
    {
        foreach (var color in Enum.GetValues<TrayColor>()) _icons[color] = Build(color);
    }

    public Icon Get(TrayColor color) => _icons[color];

    /// <summary>Gets the colour the icon is drawn in, which the flash overlay uses too.</summary>
    /// <param name="color">The tray state</param>
    /// <returns>The colour to fill the circle with</returns>
    public static Color FillFor(TrayColor color) => color switch
    {
        TrayColor.Amber => Color.FromArgb(240, 160, 30),
        TrayColor.Green => Color.FromArgb(40, 180, 80),
        TrayColor.Red => Color.FromArgb(220, 53, 47),
        _ => Color.FromArgb(130, 130, 135),
    };

    /// <summary>
    /// Draws a white exclamation mark in a circle, so that a blocked session doesn't rely on
    /// telling red from green.
    /// </summary>
    /// <param name="g">Where to draw it</param>
    /// <param name="circle">The bounds of the circle</param>
    public static void DrawBlockedMark(Graphics g, RectangleF circle)
    {
        float d = circle.Width;
        float barWidth = d * 0.14f;
        float dot = d * 0.16f;
        float centreX = circle.X + d / 2;

        using var white = new SolidBrush(Color.White);
        g.FillRectangle(white, centreX - barWidth / 2, circle.Y + d * 0.2f, barWidth, d * 0.42f);
        g.FillEllipse(white, centreX - dot / 2, circle.Y + d * 0.69f, dot, dot);
    }

    private Icon Build(TrayColor state)
    {
        var color = FillFor(state);
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var fill = new SolidBrush(color);
            g.FillEllipse(fill, 4, 4, 24, 24);

            using var ring = new Pen(Color.FromArgb(70, 0, 0, 0), 2f);
            g.DrawEllipse(ring, 4, 4, 24, 24);

            using var gloss = new SolidBrush(Color.FromArgb(70, 255, 255, 255));
            g.FillEllipse(gloss, 10, 8, 9, 6);

            if (state == TrayColor.Red) DrawBlockedMark(g, new RectangleF(4, 4, 24, 24));
        }

        IntPtr handle = bitmap.GetHicon();
        _handles.Add(handle);
        return (Icon)Icon.FromHandle(handle).Clone();
    }

    public void Dispose()
    {
        foreach (var icon in _icons.Values)
            icon.Dispose();
        foreach (var handle in _handles)
            DestroyIcon(handle);
        _handles.Clear();
        _icons.Clear();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);
}
