using System.Globalization;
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

    // Where each log had been read to, so that only what's been added has to be read.
    private readonly Dictionary<string, LastRead> _lastReads = new();

    /// <summary>What's known about a log so far.</summary>
    /// <param name="Length">The log's length when it was read</param>
    /// <param name="NextStart">The start of the first line that wasn't complete</param>
    /// <param name="Event">The last turn-lifecycle event</param>
    /// <param name="LastRecord">The time of the last record</param>
    private sealed record LastRead(long Length, long NextStart, LifecycleEvent? Event, DateTimeOffset? LastRecord);

    private sealed record LifecycleEvent(string Type, string? AbortReason, DateTimeOffset? Time);

    /// <summary>
    /// Works out a session's status. Times come from the records themselves where possible,
    /// because the file's write time can stay at the start of a turn until well after it ends.
    /// </summary>
    /// <param name="path">The rollout to read</param>
    /// <param name="workingWindow">How recent the last write has to be to count as working</param>
    /// <returns>
    /// The status, with the time the turn ended or, if it hasn't, of the latest record
    /// </returns>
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

        var (lastEvent, lastRecord) = ReadEnd(path);
        var eventTime = lastEvent?.Time ?? lastWrite;

        if (lastEvent?.Type == "task_complete") return (SessionStatus.AwaitingInput, "finished", eventTime);

        // Checked before recency, because the abort itself is a recent write.
        if (lastEvent?.Type == "turn_aborted")
        {
            return lastEvent.AbortReason == "budget_limited"
                ? (SessionStatus.AwaitingInput, "stopped at its budget limit", eventTime)
                : (SessionStatus.Idle, "interrupted", eventTime);
        }

        if (lastEvent is not null && lastEvent.Type.Contains("approval", StringComparison.OrdinalIgnoreCase))
        {
            return (SessionStatus.AwaitingInput, "needs approval", eventTime);
        }

        var lastActivity = lastRecord ?? lastWrite;
        bool recentlyActive = DateTimeOffset.UtcNow - lastActivity <= workingWindow;
        return recentlyActive || lastEvent?.Type == "task_started"
            ? (SessionStatus.Working, null, lastActivity)
            : (SessionStatus.Unknown, null, lastActivity);
    }

    /// <summary>
    /// Finds the last turn-lifecycle <c>event_msg</c> and the time of the last record. If the
    /// file can't be read, the last answer is used again.
    /// </summary>
    /// <param name="path">The rollout to read</param>
    /// <returns>The event and the time of the last record, each null if not found</returns>
    private (LifecycleEvent? Event, DateTimeOffset? LastRecord) ReadEnd(string path)
    {
        var last = _lastReads.GetValueOrDefault(path);
        try
        {
            using var fs = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = fs.Length;

            // The write time isn't checked, because it can stay the same while the log grows.
            if (last?.Length != length)
            {
                // Logs are only ever added to, so a shorter one has been replaced.
                if (last?.Length > length) last = null;

                // Found first, so that anything added during the scan is read again next time.
                long nextStart = FindLastLineStart(fs, length);
                var (lastEvent, lastRecord) = last is null ? FindFromEnd(fs, length) : ScanFrom(fs, last.NextStart);
                last = new LastRead(length, nextStart, lastEvent ?? last?.Event, lastRecord ?? last?.LastRecord);
                _lastReads[path] = last;

                // Normal for a new session, but a long one should have started a turn by now.
                if (last.Event is null && length > TailBytes)
                {
                    Problems.Report("codex/no-turns", $"No turn events found in {path}");
                }
            }

            return (last.Event, last.LastRecord);
        }
        catch (Exception ex)
        {
            Problems.Report("codex/rollout-read", $"Couldn't read {path}", ex, mayBeTemporary: true);
            return (last?.Event, last?.LastRecord);
        }
    }

    /// <summary>
    /// Reads a log for the first time, starting with the end and going further back if
    /// there's no event there. A turn only logs its start and end, so a long one can push its
    /// <c>task_started</c> well outside the tail.
    /// </summary>
    private static (LifecycleEvent? Event, DateTimeOffset? LastRecord) FindFromEnd(FileStream fs, long length)
    {
        for (long window = TailBytes; ; window *= 4)
        {
            long start = Math.Max(0, length - window);
            var found = ScanFrom(fs, start);
            if (found.Event is not null || start == 0) return found;
        }
    }

    /// <summary>Finds where the last line starts, which is the end if that line is complete.</summary>
    private static long FindLastLineStart(FileStream fs, long length)
    {
        var buffer = new byte[4096];
        for (long end = length; end > 0;)
        {
            long start = Math.Max(0, end - buffer.Length);
            var block = buffer.AsSpan(0, (int)(end - start));
            fs.Seek(start, SeekOrigin.Begin);
            fs.ReadExactly(block);

            int newline = block.LastIndexOf((byte)'\n');
            if (newline >= 0) return start + newline + 1;
            end = start;
        }

        return 0;
    }

    private static (LifecycleEvent? Event, DateTimeOffset? LastRecord) ScanFrom(FileStream fs, long start)
    {
        fs.Seek(start, SeekOrigin.Begin);
        using var reader = new StreamReader(fs, Encoding.UTF8, leaveOpen: true);

        LifecycleEvent? lastEvent = null;
        string? line, lastLine = null, previousLine = null;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            lastEvent = ParseLifecycle(line) ?? lastEvent;
            (previousLine, lastLine) = (lastLine, line);
        }

        // The last line might only be half written.
        return (lastEvent, ParseTime(lastLine) ?? ParseTime(previousLine));
    }

    private static DateTimeOffset? ParseTime(string? line)
    {
        if (line is null) return null;

        try
        {
            using var doc = JsonDocument.Parse(line);
            return GetTime(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static LifecycleEvent? ParseLifecycle(string line)
    {
        // Most of a long turn is messages and tool output, which aren't worth parsing.
        if (!line.Contains("\"event_msg\"", StringComparison.Ordinal)) return null;

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (GetString(root, "type") != "event_msg") return null;
            if (!root.TryGetProperty("payload", out var payload)) return null;

            var type = GetString(payload, "type");
            if (type is null) return null;

            bool isLifecycle = type is "task_started" or "task_complete" or "turn_aborted"
                || type.Contains("approval", StringComparison.OrdinalIgnoreCase);

            return isLifecycle ? new LifecycleEvent(type, GetString(payload, "reason"), GetTime(root)) : null;
        }
        catch
        {
            // A partial first line, because we started partway through the file.
            return null;
        }
    }

    private static DateTimeOffset? GetTime(JsonElement record)
        => DateTimeOffset.TryParse(
            GetString(record, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
                ? time.ToUniversalTime()
                : null;

    private static string? GetString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
}
