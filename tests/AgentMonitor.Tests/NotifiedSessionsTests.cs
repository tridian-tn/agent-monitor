using AgentMonitor.Core.Sessions;
using AgentMonitor.Tray;
using Xunit;

public class NotifiedSessionsTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 26, 12, 0, 0, TimeSpan.Zero);

    private static readonly AgentSession A = Session("a");
    private static readonly AgentSession B = Session("b");
    private static readonly Release R = new(new Version(1, 2, 0), UpdateChecker.ReleasesPage);

    private readonly NotifiedSessions _sut = new();

    private static AgentSession Session(string id) => new() { ProviderId = "claude-code", SessionId = id, Title = id };

    [Fact]
    public void Click_could_be_for_any_notification_still_on_screen()
    {
        _sut.Add(A, Now);
        _sut.Add(B, Now.AddSeconds(5));

        Assert.Equal(new[] { A, B }, _sut.FindClicked(Now.AddSeconds(6)));
    }

    [Fact]
    public void Earlier_notification_is_ruled_out_once_it_has_gone()
    {
        _sut.Add(A, Now);
        _sut.Add(B, Now.AddSeconds(20));

        Assert.Equal(new[] { B }, _sut.FindClicked(Now.AddSeconds(40)));
    }

    [Fact]
    public void Latest_is_used_if_none_is_recent()
    {
        _sut.Add(A, Now);
        _sut.Add(B, Now);

        Assert.Equal(new[] { B }, _sut.FindClicked(Now.AddMinutes(10)));
    }

    [Fact]
    public void Session_notified_twice_is_only_found_once()
    {
        var again = A with { Detail = "finished" };
        _sut.Add(A, Now);
        _sut.Add(again, Now.AddSeconds(5));

        Assert.Equal(new[] { again }, _sut.FindClicked(Now.AddSeconds(6)));
    }

    [Fact]
    public void Nothing_is_found_after_clearing()
    {
        _sut.Add(A, Now);
        _sut.Clear();

        Assert.Empty(_sut.FindClicked(Now));
    }

    [Fact]
    public void Click_is_for_the_new_version_if_its_the_only_notification()
    {
        _sut.AddRelease(R, Now);

        Assert.Equal(R, _sut.FindClickedRelease(Now.AddSeconds(1)));
        Assert.Empty(_sut.FindClicked(Now.AddSeconds(1)));
    }

    [Fact]
    public void Click_could_be_for_a_session_or_the_new_version_while_both_are_on_screen()
    {
        _sut.Add(A, Now);
        _sut.AddRelease(R, Now.AddSeconds(2));

        Assert.Equal(new[] { A }, _sut.FindClicked(Now.AddSeconds(3)));
        Assert.Equal(R, _sut.FindClickedRelease(Now.AddSeconds(3)));
    }

    [Fact]
    public void New_version_is_used_if_none_is_recent_and_it_came_last()
    {
        _sut.Add(A, Now);
        _sut.AddRelease(R, Now.AddSeconds(5));

        Assert.Empty(_sut.FindClicked(Now.AddMinutes(10)));
        Assert.Equal(R, _sut.FindClickedRelease(Now.AddMinutes(10)));
    }

    [Fact]
    public void Latest_session_is_used_if_none_is_recent_and_it_came_after_the_new_version()
    {
        _sut.AddRelease(R, Now);
        _sut.Add(A, Now.AddSeconds(5));

        Assert.Equal(new[] { A }, _sut.FindClicked(Now.AddMinutes(10)));
        Assert.Null(_sut.FindClickedRelease(Now.AddMinutes(10)));
    }

    [Fact]
    public void New_version_is_forgotten_after_clearing()
    {
        _sut.AddRelease(R, Now);
        _sut.Clear();

        Assert.Null(_sut.FindClickedRelease(Now));
    }
}
