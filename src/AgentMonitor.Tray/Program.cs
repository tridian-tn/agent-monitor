using AgentMonitor.Core.Diagnostics;

namespace AgentMonitor.Tray;

internal static class Program
{
    // "Local" limits this to the current sign-in, so other users can run their own copy.
    private const string InstanceMutexName = @"Local\AgentMonitor.Tray";

    [STAThread]
    private static void Main()
    {
        // A second copy would send every notification twice.
        using var instance = new Mutex(initiallyOwned: false, InstanceMutexName, out bool isFirst);
        if (!isFirst) return;

        Problems.Log = new ProblemLog(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AgentMonitor", "problems.log"),
            AboutForm.GetVersion());

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApplicationContext());
    }
}
