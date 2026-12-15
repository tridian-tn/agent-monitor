namespace AgentMonitor.Core.Sessions;

/// <summary>Helpers for <see cref="SessionStatus"/>.</summary>
public static class SessionStatusExtensions
{
    /// <summary>Checks whether a session is waiting for the user, whether it's finished or blocked.</summary>
    /// <param name="status">The session's status</param>
    /// <returns>True for <see cref="SessionStatus.AwaitingInput"/> and <see cref="SessionStatus.Blocked"/></returns>
    public static bool IsWaiting(this SessionStatus status)
        => status is SessionStatus.AwaitingInput or SessionStatus.Blocked;
}
