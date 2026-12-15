using AgentMonitor.Core.Diagnostics;
using AgentMonitor.Core.Sessions;

namespace AgentMonitor.Core.Status;

/// <summary>
/// Polls every provider and merges their sessions into one snapshot. The tray
/// colour is decided downstream (it needs UI-side state like focus and freshness),
/// so this type is purely about gathering sessions.
/// </summary>
public sealed class StatusAggregator
{
    private readonly IReadOnlyList<ISessionProvider> _providers;
    private readonly TimeSpan _activityWindow;
    private volatile bool _separateBlocked = true;

    public StatusAggregator(IReadOnlyList<ISessionProvider> providers)
        : this(providers, null)
    {
    }

    public StatusAggregator(IReadOnlyList<ISessionProvider> providers, TimeSpan? activityWindow)
    {
        _providers = providers;
        _activityWindow = activityWindow ?? TimeSpan.FromMinutes(30);
    }

    /// <summary>
    /// Whether blocked sessions are reported as <see cref="SessionStatus.Blocked"/>. When it's
    /// false, they're reported as finished, the way they were before blocked was told apart.
    /// </summary>
    public bool SeparateBlocked
    {
        get => _separateBlocked;
        set => _separateBlocked = value;
    }

    public AggregateStatus Compute() => Compute(DateTimeOffset.UtcNow);

    public AggregateStatus Compute(DateTimeOffset now)
    {
        // Read once, so the whole snapshot agrees with what it says it did.
        bool separateBlocked = _separateBlocked;
        var sessions = new List<AgentSession>();
        foreach (var provider in _providers)
        {
            try
            {
                foreach (var provided in provider.GetSessions())
                {
                    var session = !separateBlocked && provided.Status == SessionStatus.Blocked
                        ? provided with { Status = SessionStatus.AwaitingInput }
                        : provided;
                    if (IsRecentlyActive(session, now))
                        sessions.Add(session);
                }
            }
            catch (Exception ex)
            {
                // Providers are meant to be resilient; never let one break the tray.
                Problems.Report($"provider/{provider.Id}", $"Couldn't get {provider.DisplayName} sessions", ex);
            }
        }

        return new AggregateStatus
        {
            Sessions = sessions,
            Summary = BuildSummary(sessions),
            SeparatesBlocked = separateBlocked,
        };
    }

    /// <summary>
    /// The tray list is for sessions that are doing something now or did recently. A
    /// session earns a place by working, erroring or being blocked, or by having a real
    /// status update within the activity window. A blocked session can't get anywhere
    /// without you, however long ago it stopped. An old session whose process is still alive — e.g.
    /// one you just reopened, whose last turn finished hours ago — is dropped. A
    /// missing timestamp means the status came from an explicit live signal (a
    /// daemon-reported state) with no clock to age out, so we keep it.
    /// </summary>
    private bool IsRecentlyActive(AgentSession session, DateTimeOffset now)
    {
        if (session.Status is SessionStatus.Working or SessionStatus.Error or SessionStatus.Blocked)
            return true;
        if (session.LastActivity is not DateTimeOffset last)
            return true;
        return now - last <= _activityWindow;
    }

    private static string BuildSummary(IReadOnlyList<AgentSession> sessions)
    {
        if (sessions.Count == 0)
            return Strings.SummaryNoSessions;

        int working = sessions.Count(s => s.Status == SessionStatus.Working);
        int awaiting = sessions.Count(s => s.Status.IsWaiting());
        return string.Format(Strings.SummaryCounts, sessions.Count, working, awaiting);
    }
}
