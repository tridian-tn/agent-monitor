using AgentMonitor.Core.Sessions;

namespace AgentMonitor.Tray;

/// <summary>
/// Remembers which sessions you've been notified about, to work out what a click on a
/// notification was for. Windows doesn't say which one was clicked.
/// </summary>
internal sealed class NotifiedSessions
{
    // Longer than a notification normally stays on screen.
    private static readonly TimeSpan OnScreen = TimeSpan.FromSeconds(30);

    private readonly List<(AgentSession Session, DateTimeOffset Time)> _notified = new();

    public void Add(AgentSession session, DateTimeOffset now)
    {
        _notified.RemoveAll(n => now - n.Time > OnScreen || IsSame(n.Session, session));
        _notified.Add((session, now));
    }

    public void Clear() => _notified.Clear();

    /// <summary>Finds the sessions that a click on a notification could be for.</summary>
    /// <param name="now">When it was clicked</param>
    /// <returns>Every session with a recent notification, or just the latest if none is recent</returns>
    public IReadOnlyList<AgentSession> FindClicked(DateTimeOffset now)
    {
        var recent = _notified.Where(n => now - n.Time <= OnScreen).ToList();
        return (recent.Count > 0 ? recent : _notified.TakeLast(1)).Select(n => n.Session).ToList();
    }

    private static bool IsSame(AgentSession a, AgentSession b)
        => a.ProviderId == b.ProviderId && a.SessionId == b.SessionId;
}
