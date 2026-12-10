using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Respire.Infrastructure;
using Respire.Networking;

namespace Respire.Internal;

internal enum DedicatedLeaseKind
{
    Ordinary,
    Streaming
}

/// <summary>
/// A small pool of dedicated (non-multiplexed) connections for commands that occupy a
/// connection for their whole duration: BLPOP-style blocking waits, blocking stream reads, and
/// streamed uploads whose source or socket can stall while writing a frame.
/// Multiplexed connections must never run these — one blocking command would stall every
/// pipelined command behind it — so they rent from here instead. Connections are created on
/// demand and a few idle ones are kept for reuse. Rented connections are tracked so client
/// disposal can abort a command blocked server-side (even a BLPOP with an infinite wait).
/// </summary>
/// <remarks>
/// A renter owns its lease until returning or discarding it. Retirement rejects new rentals and
/// drains accepted leases; disposal aborts every owned connection, including closing entries.
/// Failed application sends discard their leases. The router may retry an upload before its
/// header is accepted, preserving the consumed prefix and original deadline. After acceptance,
/// only an explicit server redirect permits replay, and only when the source is replayable.
/// Streaming leases negotiate maintenance independently of ordinary blocking/correction leases;
/// both kinds share the idle-capacity bound and the connection ownership ledger.
/// </remarks>
internal sealed partial class DedicatedConnectionPool(
    string host, int port, RespireConnectionOptions options, ILogger? logger,
    Action<RespireConnectionStateChange>? stateChanged = null,
    Action<RespireConnection>? streamingConnectionCreated = null) : IAsyncDisposable
{
    private int MaxIdle => options.DedicatedPool.MaximumIdle;

    internal RespireEndpoint Endpoint => new(host, port);

    // Identity changes on every MOVING publication, including a handoff to the same address.
    internal RespireConnectionMultiplexer? MovingOwner
    {
        get; init;
    }

    internal object? MovingPublication
    {
        get; init;
    }

    internal bool IsMovingPublicationCurrent => MovingOwner is null
        || ReferenceEquals(MovingPublication, MovingOwner.MovingPublication);

    // Cluster diagnostics acquire the router's _nodesGate before this gate. Never call
    // back into the router or invoke user callbacks while holding this gate.
    private readonly Lock _gate = new();
    private readonly List<Entry> _idle = new(Math.Min(options.DedicatedPool.MaximumIdle, 4));
    private readonly RespireConnectionOptions _ordinaryOptions = options with
    { MaintenanceNotifications = RespireMaintenanceNotificationMode.Disabled, IsDedicatedConnection = true };
    private readonly RespireConnectionOptions _streamingOptions = options with { IsDedicatedConnection = true };
    // Keep closing entries registered until socket and receive/flush cleanup actually completes.
    private readonly Dictionary<RespireConnection, Entry> _connections = [];
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private TaskCompletionSource? _completion;
    private Exception? _closeError;
    private int _connecting;
    // _connecting also covers post-handshake callbacks; only _creating reserves an unregistered socket.
    private int _creating;
    private TaskCompletionSource? _availability;
    private ITimer? _idleTimer;
    private ITimer? _connectionLifetimeTimer;
    private int _metricsRegistered;
    private bool _stopping;
    private bool _movingHandoffsCaptured;
    private bool _cancellationComplete;

    /// <summary>True for a Cluster replica pool, whose connections enter READONLY mode.</summary>
    internal bool IsReadOnly => options.ReadOnly;

    internal bool IsStopping
    {
        get
        {
            lock (_gate)
            {
                return _stopping;
            }
        }
    }

    /// <summary>
    /// Classifies acquisition errors eligible for route-specific reselection when the caller observes
    /// a stopping pool. A CONNECT timeout may predate retirement; no causal ordering is inferred.
    /// The route, not this classifier, determines whether retirement retries have an attempt limit.
    /// This does not classify Redis handshake timeouts or authorize replay of an admitted command.
    /// </summary>
    internal static bool IsRetirementFailure(Exception error)
        => error is ObjectDisposedException or OperationCanceledException
            or RespireTimeoutException { CommandName: "CONNECT", Diagnostics.Stage: RespireCommandStage.Connecting };

    internal (int Borrowed, int Connecting, bool CleanupFailed) CaptureRetirementState()
    {
        lock (_gate)
        {
            var borrowed = 0;

            foreach (var entry in _connections.Values)
            {
                if (entry.State == State.Rented)
                {
                    borrowed++;
                }
            }

            return (borrowed, _connecting, _closeError is not null);
        }
    }

    private enum State
    {
        Idle,
        Rented,
        Closing
    }

    private sealed class Entry(RespireConnection connection, DedicatedLeaseKind kind)
    {
        internal readonly RespireConnection Connection = connection;
        internal readonly DedicatedLeaseKind Kind = kind;
        internal State State = State.Rented;
        internal bool CountedForIdleRetention;
        internal TaskCompletionSource? Closed;
        internal long IdleSince;
        internal bool LifetimeExpired;
        internal bool Evicted;
    }

    public async ValueTask<RespireConnection> RentAsync(
        CancellationToken cancellationToken, bool armHandshakeDeadline = true, bool reuseIdle = true,
        DedicatedLeaseKind kind = DedicatedLeaseKind.Ordinary, string? preferredZone = null,
        bool recoverConnection = true)
    {
        if (Volatile.Read(ref _metricsRegistered) == 0 && Interlocked.Exchange(ref _metricsRegistered, 1) == 0)
        {
            ConnectionTelemetry.TrackDedicatedPool(this, host, port, options.Database);
        }
        // Maintenance negotiation is connection state. Keep these leases separate from blocking
        // and corrective leases, while retaining one ownership/drain ledger and idle bound.
        var useStreamingMaintenance = kind == DedicatedLeaseKind.Streaming && options.MaintenanceNotifications != RespireMaintenanceNotificationMode.Disabled;
        var connectionOptions = useStreamingMaintenance ? _streamingOptions : _ordinaryOptions;
        var compatibleKind = useStreamingMaintenance ? DedicatedLeaseKind.Streaming : DedicatedLeaseKind.Ordinary;
        long waitStarted = 0;

        while (true)
        {
            Entry? stale = null;
            RespireConnection? reused = null;
            Task? available = null;

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_stopping, this);
                cancellationToken.ThrowIfCancellationRequested();

                if (reuseIdle && TryTakeIdle(compatibleKind, preferredZone, out var entry))
                {
                    if (entry.Connection.IsConnected && !MarkLifetimeExpired(entry))
                    {
                        entry.State = State.Rented;
                        entry.Connection.SetLeaseRented(true);
                        reused = entry.Connection;
                    }
                    else
                    {
                        BeginCloseLocked(entry);
                        stale = entry;
                    }
                }
                else if (options.DedicatedPool.MaximumSize is not { } maximum
                    || _connections.Count + _creating < maximum)
                {
                    // Reserve acquisition before reading the lifetime token. Completion cannot
                    // dispose its source until this acquisition has finished all cleanup.
                    _connecting++;
                    _creating++;
                    break;
                }
                else
                {
                    // An incompatible idle lease (or a fresh-only request) must not strand capacity.
                    // Closing remains charged until its receive/flush cleanup has completed.
                    if (_idle.Count != 0)
                    {
                        stale = _idle[0];
                        _idle.RemoveAt(0);

                        if (_idleTimer is not null)
                        {
                            PauseIdleTimerIfEmptyLocked();
                        }

                        stale.Connection.RequestMetricCloseReason(ConnectionTelemetry.CloseReason.IdleEviction);
                        BeginCloseLocked(stale);
                    }

                    available = (_availability ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                }
            }

            if (reused is not null)
            {
                if (waitStarted != 0)
                {
                    reused.RecordConnectionWait(waitStarted);
                }

                return reused;
            }

            if (waitStarted == 0)
            {
                waitStarted = Stopwatch.GetTimestamp();
            }

            if (stale is not null)
            {
                StartClose(stale);
            }

            if (available is not null)
            {
                await available.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        if (waitStarted == 0)
        {
            waitStarted = Stopwatch.GetTimestamp();
        }

        var registered = false;

        try
        {
            using var connectCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, _lifetimeCancellation.Token);
            RespireConnection connection;

            try
            {
                // Deadline ownership and connection recovery are independent. Redirects keep
                // recovery under their logical deadline; corrective fences disable both.
                connection = connectionOptions.ReconnectPolicy is { } policy && recoverConnection
                    ? await ConnectWithRecoveryAsync(policy, connectionOptions, connectCancellation.Token,
                        armHandshakeDeadline).ConfigureAwait(false)
                    : await RespireConnection.ConnectAsync(
                        host, port, connectionOptions, logger, connectCancellation.Token, armHandshakeDeadline).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (CommandTimeoutCancellation.IsFromLinkedToken(
                error, cancellationToken, connectCancellation.Token))
            {
                // Unwrap only our own lifetime link, preserving independent retirement cancellation.
                throw new OperationCanceledException(error.Message, error, cancellationToken);
            }

            var entry = new Entry(connection, compatibleKind);
            bool accepted;

            lock (_gate)
            {
                _connections.Add(connection, entry);
                _creating--;
                registered = true;
                accepted = !_stopping;

                if (!accepted)
                {
                    BeginCloseLocked(entry);
                }
            }

            if (accepted)
            {
                try
                {
                    // Observers may publish a handoff and retire this pool. Never call them
                    // under the ownership gate; the borrower still owns any returned lease.
                    if (useStreamingMaintenance)
                    {
                        streamingConnectionCreated?.Invoke(connection);
                    }

                    connection.RecordConnectionWait(waitStarted);
                    return connection;
                }
                catch
                {
                    await DiscardAsync(connection).ConfigureAwait(false);
                    throw;
                }
            }

            await CloseAsync(entry).ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(DedicatedConnectionPool));
        }
        finally
        {
            lock (_gate)
            {
                _connecting--;

                if (!registered)
                {
                    _creating--;
                }

                SignalAvailabilityLocked();
                CompleteIfDrainedLocked();
            }
        }
    }

    // Called under _gate. The bounded list acts as a stack for each compatible lease kind.
    private bool TryTakeIdle(DedicatedLeaseKind kind, string? preferredZone, out Entry entry)
    {
        var selected = -1;

        for (var index = _idle.Count - 1; index >= 0; index--)
        {
            if (_idle[index].Kind != kind)
            {
                continue;
            }

            if (selected < 0)
            {
                selected = index;
            }

            var connection = _idle[index].Connection;

            if (preferredZone is null || connection.IsConnected && ReadFallbackPolicy.IsSameZone(connection, preferredZone))
            {
                selected = index;
                break;
            }
        }

        if (selected >= 0)
        {
            entry = _idle[selected];
            _idle.RemoveAt(selected);

            if (_idleTimer is not null)
            {
                PauseIdleTimerIfEmptyLocked();
            }

            return true;
        }

        entry = null!;
        return false;
    }

    /// <summary>Returns a healthy connection for reuse; anything else (or overflow) is closed.</summary>
    public void Return(RespireConnection connection)
    {
        Debug.Assert(!connection.IsStreamingWriteActive, "A streaming send must release its write path before pool return.");
        Entry? closing = null;

        lock (_gate)
        {
            if (!_connections.TryGetValue(connection, out var entry) || entry.State != State.Rented)
            {
                return;
            }

            if (!_stopping && connection.IsConnected && !entry.Evicted && !MarkLifetimeExpired(entry))
            {
                if (_idle.Count == MaxIdle)
                {
                    var sameKind = 0;

                    foreach (var idle in _idle)
                    {
                        if (idle.Kind == entry.Kind)
                        {
                            sameKind++;
                        }
                    }
                    // A lone kind may use all idle slots. Under mixed demand, each can reclaim
                    // half by evicting the other kind's oldest idle entry, avoiding reconnect churn.
                    if (sameKind < MaxIdle / 2)
                    {
                        var other = 0;

                        while (other < _idle.Count && _idle[other].Kind == entry.Kind)
                        {
                            other++;
                        }

                        Debug.Assert(other < _idle.Count,
                            "A full pool below this kind's reserved share must contain another lease kind.");
                        closing = _idle[other];
                        closing.Connection.RequestMetricCloseReason(ConnectionTelemetry.CloseReason.IdleEviction);
                        _idle.RemoveAt(other);
                        BeginCloseLocked(closing);
                    }
                }

                if (_idle.Count < MaxIdle)
                {
                    entry.State = State.Idle;
                    entry.Connection.SetLeaseRented(false);

                    if (options.DedicatedPool.IdleTimeout is { } timeout)
                    {
                        entry.IdleSince = options.DedicatedPool.TimeProvider.GetTimestamp();

                        if (_idleTimer is null)
                        {
                            _idleTimer = options.DedicatedPool.TimeProvider.CreateTimer(
                                static state => ((DedicatedConnectionPool)state!).RetireIdle(), this, timeout, timeout);
                        }
                        else if (_idle.Count == 0)
                        {
                            _idleTimer.Change(timeout, timeout);
                        }
                    }

                    _idle.Add(entry);
                    ScheduleIdleLifetimeLocked();
                    SignalAvailabilityLocked();
                }
                else
                {
                    closing = entry;
                    connection.RequestMetricCloseReason(ConnectionTelemetry.CloseReason.IdleEviction);
                }
            }
            else
            {
                closing = entry;
            }

            if (ReferenceEquals(closing, entry))
            {
                BeginCloseLocked(entry);
            }
        }

        if (closing is not null)
        {
            StartClose(closing);
        }
    }

    /// <summary>
    /// Stops reusing a socket whose server redirected a command back to this endpoint. An idle
    /// socket closes now; a rented socket closes when its lease returns.
    /// </summary>
    internal void Evict(RespireConnection connection)
    {
        Entry? entry;

        lock (_gate)
        {
            if (!_connections.TryGetValue(connection, out entry))
            {
                return;
            }

            if (entry.State == State.Rented)
            {
                entry.Evicted = true;
                return;
            }

            if (entry.State != State.Idle || !_idle.Remove(entry))
            {
                return;
            }

            BeginCloseLocked(entry);
        }

        StartClose(entry);
    }

    /// <summary>Removes a failed or abandoned lease and waits for its cleanup.</summary>
    public ValueTask DiscardAsync(RespireConnection connection)
    {
        Entry entry;

        lock (_gate)
        {
            if (!_connections.TryGetValue(connection, out entry!))
            {
                return ValueTask.CompletedTask;
            }

            if (entry.State == State.Closing)
            {
                return new ValueTask(entry.Closed!.Task);
            }
            // Cleanup may run again after a lease has already been returned.
            if (entry.State != State.Rented)
            {
                return ValueTask.CompletedTask;
            }

            BeginCloseLocked(entry);
        }

        StartClose(entry);
        return new ValueTask(entry.Closed!.Task);
    }

    /// <summary>
    /// Stops rentals and pending handshakes, closes idle sockets, and waits for borrowed leases
    /// to return. Accepted operations can finish; DisposeAsync can still abort them later.
    /// </summary>
    internal ValueTask RetireAsync(bool moving = false) => Stop(abortBorrowed: false, moving);

    /// <summary>Stops the pool and aborts borrowed operations, including an existing retirement.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await Stop(abortBorrowed: true).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // Preserve best-effort client disposal. Retirement owners can still observe
            // the fault on the shared completion returned by RetireAsync.
            logger?.DedicatedPoolDisposalFailed(host, port, error);
        }
    }

    internal List<RespireConnection>? CaptureMovingHandoffs()
    {
        lock (_gate)
        {
            if (_stopping || _movingHandoffsCaptured)
            {
                return null;
            }

            List<RespireConnection>? handedOff = null;

            foreach (var entry in _connections.Values)
            {
                if (entry.State != State.Closing && entry.Connection.IsConnected)
                {
                    (handedOff ??= []).Add(entry.Connection);
                }
            }
            // Even an empty publication excludes handshakes that finish afterwards.
            _movingHandoffsCaptured = true;
            return handedOff;
        }
    }

    private ValueTask Stop(bool abortBorrowed, bool moving = false)
    {
        List<Entry>? closing = null;
        List<RespireConnection>? handedOff = null;
        bool cancel;
        Task completion;

        lock (_gate)
        {
            cancel = !_stopping;
            _stopping = true;
            _idleTimer?.Dispose();
            _idleTimer = null;
            _connectionLifetimeTimer?.Dispose();
            _connectionLifetimeTimer = null;
            SignalAvailabilityLocked();
            _completion ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            completion = _completion.Task;

            foreach (var entry in _connections.Values)
            {
                // Count only live members of this retired publication. Closing entries and
                // connections whose handshake finishes after retirement were not handed off.
                if (cancel && moving && !_movingHandoffsCaptured && entry.State != State.Closing && entry.Connection.IsConnected)
                {
                    (handedOff ??= []).Add(entry.Connection);
                }

                if (entry.State == State.Idle || (abortBorrowed && entry.State == State.Rented))
                {
                    BeginCloseLocked(entry);
                    (closing ??= []).Add(entry);
                }
            }

            _idle.Clear();
        }

        if (cancel)
        {
            try
            {
                // Outside the gate: cancellation may synchronously finish an acquisition.
#pragma warning disable CA1849 // Stop publishes _cancellationComplete only after these callbacks finish, before scheduling entry cleanup.
                _lifetimeCancellation.Cancel();
#pragma warning restore CA1849
            }
            catch (Exception error)
            {
                lock (_gate)
                {
                    _closeError ??= error;
                }
            }
            finally
            {
                lock (_gate)
                {
                    _cancellationComplete = true;
                    CompleteIfDrainedLocked();
                }
            }
        }

        if (closing is not null)
        {
            foreach (var entry in closing)
            {
                StartClose(entry);
            }
        }
        // Admission is closed and idle cleanup is running before any listener can block.
        // Borrowed operations still drain normally; callbacks run outside ownership gates.
        if (handedOff is not null)
        {
            foreach (var connection in handedOff)
            {
                connection.RecordConnectionHandoff();
            }
        }

        return new ValueTask(completion);
    }

    private static void BeginCloseLocked(Entry entry)
    {
        entry.State = State.Closing;
        entry.Closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // Closed and the retirement completion carry connection failures to their waiters.
    // The pool also owns faults from the background close itself, such as a throwing logger.
    private void StartClose(Entry entry)
    {
        CleanupTasks.ObserveFault(CloseAsync(entry));
    }

    private async Task CloseAsync(Entry entry)
    {
        Exception? failure = null;

        try
        {
            if (entry.LifetimeExpired)
            {
                entry.Connection.RecordConnectionRecycle();
            }

            await entry.Connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure = error;
        }

        lock (_gate)
        {
            if (_stopping)
            {
                _closeError ??= failure;
            }

            _connections.Remove(entry.Connection);
            SignalAvailabilityLocked();

            if (failure is null)
            {
                entry.Closed!.TrySetResult();
            }
            else
            {
                entry.Closed!.TrySetException(failure);
                // Return, idle eviction and Stop can close entries without a DiscardAsync
                // waiter. The pool owns observation; awaiting Closed still preserves the
                // failure for discarders, as does the shared retirement completion.
                _ = entry.Closed.Task.Exception;
            }

            CompleteIfDrainedLocked();
        }

        if (failure is not null)
        {
            logger?.DedicatedConnectionCloseFailed(host, port, failure);
        }
    }

    private void CompleteIfDrainedLocked()
    {
        if (!_stopping || !_cancellationComplete || _connecting != 0 || _connections.Count != 0
            || _completion!.Task.IsCompleted)
        {
            return;
        }

        _lifetimeCancellation.Dispose();

        if (_closeError is null)
        {
            _completion.TrySetResult();
        }
        else
        {
            _completion.TrySetException(_closeError);
        }
    }
}
