using AgentMonitor.Core.Sessions;

namespace AgentMonitor.Providers.ClaudeCode.Internal;

/// <summary>
/// High-fidelity interpreter that layers Claude Code hook events over transcript
/// recency:
/// <list type="number">
///   <item>Daemon-backed sessions: the explicit <c>tempo</c> wins (via the heuristic).</item>
///   <item>If a hook marker exists, use the event — but if the transcript has an
///   assistant record from <em>after</em> the marker, the session has resumed work, so
///   report Working (this catches the gap after a permission prompt is approved).</item>
///   <item>No hook marker (hooks not installed, or none fired yet): fall back to the
///   transcript heuristic.</item>
/// </list>
/// </summary>
internal sealed class HookStatusInterpreter : ISessionStatusInterpreter
{
    private static readonly TimeSpan ResumeTolerance = TimeSpan.FromSeconds(2);

    private readonly ClaudePaths _paths;
    private readonly HookStatusStore _hooks;
    private readonly TranscriptStatusReader _transcript = new();
    private readonly HeuristicStatusInterpreter _fallback;

    public HookStatusInterpreter(
        ClaudePaths paths, TimeSpan? workingWindow = null, TimeSpan? idleThreshold = null)
    {
        _paths = paths;
        _hooks = new HookStatusStore(paths);
        _fallback = new HeuristicStatusInterpreter(paths, workingWindow, idleThreshold);
    }

    public (SessionStatus Status, string? Detail, DateTimeOffset? LastActivity) Interpret(
        SessionRecord record)
    {
        // Daemon-backed sessions carry explicit status; let the heuristic handle them.
        if (record.Tempo is "active" or "idle" or "blocked")
            return _fallback.Interpret(record);

        var hook = _hooks.TryRead(record.SessionId);
        if (hook?.Event is null)
            return _fallback.Interpret(record);

        var lastActivity = hook.Timestamp;

        // UserPromptSubmit: a turn has started — definitely working.
        if (hook.Event == "UserPromptSubmit")
            return (SessionStatus.Working, null, lastActivity);

        // SubagentStop fires for a subagent finishing; the main agent continues.
        if (hook.Event == "SubagentStop")
            return (SessionStatus.Working, null, lastActivity);

        // Stop / Notification mean "awaiting you" or "blocked" — unless the assistant has
        // written since the event, in which case the session resumed (e.g. an approved tool ran).
        if (HasResumedSince(record, hook.Timestamp))
            return (SessionStatus.Working, null, DateTimeOffset.UtcNow);

        // A user record after a prompt means you've answered it. Turning a tool down or
        // interrupting fires no hook, so the transcript has to say what happened next.
        if (hook.Event == "Notification" && HasAnsweredSince(record, hook.Timestamp))
            return _fallback.Interpret(record);

        return hook.Event switch
        {
            "Stop" => (SessionStatus.AwaitingInput, Strings.DetailFinished, lastActivity),
            "Notification" => (NotificationStatus(hook), hook.Message ?? Strings.DetailNeedsAttention, lastActivity),
            _ => _fallback.Interpret(record),
        };
    }

    /// <summary>
    /// Tells a prompt that's holding up a turn from a reminder about one that's finished.
    /// Claude Code sends <c>idle_prompt</c> a minute after a turn ends if you haven't typed.
    /// </summary>
    /// <param name="hook">A Notification marker</param>
    /// <returns>Blocked for a permission or question prompt, otherwise AwaitingInput</returns>
    private static SessionStatus NotificationStatus(HookStatusRecord hook)
        => hook.NotificationType is "permission_prompt" or "elicitation_dialog" or "elicitation_url_dialog"
            ? SessionStatus.Blocked
            : SessionStatus.AwaitingInput;

    /// <summary>
    /// Checks for an assistant record newer than the event. The file's write time won't
    /// do: reopening a finished session touches the transcript without adding a turn,
    /// which would leave it showing as working.
    /// </summary>
    private bool HasResumedSince(SessionRecord record, DateTimeOffset? eventTime)
    {
        if (eventTime is null)
            return false;

        var path = _paths.FindTranscript(record.SessionId, record.Cwd);
        if (path is null)
            return false;

        return _transcript.ReadLastAssistantTime(path) > eventTime.Value + ResumeTolerance;
    }

    /// <summary>
    /// Checks for a user or assistant record newer than the event. There's no tolerance, as
    /// there is for an assistant record, because you can turn a prompt down straight after
    /// its notification, and nothing else would clear it.
    /// </summary>
    private bool HasAnsweredSince(SessionRecord record, DateTimeOffset? eventTime)
    {
        if (eventTime is null)
            return false;

        var path = _paths.FindTranscript(record.SessionId, record.Cwd);
        if (path is null)
            return false;

        return _transcript.ReadLastTurnRecordTime(path) > eventTime.Value;
    }
}
