using AgentMonitor.Core.Diagnostics;

namespace AgentMonitor.Tray;

/// <summary>
/// Runs a poll in the background, one at a time, and hands the result back to the thread
/// that asked for it. Everything public has to be called from that same thread.
/// </summary>
/// <param name="poll">Gathers the result, on a background thread</param>
/// <param name="apply">Uses the result, on the calling thread</param>
internal sealed class BackgroundPoller<T>(Func<T> poll, Action<T> apply)
{
    private bool _isRunning;
    private bool _runAgain;
    private bool _isStopped;

    /// <summary>Polls now, or does nothing if a poll is still running.</summary>
    /// <returns>A task that ends when the result has been applied</returns>
    public Task TickAsync() => _isRunning ? Task.CompletedTask : RunAsync();

    /// <summary>
    /// Polls now or, if a poll is still running, again straight after it. Use this when
    /// something has changed that the running poll might have missed.
    /// </summary>
    /// <returns>A task that ends when the result has been applied, unless a poll was already running</returns>
    public Task RefreshAsync()
    {
        _runAgain = _isRunning;
        return TickAsync();
    }

    /// <summary>Ignores the result of any poll that's still running, and starts no more.</summary>
    public void Stop() => _isStopped = true;

    private async Task RunAsync()
    {
        _isRunning = true;
        try
        {
            do
            {
                _runAgain = false;
                await PollOnceAsync();
            }
            while (_runAgain && !_isStopped);
        }
        finally
        {
            _isRunning = false;
        }
    }

    private async Task PollOnceAsync()
    {
        if (_isStopped) return;

        try
        {
            var result = await Task.Run(poll);
            if (!_isStopped) apply(result);
        }
        catch (Exception ex)
        {
            // Nothing is waiting for this, so it would otherwise be lost. The next poll might work.
            Problems.Report("poll", "Couldn't update the status", ex);
        }
    }
}
