using AgentMonitor.Core.Diagnostics;
using AgentMonitor.Core.Sessions;
using AgentMonitor.Core.Status;
using AgentMonitor.Providers.ClaudeCode.Internal;
using AgentMonitor.Providers.Codex.Internal;
using Xunit;

public class ProblemLogTests : IDisposable
{
    private readonly string _root;
    private readonly string _path;
    private DateTimeOffset _now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    public ProblemLogTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ampl-" + Guid.NewGuid().ToString("N")[..8]);
        _path = Path.Combine(_root, "logs", "problems.log");
    }

    public void Dispose()
    {
        Problems.Log = null;
        try { Directory.Delete(_root, true); } catch { }
    }

    private ProblemLog Sut(long maxBytes = 256 * 1024) => new(_path, "1.2.3", maxBytes, () => _now);

    private string[] Lines() => File.Exists(_path) ? File.ReadAllLines(_path) : Array.Empty<string>();

    [Fact]
    public void Writes_each_distinct_problem_once()
    {
        var log = Sut();
        Assert.False(File.Exists(_path));

        log.Report("a", "First");
        log.Report("a", "First again");
        log.Report("b", "Second", new IOException("disk"));
        log.Report("b", "Second, different error", new FormatException("shape"));

        Assert.Equal(
            new[]
            {
                "2026-12-07 12:00:00 +00:00 [1.2.3] First",
                "2026-12-07 12:00:00 +00:00 [1.2.3] Second (IOException: disk)",
                "2026-12-07 12:00:00 +00:00 [1.2.3] Second, different error (FormatException: shape)",
            },
            Lines());
    }

    [Fact]
    public void Temporary_problem_is_only_written_once_it_persists()
    {
        var log = Sut();
        void Fail(int secondsLater)
        {
            _now = _now.AddSeconds(secondsLater);
            log.Report("locked", "Locked", mayBeTemporary: true);
        }

        Fail(0);
        Fail(1);
        Fail(60); // it recovered in between, so the count starts again
        Fail(1);
        Assert.Empty(Lines());

        Fail(1);
        Fail(1);
        Assert.Single(Lines());
    }

    [Fact]
    public void Several_temporary_failures_in_one_poll_count_once()
    {
        var log = Sut();
        void Poll()
        {
            for (int i = 0; i < 5; i++)
            {
                log.Report("locked", "Locked", mayBeTemporary: true);
            }

            _now = _now.AddSeconds(1);
        }

        Poll();
        Poll();
        Assert.Empty(Lines());

        Poll();
        Assert.Single(Lines());
    }

    [Fact]
    public void Entry_is_one_line_and_capped()
    {
        Sut().Report("a", "one\r\ntwo\n" + new string('x', 5000));

        var line = Assert.Single(Lines());
        Assert.Contains("one two x", line);
        Assert.InRange(line.Length, 1000, 1100);
    }

    [Fact]
    public void Full_file_is_set_aside_and_only_one_old_copy_is_kept()
    {
        var log = Sut(maxBytes: 10);
        log.Report("a", "First");
        log.Report("b", "Second");
        log.Report("c", "Third");

        Assert.Contains("Third", Assert.Single(Lines()));
        Assert.Contains("Second", Assert.Single(File.ReadAllLines(_path + ".old")));
        Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(_path)!).Length);
    }

    [Fact]
    public void Temporary_failures_of_different_files_do_not_add_up()
    {
        var log = Sut();
        for (int i = 0; i < 5; i++)
        {
            log.Report("locked", $"Locked {i}", mayBeTemporary: true);
            _now = _now.AddSeconds(1);
        }

        Assert.Empty(Lines());
    }

    [Fact]
    public void Problem_is_written_later_if_the_log_could_not_be_written_at_first()
    {
        var log = Sut();
        Directory.CreateDirectory(_path); // a folder where the file should be
        log.Report("a", "First");

        Directory.Delete(_path);
        log.Report("a", "First");
        log.Report("a", "First");

        Assert.Single(Lines());
    }

    [Fact]
    public void Unknown_registry_status_is_reported()
    {
        Problems.Log = Sut();
        var sut = new RegistryStatusInterpreter(new ClaudePaths(_root));

        sut.Interpret(new SessionRecord { Pid = 1, SessionId = "s", Status = "napping" });
        sut.Interpret(new SessionRecord { Pid = 1, SessionId = "s", Status = null }); // an older version

        Assert.Contains("\"napping\"", Assert.Single(Lines()));
    }

    [Fact]
    public void Registry_record_without_its_ids_is_reported()
    {
        Problems.Log = Sut();
        Directory.CreateDirectory(Path.Combine(_root, "sessions"));
        File.WriteAllText(Path.Combine(_root, "sessions", "1.json"), """{"processId":1,"session":"s"}""");

        new SessionRegistryReader(new ClaudePaths(_root)).Read();

        Assert.Contains("1.json", Assert.Single(Lines()));
    }

    [Theory]
    [InlineData(1_000, 0, 0)]     // sessions that have only just started
    [InlineData(500_000, 0, 1)]   // a Claude prompt with large attachments and no reply yet
    [InlineData(1_200_000, 1, 1)]
    public void Long_logs_with_nothing_recognisable_are_reported(int length, int claude, int codex)
    {
        Directory.CreateDirectory(_root);
        var file = Path.Combine(_root, "renamed.jsonl");
        File.WriteAllText(file, string.Concat(Enumerable.Repeat("{\"type\":\"renamed\"}\n", length / 19)));

        Problems.Log = Sut();
        new TranscriptStatusReader().ReadLastAssistantTime(file);
        Assert.Equal(claude, Lines().Length);

        new RolloutStatusReader().Read(file, TimeSpan.Zero);
        Assert.Equal(claude + codex, Lines().Length);
    }

    [Fact]
    public void Unreadable_codex_database_is_reported_when_it_persists()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "state_5.sqlite"), new string('x', 4096));
        Problems.Log = Sut();
        var scanner = new ThreadDbScanner(new CodexPaths(_root));

        for (int i = 0; i < 3; i++)
        {
            Assert.Null(scanner.TryRecentSessions(TimeSpan.FromMinutes(15), _now));
            _now = _now.AddSeconds(1);
        }

        Assert.Contains("state_5.sqlite", Assert.Single(Lines()));
    }

    [Fact]
    public void Failing_provider_is_reported()
    {
        Problems.Log = Sut();

        new StatusAggregator(new ISessionProvider[] { new BrokenProvider() }).Compute();

        Assert.Contains("Broken", Assert.Single(Lines()));
    }

    private sealed class BrokenProvider : ISessionProvider
    {
        public string Id => "broken";
        public string DisplayName => "Broken";
        public bool IsInstalled => true;
        public IReadOnlyList<AgentSession> GetSessions() => throw new InvalidOperationException("nope");
    }
}
