using System.Reflection;

namespace AgentMonitor.Tray;

/// <summary>A small modal About dialog showing the product name and build version.</summary>
internal sealed class AboutForm : Form
{
    private readonly Font _titleFont;

    public AboutForm()
    {
        SuspendLayout();

        // Sizes below are for 100% scaling, and WinForms scales them for the monitor the
        // window's on, including when it's dragged to another one.
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;

        Text = Strings.AboutTitle;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16, 16, 16, 12);

        _titleFont = new Font(Font.FontFamily, 13f, FontStyle.Bold);

        var title = new Label
        {
            Text = Strings.AppName,
            Font = _titleFont,
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 8),
        };

        var version = new Label
        {
            Text = string.Format(Strings.AboutVersion, GetVersion()),
            AutoSize = true,
            Margin = new Padding(2, 0, 0, 12),
        };

        // Wraps at this width rather than stretching the box.
        var description = new Label
        {
            Text = Strings.AboutDescription,
            AutoSize = true,
            MaximumSize = new Size(344, 0),
            Margin = new Padding(2, 0, 0, 16),
        };

        var ok = new Button
        {
            Text = Strings.AboutOk,
            DialogResult = DialogResult.OK,
            AutoSize = true,
            MinimumSize = new Size(84, 28),
            Anchor = AnchorStyles.Right,
            Margin = Padding.Empty,
        };

        var layout = new TableLayoutPanel
        {
            ColumnCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
            // Keeps the box from shrinking to fit a short description.
            MinimumSize = new Size(344, 0),
        };
        layout.Controls.AddRange(new Control[] { title, version, description, ok });

        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = ok;

        ResumeLayout(performLayout: true);
    }

    internal static string GetVersion()
    {
        var assembly = Assembly.GetEntryAssembly();
        return assembly?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly?.GetName().Version?.ToString()
            ?? Strings.VersionUnknown;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) _titleFont.Dispose();
    }
}
