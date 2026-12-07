using System.Globalization;

namespace AgentMonitor.Core.Diagnostics;

/// <summary>
/// A small log of things that went wrong but weren't worth interrupting anyone for.
/// Everything is polled each second, so each distinct problem is only written once per
/// run. Nothing is written, and no file is created, until there's a problem.
/// </summary>
public sealed class ProblemLog
{
    private const int MaxEntryLength = 1000;
    private const int RepeatsBeforeLogging = 3;

    // Longer than the gap between polls, so a failure that keeps coming back adds up even
    // if the odd poll works.
    private static readonly TimeSpan RepeatGap = TimeSpan.FromSeconds(5);

    // Shorter than the gap between polls, so several failures in one poll count once.
    private static readonly TimeSpan SamePoll = TimeSpan.FromMilliseconds(500);

    private readonly string _version;
    private readonly long _maxBytes;
    private readonly Func<DateTimeOffset> _now;

    private readonly object _lock = new();
    private readonly HashSet<string> _logged = new();

    // Counted by kind and message, because the message names the file. Different files
    // each being locked for a moment isn't a lasting problem.
    private readonly Dictionary<(string Key, string Message), (int Count, DateTimeOffset Last)> _repeats = new();

    /// <param name="path">The file to write to</param>
    /// <param name="version">The app version to put on each entry</param>
    /// <param name="maxBytes">The size at which the file is set aside and a new one started</param>
    /// <param name="now">The clock to use, or null for the system's</param>
    public ProblemLog(string path, string version, long maxBytes = 256 * 1024, Func<DateTimeOffset>? now = null)
    {
        FilePath = path;
        _version = version;
        _maxBytes = maxBytes;
        _now = now ?? (() => DateTimeOffset.Now);
    }

    public string FilePath { get; }

    /// <summary>Writes a problem to the log, unless it's already there from this run.</summary>
    /// <param name="key">Identifies the kind of problem, so repeats can be recognised</param>
    /// <param name="message">What went wrong</param>
    /// <param name="exception">The error behind it, if there was one</param>
    /// <param name="mayBeTemporary">
    /// True if this can happen in normal use, such as a file being locked while it's
    /// written. It's then only logged if the same message comes up on three polls, each
    /// within a few seconds of the last
    /// </param>
    public void Report(string key, string message, Exception? exception = null, bool mayBeTemporary = false)
    {
        if (exception is not null) key += "/" + exception.GetType().Name;

        lock (_lock)
        {
            if (_logged.Contains(key)) return;

            var now = _now();
            if (mayBeTemporary && !IsPersistent((key, message), now)) return;

            // If the log itself can't be written, try again next time.
            var entry = exception is null ? message : $"{message} ({exception.GetType().Name}: {exception.Message})";
            if (Write(now, entry)) _logged.Add(key);
        }
    }

    private bool IsPersistent((string Key, string Message) key, DateTimeOffset now)
    {
        foreach (var (old, repeat) in _repeats)
        {
            if (now - repeat.Last > RepeatGap) _repeats.Remove(old);
        }

        bool seen = _repeats.TryGetValue(key, out var previous);
        if (seen && now - previous.Last < SamePoll) return false;

        int count = seen ? previous.Count + 1 : 1;
        _repeats[key] = (count, now);
        return count >= RepeatsBeforeLogging;
    }

    private bool Write(DateTimeOffset now, string message)
    {
        // One line per entry, however the message was laid out.
        var line = message.ReplaceLineEndings(" ");
        if (line.Length > MaxEntryLength) line = line[..MaxEntryLength] + "…";

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);

            if (File.Exists(FilePath) && new FileInfo(FilePath).Length >= _maxBytes)
            {
                File.Move(FilePath, FilePath + ".old", overwrite: true);
            }

            var time = now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
            File.AppendAllText(FilePath, $"{time} [{_version}] {line}{Environment.NewLine}");
            return true;
        }
        catch
        {
            return false; // there's nowhere left to report this
        }
    }
}
