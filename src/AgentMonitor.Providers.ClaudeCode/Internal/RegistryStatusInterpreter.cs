using AgentMonitor.Core.Diagnostics;
using AgentMonitor.Core.Sessions;

namespace AgentMonitor.Providers.ClaudeCode.Internal;

/// <summary>
/// Uses the status Claude Code itself keeps in the session registry. Records without
/// one (older versions, or a value we don't know) go to the hook interpreter, which
/// in turn falls back to the transcript.
/// </summary>
internal sealed class RegistryStatusInterpreter : ISessionStatusInterpreter
{
    private readonly ClaudePaths _paths;
    private readonly TranscriptStatusReader _transcript = new();
    private readonly HookStatusInterpreter _fallback;

    public RegistryStatusInterpreter(ClaudePaths paths)
    {
        _paths = paths;
        _fallback = new HookStatusInterpreter(paths);
    }

    public (SessionStatus Status, string? Detail, DateTimeOffset? LastActivity) Interpret(
        SessionRecord record)
    {
        // Daemon-backed sessions carry a tempo, which says more than the status does.
        if (record.Tempo is "active" or "idle" or "blocked") return _fallback.Interpret(record);

        return record.Status switch
        {
            "busy" => (SessionStatus.Working, null, StatusTime(record)),
            "waiting" => (SessionStatus.AwaitingInput, record.WaitingFor ?? Strings.DetailNeedsAttention, StatusTime(record)),
            "idle" => Finished(record, Strings.DetailFinished),
            // The turn is over, but a command it started is still running in the background.
            "shell" => Finished(record, Strings.DetailFinishedShellRunning),
            null => _fallback.Interpret(record),
            _ => Unknown(record),
        };
    }

    private (SessionStatus Status, string? Detail, DateTimeOffset? LastActivity) Unknown(SessionRecord record)
    {
        Problems.Report(
            $"claude/status/{record.Status}",
            $"Claude Code {record.Version} reported a status we don't know: \"{record.Status}\"");
        return _fallback.Interpret(record);
    }

    /// <summary>
    /// Dates a finished session by its last assistant turn. The registry's own time
    /// moves on every status change, such as a background command ending, which would
    /// look like a turn that just finished.
    /// </summary>
    private (SessionStatus Status, string? Detail, DateTimeOffset? LastActivity) Finished(
        SessionRecord record, string detail)
    {
        var path = _paths.FindTranscript(record.SessionId, record.Cwd);
        var lastTurn = path is null ? null : _transcript.ReadLastAssistantTime(path);

        // A session that's open but hasn't had a turn yet has nothing for you to look at.
        return lastTurn is null
            ? (SessionStatus.Idle, null, StatusTime(record))
            : (SessionStatus.AwaitingInput, detail, lastTurn);
    }

    private static DateTimeOffset? StatusTime(SessionRecord record)
        => record.StatusUpdatedAt is long ms and > 0 && ms <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
            : null;
}
