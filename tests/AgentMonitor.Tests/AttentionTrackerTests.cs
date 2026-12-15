using AgentMonitor.Core.Sessions;
using AgentMonitor.Core.Status;
using AgentMonitor.Tray;
using Xunit;

public class AttentionTrackerTests
{
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);
    private static readonly DateTimeOffset Now = new(2026, 6, 26, 12, 0, 0, TimeSpan.Zero);

    private static AgentSession Awaiting(DateTimeOffset since, int pid = 100, string id = "s1")
        => new()
        {
            ProviderId = "claude-code",
            SessionId = id,
            Title = id,
            Status = SessionStatus.AwaitingInput,
            LastActivity = since,
            ProcessId = pid,
        };

    private static AgentSession Blocked(DateTimeOffset since, int pid = 100, string id = "s1")
        => Awaiting(since, pid, id) with { Status = SessionStatus.Blocked };

    private static AgentSession Working(string id = "w1")
        => new() { ProviderId = "claude-code", SessionId = id, Title = id, Status = SessionStatus.Working };

    // No window is focused on the agent.
    private static readonly Func<int?> NoFocus = () => 999;
    private static readonly Func<Dictionary<int, int>> NoMap = () => new();

    [Fact]
    public void Recent_unseen_awaiting_is_green_and_needs_you()
    {
        var tracker = new AttentionTracker(Fresh);
        var (color, needsYou) = tracker.Evaluate(
            new[] { Awaiting(Now.AddSeconds(-30)) }, Now, NoFocus, NoMap);

        Assert.Equal(TrayColor.Green, color);
        Assert.Single(needsYou);
    }

    [Fact]
    public void Awaiting_session_without_a_pid_stays_green_and_is_never_focus_cleared()
    {
        // Codex sessions carry no ProcessId, so focus can never match their lineage.
        var tracker = new AttentionTracker(Fresh);
        var session = new AgentSession
        {
            ProviderId = "codex",
            SessionId = "c1",
            Title = "c1",
            Status = SessionStatus.AwaitingInput,
            LastActivity = Now.AddSeconds(-30),
            ProcessId = null,
        };

        // Even with a foreground window and process map present, it can't be cleared.
        var (color, needsYou) = tracker.Evaluate(
            new[] { session }, Now, () => 200, () => new Dictionary<int, int> { [100] = 200 });

        Assert.Equal(TrayColor.Green, color);
        Assert.Single(needsYou);
    }

    [Fact]
    public void Acknowledged_session_is_grey_until_it_finishes_again()
    {
        var tracker = new AttentionTracker(Fresh);
        var first = Awaiting(Now.AddSeconds(-30));
        var other = Awaiting(Now.AddSeconds(-30), id: "s2");
        tracker.Evaluate(new[] { first, other }, Now, NoFocus, NoMap);

        tracker.Acknowledge(first);

        Assert.Equal(new[] { other }, tracker.Evaluate(new[] { first, other }, Now, NoFocus, NoMap).NeedsYou);
        Assert.Equal(TrayColor.Grey, tracker.Evaluate(new[] { first }, Now, NoFocus, NoMap).Color);

        var again = Awaiting(Now.AddSeconds(10));
        Assert.Equal(TrayColor.Green, tracker.Evaluate(new[] { again }, Now.AddSeconds(11), NoFocus, NoMap).Color);
    }

    [Fact]
    public void Acknowledged_session_without_a_time_stays_seen_until_a_dated_finish()
    {
        var tracker = new AttentionTracker(Fresh);
        var session = Awaiting(Now) with { LastActivity = null };

        tracker.Acknowledge(session);

        Assert.Equal(TrayColor.Grey, tracker.Evaluate(new[] { session }, Now.AddSeconds(5), NoFocus, NoMap).Color);

        // It worked and finished between polls, so it was never seen as working.
        var again = Awaiting(Now.AddSeconds(8));
        Assert.Equal(TrayColor.Green, tracker.Evaluate(new[] { again }, Now.AddSeconds(9), NoFocus, NoMap).Color);
    }

    /// <summary>Evaluates the sessions and returns the IDs of the ones that pinged.</summary>
    private static string[] Pings(AttentionTracker tracker, int seconds, params AgentSession[] sessions)
    {
        tracker.Evaluate(sessions, Now.AddSeconds(seconds), NoFocus, NoMap);
        return tracker.NewlyReady.Select(s => s.SessionId).ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Session_that_vanishes_for_a_moment_does_not_ping_again(bool seen)
    {
        var tracker = new AttentionTracker(Fresh);
        var session = Awaiting(Now);

        Assert.Equal(new[] { "s1" }, Pings(tracker, 1, session));
        if (seen) tracker.Acknowledge(session);

        Assert.Empty(Pings(tracker, 2, session));
        Assert.Empty(Pings(tracker, 3)); // its registry file couldn't be read
        Assert.Empty(Pings(tracker, 4, session));
        Assert.Empty(Pings(tracker, 5, session with { Status = SessionStatus.Idle })); // nor its transcript
        Assert.Empty(Pings(tracker, 6, session));

        var color = tracker.Evaluate(new[] { session }, Now.AddSeconds(7), NoFocus, NoMap).Color;
        Assert.Equal(seen ? TrayColor.Grey : TrayColor.Green, color);
    }

    [Fact]
    public void Session_pings_again_after_working_or_being_gone_for_a_while()
    {
        var tracker = new AttentionTracker(Fresh);

        Assert.Equal(new[] { "s1" }, Pings(tracker, 1, Awaiting(Now)));
        Assert.Empty(Pings(tracker, 2, Working("s1")));
        Assert.Equal(new[] { "s1" }, Pings(tracker, 3, Awaiting(Now.AddSeconds(3))));

        Assert.Empty(Pings(tracker, 10));
        Assert.Equal(new[] { "s1" }, Pings(tracker, 11, Awaiting(Now.AddSeconds(11))));
    }

    [Fact]
    public void Session_that_finishes_again_while_it_is_hidden_pings()
    {
        var tracker = new AttentionTracker(Fresh);

        Assert.Equal(new[] { "s1" }, Pings(tracker, 1, Awaiting(Now)));
        Assert.Empty(Pings(tracker, 2));
        Assert.Equal(new[] { "s1" }, Pings(tracker, 3, Awaiting(Now.AddSeconds(2))));
    }

    [Fact]
    public void Session_that_keeps_waiting_does_not_ping_when_its_time_moves()
    {
        var tracker = new AttentionTracker(Fresh);

        Assert.Equal(new[] { "s1" }, Pings(tracker, 1, Awaiting(Now)));
        Assert.Empty(Pings(tracker, 2, Awaiting(Now.AddSeconds(2))));
    }

    [Fact]
    public void Seen_session_pings_if_it_finishes_again_before_the_next_poll()
    {
        var tracker = new AttentionTracker(Fresh);
        Pings(tracker, 1, Awaiting(Now));
        tracker.Acknowledge(Awaiting(Now));

        Assert.Equal(new[] { "s1" }, Pings(tracker, 2, Awaiting(Now.AddSeconds(2))));
    }

    [Fact]
    public void Process_map_is_only_made_again_when_the_window_or_sessions_change()
    {
        var tracker = new AttentionTracker(Fresh);
        var a = Awaiting(Now, pid: 101, id: "a");
        var b = Awaiting(Now, pid: 102, id: "b");
        int maps = 0;
        int MapsAfter(int focus, params AgentSession[] sessions)
        {
            tracker.Evaluate(sessions, Now, () => focus, () =>
            {
                maps++;
                return new() { [101] = 200, [102] = 200 };
            });
            return maps;
        }

        Assert.Equal(1, MapsAfter(999, a));
        Assert.Equal(1, MapsAfter(999, a));
        Assert.Equal(2, MapsAfter(999, a, b));
        Assert.Equal(2, MapsAfter(999, b, a));
        Assert.Equal(3, MapsAfter(200, a, b));
    }

    [Fact]
    public void Process_map_is_tried_again_if_it_was_empty()
    {
        var tracker = new AttentionTracker(Fresh);
        var session = Awaiting(Now, pid: 101);

        Assert.Equal(TrayColor.Green, tracker.Evaluate(new[] { session }, Now, () => 200, () => new()).Color);
        Assert.Equal(
            TrayColor.Grey,
            tracker.Evaluate(new[] { session }, Now, () => 200, () => new() { [101] = 200 }).Color);
    }

    [Fact]
    public void Working_only_is_amber()
    {
        var tracker = new AttentionTracker(Fresh);
        var (color, needsYou) = tracker.Evaluate(new[] { Working() }, Now, NoFocus, NoMap);

        Assert.Equal(TrayColor.Amber, color);
        Assert.Empty(needsYou);
    }

    [Fact]
    public void Nothing_is_grey()
    {
        var tracker = new AttentionTracker(Fresh);
        var (color, _) = tracker.Evaluate(Array.Empty<AgentSession>(), Now, NoFocus, NoMap);
        Assert.Equal(TrayColor.Grey, color);
    }

    [Fact]
    public void Stale_awaiting_past_timeout_is_grey()
    {
        var tracker = new AttentionTracker(Fresh);
        var (color, needsYou) = tracker.Evaluate(
            new[] { Awaiting(Now.AddMinutes(-10)) }, Now, NoFocus, NoMap);

        Assert.Equal(TrayColor.Grey, color);
        Assert.Empty(needsYou);
    }

    [Fact]
    public void Focusing_the_session_window_clears_green()
    {
        var tracker = new AttentionTracker(Fresh);
        var session = Awaiting(Now.AddSeconds(-30), pid: 100);

        // Foreground pid 100 == the session's pid => same lineage => "you looked".
        var (color, needsYou) = tracker.Evaluate(new[] { session }, Now, () => 100, NoMap);

        Assert.Equal(TrayColor.Grey, color);
        Assert.Empty(needsYou);
    }

    [Fact]
    public void Focus_clears_green_only_when_it_uniquely_identifies_the_session()
    {
        // Session reachable from the foreground only via a shared ancestor (e.g. a
        // terminal hosting just this one claude). Unique -> focus acknowledges.
        var tracker = new AttentionTracker(Fresh);
        var session = Awaiting(Now.AddSeconds(-30), pid: 101);
        var map = new Dictionary<int, int> { [101] = 200 }; // 101's parent is window 200

        var (color, _) = tracker.Evaluate(new[] { session }, Now, () => 200, () => map);
        Assert.Equal(TrayColor.Grey, color);
    }

    [Fact]
    public void Background_tab_still_goes_green_when_app_hosts_several_sessions()
    {
        // Claude Desktop: one window (200) hosts two session processes. Focusing the
        // app can't say which tab you're on, so a background finish must still ping.
        var tracker = new AttentionTracker(Fresh);
        var awaiting = Awaiting(Now.AddSeconds(-30), pid: 101, id: "bg");
        var working = new AgentSession
        {
            ProviderId = "claude-code", SessionId = "fg", Title = "fg",
            Status = SessionStatus.Working, ProcessId = 102,
        };
        var map = new Dictionary<int, int> { [101] = 200, [102] = 200 };

        var (color, needsYou) = tracker.Evaluate(
            new[] { awaiting, working }, Now, () => 200, () => map);

        Assert.Equal(TrayColor.Green, color);
        Assert.Single(needsYou);
        Assert.Equal("bg", needsYou[0].SessionId);
    }

    [Fact]
    public void Once_seen_stays_grey_for_the_same_episode()
    {
        var tracker = new AttentionTracker(Fresh);
        var since = Now.AddSeconds(-30);

        tracker.Evaluate(new[] { Awaiting(since, pid: 100) }, Now, () => 100, NoMap); // seen
        var (color, _) = tracker.Evaluate(
            new[] { Awaiting(since, pid: 100) }, Now.AddSeconds(5), NoFocus, NoMap);

        Assert.Equal(TrayColor.Grey, color);
    }

    [Fact]
    public void A_new_finish_after_being_seen_goes_green_again()
    {
        var tracker = new AttentionTracker(Fresh);

        // Episode 1: seen.
        tracker.Evaluate(new[] { Awaiting(Now.AddSeconds(-30), pid: 100) }, Now, () => 100, NoMap);
        // It resumed (drops out of awaiting), then finished again later.
        tracker.Evaluate(new[] { Working("s1") }, Now.AddSeconds(60), NoFocus, NoMap);

        var laterFinish = Awaiting(Now.AddSeconds(115), pid: 100);
        var (color, needsYou) = tracker.Evaluate(
            new[] { laterFinish }, Now.AddSeconds(120), NoFocus, NoMap);

        Assert.Equal(TrayColor.Green, color);
        Assert.Single(needsYou);
    }

    [Fact]
    public void Unseen_blocked_session_is_red_even_beside_a_finished_one()
    {
        var tracker = new AttentionTracker(Fresh);
        var blocked = Blocked(Now.AddSeconds(-30));
        var finished = Awaiting(Now.AddSeconds(-30), id: "s2");

        var (color, needsYou) = tracker.Evaluate(new[] { finished, blocked }, Now, NoFocus, NoMap);

        Assert.Equal(TrayColor.Red, color);
        Assert.Equal(new[] { blocked }, needsYou.Where(s => s.Status == SessionStatus.Blocked));
        Assert.Equal(2, needsYou.Count);
    }

    [Fact]
    public void Blocked_session_does_not_time_out()
    {
        var tracker = new AttentionTracker(Fresh);
        var (color, needsYou) = tracker.Evaluate(
            new[] { Blocked(Now.AddHours(-2)) }, Now, NoFocus, NoMap);

        Assert.Equal(TrayColor.Red, color);
        Assert.Single(needsYou);
    }

    [Fact]
    public void Acknowledged_blocked_session_is_grey()
    {
        var tracker = new AttentionTracker(Fresh);
        var blocked = Blocked(Now.AddSeconds(-30));
        tracker.Evaluate(new[] { blocked }, Now, NoFocus, NoMap);

        tracker.Acknowledge(blocked);

        Assert.Equal(TrayColor.Grey, tracker.Evaluate(new[] { blocked }, Now.AddSeconds(1), NoFocus, NoMap).Color);
    }

    [Fact]
    public void Focusing_a_blocked_session_window_clears_red()
    {
        var tracker = new AttentionTracker(Fresh);
        var map = new Dictionary<int, int> { [100] = 200 };

        var (color, needsYou) = tracker.Evaluate(
            new[] { Blocked(Now.AddMinutes(-20)) }, Now, () => 200, () => map);

        Assert.Equal(TrayColor.Grey, color);
        Assert.Empty(needsYou);
    }

    [Fact]
    public void Going_from_blocked_to_finished_pings_again_even_if_seen()
    {
        var tracker = new AttentionTracker(Fresh);
        var blocked = Blocked(Now);

        Assert.Equal(new[] { "s1" }, Pings(tracker, 1, blocked));
        tracker.Acknowledge(blocked);
        Assert.Empty(Pings(tracker, 2, blocked));

        // Its time doesn't move, so only the change of status says it's news.
        Assert.Equal(new[] { "s1" }, Pings(tracker, 3, Awaiting(Now)));
        Assert.Empty(Pings(tracker, 4, Awaiting(Now)));
    }

    [Fact]
    public void Going_from_finished_to_blocked_pings_again()
    {
        var tracker = new AttentionTracker(Fresh);

        Assert.Equal(new[] { "s1" }, Pings(tracker, 1, Awaiting(Now)));
        Assert.Equal(new[] { "s1" }, Pings(tracker, 2, Blocked(Now)));
        Assert.Equal(TrayColor.Red, tracker.Evaluate(new[] { Blocked(Now) }, Now.AddSeconds(3), NoFocus, NoMap).Color);
    }

    [Fact]
    public void Turning_blocked_on_or_off_does_not_ping_a_seen_session()
    {
        var tracker = new AttentionTracker(Fresh);
        var blocked = Blocked(Now);
        var asFinished = Awaiting(Now);

        Assert.Equal(new[] { "s1" }, Pings(tracker, 1, blocked));
        tracker.Acknowledge(blocked);

        // Off: the aggregator reports it as finished.
        Assert.Empty(tracker.Evaluate(new[] { asFinished }, Now.AddSeconds(2), NoFocus, NoMap, separatesBlocked: false).NeedsYou);
        Assert.Empty(tracker.NewlyReady);
        Assert.Empty(tracker.Evaluate(new[] { asFinished }, Now.AddSeconds(3), NoFocus, NoMap, separatesBlocked: false).NeedsYou);

        // And back on.
        Assert.Empty(tracker.Evaluate(new[] { blocked }, Now.AddSeconds(4), NoFocus, NoMap).NeedsYou);
        Assert.Empty(tracker.NewlyReady);
        Assert.Equal(TrayColor.Grey, tracker.Evaluate(new[] { blocked }, Now.AddSeconds(5), NoFocus, NoMap).Color);
    }

    [Fact]
    public void Turning_blocked_on_or_off_does_not_ping_an_announced_session_again()
    {
        var tracker = new AttentionTracker(Fresh);

        Assert.Equal(new[] { "s1" }, Pings(tracker, 1, Blocked(Now)));

        // It's still unseen and recent, so it stays green, but you've already been told.
        var (color, _) = tracker.Evaluate(new[] { Awaiting(Now) }, Now.AddSeconds(2), NoFocus, NoMap, separatesBlocked: false);
        Assert.Equal(TrayColor.Green, color);
        Assert.Empty(tracker.NewlyReady);
    }

    [Fact]
    public void Turning_blocked_off_and_on_does_not_ping_a_session_that_aged_out_meanwhile()
    {
        var tracker = new AttentionTracker(Fresh);
        var blocked = Blocked(Now);

        Assert.Equal(new[] { "s1" }, Pings(tracker, 1, blocked));

        // Off, it reads as finished and goes stale after five minutes.
        for (int minutes = 0; minutes <= 10; minutes++)
        {
            tracker.Evaluate(new[] { Awaiting(Now) }, Now.AddMinutes(minutes).AddSeconds(2), NoFocus, NoMap, separatesBlocked: false);
            Assert.Empty(tracker.NewlyReady);
        }

        var (color, _) = tracker.Evaluate(new[] { blocked }, Now.AddMinutes(11), NoFocus, NoMap);
        Assert.Empty(tracker.NewlyReady);
        Assert.Equal(TrayColor.Red, color); // you still haven't looked at it

        tracker.Evaluate(new[] { blocked }, Now.AddMinutes(11).AddSeconds(1), NoFocus, NoMap);
        Assert.Empty(tracker.NewlyReady);
    }

    [Fact]
    public void Turning_blocked_back_on_keeps_a_seen_session_seen_after_it_left_the_list()
    {
        var tracker = new AttentionTracker(Fresh);
        var blocked = Blocked(Now);

        Pings(tracker, 1, blocked);
        tracker.Acknowledge(blocked);

        // Off, it's past the aggregator's cutoff for finished sessions, so it isn't listed.
        for (int minutes = 1; minutes <= 60; minutes++)
        {
            tracker.Evaluate(Array.Empty<AgentSession>(), Now.AddMinutes(minutes), NoFocus, NoMap, separatesBlocked: false);
        }

        var (color, needsYou) = tracker.Evaluate(new[] { blocked }, Now.AddMinutes(61), NoFocus, NoMap);
        Assert.Equal(TrayColor.Grey, color);
        Assert.Empty(needsYou);
        Assert.Empty(tracker.NewlyReady);
    }

    [Fact]
    public void Starting_with_blocked_off_still_pings_on_the_first_check()
    {
        var tracker = new AttentionTracker(Fresh);

        tracker.Evaluate(new[] { Awaiting(Now) }, Now.AddSeconds(1), NoFocus, NoMap, separatesBlocked: false);

        Assert.Equal(new[] { "s1" }, tracker.NewlyReady.Select(s => s.SessionId));
    }
}
