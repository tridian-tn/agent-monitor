using AgentMonitor.Core.Sessions;
using AgentMonitor.Providers.Codex.Internal;

namespace AgentMonitor.Providers.Codex;

/// <summary>
/// Surfaces Codex sessions — desktop and CLI alike — from their rollout logs under
/// <c>~/.codex/sessions</c>. Sessions are discovered through the desktop app's thread
/// database when present, else by scanning the rollout files. Codex has no per-session
/// PID registry, so "live" is approximated by recency while a Codex process is running.
/// Status comes from the rollout's turn-lifecycle events (<c>task_started</c> /
/// <c>task_complete</c> / approval requests).
///
/// Desktop threads with no local rollout file (e.g. cloud threads) are out of scope.
/// </summary>
public sealed class CodexProvider : ISessionProvider
{
    private readonly CodexPaths _paths;
    private readonly ThreadDbScanner _dbScanner;
    private readonly RolloutScanner _fileScanner;
    private readonly RolloutStatusReader _status = new();
    private readonly TimeSpan _recencyWindow;
    private readonly TimeSpan _workingWindow;

    public CodexProvider(string? rootOverride = null, TimeSpan? recencyWindow = null, TimeSpan? workingWindow = null)
    {
        _paths = new CodexPaths(rootOverride);
        _dbScanner = new ThreadDbScanner(_paths);
        _fileScanner = new RolloutScanner(_paths);
        _recencyWindow = recencyWindow ?? TimeSpan.FromMinutes(15);
        _workingWindow = workingWindow ?? TimeSpan.FromSeconds(6);
    }

    public string Id => "codex";
    public string DisplayName => "Codex";
    public bool IsInstalled => _paths.Exists;

    public IReadOnlyList<AgentSession> GetSessions()
    {
        if (!_paths.Exists || !CodexProcess.IsRunning())
            return Array.Empty<AgentSession>();

        var now = DateTimeOffset.UtcNow;
        // Prefer the desktop app's thread registry (richer titles, archived filter);
        // fall back to scanning rollout files for a pure-CLI install.
        var metas = _dbScanner.TryRecentSessions(_recencyWindow, now)
            ?? _fileScanner.RecentSessions(_recencyWindow, now);

        var sessions = new List<AgentSession>();
        foreach (var meta in metas)
        {
            var (status, detail, lastActivity) = _status.Read(meta.Path, _workingWindow);
            sessions.Add(new AgentSession
            {
                ProviderId = Id,
                SessionId = meta.SessionId,
                Title = TitleFor(meta),
                WorkingDirectory = meta.Cwd,
                Status = status,
                Detail = detail,
                LastActivity = lastActivity,
                ProcessId = null, // no rollout-to-PID mapping exists
                OpenUri = OpenUriFor(meta),
                Origin = meta.Originator,
            });
        }

        return sessions;
    }

    /// <summary>
    /// Builds a desktop app link to the thread. The app's own threads have the source
    /// "vscode". CLI sessions don't get a link, because it would open a second copy in
    /// the app instead of the terminal.
    /// </summary>
    internal static string? OpenUriFor(RolloutMeta meta)
        => meta.Originator == "vscode" && Guid.TryParseExact(meta.SessionId, "D", out _)
            ? $"codex://threads/{meta.SessionId}"
            : null;

    private const int MaxTitle = 48;

    private static string TitleFor(RolloutMeta meta)
    {
        if (!string.IsNullOrWhiteSpace(meta.Title))
            return Shorten(meta.Title.Trim());

        if (!string.IsNullOrEmpty(meta.Cwd))
        {
            var name = Path.GetFileName(meta.Cwd.TrimEnd('\\', '/'));
            if (!string.IsNullOrEmpty(name))
                return name;
        }

        return meta.SessionId.Length >= 8 ? meta.SessionId[..8] : meta.SessionId;
    }

    private static string Shorten(string title)
    {
        // Desktop "Companion Task" threads use the whole first message as the title.
        var oneLine = title.ReplaceLineEndings(" ");
        return oneLine.Length <= MaxTitle ? oneLine : oneLine[..MaxTitle].TrimEnd() + "…";
    }
}
