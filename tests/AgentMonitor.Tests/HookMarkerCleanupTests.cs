using AgentMonitor.Providers.ClaudeCode;
using Xunit;

public class HookMarkerCleanupTests : IDisposable
{
    private readonly string _root;
    private readonly string _status;

    public HookMarkerCleanupTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "amhm-" + Guid.NewGuid().ToString("N")[..8]);
        _status = Path.Combine(_root, "agent-monitor", "status");
        Directory.CreateDirectory(_status);
        Directory.CreateDirectory(Path.Combine(_root, "sessions"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private void WriteFile(string name, int daysOld)
    {
        var path = Path.Combine(_status, name);
        File.WriteAllText(path, "{}");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-daysOld));
    }

    private string[] Remaining()
        => Directory.GetFiles(_status).Select(f => Path.GetFileName(f)).Order().ToArray();

    [Fact]
    public void Deletes_only_old_markers_of_sessions_that_are_not_open()
    {
        WriteFile("old.json", 8);
        WriteFile("recent.json", 6);
        WriteFile("old-but-open.json", 60);
        WriteFile("old-not-a-marker.txt", 60);
        File.WriteAllText(
            Path.Combine(_root, "sessions", "1.json"), """{"pid":1234,"sessionId":"old-but-open"}""");

        new ClaudeCodeProvider(_root).DeleteOldHookMarkers();

        Assert.Equal(new[] { "old-but-open.json", "old-not-a-marker.txt", "recent.json" }, Remaining());
    }

    [Fact]
    public void One_locked_marker_does_not_stop_the_rest()
    {
        WriteFile("a.json", 8);
        WriteFile("b.json", 8);
        WriteFile("c.json", 8);

        using (new FileStream(Path.Combine(_status, "b.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            new ClaudeCodeProvider(_root).DeleteOldHookMarkers();
        }

        Assert.Equal(new[] { "b.json" }, Remaining());
    }

    [Fact]
    public void Missing_folder_is_fine()
    {
        Directory.Delete(_status);
        new ClaudeCodeProvider(_root).DeleteOldHookMarkers();
    }
}
