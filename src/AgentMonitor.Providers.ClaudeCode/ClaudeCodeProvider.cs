using System.Text.RegularExpressions;
using AgentMonitor.Core.Sessions;
using AgentMonitor.Providers.ClaudeCode.Internal;

namespace AgentMonitor.Providers.ClaudeCode;

/// <summary>
/// Surfaces Claude Code sessions — desktop and terminal alike — by reading the
/// <c>~/.claude</c> session registry and transcripts. The registry is written by
/// every session regardless of entrypoint, so this covers both the desktop app
/// (entrypoint "claude-desktop") and the CLI (entrypoint "cli").
/// </summary>
public sealed class ClaudeCodeProvider : ISessionProvider
{
    private readonly ClaudePaths _paths;
    private readonly SessionRegistryReader _registry;
    private readonly HookStatusStore _hooks;
    private readonly ISessionStatusInterpreter _interpreter;

    public ClaudeCodeProvider(string? rootOverride = null)
    {
        _paths = new ClaudePaths(rootOverride);
        _registry = new SessionRegistryReader(_paths);
        _hooks = new HookStatusStore(_paths);
        // Falls back to hook markers, then the transcript, when the registry has no status.
        _interpreter = new RegistryStatusInterpreter(_paths);
    }

    public string Id => "claude-code";
    public string DisplayName => "Claude Code";
    public bool IsInstalled => _paths.Exists;

    /// <summary>True once the hooks have run at least once (precise mode active).</summary>
    public bool HooksActive => _hooks.IsActive;

    /// <summary>
    /// When false (default) only interactive sessions are surfaced; background and
    /// one-shot print jobs are ignored.
    /// </summary>
    public bool IncludeNonInteractive { get; set; }

    public IReadOnlyList<AgentSession> GetSessions()
    {
        var sessions = new List<AgentSession>();

        foreach (var record in _registry.Read())
        {
            if (!IncludeNonInteractive && !IsInteractive(record))
                continue;
            if (!ProcessLiveness.IsAlive(record))
                continue;

            var (status, detail, lastActivity) = _interpreter.Interpret(record);
            sessions.Add(new AgentSession
            {
                ProviderId = Id,
                SessionId = record.SessionId,
                Title = TitleFor(record),
                WorkingDirectory = record.Cwd,
                Status = status,
                Detail = detail,
                LastActivity = lastActivity,
                ProcessId = record.Pid,
                OpenUri = OpenUriFor(record),
                Origin = record.Entrypoint,
            });
        }

        return sessions;
    }

    /// <summary>
    /// Deletes week-old hook markers left by sessions that are no longer open. Does nothing
    /// if the registry can't be read in full, as there's no telling which ones are open.
    /// </summary>
    public void DeleteOldHookMarkers()
    {
        var open = _registry.Read(out var complete);
        if (complete) _hooks.DeleteOld(TimeSpan.FromDays(7), open.Select(r => r.SessionId).ToHashSet());
    }

    private static bool IsInteractive(SessionRecord record)
        => string.IsNullOrEmpty(record.Kind) || record.Kind == "interactive";

    /// <summary>
    /// Builds the link the desktop app's own taskbar menu uses to show a session. It only
    /// accepts IDs in this form.
    /// </summary>
    internal static string? OpenUriFor(SessionRecord record)
        => record.Entrypoint == "claude-desktop"
            && record.HostSessionId is string id
            && Regex.IsMatch(id, @"^local_[A-Za-z0-9-]{1,64}\z")
                ? $"claude://code/continue?session={id}"
                : null;

    private const int MaxTitle = 48;

    internal static string TitleFor(SessionRecord record)
    {
        // A generated name says less than the folder does.
        if (!string.IsNullOrWhiteSpace(record.Name) && record.NameSource != "derived")
        {
            var name = record.Name.Trim().ReplaceLineEndings(" ");
            return name.Length <= MaxTitle ? name : name[..MaxTitle].TrimEnd() + "…";
        }

        if (!string.IsNullOrEmpty(record.Cwd))
        {
            var folder = Path.GetFileName(record.Cwd.TrimEnd('\\', '/'));
            if (!string.IsNullOrEmpty(folder)) return folder;
        }

        return record.SessionId.Length >= 8 ? record.SessionId[..8] : record.SessionId;
    }
}
