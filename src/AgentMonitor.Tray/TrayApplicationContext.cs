using System.Diagnostics;
using AgentMonitor.Core.Diagnostics;
using AgentMonitor.Core.Sessions;
using AgentMonitor.Core.Status;
using AgentMonitor.Providers.ClaudeCode;
using AgentMonitor.Providers.Codex;

namespace AgentMonitor.Tray;

/// <summary>
/// Owns the tray icon and the polling loop. Providers are injected as a list, so
/// adding a new LLM tool is just adding another <see cref="ISessionProvider"/>.
/// The colour comes from <see cref="AttentionTracker"/>: red when a session is blocked
/// and you haven't looked yet, and green when one recently finished and you haven't.
/// </summary>
internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly NotifyIcon _notifyIcon;
    private readonly TrayIconRenderer _renderer = new();
    private readonly StatusAggregator _aggregator;
    private readonly AttentionTracker _tracker = new();
    private readonly System.Windows.Forms.Timer _timer;
    private readonly BackgroundPoller<PollResult> _poller;

    private readonly HookInstaller _hooks = new();
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly ReadyFlashOverlay _flash = new();

    private AggregateStatus? _lastStatus;
    private TrayColor _lastColor = TrayColor.Grey;
    private HashSet<string> _lastNeedsYou = new();
    private readonly NotifiedSessions _notified = new();

    // A day between checks once one has worked, and an hour after one fails, since the
    // network might not have been up yet when the app started with Windows.
    private static readonly TimeSpan UpdateCheckGap = TimeSpan.FromDays(1);
    private static readonly TimeSpan UpdateRetryGap = TimeSpan.FromHours(1);

    private readonly HttpClient _http = UpdateChecker.CreateClient();
    private readonly UpdateChecker _updates;
    private readonly System.Windows.Forms.Timer _updateTimer;
    private DateTimeOffset _nextUpdateCheck = DateTimeOffset.MinValue;
    private bool _isCheckingForUpdate;

    // About six hours of hourly retries. Fewer could just be a laptop that's offline for a bit.
    private const int UpdateFailuresBeforeLogging = 6;
    private int _updateFailures;
    private Release? _newRelease;

    private SettingsForm? _settingsForm;

    private SessionPopup? _popup;
    private long _popupClosedAt;

    // Clicking the icon while the popup's open takes the focus away from it, which closes it
    // before the click arrives. A click this soon after that shouldn't open it again.
    private const int ReopenGapMs = 300;

    private sealed record PollResult(
        AggregateStatus Status,
        TrayColor Color,
        IReadOnlyList<AgentSession> NeedsYou,
        IReadOnlyList<AgentSession> NewlyReady);

    public TrayApplicationContext()
    {
        var claude = new ClaudeCodeProvider();
        _ = Task.Run(claude.DeleteOldHookMarkers);

        var providers = new ISessionProvider[]
        {
            claude,
            new CodexProvider(),
        };
        _aggregator = new StatusAggregator(providers) { SeparateBlocked = _settings.ShowBlocked };

        _notifyIcon = new NotifyIcon
        {
            Icon = _renderer.Get(TrayColor.Grey),
            Visible = true,
            Text = Strings.AppName,
            ContextMenuStrip = new ContextMenuStrip(),
        };
        _notifyIcon.ContextMenuStrip!.Opening += (_, e) =>
        {
            RebuildMenu();
            e.Cancel = false; // it starts out true if the menu was empty
        };
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) TogglePopup();
        };
        _notifyIcon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ReopenAfterDoubleClick();
        };
        _notifyIcon.BalloonTipClicked += (_, _) => OpenNotified();

        // Results come back to this thread through the synchronisation context, which the
        // menu above will have set up.
        _poller = new BackgroundPoller<PollResult>(Poll, Apply);

        _timer = new System.Windows.Forms.Timer { Interval = 1000 };
        _timer.Tick += (_, _) => _ = _poller.TickAsync();
        _timer.Start();

        _updates = new UpdateChecker(_http);
        // Ticks every minute, so a check is never more than a minute late. The check itself works
        // out whether it's time, from the clock, which also copes with the PC having been asleep.
        _updateTimer = new System.Windows.Forms.Timer { Interval = (int)TimeSpan.FromMinutes(1).TotalMilliseconds };
        _updateTimer.Tick += (_, _) => _ = CheckForUpdateAsync();
        _updateTimer.Start();

        Refresh();
        _ = CheckForUpdateAsync();
    }

    private void Refresh() => _ = _poller.RefreshAsync();

    /// <summary>Reads everything that can be slow. Runs in the background.</summary>
    private PollResult Poll()
    {
        var status = _aggregator.Compute();
        var (color, needsYou) = _tracker.Evaluate(
            status.Sessions,
            DateTimeOffset.UtcNow,
            ForegroundWindow.GetForegroundPid,
            ForegroundWindow.BuildParentMap,
            status.SeparatesBlocked);

        return new PollResult(status, color, needsYou, _tracker.NewlyReady);
    }

    private void Apply(PollResult result)
    {
        _lastStatus = result.Status;
        _lastColor = result.Color;
        _lastNeedsYou = result.NeedsYou.Select(SessionKey).ToHashSet();

        _notifyIcon.Icon = _renderer.Get(result.Color);
        _notifyIcon.Text = Truncate(string.Format(Strings.TrayTooltip, DescribeColor(result.Color), result.Status.Summary), 63);

        if (_popup is not null) FillPopup(_popup, show: false);

        if (_settings.FlashOnReady && result.NewlyReady.Count > 0) _flash.Flash(FlashColor(result.NewlyReady));
        if (_settings.NotifyOnReady) Notify(result.NewlyReady);
    }

    private static TrayColor FlashColor(IReadOnlyList<AgentSession> newlyReady)
        => newlyReady.Any(s => s.Status == SessionStatus.Blocked) ? TrayColor.Red : TrayColor.Green;

    private void Notify(IReadOnlyList<AgentSession> newlyReady)
    {
        foreach (var session in newlyReady)
        {
            bool blocked = session.Status == SessionStatus.Blocked;
            var title = string.Format(blocked ? Strings.NotifyTitleBlocked : Strings.NotifyTitle, session.Title);
            var detail = string.IsNullOrEmpty(session.Detail)
                ? blocked ? Strings.NotifyNoDetailBlocked : Strings.NotifyNoDetail
                : session.Detail;

            _notified.Add(session, DateTimeOffset.UtcNow);
            _notifyIcon.ShowBalloonTip(3000, title, detail, blocked ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }
    }

    /// <summary>
    /// Opens the session or new version whose notification was clicked. If it could have been
    /// one of several sessions, the list of sessions opens so you can choose, and if it could
    /// have been the new version too, the menu opens instead, as only the menu has that.
    /// </summary>
    private void OpenNotified()
    {
        var now = DateTimeOffset.UtcNow;
        var sessions = _notified.FindClicked(now);
        var release = _notified.FindClickedRelease(now);

        if (release is not null && sessions.Count == 0)
        {
            OpenReleasePage(release);
        }
        else if (release is null && sessions.Count == 1)
        {
            OpenSession(sessions[0]);
        }
        else if (release is not null)
        {
            // Without the focus, the menu wouldn't close when you click somewhere else.
            var menu = _notifyIcon.ContextMenuStrip!;
            SessionWindow.Focus(menu.Handle);
            menu.Show(Cursor.Position);
        }
        else if (sessions.Count > 0)
        {
            ShowPopup();
        }
    }

    /// <summary>Shows the list of sessions above the tray icon, or closes it if it's showing.</summary>
    private void TogglePopup()
    {
        if (_popup is not null)
        {
            _popup.Close();
            return;
        }

        if (Environment.TickCount64 - _popupClosedAt >= ReopenGapMs) ShowPopup();
    }

    /// <summary>
    /// Opens the list again after a double-click. The second click's press takes the focus
    /// from the list the first click opened, which closes it, and WinForms doesn't raise a
    /// click when the button comes up after a double-click.
    /// </summary>
    private void ReopenAfterDoubleClick()
    {
        // Posted, so the list has closed by the time it runs: losing the focus is sent
        // straight to this thread, and goes ahead of anything posted.
        SynchronizationContext.Current?.Post(_ =>
        {
            if (_popup is null) ShowPopup();
        }, null);
    }

    private void ShowPopup()
    {
        if (_popup is not null)
        {
            _popup.Activate();
            return;
        }

        _popup = new SessionPopup(OpenSession);
        _popup.FormClosed += (_, _) =>
        {
            _popup = null;
            _popupClosedAt = Environment.TickCount64;
        };
        FillPopup(_popup, show: true);
    }

    /// <summary>Gives the popup the latest sessions, showing it first if it isn't already.</summary>
    /// <param name="popup">The popup</param>
    /// <param name="show">True to show it next to the mouse, which is on the tray icon</param>
    private void FillPopup(SessionPopup popup, bool show)
    {
        string summary = _lastStatus?.Summary ?? "";
        string? message = _lastStatus is null ? Strings.MenuChecking
            : _lastStatus.Sessions.Count == 0 ? Strings.MenuNoSessions
            : null;
        var rows = _lastStatus is null
            ? []
            : InDisplayOrder(_lastStatus.Sessions)
                .Select(s => new PopupRow(s, NeedsYou(s), DescribeState(s)))
                .ToList();

        if (show) popup.ShowAt(Cursor.Position, summary, message, rows);
        else popup.SetContent(summary, message, rows);
    }

    private void OpenSession(AgentSession session)
    {
        // The session might have finished again since the menu or notification appeared,
        // so use the latest. If it's gone, another process might have its ID.
        session = _lastStatus?.Sessions.FirstOrDefault(s => SessionKey(s) == SessionKey(session))
            ?? session with { ProcessId = null };

        if (SessionWindow.Open(session))
        {
            _tracker.Acknowledge(session);
            Refresh();
            return;
        }

        _notified.Clear();
        _notifyIcon.ShowBalloonTip(3000, session.Title, Strings.OpenFailed, ToolTipIcon.Warning);
    }

    /// <summary>
    /// Asks GitHub for the latest release, unless checking is turned off or it isn't time yet.
    /// A failure is noted and tried again later, and leaves what the last check found.
    /// </summary>
    private async Task CheckForUpdateAsync()
    {
        if (!_settings.CheckForUpdates || _isCheckingForUpdate || DateTimeOffset.UtcNow < _nextUpdateCheck) return;

        _isCheckingForUpdate = true;
        try
        {
            var latest = await Task.Run(() => _updates.GetLatestAsync());
            _nextUpdateCheck = DateTimeOffset.UtcNow + UpdateCheckGap;
            _updateFailures = 0;

            _newRelease = latest is not null && UpdateChecker.IsNewer(latest, AboutForm.GetVersion()) ? latest : null;
            if (_newRelease is not null && _settings.CheckForUpdates) AnnounceRelease(_newRelease);
        }
        catch (Exception ex)
        {
            // Offline, behind a proxy or rate-limited by GitHub, none of which is worth a fuss
            // at first. Still failing hours later, it might never work, so that's logged.
            _nextUpdateCheck = DateTimeOffset.UtcNow + UpdateRetryGap;
            _updateFailures++;
            Problems.Report(
                "update", "Couldn't check for a new version", ex,
                mayBeTemporary: _updateFailures < UpdateFailuresBeforeLogging);
        }
        finally
        {
            _isCheckingForUpdate = false;
        }
    }

    /// <summary>
    /// Shows a notification about a new version, unless notifications are turned off or
    /// there's already been one for it.
    /// </summary>
    private void AnnounceRelease(Release release)
    {
        var version = release.Version.ToString();
        if (!_settings.NotifyOnReady || _settings.AnnouncedVersion == version) return;

        _settings.AnnouncedVersion = version;
        _settings.Save();

        _notified.AddRelease(release, DateTimeOffset.UtcNow);
        _notifyIcon.ShowBalloonTip(5000, string.Format(Strings.UpdateNotifyTitle, version), Strings.UpdateNotifyText, ToolTipIcon.Info);
    }

    private static void OpenReleasePage(Release release)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(release.Page.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                Strings.ErrorOpenReleasePage + "\n" + ex.Message,
                Strings.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static string SessionKey(AgentSession s) => $"{s.ProviderId}/{s.SessionId}";

    private void RebuildMenu()
    {
        var menu = _notifyIcon.ContextMenuStrip!;
        menu.Items.Clear();

        var summary = _lastStatus is null
            ? Strings.AppName
            : string.Format(Strings.MenuSummary, DescribeColor(_lastColor), _lastStatus.Summary);
        menu.Items.Add(new ToolStripMenuItem(summary) { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());

        if (_lastStatus is null)
        {
            // The first poll hasn't finished.
            menu.Items.Add(new ToolStripMenuItem(Strings.MenuChecking) { Enabled = false });
        }
        else if (_lastStatus.Sessions.Count == 0)
        {
            menu.Items.Add(new ToolStripMenuItem(Strings.MenuNoSessions) { Enabled = false });
        }
        else
        {
            foreach (var session in InDisplayOrder(_lastStatus.Sessions))
            {
                // A single & in a menu item underlines the next letter instead of showing.
                var item = new ToolStripMenuItem(DescribeSession(session).Replace("&", "&&"))
                {
                    Enabled = SessionWindow.CanOpen(session),
                };
                item.Click += (_, _) => OpenSession(session);
                menu.Items.Add(item);
            }
        }

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(BuildPreciseModeMenu());

        var refresh = new ToolStripMenuItem(Strings.MenuRefresh);
        refresh.Click += (_, _) => Refresh();
        menu.Items.Add(refresh);

        menu.Items.Add(new ToolStripSeparator());

        var settings = new ToolStripMenuItem(Strings.MenuSettings);
        settings.Click += (_, _) => ShowSettings();
        menu.Items.Add(settings);

        var log = new ToolStripMenuItem(Strings.MenuOpenLog) { Enabled = File.Exists(Problems.Log?.FilePath) };
        log.Click += (_, _) => OpenLog();
        menu.Items.Add(log);

        var about = new ToolStripMenuItem(Strings.MenuAbout);
        about.Click += (_, _) =>
        {
            using var form = new AboutForm();
            form.ShowDialog();
        };
        menu.Items.Add(about);

        if (_newRelease is { } release && _settings.CheckForUpdates)
        {
            var update = new ToolStripMenuItem(string.Format(Strings.MenuUpdateAvailable, release.Version));
            update.Click += (_, _) => OpenReleasePage(release);
            menu.Items.Add(update);
        }

        menu.Items.Add(new ToolStripSeparator());

        var exit = new ToolStripMenuItem(Strings.MenuExit);
        exit.Click += (_, _) => ExitThread();
        menu.Items.Add(exit);
    }

    /// <summary>
    /// Opens the Settings window and applies what you chose if you press OK. If it's
    /// already open, it's brought to the front instead, so there's never a second copy
    /// that could save older choices over the first.
    /// </summary>
    private void ShowSettings()
    {
        if (_settingsForm is not null)
        {
            _settingsForm.Activate();
            return;
        }

        var before = new SettingsChoices(
            SafeStartupEnabled(),
            _settings.NotifyOnReady,
            _settings.FlashOnReady,
            _settings.ShowBlocked,
            _settings.CheckForUpdates);

        using var form = new SettingsForm(before);
        _settingsForm = form;
        try
        {
            if (form.ShowDialog() == DialogResult.OK) ApplySettings(before, form.Choices);
        }
        finally
        {
            _settingsForm = null;
        }
    }

    /// <summary>Saves the choices from the Settings window and acts on any that changed.</summary>
    /// <param name="before">The settings when the window opened</param>
    /// <param name="after">The settings when you pressed OK</param>
    private void ApplySettings(SettingsChoices before, SettingsChoices after)
    {
        // Writing it again while it's ticked updates the app's path, in case it's been moved.
        if (after.StartWithWindows || before.StartWithWindows) SetStartup(after.StartWithWindows);

        if (after == before) return;

        _settings.NotifyOnReady = after.NotifyOnReady;
        _settings.FlashOnReady = after.FlashOnReady;
        _settings.ShowBlocked = after.ShowBlocked;
        _settings.CheckForUpdates = after.CheckForUpdates;
        _settings.Save();

        if (after.ShowBlocked != before.ShowBlocked)
        {
            _aggregator.SeparateBlocked = after.ShowBlocked;
            Refresh();
        }

        if (after.CheckForUpdates != before.CheckForUpdates)
        {
            // Turning it back on checks straight away, rather than when the last check said to.
            _nextUpdateCheck = DateTimeOffset.MinValue;
            if (after.CheckForUpdates) _ = CheckForUpdateAsync();
        }
    }

    private static void OpenLog()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Problems.Log!.FilePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                Strings.ErrorOpenLog + "\n" + ex.Message,
                Strings.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static bool SafeStartupEnabled()
    {
        try { return StartupManager.IsEnabled(); }
        catch { return false; }
    }

    private void SetStartup(bool enabled)
    {
        try
        {
            StartupManager.SetEnabled(enabled);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                Strings.ErrorChangeStartup + "\n" + ex.Message,
                Strings.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private ToolStripMenuItem BuildPreciseModeMenu()
    {
        var menu = new ToolStripMenuItem(Strings.MenuPreciseMode);

        if (!_hooks.CanInstall)
        {
            menu.DropDownItems.Add(new ToolStripMenuItem(Strings.MenuHookSinkMissing) { Enabled = false });
            return menu;
        }

        var state = _hooks.GetState();
        var status = state switch
        {
            HookInstallState.Installed => Strings.HookStatusInstalled,
            HookInstallState.NeedsReinstall => Strings.HookStatusNeedsReinstall,
            _ => Strings.HookStatusNotInstalled,
        };
        menu.DropDownItems.Add(new ToolStripMenuItem(status) { Enabled = false });
        menu.DropDownItems.Add(new ToolStripSeparator());

        var install = new ToolStripMenuItem(Strings.MenuInstallHooks) { Enabled = state != HookInstallState.Installed };
        install.Click += (_, _) => ToggleHooks(install: true);
        menu.DropDownItems.Add(install);

        var remove = new ToolStripMenuItem(Strings.MenuRemoveHooks) { Enabled = state != HookInstallState.NotInstalled };
        remove.Click += (_, _) => ToggleHooks(install: false);
        menu.DropDownItems.Add(remove);

        return menu;
    }

    private void ToggleHooks(bool install)
    {
        try
        {
            bool backedUp = install ? _hooks.Install() : _hooks.Uninstall();

            var message = (install ? Strings.HooksInstalled : Strings.HooksRemoved)
                + "\n\n" + string.Format(Strings.HooksSettingsPath, _hooks.SettingsPath);
            if (backedUp) message += "\n" + Strings.HooksBackedUp;
            if (install) message += "\n\n" + Strings.HooksInstalledNote;

            MessageBox.Show(message, Strings.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                Strings.ErrorUpdateHooks + "\n" + ex.Message,
                Strings.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        Refresh();
    }

    /// <summary>Puts sessions in the order the menu and the popup list them.</summary>
    /// <param name="sessions">The sessions</param>
    /// <returns>Blocked ones first, as they can't get any further without you, then by name</returns>
    private static IEnumerable<AgentSession> InDisplayOrder(IEnumerable<AgentSession> sessions) => sessions
        .OrderByDescending(s => s.Status == SessionStatus.Blocked)
        .ThenBy(s => s.Title, StringComparer.OrdinalIgnoreCase);

    private bool NeedsYou(AgentSession session) => _lastNeedsYou.Contains(SessionKey(session));

    private string DescribeSession(AgentSession session)
    {
        bool needsYou = NeedsYou(session);

        var glyph = session.Status == SessionStatus.Blocked
            ? "⚠"                                  // blocked, seen or not
            : needsYou
                ? "★"                              // ready and unseen
                : session.Status switch
                {
                    SessionStatus.AwaitingInput => "✓", // done, already seen / stale
                    SessionStatus.Working => "…",        // working
                    SessionStatus.Error => "!",
                    _ => "·",
                };

        var state = DescribeState(session);
        var detail = string.IsNullOrEmpty(session.Detail) ? "" : string.Format(Strings.SessionLineDetail, session.Detail);
        var origin = string.IsNullOrEmpty(session.Origin) ? "" : string.Format(Strings.SessionLineOrigin, session.Origin);
        return string.Format(Strings.SessionLine, glyph, session.Title, state, detail, origin);
    }

    private string DescribeState(AgentSession session)
    {
        bool needsYou = NeedsYou(session);
        return session.Status switch
        {
            SessionStatus.Blocked => needsYou ? Strings.StateBlocked : Strings.StateBlockedSeen,
            _ when needsYou => Strings.StateReady,
            SessionStatus.AwaitingInput => Strings.StateWaitingSeen,
            SessionStatus.Working => Strings.StateWorking,
            SessionStatus.Idle => Strings.StateIdle,
            SessionStatus.Error => Strings.StateError,
            _ => Strings.StateUnknown,
        };
    }

    private static string DescribeColor(TrayColor color) => color switch
    {
        TrayColor.Grey => Strings.ColorGrey,
        TrayColor.Amber => Strings.ColorAmber,
        TrayColor.Green => Strings.ColorGreen,
        TrayColor.Red => Strings.ColorRed,
        _ => color.ToString(),
    };

    private static string Truncate(string value, int max)
    {
        if (value.Length <= max) return value;

        // Don't cut a character that takes two UTF-16 units in half.
        return value[..(char.IsHighSurrogate(value[max - 1]) ? max - 1 : max)];
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _poller.Stop();
            _timer.Dispose();
            _updateTimer.Dispose();
            _http.Dispose();
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _renderer.Dispose();
            _flash.Dispose();
            _popup?.Dispose();
        }
        base.Dispose(disposing);
    }
}
