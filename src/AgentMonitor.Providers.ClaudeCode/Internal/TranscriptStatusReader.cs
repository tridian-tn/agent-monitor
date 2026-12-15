using System.Text;
using System.Text.Json;
using AgentMonitor.Core.Diagnostics;
using AgentMonitor.Core.Sessions;

namespace AgentMonitor.Providers.ClaudeCode.Internal;

/// <summary>
/// Tails a session <c>.jsonl</c> transcript and infers status from the recency of
/// writes plus the most recent assistant record's <c>stop_reason</c>.
///
/// Empirically, an idle interactive session usually rests at a <c>tool_use</c>
/// record (paused at a permission prompt or between turns), not a clean
/// <c>end_turn</c>. So the rules are:
/// <list type="bullet">
///   <item><c>end_turn</c> at any time =&gt; AwaitingInput ("finished").</item>
///   <item>written within <paramref name="workingWindow"/> =&gt; Working (streaming).</item>
///   <item>quiet for at least <paramref name="idleThreshold"/> =&gt; AwaitingInput
///   ("idle" — finished, blocked on approval, or a long-running tool).</item>
///   <item>in between =&gt; Working (a tool is probably still running).</item>
/// </list>
/// The idle case is inherently ambiguous from the transcript alone; Stop /
/// Notification hooks resolve it exactly.
/// </summary>
internal sealed class TranscriptStatusReader
{
    private const int TailBytes = 64 * 1024;

    // The first prompt's attachments alone can be several hundred KB.
    private const int ExpectReplyBytes = 1024 * 1024;

    // What was found in each transcript last time, for when it hasn't changed since.
    private readonly Dictionary<string, LastRead> _lastReads = new();

    /// <summary>What was found in a transcript.</summary>
    /// <param name="Length">The file's length when it was read</param>
    /// <param name="WriteTime">The file's write time when it was read</param>
    /// <param name="Found">What the records said</param>
    private sealed record LastRead(long Length, DateTime WriteTime, Records Found);

    /// <summary>What the end of a transcript says.</summary>
    /// <param name="StopReason">The last assistant record's stop reason</param>
    /// <param name="AssistantTime">The last assistant record's timestamp</param>
    /// <param name="TurnTime">The timestamp of the last user or assistant record</param>
    private sealed record Records(string? StopReason, DateTimeOffset? AssistantTime, DateTimeOffset? TurnTime)
    {
        public static readonly Records None = new(null, null, null);
    }

    public (SessionStatus Status, string? Detail, DateTimeOffset? LastActivity) Read(
        string path, TimeSpan workingWindow, TimeSpan idleThreshold)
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

        TimeSpan age = DateTimeOffset.UtcNow - lastWrite;
        var found = ReadEnd(path);
        var (lastAssistantStop, lastAssistantTime) = (found.StopReason, found.AssistantTime);

        // A finished turn is the unambiguous "awaiting you" signal. Date it by the
        // assistant turn itself, not the file's write time: merely opening an old
        // session touches the transcript, which would otherwise make a turn that
        // finished weeks ago look like it just landed and ping you for nothing.
        if (lastAssistantStop == "end_turn")
            return (SessionStatus.AwaitingInput, Strings.DetailFinished, lastAssistantTime ?? lastWrite);

        // Actively appending => the agent is streaming output / working.
        if (age <= workingWindow)
            return (SessionStatus.Working, null, lastWrite);

        // Quiet for a while at a non-finished record: most often paused on a
        // permission prompt or otherwise waiting on you. Surface it as awaiting
        // input (a long-running tool will occasionally show here — hooks fix that).
        if (age >= idleThreshold)
            return (SessionStatus.AwaitingInput, Strings.DetailIdle, lastWrite);

        // Recently paused: a tool is probably still running.
        return (SessionStatus.Working, null, lastWrite);
    }

    /// <summary>Reads when the most recent assistant record was written.</summary>
    /// <param name="path">The transcript to read</param>
    /// <returns>The record's own timestamp, or null if there's no dated assistant record</returns>
    public DateTimeOffset? ReadLastAssistantTime(string path) => ReadEnd(path).AssistantTime;

    /// <summary>
    /// Reads when the most recent user or assistant record was written. A user record comes
    /// from a prompt, a tool's result, or you turning down or interrupting a tool.
    /// </summary>
    /// <param name="path">The transcript to read</param>
    /// <returns>The record's own timestamp, or null if there's no dated record</returns>
    public DateTimeOffset? ReadLastTurnRecordTime(string path) => ReadEnd(path).TurnTime;

    /// <summary>
    /// Finds the last assistant record, starting with the end of the file and reading
    /// further back if it isn't there, because a single record can be larger than the tail.
    /// If the file hasn't changed, or can't be read, the last answer is used again.
    /// </summary>
    private Records ReadEnd(string path)
    {
        var last = _lastReads.GetValueOrDefault(path);
        try
        {
            using var fs = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = fs.Length;
            var writeTime = File.GetLastWriteTimeUtc(fs.SafeFileHandle);

            if (last is null || last.Length != length || last.WriteTime != writeTime)
            {
                last = new LastRead(length, writeTime, FindLastAssistant(fs, length, path));
                _lastReads[path] = last;
            }

            return last.Found;
        }
        catch (Exception ex)
        {
            Problems.Report("claude/transcript-read", $"Couldn't read {path}", ex, mayBeTemporary: true);
            return last?.Found ?? Records.None;
        }
    }

    private static Records FindLastAssistant(FileStream fs, long length, string path)
    {
        for (long window = TailBytes; ; window *= 4)
        {
            long start = Math.Max(0, length - window);
            var (foundAssistant, records) = ScanFrom(fs, start);

            // Any user record after it is in the same stretch, so it's been seen too.
            if (foundAssistant) return records;
            if (start > 0) continue;

            // Normal for a new session, but a long one should have had a reply by now.
            if (length > ExpectReplyBytes)
            {
                Problems.Report("claude/no-assistant", $"No assistant records found in {path}");
            }

            return records;
        }
    }

    private static (bool FoundAssistant, Records Records) ScanFrom(FileStream fs, long start)
    {
        fs.Seek(start, SeekOrigin.Begin);
        using var reader = new StreamReader(fs, Encoding.UTF8, leaveOpen: true);

        bool foundAssistant = false;
        var records = Records.None;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            var (type, stopReason, timestamp) = ParseRecord(line);
            if (type == "assistant")
            {
                foundAssistant = true;
                records = records with { StopReason = stopReason, AssistantTime = timestamp };
            }

            if (type is "assistant" or "user" && timestamp is not null) records = records with { TurnTime = timestamp };
        }

        return (foundAssistant, records);
    }

    private static (string? Type, string? StopReason, DateTimeOffset? Timestamp) ParseRecord(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            var type = root.TryGetProperty("type", out var typeValue) && typeValue.ValueKind == JsonValueKind.String
                ? typeValue.GetString()
                : null;
            if (type is not ("assistant" or "user")) return (null, null, null);

            DateTimeOffset? timestamp = null;
            if (root.TryGetProperty("timestamp", out var ts)
                && ts.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(ts.GetString(), out var parsedTs))
            {
                timestamp = parsedTs.ToUniversalTime();
            }

            if (type == "assistant"
                && root.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.Object
                && message.TryGetProperty("stop_reason", out var stop)
                && stop.ValueKind == JsonValueKind.String)
            {
                return (type, stop.GetString(), timestamp);
            }

            return (type, null, timestamp);
        }
        catch
        {
            // A partial first line (we seeked into the middle of the file) or any
            // non-JSON line: ignore it.
            return (null, null, null);
        }
    }
}
