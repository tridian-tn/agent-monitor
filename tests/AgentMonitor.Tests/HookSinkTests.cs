using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using AgentMonitor.Providers.ClaudeCode.Internal;
using Xunit;

/// <summary>Runs the real hook sink and reads what it writes the way the tray app does.</summary>
public class HookSinkTests : IDisposable
{
    private const string Sid = "11111111-2222-3333-4444-555555555555";

    private static readonly string SinkPath = typeof(HookSinkTests).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(a => a.Key == "HookSinkPath").Value!;

    private readonly string _root;

    public HookSinkTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "amsink-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private HookStatusRecord? Run(object payload)
    {
        var start = new ProcessStartInfo(SinkPath)
        {
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment["CLAUDE_CONFIG_DIR"] = _root;

        using var process = Process.Start(start)!;
        process.StandardInput.Write(JsonSerializer.Serialize(payload));
        process.StandardInput.Close();
        Assert.True(process.WaitForExit(30_000));

        return new HookStatusStore(new ClaudePaths(_root)).TryRead(Sid);
    }

    [Fact]
    public void Notification_type_reaches_the_tray()
    {
        var marker = Run(new
        {
            session_id = Sid,
            hook_event_name = "Notification",
            message = "Claude needs your permission to use Bash",
            notification_type = "permission_prompt",
        });

        Assert.NotNull(marker);
        Assert.Equal("Notification", marker.Event);
        Assert.Equal("Claude needs your permission to use Bash", marker.Message);
        Assert.Equal("permission_prompt", marker.NotificationType);
    }

    [Fact]
    public void Event_without_a_notification_type_has_none()
    {
        var marker = Run(new { session_id = Sid, hook_event_name = "Stop" });

        Assert.NotNull(marker);
        Assert.Equal("Stop", marker.Event);
        Assert.Null(marker.NotificationType);
    }
}
