using System.Threading.Tasks.Sources;

namespace Respire.Networking;

/// <summary>
/// An allocation-free, reusable delay for one waiter at a time, backed by a single timer. A
/// background loop that sleeps often (the connection's stall watcher) would otherwise allocate
/// a timer and a task for every <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.
/// </summary>
/// <remarks>
/// Cancellation completes a pending or later wait normally instead of throwing; the waiter
/// checks its token after each wait. The cancellation callback dispatches that completion to
/// the thread pool, so the waiter never resumes inside the code that cancelled the token.
/// </remarks>
internal sealed class ReusableDelay : IValueTaskSource, IDisposable
{
    private readonly Timer _timer;
    private readonly CancellationToken _cancellationToken;
    private readonly CancellationTokenRegistration _cancellation;
    private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = false };

    // 1 while a wait is pending; whoever swaps it to 0 completes the wait.
    private int _pending;

    public ReusableDelay(CancellationToken cancellationToken)
    {
        _cancellationToken = cancellationToken;
        // The timer would otherwise capture the creating caller's execution context.
        var restoreFlow = !ExecutionContext.IsFlowSuppressed();

        if (restoreFlow)
        {
            ExecutionContext.SuppressFlow();
        }

        try
        {
            _timer = new Timer(static state => ((ReusableDelay)state!).Complete(), this, Timeout.Infinite, Timeout.Infinite);
        }
        finally
        {
            if (restoreFlow)
            {
                ExecutionContext.RestoreFlow();
            }
        }

        _cancellation = cancellationToken.UnsafeRegister(
            static state => ThreadPool.UnsafeQueueUserWorkItem(
                static delay => delay.Complete(), (ReusableDelay)state!, preferLocal: false),
            this);
    }

    /// <summary>Completes after <paramref name="milliseconds"/> or on cancellation. Single waiter;
    /// await each wait before starting the next.</summary>
    public ValueTask WaitAsync(long milliseconds)
    {
        _core.Reset();
        Volatile.Write(ref _pending, 1);
        _timer.Change(milliseconds, Timeout.Infinite);

        if (_cancellationToken.IsCancellationRequested)
        {
            // Cancelled before this wait: the registration has already run.
            Complete();
        }

        return new ValueTask(this, _core.Version);
    }

    public void Dispose()
    {
        _cancellation.Dispose();
        _timer.Dispose();
    }

    private void Complete()
    {
        if (Interlocked.Exchange(ref _pending, 0) == 1)
        {
            _core.SetResult(true);
        }
    }

    void IValueTaskSource.GetResult(short token) => _core.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _core.GetStatus(token);

    void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => _core.OnCompleted(continuation, state, token, flags);
}
