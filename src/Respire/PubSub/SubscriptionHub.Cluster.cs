using Microsoft.Extensions.Logging;
using Respire.Infrastructure;
using Respire.Networking;
using Respire.Protocol;

namespace Respire.Internal;

internal sealed partial class SubscriptionHub
{
    // Ordinary recovery acquires _controlGate; sharded recovery acquires _shardedControlGate.
    // Both then acquire _reconnectStateGate, then _gate.
    // Receive/topology callbacks hold only _gate and schedule work without acquiring the others.
    // Identity is the router's generation, not merely host:port. A replacement at the same
    // endpoint must not inherit the retired primary's subscription transport.
    private readonly Dictionary<RespireConnectionMultiplexer, PrimarySubscriptionConnection> _primaryConnections = [];
    private readonly HashSet<PrimarySubscriptionConnection> _askConnections = [];
    private readonly ByteRouteDictionary<PrimarySubscriptionConnection> _shardedOwners = new();
    private readonly HashSet<RespireEndpoint> _shardedRecoveryEndpoints = [];
    private readonly SemaphoreSlim _groupedPrimaryGate = new(1, 1);
    private TaskCompletionSource? _shardedRecovery;
    private bool _shardedRecoveryRequested;
    private bool _observingClusterTopology;
    private RespireReconnectLimitException? _shardedExhaustion;

    private sealed class PrimarySubscriptionConnection(RespireConnectionMultiplexer owner, RespireConnectionMultiplexer? askSource = null)
    {
        internal readonly RespireConnectionMultiplexer Owner = owner;
        internal readonly bool IsAskConnection = askSource is not null;
        // While a slot migrates, the router intentionally keeps the source as the slot owner.
        // Cleared under _gate once the router observes this target as the owner.
        internal RespireConnectionMultiplexer? AskSource = askSource;
        internal RespireConnection? Connection;
        internal readonly HashSet<RespireChannel> Confirmed = [];
        // Channels whose SUNSUBSCRIBE frame has not arrived. Concurrent unsubscribes can expect several. Only the receive
        // path removes one: a migration frame for one channel can complete another channel's command, whose own frame
        // must then still complete a command. A failed command closes the connection instead.
        internal readonly ByteRouteDictionary<bool> ExpectedUnsubscribes = new();
    }

    private bool IsClusterSharded(RespireSubscriptionKind kind)
        => kind == RespireSubscriptionKind.Sharded && core.Cluster is not null;

    private async ValueTask ActivateShardedAsync(RespireSubscription subscription, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCancellation.Token);

        try
        {
            await ActivateShardedCoreAsync(subscription, linked.Token, observation).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (CommandTimeoutCancellation.IsFromLinkedToken(error, cancellationToken, linked.Token))
        {
            throw new OperationCanceledException(error.Message, error, cancellationToken);
        }
    }

    private async ValueTask ActivateShardedCoreAsync(RespireSubscription subscription, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Recovery can hold the sharded control gate across an unanswered SSUBSCRIBE. New callers
        // must fail before joining that queue; recheck after acquisition for a racing episode.
        lock (_gate)
        {
            ThrowIfShardedAdmissionUnavailableLocked();
        }

        var group = await _shardedSubscribes.EnterAsync(cancellationToken).ConfigureAwait(false);
        var completed = false;

        try
        {
            if (group.Size == 1)
            {
                await ActivateShardedExclusiveAsync(subscription, cancellationToken, observation).ConfigureAwait(false);
                completed = true;
            }
            else
            {
                completed = await TryActivateShardedGroupedAsync(subscription, group, cancellationToken, observation)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            // Cleanup can wait for a stalled connection. A cancelled caller must not, and a retry queues behind it.
            await group.LeaveAsync(waitForCleanup: false).ConfigureAwait(false);
        }

        if (completed)
        {
            return;
        }

        // Redirects, rejections and unknown owners need the connections to themselves.
        await _shardedControlGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await ActivateShardedExclusiveAsync(subscription, cancellationToken, observation).ConfigureAwait(false);
        }
        finally { _shardedControlGate.Release(); }
    }

    private void AddShardedRoutes(RespireSubscription subscription)
    {
        lock (_gate)
        {
            ThrowIfShardedAdmissionUnavailableLocked();

            if (!_observingClusterTopology)
            {
                core.Cluster!.TopologyChanged += RequestShardedRecovery;
                _observingClusterTopology = true;
            }

            foreach (var name in subscription.Names)
            {
                AddRouteLocked(Routes(RespireSubscriptionKind.Sharded), name, subscription);
            }
        }
    }

    // Pipelines this subscription with the rest of its group when every channel has a known primary. Returns false after
    // undoing its routes when the exclusive path must activate the subscription, which then reports any error.
    private async ValueTask<bool> TryActivateShardedGroupedAsync(RespireSubscription subscription,
        SubscriptionControlQueue<PrimarySubscriptionConnection>.Group group, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation)
    {
        AddShardedRoutes(subscription);
        List<(PrimarySubscriptionConnection Primary, RespireChannel Name)> sent = [];

        try
        {
            foreach (var name in subscription.Names)
            {
                var knownOwner = core.Cluster!.GetKnownSlotOwner(ClusterHash.GetSlot(name.Span));
                var primary = knownOwner is null ? null
                    : await TryGetSharedPrimaryAsync(knownOwner, cancellationToken).ConfigureAwait(false);

                if (primary is null)
                {
                    UndoGroupedActivation();
                    return false;
                }

                var reusable = true;

                lock (_gate)
                {
                    if (!_shardedOwners.TryGetValue(name, out var current))
                    {
                        _shardedOwners.Add(name, primary);
                    }
                    else if (current.Confirmed.Contains(name) && current.Connection is { IsConnected: true }
                        && IsRouteOwnerCurrentLocked(current, knownOwner))
                    {
                        continue;
                    }
                    else
                    {
                        reusable = ReferenceEquals(current, primary);
                    }
                }

                if (!reusable)
                {
                    UndoGroupedActivation();
                    return false;
                }

                sent.Add((primary, name));
                await SendControlAsync(primary.Connection!, SubscribeVerb(RespireSubscriptionKind.Sharded), "SSUBSCRIBE",
                    name, cancellationToken, instrument: true, observation: observation).ConfigureAwait(false);
                group.MarkResponsive(primary);
                bool confirmed;

                lock (_gate)
                {
                    confirmed = primary.Confirmed.Contains(name);
                }

                if (!confirmed)
                {
                    // SUNSUBSCRIBE can follow the acknowledgement in the same socket read.
                    UndoGroupedActivation();
                    return false;
                }
            }

            return true;
        }
        catch (RespireServerException)
        {
            group.MarkResponsive(sent[^1].Primary);
            sent.RemoveAt(sent.Count - 1);
            UndoGroupedActivation();
            return false;
        }
        catch
        {
            subscription.Buffer.Complete();

            if (sent.Count != 0 && !cancellationToken.IsCancellationRequested)
            {
                group.MarkFailed(sent[^1].Primary);
            }

            UndoGroupedActivation();
            throw;
        }

        void UndoGroupedActivation()
        {
            var released = RemoveRoutes(subscription);

            lock (_gate)
            {
                foreach (var (_, name) in released)
                {
                    _shardedOwners.Remove(name);
                }
            }

            foreach (var (primary, name) in sent)
            {
                group.AddUncertain(primary, RespireSubscriptionKind.Sharded, name);
            }
        }
    }

    // Returns null when the primary cannot be reached, so the exclusive path can rediscover the slot's owner.
    private async ValueTask<PrimarySubscriptionConnection?> TryGetSharedPrimaryAsync(
        RespireConnectionMultiplexer owner, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_primaryConnections.TryGetValue(owner, out var existing) && existing.Connection is { IsConnected: true })
            {
                return existing;
            }
        }

        // Members of one group can need the same new connection. Other users of it are excluded by the control gate.
        await _groupedPrimaryGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return await GetPrimaryConnectionAsync(owner, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally { _groupedPrimaryGate.Release(); }
    }

    // Runs while the group still holds the sharded control gate, after every member has left.
    private async Task CleanUpShardedSubscribesAsync(SubscriptionControlQueue<PrimarySubscriptionConnection>.Group group)
    {
        if (group.Size == 1)
        {
            // The exclusive path cleans up after itself.
            return;
        }

        var (close, unsubscribe) = group.TakeCleanup();

        foreach (var primary in close)
        {
            await ClosePrimaryAsync(primary).ConfigureAwait(false);
        }

        HashSet<(PrimarySubscriptionConnection, RespireChannel)> released = [];

        lock (_gate)
        {
            foreach (var (primary, _, name) in unsubscribe)
            {
                // Another subscription may use the same channel.
                if (!_disposed && primary.Connection is { IsConnected: true }
                    && !Routes(RespireSubscriptionKind.Sharded).ContainsKey(name))
                {
                    released.Add((primary, name));
                }
            }
        }

        if (released.Count != 0)
        {
            using var timeout = CommandTimeoutCancellation.CreateForTimeout(
                CancellationToken.None, core.Options.CommandTimeout ?? core.Options.ConnectTimeout);
            // A failure closes the primary, which also clears the uncertain subscription.
            await Task.WhenAll(released.Select(entry =>
                SendShardedUnsubscribeAsync(entry.Item1, entry.Item2, timeout.Token).AsTask())).ConfigureAwait(false);
        }

        await CloseUnusedPrimariesAsync().ConfigureAwait(false);
    }

    // Caller owns _shardedControlGate with no other member of its group active.
    private async ValueTask ActivateShardedExclusiveAsync(RespireSubscription subscription, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation)
    {
        try
        {
            AddShardedRoutes(subscription);

            foreach (var name in subscription.Names)
            {
                await EnsureShardedRouteAsync(name, cancellationToken, recovering: false, observation).ConfigureAwait(false);
            }

            await CloseUnusedPrimariesAsync().ConfigureAwait(false);
        }
        catch (RespireServerException)
        {
            // A completed server rejection leaves FIFO state known. Undo accepted routes
            // without interrupting other subscriptions sharing their primary connection.
            subscription.Buffer.Complete();
            await ReleaseShardedRoutesAsync(RemoveRoutes(subscription)).ConfigureAwait(false);
            throw;
        }
        catch
        {
            subscription.Buffer.Complete();
            // A failed activation can have accepted a control command before cancellation.
            // Close its sockets instead of waiting for a second command on a stalled stream.
            var released = RemoveRoutes(subscription);
            HashSet<PrimarySubscriptionConnection> uncertain = [];

            lock (_gate)
            {
                foreach (var (_, name) in released)
                {
                    if (_shardedOwners.TryGetValue(name, out var owner))
                    {
                        uncertain.Add(owner);
                    }

                    _shardedOwners.Remove(name);
                }
            }

            foreach (var primary in uncertain)
            {
                await ClosePrimaryAsync(primary).ConfigureAwait(false);
            }

            throw;
        }
    }

    private void ThrowIfShardedAdmissionUnavailableLocked()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_shardedExhaustion is { } exhausted)
        {
            throw exhausted;
        }
        // Both configured and default recovery own the routes until their episode ends.
        if (_shardedRecovery is { Task.IsCompleted: false } recovery)
        {
            throw new PubSubRecoveryPendingException(
                "Sharded pub/sub recovery is in progress. Subscribe again after recovery completes.", recovery.Task);
        }
    }

    // Caller owns _shardedControlGate. Connections and acknowledgement state are published under
    // _gate so pushes, topology callbacks and disposal can safely race control commands.
    private async ValueTask EnsureShardedRouteAsync(RespireChannel name, CancellationToken cancellationToken, bool recovering,
        RespireTelemetry.ErrorObservation observation = default, int recoveryAttempts = 0)
    {
        var slot = ClusterHash.GetSlot(name.Span);
        var commandConnection = await core.Cluster!.GetConnectionAsync(slot, cancellationToken, discovery: null, observation).ConfigureAwait(false);

        lock (_gate)
        {
            // A confirmed ASK route stays valid while the router still names its migration
            // source (or, after migration, its target) as owner. Keep it instead of repeating
            // ASK on every recovery pass or duplicate subscription for the same channel.
            if (_shardedOwners.TryGetValue(name, out var existing) && existing.IsAskConnection
                && existing.Confirmed.Contains(name) && existing.Connection is { IsConnected: true }
                && IsRouteOwnerCurrentLocked(existing, commandConnection.Multiplexer))
            {
                return;
            }
        }

        RespireConnectionMultiplexer? askSource = null;
        ClusterRouter.DiscoveryRound? discovery = null;
        var discoveryPending = false;

        try
        {
            for (var redirect = 0; ; redirect++)
            {
                discoveryPending = true;
                var primary = askSource is not null
                    ? await CreatePrimaryConnectionAsync(commandConnection.Multiplexer!, askSource, cancellationToken).ConfigureAwait(false)
                    : await GetPrimaryConnectionAsync(commandConnection.Multiplexer!, cancellationToken).ConfigureAwait(false);
                discoveryPending = false;
                PrimarySubscriptionConnection? previous;

                lock (_gate)
                {
                    _shardedOwners.TryGetValue(name, out previous);

                    if (ReferenceEquals(previous, primary) && primary.Confirmed.Contains(name))
                    {
                        return;
                    }

                    if (previous is not null && !ReferenceEquals(previous, primary))
                    {
                        if (previous.Confirmed.Contains(name))
                        {
                            MarkShardedInterruptedLocked(name);
                        }

                        _shardedOwners.Remove(name);
                    }
                }

                if (previous is not null && !ReferenceEquals(previous, primary))
                {
                    await UnsubscribePrimaryAsync(previous, name, cancellationToken).ConfigureAwait(false);
                }

                lock (_gate)
                {
                    _shardedOwners.Remove(name);
                    _shardedOwners.Add(name, primary);
                }

                try
                {
                    await SendControlAsync(primary.Connection!, SubscribeVerb(RespireSubscriptionKind.Sharded), "SSUBSCRIBE",
                        name, cancellationToken, instrument: !recovering, primary.IsAskConnection, observation).ConfigureAwait(false);

                    lock (_gate)
                    {
                        // SUNSUBSCRIBE may follow the acknowledgement in the same socket read.
                        if (!primary.Confirmed.Contains(name))
                        {
                            throw new RespireConnectionException("Sharded subscription was removed before activation completed.");
                        }
                    }

                    return;
                }
                catch (RespireServerException error) when ((error.Code is RespireErrorCodes.Moved or RespireErrorCodes.Ask)
                    && redirect < ClusterRouter.RedirectLimit)
                {
                    if (!observation.IsEmpty)
                    {
                        if (observation.Attempts == 0)
                        {
                            observation.SetAttempts(recoveryAttempts);
                        }

                        observation.Handled(error);
                    }
                    else
                    {
                        RespireTelemetry.RecordError(error, internallyHandled: true, retryAttempts: redirect, endpoint: new(commandConnection.Host, commandConnection.Port));
                    }

                    core.Cluster.RecordRejection(ref discovery, primary.Connection!, error);
                    discoveryPending = true;
                    commandConnection = await core.Cluster.GetRedirectConnectionAsync(error, primary.Connection!, cancellationToken, slot, discovery, observation)
                        .ConfigureAwait(false);
                    discoveryPending = false;

                    if (primary.IsAskConnection)
                    {
                        await ClosePrimaryAsync(primary).ConfigureAwait(false);
                    }

                    askSource = error.Code == RespireErrorCodes.Ask ? primary.AskSource ?? primary.Owner : null;
                }
                catch (RespireServerException)
                {
                    if (primary.IsAskConnection)
                    {
                        await ClosePrimaryAsync(primary).ConfigureAwait(false);
                    }

                    lock (_gate)
                    {
                        if (_shardedOwners.TryGetValue(name, out var owner) && ReferenceEquals(owner, primary)
                            && !primary.Confirmed.Contains(name))
                        {
                            _shardedOwners.Remove(name);
                        }
                    }

                    throw;
                }
                catch
                {
                    // SendControlAsync may have written before cancellation or an observer
                    // failed. Only the completed server-error path above proves FIFO state.
                    await ClosePrimaryAsync(primary).ConfigureAwait(false);
                    throw;
                }
            }
        }
        catch (Exception error)
        {
            discovery?.RecordCommandFailure(error, discoveryPending, slot, callerToken: cancellationToken);

            if (recovering)
            {
                lock (_gate)
                {
                    _shardedRecoveryEndpoints.Add(new(commandConnection.Host, commandConnection.Port));
                }
            }

            throw;
        }
        finally { discovery?.Finish(); }
    }

    private async ValueTask<PrimarySubscriptionConnection> GetPrimaryConnectionAsync(
        RespireConnectionMultiplexer owner, CancellationToken cancellationToken)
    {
        PrimarySubscriptionConnection? previous;

        lock (_gate)
        {
            _primaryConnections.TryGetValue(owner, out previous);

            if (previous?.Connection is { IsConnected: true })
            {
                return previous;
            }
        }

        if (previous is not null)
        {
            await ClosePrimaryAsync(previous).ConfigureAwait(false);
        }

        return await CreatePrimaryConnectionAsync(owner, askSource: null, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<PrimarySubscriptionConnection> CreatePrimaryConnectionAsync(
        RespireConnectionMultiplexer owner, RespireConnectionMultiplexer? askSource, CancellationToken cancellationToken)
    {
        var primary = new PrimarySubscriptionConnection(owner, askSource);
        var options = core.CreateConnectionOptions((in RespValue value) => OnPrimaryPush(primary, in value));
        options = options with
        {
            MessagePushHandler = (in MessagePushFrame frame) => OnPrimaryMessagePush(primary, in frame),
            SubscriptionConfirmationHandler = (in RespValue value) => OnSubscriptionConfirmation(0, in value, primary),
            SubscriptionPushFilter = (in RespValue value, bool hasPendingResponse) => FilterPrimaryConfirmation(primary, in value, hasPendingResponse),
            // ASKING and SSUBSCRIBE occupy two FIFO slots on this dedicated connection, even
            // when the client allows only one in-flight command on its shared connections.
            MaxInflightCommands = primary.IsAskConnection ? Math.Max(2, options.MaxInflightCommands) : options.MaxInflightCommands,
        };
        primary.Connection = await RespireConnection.ConnectAsync(owner.Host, owner.Port, options, core.Logger, cancellationToken)
            .ConfigureAwait(false);
        StartKeepAlive(primary.Connection);

        lock (_gate)
        {
            if (primary.IsAskConnection)
            {
                _askConnections.Add(primary);
            }
            else
            {
                _primaryConnections.Add(owner, primary);
            }
        }

        _ = WatchPrimaryAsync(primary);
        return primary;
    }

    private void OnPrimaryPush(PrimarySubscriptionConnection primary, in RespValue value)
    {
        var elements = value.AsArray();

        if (elements.Length >= 3 && elements[0].AsSpan().SequenceEqual("smessage"u8))
        {
            DeliverPrimary(primary, elements[1].AsSpan(), elements[2].AsSpan());
        }
    }

    /// <summary>The in-place counterpart of <see cref="OnPrimaryPush"/>.</summary>
    private void OnPrimaryMessagePush(PrimarySubscriptionConnection primary, in MessagePushFrame frame)
    {
        if (frame.Kind == MessagePushKind.ShardedMessage)
        {
            DeliverPrimary(primary, frame.Route, frame.Payload);
        }
    }

    private bool FilterPrimaryConfirmation(PrimarySubscriptionConnection primary, in RespValue value, bool hasPendingResponse)
    {
        var elements = value.AsArray();

        if (elements.Length < 3 || !elements[0].AsSpan().SequenceEqual("sunsubscribe"u8))
        {
            return false;
        }

        lock (_gate)
        {
            // The expectation is installed before sending. A migration push can race ahead
            // of FIFO acceptance; keep the expectation for the eventual command reply.
            if (hasPendingResponse && primary.ExpectedUnsubscribes.TryGetValue(elements[1].AsSpan(), out var expected, out _))
            {
                // Redis does not distinguish a same-channel migration confirmation from
                // our reply. Either confirms removal; consume one FIFO slot, then filter
                // any duplicate so it cannot complete the next control command.
                primary.ExpectedUnsubscribes.Remove(expected);
                primary.Confirmed.Remove(expected);
                return false;
            }

            if (_shardedOwners.TryGetValue(elements[1].AsSpan(), out var name, out var owner)
                && ReferenceEquals(owner, primary))
            {
                primary.Confirmed.Remove(name);
                MarkShardedInterruptedLocked(name);
                RequestShardedRecoveryLocked(primary);
            }
        }

        return true;
    }

    // Keep generation validation on the sharded receive path. The existing regular Deliver
    // method retains its epoch-only path and signature, avoiding generation branches on
    // regular dispatch. Sharded ownership and confirmation are mutable gate state, so this path
    // still enqueues under _gate; both paths notify drops outside it.
    private void DeliverPrimary(PrimarySubscriptionConnection primary, ReadOnlySpan<byte> channel, ReadOnlySpan<byte> payload)
    {
        List<(RespireSubscription Subscription, RespireSubscriptionGap Gap)>? drops = null;

        lock (_gate)
        {
            if (_disposed || !Routes(RespireSubscriptionKind.Sharded).TryGetValue(channel, out var name, out var targets)
                || !_shardedOwners.TryGetValue(name, out var owner) || !ReferenceEquals(owner, primary)
                || !primary.Confirmed.Contains(name))
            {
                return;
            }

            // _gate already orders this write against ownership changes and recovery markers.
            var unversioned = 0L;
            EnqueueMessage(targets, name, null, payload, ref unversioned, 0, ref drops);
        }

        RespireTelemetry.RecordReceivedMessage(sharded: true);

        if (drops is not null)
        {
            foreach (var (subscription, gap) in drops)
            {
                subscription.NotifyDrop(gap);
            }
        }
    }

    private void MarkShardedInterruptedLocked(RespireChannel name)
    {
        if (_disposed || !Routes(RespireSubscriptionKind.Sharded).TryGetValue(name, out var subscriptions))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;

        foreach (var subscription in subscriptions)
        {
            if (!_interrupted.TryGetValue(subscription, out var targets))
            {
                _interrupted.Add(subscription, targets = []);
            }

            targets.TryAdd(name, now);
        }
    }

    private async Task WatchPrimaryAsync(PrimarySubscriptionConnection primary)
    {
        try
        {
            await primary.Connection!.Closed.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // A faulted receive loop still requires recovery. Observe its failure even when
            // a user logger throws, so the detached watcher cannot fault without a consumer.
            try
            {
                core.Logger?.ShardedSubscriptionReceiveFailed(error);
            }
            catch { /* A user logger must not prevent recovery after a receive failure. */ }
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var affected = false;

            foreach (var name in _shardedOwners.Names)
            {
                if (_shardedOwners.TryGetValue(name, out var owner) && ReferenceEquals(owner, primary))
                {
                    MarkShardedInterruptedLocked(name);
                    affected = true;
                }
            }

            primary.Confirmed.Clear();

            if (affected)
            {
                RequestShardedRecoveryLocked(primary);
            }
        }
    }

    private async ValueTask UnsubscribePrimaryAsync(PrimarySubscriptionConnection primary, RespireChannel name,
        CancellationToken cancellationToken, bool observeDeadlineCancellation = false)
    {
        lock (_gate)
        {
            if (primary.Connection is not { IsConnected: true } || !primary.Confirmed.Contains(name))
            {
                return;
            }

        }

        await SendShardedUnsubscribeAsync(primary, name, cancellationToken, observeDeadlineCancellation).ConfigureAwait(false);
    }

    private async ValueTask SendShardedUnsubscribeAsync(PrimarySubscriptionConnection primary, RespireChannel name,
        CancellationToken cancellationToken, bool observeDeadlineCancellation = false)
    {
        lock (_gate)
        {
            if (!primary.ExpectedUnsubscribes.ContainsKey(name))
            {
                primary.ExpectedUnsubscribes.Add(name, true);
            }
        }

        try
        {
            await SendControlAsync(primary.Connection!, UnsubscribeVerb(RespireSubscriptionKind.Sharded), "SUNSUBSCRIBE", name,
                cancellationToken, instrument: true, observeDeadlineCancellation: observeDeadlineCancellation).ConfigureAwait(false);
        }
        catch (Exception error) when (error is RespireException or OperationCanceledException)
        {
            try
            {
                core.Logger?.ShardedSubscriptionCloseFailed(primary.Owner.Host, primary.Owner.Port, error);
            }
            catch { /* A user logger must not prevent uncertain socket cleanup. */ }

            await ClosePrimaryAsync(primary).ConfigureAwait(false);
        }
    }

    private async ValueTask ReleaseShardedRoutesAsync(List<(RespireSubscriptionKind Kind, RespireChannel Name)> released)
    {
        await UnsubscribeShardedRoutesAsync(released).ConfigureAwait(false);
        await CloseUnusedPrimariesAsync().ConfigureAwait(false);
    }

    private async ValueTask UnsubscribeShardedRoutesAsync(List<(RespireSubscriptionKind Kind, RespireChannel Name)> released)
    {
        foreach (var (_, name) in released)
        {
            PrimarySubscriptionConnection? primary;

            lock (_gate)
            {
                _shardedOwners.TryGetValue(name, out primary);
                _shardedOwners.Remove(name);
            }

            if (primary is not null && !_disposed)
            {
                // Bounded even when command timeouts are disabled: an unanswered SUNSUBSCRIBE closes the primary.
                using var timeout = CommandTimeoutCancellation.CreateForTimeout(_lifetimeCancellation.Token, ControlTimeout);
                await UnsubscribePrimaryAsync(primary, name, timeout.Token, observeDeadlineCancellation: true)
                    .ConfigureAwait(false);
            }
        }
    }

    private async ValueTask CloseUnusedPrimariesAsync()
    {
        HashSet<PrimarySubscriptionConnection> unused;

        lock (_gate)
        {
            unused = [.. _primaryConnections.Values, .. _askConnections];

            // Stop once every connection has a route. There can be far more routes than connections.
            foreach (var used in _shardedOwners.Values)
            {
                unused.Remove(used);

                if (unused.Count == 0)
                {
                    return;
                }
            }
        }

        foreach (var primary in unused)
        {
            await ClosePrimaryAsync(primary).ConfigureAwait(false);
        }
    }

    private async ValueTask ClosePrimaryAsync(PrimarySubscriptionConnection primary)
    {
        lock (_gate)
        {
            if (_primaryConnections.TryGetValue(primary.Owner, out var current) && ReferenceEquals(current, primary))
            {
                _primaryConnections.Remove(primary.Owner);
            }

            _askConnections.Remove(primary);

            foreach (var name in primary.Confirmed)
            {
                if (_shardedOwners.TryGetValue(name, out var owner) && ReferenceEquals(owner, primary))
                {
                    MarkShardedInterruptedLocked(name);
                }
            }

            primary.Confirmed.Clear();
        }

        if (primary.Connection is { } connection)
        {
            await ObserveAbandonedConnectionAsync(connection.DisposeAsync().AsTask()).ConfigureAwait(false);
        }
    }

    private void InterruptPrimaryConnections(List<Task> disposals)
    {
        PrimarySubscriptionConnection[] primaries;

        lock (_gate)
        {
            primaries = _primaryConnections.Values.Concat(_askConnections).ToArray();
            _primaryConnections.Clear();
            _askConnections.Clear();
            _shardedOwners.Clear();

            foreach (var primary in primaries)
            {
                primary.Confirmed.Clear();
            }
        }

        foreach (var primary in primaries)
        {
            if (primary.Connection is { } connection)
            {
                disposals.Add(connection.DisposeAsync().AsTask());
            }
        }
    }

    private void RequestShardedRecovery()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            foreach (var name in _shardedOwners.Names)
            {
                if (_shardedOwners.TryGetValue(name, out var primary)
                    && primary.Confirmed.Contains(name)
                    && !IsRouteOwnerCurrentLocked(primary, core.Cluster!.GetKnownSlotOwner(ClusterHash.GetSlot(name.Span))))
                {
                    MarkShardedInterruptedLocked(name);
                    RequestShardedRecoveryLocked(primary);
                }
            }
        }
    }

    private void RequestShardedRecovery(long topologyVersion, RespireEndpoint[] endpoints, bool authoritative)
        => RequestShardedRecovery();

    // An ASK route intentionally differs from the router's slot owner until migration
    // completes, so its migration source also counts as current. Once the router names the
    // target, forget the source so a later move back to it starts recovery.
    private static bool IsRouteOwnerCurrentLocked(PrimarySubscriptionConnection primary, RespireConnectionMultiplexer? knownOwner)
    {
        if (ReferenceEquals(primary.Owner, knownOwner))
        {
            primary.AskSource = null;
            return true;
        }

        return primary.AskSource is { } source && ReferenceEquals(source, knownOwner);
    }

    private void RequestShardedRecoveryLocked(PrimarySubscriptionConnection primary)
    {
        if (_disposed || _shardedExhaustion is not null || !Routes(RespireSubscriptionKind.Sharded).Names.Any())
        {
            return;
        }

        _shardedRecoveryEndpoints.Add(new(primary.Owner.Host, primary.Owner.Port));
        _shardedRecoveryRequested = true;

        if (_shardedRecovery is { Task.IsCompleted: false })
        {
            return;
        }

        var drained = _shardedRecovery = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Reserve the task before starting work: synchronous event-handler disposal can join
        // recovery without waiting for the dispatcher that invoked that handler.
        ThreadPool.UnsafeQueueUserWorkItem(static state => _ = state.Hub.RecoverShardedAsync(state.Drained),
            (Hub: this, Drained: drained), preferLocal: false);
    }

    private async Task RecoverShardedAsync(TaskCompletionSource drained)
    {
        var cancellationToken = _lifetimeCancellation.Token;
        var policy = core.Options.ReconnectPolicy;
        var attempt = 0;
        Exception? failure = null;

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (attempt < int.MaxValue)
                {
                    attempt++;
                }

                var delay = policy?.GetDelay(attempt) ?? (attempt == 1 ? TimeSpan.Zero
                    : TimeSpan.FromMilliseconds(Math.Min(250 * Math.Pow(2, Math.Min(attempt - 2, 5)), 5000)));
                RespireEndpoint[] affected;

                lock (_gate)
                {
                    affected = _shardedRecoveryEndpoints.ToArray();
                }

                foreach (var endpoint in affected)
                {
                    QueueConfiguredState(endpoint, RespireConnectionState.Reconnecting, failure, attempt, delay, clusterSharded: true);
                }

                await Task.Delay(delay, _recoveryClock, cancellationToken).ConfigureAwait(false);
                await _shardedControlGate.WaitAsync(cancellationToken).ConfigureAwait(false);

                try
                {
                    RespireChannel[] names;

                    lock (_gate)
                    {
                        _shardedRecoveryRequested = false;
                        names = Routes(RespireSubscriptionKind.Sharded).Names.ToArray();
                    }

                    failure = null;
                    HashSet<RespireConnectionMultiplexer> unavailable = [];
                    await PipelineShardedRoutesAsync(names, cancellationToken).ConfigureAwait(false);

                    // Routes the pipelined pass restored return at once. This handles redirects, rejections, moved
                    // routes and unavailable primaries, one route at a time.
                    foreach (var name in names)
                    {
                        var knownOwner = core.Cluster!.GetKnownSlotOwner(ClusterHash.GetSlot(name.Span));

                        if (failure is not null && knownOwner is not null && unavailable.Contains(knownOwner))
                        {
                            // This pass already failed on the route's primary, so it will be retried. Do not spend a
                            // connection attempt on every remaining route of that primary.
                            continue;
                        }

                        var owner = DispatchResponseSource<bool>.Start();
                        var observation = owner.Observation;

                        try
                        {
                            await EnsureShardedRouteAsync(name, cancellationToken, recovering: true, observation,
                                recoveryAttempts: attempt - 1).ConfigureAwait(false);
                        }
                        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                        {
                            if (ShouldObserveHandled())
                            {
                                // Detached recovery owns an internal attempt, separate from activation.
                                // Redirects already increment this owner before a terminal rejection.
                                observation.SetAttempts(Math.Max(observation.Attempts, attempt - 1));
                                observation.Handled(error);
                            }

                            failure ??= error;

                            if (error is not RespireServerException && knownOwner is not null)
                            {
                                unavailable.Add(knownOwner);
                            }

                            lock (_gate)
                            {
                                if (_shardedOwners.TryGetValue(name, out var primary))
                                {
                                    _shardedRecoveryEndpoints.Add(new(primary.Owner.Host, primary.Owner.Port));
                                }
                            }
                        }
                        finally { owner.CompleteInternal(); }
                    }
                    // An unexpected cleanup failure counts as a failed attempt. Ending the loop
                    // here would leave interrupted routes and unhealthy endpoints unrecovered.
                    try
                    {
                        await CloseUnusedPrimariesAsync().ConfigureAwait(false);
                    }
                    catch (Exception error) when (!cancellationToken.IsCancellationRequested) { failure ??= error; }

                    if (failure is not null && policy?.IsExhausted(attempt) == true)
                    {
                        ExhaustShardedRecovery(failure, attempt);
                        await CloseUnusedPrimariesAsync().ConfigureAwait(false);
                        return;
                    }

                    lock (_reconnectStateGate)
                    {
                        lock (_gate)
                        {
                            if (failure is null && !_shardedRecoveryRequested)
                            {
                                // Retain even removed owners until this terminal notification clears
                                // their previously published health state; then discard the episode.
                                foreach (var endpoint in _shardedRecoveryEndpoints)
                                {
                                    QueueConfiguredState(endpoint, RespireConnectionState.Connected, null, attempt, clusterSharded: true);
                                }

                                _shardedRecoveryEndpoints.Clear();
                                drained.TrySetResult();
                                return;
                            }
                        }
                    }

                    if (failure is null)
                    {
                        attempt = 0;
                    }
                    else
                    {
                        try
                        {
                            core.Logger?.ShardedSubscriptionRecoveryFailed(attempt, failure);
                        }
                        catch { /* A user logger must not terminate the detached recovery loop. */ }
                    }
                }
                finally { _shardedControlGate.Release(); }
                // Successful passes can be superseded by topology callbacks even when
                // every await completes synchronously. Yield after releasing the control
                // gate before starting another immediate pass; retain the retry policy.
                if (failure is null)
                {
                    await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_disposed) { }
        finally { lock (_gate) { drained.TrySetResult(); } }
    }

    // Caller owns _shardedControlGate. Sends SSUBSCRIBE in bounded pipelined windows for interrupted routes whose
    // primary is known, then leaves everything else to EnsureShardedRouteAsync. That includes failures here: it repeats
    // the command, follows redirects and reports the error, so this pass reports none.
    private async Task PipelineShardedRoutesAsync(RespireChannel[] names, CancellationToken cancellationToken)
    {
        List<(RespireChannel Name, RespireConnectionMultiplexer Owner)> pending = [];

        lock (_gate)
        {
            foreach (var name in names)
            {
                // A route still confirmed on another connection, or on an ASK target, needs the ordered path.
                if (core.Cluster!.GetKnownSlotOwner(ClusterHash.GetSlot(name.Span)) is { } owner
                    && (!_shardedOwners.TryGetValue(name, out var current)
                        || (!current.IsAskConnection && !current.Confirmed.Contains(name))))
                {
                    pending.Add((name, owner));
                }
            }
        }

        // A single route gains nothing from a separate pass.
        if (pending.Count < 2)
        {
            return;
        }

        HashSet<RespireConnectionMultiplexer> failed = [];

        var window = RecoveryWindow;

        for (var start = 0; start < pending.Count; start += window)
        {
            List<Task<RespireConnectionMultiplexer?>> acknowledgements = [];

            foreach (var (name, owner) in pending.Skip(start).Take(window))
            {
                if (failed.Contains(owner))
                {
                    continue;
                }

                PrimarySubscriptionConnection primary;

                try
                {
                    primary = await GetPrimaryConnectionAsync(owner, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    failed.Add(owner);
                    continue;
                }

                lock (_gate)
                {
                    _shardedOwners.Remove(name);
                    _shardedOwners.Add(name, primary);
                }

                acknowledgements.Add(SubscribePipelinedAsync(name, primary));
            }

            foreach (var unusable in await Task.WhenAll(acknowledgements).ConfigureAwait(false))
            {
                if (unusable is not null)
                {
                    failed.Add(unusable);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        // Returns the primary's owner when its connection can no longer be used.
        async Task<RespireConnectionMultiplexer?> SubscribePipelinedAsync(RespireChannel name, PrimarySubscriptionConnection primary)
        {
            var owner = DispatchResponseSource<bool>.Start();

            try
            {
                await SendControlAsync(primary.Connection!, SubscribeVerb(RespireSubscriptionKind.Sharded), "SSUBSCRIBE",
                    name, cancellationToken, instrument: false, observation: owner.Observation).ConfigureAwait(false);
                return null;
            }
            catch (RespireServerException)
            {
                // The rejection completed, so the connection stays usable for the other routes.
                lock (_gate)
                {
                    if (_shardedOwners.TryGetValue(name, out var current) && ReferenceEquals(current, primary)
                        && !primary.Confirmed.Contains(name))
                    {
                        _shardedOwners.Remove(name);
                    }
                }

                return null;
            }
            catch (Exception)
            {
                // The command may have been written. Close the socket to clear the uncertain subscription.
                await ClosePrimaryAsync(primary).ConfigureAwait(false);
                return primary.Owner;
            }
            finally { owner.CompleteInternal(); }
        }
    }

    private void ExhaustShardedRecovery(Exception failure, int attempt)
    {
        lock (_reconnectStateGate)
        {
            if (_disposed)
            {
                return;
            }

            lock (_gate)
            {
                _shardedExhaustion = new RespireReconnectLimitException(
                    $"Sharded pub/sub recovery exhausted {attempt} attempts. Recreate the client to subscribe again.");

                foreach (var subscription in Routes(RespireSubscriptionKind.Sharded).Values.SelectMany(static list => list).Distinct())
                {
                    _interrupted.Remove(subscription);
                    subscription.CompleteFromReconnectExhaustion();
                }

                Routes(RespireSubscriptionKind.Sharded).Clear();
                _shardedOwners.Clear();

                foreach (var endpoint in _shardedRecoveryEndpoints)
                {
                    QueueConfiguredState(endpoint, RespireConnectionState.Disconnected, failure, attempt, exhausted: true, clusterSharded: true);
                }

                _shardedRecoveryEndpoints.Clear();
            }
        }
    }
}
