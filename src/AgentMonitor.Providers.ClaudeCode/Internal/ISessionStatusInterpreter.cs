using AgentMonitor.Core.Sessions;

namespace AgentMonitor.Providers.ClaudeCode.Internal;

/// <summary>
/// Strategy for deciding a session's status from its registry record.
/// <see cref="RegistryStatusInterpreter"/> uses the registry's own status and hands
/// anything without one to the others. <see cref="HookStatusInterpreter"/> uses hook
/// events, and <see cref="HeuristicStatusInterpreter"/> uses the daemon tempo/needs
/// fields or the transcript.
/// </summary>
internal interface ISessionStatusInterpreter
{
    (SessionStatus Status, string? Detail, DateTimeOffset? LastActivity) Interpret(SessionRecord record);
}
