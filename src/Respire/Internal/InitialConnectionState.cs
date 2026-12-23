namespace Respire.Internal;

/// <summary>
/// Tracks connection attempts on a route that has never connected, so fail-fast commands can
/// reject while an attempt runs or after one failed. Once a route has connected, its own
/// recovery decides and this state is no longer read.
/// </summary>
internal sealed class InitialConnectionState
{
    private int _attempted;
    private int _running;
    private int _retrying;
    private Exception? _lastError;

    /// <summary>The failure of the most recent attempt that was not cancelled.</summary>
    internal Exception? LastError => Volatile.Read(ref _lastError);

    /// <summary>Lets exactly one command make the first attempt, unless an attempt already started.</summary>
    internal bool TryClaimFirstAttempt() => Interlocked.CompareExchange(ref _attempted, 1, 0) == 0;

    /// <summary>Records an attempt by any caller. Pair it with <see cref="Complete"/>.</summary>
    internal void Begin()
    {
        Interlocked.Increment(ref _running);
        Volatile.Write(ref _attempted, 1);
    }

    /// <summary>Ends an attempt. A successful attempt passes no error and drops the retained failure.</summary>
    internal void Complete(Exception? error)
    {
        // A caller's cancellation says nothing about the server, so keep the last real failure.
        if (error is not OperationCanceledException)
        {
            Volatile.Write(ref _lastError, error);
        }

        Interlocked.Decrement(ref _running);
    }

    /// <summary>
    /// Runs <paramref name="connect"/> in the background unless an attempt is already running.
    /// <paramref name="connect"/> must record its own attempt and must not throw.
    /// </summary>
    internal void Retry(Func<Task> connect)
    {
        if (Volatile.Read(ref _running) != 0 || Interlocked.CompareExchange(ref _retrying, 1, 0) != 0)
        {
            return;
        }

        // The attempt belongs to the client, not to the rejected command's trace or async locals.
        ThreadPool.UnsafeQueueUserWorkItem(static work => _ = work.State.RunRetryAsync(work.Connect),
            (State: this, Connect: connect), preferLocal: false);
    }

    private async Task RunRetryAsync(Func<Task> connect)
    {
        try
        {
            await connect().ConfigureAwait(false);
        }
        finally { Volatile.Write(ref _retrying, 0); }
    }
}
