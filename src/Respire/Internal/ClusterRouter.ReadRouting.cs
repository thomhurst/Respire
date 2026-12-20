using Microsoft.Extensions.Logging;
using Respire.Infrastructure;
using Respire.Networking;

namespace Respire.Internal;

/// <summary>
/// Read routing for <see cref="RespireReadFrom"/> policies: replica selection, the preferred-role
/// fallbacks, and replica route refresh after redirects and on revalidation.
/// </summary>
internal sealed partial class ClusterRouter
{
    private long _replicaRefreshWarningNotBefore;
    // Coverage marker only. Unknown-slot refresh state belongs to the coordinator below.
    private readonly ClusterReplicaSet _unknownReplicaRoutes = new([], TimeSpan.Zero);
    private readonly ClusterReplicaDiscovery _unknownReplicaDiscovery;

    private bool HasReplicaCoverage(int slot)
        => GetKnownReplicas(slot) is { } routes && !ReferenceEquals(routes, _unknownReplicaRoutes);

    internal ValueTask<RespireConnection> GetReadConnectionAsync(
        int? slot, RespireReadFrom readFrom, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation, DiscoveryRound? discovery = null,
        string? preferredZone = null, HashSet<RespireConnectionMultiplexer>? excluded = null)
    {
        if (readFrom == RespireReadFrom.Primary || slot is null)
        {
            return GetConnectionAsync(slot, cancellationToken, discovery, observation);
        }

        if (discovery is null && excluded is null && preferredZone is null
            && !cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0
            && TryGetReadyReadConnection(slot.Value, readFrom) is { } ready)
        {
            if (!observation.IsEmpty && readFrom != RespireReadFrom.PrimaryPreferred)
            {
                // The replica selector names its candidate for error telemetry; keep that here.
                observation.UseEndpoint(ready.Multiplexer?.ActiveConnectionEndpoint, cancellationToken);
            }

            return new(ready);
        }

        // Role fallback narrows eligibility to replicas, but redirects and pool replacement
        // must still rank those replicas by the original client's configured zone.
        if (readFrom == RespireReadFrom.Replica && preferredZone is not null)
        {
            return GetReplicaConnectionAsync(slot.Value, cancellationToken, lastError: null, discovery, observation, RespireReadFrom.AzAffinity, excluded);
        }

        return GetReadConnectionWithPolicyAsync(slot.Value, readFrom, cancellationToken, discovery, excluded, observation);
    }

    /// <summary>
    /// Returns a connected read connection for <paramref name="slot"/> without awaiting, or null
    /// when the read needs the asynchronous selector.
    /// </summary>
    /// <remarks>
    /// Throws only for cancellation or disposal, before any selection, so a throwing call takes no
    /// round-robin ticket. Every other miss returns null and leaves the cursor where it was.
    /// </remarks>
    internal RespireConnection? TryAcquireReadyReadConnection(int? slot, RespireReadFrom readFrom, CancellationToken cancellationToken)
    {
        if (readFrom == RespireReadFrom.Primary || slot is null)
        {
            return TryAcquireReadyConnection(slot, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return TryGetReadyReadConnection(slot.Value, readFrom);
    }

    // Serves the warm Replica, ReplicaPreferred and PrimaryPreferred reads that the asynchronous
    // selector would answer on its first candidate without awaiting: the slot's replica routes are
    // known and the round-robin candidate (or, for PrimaryPreferred, the owner) is connected and
    // not retired. Latency bands, availability-zone ranking and Nearest keep their selectors, and
    // any miss falls back to the full selector, which then connects, fails over or refreshes.
    private RespireConnection? TryGetReadyReadConnection(int slot, RespireReadFrom readFrom)
    {
        if (readFrom == RespireReadFrom.PrimaryPreferred)
        {
            return TryGetReadyConnection(slot);
        }

        if (readFrom is not (RespireReadFrom.Replica or RespireReadFrom.ReplicaPreferred)
            || _options.ReplicaLatencyTolerance is not null
            || GetKnownReplicas(slot) is not { } routes)
        {
            return null;
        }

        var nodes = routes.Nodes;

        if (nodes.Length == 0)
        {
            // Also the unknown-coverage marker: discovery belongs to the selector.
            return null;
        }

        var index = routes.NextStart(out var ticket);
        var node = nodes[index];
        RespireConnection? connection = null;

        if (node is { IsConnected: true, IsRetired: false })
        {
            try
            {
                connection = node.GetConnection(slot);
            }
            catch (Exception error) when (error is RespireConnectionException or RespireConnectionRetiredException)
            {
                // The node changed after the check above. The selector owns its failover.
            }
        }

        if (connection is null)
        {
            // Return the ticket so the selector starts at this same candidate, then visits the
            // rest in its usual order, exactly as if the ready path had not run.
            routes.ReturnStart(ticket);
            return null;
        }
        // Healthy reads do not redirect; background revalidation discovers promotions.
        // RefreshReplicaRoutesAsync catches and logs every refresh failure.
        if (routes.IsDueForRevalidation)
        {
            _ = JoinReplicaRefresh(routes, slot);
        }

        return connection;
    }

    /// <summary>Selects a replacement after retirement, keeping the primary path's retry loop.</summary>
    internal ValueTask<RespireConnection> GetReadReplacementConnectionAsync(
        int? slot, RespireReadFrom readFrom, CancellationToken cancellationToken, DiscoveryRound? discovery, RespireTelemetry.ErrorObservation observation,
        string? preferredZone = null, RespireReadFrom? snapshotReadFrom = null)
    {
        if (readFrom == RespireReadFrom.Primary || slot is null)
        {
            return GetReplacementConnectionAsync(null, slot, null, cancellationToken, discovery, observation, preferredZone);
        }

        return GetReadRetryConnectionAsync(slot.Value, readFrom, cancellationToken, discovery, observation, preferredZone, snapshotReadFrom);
    }

    private ValueTask<RespireConnection> GetReadRetryConnectionAsync(
        int slot, RespireReadFrom readFrom, CancellationToken cancellationToken, DiscoveryRound? discovery,
        RespireTelemetry.ErrorObservation observation, string? preferredZone, RespireReadFrom? snapshotReadFrom,
        HashSet<RespireConnectionMultiplexer>? excluded = null)
    {
        // A role switch narrows eligibility, while the diagnostic retains the logical read's policy.
        if (readFrom == RespireReadFrom.Replica && snapshotReadFrom is not null)
        {
            return GetReplicaConnectionAsync(slot, cancellationToken, null, discovery, observation,
                preferredZone is null ? RespireReadFrom.Replica : RespireReadFrom.AzAffinity,
                excluded: excluded, snapshotReadFrom: snapshotReadFrom);
        }

        return GetReadConnectionAsync(slot, readFrom, cancellationToken, observation, discovery, preferredZone, excluded);
    }

    private async ValueTask<RespireConnection> GetReadConnectionWithPolicyAsync(
        int slot, RespireReadFrom readFrom, CancellationToken cancellationToken, DiscoveryRound? discovery,
        HashSet<RespireConnectionMultiplexer>? excluded, RespireTelemetry.ErrorObservation observation)
    {
        if (readFrom == RespireReadFrom.Nearest)
        {
            return await GetNearestReadConnectionAsync(slot, cancellationToken, discovery, observation, excluded: excluded).ConfigureAwait(false);
        }

        if (readFrom is RespireReadFrom.PrimaryPreferred)
        {
            try
            {
                return await GetPrimaryReadConnectionAsync(slot, readFrom, cancellationToken, discovery, observation, excluded).ConfigureAwait(false);
            }
            catch (Exception error) when (IsReadCandidateFailure(error, cancellationToken))
            {
                ReadEndpointRouter.RecordCandidateFailure(observation, error, observation.Endpoint);
                return await GetReplicaConnectionAsync(slot, cancellationToken, error, discovery, observation, readFrom, excluded).ConfigureAwait(false);
            }
        }

        try
        {
            return await GetReplicaConnectionAsync(slot, cancellationToken, lastError: null, discovery: discovery, observation, readFrom, excluded).ConfigureAwait(false);
        }
        catch (Exception error) when (ReadFallbackPolicy.AllowsPrimaryFallback(readFrom)
            && IsReadCandidateFailure(error, cancellationToken))
        {
            return await GetPrimaryReadConnectionAsync(slot, readFrom, cancellationToken, discovery, observation, excluded).ConfigureAwait(false);
        }
    }

    private async ValueTask<ClusterReplicaSet?> GetReplicaRoutesAsync(int slot, CancellationToken cancellationToken)
    {
        while (true)
        {
            var routes = GetKnownReplicas(slot);

            if (routes is not null && !ReferenceEquals(routes, _unknownReplicaRoutes))
            {
                return routes;
            }
            // Persistently uncovered slots can require sequential rounds; another slot's partial
            // reply must not consume this slot's independent coverage attempt (#731).
            var attempt = await _unknownReplicaDiscovery.DiscoverAsync(slot, cancellationToken).ConfigureAwait(false);
            routes = GetKnownReplicas(slot);

            if (routes is not null && !ReferenceEquals(routes, _unknownReplicaRoutes))
            {
                return routes;
            }
            // An owner change can invalidate discovery after it returns. Only a still-valid
            // uncovered attempt may fail this read; otherwise obtain fresh coverage.
            if (_unknownReplicaDiscovery.IsCurrent(slot, attempt))
            {
                return null;
            }
        }
    }

    private async ValueTask<RespireConnection> GetPrimaryReadConnectionAsync(
        int slot, RespireReadFrom readFrom, CancellationToken cancellationToken, DiscoveryRound? discovery, RespireTelemetry.ErrorObservation observation,
        HashSet<RespireConnectionMultiplexer>? excluded = null)
    {
        if (excluded is not null && GetKnownSlotOwner(slot) is { } current && excluded.Contains(current))
        {
            throw new RespireConnectionException("The primary dedicated connection candidate already failed.") { Endpoint = current.ActiveConnectionEndpoint };
        }

        var primary = await GetConnectionAsync(slot, cancellationToken, discovery, observation).ConfigureAwait(false);

        if (primary.Multiplexer is { } selected && excluded?.Contains(selected) == true)
        {
            throw new RespireConnectionException("The primary dedicated connection candidate already failed.") { Endpoint = new(primary.Host, primary.Port) };
        }

        return ReadFallbackPolicy.UsesAvailabilityZone(readFrom)
            && primary.Multiplexer is { } owner && _options.ClientAvailabilityZone is { } zone
            ? owner.GetConnectionForZone(zone, slot) : primary;
    }

    private ValueTask<RespireConnection> GetReplicaConnectionAsync(
        int slot, CancellationToken cancellationToken, Exception? lastError, DiscoveryRound? discovery, RespireTelemetry.ErrorObservation observation,
        RespireReadFrom readFrom = RespireReadFrom.Replica, HashSet<RespireConnectionMultiplexer>? excluded = null,
        RespireReadFrom? snapshotReadFrom = null)
    {
        // Dispatch before entering either state machine so opt-in sampling does not enlarge
        // the default route's state or add another await to a completed replica selection.
        return _options.ReplicaLatencyTolerance is not null
            ? GetNearestReadConnectionAsync(slot, cancellationToken, discovery, observation,
                previousFailure: lastError, excluded: excluded, readFrom: readFrom, snapshotReadFrom: snapshotReadFrom)
            : GetReplicaConnectionWithoutLatencyBandAsync(slot, cancellationToken, lastError, discovery, observation, readFrom, excluded);
    }

    private async ValueTask<RespireConnection> GetReplicaConnectionWithoutLatencyBandAsync(
        int slot, CancellationToken cancellationToken, Exception? lastError, DiscoveryRound? discovery,
        RespireTelemetry.ErrorObservation observation, RespireReadFrom readFrom,
        HashSet<RespireConnectionMultiplexer>? excluded)
    {
        var routes = await GetReplicaRoutesAsync(slot, cancellationToken).ConfigureAwait(false);

        var attempted = 0;
        ClusterReplicaSet? tried = null;

        for (var round = 0; routes is not null; round++)
        {
            // A refresh that reports the same routes keeps the same set. Retrying it would only
            // repeat the failures just observed, so only a changed set gets a second attempt.
            if (!ReferenceEquals(routes, tried) && routes.Nodes.Length > 0)
            {
                tried = routes;
                var selection = await TrySelectReplicaAsync(routes, slot, cancellationToken, discovery, readFrom, excluded, observation).ConfigureAwait(false);
                attempted += selection.Attempted;
                lastError = ConnectionFailures.Combine(lastError, selection.LastError);

                if (selection.Connection is { } connection)
                {
                    return connection;
                }
            }

            if (round > 0)
            {
                break;
            }
            // Empty or exhausted routes refresh at most once per interval for this range. Callers
            // that arrive while a refresh runs wait for it instead of failing against stale routes.
            var refresh = JoinReplicaRefresh(routes, slot);

            if (refresh is not null)
            {
                await refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            var current = GetKnownReplicas(slot);
            // A fast refresh can finish and retire the selected node before selection fails.
            // Its old range is throttled, but the already-published replacement still gets
            // the same bounded second selection attempt as an in-flight refresh.
            if (refresh is null && ReferenceEquals(current, routes))
            {
                break;
            }

            routes = current;
        }

        var detail = attempted == 0 ? "no replica available" : "no healthy replica";
        var message = $"Redis Cluster slot {slot} has {detail} for read routing.";
        throw lastError is null
            ? new RespireConnectionException(message) { HasAmbiguousEndpoint = true }
            : new RespireConnectionException(message, lastError) { HasAmbiguousEndpoint = true };
    }

    private ValueTask<(RespireConnection? Connection, Exception? LastError, int Attempted)> TrySelectReplicaAsync(
        ClusterReplicaSet routes, int slot, CancellationToken cancellationToken, DiscoveryRound? discovery,
        RespireReadFrom readFrom, HashSet<RespireConnectionMultiplexer>? excluded, RespireTelemetry.ErrorObservation observation,
        RespireConnection? excludedPeer = null)
    {
        return _options.ReplicaLatencyTolerance is not null
            ? TrySelectReplicaWithLatencyBandAsync(routes, slot, cancellationToken, discovery, readFrom, excluded, observation, excludedPeer)
            : TrySelectReplicaWithoutLatencyBandAsync(routes, slot, cancellationToken, discovery, readFrom, excluded, observation, excludedPeer);
    }

    private async ValueTask<(RespireConnection? Connection, Exception? LastError, int Attempted)> TrySelectReplicaWithLatencyBandAsync(
        ClusterReplicaSet routes, int slot, CancellationToken cancellationToken, DiscoveryRound? discovery,
        RespireReadFrom readFrom, HashSet<RespireConnectionMultiplexer>? excluded, RespireTelemetry.ErrorObservation observation,
        RespireConnection? excludedPeer)
    {
        try
        {
            var selected = await GetNearestReadConnectionAsync(slot, cancellationToken, discovery, observation,
                excluded: excluded, readFrom: readFrom,
                excludedPeer: excludedPeer).ConfigureAwait(false);
            return (selected, null, routes.Nodes.Length);
        }
        catch (Exception error) when (IsReadCandidateFailure(error, cancellationToken))
        {
            return (null, error, routes.Nodes.Length);
        }
    }

    private async ValueTask<(RespireConnection? Connection, Exception? LastError, int Attempted)> TrySelectReplicaWithoutLatencyBandAsync(
        ClusterReplicaSet routes, int slot, CancellationToken cancellationToken, DiscoveryRound? discovery,
        RespireReadFrom readFrom, HashSet<RespireConnectionMultiplexer>? excluded, RespireTelemetry.ErrorObservation observation,
        RespireConnection? excludedPeer)
    {
        var candidates = new ClusterReplicaSelector(routes);
        var attempted = 0;
        Exception? lastError = null;
        var fallbacks = new ReadFallbackPolicy.ReplicaCandidates<RespireConnection>();

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            while (candidates.TryNext(out var node))
            {
                if (excluded?.Contains(node) == true || ReferenceEquals(node, excludedPeer?.Multiplexer))
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();
                attempted++;

                try
                {
                    observation.UseEndpoint(node.ActiveConnectionEndpoint, cancellationToken);
                    await EnsureRouteNodeConnectedAsync(node, cancellationToken, discovery).ConfigureAwait(false);

                    if (node.IsRetired)
                    {
                        continue;
                    }
                    // Healthy reads do not redirect; background revalidation discovers promotions.
                    // RefreshReplicaRoutesAsync catches and logs every refresh failure.
                    if (routes.IsDueForRevalidation)
                    {
                        _ = JoinReplicaRefresh(routes, slot);
                    }

                    var connection = GetNodeReadConnection(node, slot, readFrom);

                    if (excludedPeer is not null && !HedgedReadPolicy.IsDifferentPeer(excludedPeer, connection))
                    {
                        continue;
                    }

                    if (fallbacks.Offer(connection, ReadFallbackPolicy.IsSameZone(connection, _options.ClientAvailabilityZone),
                        linked: true, readFrom))
                    {
                        return (connection, lastError, attempted);
                    }
                }
                catch (Exception error) when (IsReadCandidateFailure(error, cancellationToken))
                {
                    // The logical read borrows this owner through selection and eventual conversion.
                    // Report the rejected endpoint, not the aggregate no-healthy-replica wrapper.
                    ReadEndpointRouter.RecordCandidateFailure(observation, error, observation.Endpoint);
                    lastError = ConnectionFailures.Combine(lastError, ConnectionFailures.AtEndpoint(error, node.ActiveConnectionEndpoint));
                }
            }

            if (ReadFallbackPolicy.ShouldProbeLocalPrimary(readFrom, GetKnownSlotOwner(slot), _options.ClientAvailabilityZone))
            {
                try
                {
                    var primary = await GetPrimaryReadConnectionAsync(slot, readFrom, cancellationToken, discovery, observation, excluded).ConfigureAwait(false);

                    if (ReadFallbackPolicy.IsSameZone(primary, _options.ClientAvailabilityZone)
                        && (excludedPeer is null || HedgedReadPolicy.IsDifferentPeer(excludedPeer, primary)))
                    {
                        return (primary, lastError, attempted);
                    }
                }
                catch (Exception error) when (IsReadCandidateFailure(error, cancellationToken))
                {
                    ReadEndpointRouter.RecordCandidateFailure(observation, error, observation.Endpoint);
                    lastError = ConnectionFailures.Combine(lastError, error);
                }
            }

            while (fallbacks.TryTake(out var fallback))
            {
                if (fallback.IsAcceptingCommands && fallback.Multiplexer is { IsRetired: false } owner
                    && GetKnownReplicas(slot) is { } current && current.Nodes.Contains(owner))
                {
                    return (fallback, lastError, attempted);
                }
            }

            return (null, lastError, attempted);
        }
        finally { fallbacks.Dispose(); }
    }

    internal async ValueTask<RespireConnection> GetPinnedReadConnectionAsync(
        int slot, RespireConnectionMultiplexer node, CancellationToken cancellationToken, bool revalidate = false,
        RespireReadFrom readFrom = RespireReadFrom.Primary)
    {
        var needsReplicaRevalidation = revalidate && !ReferenceEquals(GetKnownSlotOwner(slot), node);

        if (needsReplicaRevalidation && !HasReplicaCoverage(slot))
        {
            await GetReplicaRoutesAsync(slot, cancellationToken).ConfigureAwait(false);
        }
        else if (needsReplicaRevalidation && GetKnownReplicas(slot) is { IsDueForRevalidation: true } previous)
        {
            var refresh = JoinReplicaRefresh(previous, slot);

            if (refresh is not null)
            {
                await refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        var route = RoutingSnapshot[slot];

        if (ReferenceEquals(route.Primary, node))
        {
            await EnsureRouteNodeConnectedAsync(node, cancellationToken, discovery: null).ConfigureAwait(false);
            return GetNodeReadConnection(node, slot, readFrom);
        }

        var routes = route.Replicas;

        if (routes is null || !routes.Nodes.Contains(node))
        {
            throw CursorReadTopologyChanged();
        }

        await EnsureRouteNodeConnectedAsync(node, cancellationToken, discovery: null).ConfigureAwait(false);

        if (!ReferenceEquals(GetKnownReplicas(slot), routes) || !routes.Nodes.Contains(node))
        {
            throw CursorReadTopologyChanged();
        }

        return GetNodeReadConnection(node, slot, readFrom);
    }

    private RespireConnection GetNodeReadConnection(RespireConnectionMultiplexer node, int slot, RespireReadFrom readFrom)
        => ReadFallbackPolicy.UsesAvailabilityZone(readFrom) && _options.ClientAvailabilityZone is { } zone
            ? node.GetConnectionForZone(zone, slot) : node.GetConnection(slot);

    private static RespireConnectionException CursorReadTopologyChanged()
        => new("The Redis Cluster node that issued this cursor left the slot's read topology.");

    // Keep the slot-capturing callback in a cold method. Declaring it in an async selector
    // allocates its closure before even a prepared, healthy route can return.
    private Task? JoinReplicaRefresh(ClusterReplicaSet routes, int slot)
        => routes.JoinOrStartRefresh(() => RefreshReplicaRoutesAsync(slot));

    // Shared by every caller that joins the refresh, so it is not bound to any one caller's
    // cancellation. It stops on router disposal or after one connect plus one command timeout.
    private async Task RefreshReplicaRoutesAsync(int slot)
    {
        try
        {
            TimeSpan connectTimeout = _options.ConnectTimeout;
            TimeSpan commandTimeout = _options.CommandTimeout ?? connectTimeout;
            // Both timeouts are positive. Sum in unsigned ticks so even a maximum
            // CommandTimeout fits before converting to the deadline's milliseconds.
            ulong budgetTicks = (ulong)connectTimeout.Ticks + (ulong)commandTimeout.Ticks;
            long budgetMilliseconds = (long)(budgetTicks / TimeSpan.TicksPerMillisecond);
            using var timeout = new DeadlineCancellation(_stopDiscovery.Token);
            timeout.Arm(CommandDeadline.After(Math.Max(1L, budgetMilliseconds)));

            var (snapshot, version) = CaptureReplicaRefreshTopology();
            var replicas = snapshot[slot].Replicas?.Nodes ?? [];

            if (snapshot.Masters.Length == 0
                && !replicas.Any(static node => node.IsConnected && !node.IsRetired))
            {
                // Background replica-route refresh has no logical command owner.
                await EnsureConnectedAsync(timeout.Token, discovery: null, observation: default).ConfigureAwait(false);

                if (HasReplicaCoverage(slot))
                {
                    return;
                }

                (snapshot, version) = CaptureReplicaRefreshTopology();
                replicas = snapshot[slot].Replicas?.Nodes ?? [];
            }

            var masters = snapshot.Masters;
            // A connected seed can survive a failed initial CLUSTER SLOTS query without any
            // known masters. EnsureConnectedAsync deliberately does not query it again.
            if (masters.Length == 0 && Volatile.Read(ref _seed) is { IsConnected: true, IsRetired: false } seed)
            {
                masters = [seed];
            }

            var candidates = replicas.Where(static node => node.IsConnected && !node.IsRetired)
                .Concat(masters).Distinct().ToArray();
            var refreshRound = new ReplicaRefreshRound(slot, snapshot[slot].Primary);
            // Each known candidate gets the shared deadline. Parallel probes prevent stalled
            // nodes from consuming healthy nodes' time; one snapshot batch fences late replies.
            var attempts = candidates.Select(node => TryRefreshReplicaCandidateAsync(
                node, slot, timeout.Token, version, refreshRound)).ToArray();

            try
            {
                if (await FirstSuccessfulReplicaProbeAsync(attempts).ConfigureAwait(false))
                {
                    return;
                }

                if (!refreshRound.PublishEmpty(this))
                {
                    LogReplicaRefreshFailure(slot, refreshRound.Failure);
                }
            }
            finally
            {
                // Stop losing probes and observe all work before disposing its shared token.
                await timeout.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(attempts).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            if (!_stopDiscovery.IsCancellationRequested)
            {
                LogReplicaRefreshFailure(slot, error);
            }
        }
    }

    private (ClusterRoutingSnapshot Snapshot, long Version) CaptureReplicaRefreshTopology()
    {
        // The refresh's original owner and redirect fence must describe the same state.
        // A newer fence paired with an older owner could authorize a stale empty reply.
        lock (_nodesGate)
        {
            return (_topology, _topologyVersion);
        }
    }

    // Register each probe once instead of rebuilding a WhenAny list after every completion.
    // The owner cancels and drains all probes after the first success or error.
    internal static Task<bool> FirstSuccessfulReplicaProbeAsync(Task<bool>[] attempts)
    {
        if (attempts.Length == 0)
        {
            return Task.FromResult(false);
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var remaining = attempts.Length;

        foreach (var attempt in attempts)
        {
            _ = ObserveAsync(attempt);
        }

        return completion.Task;

        async Task ObserveAsync(Task<bool> attempt)
        {
            try
            {
                if (await attempt.ConfigureAwait(false))
                {
                    completion.TrySetResult(true);
                }
            }
            catch (Exception error)
            {
                completion.TrySetException(error);
            }
            finally
            {
                if (Interlocked.Decrement(ref remaining) == 0)
                {
                    completion.TrySetResult(false);
                }
            }
        }
    }

    private async Task<bool> TryRefreshReplicaCandidateAsync(
        RespireConnectionMultiplexer node, int slot, CancellationToken cancellationToken,
        long expectedTopologyVersion, ReplicaRefreshRound refreshRound)
    {
        try
        {
            if (Volatile.Read(ref NearestLatency) is not null)
            {
                // Nearest can serve a healthy primary while this advisory discovery is pending.
                // Do not put CLUSTER SLOTS ahead of its reads in the data connection's FIFO.
                var endpoint = node.ActiveConnectionEndpoint;
                await using var connection = await RespireConnection.ConnectAsync(endpoint.Host, endpoint.Port,
                    CreateConnectionOptions() with
                    {
                        CredentialRole = node.Options.CredentialRole
                    }, _logger,
                    cancellationToken).ConfigureAwait(false);
                var load = await TryLoadSlotsAsync(node, cancellationToken,
                    expectedTopologyVersion: expectedTopologyVersion, snapshotBatch: refreshRound.SnapshotBatch,
                    keepUncoveredOwners: true, requiredSlot: slot, replicaRefresh: refreshRound,
                    queryConnection: connection).ConfigureAwait(false);
                return load.Loaded && load.CoversRequiredSlot;
            }

            return await TryRefreshTopologyAsync(node, cancellationToken, discovery: null,
                expectedTopologyVersion, refreshRound.SnapshotBatch, keepUncoveredOwners: true, requiredSlot: slot,
                replicaRefresh: refreshRound).ConfigureAwait(false);
        }
        catch (Exception error) when (cancellationToken.IsCancellationRequested
            && (error is OperationCanceledException || IsDiscoveryFailure(error)))
        {
            return false;
        }
        catch (Exception error) when (CanRetryDiscoveryFailure(error, cancellationToken, discovery: null))
        {
            refreshRound.RecordFailure(error);
            return false;
        }
    }

    private void LogReplicaRefreshFailure(int slot, Exception? error)
    {
        // One warning per router per interval, including concurrent first-use refreshes.
        var now = Environment.TickCount64;
        var next = Volatile.Read(ref _replicaRefreshWarningNotBefore);

        if (now < next || Interlocked.CompareExchange(ref _replicaRefreshWarningNotBefore,
                now + ClusterReplicaSet.RefreshIntervalMilliseconds, next) != next)
        {
            return;
        }

        _logger?.ClusterReplicaRouteRefreshFailed(slot, error);
    }

    /// <summary>
    /// Selects the role chosen by a successful <see cref="ReadFallbackPolicy.RoleFallback"/>
    /// transition. When no candidate of that role is reachable, its original server rejection
    /// is surfaced unchanged.
    /// </summary>
    internal async ValueTask<RespireConnection> GetOtherRoleReadConnectionAsync(
        int slot, ReadFallbackPolicy.RoleFallback fallback,
        CancellationToken cancellationToken, DiscoveryRound? discovery,
        RespireTelemetry.ErrorObservation observation)
    {
        var readFrom = fallback.Policy;
        var error = fallback.OriginalFailure!;
        _logger?.ClusterReadRoleRetry(slot, error.Code, readFrom);

        try
        {
            if (fallback.ReplicaOnly == false)
            {
                return await GetPrimaryReadConnectionAsync(slot, readFrom, cancellationToken, discovery, observation).ConfigureAwait(false);
            }

            // Preserve replica zone ranking without probing the primary that just rejected the read.
            var replicaPolicy = ReadFallbackPolicy.UsesAvailabilityZone(readFrom)
                ? RespireReadFrom.AzAffinity : RespireReadFrom.Replica;
            return await GetReplicaConnectionAsync(slot, cancellationToken, lastError: error, discovery, observation,
                replicaPolicy, snapshotReadFrom: readFrom).ConfigureAwait(false);
        }
        catch (Exception candidateError) when (IsReadCandidateFailure(candidateError, cancellationToken))
        {
            if (fallback.ReplicaOnly == false)
            {
                observation.Handled(candidateError);
            }
            // The server rejection explains why the read failed; retain it if fallback is unreachable.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            throw;
        }
    }

    internal async ValueTask<DedicatedConnectionPool> GetOtherRoleDedicatedPoolAsync(
        int slot, ReadFallbackPolicy.RoleFallback fallback,
        CancellationToken cancellationToken, DiscoveryRound? discovery,
        RespireTelemetry.ErrorObservation observation)
    {
        var connection = await GetOtherRoleReadConnectionAsync(slot, fallback, cancellationToken, discovery, observation)
            .ConfigureAwait(false);
        return connection.Multiplexer is { } node
            ? GetOrCreateDedicatedPool(node)
            : GetOrCreateDedicatedPool(new RespireEndpoint(connection.Host, connection.Port));
    }

    // Connect and handshake timeouts surface as OperationCanceledException on a token the caller
    // does not own. Only the caller's own cancellation must stop fallback to another candidate.
    private static bool IsReadCandidateFailure(Exception error, CancellationToken cancellationToken)
        => !cancellationToken.IsCancellationRequested
            && (error is OperationCanceledException || IsDiscoveryFailure(error));

    private ValueTask<bool> RefreshTopologyFromAsync(
        RespireConnection connection, int slot, CancellationToken cancellationToken, DiscoveryRound? discovery)
        => connection.Multiplexer is { } node
            ? TryRefreshTopologyAsync(node, cancellationToken, discovery, keepUncoveredOwners: true, requiredSlot: slot)
            : ValueTask.FromResult(false);

    internal async ValueTask<RespireConnection> SelectReadConnectionAfterRedirectAsync(
        RespireConnection redirected, int? slot, RespireReadFrom readFrom,
        CancellationToken cancellationToken, DiscoveryRound? discovery, RespireTelemetry.ErrorObservation observation, string? preferredZone = null,
        RespireReadFrom? snapshotReadFrom = null)
    {
        if (readFrom == RespireReadFrom.Primary || slot is not { } value)
        {
            return redirected;
        }

        if (!await RefreshTopologyFromAsync(redirected, value, cancellationToken, discovery).ConfigureAwait(false))
        {
            _logger?.ClusterReplicaRedirectRefreshFailed(value, redirected.Host, redirected.Port, readFrom, readFrom == RespireReadFrom.Replica ? "no route" : "the redirected primary");

            if (readFrom == RespireReadFrom.Replica)
            {
                throw new RespireConnectionException(
                    $"Unable to refresh replica routes for Redis Cluster slot {value} after a redirect.")
                { Endpoint = new(redirected.Host, redirected.Port) };
            }

            return redirected;
        }

        return await GetReadRetryConnectionAsync(value, readFrom, cancellationToken, discovery, observation, preferredZone, snapshotReadFrom).ConfigureAwait(false);
    }
}
