using System.Drawing;
using System.Globalization;

namespace AgentMonitor.Tray;

/// <summary>
/// The sums behind the session popup: where it goes, and how long ago each session did
/// something. They're apart from the drawing so the tests can check them without WinForms.
/// </summary>
internal static class SessionPopupLayout
{
    /// <summary>
    /// Places the popup just above where you clicked, centred on it, then moves it back inside
    /// the working area. With the taskbar at the bottom that puts it just above the taskbar,
    /// and with the taskbar at the top or side it ends up just inside it instead.
    /// </summary>
    /// <param name="anchor">Where you clicked the tray icon, in pixels</param>
    /// <param name="size">The popup's size in pixels</param>
    /// <param name="workingArea">The working area of the monitor the icon's on</param>
    /// <param name="gap">The space to leave between the popup and the edges, in pixels</param>
    /// <returns>The popup's bounds</returns>
    public static Rectangle Place(Point anchor, Size size, Rectangle workingArea, int gap)
    {
        int x = Fit(anchor.X - size.Width / 2, workingArea.Left + gap, workingArea.Right - gap - size.Width);
        int y = Fit(anchor.Y - gap - size.Height, workingArea.Top + gap, workingArea.Bottom - gap - size.Height);
        return new Rectangle(x, y, size.Width, size.Height);
    }

    /// <summary>
    /// Keeps a coordinate between two limits. When the popup's too big to fit between them, the
    /// lower limit wins, so its top or left edge stays on screen.
    /// </summary>
    /// <param name="value">Where the popup would like to be</param>
    /// <param name="min">The lowest it can be</param>
    /// <param name="max">The highest it can be</param>
    /// <returns>The coordinate to use</returns>
    private static int Fit(int value, int min, int max) => Math.Max(min, Math.Min(value, max));

    /// <summary>Describes how long ago a session last did something, as briefly as it can.</summary>
    /// <param name="age">The time since then, which can be a little below zero if the clocks disagree</param>
    /// <returns>Text such as "now", "5m" or "3h"</returns>
    public static string FormatAge(TimeSpan age)
    {
        if (age < TimeSpan.FromMinutes(1)) return Strings.PopupAgeNow;
        if (age < TimeSpan.FromHours(1)) return Format(Strings.PopupAgeMinutes, (int)age.TotalMinutes);
        if (age < TimeSpan.FromDays(1)) return Format(Strings.PopupAgeHours, (int)age.TotalHours);
        return Format(Strings.PopupAgeDays, (int)age.TotalDays);
    }

    private static string Format(string format, int value) => string.Format(CultureInfo.CurrentCulture, format, value);
}
