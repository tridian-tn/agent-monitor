using AgentMonitor.Core.Sessions;

namespace AgentMonitor.Tray;

/// <summary>
/// Remembers which sessions, and which new version, you've been notified about, to work
/// out what a click on a notification was for. Windows doesn't say which one was clicked.
/// </summary>
internal sealed class NotifiedSessions
{
    // Longer than a notification normally stays on screen.
    private static readonly TimeSpan OnScreen = TimeSpan.FromSeconds(30);

    private readonly List<(AgentSession Session, DateTimeOffset Time)> _notified = new();
    private (Release Release, DateTimeOffset Time)? _release;

    public void Add(AgentSession session, DateTimeOffset now)
    {
        _notified.RemoveAll(n => now - n.Time > OnScreen || IsSame(n.Session, session));
        _notified.Add((session, now));
    }

    /// <summary>Remembers a notification about a new version. Only the latest one counts.</summary>
    public void AddRelease(Release release, DateTimeOffset now) => _release = (release, now);

    public void Clear()
    {
        _notified.Clear();
        _release = null;
    }

    /// <summary>Finds the sessions that a click on a notification could be for.</summary>
    /// <param name="now">When it was clicked</param>
    /// <returns>
    /// Every session with a recent notification or, if none is recent, the latest, unless a
    /// new version was notified after it
    /// </returns>
    public IReadOnlyList<AgentSession> FindClicked(DateTimeOffset now)
    {
        var recent = _notified.Where(n => now - n.Time <= OnScreen).ToList();
        if (recent.Count == 0 && _notified.Count > 0 && !IsAfterEverySession(_release))
        {
            recent.Add(_notified[^1]);
        }

        return recent.Select(n => n.Session).ToList();
    }

    /// <summary>Finds the new version that a click on a notification could be for.</summary>
    /// <param name="now">When it was clicked</param>
    /// <returns>
    /// The version, if its notification is recent or came after every session's, and null otherwise
    /// </returns>
    public Release? FindClickedRelease(DateTimeOffset now)
        => _release is { } r && (now - r.Time <= OnScreen || IsAfterEverySession(r)) ? r.Release : null;

    private bool IsAfterEverySession((Release Release, DateTimeOffset Time)? release)
        => release is { } r && _notified.All(n => n.Time < r.Time);

    private static bool IsSame(AgentSession a, AgentSession b)
        => a.ProviderId == b.ProviderId && a.SessionId == b.SessionId;
}
