using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using Reservoir;

namespace Respire.Internal;

// Dispatch routes still cross legacy route-family signatures. This view forwards only
// retry bookkeeping and endpoint metadata; the caller-facing source retains final publication rights.
internal interface IDispatchObservation
{
    bool IsOpen(long generation);

    int Attempts(long generation);

    RespireEndpoint? Endpoint(long generation);

    void UseEndpoint(long generation, RespireEndpoint? endpoint);

    void SetAttempts(long generation, int attempts);

    bool Handled(long generation, Exception error, RespireEndpoint? endpoint, bool overrideEndpoint);

    void Retry(long generation);
}

internal static class DispatchResponseSource
{
    private static AsyncLocal<RespireTelemetry.ErrorObservation>? _decoratedObservation;

    // Only interface fallbacks establish this scope. Async decorators capture it with their
    // ExecutionContext; restoring the caller's context does not end the borrowed generation.
    internal static RespireTelemetry.ErrorObservation DecoratedObservation
        => Volatile.Read(ref _decoratedObservation)?.Value ?? default;

    internal static ValueTask<TResult> InvokeDecorated<TState, TResult>(TState state,
        RespireTelemetry.ErrorObservation observation, Func<TState, ValueTask<TResult>> send)
    {
        var current = LazyInitializer.EnsureInitialized(ref _decoratedObservation);
        var previous = current.Value;
        current.Value = observation;

        try
        {
            return send(state);
        }
        finally { current.Value = previous; }
    }

    // Void routes own their response directly; wrapping them in a boolean source would add
    // two pooled async state machines and two continuation hops to every command.
    internal static ValueTask Run<TState>(TState state,
        Func<TState, RespireTelemetry.ErrorObservation, ValueTask> send)
        => VoidDispatchResponseSource.Run(state, send);

    // Facet routes that still adapt void responses to a boolean owner.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    internal static async ValueTask<bool> Await(ValueTask response)
    {
        await response.ConfigureAwait(false);
        return true;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    [RuntimeAsyncMethodGeneration(false)]
    internal static async ValueTask Complete(ValueTask<bool> response)
        => _ = await response.ConfigureAwait(false);
}

/// <summary>
/// Owns a logical dispatch before preflight and through its final response and cleanup.
/// ErrorObservation storage is acquired only when dispatch encounters a failure.
/// </summary>
internal abstract class DispatchObservationOwner : IDispatchObservation
{
    private readonly Lock _gate = new();
    private readonly Action _continue;
    private Action<object?>? _continuation;
    private object? _continuationState;
    private ErrorObservation.FinalOwner _owner;
    private RespireEndpoint? _endpoint;
    // Odd while a dispatch is open, even once it has finished. Begin and Finish each advance it,
    // so an observation stays open only while the owner's generation still equals its own.
    // Observations captured by async decorators can outlive their dispatch, so a stale borrower
    // can reach the gate while a later rental runs Begin; a generation that has moved on rejects it.
    private long _generation;
    // Set under the gate whenever _owner holds a lease, so retry-free dispatches read
    // their attempt count without taking the gate. Only StartFailureOwner assigns a lease
    // to _owner, and Finish clears both together.
    private int _hasFailureOwner;

    private protected DispatchObservationOwner() => _continue = InvokeContinuation;

    private protected short Version
    {
        get; set;
    }

    internal RespireTelemetry.ErrorObservation Observation => new(this, _generation);

    // Only the renting thread writes the generation outside the gate, and readers compare it
    // with one atomic read, so opening needs no lock. The previous rental's Finish happens
    // before this rental through the pool, so the generation is even here; rounding up to the
    // next odd value still opens a fresh generation if a source ever returned unfinished.
    private protected void Begin()
        => Volatile.Write(ref _generation, unchecked(_generation + 1) | 1);

    private bool IsCurrent(long generation) => generation == Volatile.Read(ref _generation);

    internal void Fail(Exception error)
    {
        Finish(error);
        ReturnToPool();
    }

    // Detached recovery has no caller-facing failure. Its handled observations are
    // complete only after the attempt's borrowers and cleanup have finished.
    internal void CompleteInternal()
    {
        Finish(null);
        ReturnToPool();
    }

    private protected abstract void ReturnToPool();

    int IDispatchObservation.Attempts(long generation)
    {
        // Without a failure owner every generation reports zero attempts.
        if (Volatile.Read(ref _hasFailureOwner) == 0)
        {
            return 0;
        }

        lock (_gate)
        {
            return IsCurrent(generation) ? _owner.RetryAttempts : 0;
        }
    }

    // A single generation read is as current as one taken under the gate.
    bool IDispatchObservation.IsOpen(long generation) => IsCurrent(generation);

    bool IDispatchObservation.Handled(long generation, Exception error, RespireEndpoint? endpoint, bool overrideEndpoint)
    {
        ErrorObservation.Borrower borrower;

        lock (_gate)
        {
            if (!IsCurrent(generation))
            {
                return false;
            }

            if (_owner.IsEmpty)
            {
                StartFailureOwner(0);
            }

            borrower = _owner.Borrow();

            if (!overrideEndpoint)
            {
                endpoint = _endpoint;
            }
        }

        try
        {
            return borrower.RecordHandled(error, endpoint);
        }
        finally { borrower.Complete(); }
    }

    RespireEndpoint? IDispatchObservation.Endpoint(long generation)
    {
        lock (_gate)
        {
            return IsCurrent(generation) ? _endpoint : null;
        }
    }

    void IDispatchObservation.UseEndpoint(long generation, RespireEndpoint? endpoint)
    {
        lock (_gate)
        {
            if (IsCurrent(generation))
            {
                _endpoint = endpoint;
            }
        }
    }

    void IDispatchObservation.SetAttempts(long generation, int attempts)
    {
        lock (_gate)
        {
            if (!IsCurrent(generation) || (attempts <= 0 && _owner.IsEmpty))
            {
                return;
            }

            if (_owner.IsEmpty)
            {
                StartFailureOwner(attempts);
            }
            else
            {
                _owner.SetRetryAttempts(attempts);
            }
        }
    }

    void IDispatchObservation.Retry(long generation)
    {
        lock (_gate)
        {
            if (!IsCurrent(generation))
            {
                return;
            }

            if (_owner.IsEmpty)
            {
                StartFailureOwner(0);
            }

            _owner.RecordRetry();
        }
    }

    // Caller holds _gate.
    private void StartFailureOwner(int attempts)
    {
        _owner = ErrorObservation.StartFailure(attempts);
        Volatile.Write(ref _hasFailureOwner, 1);
    }

    // Finish keeps the gate even when no failure owner exists. A borrower of this generation
    // can already be inside the gate, past its generation check, about to start a failure owner
    // or store an endpoint. Without the gate, Finish could drain the fields before that write
    // lands, leaking the lease or leaving the endpoint on the pooled source for its next rental.
    private protected void Finish(Exception? error)
    {
        ErrorObservation.FinalOwner owner;
        RespireEndpoint? endpoint;

        lock (_gate)
        {
            // Closing is idempotent: a second Finish must not reopen the generation.
            if ((_generation & 1) == 1)
            {
                Volatile.Write(ref _generation, unchecked(_generation + 1));
            }

            owner = _owner;
            _owner = default;
            Volatile.Write(ref _hasFailureOwner, 0);
            endpoint = _endpoint;
            _endpoint = null;
        }

        ErrorObservation.FinishFinal(owner, error, endpoint: endpoint);
    }

    private protected Action SetContinuation(Action<object?> continuation, object? state)
    {
        System.Diagnostics.Debug.Assert(_continuation is null);
        _continuation = continuation;
        _continuationState = state;
        return _continue;
    }

    private void InvokeContinuation()
    {
        var continuation = _continuation!;
        var state = _continuationState;
        _continuation = null;
        _continuationState = null;
        // The caller can consume and recycle this source inline. Access no fields afterwards.
        continuation(state);
    }

    private protected void ValidateToken(short token)
    {
        // Once rented again, the 16-bit ValueTask version is the stale awaiter's
        // only guard. ValueTask's single-consumption contract still applies at wraparound.
        if (token != Version || (Volatile.Read(ref _generation) & 1) == 0)
        {
            throw new InvalidOperationException("The dispatch response has already been consumed.");
        }
    }

}

/// <inheritdoc cref="DispatchObservationOwner"/>
internal sealed class DispatchResponseSource<TResult> : DispatchObservationOwner, IValueTaskSource<TResult>
{
    // Retained caller responses can outlive native completion across a 50 x 200 burst.
    internal const int MaxPoolSize = 10000;
    private static readonly ObjectPool<DispatchResponseSource<TResult>, Policy> Pool = new(MaxPoolSize);
    private ValueTask<TResult> _response;

    private DispatchResponseSource()
    {
    }

    // Facet entries can contain spans, so begin ownership without capturing their
    // arguments in a delegate. Construction finishes synchronously before Attach.
    internal static DispatchResponseSource<TResult> Start()
    {
        var source = Pool.Rent();
        source.Begin();
        return source;
    }

    internal ValueTask<TResult> Attach(ValueTask<TResult> response)
    {
        // A synchronously completed response (a cache hit, a buffered reply) is consumed here, so
        // the owner still observes a server error or converter failure that GetResult throws.
        if (response.IsCompletedSuccessfully)
        {
            return ConsumeCompleted(response);
        }

        _response = response;
        return new(this, Version);
    }

    // A completed status only describes transport: a pooled native source can still throw from
    // GetResult. Consume it before finishing so that failure reaches the owner.
    private ValueTask<TResult> ConsumeCompleted(ValueTask<TResult> response)
    {
        TResult result;

        try
        {
            result = response.GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            Fail(error);
            return ValueTask.FromException<TResult>(error);
        }

        CompleteInternal();
        return new(result);
    }

    internal static ValueTask<TResult> Run<TState>(TState state,
        Func<TState, RespireTelemetry.ErrorObservation, ValueTask<TResult>> send)
    {
        var source = Start();
        var observation = source.Observation;
        ValueTask<TResult> response;

        try
        {
            response = send(state, observation);
        }
        catch (Exception error)
        {
            source.Fail(error);
            throw;
        }
        // Borrowers can run during send, but the caller cannot access this response until
        // Run returns. Publish the native response before exposing its ValueTask.
        return source.Attach(response);
    }

    private protected override void ReturnToPool() => Pool.Return(this);

    TResult IValueTaskSource<TResult>.GetResult(short token)
    {
        ValidateToken(token);
        Exception? failure = null;

        try
        {
            return _response.GetAwaiter().GetResult();
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            Finish(failure);
            Pool.Return(this);
        }
    }

    ValueTaskSourceStatus IValueTaskSource<TResult>.GetStatus(short token)
    {
        ValidateToken(token);
        // Pending replies, the common case, cost one inner status probe.
        if (!_response.IsCompleted)
        {
            return ValueTaskSourceStatus.Pending;
        }

        if (_response.IsCompletedSuccessfully)
        {
            return ValueTaskSourceStatus.Succeeded;
        }

        return _response.IsCanceled ? ValueTaskSourceStatus.Canceled : ValueTaskSourceStatus.Faulted;
    }

    void IValueTaskSource<TResult>.OnCompleted(Action<object?> continuation, object? state, short token,
        ValueTaskSourceOnCompletedFlags flags)
    {
        ValidateToken(token);
        var next = SetContinuation(continuation, state);
        var awaiter = _response.ConfigureAwait((flags & ValueTaskSourceOnCompletedFlags.UseSchedulingContext) != 0).GetAwaiter();

        if ((flags & ValueTaskSourceOnCompletedFlags.FlowExecutionContext) != 0)
        {
            awaiter.OnCompleted(next);
        }
        else
        {
            awaiter.UnsafeOnCompleted(next);
        }
    }

    private readonly struct Policy : IPooledObjectPolicy<DispatchResponseSource<TResult>>
    {
        public DispatchResponseSource<TResult> Create() => new();

        public bool TryReset(DispatchResponseSource<TResult> source)
        {
            source.Version = unchecked((short)(source.Version + 1));
            source._response = default;
            return true;
        }
    }
}

/// <summary>
/// Dispatch owner for commands without a result. Wraps the native <see cref="ValueTask"/>
/// directly so a void command pays for one caller-facing source, not a boolean adapter chain.
/// </summary>
internal sealed class VoidDispatchResponseSource : DispatchObservationOwner, IValueTaskSource
{
    private static readonly ObjectPool<VoidDispatchResponseSource, Policy> Pool =
        new(DispatchResponseSource<bool>.MaxPoolSize);
    private ValueTask _response;

    private VoidDispatchResponseSource()
    {
    }

    internal static VoidDispatchResponseSource Start()
    {
        var source = Pool.Rent();
        source.Begin();
        return source;
    }

    internal ValueTask Attach(ValueTask response)
    {
        if (response.IsCompletedSuccessfully)
        {
            return ConsumeCompleted(response);
        }

        _response = response;
        return new(this, Version);
    }

    // See DispatchResponseSource<TResult>.ConsumeCompleted.
    private ValueTask ConsumeCompleted(ValueTask response)
    {
        try
        {
#pragma warning disable CA1849 // IsCompletedSuccessfully proves this GetResult cannot wait; RESP sources can still throw here.
            response.GetAwaiter().GetResult();
#pragma warning restore CA1849
        }
        catch (Exception error)
        {
            Fail(error);
            return ValueTask.FromException(error);
        }

        CompleteInternal();
        return default;
    }

    internal static ValueTask Run<TState>(TState state,
        Func<TState, RespireTelemetry.ErrorObservation, ValueTask> send)
    {
        var source = Start();
        var observation = source.Observation;
        ValueTask response;

        try
        {
            response = send(state, observation);
        }
        catch (Exception error)
        {
            source.Fail(error);
            throw;
        }
        // Borrowers can run during send, but the caller cannot access this response until
        // Run returns. Publish the native response before exposing its ValueTask.
        return source.Attach(response);
    }

    private protected override void ReturnToPool() => Pool.Return(this);

    void IValueTaskSource.GetResult(short token)
    {
        ValidateToken(token);
        Exception? failure = null;

        try
        {
            _response.GetAwaiter().GetResult();
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            Finish(failure);
            Pool.Return(this);
        }
    }

    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token)
    {
        ValidateToken(token);

        if (!_response.IsCompleted)
        {
            return ValueTaskSourceStatus.Pending;
        }

        if (_response.IsCompletedSuccessfully)
        {
            return ValueTaskSourceStatus.Succeeded;
        }

        return _response.IsCanceled ? ValueTaskSourceStatus.Canceled : ValueTaskSourceStatus.Faulted;
    }

    void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token,
        ValueTaskSourceOnCompletedFlags flags)
    {
        ValidateToken(token);
        var next = SetContinuation(continuation, state);
        var awaiter = _response.ConfigureAwait((flags & ValueTaskSourceOnCompletedFlags.UseSchedulingContext) != 0).GetAwaiter();

        if ((flags & ValueTaskSourceOnCompletedFlags.FlowExecutionContext) != 0)
        {
            awaiter.OnCompleted(next);
        }
        else
        {
            awaiter.UnsafeOnCompleted(next);
        }
    }

    private readonly struct Policy : IPooledObjectPolicy<VoidDispatchResponseSource>
    {
        public VoidDispatchResponseSource Create() => new();

        public bool TryReset(VoidDispatchResponseSource source)
        {
            source.Version = unchecked((short)(source.Version + 1));
            source._response = default;
            return true;
        }
    }
}
