using System.Collections.Concurrent;
using AgentMonitor.Tray;
using Xunit;

public class BackgroundPollerTests
{
    private readonly SemaphoreSlim _gate = new(0);
    private readonly List<int> _applied = new();
    private readonly BackgroundPoller<int> _sut;
    private int _polls;

    public BackgroundPollerTests()
    {
        _sut = new BackgroundPoller<int>(Poll, _applied.Add);
    }

    private int Poll()
    {
        int number = Interlocked.Increment(ref _polls);
        Assert.True(_gate.Wait(TimeSpan.FromSeconds(10)));
        return number;
    }

    [Fact]
    public async Task Tick_is_skipped_while_a_poll_is_running()
    {
        var first = _sut.TickAsync();
        Assert.True(_sut.TickAsync().IsCompleted);

        _gate.Release(2);
        await first;
        Assert.Equal(new[] { 1 }, _applied);

        await _sut.TickAsync();
        Assert.Equal(new[] { 1, 2 }, _applied);
    }

    [Fact]
    public async Task Refresh_during_a_poll_runs_one_more_after_it()
    {
        var first = _sut.TickAsync();
        _ = _sut.RefreshAsync();
        _ = _sut.RefreshAsync();

        _gate.Release(3);
        await first;

        Assert.Equal(new[] { 1, 2 }, _applied);
    }

    [Fact]
    public async Task Result_is_ignored_after_stopping()
    {
        var first = _sut.TickAsync();
        _ = _sut.RefreshAsync();
        _sut.Stop();

        _gate.Release(2);
        await first;
        await _sut.TickAsync();

        Assert.Empty(_applied);
        Assert.Equal(1, _polls);
    }

    /// <summary>Queues callbacks for the test to run on its own thread, as a UI thread would.</summary>
    private sealed class QueueContext : SynchronizationContext
    {
        public BlockingCollection<Action> Queue { get; } = new();

        public override void Post(SendOrPostCallback callback, object? state) => Queue.Add(() => callback(state));
    }

    [Fact]
    public void Polls_in_the_background_and_applies_on_the_calling_thread()
    {
        var original = SynchronizationContext.Current;
        var context = new QueueContext();
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            int caller = Environment.CurrentManagedThreadId;
            var applied = new List<(int Poll, int Apply)>();
            var sut = new BackgroundPoller<int>(
                () => Environment.CurrentManagedThreadId,
                poll => applied.Add((poll, Environment.CurrentManagedThreadId)));

            var run = sut.TickAsync();
            _ = sut.RefreshAsync(); // the second poll has to come back here too
            while (!run.IsCompleted)
            {
                Assert.True(context.Queue.TryTake(out var callback, TimeSpan.FromSeconds(10)));
                callback();
            }

            Assert.Equal(2, applied.Count);
            Assert.All(applied, a => Assert.NotEqual(caller, a.Poll));
            Assert.All(applied, a => Assert.Equal(caller, a.Apply));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(original);
        }
    }

    [Fact]
    public async Task Polling_carries_on_after_an_error()
    {
        int polls = 0;
        var sut = new BackgroundPoller<int>(
            () => ++polls == 1 ? throw new InvalidOperationException() : polls, _applied.Add);

        await sut.TickAsync();
        await sut.TickAsync();

        Assert.Equal(new[] { 2 }, _applied);
    }
}
