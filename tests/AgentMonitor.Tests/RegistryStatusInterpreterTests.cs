using System.Text.Json;
using AgentMonitor.Core.Sessions;
using AgentMonitor.Providers.ClaudeCode;
using AgentMonitor.Providers.ClaudeCode.Internal;
using Xunit;

public class RegistryStatusInterpreterTests : IDisposable
{
    private const string Sid = "11111111-2222-3333-4444-555555555555";
    private const string Cwd = @"D:\Demo";

    private static readonly DateTimeOffset Updated = DateTimeOffset.FromUnixTimeMilliseconds(1796639740488);

    private readonly string _root;
    private readonly ClaudePaths _paths;

    public RegistryStatusInterpreterTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "amri-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(_root, "projects", ClaudePaths.SlugForCwd(Cwd)));
        Directory.CreateDirectory(Path.Combine(_root, "agent-monitor", "status"));
        _paths = new ClaudePaths(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    // Goes through JSON so the registry's field names are covered too.
    private static SessionRecord Record(string extra)
        => JsonSerializer.Deserialize<SessionRecord>(
            $$"""{"pid":1,"sessionId":"{{Sid}}","cwd":"D:\\Demo","statusUpdatedAt":1796639740488,{{extra}}}""")!;

    private void WriteAssistant(DateTimeOffset ts)
        => File.WriteAllText(
            Path.Combine(_root, "projects", ClaudePaths.SlugForCwd(Cwd), Sid + ".jsonl"),
            $"{{\"type\":\"assistant\",\"timestamp\":\"{ts:o}\",\"message\":{{\"stop_reason\":\"end_turn\"}}}}\n");

    private void WriteMarker(string evt)
        => File.WriteAllText(_paths.HookStatusFile(Sid),
            JsonSerializer.Serialize(new { sessionId = Sid, @event = evt, timestamp = DateTimeOffset.UtcNow.ToString("o") }));

    private (SessionStatus Status, string? Detail, DateTimeOffset? LastActivity) Interpret(string extra)
        => new RegistryStatusInterpreter(_paths).Interpret(Record(extra));

    [Fact]
    public void Busy_is_working_even_after_a_stop_marker_and_finished_turn()
    {
        WriteAssistant(DateTimeOffset.UtcNow);
        WriteMarker("Stop");

        Assert.Equal((SessionStatus.Working, null, Updated), Interpret("\"status\":\"busy\""));
    }

    [Fact]
    public void Waiting_is_awaiting_you_with_the_reason()
        => Assert.Equal(
            (SessionStatus.AwaitingInput, "permission prompt", Updated),
            Interpret("\"status\":\"waiting\",\"waitingFor\":\"permission prompt\""));

    [Theory]
    [InlineData("idle", "finished")]
    [InlineData("shell", "finished, background command running")]
    public void Finished_is_dated_by_the_last_turn_not_the_status_update(string status, string detail)
    {
        var turn = Updated.AddDays(-3);
        WriteAssistant(turn);

        Assert.Equal((SessionStatus.AwaitingInput, detail, turn), Interpret($"\"status\":\"{status}\""));
    }

    [Fact]
    public void Idle_clears_a_prompt_marker_left_by_an_interrupted_turn()
    {
        WriteAssistant(Updated);
        WriteMarker("UserPromptSubmit");

        Assert.Equal(SessionStatus.AwaitingInput, Interpret("\"status\":\"idle\"").Status);
    }

    [Fact]
    public void Idle_before_the_first_turn_does_not_ask_for_attention()
        => Assert.Equal((SessionStatus.Idle, null, Updated), Interpret("\"status\":\"idle\""));

    [Theory]
    [InlineData("\"status\":null")]
    [InlineData("\"status\":\"something-new\"")]
    public void Missing_or_unknown_status_falls_back_to_hooks(string extra)
    {
        WriteMarker("UserPromptSubmit");
        Assert.Equal(SessionStatus.Working, Interpret(extra).Status);
    }

    [Fact]
    public void Tempo_wins_over_status()
        => Assert.Equal(
            SessionStatus.AwaitingInput,
            Interpret("\"status\":\"busy\",\"tempo\":\"blocked\"").Status);

    [Theory]
    [InlineData("\"entrypoint\":\"claude-desktop\",\"hostSessionId\":\"local_3dff-01\"", "claude://code/continue?session=local_3dff-01")]
    [InlineData("\"entrypoint\":\"claude-desktop\",\"hostSessionId\":\"local_1&source=x\"", null)]
    [InlineData("\"entrypoint\":\"claude-desktop\"", null)]
    [InlineData("\"entrypoint\":\"cli\",\"hostSessionId\":\"local_3dff-01\"", null)]
    public void Only_desktop_sessions_with_a_valid_id_get_a_link(string extra, string? expected)
        => Assert.Equal(expected, ClaudeCodeProvider.OpenUriFor(Record(extra)));

    [Theory]
    [InlineData("\"name\":\"Fix the build\",\"nameSource\":\"user\"", "Fix the build")]
    [InlineData("\"name\":\"demo-3f\",\"nameSource\":\"derived\"", "Demo")]
    [InlineData("\"name\":\" \"", "Demo")]
    public void Title_uses_a_chosen_name_else_the_folder(string extra, string expected)
        => Assert.Equal(expected, ClaudeCodeProvider.TitleFor(Record(extra)));
}
