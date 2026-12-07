using AgentMonitor.Core.Sessions;
using AgentMonitor.Providers.ClaudeCode.Internal;
using Xunit;

public class TranscriptStatusReaderTests : IDisposable
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(30);

    private readonly string _dir;
    private readonly TranscriptStatusReader _reader = new();

    public TranscriptStatusReaderTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "amtr-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string Write(string content, DateTime mtimeUtc)
    {
        var path = Path.Combine(_dir, "t.jsonl");
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, mtimeUtc);
        return path;
    }

    private static string Assistant(DateTimeOffset time)
        => $$"""{"type":"assistant","timestamp":"{{time:o}}"}""" + "\n";

    [Fact]
    public void New_record_is_noticed_and_a_locked_file_keeps_the_last_answer()
    {
        var first = DateTimeOffset.UtcNow.AddMinutes(-10);
        var path = Write(Assistant(first), first.UtcDateTime);
        Assert.Equal(first, _reader.ReadLastAssistantTime(path));

        File.AppendAllText(path, Assistant(first.AddMinutes(1)));
        Assert.Equal(first.AddMinutes(1), _reader.ReadLastAssistantTime(path));

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(first.AddMinutes(1), _reader.ReadLastAssistantTime(path));
        }
    }

    [Fact]
    public void Unchanged_file_is_not_read_again()
    {
        var time = DateTimeOffset.UtcNow.AddMinutes(-10);
        var path = Write(Assistant(time), time.UtcDateTime);
        _reader.ReadLastAssistantTime(path);

        // Different content, but the same length and write time.
        Write(Assistant(time.AddMinutes(1)), time.UtcDateTime);

        Assert.Equal(time, _reader.ReadLastAssistantTime(path));
    }

    [Theory]
    [InlineData(@"D:\TodoListMcp", "D--TodoListMcp")]
    [InlineData(@"C:\Users\a.b\my_app (2)", "C--Users-a-b-my-app--2-")]
    public void Project_folder_replaces_everything_but_letters_and_digits(string cwd, string expected)
        => Assert.Equal(expected, ClaudePaths.SlugForCwd(cwd));

    [Fact]
    public void Transcript_in_another_project_folder_is_found_even_if_it_moves()
    {
        var paths = new ClaudePaths(_dir);
        var first = Path.Combine(_dir, "projects", "first", "s.jsonl");
        var second = Path.Combine(_dir, "projects", "second", "s.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(first)!);
        Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        File.WriteAllText(first, "");

        Assert.Equal(first, paths.FindTranscript("s", @"D:\elsewhere"));
        Assert.Equal(first, paths.FindTranscript("s", @"D:\elsewhere"));

        File.Move(first, second);
        Assert.Equal(second, paths.FindTranscript("s", @"D:\elsewhere"));
    }

    [Fact]
    public void EndTurn_with_trailing_attachment_reads_as_finished()
    {
        // The last *line* is an attachment; the reader must scan back to the
        // assistant record's stop_reason.
        var path = Write(
            "{\"type\":\"assistant\",\"message\":{\"stop_reason\":\"end_turn\"}}\n{\"type\":\"attachment\"}\n",
            DateTime.UtcNow.AddMinutes(-2));

        var (status, detail, _) = _reader.Read(path, Window, Idle);

        Assert.Equal(SessionStatus.AwaitingInput, status);
        Assert.Equal("finished", detail);
    }

    [Theory]
    [InlineData(100_000)]
    [InlineData(600_000)]
    public void Finds_the_last_assistant_record_when_it_is_larger_than_the_tail(int textLength)
    {
        var finished = DateTimeOffset.UtcNow.AddMinutes(-1);
        var text = new string('x', textLength);
        var path = Write(
            $"{{\"type\":\"assistant\",\"timestamp\":\"{finished.AddHours(-1):o}\",\"message\":{{\"stop_reason\":\"tool_use\"}}}}\n"
            + $"{{\"type\":\"assistant\",\"timestamp\":\"{finished:o}\",\"message\":{{\"text\":\"{text}\",\"stop_reason\":\"end_turn\"}}}}\n",
            DateTime.UtcNow);

        Assert.Equal(finished, _reader.ReadLastAssistantTime(path));
        Assert.Equal(SessionStatus.AwaitingInput, _reader.Read(path, Window, Idle).Status);
    }

    [Fact]
    public void EndTurn_dates_finished_by_assistant_timestamp_not_file_mtime()
    {
        // Reopening an old session touches the transcript (fresh mtime) without
        // adding a turn. LastActivity must reflect when the turn *finished* (the
        // assistant record's timestamp), not the just-now write time — otherwise
        // a weeks-old session pings as if it just became ready.
        var turnFinished = DateTimeOffset.UtcNow.AddDays(-30);
        var path = Write(
            $"{{\"type\":\"assistant\",\"timestamp\":\"{turnFinished:o}\",\"message\":{{\"stop_reason\":\"end_turn\"}}}}\n",
            DateTime.UtcNow); // touched just now

        var (status, detail, lastActivity) = _reader.Read(path, Window, Idle);

        Assert.Equal(SessionStatus.AwaitingInput, status);
        Assert.Equal("finished", detail);
        Assert.NotNull(lastActivity);
        Assert.True(
            DateTimeOffset.UtcNow - lastActivity!.Value > TimeSpan.FromDays(1),
            "LastActivity should be the old turn time, not the fresh file mtime.");
    }

    [Fact]
    public void Recent_tooluse_reads_as_working()
    {
        var path = Write(
            "{\"type\":\"assistant\",\"message\":{\"stop_reason\":\"tool_use\"}}\n",
            DateTime.UtcNow);

        Assert.Equal(SessionStatus.Working, _reader.Read(path, Window, Idle).Status);
    }

    [Fact]
    public void Stale_tooluse_reads_as_awaiting_idle()
    {
        var path = Write(
            "{\"type\":\"assistant\",\"message\":{\"stop_reason\":\"tool_use\"}}\n",
            DateTime.UtcNow.AddMinutes(-2));

        var (status, detail, _) = _reader.Read(path, Window, Idle);

        Assert.Equal(SessionStatus.AwaitingInput, status);
        Assert.Equal("idle", detail);
    }

    [Fact]
    public void Empty_transcript_does_not_crash_or_report_finished()
    {
        var path = Write("", DateTime.UtcNow.AddMinutes(-2));
        var (_, detail, _) = _reader.Read(path, Window, Idle);
        Assert.NotEqual("finished", detail);
    }

    [Fact]
    public void Transcript_with_no_assistant_record_is_not_reported_finished()
    {
        // Only a user record, at rest — must never be mistaken for a completed turn.
        var path = Write(
            "{\"type\":\"user\",\"message\":{\"role\":\"user\"}}\n",
            DateTime.UtcNow.AddMinutes(-2));

        var (_, detail, _) = _reader.Read(path, Window, Idle);
        Assert.NotEqual("finished", detail);
    }
}
