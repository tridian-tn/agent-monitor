using AgentMonitor.Core.Sessions;

namespace AgentMonitor.Core.Status;

/// <summary>The merged set of sessions across all providers at a point in time.</summary>
public sealed record AggregateStatus
{
    public required IReadOnlyList<AgentSession> Sessions { get; init; }
    public required string Summary { get; init; }

    /// <summary>Whether blocked sessions were kept apart from finished ones in this snapshot.</summary>
    public bool SeparatesBlocked { get; init; } = true;

    public int WorkingCount => Sessions.Count(s => s.Status == SessionStatus.Working);
    public int AwaitingCount => Sessions.Count(s => s.Status.IsWaiting());
}
