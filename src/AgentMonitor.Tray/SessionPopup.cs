using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using AgentMonitor.Core.Sessions;
using AgentMonitor.Core.Status;
using Microsoft.Win32;

namespace AgentMonitor.Tray;

/// <summary>A session for the popup to list, with what the tray knows about it.</summary>
/// <param name="Session">The session</param>
/// <param name="NeedsYou">True if it's ready or blocked and you haven't looked yet</param>
/// <param name="State">Its state in words, such as "working"</param>
internal sealed record PopupRow(AgentSession Session, bool NeedsYou, string State);

/// <summary>
/// The list of sessions that pops up above the tray icon when you left-click it, styled
/// like the flyouts Windows opens from the taskbar. Clicking a session opens it. The popup
/// goes away when you click somewhere else, press Esc, or leave the mouse off it for a
/// couple of seconds.
/// </summary>
internal sealed class SessionPopup : Form
{
    // Sizes at 100% scaling. Everything's drawn by hand, so it's scaled by hand too.
    private const int PopupWidth = 340;
    private const int Gap = 12;
    private const int Inset = 6;
    private const int HeaderHeight = 56;
    private const int RowHeight = 50;
    private const int MessageHeight = 44;
    private const int DotSize = 12;
    private const int DotCentre = 24;
    private const int TextLeft = 44;
    private const int TextRight = 18;
    private const int Corner = 6;

    private static readonly TimeSpan AwayDelay = TimeSpan.FromSeconds(2);

    // Longer until the mouse has been over the list, since you might be reading it from the icon.
    private static readonly TimeSpan UnvisitedDelay = TimeSpan.FromSeconds(6);

    private const TextFormatFlags MeasureFlags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
    // TextRenderer ignores the Graphics clip without being told, which would let a row that's
    // scrolled partly out of the list draw its text over the header.
    private const TextFormatFlags LineFlags = MeasureFlags | TextFormatFlags.EndEllipsis | TextFormatFlags.PreserveGraphicsClipping;

    private readonly Action<AgentSession> _open;
    private readonly Palette _palette = Palette.ForTaskbar();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 100 };

    private Point _anchor;
    private int _dpi = 96;
    private Fonts? _fonts;

    private string _summary = "";
    private string? _message;
    private IReadOnlyList<PopupRow> _rows = [];
    private int _highlight = -1;
    private int _scroll;
    private int _visibleRows;

    // True once the arrow keys have moved the highlight, until the mouse moves again.
    private bool _usingKeys;
    private Point _lastMouse;

    private bool _visited;
    private DateTime? _awaySince;

    /// <summary>Sets up the popup, which stays hidden until <see cref="ShowAt"/>.</summary>
    /// <param name="open">Opens a session you clicked</param>
    public SessionPopup(Action<AgentSession> open)
    {
        _open = open;

        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        BackColor = _palette.Back;
        Text = Strings.AppName;

        _timer.Tick += (_, _) => OnTick();
    }

    /// <summary>Shows the popup next to the tray icon and gives it the focus.</summary>
    /// <param name="anchor">Where you clicked the icon</param>
    /// <param name="summary">The line under the heading, such as how many sessions there are</param>
    /// <param name="message">What to show instead of the list, if there's nothing in it</param>
    /// <param name="rows">The sessions, in the order to list them</param>
    public void ShowAt(Point anchor, string summary, string? message, IReadOnlyList<PopupRow> rows)
    {
        _anchor = anchor;
        _dpi = MonitorDpi.At(anchor);
        SetContent(summary, message, rows);

        Show();
        Activate();

        // Windows lets the app you just clicked take the focus, but it doesn't always pass that
        // on to a window that's only now appearing.
        SessionWindow.Focus(Handle);
        _timer.Start();
    }

    /// <summary>
    /// Updates what's listed. The highlight stays on the row under the mouse, or on the same
    /// session if the arrow keys put it there. The popup grows or shrinks from its bottom edge,
    /// so it stays next to the icon.
    /// </summary>
    /// <param name="summary">The line under the heading</param>
    /// <param name="message">What to show instead of the list, if there's nothing in it</param>
    /// <param name="rows">The sessions, in the order to list them</param>
    public void SetContent(string summary, string? message, IReadOnlyList<PopupRow> rows)
    {
        var highlighted = _highlight >= 0 && _highlight < _rows.Count ? Key(_rows[_highlight].Session) : null;

        _summary = summary;
        _message = message;
        _rows = rows;
        _highlight = highlighted is null ? -1 : IndexOf(highlighted);

        Relayout();

        if (_usingKeys)
        {
            // The session may have moved out of sight, and Enter would open it unseen.
            if (_highlight >= 0) ScrollIntoView(_highlight);
        }
        else if (IsHandleCreated)
        {
            // The rows may have moved under a mouse that hasn't.
            _highlight = Bounds.Contains(Cursor.Position) ? HitTest(PointToClient(Cursor.Position)) : -1;
        }
    }

    private int IndexOf(string key)
    {
        for (int i = 0; i < _rows.Count; i++)
        {
            if (Key(_rows[i].Session) == key) return i;
        }
        return -1;
    }

    private static string Key(AgentSession s) => $"{s.ProviderId}/{s.SessionId}";

    private int S(int value) => MonitorDpi.Scale(value, _dpi);

    private void Relayout()
    {
        if (_fonts?.Dpi != _dpi)
        {
            _fonts?.Dispose();
            _fonts = new Fonts(_dpi);
        }

        var workingArea = Screen.FromPoint(_anchor).WorkingArea;

        // Up to two thirds of the screen's height, and then the list scrolls.
        int roomForRows = (workingArea.Height * 2 / 3 - S(HeaderHeight) - 2 * S(Inset)) / S(RowHeight);
        _visibleRows = Math.Min(_rows.Count, Math.Max(3, roomForRows));

        int listHeight = _rows.Count > 0 ? _visibleRows * S(RowHeight) : S(MessageHeight);
        var size = new Size(S(PopupWidth), S(HeaderHeight) + listHeight + 2 * S(Inset));

        _scroll = Math.Clamp(_scroll, 0, MaxScroll);
        Bounds = SessionPopupLayout.Place(_anchor, size, workingArea, S(Gap));
        Invalidate();
    }

    private int MaxScroll => Math.Max(0, (_rows.Count - _visibleRows) * S(RowHeight));

    private Rectangle ListArea => new(0, S(HeaderHeight) + S(Inset), ClientSize.Width, _visibleRows * S(RowHeight));

    private Rectangle RowBounds(int index)
    {
        var list = ListArea;
        return new Rectangle(S(Inset), list.Top + index * S(RowHeight) - _scroll, list.Width - 2 * S(Inset), S(RowHeight));
    }

    private int HitTest(Point point)
    {
        if (!ListArea.Contains(point)) return -1;

        int index = (point.Y - ListArea.Top + _scroll) / S(RowHeight);
        return index < _rows.Count ? index : -1;
    }

    private void OnTick()
    {
        if (Bounds.Contains(Cursor.Position))
        {
            _visited = true;
            _awaySince = null;
        }
        else
        {
            _awaySince ??= DateTime.UtcNow;
            if (DateTime.UtcNow - _awaySince >= (_visited ? AwayDelay : UnvisitedDelay))
            {
                Close();
                return;
            }
        }

        // The dot of a working session pulses.
        if (_rows.Any(r => r.Session.Status == SessionStatus.Working)) Invalidate(ListArea);
    }

    private void Choose(int index)
    {
        if (index < 0 || index >= _rows.Count || !SessionWindow.CanOpen(_rows[index].Session)) return;

        // Opened while the popup still has the focus, since Windows only lets the app in front
        // bring another window forward.
        _open(_rows[index].Session);
        Close();
    }

    private void SetHighlight(int index)
    {
        if (index == _highlight) return;

        _highlight = index;
        Invalidate();

        // Tells a screen reader which session is highlighted now.
        if (index >= 0 && IsHandleCreated)
        {
            AccessibilityNotifyClients(AccessibleEvents.Focus, index);
            AccessibilityNotifyClients(AccessibleEvents.Selection, index);
        }
    }

    private void MoveHighlight(int step)
    {
        if (_rows.Count == 0) return;

        _usingKeys = true;
        int index = _highlight < 0 ? (step > 0 ? -1 : _rows.Count) : _highlight;
        for (int i = index + step; i >= 0 && i < _rows.Count; i += step)
        {
            if (!SessionWindow.CanOpen(_rows[i].Session)) continue;

            SetHighlight(i);
            ScrollIntoView(i);
            return;
        }
    }

    private void ScrollIntoView(int index)
    {
        int top = index * S(RowHeight);
        int bottom = top + S(RowHeight);
        int height = _visibleRows * S(RowHeight);

        if (top < _scroll) _scroll = top;
        else if (bottom > _scroll + height) _scroll = bottom - height;
        Invalidate();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // Someone using the keys is still using the popup, wherever the mouse is.
        _awaySince = null;

        switch (keyData)
        {
            case Keys.Escape:
                Close();
                return true;
            case Keys.Down:
                MoveHighlight(1);
                return true;
            case Keys.Up:
                MoveHighlight(-1);
                return true;
            case Keys.Enter:
            case Keys.Space:
                Choose(_highlight);
                return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        // Windows also says the mouse moved when the popup resizes under it, which shouldn't
        // take the highlight away from the arrow keys.
        if (Cursor.Position != _lastMouse)
        {
            _lastMouse = Cursor.Position;
            _usingKeys = false;
        }
        if (!_usingKeys) SetHighlight(HitTest(e.Location));
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        SetHighlight(-1);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left) Choose(HitTest(e.Location));
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);

        _scroll = Math.Clamp(_scroll - e.Delta * S(RowHeight) / 120, 0, MaxScroll);
        _usingKeys = false;
        SetHighlight(HitTest(e.Location));
        Invalidate();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        Close();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        // It sizes itself for the monitor it's on, so WinForms mustn't scale it again.
        e.Cancel = true;
        base.OnDpiChanged(e);

        _dpi = e.DeviceDpiNew;
        Relayout();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= CS_DROPSHADOW;
            cp.ExStyle |= WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);

        // Windows 11 rounds the corners and draws a thin border. Earlier versions don't know
        // these settings and leave the window square, which is fine.
        int round = DWMWCP_ROUND;
        DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        int dark = _palette.Dark ? 1 : 0;
        DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var fonts = _fonts!;
        int width = ClientSize.Width;

        g.Clear(_palette.Back);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var heading = new Rectangle(S(16), S(12), width - S(32), fonts.Heading.Height);
        TextRenderer.DrawText(g, Strings.AppName, fonts.Heading, heading, _palette.Text, _palette.Back, LineFlags);
        var summary = new Rectangle(S(16), heading.Bottom + S(2), width - S(32), fonts.Small.Height);
        TextRenderer.DrawText(g, _summary, fonts.Small, summary, _palette.SubtleText, _palette.Back, LineFlags);

        using (var line = new Pen(_palette.Line, 1))
        {
            int y = S(HeaderHeight) - 1;
            g.DrawLine(line, S(12), y, width - S(12), y);
        }

        var list = ListArea;
        if (_rows.Count == 0)
        {
            var message = new Rectangle(S(16), list.Top, width - S(32), S(MessageHeight));
            TextRenderer.DrawText(g, _message ?? "", fonts.Body, message, _palette.SubtleText, _palette.Back,
                LineFlags | TextFormatFlags.VerticalCenter);
            return;
        }

        g.SetClip(list);
        var now = DateTimeOffset.UtcNow;
        for (int i = 0; i < _rows.Count; i++)
        {
            var bounds = RowBounds(i);
            if (bounds.Bottom > list.Top && bounds.Top < list.Bottom) PaintRow(g, fonts, _rows[i], bounds, i == _highlight, now);
        }
        g.ResetClip();

        if (MaxScroll > 0) PaintScrollThumb(g, list);
    }

    private void PaintRow(Graphics g, Fonts fonts, PopupRow row, Rectangle bounds, bool highlighted, DateTimeOffset now)
    {
        var session = row.Session;
        bool canOpen = SessionWindow.CanOpen(session);
        var back = _palette.Back;

        if (highlighted && canOpen)
        {
            back = _palette.Highlight;
            using var path = RoundedRectangle(bounds, S(Corner));
            using var brush = new SolidBrush(back);
            g.FillPath(brush, path);
        }

        PaintDot(g, row, new Point(S(DotCentre), bounds.Top + bounds.Height / 2));

        int left = S(TextLeft);
        int right = ClientSize.Width - S(TextRight);
        int titleTop = bounds.Top + (bounds.Height - fonts.Title.Height - fonts.Small.Height - S(2)) / 2;

        var age = session.LastActivity is { } last ? SessionPopupLayout.FormatAge(now - last) : "";
        // Measured without the ellipsis, which would trim the text to fit no space at all.
        int ageWidth = age.Length == 0 ? 0 : TextRenderer.MeasureText(g, age, fonts.Small, Size.Empty, MeasureFlags).Width;
        if (ageWidth > 0)
        {
            var ageBounds = new Rectangle(right - ageWidth, titleTop + (fonts.Title.Height - fonts.Small.Height) / 2, ageWidth, fonts.Small.Height);
            TextRenderer.DrawText(g, age, fonts.Small, ageBounds, _palette.SubtleText, back, LineFlags);
        }

        var title = new Rectangle(left, titleTop, right - left - (ageWidth > 0 ? ageWidth + S(8) : 0), fonts.Title.Height);
        TextRenderer.DrawText(g, session.Title, fonts.Title, title, canOpen ? _palette.Text : _palette.SubtleText, back, LineFlags);

        var stateBounds = new Rectangle(left, title.Bottom + S(2), right - left, fonts.Small.Height);
        TextRenderer.DrawText(g, StateLine(row), fonts.Small, stateBounds, _palette.SubtleText, back, LineFlags);
    }

    /// <summary>Puts together the line under a session's name.</summary>
    /// <param name="row">The session</param>
    /// <returns>Its state, then its detail and origin if it has them, such as "working · cli"</returns>
    private static string StateLine(PopupRow row)
    {
        var state = row.State;
        if (!string.IsNullOrEmpty(row.Session.Detail)) state = string.Format(Strings.PopupStateDetail, state, row.Session.Detail);
        if (!string.IsNullOrEmpty(row.Session.Origin)) state = string.Format(Strings.PopupStateDetail, state, row.Session.Origin);
        return state;
    }

    /// <summary>
    /// Draws the session's dot in the tray icon's colours. A session you've already looked
    /// at gets a paler dot than one you haven't, and a working one pulses.
    /// </summary>
    /// <param name="g">Where to draw it</param>
    /// <param name="row">The session</param>
    /// <param name="centre">The middle of the dot</param>
    private void PaintDot(Graphics g, PopupRow row, Point centre)
    {
        float size = S(DotSize);
        var circle = new RectangleF(centre.X - size / 2, centre.Y - size / 2, size, size);

        var (color, filled) = row.Session.Status switch
        {
            SessionStatus.Blocked => (TrayColor.Red, true),
            _ when row.NeedsYou => (TrayColor.Green, true),
            SessionStatus.AwaitingInput => (TrayColor.Green, true),
            SessionStatus.Working => (TrayColor.Amber, true),
            SessionStatus.Idle => (TrayColor.Grey, true),
            SessionStatus.Error => (TrayColor.Red, false),
            _ => (TrayColor.Grey, false),
        };

        int alpha = 255;
        if (row.Session.Status is SessionStatus.Blocked or SessionStatus.AwaitingInput && !row.NeedsYou) alpha = 130;
        if (row.Session.Status == SessionStatus.Working)
        {
            double phase = Environment.TickCount64 % 1600 / 1600.0 * 2 * Math.PI;
            alpha = (int)(170 + 85 * Math.Cos(phase));
        }

        var fill = Color.FromArgb(alpha, TrayIconRenderer.FillFor(color));
        if (filled)
        {
            using var brush = new SolidBrush(fill);
            g.FillEllipse(brush, circle);
        }
        else
        {
            using var pen = new Pen(fill, Math.Max(1.5f, size / 6));
            circle.Inflate(-pen.Width / 2, -pen.Width / 2);
            g.DrawEllipse(pen, circle);
        }

        if (row.Session.Status == SessionStatus.Blocked) TrayIconRenderer.DrawBlockedMark(g, circle);
    }

    private void PaintScrollThumb(Graphics g, Rectangle list)
    {
        int total = _rows.Count * S(RowHeight);
        int height = Math.Max(S(24), list.Height * list.Height / total);
        int top = list.Top + (list.Height - height) * _scroll / MaxScroll;

        var thumb = new Rectangle(ClientSize.Width - S(6), top, S(3), height);
        using var path = RoundedRectangle(thumb, thumb.Width / 2);
        using var brush = new SolidBrush(Color.FromArgb(110, _palette.SubtleText));
        g.FillPath(brush, path);
    }

    private static GraphicsPath RoundedRectangle(Rectangle bounds, int radius)
    {
        int d = Math.Max(1, radius * 2);
        var path = new GraphicsPath();
        path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new ListAccessibleObject(this);

    protected override void WndProc(ref Message m)
    {
        // WinForms' own UI Automation provider only finds child controls, and the rows aren't
        // controls. Without it, UI Automation reads the rows from the accessible object below.
        if (m.Msg == WM_GETOBJECT && (int)(long)m.LParam == UiaRootObjectId)
        {
            m.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref m);
    }

    /// <summary>
    /// Describes the popup to screen readers as a list of sessions, since the rows are only
    /// painted and there are no controls for them to find.
    /// </summary>
    private sealed class ListAccessibleObject : ControlAccessibleObject
    {
        private readonly SessionPopup _popup;
        private IReadOnlyList<PopupRow>? _rowsSeen;
        private RowAccessibleObject[] _children = [];

        public ListAccessibleObject(SessionPopup popup) : base(popup) => _popup = popup;

        public override AccessibleRole Role => AccessibleRole.List;

        public override string Name => Strings.AppName;

        public override string? Description => _popup._message ?? _popup._summary;

        public override int GetChildCount() => Children.Length;

        public override AccessibleObject? GetChild(int index) => index >= 0 && index < Children.Length ? Children[index] : null;

        public override AccessibleObject? GetFocused() => GetChild(_popup._highlight) ?? this;

        public override AccessibleObject? GetSelected() => GetChild(_popup._highlight);

        // The same object for each row until the rows change, so a screen reader can tell
        // it's the one it saw before.
        private RowAccessibleObject[] Children
        {
            get
            {
                if (!ReferenceEquals(_rowsSeen, _popup._rows))
                {
                    _rowsSeen = _popup._rows;
                    _children = Enumerable.Range(0, _rowsSeen.Count).Select(i => new RowAccessibleObject(_popup, this, i)).ToArray();
                }
                return _children;
            }
        }
    }

    /// <summary>One session in the list, as a screen reader sees it.</summary>
    private sealed class RowAccessibleObject(SessionPopup popup, AccessibleObject parent, int index) : AccessibleObject
    {
        private PopupRow? Row => index < popup._rows.Count ? popup._rows[index] : null;

        public override AccessibleObject Parent => parent;

        public override AccessibleRole Role => AccessibleRole.ListItem;

        // With the state in the name, as UI Automation doesn't pass on the description.
        public override string? Name => Row is { } row ? string.Format(Strings.PopupAccessibleRow, row.Session.Title, StateLine(row)) : null;

        public override string? Description => Row is { } row ? StateLine(row) : null;

        public override string DefaultAction => Strings.PopupOpenAction;

        public override Rectangle Bounds => popup.RectangleToScreen(Rectangle.Intersect(popup.RowBounds(index), popup.ListArea));

        public override AccessibleStates State
        {
            get
            {
                var state = AccessibleStates.Selectable | AccessibleStates.Focusable;
                if (index == popup._highlight) state |= AccessibleStates.Selected | AccessibleStates.Focused;
                if (Row is not { } row || !SessionWindow.CanOpen(row.Session)) state |= AccessibleStates.Unavailable;
                if (!popup.RowBounds(index).IntersectsWith(popup.ListArea)) state |= AccessibleStates.Offscreen;
                return state;
            }
        }

        public override void DoDefaultAction() => popup.Choose(index);

        public override void Select(AccessibleSelection flags)
        {
            if ((flags & (AccessibleSelection.TakeFocus | AccessibleSelection.TakeSelection)) == 0) return;

            popup._usingKeys = true;
            popup.SetHighlight(index);
            popup.ScrollIntoView(index);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _fonts?.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>
    /// The popup's fonts, sized in pixels for one monitor. Sizes in points would follow the
    /// DPI the app started with, not the monitor the popup's on.
    /// </summary>
    private sealed class Fonts : IDisposable
    {
        public Fonts(int dpi)
        {
            Dpi = dpi;
            Heading = Create("Segoe UI Semibold", 15, dpi);
            Title = Create("Segoe UI Semibold", 14, dpi);
            Body = Create("Segoe UI", 14, dpi);
            Small = Create("Segoe UI", 12, dpi);
        }

        public int Dpi { get; }
        public Font Heading { get; }
        public Font Title { get; }
        public Font Body { get; }
        public Font Small { get; }

        private static Font Create(string family, float pixels, int dpi) => new(family, pixels * dpi / 96f, GraphicsUnit.Pixel);

        public void Dispose()
        {
            Heading.Dispose();
            Title.Dispose();
            Body.Dispose();
            Small.Dispose();
        }
    }

    /// <summary>The popup's colours, matching the taskbar's light or dark theme.</summary>
    private sealed record Palette(bool Dark, Color Back, Color Highlight, Color Text, Color SubtleText, Color Line)
    {
        public static Palette ForTaskbar() => TaskbarIsLight()
            ? new(false, Color.FromArgb(249, 249, 249), Color.FromArgb(234, 234, 234), Color.FromArgb(26, 26, 26), Color.FromArgb(96, 96, 96), Color.FromArgb(229, 229, 229))
            : new(true, Color.FromArgb(43, 43, 43), Color.FromArgb(58, 58, 58), Color.FromArgb(255, 255, 255), Color.FromArgb(171, 171, 171), Color.FromArgb(64, 64, 64));

        /// <summary>
        /// Finds out whether the taskbar is light, which follows the Windows mode rather than
        /// the one apps use. The two can differ.
        /// </summary>
        /// <returns>True for light, which is also the answer if Windows won't say</returns>
        private static bool TaskbarIsLight()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return key?.GetValue("SystemUsesLightTheme") is not int value || value != 0;
            }
            catch
            {
                return true;
            }
        }
    }

    private const int CS_DROPSHADOW = 0x00020000;
    private const int WM_GETOBJECT = 0x003D;
    private const int UiaRootObjectId = -25;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
