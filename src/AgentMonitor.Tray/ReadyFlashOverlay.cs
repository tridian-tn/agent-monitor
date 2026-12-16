using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using AgentMonitor.Core.Status;

namespace AgentMonitor.Tray;

/// <summary>
/// A brief, click-through circle that appears in the top-right corner of the active
/// monitor when a session becomes ready — the same green or red as the tray icon,
/// scaled up to catch your eye. It never takes focus, passes clicks through to
/// whatever is beneath it, and fades itself away after about five seconds.
/// </summary>
internal sealed class ReadyFlashOverlay : IDisposable
{
    // At 100% scaling, so 120 and 32 pixels at 125%.
    private const int Diameter = 96;
    private const int Margin = 26;

    private FlashForm? _current;

    /// <summary>Shows (or restarts) the flash on whichever monitor is active now.</summary>
    /// <param name="color">The tray state to match, which is Green or Red</param>
    public void Flash(TrayColor color)
    {
        var screen = ActiveScreen();
        var bounds = TopRight(screen.WorkingArea, DpiOf(screen));

        if (_current is { IsDisposed: false })
        {
            // A blocked session still needs you, so a finish mustn't turn its flash green.
            _current.Restart(bounds, _current.State == TrayColor.Red ? TrayColor.Red : color);
            return;
        }

        _current = new FlashForm();
        _current.FormClosed += (_, _) => _current = null;
        _current.Restart(bounds, color);
    }

    private static Rectangle TopRight(Rectangle workingArea, int dpi)
    {
        int diameter = Scale(Diameter, dpi);
        int margin = Scale(Margin, dpi);
        return new(workingArea.Right - diameter - margin, workingArea.Top + margin, diameter, diameter);
    }

    private static int Scale(int value, int dpi) => (value * dpi + 48) / 96;

    /// <summary>Gets the DPI of a monitor, which is 96 at 100% scaling and 120 at 125%.</summary>
    /// <param name="screen">The monitor</param>
    /// <returns>Its DPI, or 96 if Windows won't say</returns>
    private static int DpiOf(Screen screen)
    {
        var centre = new POINT
        {
            X = screen.Bounds.Left + screen.Bounds.Width / 2,
            Y = screen.Bounds.Top + screen.Bounds.Height / 2,
        };
        var monitor = MonitorFromPoint(centre, MONITOR_DEFAULTTONEAREST);
        return GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dpi, out _) == 0 && dpi > 0 ? (int)dpi : 96;
    }

    private static Screen ActiveScreen()
    {
        var foreground = GetForegroundWindow();
        if (foreground != IntPtr.Zero)
            return Screen.FromHandle(foreground);
        return Screen.PrimaryScreen ?? Screen.AllScreens[0];
    }

    public void Dispose()
    {
        _current?.Dispose();
        _current = null;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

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

    /// <summary>The borderless, transparent, non-activating circle window itself.</summary>
    private sealed class FlashForm : Form
    {
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TRANSPARENT = 0x00000020;   // clicks fall through
        private const int WS_EX_TOOLWINDOW = 0x00000080;    // stays out of Alt+Tab
        private const int WS_EX_NOACTIVATE = 0x08000000;    // never steals focus

        private const double PeakOpacity = 0.9;
        private const int StepMs = 40;
        private const int HoldMs = 4300;   // fully visible, then...
        private const int FadeMs = 700;    // ...fades to nothing

        private readonly System.Windows.Forms.Timer _timer;
        private int _elapsed;
        private TrayColor _color = TrayColor.Green;

        /// <summary>The tray state the circle matches.</summary>
        public TrayColor State => _color;

        public FlashForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            BackColor = TrayIconRenderer.FillFor(_color);
            Opacity = PeakOpacity;

            _timer = new System.Windows.Forms.Timer { Interval = StepMs };
            _timer.Tick += (_, _) => OnStep();
        }

        /// <summary>Positions the circle and (re)starts its show-then-fade cycle.</summary>
        /// <param name="bounds">Where to put it</param>
        /// <param name="color">The tray state to match</param>
        public void Restart(Rectangle bounds, TrayColor color)
        {
            _color = color;
            BackColor = TrayIconRenderer.FillFor(color);
            Invalidate();

            Bounds = bounds;
            _elapsed = 0;
            Opacity = PeakOpacity;

            if (!Visible)
                Show();

            _timer.Stop();
            _timer.Start();
        }

        private void OnStep()
        {
            _elapsed += StepMs;

            if (_elapsed >= HoldMs + FadeMs)
            {
                _timer.Stop();
                Close();
                return;
            }

            if (_elapsed > HoldMs)
            {
                double fadeProgress = (_elapsed - HoldMs) / (double)FadeMs;
                Opacity = PeakOpacity * (1 - fadeProgress);
            }
        }

        // Show without stealing focus from whatever the user is looking at.
        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            // Restart already sized it for the monitor it's moving to, so WinForms mustn't
            // scale it again.
            e.Cancel = true;
            base.OnDpiChanged(e);
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);

            // Clip the window to a circle so its corners don't paint as a coloured square. The
            // size changes when the flash restarts on a monitor with different scaling.
            using var path = new GraphicsPath();
            path.AddEllipse(0, 0, ClientSize.Width, ClientSize.Height);
            Region = new Region(path);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var rect = new Rectangle(3, 3, ClientSize.Width - 6, ClientSize.Height - 6);

            using var fill = new SolidBrush(TrayIconRenderer.FillFor(_color));
            g.FillEllipse(fill, rect);

            using var ring = new Pen(Color.FromArgb(90, 0, 0, 0), 3f);
            g.DrawEllipse(ring, rect);

            using var gloss = new SolidBrush(Color.FromArgb(80, 255, 255, 255));
            g.FillEllipse(gloss, rect.Width / 4, rect.Height / 6, rect.Width / 3, rect.Height / 5);

            if (_color == TrayColor.Red) TrayIconRenderer.DrawBlockedMark(g, rect);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _timer.Dispose();
            base.Dispose(disposing);
        }
    }
}
