using AgentMonitor.Core.Sessions;
using AgentMonitor.Providers.Codex;
using AgentMonitor.Providers.Codex.Internal;
using Xunit;

public class CodexRolloutTests : IDisposable
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(6);

    private readonly string _dir;
    private readonly RolloutStatusReader _reader = new();

    public CodexRolloutTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "amcx-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static string Event(string ptype)
        => "{\"type\":\"event_msg\",\"payload\":{\"type\":\"" + ptype + "\"}}";

    private const string AssistantMsg =
        "{\"type\":\"response_item\",\"payload\":{\"type\":\"message\",\"role\":\"assistant\"}}";

    private string Write(string content, DateTime mtimeUtc)
    {
        var path = Path.Combine(_dir, "rollout-x.jsonl");
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, mtimeUtc);
        return path;
    }

    [Fact]
    public void TaskComplete_reads_as_awaiting_finished()
    {
        // A trailing token_count after task_complete must be ignored.
        var path = Write(
            Event("task_started") + "\n" + AssistantMsg + "\n" + Event("task_complete") + "\n"
            + "{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\"}}\n",
            DateTime.UtcNow.AddMinutes(-2));

        var (status, detail, _) = _reader.Read(path, Window);
        Assert.Equal(SessionStatus.AwaitingInput, status);
        Assert.Equal("finished", detail);
    }

    private static string At(DateTimeOffset time, string record) => $"{{\"timestamp\":\"{time:o}\"," + record[1..];

    [Theory]
    [InlineData("task_complete")]
    [InlineData("turn_aborted")]
    [InlineData("exec_approval_request")]
    public void Ended_turn_is_dated_by_its_event_and_not_the_file(string type)
    {
        var ended = DateTimeOffset.UtcNow.AddMinutes(-1);
        var path = Write(
            At(ended.AddMinutes(-30), Event("task_started")) + "\n" + At(ended, Event(type)) + "\n"
            + At(ended.AddSeconds(20), Event("token_count")) + "\n",
            ended.UtcDateTime.AddMinutes(-30));

        Assert.Equal(ended, _reader.Read(path, Window).LastActivity);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"timestamp\":\"2026-")]
    public void Running_turn_is_dated_by_its_last_whole_record(string halfWritten)
    {
        var latest = DateTimeOffset.UtcNow.AddMinutes(-1);
        var path = Write(
            At(latest.AddMinutes(-30), Event("task_started")) + "\n" + At(latest, AssistantMsg) + "\n" + halfWritten,
            latest.UtcDateTime.AddMinutes(-30));

        var (status, _, lastActivity) = _reader.Read(path, Window);
        Assert.Equal(SessionStatus.Working, status);
        Assert.Equal(latest, lastActivity);
    }

    [Fact]
    public void Growing_log_is_followed_through_half_written_lines()
    {
        var start = DateTimeOffset.UtcNow.AddMinutes(-10);
        var path = Write(At(start, Event("task_started")) + "\n", start.UtcDateTime);
        Assert.Equal(start, _reader.Read(path, Window).LastActivity);

        var message = At(start.AddMinutes(1), AssistantMsg) + "\n";
        File.AppendAllText(path, message[..40]);
        Assert.Equal(start, _reader.Read(path, Window).LastActivity);

        // More than the tail, so the start of the turn has to be remembered.
        File.AppendAllText(path, message[40..] + string.Concat(Enumerable.Repeat(message, 1000)));
        var (status, _, lastActivity) = _reader.Read(path, Window);
        Assert.Equal(SessionStatus.Working, status);
        Assert.Equal(start.AddMinutes(1), lastActivity);

        var end = At(start.AddMinutes(2), Event("task_complete"));
        File.AppendAllText(path, end[..50]);
        Assert.Equal(SessionStatus.Working, _reader.Read(path, Window).Status);

        File.AppendAllText(path, end[50..] + "\n");
        Assert.Equal(SessionStatus.AwaitingInput, _reader.Read(path, Window).Status);
        Assert.Equal(start.AddMinutes(2), _reader.Read(path, Window).LastActivity);
    }

    [Fact]
    public void Only_what_was_added_is_read()
    {
        var path = Write(Event("task_started") + "\n", DateTime.UtcNow.AddMinutes(-2));
        _reader.Read(path, Window);

        // Blank out the start of the turn. A reader that goes back to it won't find it.
        File.WriteAllText(path, new string(' ', Event("task_started").Length) + "\n" + AssistantMsg + "\n");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-2));

        Assert.Equal(SessionStatus.Working, _reader.Read(path, Window).Status);
        Assert.Equal(SessionStatus.Unknown, new RolloutStatusReader().Read(path, Window).Status);
    }

    [Fact]
    public void Shorter_log_is_read_afresh()
    {
        var path = Write(Event("task_started") + "\n" + AssistantMsg + "\n", DateTime.UtcNow.AddMinutes(-2));
        _reader.Read(path, Window);

        Write(Event("task_complete") + "\n", DateTime.UtcNow.AddMinutes(-2));

        Assert.Equal(SessionStatus.AwaitingInput, _reader.Read(path, Window).Status);
    }

    [Fact]
    public void Locked_log_keeps_its_last_status()
    {
        var path = Write(Event("task_complete") + "\n", DateTime.UtcNow.AddMinutes(-2));
        _reader.Read(path, Window);

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(SessionStatus.AwaitingInput, _reader.Read(path, Window).Status);
        }
    }

    [Fact]
    public void TaskStarted_without_completion_reads_as_working()
    {
        var path = Write(Event("task_started") + "\n" + AssistantMsg + "\n",
            DateTime.UtcNow.AddMinutes(-2)); // stale, but turn still open

        Assert.Equal(SessionStatus.Working, _reader.Read(path, Window).Status);
    }

    [Theory]
    [InlineData(100_000)]
    [InlineData(600_000)]
    public void Long_turn_reads_as_working_when_its_start_is_outside_the_tail(int outputLength)
    {
        // Spread over many lines, as a real turn's output is.
        var line = "{\"type\":\"response_item\",\"payload\":{\"type\":\"function_call_output\",\"output\":\""
            + new string('x', 1000) + "\"}}\n";
        var path = Write(
            Event("task_complete") + "\n" + Event("task_started") + "\n"
            + string.Concat(Enumerable.Repeat(line, outputLength / 1000)),
            DateTime.UtcNow.AddMinutes(-2));

        Assert.Equal(SessionStatus.Working, _reader.Read(path, Window).Status);
    }

    [Theory]
    [InlineData("interrupted", SessionStatus.Idle)]
    [InlineData("budget_limited", SessionStatus.AwaitingInput)]
    public void Aborted_turn_is_not_working_even_just_after_the_write(string reason, SessionStatus expected)
    {
        var path = Write(
            Event("task_started") + "\n"
            + "{\"type\":\"event_msg\",\"payload\":{\"type\":\"turn_aborted\",\"reason\":\"" + reason + "\"}}\n",
            DateTime.UtcNow);

        Assert.Equal(expected, _reader.Read(path, Window).Status);
    }

    [Fact]
    public void Turn_started_after_an_abort_reads_as_working()
    {
        var path = Write(Event("turn_aborted") + "\n" + Event("task_started") + "\n",
            DateTime.UtcNow.AddMinutes(-2));

        Assert.Equal(SessionStatus.Working, _reader.Read(path, Window).Status);
    }

    [Fact]
    public void Approval_request_reads_as_awaiting()
    {
        var path = Write(Event("task_started") + "\n" + Event("exec_approval_request") + "\n",
            DateTime.UtcNow.AddMinutes(-2));

        var (status, detail, _) = _reader.Read(path, Window);
        Assert.Equal(SessionStatus.AwaitingInput, status);
        Assert.Equal("needs approval", detail);
    }

    [Fact]
    public void Recent_writes_read_as_working_even_without_lifecycle_event()
    {
        var path = Write(AssistantMsg + "\n", DateTime.UtcNow); // just written
        Assert.Equal(SessionStatus.Working, _reader.Read(path, Window).Status);
    }
}

public class CodexScannerTests : IDisposable
{
    private const string Sid = "019f03c3-8d19-7f63-be89-1611e9639e78";

    private readonly string _root;

    public CodexScannerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "amcxs-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(_root, "sessions", "2026", "06", "26"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private string WriteRollout(string name, DateTime mtimeUtc, string cwd = @"D:\proj")
    {
        var path = Path.Combine(_root, "sessions", "2026", "06", "26", name);
        var meta = "{\"type\":\"session_meta\",\"payload\":{\"session_id\":\"" + Sid
            + "\",\"cwd\":\"" + cwd.Replace("\\", "\\\\") + "\",\"originator\":\"Codex CLI\"}}";
        File.WriteAllText(path, meta + "\n{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}\n");
        File.SetLastWriteTimeUtc(path, mtimeUtc);
        return path;
    }

    [Theory]
    [InlineData(Sid, "Codex Desktop", "codex://threads/" + Sid)]
    [InlineData(Sid, "codex_work_desktop", "codex://threads/" + Sid)]
    [InlineData(Sid, "air-plugin:rider", null)]
    [InlineData(Sid, "Claude Code", null)]
    [InlineData(Sid, "codex-tui", null)]
    [InlineData(Sid, null, null)]
    [InlineData("new?prompt=x", "Codex Desktop", null)]
    public void Only_desktop_threads_with_a_valid_id_get_a_link(string id, string? originator, string? expected)
        => Assert.Equal(expected, CodexProvider.OpenUriFor(id, originator));

    [Fact]
    public void Rollout_is_found_while_codex_has_it_open_for_writing()
    {
        var path = WriteRollout("rollout-open.jsonl", DateTime.UtcNow);
        using var codex = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

        var recent = new RolloutScanner(new CodexPaths(_root)).RecentSessions(TimeSpan.FromMinutes(15), DateTimeOffset.UtcNow);

        Assert.Equal(Sid, Assert.Single(recent).SessionId);
    }

    [Fact]
    public void Only_rollouts_within_the_recency_window_are_returned()
    {
        var now = new DateTimeOffset(2026, 6, 26, 18, 0, 0, TimeSpan.Zero);
        WriteRollout("rollout-recent.jsonl", now.UtcDateTime.AddMinutes(-5));
        WriteRollout("rollout-old.jsonl", now.UtcDateTime.AddHours(-3));

        var scanner = new RolloutScanner(new CodexPaths(_root));
        var recent = scanner.RecentSessions(TimeSpan.FromMinutes(15), now);

        Assert.Single(recent);
        Assert.Equal(Sid, recent[0].SessionId);
        Assert.Equal("Codex CLI", recent[0].Originator);
    }
}
