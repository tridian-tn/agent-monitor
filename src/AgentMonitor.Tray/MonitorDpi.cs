using System.Runtime.InteropServices;

namespace AgentMonitor.Tray;

/// <summary>
/// Finds out how a monitor is scaled, for windows that size themselves before they're shown
/// rather than leaving it to WinForms.
/// </summary>
internal static class MonitorDpi
{
    /// <summary>Gets the DPI of a monitor, which is 96 at 100% scaling and 120 at 125%.</summary>
    /// <param name="screen">The monitor</param>
    /// <returns>Its DPI, or 96 if Windows won't say</returns>
    public static int Of(Screen screen) => At(new Point(
        screen.Bounds.Left + screen.Bounds.Width / 2,
        screen.Bounds.Top + screen.Bounds.Height / 2));

    /// <summary>Gets the DPI of the monitor a point is on, or the nearest one to it.</summary>
    /// <param name="point">A point on the desktop, in pixels</param>
    /// <returns>Its monitor's DPI, or 96 if Windows won't say</returns>
    public static int At(Point point)
    {
        var monitor = MonitorFromPoint(new POINT { X = point.X, Y = point.Y }, MONITOR_DEFAULTTONEAREST);
        return GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dpi, out _) == 0 && dpi > 0 ? (int)dpi : 96;
    }

    /// <summary>Scales a size given for 100% scaling, rounding to the nearest pixel.</summary>
    /// <param name="value">The size at 96 DPI</param>
    /// <param name="dpi">The monitor's DPI</param>
    /// <returns>The size in pixels on that monitor</returns>
    public static int Scale(int value, int dpi) => (value * dpi + 48) / 96;

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
}
