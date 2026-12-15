using AgentMonitor.Core.Sessions;
using AgentMonitor.Providers.Codex;
using AgentMonitor.Providers.Codex.Internal;
using Microsoft.Data.Sqlite;
using Xunit;

public class CodexThreadDbTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 6, 26, 18, 0, 0, TimeSpan.Zero);

    private readonly string _root;

    public CodexThreadDbTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "amtdb-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
        SeedDb(Path.Combine(_root, "state_5.sqlite"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }

    private static void SeedDb(string path)
    {
        using var con = new SqliteConnection($"Data Source={path}");
        con.Open();
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText =
                "CREATE TABLE threads(id TEXT, rollout_path TEXT, cwd TEXT, title TEXT, " +
                "source TEXT, archived INTEGER, recency_at_ms INTEGER)";
            cmd.ExecuteNonQuery();
        }

        long recent = Now.AddMinutes(-5).ToUnixTimeMilliseconds();
        long old = Now.AddHours(-3).ToUnixTimeMilliseconds();

        void Insert(string id, string cwd, string title, int archived, long recency)
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText =
                "INSERT INTO threads VALUES ($id, $rp, $cwd, $title, 'vscode', $arch, $rec)";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$rp", $@"D:\sessions\{id}.jsonl");
            cmd.Parameters.AddWithValue("$cwd", cwd);
            cmd.Parameters.AddWithValue("$title", title);
            cmd.Parameters.AddWithValue("$arch", archived);
            cmd.Parameters.AddWithValue("$rec", recency);
            cmd.ExecuteNonQuery();
        }

        Insert("keep", @"\\?\D:\proj", "My Title", archived: 0, recency: recent);
        Insert("too-old", @"\\?\D:\old", "Old", archived: 0, recency: old);
        Insert("archived", @"\\?\D:\arc", "Archived", archived: 1, recency: recent);
    }

    [Fact]
    public void Returns_only_recent_unarchived_with_clean_cwd_and_title()
    {
        var scanner = new ThreadDbScanner(new CodexPaths(_root));
        var metas = scanner.TryRecentSessions(TimeSpan.FromMinutes(15), Now);

        Assert.NotNull(metas);
        Assert.Single(metas);
        Assert.Equal("keep", metas![0].SessionId);
        Assert.Equal(@"D:\proj", metas[0].Cwd);   // \\?\ prefix stripped
        Assert.Equal("My Title", metas[0].Title);
    }

    private const string ThreadId = "019f03c3-8d19-7f63-be89-1611e9639e78";

    /// <summary>Adds a thread with a long last turn, and a file time from when it started.</summary>
    /// <param name="lastEvent">The last event in its log</param>
    /// <param name="lastEventTime">When that event was written</param>
    /// <param name="originator">The program that started it</param>
    /// <param name="hoursAgo">How long ago the turn started</param>
    private void AddLongTurn(
        string lastEvent, DateTimeOffset lastEventTime, string originator = "Codex Desktop", int hoursAgo = 3)
    {
        var started = Now.AddHours(-hoursAgo);
        var log = Path.Combine(_root, "rollout-long.jsonl");
        File.WriteAllLines(log, new[]
        {
            $$$"""{"timestamp":"{{{started:o}}}","type":"session_meta","payload":{"id":"{{{ThreadId}}}","originator":"{{{originator}}}"}}""",
            $$$"""{"timestamp":"{{{started:o}}}","type":"event_msg","payload":{"type":"task_started"}}""",
            $$$"""{"timestamp":"{{{lastEventTime:o}}}","type":"event_msg","payload":{"type":"{{{lastEvent}}}"}}""",
        });
        File.SetLastWriteTimeUtc(log, started.UtcDateTime);

        using var con = new SqliteConnection($"Data Source={Path.Combine(_root, "state_5.sqlite")}");
        con.Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "INSERT INTO threads VALUES ($id, $rp, 'D:\\proj', 'Long', 'vscode', 0, $rec)";
        cmd.Parameters.AddWithValue("$id", ThreadId);
        cmd.Parameters.AddWithValue("$rp", log);
        cmd.Parameters.AddWithValue("$rec", started.ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();
    }

    [Theory]
    [InlineData("token_count", SessionStatus.Working)]
    [InlineData("task_complete", SessionStatus.AwaitingInput)]
    public void Long_turn_is_listed_while_it_runs_and_when_it_finishes(string lastEvent, SessionStatus expected)
    {
        AddLongTurn(lastEvent, Now.AddMinutes(-1));

        // The threads seeded without a log are left out.
        var session = Assert.Single(new CodexProvider(_root).ReadSessions(Now, () => true));

        Assert.Equal(expected, session.Status);
        Assert.Equal(Now.AddMinutes(-1), session.LastActivity);
    }

    [Theory]
    [InlineData("token_count")]
    [InlineData("task_complete")]
    public void Thread_with_nothing_logged_for_a_while_is_not_listed(string lastEvent)
    {
        AddLongTurn(lastEvent, Now.AddMinutes(-16));

        Assert.Empty(new CodexProvider(_root).ReadSessions(Now, () => true));
    }

    [Theory]
    [InlineData(-60, true)]
    [InlineData(-239, true)]
    [InlineData(-241, false)]
    public void Blocked_thread_is_listed_for_four_hours(int minutes, bool listed)
    {
        AddLongTurn("exec_approval_request", Now.AddMinutes(minutes), hoursAgo: 5);

        var sessions = new CodexProvider(_root).ReadSessions(Now, () => true);

        Assert.Equal(listed, sessions.Any(s => s.Status == SessionStatus.Blocked));
        Assert.Equal(listed ? 1 : 0, sessions.Count);
    }

    [Theory]
    [InlineData("Codex Desktop", "codex://threads/" + ThreadId)]
    [InlineData("air-plugin:rider", null)]
    public void Link_depends_on_the_program_named_in_the_log(string originator, string? expected)
    {
        AddLongTurn("task_complete", Now.AddMinutes(-1), originator);

        var session = Assert.Single(new CodexProvider(_root).ReadSessions(Now, () => true));

        Assert.Equal(expected, session.OpenUri);
        Assert.Equal(originator, session.Origin);
    }

    [Fact]
    public void Sessions_are_looked_for_every_five_seconds_but_checked_every_time()
    {
        AddLongTurn("token_count", Now.AddMinutes(-1));
        var sut = new CodexProvider(_root);
        int finds = 0;
        IReadOnlyList<AgentSession> Read(int seconds) => sut.ReadSessions(Now.AddSeconds(seconds), () => ++finds < 3);

        Assert.Equal(SessionStatus.Working, Assert.Single(Read(0)).Status);

        File.AppendAllText(
            Path.Combine(_root, "rollout-long.jsonl"),
            $$$"""{"timestamp":"{{{Now:o}}}","type":"event_msg","payload":{"type":"task_complete"}}""" + "\n");
        Assert.Equal(SessionStatus.AwaitingInput, Assert.Single(Read(1)).Status);
        Assert.Equal(1, finds);

        Assert.Single(Read(5));
        Assert.Equal(2, finds);

        Assert.Empty(Read(10)); // Codex has been closed
    }

    [Fact]
    public void Missing_db_returns_null_so_provider_falls_back()
    {
        var scanner = new ThreadDbScanner(new CodexPaths(Path.Combine(_root, "nonexistent")));
        Assert.Null(scanner.TryRecentSessions(TimeSpan.FromMinutes(15), Now));
    }

    [Fact]
    public void Db_present_but_with_unexpected_schema_returns_null()
    {
        // Schema drift (no threads table) must degrade to the filesystem fallback,
        // not throw.
        var driftRoot = Path.Combine(Path.GetTempPath(), "amtdb-drift-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(driftRoot);
        try
        {
            using (var con = new SqliteConnection($"Data Source={Path.Combine(driftRoot, "state_5.sqlite")}"))
            {
                con.Open();
                using var cmd = con.CreateCommand();
                cmd.CommandText = "CREATE TABLE something_else(x INTEGER)";
                cmd.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();

            var scanner = new ThreadDbScanner(new CodexPaths(driftRoot));
            Assert.Null(scanner.TryRecentSessions(TimeSpan.FromMinutes(15), Now));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(driftRoot, true); } catch { }
        }
    }
}
