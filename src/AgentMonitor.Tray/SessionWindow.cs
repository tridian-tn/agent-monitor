using System.Diagnostics;
using System.Runtime.InteropServices;
using AgentMonitor.Core.Diagnostics;
using AgentMonitor.Core.Sessions;

namespace AgentMonitor.Tray;

/// <summary>Brings the window a session is running in to the front.</summary>
internal static class SessionWindow
{
    /// <summary>True if there's something to try, though the window might still not be found.</summary>
    public static bool CanOpen(AgentSession session) => session.OpenUri is not null || session.ProcessId is not null;

    /// <summary>
    /// Shows the session's window, then follows its link if it has one, which makes a
    /// desktop app switch to that session.
    /// </summary>
    /// <param name="session">The session to show</param>
    /// <returns>True if the window came to the front or the link was opened</returns>
    public static bool Open(AgentSession session)
    {
        var window = session.ProcessId is int pid ? Find(pid) : IntPtr.Zero;
        bool shown = window != IntPtr.Zero && Show(window);

        bool launched = session.OpenUri is string uri && Launch(uri);
        return launched || shown;
    }

    /// <summary>
    /// Finds the window hosting a process. The console is asked first, because Windows
    /// Terminal runs all its windows in one process and only the console knows which
    /// one it's in.
    /// </summary>
    /// <param name="pid">The session's process</param>
    /// <returns>The window's handle, or zero if there isn't one</returns>
    internal static IntPtr Find(int pid)
    {
        var console = FindConsoleWindow(pid);
        return console != IntPtr.Zero ? console : FindAncestorWindow(pid);
    }

    private static IntPtr FindConsoleWindow(int pid)
    {
        // A process can only be attached to one console. The tray has none of its own.
        if (!AttachConsole(pid)) return IntPtr.Zero;

        try
        {
            // Under Windows Terminal this is a hidden stand-in, owned by the real window.
            var window = GetAncestor(GetConsoleWindow(), GA_ROOTOWNER);
            return window != IntPtr.Zero && IsWindowVisible(window) ? window : IntPtr.Zero;
        }
        finally
        {
            FreeConsole();
        }
    }

    private static IntPtr FindAncestorWindow(int pid)
    {
        var parents = ForegroundWindow.BuildParentMap();
        var visited = new HashSet<int>();
        DateTime childStarted = DateTime.MaxValue;

        for (int current = pid; current != 0 && visited.Add(current); current = parents.GetValueOrDefault(current))
        {
            try
            {
                using var process = Process.GetProcessById(current);

                // A parent that started after its child is another process reusing the ID.
                if (process.StartTime > childStarted) break;
                childStarted = process.StartTime;

                // Explorer starts most things, but its windows are the desktop and folders.
                if (process.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase)) break;

                if (process.MainWindowHandle != IntPtr.Zero) return process.MainWindowHandle;
            }
            catch
            {
                break; // exited, or we're not allowed to look at it
            }
        }

        return IntPtr.Zero;
    }

    private static bool Show(IntPtr window)
    {
        if (IsIconic(window)) ShowWindow(window, SW_RESTORE);
        return Focus(window);
    }

    /// <summary>Gives a window the focus, which Windows can refuse.</summary>
    /// <param name="window">The window's handle</param>
    /// <returns>True if it worked</returns>
    internal static bool Focus(IntPtr window) => SetForegroundWindow(window);

    private static bool Launch(string uri)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            Problems.Report($"open/{new Uri(uri).Scheme}", $"Couldn't open {uri}", ex);
            return false; // nothing is registered for the link
        }
    }

    private const uint GA_ROOTOWNER = 3;
    private const int SW_RESTORE = 9;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll")]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);
}
