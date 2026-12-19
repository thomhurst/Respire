using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;

namespace Respire.Networking;

/// <summary>
/// The <see cref="ManualResetValueTaskSourceCore{TResult}"/> contract, with completion split in
/// two: <see cref="PublishResult"/> makes the result visible without running caller code, and
/// <see cref="InvokeContinuation"/> later runs the continuation that was already registered.
/// </summary>
/// <remarks>
/// The receive loop publishes every reply as it parses it, so a caller that awaits replies in
/// order finds the later ones already complete and runs through them without suspending again.
/// Only replies whose caller had already registered a continuation queue for the
/// <see cref="CompletionScheduler"/>, which invokes them in wire order.
/// <para>
/// Unlike the runtime core, a continuation registered on a captured
/// <see cref="SynchronizationContext"/> or <see cref="TaskScheduler"/> is always posted to it,
/// even when the completing thread already runs on that context, so caller code never runs on
/// the receive loop.
/// </para>
/// </remarks>
internal struct DeferredValueTaskSourceCore<TResult>
{
    private Action<object?>? _continuation;
    private object? _continuationState;
    private ExecutionContext? _executionContext;
    private object? _capturedContext;
    private ExceptionDispatchInfo? _error;
    private TResult? _result;
    private bool _completed;
    private short _version;

    /// <summary>Whether <see cref="SetResult"/> and <see cref="SetException"/> queue the
    /// continuation to the thread pool instead of running it on the completing thread.</summary>
    public bool RunContinuationsAsynchronously
    {
        readonly get; set;
    }

    public readonly short Version => _version;

    public void Reset()
    {
        _version++;
        _continuation = null;
        _continuationState = null;
        _executionContext = null;
        _capturedContext = null;
        _error = null;
        _result = default;
        _completed = false;
    }

    /// <summary>Completes and runs any registered continuation.</summary>
    public void SetResult(TResult result)
    {
        if (PublishResult(result))
        {
            InvokeContinuation(runAsynchronously: false);
        }
    }

    /// <summary>Fails and runs any registered continuation.</summary>
    public void SetException(Exception error)
    {
        if (PublishException(error))
        {
            InvokeContinuation(runAsynchronously: false);
        }
    }

    /// <summary>
    /// Completes without running caller code. Returns <see langword="true"/> when a continuation
    /// was already registered; the caller must then call <see cref="InvokeContinuation"/> exactly
    /// once. A continuation registered after this call is queued to the thread pool by
    /// <see cref="OnCompleted"/>, as with <see cref="ManualResetValueTaskSourceCore{TResult}"/>.
    /// </summary>
    public bool PublishResult(TResult result)
    {
        _result = result;
        return Publish();
    }

    /// <inheritdoc cref="PublishResult"/>
    public bool PublishException(Exception error)
    {
        _error = ExceptionDispatchInfo.Capture(error);
        return Publish();
    }

    private bool Publish()
    {
        // As in ManualResetValueTaskSourceCore, a second publish has already overwritten the
        // stored result or error before this throws. Callers reserve completion first, so it
        // indicates a bug rather than a race.
        if (_completed)
        {
            throw new InvalidOperationException("The operation has already completed.");
        }

        // Release: a thread that polls GetStatus and sees the completion also sees the result.
        Volatile.Write(ref _completed, true);
        // Full fence: a caller that registers after this sees the sentinel and the result.
        return (Volatile.Read(ref _continuation)
            ?? Interlocked.CompareExchange(ref _continuation, DeferredValueTaskSourceCoreShared.Sentinel, null)) is not null;
    }

    /// <summary>
    /// Runs the continuation that <see cref="PublishResult"/> or <see cref="PublishException"/>
    /// found registered. <paramref name="runAsynchronously"/> queues it to the thread pool even
    /// when <see cref="RunContinuationsAsynchronously"/> is off.
    /// </summary>
    public readonly void InvokeContinuation(bool runAsynchronously)
    {
        var continuation = _continuation;
        Debug.Assert(continuation is not null && !ReferenceEquals(continuation, DeferredValueTaskSourceCoreShared.Sentinel),
            "Only a published source with a registered continuation can invoke it.");
        var state = _continuationState;
        var asynchronous = runAsynchronously || RunContinuationsAsynchronously;

        if (_executionContext is null && _capturedContext is null)
        {
            if (asynchronous)
            {
                ThreadPool.UnsafeQueueUserWorkItem(continuation!, state, preferLocal: true);
            }
            else
            {
                continuation!(state);
            }

            return;
        }

        InvokeWithContext(continuation!, state, _executionContext, _capturedContext, asynchronous);
    }

    // Rare: the caller asked for its execution context to flow, or awaited on a captured
    // scheduling context. These paths allocate, as the runtime's equivalents do.
    private static void InvokeWithContext(Action<object?> continuation, object? state,
        ExecutionContext? executionContext, object? capturedContext, bool asynchronous) =>
        new ContextWork(continuation, state, executionContext, capturedContext, asynchronous).Run();

    public ValueTaskSourceStatus GetStatus(short token)
    {
        ValidateToken(token);

        return Volatile.Read(ref _continuation) is null || !Volatile.Read(ref _completed) ? ValueTaskSourceStatus.Pending
            : _error is null ? ValueTaskSourceStatus.Succeeded
            : _error.SourceException is OperationCanceledException ? ValueTaskSourceStatus.Canceled
            : ValueTaskSourceStatus.Faulted;
    }

    public readonly TResult GetResult(short token)
    {
        if (token != _version || !_completed || _error is not null)
        {
            ThrowForFailedGetResult(token);
        }

        return _result!;
    }

    private readonly void ThrowForFailedGetResult(short token)
    {
        if (token != _version || !_completed)
        {
            throw new InvalidOperationException("The operation is not complete or the token is stale.");
        }

        _error?.Throw();
        Debug.Fail("Unreachable: GetResult failed without an error.");
    }

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        ValidateToken(token);

        if ((flags & ValueTaskSourceOnCompletedFlags.FlowExecutionContext) != 0)
        {
            _executionContext = ExecutionContext.Capture();
        }

        if ((flags & ValueTaskSourceOnCompletedFlags.UseSchedulingContext) != 0)
        {
            if (SynchronizationContext.Current is { } context && context.GetType() != typeof(SynchronizationContext))
            {
                _capturedContext = context;
            }
            else if (TaskScheduler.Current is var scheduler && scheduler != TaskScheduler.Default)
            {
                _capturedContext = scheduler;
            }
        }

        var stored = _continuation;

        if (stored is null)
        {
            _continuationState = state;
            stored = Interlocked.CompareExchange(ref _continuation, continuation, null);

            if (stored is null)
            {
                return;
            }
        }

        // Already published: run the continuation without stack-diving into the completer.
        if (!ReferenceEquals(stored, DeferredValueTaskSourceCoreShared.Sentinel))
        {
            throw new InvalidOperationException("A continuation is already registered.");
        }

        _continuationState = state;
        InvokeWithContextOrQueue(continuation, state, _executionContext, _capturedContext);
    }

    private static void InvokeWithContextOrQueue(Action<object?> continuation, object? state,
        ExecutionContext? executionContext, object? capturedContext)
    {
        if (capturedContext is null)
        {
            if (executionContext is not null)
            {
                ThreadPool.QueueUserWorkItem(continuation, state, preferLocal: true);
            }
            else
            {
                ThreadPool.UnsafeQueueUserWorkItem(continuation, state, preferLocal: true);
            }

            return;
        }

        new ContextWork(continuation, state, executionContext, capturedContext, asynchronous: true).Run();
    }

    private readonly void ValidateToken(short token)
    {
        if (token != _version)
        {
            throw new InvalidOperationException("The token is stale.");
        }
    }

    // Restores the caller's execution context around the continuation itself, because neither
    // SynchronizationContext.Post nor a custom TaskScheduler has to flow it to the callback.
    private sealed class ContextWork(Action<object?> continuation, object? state,
        ExecutionContext? executionContext, object? capturedContext, bool asynchronous)
    {
        public void Run()
        {
            switch (capturedContext)
            {
                case SynchronizationContext context:
                    context.Post(static work => ((ContextWork)work!).Invoke(), this);
                    break;
                case TaskScheduler scheduler:
                    _ = Task.Factory.StartNew(static work => ((ContextWork)work!).Invoke(), this,
                        CancellationToken.None, TaskCreationOptions.DenyChildAttach, scheduler);
                    break;
                default:
                    if (asynchronous)
                    {
                        ThreadPool.UnsafeQueueUserWorkItem(static work => work.Invoke(), this, preferLocal: true);
                    }
                    else
                    {
                        Invoke();
                    }

                    break;
            }
        }

        private void Invoke()
        {
            if (executionContext is null)
            {
                continuation(state);
            }
            else
            {
                ExecutionContext.Run(executionContext, static work => ((ContextWork)work!).InvokeContinuation(), this);
            }
        }

        private void InvokeContinuation() => continuation(state);
    }
}

internal static class DeferredValueTaskSourceCoreShared
{
    /// <summary>Stored as the continuation once the source has completed without one.</summary>
    internal static readonly Action<object?> Sentinel = static _ => Debug.Fail("The completion sentinel must never run.");
}
