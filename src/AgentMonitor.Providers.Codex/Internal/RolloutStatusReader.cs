using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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
///   <item>a tool call that needs your approval and has no result yet → awaiting you.</item>
///   <item><c>task_started</c> (no completion yet) or recent writes → working.</item>
/// </list>
/// Current versions of Codex don't log approval requests themselves, only the tool calls
/// that lead to them. Nothing is logged when you approve one either, so it reads as awaiting
/// you until the call has a result.
/// </summary>
internal sealed partial class RolloutStatusReader
{
    private const int TailBytes = 64 * 1024;

    // Long enough to leave out calls that are refused, or were already allowed and are quick.
    private static readonly TimeSpan ApprovalDelay = TimeSpan.FromSeconds(3);

    // Where each log had been read to, so that only what's been added has to be read.
    private readonly Dictionary<string, LastRead> _lastReads = new();

    /// <summary>What's known about a log so far.</summary>
    /// <param name="Length">The log's length when it was read</param>
    /// <param name="NextStart">The start of the first line that wasn't complete</param>
    /// <param name="State">What its records said</param>
    private sealed record LastRead(long Length, long NextStart, LogState State);

    /// <summary>What a log's records say about the session.</summary>
    /// <param name="Event">The last turn-lifecycle event</param>
    /// <param name="LastRecord">The time of the last record</param>
    /// <param name="Reviewer">Who approves requests in this turn, or null if it doesn't say</param>
    /// <param name="Approvals">When each unanswered call that needs approval was made, by call ID</param>
    private sealed record LogState(
        LifecycleEvent? Event,
        DateTimeOffset? LastRecord,
        string? Reviewer,
        ImmutableDictionary<string, DateTimeOffset> Approvals)
    {
        public static readonly LogState Empty = new(null, null, null, ImmutableDictionary<string, DateTimeOffset>.Empty);
    }

    private sealed record LifecycleEvent(string Type, string? AbortReason, DateTimeOffset? Time);

    /// <summary>
    /// Works out a session's status. Times come from the records themselves where possible,
    /// because the file's write time can stay at the start of a turn until well after it ends.
    /// </summary>
    /// <param name="path">The rollout to read</param>
    /// <param name="workingWindow">How recent the last write has to be to count as working</param>
    /// <returns>
    /// The status, with the time the turn ended or approval was needed. Otherwise, it's the
    /// time of the latest record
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

        var state = ReadEnd(path);
        var lastEvent = state.Event;
        var eventTime = lastEvent?.Time ?? lastWrite;

        if (lastEvent?.Type == "task_complete") return (SessionStatus.AwaitingInput, Strings.DetailFinished, eventTime);

        // Checked before recency, because the abort itself is a recent write.
        if (lastEvent?.Type == "turn_aborted")
        {
            return lastEvent.AbortReason == "budget_limited"
                ? (SessionStatus.AwaitingInput, Strings.DetailBudgetLimit, eventTime)
                : (SessionStatus.Idle, Strings.DetailInterrupted, eventTime);
        }

        if (lastEvent is not null && lastEvent.Type.Contains("approval", StringComparison.OrdinalIgnoreCase))
        {
            return (SessionStatus.AwaitingInput, Strings.DetailNeedsApproval, eventTime);
        }

        if (state.Approvals.Count > 0 && state.Reviewer is null or "user")
        {
            var asked = state.Approvals.Values.Min();
            if (DateTimeOffset.UtcNow - asked >= ApprovalDelay) return (SessionStatus.AwaitingInput, Strings.DetailNeedsApproval, asked);
        }

        var lastActivity = state.LastRecord ?? lastWrite;
        bool recentlyActive = DateTimeOffset.UtcNow - lastActivity <= workingWindow;
        return recentlyActive || lastEvent?.Type == "task_started"
            ? (SessionStatus.Working, null, lastActivity)
            : (SessionStatus.Unknown, null, lastActivity);
    }

    /// <summary>
    /// Reads whatever's been added to a log. If the file can't be read, the last answer is
    /// used again.
    /// </summary>
    /// <param name="path">The rollout to read</param>
    /// <returns>What the log says, which is empty if it's never been read</returns>
    private LogState ReadEnd(string path)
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
                var state = last is null ? FindFromEnd(fs, length) : ScanFrom(fs, last.NextStart, last.State);
                last = new LastRead(length, nextStart, state);
                _lastReads[path] = last;

                // Normal for a new session, but a long one should have started a turn by now.
                if (state.Event is null && length > TailBytes)
                {
                    Problems.Report("codex/no-turns", $"No turn events found in {path}");
                }
            }

            return last.State;
        }
        catch (Exception ex)
        {
            Problems.Report("codex/rollout-read", $"Couldn't read {path}", ex, mayBeTemporary: true);
            return last?.State ?? LogState.Empty;
        }
    }

    /// <summary>
    /// Reads a log for the first time, starting with the end and going further back if
    /// there's no event there. A turn only logs its start and end, so a long one can push its
    /// <c>task_started</c> well outside the tail.
    /// </summary>
    private static LogState FindFromEnd(FileStream fs, long length)
    {
        for (long window = TailBytes; ; window *= 4)
        {
            long start = Math.Max(0, length - window);
            var found = ScanFrom(fs, start, LogState.Empty);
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

    /// <summary>Reads from a position to the end of the log.</summary>
    /// <param name="fs">The log</param>
    /// <param name="start">Where to start</param>
    /// <param name="state">What the log said before that</param>
    /// <returns>What the log says now</returns>
    private static LogState ScanFrom(FileStream fs, long start, LogState state)
    {
        fs.Seek(start, SeekOrigin.Begin);
        using var reader = new StreamReader(fs, Encoding.UTF8, leaveOpen: true);

        string? line, lastLine = null, previousLine = null;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            state = Apply(line, state);
            (previousLine, lastLine) = (lastLine, line);
        }

        // The last line might only be half written.
        return state with { LastRecord = ParseTime(lastLine) ?? ParseTime(previousLine) ?? state.LastRecord };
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

    private static LogState Apply(string line, LogState state)
    {
        // Most of a long turn is messages and tool output, which aren't worth parsing.
        bool worthParsing = line.Contains("\"event_msg\"", StringComparison.Ordinal)
            || line.Contains("\"turn_context\"", StringComparison.Ordinal)
            || line.Contains("request_permissions", StringComparison.Ordinal)
            || line.Contains("require_escalated", StringComparison.Ordinal)
            || (state.Approvals.Count > 0 && line.Contains("_call_output\"", StringComparison.Ordinal));
        if (!worthParsing) return state;

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("payload", out var payload)) return state;

            return GetString(root, "type") switch
            {
                "event_msg" => ApplyEvent(payload, GetTime(root), state),
                "turn_context" => state with { Reviewer = GetString(payload, "approvals_reviewer") },
                "response_item" => ApplyToolCall(payload, GetTime(root), state),
                _ => state,
            };
        }
        catch
        {
            // A partial first line, because we started partway through the file.
            return state;
        }
    }

    private static LogState ApplyEvent(JsonElement payload, DateTimeOffset? time, LogState state)
    {
        var type = GetString(payload, "type");
        if (type is null) return state;

        var lifecycle = new LifecycleEvent(type, GetString(payload, "reason"), time);

        // Nothing from before the start or end of a turn can still be waiting.
        if (type is "task_started" or "task_complete" or "turn_aborted")
        {
            return LogState.Empty with { Event = lifecycle, LastRecord = state.LastRecord };
        }

        return type.Contains("approval", StringComparison.OrdinalIgnoreCase) ? state with { Event = lifecycle } : state;
    }

    private static LogState ApplyToolCall(JsonElement payload, DateTimeOffset? time, LogState state)
    {
        if (GetString(payload, "call_id") is not string id) return state;

        switch (GetString(payload, "type"))
        {
            case "custom_tool_call_output" or "function_call_output":
                return state with { Approvals = state.Approvals.Remove(id) };

            case "custom_tool_call" or "function_call" when time is not null && NeedsApproval(payload):
                return state with { Approvals = state.Approvals.SetItem(id, time.Value) };

            default:
                return state;
        }
    }

    /// <summary>
    /// Checks whether a tool call asks for more access. Codex can call the tool directly, or
    /// from a script that it passes to its <c>exec</c> tool.
    /// </summary>
    /// <param name="call">The tool call's payload</param>
    /// <returns>True if it asks for more access</returns>
    private static bool NeedsApproval(JsonElement call)
    {
        var name = GetString(call, "name");
        if (name == "request_permissions") return true;

        if (GetString(call, "arguments") is string arguments) return IsEscalated(arguments);

        return name == "exec"
            && GetString(call, "input") is string script
            && ScriptParts().Matches(script).Any(m => m.Groups["approval"].Success);
    }

    private static bool IsEscalated(string arguments)
    {
        try
        {
            using var doc = JsonDocument.Parse(arguments);
            return GetString(doc.RootElement, "sandbox_permissions") == "require_escalated";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Finds the parts of a script that ask for approval. It also matches whole strings and
    /// comments, so that the search skips over anything inside them, such as a command or patch
    /// that mentions approvals.
    /// </summary>
    [GeneratedRegex(
        """
        (?<approval>
            \btools\.request_permissions\s*\(
            | (?: \bsandbox_permissions | "sandbox_permissions" | 'sandbox_permissions' )
              \s*:\s*
              (?: "require_escalated" | 'require_escalated' | `require_escalated` )
        )
        | "(?: \\. | [^"\\] )*"
        | '(?: \\. | [^'\\] )*'
        | `(?: \\. | [^`\\] )*`
        | //[^\n]*
        | /\*.*?\*/
        """,
        RegexOptions.IgnorePatternWhitespace | RegexOptions.Singleline)]
    private static partial Regex ScriptParts();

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
