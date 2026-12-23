using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Respire.Commands;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;

namespace Respire.Infrastructure;

// The scope is the receiving physical connection. The token orders the push against slot
// owner mutations (see ClusterSlotMutationClock).
internal delegate void MaintenanceNotificationHandler(
    RespireConnectionMultiplexer sender, object sequenceScope, MaintenanceNotification notification,
    long slotMutationToken);

/// <summary>
/// Round-robins commands across a fixed set of fully multiplexed <see cref="RespireConnection"/>s.
/// Every connection pipelines concurrent commands, so there is no per-command checkout — a dead
/// connection is skipped and replaced in the background. Supports lazy start: create unconnected,
/// then <see cref="EnsureConnectedAsync"/> before first use (idempotent, thread-safe).
/// </summary>
internal sealed partial class RespireConnectionMultiplexer : IAsyncDisposable
{
    private readonly RespireConnection?[] _connections;
    private readonly long[] _movingPublicationGenerations;
    private readonly int _connectionMask;
    private readonly int[] _reconnecting;
    private readonly int[]? _reconnectAttempts;
    private readonly Exception?[]? _reconnectErrors;
    private readonly RespireConnectionOptions _options;
    private ActiveEndpoint _activeEndpoint;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly SemaphoreSlim _correctionIdentityGate = new(1, 1);
    private readonly SemaphoreSlim _retiredFenceGate = new(1, 1);
    private readonly ConcurrentDictionary<RetiredClientIdentity, byte> _retiredServerClientIds = new();
    private readonly Lock _stateNotificationGate = new();
    private readonly Queue<StateNotification> _stateNotifications = [];
    // Every selection advances this shared round-robin cursor. It lives on its own cache
    // line so the increments do not invalidate the read-mostly fields that dispatch reads.
    private readonly SelectionCursor _rotation = new();
    // Connected, retired and disposed flags in one field, so steady-state selection reads one
    // volatile value instead of three. Flags are only ever added.
    private int _lifecycleState;
    private bool _retirementDrained;
    // Cold lifecycle transitions share this gate; normal selection reads only volatile state.
    // A reconnect reserves ownership before starting so shutdown also awaits unpublished work.
    // Lock order: _lifecycleGate, then MovingHandoffCoordinator.Gate.
    private readonly Lock _lifecycleGate = new();
    private readonly CancellationTokenSource _stopConnecting = new();
    private readonly CancellationTokenSource _abortCancellation = new();
    private int _activeReconnects;
    private TaskCompletionSource? _reconnectsDrained;
    private TaskCompletionSource? _retirementCompletion;
    private TaskCompletionSource? _disposeCompletion;
    private int _trackServerClientIds;
    private RespireServerException? _correctionOrderingFailure;
    private volatile bool _correctionOrderingReady;
    private bool _publishingStateNotifications;

    private const int ConnectedState = 1;
    private const int RetiredState = 2;
    private const int DisposedState = 4;

    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private sealed class SelectionCursor
    {
        [FieldOffset(64)]
        internal uint Next;
    }

    public string Host
    {
        get;
    }

    public int Port
    {
        get;
    }

    public int ConnectionCount => _connections.Length;

    internal bool IsRetired => (Volatile.Read(ref _lifecycleState) & RetiredState) != 0;

    private bool IsDisposed => (Volatile.Read(ref _lifecycleState) & DisposedState) != 0;

    // Disposal also sets the retired flag, so this excludes both.
    private bool IsOperational => !IsRetired;

    // The next round-robin start; tests use it to pin which slot the next selection takes.
    internal uint SelectionRotation
    {
        get => Volatile.Read(ref _rotation.Next);
        set => Volatile.Write(ref _rotation.Next, value);
    }

    internal bool HasPendingCorrectionFences => !_retiredServerClientIds.IsEmpty;

    internal int PendingCorrectionFenceCount => _retiredServerClientIds.Count;

    // Published only after accepted work drained and every failed-socket identity was collected.
    internal bool RetirementDrained => Volatile.Read(ref _retirementDrained);

    internal bool IsInitialized => (Volatile.Read(ref _lifecycleState) & ConnectedState) != 0;

    /// <summary>Attempts made before this multiplexer first connected.</summary>
    internal InitialConnectionState InitialConnection
    {
        get;
    } = new();

    internal bool HasReliableCorrectionOrdering => _correctionOrderingReady;

    internal bool IsReliableCorrectionOrderingUnavailable =>
        Volatile.Read(ref _correctionOrderingFailure) is not null;

    /// <summary>The definitive CLIENT ID / CLIENT KILL denial recorded for this node, if any.</summary>
    internal string? CorrectionOrderingFailure => Volatile.Read(ref _correctionOrderingFailure)?.Message;

    /// <summary>The options every connection (and any subscriber) is built from.</summary>
    public RespireConnectionOptions Options => _options;

    /// <summary>
    /// Raised when any client-owned connection begins reconnecting, reconnects, or disconnects
    /// because of failure or disposal.
    /// </summary>
    public event Action<RespireConnectionStateChange>? StateChanged;

    internal event Action<int, RespireConnectionStateChange>? SlotStateChanged;

    // Raised for SMIGRATED pushes only; other maintenance kinds have no topology consumer.
    // The scope is the receiving physical connection; SMIGRATED sequence IDs are scoped to it.
    // Subscription changes record handler epochs using ClusterSlotMutationClock, so a receive
    // token selects the handlers that were eligible before attach, detach, retirement or disposal.
    internal event MaintenanceNotificationHandler? MaintenanceNotificationReceived
    {
        add
        {
            lock (_maintenanceHandlersGate)
            {
                var boundary = ClusterSlotMutationClock.Next();
                CloseMaintenanceHandlerEpoch(boundary);
                _maintenanceNotificationReceived += value;

                if (IsOperational && _maintenanceNotificationReceived is { } handlers)
                {
                    ClusterSlotMutationClock.Track(this);
                    _maintenanceHandlerEpochs.Add((boundary, long.MaxValue, handlers));
                }
            }
        }
        remove
        {
            lock (_maintenanceHandlersGate)
            {
                var boundary = ClusterSlotMutationClock.Next();
                CloseMaintenanceHandlerEpoch(boundary);
                _maintenanceNotificationReceived -= value;

                if (IsOperational && _maintenanceNotificationReceived is { } handlers)
                {
                    ClusterSlotMutationClock.Track(this);
                    _maintenanceHandlerEpochs.Add((boundary, long.MaxValue, handlers));
                }
            }
        }
    }

    private readonly Lock _maintenanceHandlersGate = new();
    private MaintenanceNotificationHandler? _maintenanceNotificationReceived;
    // A receive loop stamps and registers its fence before waiting for this gate. Keep only
    // epochs that an in-flight receive can still select; older closed epochs are pruned.
    private readonly List<(long Start, long End, MaintenanceNotificationHandler Handlers)> _maintenanceHandlerEpochs = [];

    internal int MaintenanceHandlerEpochCount
    {
        get
        {
            lock (_maintenanceHandlersGate)
            {
                return _maintenanceHandlerEpochs.Count;
            }
        }
    }

    // Receive loop: the fence is stamped as soon as the push is identified. Select its matching
    // subscription epoch under the same gate used to publish epoch boundaries.
    internal MaintenanceNotificationHandler? CaptureMaintenanceHandlers(long slotMutationToken)
    {
        lock (_maintenanceHandlersGate)
        {
            for (var i = _maintenanceHandlerEpochs.Count - 1; i >= 0; i--)
            {
                var epoch = _maintenanceHandlerEpochs[i];

                if (slotMutationToken >= epoch.Start && slotMutationToken < epoch.End)
                {
                    return epoch.Handlers;
                }
            }

            return null;
        }
    }

    internal MaintenanceNotificationHandler? CaptureMaintenanceHandlers()
    {
        using var capture = ClusterSlotMutationClock.BeginCapture(this);
        return CaptureMaintenanceHandlers(capture.Token);
    }

    internal void PruneMaintenanceHandlerEpochs()
    {
        lock (_maintenanceHandlersGate)
        {
            PruneMaintenanceHandlerEpochsLocked();
        }
    }

    private void CloseMaintenanceHandlerEpoch(long boundary)
    {
        if (_maintenanceHandlerEpochs.Count is > 0)
        {
            var current = _maintenanceHandlerEpochs[^1];

            if (current.End == long.MaxValue)
            {
                _maintenanceHandlerEpochs[^1] = (current.Start, boundary, current.Handlers);
            }
        }

        PruneMaintenanceHandlerEpochsLocked();
    }

    private void PruneMaintenanceHandlerEpochsLocked()
    {
        var removable = 0;

        while (removable < _maintenanceHandlerEpochs.Count)
        {
            var epoch = _maintenanceHandlerEpochs[removable];

            if (epoch.End == long.MaxValue
                || ClusterSlotMutationClock.HasActiveCapture(this, epoch.Start, epoch.End))
            {
                break;
            }

            removable++;
        }

        if (removable > 0)
        {
            _maintenanceHandlerEpochs.RemoveRange(0, removable);
        }
    }

    // The caller captures handlers for the token recorded by the receive loop.
    internal void PublishMaintenanceNotification(MaintenanceNotificationHandler? handlers,
        object sequenceScope, MaintenanceNotification notification, long slotMutationToken)
        => handlers?.Invoke(this, sequenceScope, notification, slotMutationToken);

    // Test convenience: delivers the notification as if it was received with this token now.
    internal void PublishMaintenanceNotification(
        object sequenceScope, MaintenanceNotification notification, long slotMutationToken)
        => PublishMaintenanceNotification(CaptureMaintenanceHandlers(slotMutationToken), sequenceScope, notification, slotMutationToken);

    // Test convenience: stamps the notification as received now.
    internal void PublishMaintenanceNotification(object sequenceScope, MaintenanceNotification notification)
        => PublishMaintenanceNotification(sequenceScope, notification, ClusterSlotMutationClock.Next());

    internal bool IsReconnecting
    {
        get
        {
            for (var i = 0; i < _reconnecting.Length; i++)
            {
                if (Volatile.Read(ref _reconnecting[i]) != 0)
                {
                    return true;
                }
            }

            return false;
        }
    }

    internal bool? GetReconnectState(RespireConnection connection)
    {
        var slot = FindSlot(connection);

        if (slot < 0)
        {
            return null;
        }

        var reconnecting = Volatile.Read(ref _reconnecting[slot]) != 0;
        // The slot may have been replaced while its reconnect flag was sampled.
        return ReferenceEquals(connection, Volatile.Read(ref _connections[slot])) ? reconnecting : null;
    }

    internal RespireTimeoutDiagnostics CaptureConnectionWait()
        => RespireTimeoutDiagnostics.Capture(RespireCommandStage.Connecting,
            new RespireEndpoint(Host, Port), isConnected: IsConnected, isReconnecting: IsReconnecting);

    public bool IsConnected
    {
        get
        {
            if (Volatile.Read(ref _lifecycleState) != ConnectedState)
            {
                return false;
            }

            foreach (var connection in _connections)
            {
                if (connection is { IsAcceptingCommands: true })
                {
                    return true;
                }
            }

            return false;
        }
    }

    // Metadata belongs to each physical connection and changes on replacement. A known
    // remote primary need not reconnect merely to lose an AZ-affinity comparison.
    internal bool MayBeInAvailabilityZone(string? clientZone)
    {
        if (IsRetired)
        {
            return true;
        }

        for (var slot = 0; slot < _connections.Length; slot++)
        {
            var connection = Volatile.Read(ref _connections[slot]);

            if (connection?.AvailabilityZone is not { } zone
                || string.Equals(zone, clientZone, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal bool HasConnection(Func<RespireConnection, bool> predicate)
    {
        if (Volatile.Read(ref _lifecycleState) != ConnectedState)
        {
            return false;
        }

        foreach (var connection in _connections)
        {
            if (connection is { IsAcceptingCommands: true } && predicate(connection))
            {
                return true;
            }
        }

        return false;
    }

    private RespireConnectionMultiplexer(string host, int port, int connectionCount, RespireConnectionOptions options, ILogger? logger)
    {
        Host = host;
        Port = port;
        _activeEndpoint = new ActiveEndpoint(host, port);
        _options = options;
        _logger = logger;
        _connections = new RespireConnection?[connectionCount];
        _movingPublicationGenerations = new long[connectionCount];
        _connectionMask = BitOperations.IsPow2((uint)connectionCount) ? connectionCount - 1 : -1;
        _reconnecting = new int[connectionCount];
        _reconnectAttempts = options.ReconnectPolicy is null ? null : new int[connectionCount];
        _reconnectErrors = options.ReconnectPolicy is null ? null : new Exception?[connectionCount];
    }

    /// <summary>Creates an unconnected multiplexer; call <see cref="EnsureConnectedAsync"/> before use.</summary>
    public static RespireConnectionMultiplexer Create(
        string host, int port = 6379, int connectionCount = 1, RespireConnectionOptions? options = null, ILogger? logger = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(connectionCount);

        return new RespireConnectionMultiplexer(host, port, connectionCount, options ?? RespireConnectionOptions.Default, logger);
    }

    public static async Task<RespireConnectionMultiplexer> CreateAsync(
        string host,
        int port = 6379,
        int connectionCount = 1,
        RespireConnectionOptions? options = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        var multiplexer = Create(host, port, connectionCount, options, logger);

        try
        {
            await multiplexer.EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await multiplexer.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return multiplexer;
    }

    /// <summary>Opens all connections on first call; later calls return immediately.</summary>
    public async ValueTask EnsureConnectedAsync(CancellationToken cancellationToken = default,
        bool observeEstablishmentErrors = false, bool armHandshakeDeadline = true)
    {
        ThrowIfUnavailable();

        if (IsInitialized)
        {
            return;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopConnecting.Token);
        InitialConnection.Begin();
        Exception? failure = null;

        try
        {
            await InitializeConnectionsAsync(lifetime.Token, observeEstablishmentErrors, armHandshakeDeadline).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (CommandTimeoutCancellation.IsFromLinkedToken(
            error, cancellationToken, lifetime.Token))
        {
            failure = error;
            // Retirement cancellation keeps its own identity; caller/deadline cancellation crosses our link.
            throw new OperationCanceledException(error.Message, error, cancellationToken);
        }
        catch (Exception error)
        {
            failure = error;
            throw;
        }
        finally { InitialConnection.Complete(failure); }
    }

    private async ValueTask InitializeConnectionsAsync(CancellationToken cancellationToken, bool observeEstablishmentErrors,
        bool armHandshakeDeadline)
    {
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            ThrowIfUnavailable();

            if (IsInitialized)
            {
                return;
            }

            var connectTasks = new Task<RespireConnection>[_connections.Length];
            var options = observeEstablishmentErrors ? _options with { ObserveEstablishmentErrors = true } : _options;

            for (var i = 0; i < connectTasks.Length; i++)
            {
                var endpoint = Volatile.Read(ref _activeEndpoint);
                connectTasks[i] = RespireConnection.ConnectAsync(endpoint.Host, endpoint.Port, options, _logger, cancellationToken,
                    armHandshakeDeadline);
            }

            try
            {
                var connections = await Task.WhenAll(connectTasks).ConfigureAwait(false);

                lock (_lifecycleGate)
                {
                    ThrowIfUnavailable();

                    for (var i = 0; i < connections.Length; i++)
                    {
                        connections[i].MultiplexerSlot = i;
                        connections[i].MovingPublicationGeneration = Volatile.Read(ref _movingPublicationGenerations[i]);
                        connections[i].Multiplexer = this;
                        Volatile.Write(ref _connections[i], connections[i]);
                    }

                    Interlocked.Or(ref _lifecycleState, ConnectedState);
                }

                for (var i = 0; i < connections.Length; i++)
                {
                    ObservePublishedConnection(i, connections[i]);
                }
            }
            catch
            {
                foreach (var task in connectTasks)
                {
                    if (!task.IsCompletedSuccessfully)
                    {
                        continue;
                    }

                    try
                    {
                        RespireConnection connection = await task.ConfigureAwait(false);
                        await connection.DisposeAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // Preserve the startup failure and continue disposing the remaining connections.
                    }
                }

                throw;
            }
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <summary>Returns the next healthy connection, scheduling replacement of any dead ones seen.</summary>
    public RespireConnection GetConnection()
        => _connections.Length == 1
            ? GetSingleConnection()
            : GetConnection(Interlocked.Increment(ref _rotation.Next));

    // A ready-only read may yield to its bounded backlog before ROLE validation. Return
    // the actual rotation ticket so that this handoff does not skip the unvalidated socket.
    internal RespireConnection GetConnectionForReadSelection(string? preferredZone, out uint? rotation)
    {
        rotation = null;

        if (_connections.Length == 1)
        {
            return GetSingleConnection();
        }

        var start = Interlocked.Increment(ref _rotation.Next);
        rotation = start;
        return GetConnection(start, preferredZone);
    }

    internal void RestoreReadSelectionRotation(uint rotation)
        => Interlocked.CompareExchange(ref _rotation.Next, unchecked(rotation - 1), rotation);

    // A ready replica read takes the socket GetConnection() would take next, but never schedules a
    // reconnect or throws: on a miss it hands the ticket back and the normal selector runs.
    internal RespireConnection? TryGetReadySelectionConnection(out uint? rotation)
    {
        rotation = null;

        if (Volatile.Read(ref _lifecycleState) != ConnectedState)
        {
            return null;
        }

        if (_connections.Length == 1)
        {
            return Volatile.Read(ref _connections[0]) is { IsAcceptingCommands: true } single ? single : null;
        }

        var start = Interlocked.Increment(ref _rotation.Next);
        var slot = _connectionMask >= 0
            ? (int)(start & (uint)_connectionMask)
            : (int)(start % (uint)_connections.Length);

        if (Volatile.Read(ref _connections[slot]) is { IsAcceptingCommands: true } connection)
        {
            rotation = start;
            return connection;
        }

        RestoreReadSelectionRotation(start);
        return null;
    }

    // Diagnostics must not schedule reconnects or initialize an unused connection slot.
    internal RespireConnection? GetExistingHealthConnection()
    {
        if (!IsOperational)
        {
            return null;
        }

        for (var index = 0; index < _connections.Length; index++)
        {
            var slot = Volatile.Read(ref _connections[index]);

            if (slot is { IsAcceptingCommands: true })
            {
                return slot;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns a stable healthy connection for an affinity value, probing replacements in a
    /// deterministic order when its preferred connection is unavailable.
    /// </summary>
    internal RespireConnection GetConnection(int affinity)
        => _connections.Length == 1
            ? GetSingleConnection()
            : GetConnection(unchecked((uint)affinity));

    /// <summary>Prefers a matching physical connection while retaining round-robin or slot-affinity order.</summary>
    internal RespireConnection GetConnectionForZone(string zone, int? affinity = null)
    {
        if (_connections.Length == 1)
        {
            return GetSingleConnection();
        }

        var start = affinity is { } value ? unchecked((uint)value) : Interlocked.Increment(ref _rotation.Next);
        return GetConnection(start, zone);
    }

    private RespireConnection GetConnection(uint startIndex, string? preferredZone = null)
    {
        if (Volatile.Read(ref _lifecycleState) != ConnectedState)
        {
            ThrowNotSelectable();
        }

        RespireConnection? fallback = null;
        var count = _connections.Length;

        for (var i = 0; i < count; i++)
        {
            var offset = startIndex + (uint)i;
            var slot = _connectionMask >= 0
                ? (int)(offset & (uint)_connectionMask)
                : (int)(offset % (uint)count);
            var connection = Volatile.Read(ref _connections[slot]);

            if (connection is { IsAcceptingCommands: true })
            {
                if (preferredZone is null || string.Equals(connection.AvailabilityZone, preferredZone, StringComparison.Ordinal))
                {
                    return connection;
                }

                fallback ??= connection;
            }
            else
            {
                ScheduleReconnect(slot);
            }
        }

        if (fallback is not null)
        {
            return fallback;
        }

        ThrowNoHealthyConnection();
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private RespireConnection GetSingleConnection()
    {
        if (Volatile.Read(ref _lifecycleState) == ConnectedState
            && Volatile.Read(ref _connections[0]) is { IsAcceptingCommands: true } connection)
        {
            return connection;
        }

        return GetSingleConnectionSlow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private RespireConnection GetSingleConnectionSlow()
    {
        if (Volatile.Read(ref _lifecycleState) != ConnectedState)
        {
            ThrowNotSelectable();
        }

        // A replacement may have been published since the inlined read.
        if (Volatile.Read(ref _connections[0]) is { IsAcceptingCommands: true } connection)
        {
            return connection;
        }

        ScheduleReconnect(0);
        ThrowNoHealthyConnection();
        return null;
    }

    // Throws the disposed or retired exception first, then the not-connected one.
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowNotSelectable()
    {
        ThrowIfUnavailable();
        throw new RespireConnectionException(
            $"Not connected to {ActiveConnectionEndpoint}. Use RespireClient.ConnectAsync to establish a connection before use, " +
            "and check the endpoint, network reachability, TLS settings, and credentials if connection setup fails.")
        { Endpoint = ActiveConnectionEndpoint };
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowNoHealthyConnection()
    {
        ThrowIfUnavailable();
        ThrowIfRecoveryExhausted();
        throw new RespireConnectionException($"No healthy connections to {ActiveConnectionEndpoint}. Check connection state notifications and the reconnect policy.") { Endpoint = ActiveConnectionEndpoint };
    }

    public ValueTask<RespValue> SendAsync<TCommand>(in TCommand command, CancellationToken cancellationToken = default)
        where TCommand : struct, IRespCommand
        => GetConnection().SendAsync(in command, cancellationToken);

    public ValueTask SendFireAndForgetAsync<TCommand>(in TCommand command, CancellationToken cancellationToken = default)
        where TCommand : struct, IRespCommand
        => GetConnection().SendFireAndForgetAsync(in command, cancellationToken);

    /// <summary>
    /// Enables server-side identities for every multiplexed connection. A correction can then
    /// fence a socket that died locally by issuing CLIENT KILL for its Redis client ID: once
    /// that reply arrives, an earlier command on the dead socket either already ran or was
    /// discarded, so a following correction cannot be overtaken by latent bytes.
    /// </summary>
    internal async ValueTask EnsureReliableCorrectionOrderingAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfUnavailable();

        if (_correctionOrderingReady)
        {
            return;
        }

        ThrowIfCorrectionOrderingUnavailable();

        await _correctionIdentityGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            ThrowIfUnavailable();

            if (_correctionOrderingReady)
            {
                return;
            }

            ThrowIfCorrectionOrderingUnavailable();

            await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _trackServerClientIds, 1);

            while (true)
            {
                ThrowIfUnavailable();
                var ready = true;

                for (var slot = 0; slot < _connections.Length; slot++)
                {
                    var connection = Volatile.Read(ref _connections[slot]);

                    if (connection is not { IsConnected: true })
                    {
                        RecordRetiredConnectionIdentity(connection);
                        ScheduleReconnect(slot);
                        ThrowIfRecoveryExhausted(slot);
                        ready = false;
                        continue;
                    }

                    try
                    {
                        await connection.EnsureServerClientIdAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (IsConnectionLoss(ex) && !IsDisposed)
                    {
                        RecordRetiredConnectionIdentity(connection);
                        ScheduleReconnect(slot);
                        ThrowIfRecoveryExhausted(slot);
                        ready = false;
                    }
                    catch (RespireConnectionRetiredException)
                    {
                        // A handoff unpublished this socket before admitting CLIENT ID; its
                        // replacement is examined on the next pass.
                        ready = false;
                    }
                }

                if (ready)
                {
                    var connection = GetConnection();

                    try
                    {
                        await ValidateClientKillPermissionAsync(connection, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (IsConnectionLoss(ex) && !IsDisposed)
                    {
                        RecordRetiredConnectionIdentity(connection);
                        var slot = FindSlot(connection);

                        if (slot >= 0)
                        {
                            ScheduleReconnect(slot);
                            ThrowIfRecoveryExhausted(slot);
                        }

                        await Task.Delay(25, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                    catch (RespireConnectionRetiredException)
                    {
                        await Task.Delay(25, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    _correctionOrderingReady = true;
                    return;
                }

                await Task.Delay(25, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (RespireServerException ex) when (IsDefinitiveCorrectionOrderingFailure(ex))
        {
            Volatile.Write(ref _trackServerClientIds, 0);
            Volatile.Write(ref _correctionOrderingFailure, ex);
            throw;
        }
        finally
        {
            if (!_correctionOrderingReady)
            {
                // A failed bootstrap must not make reconnect publication depend on a CLIENT ID
                // permission the client may not have.
                Volatile.Write(ref _trackServerClientIds, 0);
            }

            _correctionIdentityGate.Release();
        }
    }

    internal static bool IsDefinitiveCorrectionOrderingFailure(RespireServerException exception)
        => exception.Code == RespireErrorCodes.NoPerm
            || ServerErrorReply.IsUnknownCommand(exception.Message)
            || (exception.Code == RespireErrorCodes.Err
                && exception.Message.Contains("wrong number of arguments", StringComparison.OrdinalIgnoreCase));

    private void ThrowIfCorrectionOrderingUnavailable()
    {
        if (Volatile.Read(ref _correctionOrderingFailure) is { } failure)
        {
            // Each caller gets its own stack; the cached rejection is never rethrown.
            throw new RespireServerException(failure.Message, failure.CommandName)
            { Endpoint = failure.Endpoint, IsCommandNotSubmitted = failure.IsCommandNotSubmitted };
        }
    }

    internal static async ValueTask ValidateClientKillPermissionAsync(
        RespireConnection connection,
        CancellationToken cancellationToken)
    {
        // Target this connection's valid ID but explicitly exclude the caller. Redis performs
        // CLIENT KILL ACL validation, then returns 0 without disconnecting anything. Identity
        // setup is bounded by its callers' own timeout tokens, not the per-command deadline.
        var reply = await connection.SendAsync(
                new ClientKillIdCommand(connection.ServerClientId, skipMe: true), cancellationToken,
                armCommandDeadline: false, pinToConnection: true) // Probes this connection's own ID.
            .ConfigureAwait(false);

        if (reply.IsError)
        {
            var error = new RespireServerException(reply.GetErrorMessage(), "CLIENT KILL") { Endpoint = new(connection.Host, connection.Port) };
            reply.Dispose();
            throw error;
        }

        reply.Dispose();
    }

    /// <summary>
    /// Sends a command on every connection and awaits all replies. Each
    /// connection is FIFO, so the copy sharing a connection with any earlier still-buffered
    /// command is guaranteed to execute after it — the ordering primitive a corrective command
    /// needs when the connection that carried the original is unknowable (round-robin). The
    /// command must therefore be idempotent and safe to run out of order on the other
    /// connections. A locally dead connection is first killed by its Redis client ID; that
    /// server-side barrier proves its flushed commands cannot execute after the correction.
    /// When <paramref name="sendAsking"/> is true, each copy is atomically prefixed with ASKING.
    /// A slot dying during the broadcast is fenced and the broadcast retried.
    /// </summary>
    internal async ValueTask SendToAllConnectionsAsync<TCommand>(
        TCommand command,
        bool sendAsking = false,
        CancellationToken cancellationToken = default,
        RespireTelemetry.ErrorObservation observation = default)
        where TCommand : struct, IRespCommand
    {
        ThrowIfUnavailable();

        if (!IsInitialized)
        {
            // Never connected: nothing can be buffered anywhere, so there is nothing to order
            // against and nothing to correct.
            return;
        }

        await EnsureReliableCorrectionOrderingAsync(cancellationToken).ConfigureAwait(false);

        while (true)
        {
            ThrowIfUnavailable();
            await FenceRetiredConnectionsAsync(cancellationToken).ConfigureAwait(false);

            var sends = new List<(RespireConnection Connection, ValueTask<RespValue> Send)>(_connections.Length);
            var retiredBeforeAdmission = false;

            for (var slot = 0; slot < _connections.Length; slot++)
            {
                var connection = Volatile.Read(ref _connections[slot]);

                if (connection is not { IsConnected: true })
                {
                    RecordRetiredConnectionIdentity(connection);
                    ScheduleReconnect(slot);
                    continue;
                }

                try
                {
                    // Corrections, once owed, must not be abandonable: no command deadline. Each
                    // copy orders against its own socket's FIFO, so it is pinned there: moving it
                    // to another socket would void that barrier.
                    var send = sendAsking
                        ? Respire.Internal.ClusterRouter.SendAskingUncheckedAsync(
                            connection, in command, cancellationToken, armCommandDeadline: false, pinToConnection: true)
                        : connection.SendAsync(in command, cancellationToken, armCommandDeadline: false, pinToConnection: true);
                    sends.Add((connection, send));
                }
                catch (Exception ex) when (IsConnectionLoss(ex))
                {
                    observation.Handled(ex);
                    RecordRetiredConnectionIdentity(connection);
                    ScheduleReconnect(slot);
                }
                catch (RespireConnectionRetiredException retirement)
                {
                    observation.Handled(retirement);
                    // Never admitted, so nothing to fence; the replacement gets the next pass.
                    retiredBeforeAdmission = true;
                }
            }

            // Each reply is drained by its own task, not awaited in sequence: a slot that never
            // replies must not stop the completed replies of later slots from being consumed
            // and disposed, since a caller that detaches this broadcast would otherwise retain
            // every undrained reply for as long as the stuck slot lives.
            var drains = new Task<Exception?>[sends.Count];

            for (var i = 0; i < sends.Count; i++)
            {
                drains[i] = DrainAsync(sends[i].Connection, sends[i].Send);
            }

            var retry = sends.Count == 0 || retiredBeforeAdmission;
            Exception? fatal = null;

            for (var i = 0; i < drains.Length; i++)
            {
                if (await drains[i].ConfigureAwait(false) is { } ex)
                {
                    if (IsConnectionLoss(ex) || ex is RespireConnectionRetiredException)
                    {
                        observation.Handled(ex);
                        retry = true;
                    }
                    else
                    {
                        fatal ??= ex;
                    }
                }
            }

            if (!retry && _retiredServerClientIds.IsEmpty)
            {
                if (fatal is not null)
                {
                    ExceptionDispatchInfo.Capture(fatal).Throw();
                }

                return;
            }

            // Any failed copy may have left bytes executable on Redis. CLIENT KILL is the
            // ordering barrier. Establish it before surfacing an unrelated fatal reply; the
            // dead slot may be the one that carried the original command.
            await FenceRetiredConnectionsAsync(cancellationToken).ConfigureAwait(false);

            if (fatal is not null)
            {
                ExceptionDispatchInfo.Capture(fatal).Throw();
            }
            // A cleanly closed slot may owe no fence. Wait for recovery rather than spinning
            // synchronously through empty broadcasts while a configured delay is pending.
            if (sends.Count == 0)
            {
                await GetHealthyConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        async Task<Exception?> DrainAsync(RespireConnection connection, ValueTask<RespValue> send)
        {
            try
            {
                var reply = await send.ConfigureAwait(false);

                try
                {
                    return reply.IsError
                        ? new RespireServerException(reply.GetErrorMessage()) { Endpoint = new(connection.Host, connection.Port) }
                        : null;
                }
                finally
                {
                    reply.Dispose();
                }
            }
            catch (Exception ex)
            {
                if (IsConnectionLoss(ex))
                {
                    // Publish the dead ID as soon as this individual reply faults. Aggregation
                    // may still be waiting on another slot, but a caller abandoning that wait
                    // must already be able to fence every failure observed so far.
                    RecordRetiredConnectionIdentity(connection);
                }

                return ex;
            }
        }
    }

    // TlsHost is the name used for TLS authentication; address mapping and MOVING can
    // make it differ from the configured host. The fence must validate the same identity.
    // CredentialContext keeps the logical endpoint so the fence authenticates as the original did.
    private readonly record struct RetiredClientIdentity(long ClientId, string Host, int Port, string TlsHost,
        RespireCredentialContext CredentialContext)
    {
        internal static RetiredClientIdentity From(RespireConnection connection)
            => new(connection.ServerClientId, connection.PeerKey.Host,
                connection.PeerKey.Port, connection.TlsHost, connection.CredentialContext);
    }

    internal bool HasCurrentPeer(string host, int port)
    {
        if (IsRetired)
        {
            return false;
        }

        foreach (var connection in _connections)
        {
            if (connection is { IsAcceptingCommands: true }
                && connection.PeerKey.Host == host
                && connection.PeerKey.Port == port)
            {
                return true;
            }
        }

        return false;
    }

    // Reusing a whole Sentinel generation needs proof for every command slot. A single
    // matching socket can coexist with an old DNS peer while slots recover independently.
    internal bool AllCurrentPeersMatch(string host, int port)
        => GetConfirmedCurrentPeer() is { } peer && peer.Host == host && peer.Port == port;

    // A snapshot is proof for the whole generation only when every command slot is
    // accepting commands and names the same physical peer at observation time.
    internal RespireEndpoint? GetConfirmedCurrentPeer()
        => CaptureCurrentPeers(null);

    internal (ImmutableArray<RespireEndpoint> Peers, RespireEndpoint? ConfirmedPeer) CaptureSentinelPeers()
    {
        var peers = ImmutableArray.CreateBuilder<RespireEndpoint>(_connections.Length);
        var confirmed = CaptureCurrentPeers(peers);
        return IsRetired ? ([], null) : (peers.ToImmutable(), confirmed);
    }

    private RespireEndpoint? CaptureCurrentPeers(ImmutableArray<RespireEndpoint>.Builder? peers)
    {
        var allReady = IsConnected;
        RespireEndpoint? confirmed = null;

        for (var slot = 0; slot < _connections.Length; slot++)
        {
            var connection = Volatile.Read(ref _connections[slot]);

            if (connection is not { IsAcceptingCommands: true })
            {
                allReady = false;
                continue;
            }

            var peer = new RespireEndpoint(connection.PeerKey.Host,
                connection.PeerKey.Port);
            peers?.Add(peer);

            if (confirmed is { } previous && (previous.Host != peer.Host || previous.Port != peer.Port))
            {
                allReady = false;
            }

            confirmed = peer;
        }

        return allReady && !IsRetired ? confirmed : null;
    }

    // Only these fence-entry guards produce this signal. Generic disposal failures from
    // connection cleanup must remain failures even if node disposal starts afterwards.
    internal sealed class CorrectionFenceDisposedException()
        : ObjectDisposedException(typeof(RespireConnectionMultiplexer).FullName)
    {
    }

    /// <summary>Retries <c>CLIENT KILL</c> for retained failed-socket IDs after a failed retirement fence.</summary>
    /// <remarks>Success clears the obligations; the original retirement task keeps its failure.</remarks>
    internal async ValueTask FenceRetiredConnectionsAsync(CancellationToken cancellationToken = default)
    {
        if (IsDisposed)
        {
            throw new CorrectionFenceDisposedException();
        }

        await _retiredFenceGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (IsDisposed)
            {
                throw new CorrectionFenceDisposedException();
            }

            foreach (var connection in _connections)
            {
                if (connection is not { IsConnected: true })
                {
                    RecordRetiredConnectionIdentity(connection);
                }
            }

            foreach (var identity in _retiredServerClientIds.Keys)
            {
                // Client IDs belong to a physical server, not a hostname. DNS can change
                // while this generation drains, and the new server can reuse the same ID.
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _abortCancellation.Token);
                lifetime.CancelAfter(_options.ConnectTimeout);
                var options = _options with
                {
                    // The lifetime above bounds the entire fence. A second connect timer
                    // could fire first and escape classification as a CLIENT KILL timeout.
                    ConnectTimeout = Timeout.InfiniteTimeSpan,
                    Generation = null,
                    EnableClientTracking = false,
                    PushHandler = null,
                    SubscriptionConfirmationHandler = null,
                    MaintenanceNotifications = RespireMaintenanceNotificationMode.Disabled,
                };
                options = options.PinToPeer(identity.TlsHost, identity.CredentialContext);

                try
                {
                    await using var control = await RespireConnection.ConnectAsync(identity.Host, identity.Port,
                        options, _logger, lifetime.Token).ConfigureAwait(false);
                    using var reply = await control.SendAsync(new ClientKillIdCommand(identity.ClientId), lifetime.Token,
                        armCommandDeadline: false).ConfigureAwait(false);

                    if (reply.IsError)
                    {
                        throw new RespireServerException(reply.GetErrorMessage(), "CLIENT KILL") { Endpoint = new(control.Host, control.Port) };
                    }
                }
                catch (OperationCanceledException error) when (lifetime.IsCancellationRequested
                    && !cancellationToken.IsCancellationRequested && !_abortCancellation.IsCancellationRequested)
                {
                    throw new RespireTimeoutException("CLIENT KILL", _options.ConnectTimeout, error) { Endpoint = new(identity.Host, identity.Port) };
                }

                _retiredServerClientIds.TryRemove(identity, out _);
            }
        }
        finally
        {
            _retiredFenceGate.Release();
        }
    }

    internal async ValueTask RetireConnectionAsync(RespireConnection original)
    {
        await original.DisposeAsync().ConfigureAwait(false);
        var slot = FindSlot(original);

        if (slot >= 0)
        {
            ScheduleReconnect(slot);
        }
    }

    /// <summary>
    /// Stops selecting a socket whose server redirected a command back to this endpoint. A proxy
    /// can do this before it closes the socket. Accepted commands drain before the socket closes,
    /// and the next selection of its slot schedules a replacement.
    /// </summary>
    /// <returns>False when the connection is not one of this multiplexer's sockets.</returns>
    internal bool RetireSelfRedirectedConnection(RespireConnection connection)
    {
        if (FindSlot(connection) < 0)
        {
            return false;
        }

        CleanupTasks.ObserveFault(connection.RetireAsync());
        return true;
    }

    internal async ValueTask RetireConnectionAsync(long serverClientId)
    {
        for (var slot = 0; slot < _connections.Length; slot++)
        {
            var connection = Volatile.Read(ref _connections[slot]);

            if (connection?.ServerClientId != serverClientId)
            {
                continue;
            }

            await connection.DisposeAsync().ConfigureAwait(false);

            if (ReferenceEquals(connection, Volatile.Read(ref _connections[slot])))
            {
                ScheduleReconnect(slot);
            }

            return;
        }
    }

    internal async ValueTask<RespireConnection> GetHealthyConnectionAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                return GetConnection();
            }
            catch (RespireConnectionException error) when (error is not RespireReconnectLimitException)
            {
                ThrowIfUnavailable();
                await Task.Delay(25, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private void RecordRetiredConnectionIdentity(RespireConnection? connection)
    {
        // An identity already obtained remains an obligation even if interrupted bootstrap
        // clears the flag that requests identities on future replacement connections.
        if (connection is { ServerClientId: > 0, DrainedSuccessfully: false })
        {
            _retiredServerClientIds.TryAdd(RetiredClientIdentity.From(connection), 0);
        }
    }

    private static bool IsConnectionLoss(Exception exception)
        => exception is RespireConnectionException or ObjectDisposedException;

    private int FindSlot(RespireConnection connection)
    {
        for (var slot = 0; slot < _connections.Length; slot++)
        {
            if (ReferenceEquals(connection, Volatile.Read(ref _connections[slot])))
            {
                return slot;
            }
        }

        return -1;
    }

    /// <summary>Runs a MULTI/EXEC block on one connection; see <see cref="RespireConnection.SendTransactionAsync"/>.</summary>
    public ValueTask<RespValue> SendTransactionAsync(
        ReadOnlyMemory<byte> serializedCommands, int commandCount, CancellationToken cancellationToken = default)
        => GetConnection().SendTransactionAsync(serializedCommands, commandCount, cancellationToken);

    internal void ScheduleReconnect(int slot)
    {
        if (_options.Generation?.IsRetired == true)
        {
            return;
        }

        var connection = Volatile.Read(ref _connections[slot]);
        // A stale request can arrive after a healthy replacement publishes. Do not record
        // that socket as a correction fence. A draining socket must also finish first.
        if (connection is { IsConnected: true })
        {
            return;
        }

        var error = connection?.CloseError;
        RecordRetiredConnectionIdentity(connection);
        ForgetMovingSequences(connectedOnly: true);
        bool publish;
        var attempt = 0;
        var delay = TimeSpan.Zero;

        lock (_lifecycleGate)
        {
            // A competing caller may already have published a healthy replacement since our snapshot.
            // Keep it for both legacy and configured recovery; a stale notification must not replace it.
            if (!IsOperational || _connections[slot] is { IsAcceptingCommands: true }
                || (_options.ReconnectPolicy?.IsExhausted(_reconnectAttempts![slot]) ?? false)
                || Interlocked.CompareExchange(ref _reconnecting[slot], 1, 0) != 0)
            {
                return;
            }

            if (_options.ReconnectPolicy is { } policy)
            {
                attempt = _reconnectAttempts![slot] = (int)Math.Min((long)_reconnectAttempts[slot] + 1, int.MaxValue);
                delay = policy.GetDelay(attempt);
            }

            _activeReconnects++;
            publish = QueueLifecycleNotificationUnderLock(new StateNotification(slot, RespireConnectionState.Reconnecting, error,
                attempt, attempt == 0 ? null : delay));
        }

        _ = ReconnectAsync(slot, attempt, delay);
        // A handler can synchronously retire/dispose and wait for this reserved work.
        if (publish)
        {
            DrainStateNotifications();
        }
    }

    private async Task ReconnectAsync(int slot, int attempt, TimeSpan delay)
    {
        RespireConnection? replacement = null;
        var reconnectGuardReleased = false;
        var publish = false;
        // A MOVING handoff can replace the active endpoint while this attempt runs. Handled
        // errors name the endpoint this attempt dialled, not the configured or a newer one.
        var endpoint = Volatile.Read(ref _activeEndpoint);

        try
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, _stopConnecting.Token).ConfigureAwait(false);
            }

            endpoint = Volatile.Read(ref _activeEndpoint);
            // Initial replica setup can observe discarded candidates. Reconnect owns
            // its failed attempts and must not inherit that establishment observer.
            var reconnectOptions = _options with { ObserveEstablishmentErrors = false };
            replacement = await RespireConnection.ConnectAsync(endpoint.Host, endpoint.Port, reconnectOptions, _logger, _stopConnecting.Token)
                .ConfigureAwait(false);

            if (Volatile.Read(ref _trackServerClientIds) != 0)
            {
                await replacement.EnsureServerClientIdAsync(_stopConnecting.Token).ConfigureAwait(false);
            }

            RespireConnection? old;
            RespireConnection publishedReplacement;

            lock (_lifecycleGate)
            {
                ThrowIfUnavailable();

                if (!ReferenceEquals(endpoint, Volatile.Read(ref _activeEndpoint)))
                {
                    throw new RespireConnectionException("Connection endpoint changed during reconnect.") { Endpoint = new(endpoint.Host, endpoint.Port) };
                }

                ForgetMovingSequences(connectedOnly: true);

                lock (_moving.Gate)
                {
                    var generation = Interlocked.Increment(ref _movingPublicationGenerations[slot]);
                    replacement.MultiplexerSlot = slot;
                    replacement.MovingPublicationGeneration = generation;
                    replacement.Multiplexer = this;
                    old = Interlocked.Exchange(ref _connections[slot], replacement);
                    publishedReplacement = replacement;
                    replacement = null;

                    if (_reconnectAttempts is not null)
                    {
                        _reconnectAttempts[slot] = 0;
                    }

                    if (_reconnectErrors is not null)
                    {
                        _reconnectErrors[slot] = null;
                    }
                }
            }

            ObservePublishedConnection(slot, publishedReplacement);
            RecordRetiredConnectionIdentity(old);
            _logger?.DeadConnectionReplaced(slot, Host, Port);

            if (old is not null)
            {
                await old.DisposeAsync().ConfigureAwait(false);
            }

            lock (_lifecycleGate)
            {
                publish = IsOperational
                    && QueueLifecycleNotificationUnderLock(new StateNotification(slot, RespireConnectionState.Connected, null, attempt));
            }
        }
        catch (Exception ex)
        {
            if (replacement is not null)
            {
                try
                {
                    await replacement.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception disposeException)
                {
                    _logger?.RejectedReplacementDisposalFailed(Host, Port, disposeException);
                }
            }

            if (IsOperational)
            {
                RespireTelemetry.RecordError(ex, internallyHandled: true, attempt, new(endpoint.Host, endpoint.Port));

                lock (_lifecycleGate)
                {
                    if (IsOperational && _connections[slot] is { IsAcceptingCommands: true })
                    {
                        // Not a recovery failure: while this reconnect was failing (for example
                        // against an endpoint a MOVING handoff has just left), the handoff
                        // published a healthy socket into this slot. Report the slot as
                        // connected and reset its attempts instead of scheduling a retry.
                        _logger?.ReconnectKeptHealthyConnection(slot, ex);

                        if (_reconnectAttempts is not null)
                        {
                            _reconnectAttempts[slot] = 0;
                        }

                        if (_reconnectErrors is not null)
                        {
                            _reconnectErrors[slot] = null;
                        }

                        publish = QueueLifecycleNotificationUnderLock(
                            new StateNotification(slot, RespireConnectionState.Connected, null));
                        Volatile.Write(ref _reconnecting[slot], 0);
                        reconnectGuardReleased = true;
                    }
                    else if (IsOperational)
                    {
                        var exhausted = _options.ReconnectPolicy?.IsExhausted(attempt) == true;

                        if (exhausted)
                        {
                            _logger?.ReconnectExhausted(Host, Port, attempt, ex);
                        }
                        else if (_options.ReconnectPolicy is not null)
                        {
                            _logger?.ReconnectBackoffDeferred(Host, Port, ex);
                        }
                        else
                        {
                            _logger?.ReconnectDeferred(Host, Port, ex);
                        }

                        if (_reconnectErrors is not null)
                        {
                            _reconnectErrors[slot] = new RespireConnectionException("Connection replacement failed.", ex)
                            { Endpoint = new(endpoint.Host, endpoint.Port) };
                        }

                        publish = EnqueueReconnectFailure(slot, ex, attempt, exhausted);
                        reconnectGuardReleased = true;
                    }
                }
            }
        }
        finally
        {
            if (!reconnectGuardReleased)
            {
                Volatile.Write(ref _reconnecting[slot], 0);
            }

            lock (_lifecycleGate)
            {
                if (--_activeReconnects == 0)
                {
                    _reconnectsDrained?.TrySetResult();
                }
            }

            SignalBacklogConnectionChanged();
        }
        // Completion handlers must not wait for the reconnect that is invoking them.
        if (publish)
        {
            DrainStateNotifications();
        }
    }

    /// <summary>
    /// Wires a newly published socket's failure and MOVING callbacks. Each socket is published
    /// once, so handlers never stack; they die with the socket, and the eligibility checks in
    /// <see cref="QueueMovingHandoffUnderLock"/> ignore callbacks from sockets no longer current.
    /// </summary>
    private void ObservePublishedConnection(int slot, RespireConnection connection)
    {
        ScheduleConnectionLifetime(slot, connection);
        SignalBacklogConnectionChanged();
        connection.ReplayUnpublishedMigrations();
        connection.MovingNotification += announcement => QueueMovingHandoff(slot, connection, announcement);
        // Replay a MOVING parsed before this handler existed (for example during the handshake).
        // The handler is attached first, so a MOVING parsed between these two lines is delivered
        // twice; the per-connection LastQueuedMovingSequence check drops the second copy.
        if (connection.LastMovingAnnouncement is { } announcement)
        {
            QueueMovingHandoff(slot, connection, announcement.PublicationGeneration >= 0
                ? announcement
                : announcement with
                {
                    // Parsed before publication: it is current as of this publication, but keeps
                    // its receipt time so the advertised grace period is not restarted.
                    PublicationGeneration = connection.MovingPublicationGeneration,
                    HandoffEpoch = _moving.HandoffEpoch,
                });
        }

        if (_options.EnableClientTracking)
        {
            connection.PendingCommandsFailing += () => HandleConnectionFailure(slot, connection);

            if (!connection.IsConnected)
            {
                HandleConnectionFailure(slot, connection);
            }
        }
    }

    private void HandleConnectionFailure(int slot, RespireConnection connection)
    {
        if (IsOperational
            && ReferenceEquals(connection, Volatile.Read(ref _connections[slot])))
        {
            ScheduleReconnect(slot);
        }
    }

    internal void NotifyStateChanged(RespireConnectionState state, Exception? error = null)
        => EnqueueStateNotification(new StateNotification(null, state, error));

    private void NotifyStateChanged(
        int slot,
        RespireConnectionState state,
        Exception? error = null)
        => EnqueueStateNotification(new StateNotification(slot, state, error));

    private bool QueueLifecycleNotificationUnderLock(StateNotification notification)
    {
        lock (_stateNotificationGate)
        {
            return EnqueueStateNotificationUnderLock(notification);
        }
    }

    private void EnqueueStateNotification(StateNotification notification)
    {
        bool publish;

        lock (_stateNotificationGate)
        {
            publish = EnqueueStateNotificationUnderLock(notification);
        }

        if (publish)
        {
            DrainStateNotifications();
        }
    }

    private bool EnqueueReconnectFailure(int slot, Exception error, int attempt, bool exhausted)
    {
        lock (_stateNotificationGate)
        {
            var publish = EnqueueStateNotificationUnderLock(
                new StateNotification(slot, RespireConnectionState.Disconnected, error, attempt,
                    Exhausted: exhausted));

            // The failure is ordered before the guard opens. Concurrent or synchronous retries
            // can now enqueue Reconnecting, but only behind this Disconnected notification.
            Volatile.Write(ref _reconnecting[slot], 0);
            return publish;
        }
    }

    private bool EnqueueStateNotificationUnderLock(StateNotification notification)
    {
        _stateNotifications.Enqueue(notification);

        if (_publishingStateNotifications)
        {
            return false;
        }

        _publishingStateNotifications = true;
        return true;
    }

    private void DrainStateNotifications()
    {
        while (true)
        {
            StateNotification notification;

            lock (_stateNotificationGate)
            {
                if (_stateNotifications.Count == 0)
                {
                    _publishingStateNotifications = false;
                    return;
                }

                notification = _stateNotifications.Dequeue();
            }

            PublishStateNotification(notification);
        }
    }

    private void PublishStateNotification(StateNotification notification)
    {
        var change = new RespireConnectionStateChange(
            new RespireEndpoint(Host, Port), notification.State, notification.Error)
        {
            ReconnectSource = RespireReconnectSource.Command,
            SourceState = notification.State,
            ReconnectAttempt = notification.Attempt,
            ConnectionSlot = notification.Slot,
            NextReconnectDelay = notification.Delay,
            ReconnectExhausted = notification.Exhausted,
        };

        try
        {
            StateChanged?.Invoke(change);
        }
        catch (Exception ex)
        {
            _logger?.ConnectionStateObserverFailed(ex);
        }

        if (notification.Slot is { } slot)
        {
            try
            {
                SlotStateChanged?.Invoke(slot, change);
            }
            catch (Exception ex)
            {
                _logger?.ConnectionSlotObserverFailed(ex);
            }
        }

        if (notification.Exhausted)
        {
            try
            {
                RespireTelemetry.RecordReconnectExhaustion(Host, Port);
            }
            catch (Exception ex) { _logger?.ReconnectMetricObserverFailed(ex); }
        }

        if (notification.Delay is { } delay)
        {
            try
            {
                RespireTelemetry.RecordReconnectAttempt(Host, Port, notification.Attempt, delay);
            }
            catch (Exception ex) { _logger?.ReconnectMetricObserverFailed(ex); }
        }
    }

    private readonly record struct StateNotification(
        int? Slot,
        RespireConnectionState State,
        Exception? Error,
        int Attempt = 0,
        TimeSpan? Delay = null,
        bool Exhausted = false);

    internal void ThrowIfRecoveryExhausted(int? requiredSlot = null)
    {
        if (_options.ReconnectPolicy is not { MaxAttempts: not null } policy)
        {
            return;
        }

        Exception? failure = null;
        RespireEndpoint? endpoint = null;
        var multipleEndpoints = false;

        lock (_lifecycleGate)
        {
            var first = requiredSlot ?? 0;
            var end = requiredSlot is { } requested ? requested + 1 : _connections.Length;

            for (var slot = first; slot < end; slot++)
            {
                if (!policy.IsExhausted(_reconnectAttempts![slot]) || Volatile.Read(ref _reconnecting[slot]) != 0
                    || _connections[slot] is { IsAcceptingCommands: true })
                {
                    return;
                }
            }

            for (var slot = first; slot < end; slot++)
            {
                var cause = _reconnectErrors![slot] ?? _connections[slot]?.CloseError;
                failure = ConnectionFailures.Combine(failure, cause);
                var failedEndpoint = (cause as RespireException)?.Endpoint ?? ActiveConnectionEndpoint;

                if (endpoint is { } previous && previous != failedEndpoint)
                {
                    multipleEndpoints = true;
                }

                endpoint = failedEndpoint;
            }
        }

        var scope = requiredSlot is { } exhaustedSlot ? $"required slot {exhaustedSlot}" : "all slots";
        var message = $"Reconnect policy exhausted for {Host}:{Port} ({scope}) after {policy.MaxAttempts} attempts per connection slot. Recreate the client to start a new recovery episode.";
        throw failure is null
            ? new RespireReconnectLimitException(message) { Endpoint = multipleEndpoints ? null : endpoint, HasAmbiguousEndpoint = multipleEndpoints }
            : new RespireReconnectLimitException(message, failure) { Endpoint = multipleEndpoints ? null : endpoint, HasAmbiguousEndpoint = multipleEndpoints };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        if (IsRetired)
        {
            throw new RespireConnectionRetiredException(Host, Port);
        }
    }

    /// <summary>Stops selection and reconnects, drains accepted work, and fences failed sockets.</summary>
    /// <remarks>
    /// <para>Stops connection selection and background reconnects, cancels pending handshakes, and
    /// prevents initialization or reconnect publication afterwards. Existing transports retire
    /// immediately (see <see cref="RespireConnection.RetireAsync"/>); unpublished connection cleanup
    /// is awaited, then their drain tasks. Lifecycle notifications queue in transition order and are
    /// delivered outside lifecycle locks. The retirement <c>Disconnected</c> notification means only
    /// that work is no longer accepted; await the returned task to observe drain completion.</para>
    /// <para>Successful drains need no kill. Failed transports with a known Redis client ID, including
    /// IDs from an interrupted correction bootstrap, keep a <c>CLIENT KILL</c> obligation. Fences go
    /// through an unpooled control connection using the captured network peer address and the original
    /// TLS name and authentication settings; it is never published as a replacement and never enables
    /// client tracking.</para>
    /// <para>A failed fence faults retirement and retains the unresolved IDs. Owners must retain this
    /// generation while <see cref="HasPendingCorrectionFences"/> is true and retry
    /// <see cref="FenceRetiredConnectionsAsync"/> before dropping correction ownership. A faulted
    /// retirement task is never proof that pending server commands are harmless. Failures before drain
    /// and identity collection complete fault retirement even if no fence IDs remain.</para>
    /// </remarks>
    internal Task RetireAsync()
    {
        TaskCompletionSource completion;
        bool publish = false;
        bool start;

        lock (_lifecycleGate)
        {
            start = _retirementCompletion is null;
            completion = _retirementCompletion ??= new(TaskCreationOptions.RunContinuationsAsynchronously);

            if (start)
            {
                lock (_maintenanceHandlersGate)
                {
                    Interlocked.Or(ref _lifecycleState, RetiredState);
                }

                publish = QueueLifecycleNotificationUnderLock(new StateNotification(null, RespireConnectionState.Disconnected, null));
            }
        }
        // Admission is closed under the publication gate before taking the drain snapshot.
        // Repeat the caller-side handoff even when another caller already started shutdown.
        ReleaseShutdownCompletionRunners();

        if (!start)
        {
            return completion.Task;
        }

#pragma warning disable CA1849 // Settle connect callbacks before starting retirement and publishing its synchronous notification.
        _stopConnecting.Cancel();
#pragma warning restore CA1849
        _ = RetireCoreAsync(completion);

        if (publish)
        {
            DrainStateNotifications();
        }

        return completion.Task;
    }

    /// <summary>Retires gracefully unless the owner explicitly cancels, then completes abortive cleanup.</summary>
    /// <remarks>Pass a token carrying the owner's grace deadline. Cancellation calls
    /// <see cref="DisposeAsync"/>, awaits cleanup, and throws <see cref="OperationCanceledException"/>.
    /// The parameterless overload stays graceful-only. Cancellation does not prove drain or correction
    /// ordering: pending fence IDs remain observable and must be reconciled by their owner, and the
    /// disposed multiplexer cannot retry a fence later.</remarks>
    internal async Task RetireAsync(CancellationToken abortOnCancellation)
    {
        var retirement = RetireAsync();

        try
        {
            await retirement.WaitAsync(abortOnCancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (abortOnCancellation.IsCancellationRequested)
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task WaitForCorrectionIdentityAsync()
    {
        // A dequeued CLIENT ID can still be awaiting its continuation. No new bootstrap can
        // enter after retirement; wait for the existing owner to publish before collecting IDs.
        await _correctionIdentityGate.WaitAsync().ConfigureAwait(false);
        _correctionIdentityGate.Release();
    }

    private async Task WaitForPublicationAsync()
    {
        await _connectGate.WaitAsync().ConfigureAwait(false);
        _connectGate.Release();
        Task reconnects;

        lock (_lifecycleGate)
        {
            reconnects = _activeReconnects == 0 ? Task.CompletedTask
                : (_reconnectsDrained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        await reconnects.ConfigureAwait(false);
        Task? moving;

        lock (_moving.Gate)
        {
            moving = _moving.WorkerCompletion;
        }

        if (moving is not null)
        {
            await moving.ConfigureAwait(false);
        }
        // The worker has stopped, so no further drain can start after this snapshot.
        await WaitForMovingDrainsAsync().ConfigureAwait(false);
    }

    private async Task RetireCoreAsync(TaskCompletionSource completion)
    {
        List<Exception>? errors = null;

        try
        {
            // Publication is closed. Fence selections captured before retirement before any
            // old lifetime drain or worker join can suspend shutdown.
            var connections = _connections.OfType<RespireConnection>().ToArray();

            foreach (var connection in connections)
            {
                connection.StopAcceptingCommands();
            }

            try
            {
                await DrainLifetimeConnectionsBeforeRetirementAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                // Old-socket cleanup must not strand current sockets or their workers.
                (errors ??= []).Add(error);
            }

            await WaitForPublicationAsync().ConfigureAwait(false);
            // The PING replies fence already-sent RESP3 maintenance pushes behind the receive
            // loop before the connection retirement drain closes sockets with empty command rings.
            await CleanupTasks.WhenAllAsync(connections.Select(DrainMaintenanceNotificationsBeforeRetirementAsync))
                .ConfigureAwait(false);

            lock (_maintenanceHandlersGate)
            {
                CloseMaintenanceHandlerEpoch(ClusterSlotMutationClock.Next());
            }

            await CleanupTasks.WhenAllAsync(connections.Select(connection => connection.RetireAsync())).ConfigureAwait(false);
            await WaitForCorrectionIdentityAsync().ConfigureAwait(false);

            foreach (var connection in _connections)
            {
                RecordRetiredConnectionIdentity(connection);
            }

            Volatile.Write(ref _retirementDrained, true);
            // Identity collection has finished. No fence entry is needed without obligations;
            // disposal can otherwise race its guard even though retirement is already safe.
            if (HasPendingCorrectionFences)
            {
                try
                {
                    await FenceRetiredConnectionsAsync(_abortCancellation.Token).ConfigureAwait(false);
                }
                catch (CorrectionFenceDisposedException error) when (IsDisposed)
                {
                    throw new OperationCanceledException(
                        "Disposal prevented retirement from fencing failed Redis connections.", error, _abortCancellation.Token);
                }
            }
        }
        catch (Exception ex)
        {
            (errors ??= []).Add(ex);
        }

        try
        {
            CleanupTasks.Rethrow(errors);
            completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
    }

    private async Task DrainMaintenanceNotificationsBeforeRetirementAsync(RespireConnection connection)
    {
        using var deadline = new CancellationTokenSource(_options.ConnectTimeout, _options.MaintenanceDrainTimeProvider);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_abortCancellation.Token, deadline.Token);

        try
        {
            await connection.DrainPendingMaintenanceNotificationsAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // The barrier may time out behind accepted commands. Let callers finish through
            // CommandTimeout or maintenance relaxation; use the explicit fallback when disabled.
            // Then abort the connection to release the unanswered barrier.
            var commandDrainTimeout = _options.CommandTimeout ?? _options.RetirementDrainFallbackTimeout;

            if (_options.MaintenanceNotifications != RespireMaintenanceNotificationMode.Disabled
                && _options.MaintenanceRelaxedTimeout > commandDrainTimeout)
            {
                commandDrainTimeout = _options.MaintenanceRelaxedTimeout;
            }

            using var drainTimeout = CommandTimeoutCancellation.CreateForTimeout(_abortCancellation.Token, commandDrainTimeout);

            try
            {
                await connection.WaitForOtherCommandsToCompleteAsync(drainTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (drainTimeout.Token.IsCancellationRequested)
            {
                // Preserve accepted commands through their deadline, including maintenance relaxation.
            }

            // A streamed reply has left the in-flight ring. Preserve it while the reader makes
            // progress, then abort only after its idle grace expires.
            var streamIdleTimeout = _options.RetirementDrainFallbackTimeout;

            if (_options.CommandTimeout is { } streamCommandTimeout && streamCommandTimeout > streamIdleTimeout)
            {
                streamIdleTimeout = streamCommandTimeout;
            }

            if (_options.MaintenanceNotifications != RespireMaintenanceNotificationMode.Disabled
                && _options.MaintenanceRelaxedTimeout > streamIdleTimeout)
            {
                streamIdleTimeout = _options.MaintenanceRelaxedTimeout;
            }

            _ = await connection.WaitForActiveBulkStreamToCompleteAsync(streamIdleTimeout, _abortCancellation.Token)
                .ConfigureAwait(false);

            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception disposeError)
            {
                try
                {
                    _logger?.MaintenanceBarrierAbortFailed(Host, Port, disposeError);
                }
                catch { /* Logging must not stop retirement. */ }
            }

            try
            {
                _logger?.MaintenanceBarrierFailed(Host, Port, error);
            }
            catch { /* Logging must not stop retirement. */ }
        }
    }

    /// <summary>Abortive shutdown; concurrent callers share one cleanup completion.</summary>
    /// <remarks>
    /// <para>Rejects selection, cancels initialization and fencing, closes accepted operations even
    /// if the peer never replies, and waits for owned transport cleanup. Disposal during retirement
    /// escalates it; a cancelled fence stays observable to the retirement caller. It never waits
    /// indefinitely for graceful replies or an unavailable fencing peer.</para>
    /// <para>Disposal that prevents a required fence faults retirement with
    /// <see cref="OperationCanceledException"/>, including when it happens before fencing starts or
    /// retirement is first requested after disposal; unresolved IDs stay visible through
    /// <see cref="HasPendingCorrectionFences"/>. Abortive cleanup is never proof of correction
    /// ordering, and a disposed multiplexer cannot retry fencing, so an owner needing correction
    /// guarantees must complete fencing before disposal or carry the obligation elsewhere.
    /// Retirement after disposal succeeds only when no fence obligations remain.</para>
    /// </remarks>
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        bool publish = false;
        bool start;

        lock (_lifecycleGate)
        {
            start = _disposeCompletion is null;
            completion = _disposeCompletion ??= new(TaskCreationOptions.RunContinuationsAsynchronously);

            if (start)
            {
                lock (_maintenanceHandlersGate)
                {
                    var boundary = ClusterSlotMutationClock.Next();
                    Interlocked.Or(ref _lifecycleState, DisposedState | RetiredState);
                    CloseMaintenanceHandlerEpoch(boundary);
                }

                publish = QueueLifecycleNotificationUnderLock(new StateNotification(null, RespireConnectionState.Disconnected, null));
            }
        }

        ReleaseShutdownCompletionRunners();

        if (!start)
        {
            return new ValueTask(completion.Task);
        }

#pragma warning disable CA1849 // This synchronous admission boundary must finish callbacks before aborting sockets and starting shared disposal.
        _stopConnecting.Cancel();
        _abortCancellation.Cancel();

#pragma warning restore CA1849
        foreach (var connection in _connections)
        {
            if (connection is not null)
            {
                _ = connection.DisposeAsync();
            }
        }

        _ = DisposeCoreAsync(completion);

        if (publish)
        {
            DrainStateNotifications();
        }

        return new ValueTask(completion.Task);
    }

    private async Task DisposeCoreAsync(TaskCompletionSource completion)
    {
        try
        {
            await WaitForPublicationAsync().ConfigureAwait(false);
            await CleanupTasks.WhenAllAsync(_connections.OfType<RespireConnection>().Select(connection => connection.DisposeAsync().AsTask()))
                .ConfigureAwait(false);
            await WaitForCorrectionIdentityAsync().ConfigureAwait(false);

            if (_retirementCompletion is { } retirement)
            {
                // Disposal escalates a drain and cancels control fencing. A failed fence is
                // still visible to the retirement caller, but cannot prevent explicit disposal.
                try
                {
                    await retirement.Task.ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    _logger?.RetirementDisposalFailed(Host, Port, error);
                }
            }
            // A caller may have started an explicit fence retry independently of retirement.
            // Its linked token observes the abort; await its control-connection cleanup too.
            await _retiredFenceGate.WaitAsync().ConfigureAwait(false);
            _retiredFenceGate.Release();
            // Late entrants and retirement actions outside _lifecycleGate may still read or
            // cancel these sources. They have no timers/wait handles; cancellation has removed
            // registrations, so leave the cancelled managed sources for GC rather than race disposal.
            completion.TrySetResult();
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }
}
