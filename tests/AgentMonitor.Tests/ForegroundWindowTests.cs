using System.Diagnostics;
using AgentMonitor.Tray;
using Xunit;

public class ForegroundWindowTests
{
    [Fact]
    public void Parent_map_links_a_child_process_to_the_one_that_started_it()
    {
        // With its input redirected, cmd waits for a command until it's killed.
        using var child = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        })!;

        try
        {
            var parents = ForegroundWindow.BuildParentMap();

            Assert.Equal(Environment.ProcessId, parents[child.Id]);
        }
        finally
        {
            child.Kill();
        }
    }
}
