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
/// The colour comes from <see cref="AttentionTracker"/>: green only when a session
/// recently became ready and you haven't looked yet.
/// </summary>
internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly NotifyIcon _notifyIcon;
    private readonly TrayIconRenderer _renderer = new();
    private readonly StatusAggregator _aggregator;
    private readonly AttentionTracker _tracker = new();
    private readonly System.Windows.Forms.Timer _timer;

    private readonly HookInstaller _hooks = new();
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly ReadyFlashOverlay _flash = new();

    private AggregateStatus? _lastStatus;
    private TrayColor _lastColor = TrayColor.Grey;
    private HashSet<string> _lastNeedsYou = new();
    private AgentSession? _lastNotified;

    public TrayApplicationContext()
    {
        var claude = new ClaudeCodeProvider();
        claude.DeleteOldHookMarkers();

        var providers = new ISessionProvider[]
        {
            claude,
            new CodexProvider(),
        };
        _aggregator = new StatusAggregator(providers);

        _notifyIcon = new NotifyIcon
        {
            Icon = _renderer.Get(TrayColor.Grey),
            Visible = true,
            Text = "Agent Monitor",
            ContextMenuStrip = new ContextMenuStrip(),
        };
        _notifyIcon.ContextMenuStrip!.Opening += (_, _) => RebuildMenu();
        _notifyIcon.BalloonTipClicked += (_, _) =>
        {
            if (_lastNotified is not null) OpenSession(_lastNotified);
        };

        _timer = new System.Windows.Forms.Timer { Interval = 1000 };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();

        Refresh();
    }

    private void Refresh()
    {
        var status = _aggregator.Compute();
        var (color, needsYou) = _tracker.Evaluate(
            status.Sessions,
            DateTimeOffset.UtcNow,
            ForegroundWindow.GetForegroundPid,
            ForegroundWindow.BuildParentMap);

        // Only sessions that weren't waiting last time, so each one pings once rather
        // than every second while it keeps waiting.
        var newlyReady = needsYou.Where(s => !_lastNeedsYou.Contains(SessionKey(s))).ToList();

        _lastStatus = status;
        _lastColor = color;
        _lastNeedsYou = needsYou.Select(SessionKey).ToHashSet();

        _notifyIcon.Icon = _renderer.Get(color);
        _notifyIcon.Text = Truncate($"{color}: {status.Summary}", 63);

        if (_settings.FlashOnReady && newlyReady.Count > 0) _flash.Flash();
        if (_settings.NotifyOnReady) Notify(newlyReady);
    }

    private void Notify(IReadOnlyList<AgentSession> newlyReady)
    {
        foreach (var session in newlyReady)
        {
            var detail = string.IsNullOrEmpty(session.Detail) ? "is ready for you" : session.Detail;
            _lastNotified = session; // Windows doesn't say which notification was clicked
            _notifyIcon.ShowBalloonTip(3000, $"{session.Title} — ready for you", detail, ToolTipIcon.Info);
        }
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

        _lastNotified = null;
        _notifyIcon.ShowBalloonTip(3000, session.Title, "Couldn't bring this session's window to the front.", ToolTipIcon.Warning);
    }

    private static string SessionKey(AgentSession s) => $"{s.ProviderId}/{s.SessionId}";

    private void RebuildMenu()
    {
        var menu = _notifyIcon.ContextMenuStrip!;
        menu.Items.Clear();

        var status = _lastStatus ?? _aggregator.Compute();

        menu.Items.Add(new ToolStripMenuItem($"{_lastColor} — {status.Summary}") { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());

        if (status.Sessions.Count == 0)
        {
            menu.Items.Add(new ToolStripMenuItem("No active sessions") { Enabled = false });
        }
        else
        {
            foreach (var session in status.Sessions.OrderBy(s => s.Title, StringComparer.OrdinalIgnoreCase))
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

        var refresh = new ToolStripMenuItem("Refresh now");
        refresh.Click += (_, _) => Refresh();
        menu.Items.Add(refresh);

        menu.Items.Add(new ToolStripSeparator());

        var startup = new ToolStripMenuItem("Start with Windows")
        {
            Checked = SafeStartupEnabled(),
            CheckOnClick = true,
        };
        startup.Click += (_, _) => SetStartup(startup.Checked);
        menu.Items.Add(startup);

        var notify = new ToolStripMenuItem("Notify when ready")
        {
            Checked = _settings.NotifyOnReady,
            CheckOnClick = true,
        };
        notify.Click += (_, _) =>
        {
            _settings.NotifyOnReady = notify.Checked;
            _settings.Save();
        };
        menu.Items.Add(notify);

        var flash = new ToolStripMenuItem("Flash green circle when ready")
        {
            Checked = _settings.FlashOnReady,
            CheckOnClick = true,
        };
        flash.Click += (_, _) =>
        {
            _settings.FlashOnReady = flash.Checked;
            _settings.Save();
        };
        menu.Items.Add(flash);

        var log = new ToolStripMenuItem("Open problem log") { Enabled = File.Exists(Problems.Log?.FilePath) };
        log.Click += (_, _) => OpenLog();
        menu.Items.Add(log);

        var about = new ToolStripMenuItem("About…");
        about.Click += (_, _) =>
        {
            using var form = new AboutForm();
            form.ShowDialog();
        };
        menu.Items.Add(about);

        menu.Items.Add(new ToolStripSeparator());

        var exit = new ToolStripMenuItem("Exit");
        exit.Click += (_, _) => ExitThread();
        menu.Items.Add(exit);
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
                $"Could not open the log:\n{ex.Message}",
                "Agent Monitor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
                $"Could not change the startup setting:\n{ex.Message}",
                "Agent Monitor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private ToolStripMenuItem BuildPreciseModeMenu()
    {
        var menu = new ToolStripMenuItem("Precise mode (hooks)");

        if (!_hooks.CanInstall)
        {
            menu.DropDownItems.Add(new ToolStripMenuItem("Hook sink not found") { Enabled = false });
            return menu;
        }

        var state = _hooks.GetState();
        var status = state switch
        {
            HookInstallState.Installed => "Status: installed",
            HookInstallState.NeedsReinstall => "Status: needs reinstalling",
            _ => "Status: not installed",
        };
        menu.DropDownItems.Add(new ToolStripMenuItem(status) { Enabled = false });
        menu.DropDownItems.Add(new ToolStripSeparator());

        var install = new ToolStripMenuItem("Install hooks") { Enabled = state != HookInstallState.Installed };
        install.Click += (_, _) => ToggleHooks(install: true);
        menu.DropDownItems.Add(install);

        var remove = new ToolStripMenuItem("Remove hooks") { Enabled = state != HookInstallState.NotInstalled };
        remove.Click += (_, _) => ToggleHooks(install: false);
        menu.DropDownItems.Add(remove);

        return menu;
    }

    private void ToggleHooks(bool install)
    {
        try
        {
            if (install)
                _hooks.Install();
            else
                _hooks.Uninstall();

            MessageBox.Show(
                $"Hooks {(install ? "installed" : "removed")}.\n\nSettings: {_hooks.SettingsPath}\n" +
                "A backup was saved as settings.json.bak.\n\n" +
                "New Claude Code sessions will report precise status; existing sessions " +
                "pick it up on their next turn.",
                "Agent Monitor", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Could not update hooks:\n{ex.Message}",
                "Agent Monitor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        Refresh();
    }

    private string DescribeSession(AgentSession session)
    {
        bool needsYou = _lastNeedsYou.Contains(SessionKey(session));

        var glyph = needsYou
            ? "★"                                  // ready and unseen
            : session.Status switch
            {
                SessionStatus.AwaitingInput => "✓", // done, already seen / stale
                SessionStatus.Working => "…",        // working
                SessionStatus.Error => "!",
                _ => "·",
            };

        var state = needsYou
            ? "ready for you"
            : session.Status switch
            {
                SessionStatus.AwaitingInput => "waiting (seen)",
                SessionStatus.Working => "working",
                SessionStatus.Idle => "idle",
                SessionStatus.Error => "error",
                _ => "unknown",
            };

        var detail = string.IsNullOrEmpty(session.Detail) ? "" : $" ({session.Detail})";
        var origin = string.IsNullOrEmpty(session.Origin) ? "" : $" [{session.Origin}]";
        return $"{glyph} {session.Title} — {state}{detail}{origin}";
    }

    private static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..max];

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _renderer.Dispose();
            _flash.Dispose();
        }
        base.Dispose(disposing);
    }
}
