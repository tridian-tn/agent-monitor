using System.Text.Json;
using AgentMonitor.Core.Sessions;
using AgentMonitor.Providers.ClaudeCode.Internal;
using Xunit;

public class HookStatusInterpreterTests : IDisposable
{
    private const string Sid = "11111111-2222-3333-4444-555555555555";
    private const string Cwd = @"D:\Demo";

    private readonly string _root;
    private readonly ClaudePaths _paths;
    private readonly string _transcript;

    public HookStatusInterpreterTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "amhi-" + Guid.NewGuid().ToString("N")[..8]);
        var slug = ClaudePaths.SlugForCwd(Cwd);
        Directory.CreateDirectory(Path.Combine(_root, "projects", slug));
        Directory.CreateDirectory(Path.Combine(_root, "agent-monitor", "status"));
        _transcript = Path.Combine(_root, "projects", slug, Sid + ".jsonl");
        File.WriteAllText(_transcript, "{\"type\":\"assistant\",\"message\":{\"stop_reason\":\"tool_use\"}}\n");
        _paths = new ClaudePaths(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static SessionRecord Record(string? tempo = null)
        => new() { Pid = 1, SessionId = Sid, Cwd = Cwd, Tempo = tempo };

    private void WriteMarker(string evt, DateTimeOffset ts, string? message = null, string? notificationType = null)
        => File.WriteAllText(_paths.HookStatusFile(Sid),
            JsonSerializer.Serialize(new { sessionId = Sid, @event = evt, message, notificationType, timestamp = ts.ToString("o") }));

    private void SetTranscript(DateTime utc) => File.SetLastWriteTimeUtc(_transcript, utc);

    private void WriteAssistant(DateTimeOffset ts)
        => File.WriteAllText(_transcript,
            $"{{\"type\":\"assistant\",\"timestamp\":\"{ts:o}\",\"message\":{{\"stop_reason\":\"tool_use\"}}}}\n");

    /// <summary>Writes a tool call followed by a user record, as turning the tool down does.</summary>
    private void WriteToolCallThenUser(DateTimeOffset called, DateTimeOffset answered)
    {
        File.WriteAllText(_transcript,
            $"{{\"type\":\"assistant\",\"timestamp\":\"{called:o}\",\"message\":{{\"stop_reason\":\"tool_use\"}}}}\n"
            + $"{{\"type\":\"user\",\"timestamp\":\"{answered:o}\",\"message\":{{\"content\":\"[Request interrupted by user for tool use]\"}}}}\n");
        SetTranscript(answered.UtcDateTime);
    }

    private HookStatusInterpreter Sut() => new(_paths);

    [Fact]
    public void Daemon_tempo_blocked_wins_over_recent_transcript()
    {
        SetTranscript(DateTime.UtcNow);
        Assert.Equal(SessionStatus.Blocked, Sut().Interpret(Record(tempo: "blocked")).Status);
    }

    [Fact]
    public void No_marker_falls_back_to_heuristic()
    {
        SetTranscript(DateTime.UtcNow.AddMinutes(-2)); // stale tool_use => idle awaiting
        Assert.Equal(SessionStatus.AwaitingInput, Sut().Interpret(Record()).Status);
    }

    [Fact]
    public void Stop_marker_reads_as_awaiting_finished()
    {
        SetTranscript(DateTime.UtcNow.AddMinutes(-2));
        WriteMarker("Stop", DateTimeOffset.UtcNow);
        var (status, detail, _) = Sut().Interpret(Record());
        Assert.Equal(SessionStatus.AwaitingInput, status);
        Assert.Equal("finished", detail);
    }

    [Fact]
    public void UserPromptSubmit_marker_reads_as_working()
    {
        SetTranscript(DateTime.UtcNow.AddMinutes(-2));
        WriteMarker("UserPromptSubmit", DateTimeOffset.UtcNow);
        Assert.Equal(SessionStatus.Working, Sut().Interpret(Record()).Status);
    }

    [Fact]
    public void Notification_marker_without_a_type_reads_as_awaiting_with_message()
    {
        SetTranscript(DateTime.UtcNow.AddMinutes(-2));
        WriteMarker("Notification", DateTimeOffset.UtcNow, "needs permission");
        var (status, detail, _) = Sut().Interpret(Record());
        Assert.Equal(SessionStatus.AwaitingInput, status);
        Assert.Equal("needs permission", detail);
    }

    [Theory]
    [InlineData("permission_prompt", SessionStatus.Blocked)]
    [InlineData("elicitation_dialog", SessionStatus.Blocked)]
    [InlineData("elicitation_url_dialog", SessionStatus.Blocked)]
    [InlineData("idle_prompt", SessionStatus.AwaitingInput)]
    [InlineData("auth_success", SessionStatus.AwaitingInput)]
    public void Notification_marker_is_blocked_only_for_a_prompt_holding_up_the_turn(string type, SessionStatus expected)
    {
        SetTranscript(DateTime.UtcNow.AddMinutes(-2));
        WriteMarker("Notification", DateTimeOffset.UtcNow, "Claude needs your permission", type);
        var (status, detail, _) = Sut().Interpret(Record());
        Assert.Equal(expected, status);
        Assert.Equal("Claude needs your permission", detail);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(1)] // straight after its notification
    public void Turning_down_a_blocked_prompt_falls_back_to_the_transcript(int secondsLater)
    {
        var asked = DateTimeOffset.UtcNow.AddMinutes(-3);
        WriteMarker("Notification", asked, "Claude needs your permission", "permission_prompt");
        WriteToolCallThenUser(asked.AddSeconds(-6), asked.AddSeconds(secondsLater)); // no hook fires for this

        var (status, _, lastActivity) = Sut().Interpret(Record());

        Assert.Equal(SessionStatus.AwaitingInput, status); // so it times out like any other
        Assert.Equal(asked.AddSeconds(secondsLater), lastActivity);
    }

    [Fact]
    public void Blocked_prompt_stays_blocked_with_only_older_records()
    {
        var asked = DateTimeOffset.UtcNow.AddMinutes(-3);
        WriteToolCallThenUser(asked.AddSeconds(-20), asked.AddSeconds(-10));
        WriteMarker("Notification", asked, "Claude needs your permission", "permission_prompt");

        Assert.Equal(SessionStatus.Blocked, Sut().Interpret(Record()).Status);
    }

    [Fact]
    public void Blocked_notification_then_activity_reads_as_working_resumed()
    {
        WriteMarker("Notification", DateTimeOffset.UtcNow.AddSeconds(-30), "Claude needs your permission", "permission_prompt");
        WriteAssistant(DateTimeOffset.UtcNow); // you approved it and it carried on
        Assert.Equal(SessionStatus.Working, Sut().Interpret(Record()).Status);
    }

    [Fact]
    public void Stop_then_activity_reads_as_working_resumed()
    {
        WriteMarker("Stop", DateTimeOffset.UtcNow.AddSeconds(-30));
        WriteAssistant(DateTimeOffset.UtcNow); // assistant turn newer than the marker => resumed
        Assert.Equal(SessionStatus.Working, Sut().Interpret(Record()).Status);
    }

    [Fact]
    public void Stop_then_reopened_without_a_new_turn_stays_finished()
    {
        var finished = DateTimeOffset.UtcNow.AddDays(-3);
        WriteAssistant(finished.AddSeconds(-1));
        WriteMarker("Stop", finished);
        SetTranscript(DateTime.UtcNow); // reopening touches the file

        var (status, detail, lastActivity) = Sut().Interpret(Record());

        Assert.Equal(SessionStatus.AwaitingInput, status);
        Assert.Equal("finished", detail);
        Assert.Equal(finished, lastActivity);
    }
}
