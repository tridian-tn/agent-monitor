namespace AgentMonitor.Core.Diagnostics;

/// <summary>
/// Where the providers and tray report problems they've recovered from. Static so that
/// file readers deep inside a provider can use it. Does nothing until a log is set.
/// </summary>
public static class Problems
{
    public static ProblemLog? Log { get; set; }

    /// <inheritdoc cref="ProblemLog.Report"/>
    public static void Report(string key, string message, Exception? exception = null, bool mayBeTemporary = false)
        => Log?.Report(key, message, exception, mayBeTemporary);
}
