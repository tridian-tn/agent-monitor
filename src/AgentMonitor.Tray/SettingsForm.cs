namespace AgentMonitor.Tray;

/// <summary>The tickboxes in the Settings window, as they were when it opened or as you left them.</summary>
internal sealed record SettingsChoices(
    bool StartWithWindows,
    bool NotifyOnReady,
    bool FlashOnReady,
    bool ShowBlocked,
    bool CheckForUpdates);

/// <summary>
/// A modal Settings window with a tickbox for each setting. Nothing changes until you
/// press OK, and then the caller applies whatever <see cref="Choices"/> says.
/// </summary>
internal sealed class SettingsForm : Form
{
    private readonly CheckBox _startWithWindows = Tickbox(Strings.SettingStartWithWindows);
    private readonly CheckBox _notifyOnReady = Tickbox(Strings.SettingNotifyWhenReady);
    private readonly CheckBox _flashOnReady = Tickbox(Strings.SettingFlashWhenReady);
    private readonly CheckBox _showBlocked = Tickbox(Strings.SettingShowBlocked);
    private readonly CheckBox _checkForUpdates = Tickbox(Strings.SettingCheckForUpdates);

    /// <summary>Creates the window with its tickboxes set as they are now.</summary>
    /// <param name="current">The settings in effect</param>
    public SettingsForm(SettingsChoices current)
    {
        SuspendLayout();

        // Sizes below are for 100% scaling, and WinForms scales them for the monitor the
        // window's on, including when it's dragged to another one.
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;

        Text = Strings.SettingsTitle;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);

        _startWithWindows.Checked = current.StartWithWindows;
        _notifyOnReady.Checked = current.NotifyOnReady;
        _flashOnReady.Checked = current.FlashOnReady;
        _showBlocked.Checked = current.ShowBlocked;
        _checkForUpdates.Checked = current.CheckForUpdates;

        var ok = DialogButton(Strings.SettingsOk, DialogResult.OK);
        var cancel = DialogButton(Strings.SettingsCancel, DialogResult.Cancel);

        // Right to left, so Cancel goes on the far right with OK next to it.
        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0, 12, 0, 0),
        };
        buttons.Controls.AddRange(new Control[] { cancel, ok });

        var layout = new TableLayoutPanel
        {
            ColumnCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
        };
        layout.Controls.AddRange(new Control[]
        {
            _startWithWindows,
            _notifyOnReady,
            _flashOnReady,
            _showBlocked,
            _checkForUpdates,
            buttons,
        });

        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = cancel;

        ResumeLayout(performLayout: true);
    }

    /// <summary>The tickboxes as they are now, which after OK is what to apply.</summary>
    public SettingsChoices Choices => new(
        _startWithWindows.Checked,
        _notifyOnReady.Checked,
        _flashOnReady.Checked,
        _showBlocked.Checked,
        _checkForUpdates.Checked);

    private static CheckBox Tickbox(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Margin = new Padding(3, 3, 3, 6),
    };

    private static Button DialogButton(string text, DialogResult result) => new()
    {
        Text = text,
        DialogResult = result,
        AutoSize = true,
        MinimumSize = new Size(84, 28),
    };
}
