using Microsoft.Extensions.Logging;
using Respire.Commands;
using Respire.Networking;
using Respire.Protocol;

namespace Respire.Internal;

/// <summary>
/// Owns a client's dedicated pub/sub connections (created on first subscription) and
/// routes incoming messages to subscription buffers. If the connection dies, reconnects with
/// backoff and resubscribes everything that is still subscribed. Ordered markers report delivery gaps.
/// </summary>
internal sealed partial class SubscriptionHub : IAsyncDisposable
{
    private readonly ClientCore core;
    private readonly TimeProvider _recoveryClock;
    private static readonly TimeSpan DisposeConnectionPollInterval = TimeSpan.FromMilliseconds(10);

    // Bounds internal control commands, such as unsubscribes, even when command timeouts are disabled.
    private TimeSpan ControlTimeout => core.Options.CommandTimeout ?? core.Options.ConnectTimeout;

    // Task.WaitAsync rejects timeouts above the timer limit, which CommandTimeout may exceed.
    private static readonly TimeSpan MaximumWaitSlice = TimeSpan.FromMilliseconds(uint.MaxValue - 1L);

    private readonly ClusterNotificationCoordinator _clusterNotifications = new();
    private readonly Lock _gate;
    private readonly Lock _reconnectStateGate = new();
    private readonly Queue<(RespireConnectionStateChange Change, bool ClusterSharded)> _pendingReconnectStates = [];
    // Receive loops read routes without _gate. Writers hold _gate and replace a route's array instead of
    // mutating it, so a reader always enumerates a complete subscriber set.
    private readonly ByteRouteDictionary<RespireSubscription[]>[] _routes =
        [new(), new(), new()];
    private readonly SemaphoreSlim _controlGate = new(1, 1);
    private readonly SemaphoreSlim _shardedControlGate = new(1, 1);
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private readonly SubscriptionControlQueue<RespireConnection> _subscribes;
    private readonly SubscriptionControlQueue<RespireConnection> _unsubscribes;
    private readonly SubscriptionControlQueue<PrimarySubscriptionConnection> _shardedSubscribes;
    private readonly SubscriptionControlQueue<PrimarySubscriptionConnection> _shardedUnsubscribes;
    private RespireConnection? _connection;
    private long _reconnectGeneration;
    private long _connectionEpoch;

    internal SubscriptionHub(ClientCore core, TimeProvider? timeProvider = null)
    {
        this.core = core;
        _recoveryClock = timeProvider ?? TimeProvider.System;
        _gate = _clusterNotifications.Gate;
        // A command's timeout also runs while it waits for in-flight capacity, so a group never exceeds that limit.
        var maxGroupSize = Math.Clamp(core.Options.MaxInflightCommands, 1, 512);
        _subscribes = new(_controlGate, maxGroupSize, CleanUpSubscribesAsync);
        _unsubscribes = new(_controlGate, maxGroupSize, static _ => Task.CompletedTask);
        _shardedSubscribes = new(_shardedControlGate, maxGroupSize, CleanUpShardedSubscribesAsync);
        _shardedUnsubscribes = new(_shardedControlGate, maxGroupSize, _ => CloseUnusedPrimariesAsync().AsTask());
    }

    private readonly Dictionary<RespireSubscription, Dictionary<RespireChannel, DateTimeOffset>> _interrupted = [];
    private bool _publishingReconnectState;
    private volatile bool _disposed;

    private RespireSubscription CreateSubscription(
        RespireSubscriptionKind kind, RespireChannel[] names, RespireSubscriptionOptions options)
    {
        var (bufferSize, overflow) = ValidateSubscription(names, options);
        // Defensive copy: unsubscription must use the registered, deduplicated targets.
        return new RespireSubscription(
            this, kind, [.. names.Distinct()], bufferSize, overflow, options.MaxPayloadBytes);
    }

    private (int BufferSize, RespireSubscriptionOverflow Overflow) ValidateSubscription(
        RespireChannel[] names, RespireSubscriptionOptions options)
    {
        // Auto is checked against the negotiated protocol when the subscription connection completes its handshake.
        if (core.Options.CredentialProvider is not null && core.Options.Protocol == RespireProtocol.Resp2)
        {
            throw new RespireConfigurationException("Renewable Pub/Sub credentials require RESP3; Redis forbids AUTH while subscribed in RESP2.");
        }

        ArgumentNullException.ThrowIfNull(names);

        if (core.Cluster is not null && names.Any(static name => name.IsNotification)
            && names.Any(static name => !name.IsNotification))
        {
            throw new ArgumentException("Cluster notification subscriptions cannot mix notification descriptors and ordinary channels.", nameof(names));
        }

        if (names.Length == 0)
        {
            throw new ArgumentException("At least one channel is required.", nameof(names));
        }

        return options.Resolve(core.Options);
    }

    /// <summary>
    /// Creates a subscription and activates it before handing it back, so it is already live
    /// server-side when the caller sees it — enumeration only drains the buffer.
    /// </summary>
    public ValueTask<RespireSubscription> SubscribeAsync(
        RespireSubscriptionKind kind,
        RespireChannel[] names,
        RespireSubscriptionOptions options,
        CancellationToken cancellationToken)
    {
        return DispatchResponseSource<RespireSubscription>.Run(
            (Hub: this, Kind: kind, Names: names, Options: options, Token: cancellationToken),
            static (state, observation) => state.Hub.SubscribeAsync(
                state.Kind, state.Names, state.Options, state.Token, observation));
    }

    public ValueTask<RespireSubscription> SubscribeAsync(
        RespireSubscriptionKind kind,
        RespireChannel[] names,
        RespireSubscriptionOptions options,
        CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation)
        => core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, SubscribeOperation(kind), cancellationToken,
                (Hub: this, Kind: kind, Names: names, Options: options, Token: cancellationToken, Observation: observation),
                static s => s.Hub.SubscribeUnhookedAsync(s.Kind, s.Names, s.Options, s.Token, s.Observation),
                static s =>
                {
                    s.Hub.ValidateSubscription(s.Names, s.Options);
                    return SubscribeOperation(s.Kind);
                })
            : SubscribeUnhookedAsync(kind, names, options, cancellationToken, observation);

    internal RespireCommandHook? CommandHook => core.Options.CommandHook;

    internal ValueTask<RespireSubscription> SubscribeUnhookedAsync(
        RespireSubscriptionKind kind,
        RespireChannel[] names,
        RespireSubscriptionOptions options,
        CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation)
    {
        if (core.CommandRetries is not { IsEnabled: true } policy)
        {
            return SubscribeOnceAsync(kind, names, options, cancellationToken, observation);
        }

        return SubscribeWithRetryAsync(policy, kind, names, options, cancellationToken, observation);
    }

    // A failed activation removes its routes and cleans up uncertain channels, so the whole
    // subscription can be repeated. Each control command keeps its own timeout. The caller's token
    // and the hub's lifetime bound every attempt and backoff, so disposal ends a pending backoff.
    private async ValueTask<RespireSubscription> SubscribeWithRetryAsync(
        CommandRetryPolicy policy,
        RespireSubscriptionKind kind,
        RespireChannel[] names,
        RespireSubscriptionOptions options,
        CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCancellation.Token);

        try
        {
            return await LogicalCommandRetry.RunAsync(
                policy,
                SubscribeOperation(kind),
                RespireCommandRetryCategory.Connection,
                commandTimeout: null,
                (Hub: this, Kind: kind, Names: names, Options: options, Observation: observation),
                static (state, attempt) => state.Hub.SubscribeOnceAsync(
                    state.Kind, state.Names, state.Options, attempt.Token, state.Observation),
                observation,
                linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested)
        {
            if (error.CancellationToken == cancellationToken)
            {
                throw;
            }

            throw new OperationCanceledException(error.Message, error, cancellationToken);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested)
        {
            throw new ObjectDisposedException(GetType().FullName);
        }
        catch (Exception error) when (error is not ObjectDisposedException
            && _lifetimeCancellation.IsCancellationRequested
            && !cancellationToken.IsCancellationRequested)
        {
            // Disposal can land while an attempt is in flight. The retry decision then sees the
            // cancelled lifetime and stops, so report the disposal rather than the attempt's failure.
            throw new ObjectDisposedException("The client was disposed while the subscription was being created.", error);
        }
    }

    // One RetryPolicy attempt. Waiting for an active recovery episode does not spend an attempt.
    private async ValueTask<RespireSubscription> SubscribeOnceAsync(
        RespireSubscriptionKind kind,
        RespireChannel[] names,
        RespireSubscriptionOptions options,
        CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation)
    {
        var waitStarted = 0L;

        while (true)
        {
            var subscription = CreateSubscription(kind, names, options);

            try
            {
                if (IsClusterSharded(kind))
                {
                    await ActivateShardedAsync(subscription, cancellationToken, observation).ConfigureAwait(false);
                }
                else
                {
                    await ActivateAsync(subscription, cancellationToken, observation).ConfigureAwait(false);
                }

                return subscription;
            }
            catch (PubSubRecoveryPendingException pending)
            {
                if (waitStarted == 0)
                {
                    waitStarted = TimeProvider.System.GetTimestamp();
                }

                await WaitForRecoveryAsync(pending, waitStarted, cancellationToken).ConfigureAwait(false);
                ObjectDisposedException.ThrowIf(_disposed, this);
            }
        }
    }

    // Recovery owns the connection until its episode ends, so a new subscription waits here, outside the
    // control gate. One wait budget covers back-to-back episodes. The episode's result decides the next
    // activation: a restored connection accepts it, and an exhausted episode rejects it.
    private async ValueTask WaitForRecoveryAsync(
        PubSubRecoveryPendingException pending, long waitStarted, CancellationToken cancellationToken)
    {
        var remaining = (core.Options.CommandTimeout ?? core.Options.ConnectTimeout)
            - TimeProvider.System.GetElapsedTime(waitStarted);

        if (remaining <= TimeSpan.Zero)
        {
            throw new RespireConnectionException(pending.Message);
        }

        try
        {
            await pending.Recovery.WaitAsync(remaining, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new RespireConnectionException(pending.Message);
        }
    }

    /// <summary>
    /// Registers the subscription's routes and sends SUBSCRIBE. Concurrent calls share one hold of the control gate, so
    /// their commands are pipelined. One call's rejection or cancellation leaves the others' subscriptions alone.
    /// </summary>
    private async ValueTask ActivateAsync(RespireSubscription subscription, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation)
    {
        if (IsClusterNotification(subscription))
        {
            await ActivateNotificationsAsync(subscription, cancellationToken, observation).ConfigureAwait(false);
            return;
        }

        // Configured recovery holds the control gate while it restores routes. Fail before joining
        // that queue, so the caller waits for the episode within its recovery wait budget.
        ThrowIfConfiguredRecoveryPending();
        var group = await _subscribes.EnterAsync(cancellationToken).ConfigureAwait(false);
        RespireConnection? connection = null;
        var sent = 0;

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            connection = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);

            lock (_gate)
            {
                // Re-checked under the routing gate: disposal snapshots and completes routed
                // subscriptions under this same lock, so an activation that loses the race must
                // not register routes (and subscribe server-side) on a disposed hub.
                ObjectDisposedException.ThrowIf(_disposed, this);
                var routes = Routes(subscription.Kind);

                foreach (var name in subscription.Names)
                {
                    // Equal byte routes may mix ordinary names and descriptors. Cache a
                    // wire name so registration order cannot leak one caller's metadata.
                    AddRouteLocked(routes, name.WithoutNotificationMetadata(), subscription);
                }
            }

            foreach (var name in subscription.Names)
            {
                sent++;
                await SendControlAsync(
                        connection, SubscribeVerb(subscription.Kind), SubscribeOperation(subscription.Kind), name,
                        cancellationToken, instrument: true, observation: observation)
                    .ConfigureAwait(false);
            }

            group.MarkResponsive(connection);
        }
        catch (Exception error)
        {
            subscription.Buffer.Complete();
            RemoveRoutes(subscription);

            if (connection is not null)
            {
                if (error is RespireServerException)
                {
                    // A completed rejection leaves the stream usable and its own channel unsubscribed.
                    group.MarkResponsive(connection);
                    sent--;
                }
                else if (!cancellationToken.IsCancellationRequested)
                {
                    group.MarkFailed(connection);
                }

                // A cancelled command may already be on the wire.
                foreach (var name in subscription.Names.AsSpan(0, sent))
                {
                    group.AddUncertain(connection, subscription.Kind, name);
                }
            }

            throw;
        }
        finally
        {
            // Closing an uncertain connection happens before this returns. Unsubscribing can wait for a stalled
            // connection, so it continues without the caller while the group still holds the gate.
            await group.LeaveAsync(waitForCleanup: false).ConfigureAwait(false);
        }
    }

    private bool IsClusterNotification(RespireSubscription subscription)
        => core.Cluster is not null && subscription.Names.Any(static name => name.IsNotification);

    private async ValueTask ActivateNotificationsAsync(RespireSubscription subscription, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation)
    {
        await _controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (subscription.Names.Any(static name => !name.IsNotification))
            {
                throw new ArgumentException("Cluster notification subscriptions cannot mix notification descriptors and ordinary channels.", nameof(subscription));
            }

            await ActivateClusterNotificationsAsync(subscription, cancellationToken, observation).ConfigureAwait(false);
        }
        catch
        {
            subscription.Buffer.Complete();
            RemoveRoutes(subscription);
            throw;
        }
        finally
        {
            _controlGate.Release();
        }
    }

    // Runs while the group still holds the control gate, after every member has left.
    private async Task CleanUpSubscribesAsync(SubscriptionControlQueue<RespireConnection>.Group group)
    {
        var (close, unsubscribe) = group.TakeCleanup();

        foreach (var connection in close)
        {
            // Closing clears uncertain server-side subscriptions at once and does not await another
            // response from a stalled stream. Existing routes reconnect normally.
            AbandonConnection(connection);
        }

        if (unsubscribe.Count == 0 || _disposed)
        {
            return;
        }

        HashSet<(RespireConnection, RespireSubscriptionKind, RespireChannel)> released = [];

        lock (_gate)
        {
            foreach (var entry in unsubscribe)
            {
                // Another subscription may use the same channel.
                if (ReferenceEquals(entry.Connection, _connection) && !Routes(entry.Kind).ContainsKey(entry.Name))
                {
                    released.Add(entry);
                }
            }
        }

        using var timeout = CommandTimeoutCancellation.CreateForTimeout(
            CancellationToken.None, ControlTimeout);

        await Task.WhenAll(released.Select(entry => ReleaseAsync(entry.Item1, entry.Item2, entry.Item3))).ConfigureAwait(false);

        async Task ReleaseAsync(RespireConnection connection, RespireSubscriptionKind kind, RespireChannel name)
        {
            try
            {
                await SendControlAsync(connection, UnsubscribeVerb(kind), UnsubscribeOperation(kind), name, timeout.Token,
                    instrument: true, observeDeadlineCancellation: true).ConfigureAwait(false);
            }
            catch (Exception)
            {
                AbandonConnection(connection);
            }
        }
    }

    /// <summary>Unregisters the subscription, unsubscribing channels it was the last consumer of.</summary>
    public async ValueTask RemoveAsync(RespireSubscription subscription)
    {
        subscription.Buffer.Complete();

        if (IsClusterSharded(subscription.Kind))
        {
            var entering = _shardedUnsubscribes.EnterAsync(CancellationToken.None).AsTask();
            await WaitClosingStalledConnectionsAsync(entering, sharded: true).ConfigureAwait(false);
            var group = await entering.ConfigureAwait(false);

            try
            {
                // The last member closes unused primaries, so it cannot close one that another member is using.
                await UnsubscribeShardedRoutesAsync(RemoveRoutes(subscription)).ConfigureAwait(false);
            }
            finally
            {
                await group.LeaveAsync(waitForCleanup: true).ConfigureAwait(false);
            }

            return;
        }

        if (IsClusterNotification(subscription))
        {
            await RemoveNotificationsAsync(subscription).ConfigureAwait(false);
            return;
        }

        var enteringUnsubscribes = _unsubscribes.EnterAsync(CancellationToken.None).AsTask();
        await WaitClosingStalledConnectionsAsync(enteringUnsubscribes, sharded: false).ConfigureAwait(false);
        var unsubscribes = await enteringUnsubscribes.ConfigureAwait(false);

        try
        {
            await ReleaseRoutesAsync(subscription).ConfigureAwait(false);
        }
        finally
        {
            await unsubscribes.LeaveAsync(waitForCleanup: true).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits for a removal's turn at a control gate. A command ahead of it can hold the gate with no deadline when
    /// command timeouts are disabled. After each control timeout, every connection behind that gate on which a
    /// command waited for the whole slice with no reply completing is closed. Pub/sub messages do not count as
    /// replies. Closing fails the command, releases the gate, and clears the connection's server-side routes;
    /// recovery replays only the routes still in use. A queue that keeps receiving replies is never interrupted.
    /// </summary>
    /// <param name="entering">The gate acquisition; it is never abandoned, so the caller awaits it afterwards.</param>
    /// <param name="sharded">
    /// True for the sharded gate, whose commands run on primary connections; otherwise the ordinary gate, whose
    /// commands run on the subscription connection and on cluster keyspace-notification node connections.
    /// </param>
    private async ValueTask WaitClosingStalledConnectionsAsync(Task entering, bool sharded)
    {
        if (entering.IsCompleted)
        {
            return;
        }

        var slice = ControlTimeout <= MaximumWaitSlice ? ControlTimeout : MaximumWaitSlice;
        List<ControlConnectionSample> samples = [];

        while (true)
        {
            samples.Clear();
            SampleControlConnections(samples, sharded);

            try
            {
                await entering.WaitAsync(slice).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
                foreach (var sample in samples)
                {
                    if (sample.Connection.IsStalledSince(sample.Sample))
                    {
                        CloseStalledConnection(sample);
                    }
                }
            }
        }
    }

    private void SampleControlConnections(List<ControlConnectionSample> samples, bool sharded)
    {
        lock (_gate)
        {
            if (sharded)
            {
                foreach (var primary in _primaryConnections.Values.Concat(_askConnections))
                {
                    if (primary.Connection is { } primaryConnection)
                    {
                        samples.Add(new(primaryConnection, primaryConnection.SampleReceive(), primary, null));
                    }
                }

                return;
            }

            if (_connection is { } connection)
            {
                samples.Add(new(connection, connection.SampleReceive(), null, null));
            }

            foreach (var node in _clusterNotifications.Nodes.Values)
            {
                if (node.Connection is { } nodeConnection)
                {
                    samples.Add(new(nodeConnection, nodeConnection.SampleReceive(), null, node));
                }

                // Recovery replays saved routes on a replacement before publishing it, while holding this gate.
                if (node.ReplayConnection is { } replayConnection)
                {
                    samples.Add(new(replayConnection, replayConnection.SampleReceive(), null, node));
                }
            }
        }
    }

    private void CloseStalledConnection(ControlConnectionSample sample)
    {
        if (sample.Primary is null && sample.Node is null)
        {
            AbandonConnection(sample.Connection);
            return;
        }

        lock (_gate)
        {
            var current = sample.Primary is { } primary
                ? ReferenceEquals(primary.Connection, sample.Connection)
                : !sample.Node!.Retired && (ReferenceEquals(sample.Node.Connection, sample.Connection)
                    || ReferenceEquals(sample.Node.ReplayConnection, sample.Connection));

            if (!current)
            {
                return;
            }
        }

        // Only the socket is closed, as if the network dropped it. The gate holder sees its command fail, and the
        // connection's close watcher marks its routes interrupted and recovers the ones still in use.
        _ = ObserveAbandonedConnectionAsync(sample.Connection.DisposeAsync().AsTask());
    }

    private readonly record struct ControlConnectionSample(
        RespireConnection Connection,
        RespireConnection.ReceiveSample Sample,
        PrimarySubscriptionConnection? Primary,
        ClusterNotificationNode? Node);

    private async ValueTask RemoveNotificationsAsync(RespireSubscription subscription)
    {
        var entering = _controlGate.WaitAsync();
        await WaitClosingStalledConnectionsAsync(entering, sharded: false).ConfigureAwait(false);

        try
        {
            RespireEndpoint[]? endpoints;

            lock (_gate)
            {
                endpoints = _clusterNotifications.Subscriptions.TryGetValue(subscription, out var state)
                ? state.Coverage.ToArray() : null;
            }

            if (endpoints is not null)
            {
                foreach (var endpoint in endpoints)
                {
                    ClusterNotificationNode? node;

                    lock (_gate)
                    {
                        _clusterNotifications.Nodes.TryGetValue(endpoint, out node);
                    }

                    if (node is not null)
                    {
                        await ReleaseNotificationRoutesAsync(node, subscription).ConfigureAwait(false);
                    }
                }

                RespireEndpoint? recoveredEndpoint;

                lock (_gate)
                {
                    recoveredEndpoint = EndNotificationSubscriptionLocked(subscription);
                }

                if (recoveredEndpoint is { } clearedEndpoint)
                {
                    core.ClearClusterSubscriptionState(clearedEndpoint);
                }

                return;
            }

            await ReleaseRoutesAsync(subscription).ConfigureAwait(false);
        }
        finally
        {
            _controlGate.Release();
        }
    }

    /// <summary>Removes the subscription's routes and unsubscribes channels left without consumers.</summary>
    private async ValueTask ReleaseRoutesAsync(RespireSubscription subscription)
    {
        var releasedRoutes = RemoveRoutes(subscription);

        var connection = _connection;

        if (_disposed || connection is not { IsConnected: true })
        {
            return;
        }

        foreach (var (kind, name) in releasedRoutes)
        {
            using var timeout = CommandTimeoutCancellation.CreateForTimeout(CancellationToken.None, ControlTimeout);

            try
            {
                await SendControlAsync(
                        connection, UnsubscribeVerb(kind), UnsubscribeOperation(kind), name,
                        timeout.Token, instrument: true, observeDeadlineCancellation: true)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (error is RespireException
                || (error is OperationCanceledException && timeout.Token.IsCancellationRequested))
            {
                // A failed unsubscribe can leave this socket subscribed to routes we removed.
                // Closing it releases those routes; recovery replays only the routes still in use.
                AbandonConnection(connection);
                break;
            }
        }
    }

    /// <summary>Removes the subscription from its routes and returns the names left without a subscriber.</summary>
    /// <remarks>
    /// Complete the subscription's buffer before you call this method. <see cref="Deliver"/> reads routes
    /// without <c>_gate</c>, so a delivery that already read the old subscriber array can write to this
    /// subscription after its route is gone. Only the completed buffer rejects that late message.
    /// Cluster sharded routes are the exception: <c>DeliverPrimary</c> reads them and writes to the buffers
    /// under <c>_gate</c>, so a grouped activation can remove its routes and retry with the buffer open.
    /// </remarks>
    private List<(RespireSubscriptionKind Kind, RespireChannel Name)> RemoveRoutes(RespireSubscription subscription)
    {
        var releasedRoutes = new List<(RespireSubscriptionKind Kind, RespireChannel Name)>();

        lock (_gate)
        {
            _interrupted.Remove(subscription);
            var routes = Routes(subscription.Kind);

            foreach (var name in subscription.Names)
            {
                if (routes.TryGetValue(name, out var targets) && Array.IndexOf(targets, subscription) is var index and >= 0)
                {
                    if (targets.Length == 1)
                    {
                        routes.Remove(name);
                    }
                    else
                    {
                        var remaining = new RespireSubscription[targets.Length - 1];
                        Array.Copy(targets, remaining, index);
                        Array.Copy(targets, index + 1, remaining, index, remaining.Length - index);
                        routes.Set(name, remaining);
                    }
                }

                // Released = no consumer remains, regardless of who removed the route. A failed
                // activation can leave a name subscribed server-side but never routed; deriving
                // the unsubscribe list from "route absent" (rather than "this call removed the
                // last entry") covers that too. A redundant UNSUBSCRIBE is harmless; a missing
                // one leaks a server-side subscription.
                if (!routes.ContainsKey(name))
                {
                    releasedRoutes.Add((subscription.Kind, name));
                }
            }
        }

        return releasedRoutes;
    }

    /// <summary>Adds a subscriber by publishing a new array, so lock-free delivery never sees a partial update.</summary>
    private static void AddRouteLocked(
        ByteRouteDictionary<RespireSubscription[]> routes, RespireChannel name, RespireSubscription subscription)
    {
        if (!routes.TryGetValue(name, out var targets))
        {
            routes.Add(name, [subscription]);
            return;
        }

        var extended = new RespireSubscription[targets.Length + 1];
        targets.CopyTo(extended, 0);
        extended[^1] = subscription;
        routes.Set(name, extended);
    }

    private void AbandonConnection(RespireConnection connection)
    {
        if (DetachConnection(connection) is not { } disposal)
        {
            return;
        }

        if (disposal.IsCompletedSuccessfully)
        {
            return;
        }

        _ = ObserveAbandonedConnectionAsync(disposal);
    }

    private Task? DetachConnection(RespireConnection connection)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_connection, connection))
            {
                return null;
            }

            MarkInterruptedLocked();
            _connection = null;
            ++_connectionEpoch;
        }

        return connection.DisposeAsync().AsTask();
    }

    private void MarkInterruptedLocked()
    {
        if (_disposed)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        HashSet<RespireSubscription> affected = [];

        for (var i = 0; i < _routes.Length; i++)
        {
            if (IsClusterSharded((RespireSubscriptionKind)i))
            {
                continue;
            }

            foreach (var subscriptions in _routes[i].Values)
            {
                affected.UnionWith(subscriptions);
            }
        }

        foreach (var subscription in affected)
        {
            if (!_interrupted.TryGetValue(subscription, out var targets))
            {
                _interrupted.Add(subscription, targets = []);
            }

            foreach (var name in subscription.Names)
            {
                targets.TryAdd(name, now);
            }
        }
    }

    internal void LogGapObserverFailure(Exception error)
        => TryLog(error, static (logger, state) => logger.SubscriptionGapObserverFailed(state));

    // Logging providers must not interrupt delivery, cleanup or recovery, so their failures
    // are swallowed. Out-of-memory is not, because nothing after it is reliable.
    private void TryLog<TState>(TState state, Action<ILogger, TState> log)
    {
        if (core.Logger is not { } logger)
        {
            return;
        }

        try
        {
            log(logger, state);
        }
        catch (Exception logError) when (logError is not OutOfMemoryException) { }
    }

    private async Task ObserveAbandonedConnectionAsync(Task disposal)
    {
        try
        {
            await disposal.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                core.Logger?.SubscriptionCloseFailed(ex);
            }
            catch { /* Cleanup remains observed even when a user logger throws. */ }
        }
    }

    private void InterruptPublishedConnection(
        List<Task> interruptedDisposals, HashSet<RespireConnection> interrupted)
    {
        InterruptPrimaryConnections(interruptedDisposals);
        var connection = Volatile.Read(ref _connection);

        if (connection is not null && DetachConnection(connection) is { } disposal)
        {
            interruptedDisposals.Add(disposal);
        }

        RespireConnection[] notificationConnections;

        lock (_gate)
        {
            notificationConnections = _clusterNotifications.Nodes.Values
                .Select(static node => node.Connection).Where(static candidate => candidate is not null)
                .Select(static candidate => candidate!).ToArray();
        }

        foreach (var notificationConnection in notificationConnections)
        {
            if (!interrupted.Add(notificationConnection))
            {
                continue;
            }
            // Observe the fault here: the guarded close loop may see this same disposal fail,
            // and the final WhenAll must not rethrow it and skip the remaining cleanup.
            interruptedDisposals.Add(ObserveAbandonedConnectionAsync(notificationConnection.DisposeAsync().AsTask()));
        }
    }

    private static Verb SubscribeVerb(RespireSubscriptionKind kind) => kind switch
    {
        RespireSubscriptionKind.Pattern => Verbs.PSubscribe,
        RespireSubscriptionKind.Sharded => Verbs.SSubscribe,
        _ => Verbs.Subscribe,
    };

    private static Verb UnsubscribeVerb(RespireSubscriptionKind kind) => kind switch
    {
        RespireSubscriptionKind.Pattern => Verbs.PUnsubscribe,
        RespireSubscriptionKind.Sharded => Verbs.SUnsubscribe,
        _ => Verbs.Unsubscribe,
    };

    private static string SubscribeOperation(RespireSubscriptionKind kind) => kind switch
    {
        RespireSubscriptionKind.Pattern => "PSUBSCRIBE",
        RespireSubscriptionKind.Sharded => "SSUBSCRIBE",
        _ => "SUBSCRIBE",
    };

    internal static string UnsubscribeOperation(RespireSubscriptionKind kind) => kind switch
    {
        RespireSubscriptionKind.Pattern => "PUNSUBSCRIBE",
        RespireSubscriptionKind.Sharded => "SUNSUBSCRIBE",
        _ => "UNSUBSCRIBE",
    };

    private async ValueTask SendControlAsync(
        RespireConnection connection,
        Verb verb,
        string operation,
        RespireChannel name,
        CancellationToken cancellationToken,
        bool instrument,
        bool ask = false,
        RespireTelemetry.ErrorObservation observation = default,
        bool observeDeadlineCancellation = false)
    {
        // Activation and reconciliation borrow their logical owner. Unsubscribe and
        // standalone replay own an internal attempt, including command construction.
        var owner = observation.IsEmpty ? DispatchResponseSource<bool>.Start() : null;

        if (owner is not null)
        {
            observation = owner.Observation;
        }

        RespireTelemetry.OperationScope telemetry = default;

        try
        {
            if (instrument)
            {
                telemetry = RespireTelemetry.StartOperation(
                    operation, connection.Host, connection.Port, core.Options.Database);
            }

            var command = new ProtocolCommand<Cmd1>(new Cmd1(verb, name.AsValue()));
            var reply = ask
                ? await ClusterRouter.SendAskingAsync(connection, in command, cancellationToken, operation,
                    observation: observation).ConfigureAwait(false)
                : await connection.SendAsync(command, cancellationToken, commandName: operation,
                    observation: observation).ConfigureAwait(false);

            if (reply.IsError)
            {
                var error = ResponseReader.ServerError(in reply, operation);
                reply.Dispose();
                throw error;
            }

            reply.Dispose();
            telemetry.Complete(core, operation, connection: connection);
        }
        catch (Exception ex)
        {
            telemetry.Complete(core, operation, error: ex, connection: connection);
            // Private cleanup deadlines are failures while the hub is live; caller
            // cancellation is excluded even when this command has an internal owner.
            if (owner is not null && ShouldObserveHandled(ex,
                    observeDeadlineCancellation ? CancellationToken.None : cancellationToken))
            {
                observation.Handled(ex);
            }

            throw;
        }
        finally { owner?.CompleteInternal(); }
    }

    private bool ShouldObserveHandled(Exception? error = null, CancellationToken cancellationToken = default)
        => !_disposed && !core.Disposed && !_lifetimeCancellation.IsCancellationRequested
            && (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested);

    private async ValueTask<RespireConnection> EnsureConnectionAsync(CancellationToken cancellationToken, bool watch = true)
    {
        if (GetConnectionForCaller(watch) is { } existing)
        {
            return existing;
        }

        await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (GetConnectionForCaller(watch) is { } raced)
            {
                return raced;
            }

            RespireConnection? previous;
            long epoch;

            lock (_gate)
            {
                previous = _connection;

                if (previous is not null)
                {
                    MarkInterruptedLocked();
                }

                epoch = ++_connectionEpoch;
            }

            RespireEndpoint endpoint;
            SentinelRouter.Generation? sentinelGeneration = null;

            if (core.Cluster is { } cluster)
            {
                endpoint = await cluster.GetPubSubEndpointAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (core.Sentinel is { } sentinel)
            {
                sentinelGeneration = await sentinel.GetGenerationAsync(cancellationToken).ConfigureAwait(false);
                endpoint = sentinelGeneration.Endpoint;
            }
            else
            {
                endpoint = core.Options.PrimaryEndpoint;
            }

            var options = core.CreateConnectionOptions((in RespValue value) => OnPush(epoch, in value)) with
            {
                MessagePushHandler = (in MessagePushFrame frame) => OnMessagePush(epoch, in frame),
                SubscriptionConfirmationHandler = (in RespValue value) => OnSubscriptionConfirmation(epoch, in value),
                UnexpectedConnectionClosed = core.Options.ReconnectEpisodeStarted is null ? null : OnUnexpectedConnectionClosed,
                Generation = sentinelGeneration,
            };
            using var connectCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, _lifetimeCancellation.Token);
            RespireConnection connection;

            try
            {
                connection = await RespireConnection.ConnectAsync(
                    endpoint.Host, endpoint.Port, options, core.Logger, connectCancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (CommandTimeoutCancellation.IsFromLinkedToken(
                error, cancellationToken, connectCancellation.Token))
            {
                throw new OperationCanceledException(error.Message, error, cancellationToken);
            }

            StartKeepAlive(connection);

            lock (_gate)
            {
                _connection = connection;
            }

            if (watch)
            {
                if (core.Options.ReconnectPolicy is not null)
                {
                    lock (_reconnectStateGate)
                    {
                        _configuredConnection = connection;
                        _configuredEpisodeCaptured = false;
                    }
                }

                _ = WatchConnectionAsync(connection);
            }

            if (previous is not null)
            {
                // The replacement is already published. Prior cleanup must not invalidate it
                // or consume a configured recovery attempt before routes are restored.
                await ObserveAbandonedConnectionAsync(previous.DisposeAsync().AsTask()).ConfigureAwait(false);
            }

            return connection;
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    // Subscription connections are idle by design. A periodic PING detects a silently dropped
    // flow; an unanswered PING closes the connection, which starts its watcher's recovery.
    private void StartKeepAlive(RespireConnection connection)
    {
        if (core.Options.SubscriptionPingInterval is { } interval)
        {
            connection.StartKeepAlive(interval);
        }
    }

    /// <summary>Reconnect-and-resubscribe loop, armed once per connection.</summary>
    private async Task WatchConnectionAsync(RespireConnection connection)
    {
        await connection.Closed.ConfigureAwait(false);

        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            if (ReferenceEquals(_connection, connection))
            {
                MarkInterruptedLocked();
            }
        }

        if (core.Options.ReconnectPolicy is { } policy)
        {
            StartConfiguredRecovery(connection, policy);
            return;
        }

        long reconnectGeneration;
        bool publishState;

        lock (_reconnectStateGate)
        {
            if (_disposed)
            {
                return;
            }

            reconnectGeneration = ++_reconnectGeneration;
            publishState = QueueReconnectStateLocked(new RespireConnectionStateChange(
                new RespireEndpoint(connection.Host, connection.Port),
                RespireConnectionState.Reconnecting,
                connection.CloseError));
        }

        if (publishState)
        {
            PublishReconnectStates();
        }

        var delay = TimeSpan.FromMilliseconds(250);

        while (!_disposed)
        {
            try
            {
                await _controlGate.WaitAsync().ConfigureAwait(false);

                try
                {
                    var replacement = await EnsureConnectionAsync(CancellationToken.None).ConfigureAwait(false);

                    await RestoreRoutesAsync(replacement, CancellationToken.None).ConfigureAwait(false);

                    // A replacement can itself fail while this watcher is resubscribing. Its watcher
                    // then owns the newer reconnect generation; this stale watcher must not announce
                    // Connected after that newer Reconnecting notification.
                    publishState = false;

                    lock (_reconnectStateGate)
                    {
                        if (reconnectGeneration == _reconnectGeneration
                            && ReferenceEquals(Volatile.Read(ref _connection), replacement)
                            && replacement.IsConnected)
                        {
                            publishState = QueueReconnectStateLocked(new RespireConnectionStateChange(
                                new RespireEndpoint(replacement.Host, replacement.Port),
                                RespireConnectionState.Connected,
                                null));
                        }
                    }
                }
                finally
                {
                    _controlGate.Release();
                }

                if (publishState)
                {
                    PublishReconnectStates();
                }

                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex)
            {
                TryLog((delay, ex), static (logger, state) => logger.SubscriptionReconnectRetry(state.delay, state.ex));
                await Task.Delay(delay).ConfigureAwait(false);
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 5000));
            }
        }
    }

    private bool QueueReconnectStateLocked(RespireConnectionStateChange change, bool clusterSharded = false)
    {
        _pendingReconnectStates.Enqueue((change with
        {
            ReconnectSource = core.Options.ReconnectTelemetryScope is null
                ? RespireReconnectSource.PubSub
                : RespireReconnectSource.SentinelMonitor,
            SourceState = change.State,
        }, clusterSharded));

        if (_publishingReconnectState)
        {
            return false;
        }

        _publishingReconnectState = true;
        return true;
    }

    private void PublishReconnectStates()
    {
        while (true)
        {
            (RespireConnectionStateChange Change, bool ClusterSharded) observation;

            lock (_reconnectStateGate)
            {
                if (!_pendingReconnectStates.TryDequeue(out observation))
                {
                    _publishingReconnectState = false;
                    return;
                }
            }

            var change = observation.Change;

            try
            {
                var scope = core.Options.ReconnectTelemetryScope;

                if (change.NextReconnectDelay is { } delay)
                {
                    if (scope is not null)
                    {
                        RespireTelemetry.RecordDiscoveryReconnect(change.Endpoint, scope,
                            change.ReconnectAttempt, delay, core.Logger);
                    }
                    else
                    {
                        RespireTelemetry.RecordReconnectAttempt(change.Endpoint.Host, change.Endpoint.Port,
                            change.ReconnectAttempt, delay, RespireReconnectSource.PubSub);
                    }
                }

                if (change.ReconnectExhausted)
                {
                    if (scope is not null)
                    {
                        RespireTelemetry.RecordDiscoveryReconnect(change.Endpoint, scope,
                            change.ReconnectAttempt, delay: null, logger: core.Logger);
                    }
                    else
                    {
                        RespireTelemetry.RecordReconnectExhaustion(change.Endpoint.Host, change.Endpoint.Port, RespireReconnectSource.PubSub);
                    }
                }
            }
            catch (Exception error)
            {
                TryLog(error, static (logger, state) => logger.SubscriptionRecoveryMetricFailed(state));
            }
            // Measurements describe scheduled work and survive disposal. Lifecycle events
            // still queued when disposal wins must not restore the client's subscription state.
            if (!_disposed && !core.Disposed)
            {
                core.NotifySubscriptionStateChanged(change, observation.ClusterSharded);
            }
        }
    }

    // Observe acknowledgements before FIFO completion: a message can follow the acknowledgement
    // in the same socket read, before the asynchronous resubscribe continuation runs.
    private void OnSubscriptionConfirmation(long epoch, in RespValue value, PrimarySubscriptionConnection? primary = null)
    {
        var elements = value.AsArray();

        if (elements.Length < 3)
        {
            return;
        }

        var verb = elements[0].AsSpan();
        RespireSubscriptionKind kind;

        if (verb.SequenceEqual("subscribe"u8))
        {
            kind = RespireSubscriptionKind.Channel;
        }
        else if (verb.SequenceEqual("psubscribe"u8))
        {
            kind = RespireSubscriptionKind.Pattern;
        }
        else if (verb.SequenceEqual("ssubscribe"u8))
        {
            kind = RespireSubscriptionKind.Sharded;
        }
        else
        {
            return;
        }

        List<(RespireSubscription Subscription, RespireSubscriptionGap Gap)>? gaps = null;

        lock (_gate)
        {
            if (_disposed || (primary is null && epoch != _connectionEpoch)
                || !Routes(kind).TryGetValue(elements[1].AsSpan(), out var name, out var subscriptions))
            {
                return;
            }

            if (primary is not null)
            {
                if (!_shardedOwners.TryGetValue(name, out var owner) || !ReferenceEquals(owner, primary))
                {
                    return;
                }

                primary.Confirmed.Add(name);
            }

            foreach (var subscription in subscriptions)
            {
                if (_interrupted.TryGetValue(subscription, out var targets) && targets.Remove(name, out var started))
                {
                    var ended = DateTimeOffset.UtcNow;

                    if (ended < started)
                    {
                        ended = started;
                    }

                    var gap = new RespireSubscriptionGap(RespireSubscriptionGapReason.Reconnect, started, ended);

                    if (subscription.Buffer.WriteGap(gap))
                    {
                        (gaps ??= []).Add((subscription, gap));
                    }

                    if (targets.Count == 0)
                    {
                        _interrupted.Remove(subscription);
                    }
                }
            }
        }

        if (gaps is not null)
        {
            foreach (var (subscription, gap) in gaps)
            {
                subscription.NotifyGap(gap);
            }
        }
    }

    /// <summary>Runs on the connection's receive loop — copy out of the frame, never block.</summary>
    private void OnPush(long epoch, in RespValue value)
    {
        if (epoch != Volatile.Read(ref _connectionEpoch))
        {
            return;
        }

        var elements = value.AsArray();

        if (elements.Length < 3)
        {
            return;
        }

        var frameKind = elements[0].AsSpan();

        if (frameKind.SequenceEqual("message"u8))
        {
            Deliver(epoch, RespireSubscriptionKind.Channel, elements[1].AsSpan(), elements[1].AsSpan(),
                isPattern: false, elements[2].AsSpan());
        }
        else if (frameKind.SequenceEqual("smessage"u8))
        {
            Deliver(epoch, RespireSubscriptionKind.Sharded, elements[1].AsSpan(), elements[1].AsSpan(),
                isPattern: false, elements[2].AsSpan());
        }
        else if (frameKind.SequenceEqual("pmessage"u8) && elements.Length >= 4)
        {
            Deliver(epoch, RespireSubscriptionKind.Pattern, elements[1].AsSpan(), elements[2].AsSpan(),
                isPattern: true, elements[3].AsSpan());
        }
    }

    /// <summary>
    /// Runs on the connection's receive loop for a message frame read in place; copy out of
    /// the frame, never block. <see cref="OnPush"/> handles the same frames when they arrive
    /// through the general parser.
    /// </summary>
    private void OnMessagePush(long epoch, in MessagePushFrame frame)
    {
        if (epoch != Volatile.Read(ref _connectionEpoch))
        {
            return;
        }

        var kind = frame.Kind switch
        {
            MessagePushKind.Message => RespireSubscriptionKind.Channel,
            MessagePushKind.ShardedMessage => RespireSubscriptionKind.Sharded,
            _ => RespireSubscriptionKind.Pattern,
        };
        Deliver(epoch, kind, frame.Route, frame.Channel, isPattern: kind == RespireSubscriptionKind.Pattern, frame.Payload);
    }

    private void Deliver(
        long epoch,
        RespireSubscriptionKind kind,
        ReadOnlySpan<byte> routeName,
        ReadOnlySpan<byte> channel,
        bool isPattern,
        ReadOnlySpan<byte> payload)
    {
        // Routes are read without _gate, so delivery on one connection never waits for subscribe,
        // unsubscribe or another connection's delivery. A stale route only reaches buffers that are
        // completed (rejecting the write) or still subscribed. Each buffer re-checks the epoch under its
        // own lock, which orders a stale write before any reconnect marker written after the epoch advanced.
        if (_disposed || epoch != Volatile.Read(ref _connectionEpoch)
            || !Routes(kind).TryGetValue(routeName, out var cachedRouteName, out var targets))
        {
            return;
        }

        List<(RespireSubscription Subscription, RespireSubscriptionGap Gap)>? drops = null;
        var channelName = isPattern ? RespireChannel.FromOwnedBytes(channel.ToArray()) : cachedRouteName;
        EnqueueMessage(targets, channelName, isPattern ? cachedRouteName : (RespireChannel?)null, payload,
            ref _connectionEpoch, epoch, ref drops);
        // User handlers and metric callbacks never run under the routing/buffer gates.
        RespireTelemetry.RecordReceivedMessage(kind == RespireSubscriptionKind.Sharded);

        if (drops is not null)
        {
            foreach (var (subscription, gap) in drops)
            {
                subscription.NotifyDrop(gap);
            }
        }
    }

    // Writes one message to each target buffer whose lock still observes currentEpoch == epoch.
    private void EnqueueMessage(ReadOnlySpan<RespireSubscription> targets, RespireChannel channel,
        RespireChannel? pattern, ReadOnlySpan<byte> payload, ref long currentEpoch, long epoch,
        ref List<(RespireSubscription Subscription, RespireSubscriptionGap Gap)>? drops)
    {
        RespireMessage? message = null;

        foreach (var target in targets)
        {
            if (target.MaxPayloadBytes is { } limit && payload.Length > limit)
            {
                var now = DateTimeOffset.UtcNow;
                var gap = new RespireSubscriptionGap(RespireSubscriptionGapReason.PayloadTooLarge, now, now, 1);

                if (target.Buffer.WriteGap(gap, ref currentEpoch, epoch))
                {
                    (drops ??= []).Add((target, gap));
                }

                continue;
            }

            message ??= new RespireMessage(channel, pattern, payload.ToArray(), core.Options.Serializer);

            if (target.Buffer.Write(message.Value, ref currentEpoch, epoch) is { } dropped)
            {
                (drops ??= []).Add((target, dropped));
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_reconnectStateGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            // Leave queued observations for the independent dispatcher to measure and drain.
        }

        lock (_gate)
        {
            if (_observingClusterTopology)
            {
                core.Cluster!.TopologyChanged -= RequestShardedRecovery;
            }
        }

        await _lifetimeCancellation.CancelAsync().ConfigureAwait(false);

        // Interrupt stalled control commands while waiting for their serialization gate. A
        // reconnect can publish a replacement after the first snapshot, so keep detaching every
        // connection that appears until the gate is ours.
        List<Task> interruptedDisposals = [];
        HashSet<RespireConnection> interruptedNotificationConnections = [];
        InterruptPublishedConnection(interruptedDisposals, interruptedNotificationConnections);
        var controlGateAcquired = false;
        var shardedControlGateAcquired = false;

        while (!controlGateAcquired || !shardedControlGateAcquired)
        {
            if (!controlGateAcquired)
            {
                controlGateAcquired = await _controlGate.WaitAsync(DisposeConnectionPollInterval).ConfigureAwait(false);
            }

            if (!shardedControlGateAcquired)
            {
                shardedControlGateAcquired = await _shardedControlGate.WaitAsync(DisposeConnectionPollInterval).ConfigureAwait(false);
            }

            if (!controlGateAcquired || !shardedControlGateAcquired)
            {
                InterruptPublishedConnection(interruptedDisposals, interruptedNotificationConnections);
            }
        }

        try
        {
            InterruptPublishedConnection(interruptedDisposals, interruptedNotificationConnections);

            List<RespireSubscription> subscriptions = [];
            RespireConnection[] notificationConnections;

            lock (_gate)
            {
                _interrupted.Clear();

                foreach (var routes in _routes)
                {
                    foreach (var list in routes.Values)
                    {
                        subscriptions.AddRange(list);
                    }

                    routes.Clear();
                }

                subscriptions.AddRange(_clusterNotifications.Subscriptions.Keys);
                _clusterNotifications.Subscriptions.Clear();

                foreach (var node in _clusterNotifications.Nodes.Values)
                {
                    lock (node.Gate)
                    {
                        node.Retired = true;
                        Interlocked.Increment(ref node.Epoch);
                    }
                }

                notificationConnections = _clusterNotifications.Nodes.Values
                    .Select(static node => node.Connection).Where(static connection => connection is not null)
                    .Select(static connection => connection!).ToArray();
                _clusterNotifications.Nodes.Clear();
            }

            foreach (var connection in notificationConnections)
            {
                try
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception error) { TryLog(error, static (logger, state) => logger.NotificationConnectionCloseFailed(state)); }
            }

            foreach (var subscription in subscriptions)
            {
                subscription.CompleteFromClientDisposal();
            }

            // Synchronize with a racing first connect: once the gate is ours, any connection an
            // in-flight EnsureConnectionAsync published is visible here and gets swept instead of
            // leaking an open socket past client disposal.
            await _connectionGate.WaitAsync().ConfigureAwait(false);

            try
            {
                InterruptPublishedConnection(interruptedDisposals, interruptedNotificationConnections);
                await CleanupTasks.WhenAllAsync(interruptedDisposals).ConfigureAwait(false);
            }
            finally
            {
                _connectionGate.Release();
                _connectionGate.Dispose();
            }
        }
        finally
        {
            _controlGate.Release();
            _shardedControlGate.Release();
        }

        Task? recovery;

        lock (_reconnectStateGate)
        {
            recovery = _configuredRecoveryDrained?.Task;
        }

        if (recovery is not null)
        {
            await recovery.ConfigureAwait(false);
        }

        Task? shardedRecovery;

        lock (_gate)
        {
            shardedRecovery = _shardedRecovery?.Task;
        }

        if (shardedRecovery is not null)
        {
            await shardedRecovery.ConfigureAwait(false);
        }

        _lifetimeCancellation.Dispose();
    }

    private ByteRouteDictionary<RespireSubscription[]> Routes(RespireSubscriptionKind kind)
        => _routes[(int)kind];
}
