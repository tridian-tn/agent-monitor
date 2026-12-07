using System.Text;
using System.Text.Json;
using AgentMonitor.Core.Diagnostics;
using AgentMonitor.Core.Sessions;

namespace AgentMonitor.Providers.Codex.Internal;

/// <summary>
/// Tails a Codex rollout <c>.jsonl</c> and infers status from the most recent
/// turn-lifecycle event plus write-recency. Codex emits explicit
/// <c>event_msg</c> markers, so the signal is clean:
/// <list type="bullet">
///   <item><c>task_complete</c> — the turn finished → awaiting you.</item>
///   <item><c>turn_aborted</c> — you stopped it → idle, or it hit its budget → awaiting you.</item>
///   <item>an <c>*approval*</c> request — Codex is blocked on you → awaiting you.</item>
///   <item><c>task_started</c> (no completion yet) or recent writes → working.</item>
/// </list>
/// Current versions of Codex don't log approval requests, so a turn that's blocked on
/// one reads as working.
/// </summary>
internal sealed class RolloutStatusReader
{
    private const int TailBytes = 64 * 1024;

    public (SessionStatus Status, string? Detail, DateTimeOffset? LastActivity) Read(
        string path, TimeSpan workingWindow)
    {
        DateTimeOffset lastWrite;
        try
        {
            lastWrite = File.GetLastWriteTimeUtc(path);
        }
        catch
        {
            return (SessionStatus.Unknown, null, null);
        }

        bool recentlyActive = DateTimeOffset.UtcNow - lastWrite <= workingWindow;
        var (lastEvent, abortReason) = ReadLastLifecycleEvent(path);

        if (lastEvent == "task_complete")
            return (SessionStatus.AwaitingInput, "finished", lastWrite);

        // Checked before recency, because the abort itself is a recent write.
        if (lastEvent == "turn_aborted")
        {
            return abortReason == "budget_limited"
                ? (SessionStatus.AwaitingInput, "stopped at its budget limit", lastWrite)
                : (SessionStatus.Idle, "interrupted", lastWrite);
        }

        if (lastEvent is not null && lastEvent.Contains("approval", StringComparison.OrdinalIgnoreCase))
            return (SessionStatus.AwaitingInput, "needs approval", lastWrite);

        if (recentlyActive || lastEvent == "task_started")
            return (SessionStatus.Working, null, lastWrite);

        return (SessionStatus.Unknown, null, lastWrite);
    }

    /// <summary>
    /// Finds the last turn-lifecycle <c>event_msg</c>, starting with the end of the file
    /// and reading further back if it isn't there. A turn only logs its start and end, so
    /// a long one can push its <c>task_started</c> well outside the tail.
    /// </summary>
    /// <param name="path">The rollout to read</param>
    /// <returns>The event's payload type and abort reason, or nulls if there isn't one</returns>
    private static (string? Type, string? AbortReason) ReadLastLifecycleEvent(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long length = fs.Length;

            for (long window = TailBytes; ; window *= 4)
            {
                long start = Math.Max(0, length - window);
                var last = ScanFrom(fs, start);
                if (last.Type is not null) return last;
                if (start > 0) continue;

                // Normal for a new session, but a long one should have started a turn by now.
                if (length > TailBytes)
                {
                    Problems.Report("codex/no-turns", $"No turn events found in {path}");
                }

                return last;
            }
        }
        catch (Exception ex)
        {
            Problems.Report("codex/rollout-read", $"Couldn't read {path}", ex, mayBeTemporary: true);
            return (null, null);
        }
    }

    private static (string? Type, string? AbortReason) ScanFrom(FileStream fs, long start)
    {
        fs.Seek(start, SeekOrigin.Begin);
        using var reader = new StreamReader(fs, Encoding.UTF8, leaveOpen: true);

        (string? Type, string? AbortReason) last = (null, null);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var parsed = ParseLifecycle(line);
            if (parsed.Type is not null) last = parsed;
        }

        return last;
    }

    private static (string? Type, string? AbortReason) ParseLifecycle(string line)
    {
        // Most of a long turn is messages and tool output, which aren't worth parsing.
        if (!line.Contains("\"event_msg\"", StringComparison.Ordinal)) return (null, null);

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (GetString(root, "type") != "event_msg") return (null, null);
            if (!root.TryGetProperty("payload", out var payload)) return (null, null);

            var type = GetString(payload, "type");
            bool isLifecycle = type is "task_started" or "task_complete" or "turn_aborted"
                || (type?.Contains("approval", StringComparison.OrdinalIgnoreCase) ?? false);

            return isLifecycle ? (type, GetString(payload, "reason")) : (null, null);
        }
        catch
        {
            // A partial first line, because we started partway through the file.
            return (null, null);
        }
    }

    private static string? GetString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
}
