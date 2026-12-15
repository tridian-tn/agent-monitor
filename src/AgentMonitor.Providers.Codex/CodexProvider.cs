using AgentMonitor.Core.Sessions;
using AgentMonitor.Providers.Codex.Internal;

namespace AgentMonitor.Providers.Codex;

/// <summary>
/// Surfaces Codex sessions — desktop and CLI alike — from their rollout logs under
/// <c>~/.codex/sessions</c>. Sessions are discovered through the desktop app's thread
/// database when present, else by scanning the rollout files. Codex has no per-session
/// PID registry, so "live" is approximated by recency while a Codex process is running.
/// Status comes from the rollout's turn-lifecycle events (<c>task_started</c> /
/// <c>task_complete</c>) and from tool calls that are waiting for approval.
///
/// Desktop threads with no local rollout file (e.g. cloud threads) are out of scope.
/// </summary>
public sealed class CodexProvider : ISessionProvider
{
    // Both ways of finding sessions can go by when a turn started, so look back far enough
    // to include a long one. How recent it really is comes from its log.
    private static readonly TimeSpan Lookback = TimeSpan.FromDays(1);

    // Finding sessions means listing processes and copying a database, so it's done less
    // often than checking on the ones we know about.
    private static readonly TimeSpan FindInterval = TimeSpan.FromSeconds(5);

    // A blocked session can't get anywhere until you come back, so it's listed for longer.
    // There's no telling whether it's still open, so it can't be listed for ever.
    private static readonly TimeSpan BlockedWindow = TimeSpan.FromHours(4);

    private readonly CodexPaths _paths;
    private readonly ThreadDbScanner _dbScanner;
    private readonly RolloutScanner _fileScanner;
    private readonly RolloutStatusReader _status = new();
    private readonly TimeSpan _recencyWindow;
    private readonly TimeSpan _workingWindow;

    // Who started each session, by log. It's in the first record, so it never changes.
    private readonly Dictionary<string, string> _originators = new();

    private IReadOnlyList<RolloutMeta> _found = Array.Empty<RolloutMeta>();
    private DateTimeOffset? _lastFind;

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
        => ReadSessions(DateTimeOffset.UtcNow, CodexProcess.IsRunning);

    /// <summary>Reads the recent sessions.</summary>
    /// <param name="now">The current time</param>
    /// <param name="isRunning">Checks whether Codex is running, as there are no sessions if it isn't</param>
    /// <returns>The sessions</returns>
    internal IReadOnlyList<AgentSession> ReadSessions(DateTimeOffset now, Func<bool> isRunning)
    {
        // The clock can go back, which shouldn't stop us looking.
        if (_lastFind is not DateTimeOffset last || now < last || now - last >= FindInterval)
        {
            _found = _paths.Exists && isRunning() ? FindSessions(now) : Array.Empty<RolloutMeta>();
            _lastFind = now;
        }

        var sessions = new List<AgentSession>();
        foreach (var meta in _found)
        {
            // Cloud threads have no local log, and Codex compresses the logs of old ones.
            if (!File.Exists(meta.Path)) continue;

            var (status, detail, lastActivity) = _status.Read(meta.Path, _workingWindow);
            var window = status == SessionStatus.Blocked && BlockedWindow > _recencyWindow ? BlockedWindow : _recencyWindow;
            if (lastActivity is null || now - lastActivity > window) continue;

            var originator = meta.Originator ?? OriginatorFor(meta.Path);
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
                OpenUri = OpenUriFor(meta.SessionId, originator),
                Origin = originator,
            });
        }

        return sessions;
    }

    private IReadOnlyList<RolloutMeta> FindSessions(DateTimeOffset now)
    {
        var lookback = _recencyWindow > Lookback ? _recencyWindow : Lookback;

        // Prefer the desktop app's thread registry (richer titles, archived filter);
        // fall back to scanning rollout files for a pure-CLI install.
        return _dbScanner.TryRecentSessions(lookback, now)
            ?? _fileScanner.RecentSessions(lookback, now);
    }

    private string? OriginatorFor(string path)
    {
        if (_originators.TryGetValue(path, out var known)) return known;

        var originator = RolloutScanner.ReadMeta(path)?.Originator;
        if (originator is not null) _originators[path] = originator;
        return originator;
    }

    /// <summary>
    /// Builds a desktop app link to one of the app's own threads. Sessions from anything
    /// else, such as the CLI or an IDE plugin, don't get a link, because it would open a
    /// second copy in the desktop app.
    /// </summary>
    /// <param name="sessionId">The thread's ID</param>
    /// <param name="originator">The program that started the session</param>
    /// <returns>The link, or null if the session shouldn't have one</returns>
    internal static string? OpenUriFor(string sessionId, string? originator)
        => originator is "Codex Desktop" or "codex_work_desktop" && Guid.TryParseExact(sessionId, "D", out _)
            ? $"codex://threads/{sessionId}"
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
