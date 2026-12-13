using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;
using Respire.Commands;
using Respire.Networking;
using Respire.Protocol;

namespace Respire.Internal;

internal static class SentinelResolver
{
    private static readonly Verb SentinelMaster = new(-1, "SENTINEL", "MASTER");
    private static readonly Verb SentinelPeers = new(-1, "SENTINEL", "SENTINELS");

    /// <summary>
    /// Returns the replica set reported by the first Sentinel that answers with a well-formed
    /// <c>SENTINEL REPLICAS</c> reply, trying Sentinels in the same order as primary discovery.
    /// Replies are not merged: during a failover or partition, Sentinels can disagree, and a union
    /// would keep replicas that only a stale Sentinel still lists. A reply with a malformed row is
    /// treated as a failed Sentinel, so a broken reply cannot retire every known replica; an empty
    /// array is an authoritative "no replicas".
    /// </summary>
    internal static async ValueTask<RespireEndpoint[]> DiscoverReplicaEndpointsAsync(
        RespireOptions options, IEnumerable<RespireEndpoint> sentinels, CancellationToken cancellationToken)
    {
        var connectionOptions = CreateSentinelConnectionOptions(options);
        var logger = options.CreateLogger("Respire.Sentinel");
        Exception? failures = null;

        foreach (var sentinel in sentinels)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var timeout = options.CommandTimeout ?? options.ConnectTimeout;
            using var deadline = CommandTimeoutCancellation.CreateForTimeout(cancellationToken, timeout);

            try
            {
                await using var connection = await RespireConnection.ConnectAsync(
                    sentinel.Host, sentinel.Port, connectionOptions, logger, deadline.Token).ConfigureAwait(false);
                using var reply = await connection.SendAsync(
                    new Cmd1(Verbs.SentinelReplicas, options.SentinelPrimaryName!), deadline.Token).ConfigureAwait(false);

                if (TryParseReplicaList(in reply, out var replicas))
                {
                    return replicas;
                }

                failures = ConnectionFailures.Combine(failures, reply.IsError
                    ? new RespireServerException(reply.GetErrorMessage(), "SENTINEL REPLICAS") { Endpoint = sentinel }
                    : new RespireProtocolException("Sentinel returned a malformed replica list. Check the Sentinel service configuration.") { Endpoint = sentinel });

                try
                {
                    logger?.SentinelMalformedReplicas(sentinel);
                }
                catch (Exception error) when (SentinelExceptionPolicy.IsRecoverable(error)) { }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (OperationCanceledException error) when (deadline.Token.IsCancellationRequested)
            {
                failures = ConnectionFailures.Combine(failures, new RespireTimeoutException("SENTINEL REPLICAS", timeout, error)
                { Endpoint = sentinel });
            }
            catch (Exception error) when (SentinelExceptionPolicy.IsRecoverable(error))
            {
                failures = ConnectionFailures.Combine(failures, new RespireConnectionException($"Sentinel replica discovery failed at {sentinel}.", error) { Endpoint = sentinel });

                try
                {
                    logger?.SentinelReplicaDiscoveryUnavailable(sentinel, error);
                }
                catch (Exception logError) when (SentinelExceptionPolicy.IsRecoverable(logError)) { }
            }
        }

        const string message = "Sentinel replica discovery failed for every configured Sentinel endpoint. Check Sentinel reachability, credentials, and the service name.";
        throw failures is null
            ? new RespireConnectionException(message) { HasAmbiguousEndpoint = true }
            : new RespireConnectionException(message, failures) { HasAmbiguousEndpoint = true };
    }

    /// <summary>
    /// Parses a <c>SENTINEL REPLICAS</c> reply. Rows flagged <c>s_down</c>, <c>o_down</c> or
    /// <c>disconnected</c> are left out. Returns false when the reply is an error, not an array, or
    /// has any row that is not a field/value map with a usable <c>ip</c> and <c>port</c>.
    /// </summary>
    internal static bool TryParseReplicaList(in RespValue reply, out RespireEndpoint[] replicas)
    {
        replicas = [];

        if (reply.IsError || reply.Type != RespireDataType.Array)
        {
            return false;
        }

        var discovered = new List<RespireEndpoint>();

        foreach (ref readonly var row in reply.AsArray())
        {
            if (row.Type != RespireDataType.Array)
            {
                return false;
            }

            var fields = row.AsArray();

            if (fields.Length % 2 != 0)
            {
                return false;
            }

            string? host = null, port = null, flags = null;

            for (var index = 0; index < fields.Length; index += 2)
            {
                if (fields[index].Type is not (RespireDataType.BulkString or RespireDataType.SimpleString))
                {
                    return false;
                }

                var name = fields[index].AsString();

                if (name is not ("ip" or "port" or "flags"))
                {
                    continue;
                }
                // Other fields may carry any type; the ones routing depends on must be strings.
                if (fields[index + 1].Type is not (RespireDataType.BulkString or RespireDataType.SimpleString))
                {
                    return false;
                }

                var value = fields[index + 1].AsString();

                switch (name)
                {
                    case "ip":
                        host = value;
                        break;
                    case "port":
                        port = value;
                        break;
                    default:
                        flags = value;
                        break;
                }
            }

            if (flags is not null && (flags.Contains("s_down", StringComparison.Ordinal)
                || flags.Contains("o_down", StringComparison.Ordinal)
                || flags.Contains("disconnected", StringComparison.Ordinal)))
            {
                continue;
            }

            if (!TryParseEndpoint(host, port, out var endpoint))
            {
                return false;
            }

            if (!discovered.Contains(endpoint, SentinelEndpointIdentity.EndpointComparer.Instance))
            {
                discovered.Add(endpoint);
            }
        }

        replicas = discovered.ToArray();
        return true;
    }

    public static async ValueTask<TResult> ResolveAndConnectPrimaryAsync<TResult>(
        RespireOptions options,
        Func<RespireOptions, string[]?, CancellationToken, ValueTask<TResult>> connectPrimaryAsync,
        CancellationToken cancellationToken,
        SentinelDiscoveryState? discoveryState = null,
        RespireEndpoint? preferredSentinel = null,
        RespireEndpoint? previouslyValidatedPrimary = null,
        RespireEndpoint? preferredTarget = null,
        SentinelHint? notificationHint = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? hostResolver = null,
        Func<TResult, RespireEndpoint?>? getValidatedPeer = null,
        Func<TResult, ValueTask>? rejectPrimaryAsync = null,
        Action<RespireEndpoint>? acceptedReporter = null,
        Func<CancellationToken, TimeSpan, CancellationTokenSource>? createConnectTimeout = null,
        Func<CancellationToken, TimeSpan, CancellationTokenSource>? createDiscoveryTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(options.SentinelPrimaryName))
        {
            return await connectPrimaryAsync(options, null, cancellationToken).ConfigureAwait(false);
        }

        if (options.UseCluster)
        {
            throw new ArgumentException(
                "Redis Sentinel discovery and Redis Cluster routing cannot both be enabled.",
                nameof(options));
        }

        discoveryState ??= new SentinelDiscoveryState(options.Endpoints.Count == 0
            ? [new RespireEndpoint("localhost", 26379)] : options.Endpoints);
        using var discoveryRound = discoveryState.BeginDiscovery(cancellationToken);
        var memberships = discoveryState.MembershipSnapshot(out _);
        var sentinelEndpoints = memberships.Select(item => item.Endpoint).ToList();

        if (preferredSentinel is { } preferred)
        {
            var preferredIndex = sentinelEndpoints.FindIndex(endpoint =>
                SentinelEndpointIdentity.EndpointComparer.Instance.Equals(endpoint, preferred));

            if (preferredIndex > 0)
            {
                sentinelEndpoints.RemoveAt(preferredIndex);
                sentinelEndpoints.Insert(0, preferred);
            }
        }

        var initialCount = sentinelEndpoints.Count;
        var sentinelOptions = CreateSentinelConnectionOptions(options);
        var logger = options.CreateLogger("Respire.Sentinel");
        Exception? lastError = null;
        Exception? failures = null;
        var lastErrorIsDiscoveryTimeout = false;
        var fallbackBudget = new SentinelFallbackBudget(options.ReconnectPolicy, logger);

        for (var index = 0; index < sentinelEndpoints.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var endpoint = sentinelEndpoints[index];

            if (fallbackBudget.Schedule(index, endpoint) is { } delay)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }

            var discoveryTimeout = options.CommandTimeout ?? options.ConnectTimeout;
            using var discoveryTimeoutSource = createDiscoveryTimeout is null
                ? CommandTimeoutCancellation.CreateForTimeout(cancellationToken, discoveryTimeout)
                : new CommandTimeoutCancellation.TimeoutScope(createDiscoveryTimeout(cancellationToken, discoveryTimeout));
            var discoveryCompleted = false;
            var candidateEndpoint = endpoint;

            try
            {
                var observation = await QueryPrimaryAsync(
                        endpoint,
                        options.SentinelPrimaryName!,
                        sentinelOptions,
                        logger,
                        discoveryTimeoutSource.Token,
                        cancellationToken,
                        index < initialCount ? (peers, complete) =>
                        {
                            foreach (var peer in peers)
                            {
                                AddPeer(peer);
                            }

                            discoveryRound.Report(endpoint, peers, complete);
                        }
                : null,
                        succeeded =>
                        {
                            foreach (var membership in memberships)
                            {
                                if (SentinelEndpointIdentity.EndpointComparer.Instance.Equals(membership.Endpoint, endpoint))
                                {
                                    discoveryState.RecordConnection(membership, succeeded);
                                }
                            }
                        })
                    .ConfigureAwait(false);
                discoveryCompleted = true;
                discoveryTimeoutSource.Disarm();
                // Advisory alias resolution has its own bound. It must not spend the
                // candidate's DNS/connection/ROLE deadline or discard another report's proof.
                var reconciliationPrimary = !discoveryState.IsNewerConfiguration(observation.Epoch)
                    && notificationHint is { } downHint
                    ? await GetReconciliationPrimaryAsync(downHint, endpoint, observation.Endpoint,
                        hostResolver, options.ConnectTimeout, cancellationToken, createConnectTimeout).ConfigureAwait(false)
                    : null;
                // Owner resolution is part of primary setup, after the Sentinel query deadline.
                using var connectTimeoutSource = (createConnectTimeout ?? CommandTimeoutCancellation.Create)(
                    cancellationToken, options.ConnectTimeout);

                try
                {
                    var primary = observation.Endpoint;
                    candidateEndpoint = primary;
                    string[]? primaryAddresses = null;
                    var mappedPrimary = options.NodeAddressResolver is not null
                        || options.NodeAddressMap?.ContainsKey(primary) == true;
                    // A mapped announcement may be private DNS that cannot resolve here.
                    // Its transport destination can change independently of Sentinel ownership.
                    if (!mappedPrimary && !IPAddress.TryParse(primary.Host, out _))
                    {
                        try
                        {
                            var addresses = await (hostResolver ?? Dns.GetHostAddressesAsync)(primary.Host, connectTimeoutSource.Token)
                                .ConfigureAwait(false);
                            primaryAddresses = Array.ConvertAll(addresses, SentinelEndpointIdentity.NormalizeAddress);
                        }
                        catch (System.Net.Sockets.SocketException) { /* Retain the textual owner fence if DNS is unavailable. */ }
                    }
                    // Switch evidence names its source, not whichever healthy generation application
                    // traffic may have published while the notification was waiting to retry.
                    var matchesSwitchSource = notificationHint is { } hint
                        ? MatchesSwitchSource(primary, in hint, primaryAddresses)
                        : previouslyValidatedPrimary is { } previous && SentinelEndpointIdentity.EndpointComparer.Instance.Equals(primary, previous);
                    var matchesPreferredTarget = preferredTarget is { } target
                        && SentinelEndpointIdentity.EndpointComparer.Instance.Equals(target, primary);
                    // A newer epoch orders the announced endpoint, not the client's DNS cache.
                    // A target hostname that still reaches a different demoted source is not
                    // confirmation of that target, even if the source still answers ROLE master.
                    var targetResolvesToSource = matchesPreferredTarget && primaryAddresses is not null
                        && notificationHint is { } targetHint && TargetResolvesToSwitchSource(primary, primaryAddresses, in targetHint);
                    var contradictsSwitch = matchesSwitchSource
                        && (preferredTarget is not null || notificationHint is { Sources.Length: > 0 })
                        && !matchesPreferredTarget
                        && !discoveryState.IsNewerConfiguration(observation.Epoch);
                    var contradictsRecovery = reconciliationPrimary is { } recovered
                        && !recovered.Matches(primary, primaryAddresses)
                        && !discoveryState.IsNewerConfiguration(observation.Epoch);

                    if (observation.Epoch is null)
                    {
                        discoveryState.WarnMissingEpoch(logger, endpoint);
                    }

                    if (targetResolvesToSource || contradictsSwitch || contradictsRecovery
                        || !discoveryState.TryObserveConfiguration(primary, observation.Epoch, primaryAddresses))
                    {
                        // A rejected view consumes the same fallback budget as a failed ROLE check.
                        throw new RespireConnectionException($"Sentinel {endpoint} reported a stale configuration for {primary}.") { Endpoint = endpoint };
                    }

                    var primaryOptions = options with
                    {
                        Endpoints = new List<RespireEndpoint> { primary },
                        SentinelPrimaryName = null,
                    };
                    var result = await connectPrimaryAsync(primaryOptions, primaryAddresses, connectTimeoutSource.Token).ConfigureAwait(false);

                    try
                    {
                        // Epochs identify the announced primary, not a proxy or port-forward.
                        // Keep the generation's peer for reuse and retirement, but do not pin
                        // mapped transport addresses as stable Sentinel owner evidence.
                        discoveryState.AcceptConfiguration(primary, observation.Epoch, primaryAddresses,
                            mappedPrimary ? null : getValidatedPeer?.Invoke(result));
                    }
                    catch
                    {
                        // A connected candidate is still owned until its epoch/peer is accepted.
                        // Release rejected results before consulting another Sentinel.
                        if (rejectPrimaryAsync is not null)
                        {
                            await rejectPrimaryAsync(result).ConfigureAwait(false);
                        }

                        throw;
                    }

                    acceptedReporter?.Invoke(endpoint);
                    return result;
                }
                catch (OperationCanceledException error) when (error.CancellationToken == connectTimeoutSource.Token)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(error.Message, error, cancellationToken);
                    }

                    if (!connectTimeoutSource.IsCancellationRequested)
                    {
                        throw;
                    }
                    // The connection deadline fired while the caller token stayed live.
                    throw new RespireTimeoutException(
                        "CONNECT", options.ConnectTimeout, error,
                        RespireTimeoutDiagnostics.Capture(RespireCommandStage.Connecting, candidateEndpoint));
                }
            }
            catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested)
            {
                // Select caller cancellation once, then normalize only our own link. Separate
                // filters can observe cancellation between checks and leak the private token.
                if (error.CancellationToken == discoveryTimeoutSource.Token)
                {
                    throw new OperationCanceledException(error.Message, error, cancellationToken);
                }

                throw;
            }
            catch (Exception ex) when (SentinelExceptionPolicy.IsRecoverable(ex))
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The discovery deadline usually equals the caller's command timeout. When it
                // fires first, report the same timeout the caller's deadline would have raised.
                lastErrorIsDiscoveryTimeout = !discoveryCompleted && discoveryTimeoutSource.Token.IsCancellationRequested
                    && (ex is RespireTimeoutException || ContainsCancellation(ex, discoveryTimeoutSource.Token));
                lastError = lastErrorIsDiscoveryTimeout
                    ? new RespireTimeoutException(
                        "SENTINEL GET-MASTER-ADDR-BY-NAME", discoveryTimeout, ex,
                        RespireTimeoutDiagnostics.Capture(RespireCommandStage.Connecting, endpoint))
                    : ex;
                // Preserve the actual data candidate after discovery, not its reporting Sentinel.
                var candidateFailure = ConnectionFailures.AtEndpoint(lastError, candidateEndpoint);
                failures = ConnectionFailures.Combine(failures, candidateFailure);
                logger?.SentinelPrimaryDiscoveryFailed(endpoint.Host, endpoint.Port, lastError);

                if (fallbackBudget.StopAfterFailure(endpoint, index + 1 < sentinelEndpoints.Count))
                {
                    break;
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (lastErrorIsDiscoveryTimeout && lastError is RespireTimeoutException timeoutError)
        {
            if (ReferenceEquals(failures, lastError))
            {
                throw timeoutError;
            }
            // Preserve timeout classification without assigning a multi-candidate failure to the last Sentinel.
            throw new RespireTimeoutException(timeoutError.CommandName, timeoutError.Timeout, failures!,
                RespireTimeoutDiagnostics.Capture(RespireCommandStage.Connecting))
            { HasAmbiguousEndpoint = true };
        }

        var message =
            $"Unable to discover and connect to Redis Sentinel service '{options.SentinelPrimaryName}' " +
            $"from {sentinelEndpoints.Count} endpoint(s).";
        throw lastError is null
            ? new RespireConnectionException(message) { HasAmbiguousEndpoint = true }
            : new RespireConnectionException(message, failures!) { HasAmbiguousEndpoint = true };

        void AddPeer(RespireEndpoint endpoint)
        {
            if (discoveryState.TryAdd(endpoint))
            {
                sentinelEndpoints.Add(endpoint);
            }
        }
    }

    private static bool ContainsCancellation(Exception error, CancellationToken ownedToken)
    {
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is OperationCanceledException cancellation && cancellation.CancellationToken == ownedToken)
            {
                return true;
            }
        }

        return false;
    }

    private struct SentinelFallbackBudget(RespireReconnectPolicy? policy, ILogger? logger)
    {
        private const string ReconnectScope = "sentinel-discovery";
        private int _attempts;

        internal TimeSpan? Schedule(int candidateIndex, RespireEndpoint endpoint)
        {
            // Initial setup is immediate. Configured/learned peers and ROLE rejection
            // share one replacement budget for this resolution.
            if (candidateIndex == 0 || policy is null)
            {
                return null;
            }

            var delay = policy.GetDelay(++_attempts);
            RespireTelemetry.RecordDiscoveryReconnect(endpoint, ReconnectScope, _attempts, delay, logger);
            return delay;
        }

        internal readonly bool StopAfterFailure(RespireEndpoint endpoint, bool hasRemainingCandidate)
        {
            if (_attempts == 0 || policy?.IsExhausted(_attempts) != true)
            {
                return false;
            }
            // Exhaustion means the policy prevented trying a remaining candidate.
            // Reaching the same count on the final candidate is ordinary depletion.
            if (hasRemainingCandidate)
            {
                RespireTelemetry.RecordDiscoveryReconnect(endpoint, ReconnectScope, _attempts, null, logger);
            }

            return true;
        }
    }

    internal static RespireConnectionOptions CreateSentinelConnectionOptions(RespireOptions options)
    {
        var authenticationDisabled = options.SentinelPassword is { Length: 0 };
        return options.ToConnectionOptions() with
        {
            Username = authenticationDisabled ? null : options.SentinelUsername ?? options.Username,
            Password = authenticationDisabled ? null : options.SentinelPassword ?? options.Password,
            CredentialProvider = authenticationDisabled ? null : options.SentinelCredentialProvider
                ?? (options.SentinelPassword is null && options.SentinelUsername is null ? options.CredentialProvider : null),
            CredentialRole = RespireCredentialRole.Sentinel,
            ClientName = null,
            Database = 0,
            Protocol = RespireProtocol.Resp2,
            // The discovery deadline already bounds GET-MASTER-ADDR-BY-NAME. A second
            // command timer can win the same deadline and hide its timeout classification.
            CommandTimeout = null,
            UseTls = options.SentinelUseTls ?? options.UseTls,
            TlsOptions = options.SentinelTlsOptions ?? options.TlsOptions,
            PushHandler = null,
        };
    }

    private static async ValueTask<(RespireEndpoint Endpoint, long? Epoch)> QueryPrimaryAsync(
        RespireEndpoint sentinel,
        string serviceName,
        RespireConnectionOptions options,
        ILogger? logger,
        CancellationToken cancellationToken,
        CancellationToken callerCancellationToken,
        Action<RespireEndpoint[], bool>? reportPeers,
        Action<bool> recordConnection)
    {
        RespireConnection connected;

        try
        {
            connected = await RespireConnection.ConnectAsync(
                sentinel.Host,
                sentinel.Port,
                options,
                logger,
                cancellationToken)
            .ConfigureAwait(false);
        }
        catch (Exception error) when (SentinelExceptionPolicy.IsRecoverable(error))
        {
            if (!callerCancellationToken.IsCancellationRequested)
            {
                recordConnection(false);
            }

            throw;
        }

        await using var connection = connected;
        recordConnection(true);
        var reply = await connection.SendAsync(
                new Cmd1(Verbs.SentinelGetMasterAddressByName, serviceName),
                cancellationToken)
            .ConfigureAwait(false);

        try
        {
            // Peers may rescue a stale or missing primary response. Only endpoints known at
            // the start of this attempt expand discovery, preventing recursive exploration.
            if (reportPeers is not null)
            {
                try
                {
                    await DiscoverPeersAsync(connection, serviceName, reportPeers, logger, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (SentinelExceptionPolicy.IsRecoverable(error))
                {
                    callerCancellationToken.ThrowIfCancellationRequested();
                    // Keep the completed primary reply even if optional peer discovery times
                    // out, drops the socket, or returns malformed RESP. Caller cancellation wins.
                    LogOptionalDiscoveryFailure(logger, error, "peer", sentinel);
                }
            }

            var primary = ParsePrimaryAddress(in reply, sentinel, serviceName);

            // Correlate the address with its epoch. If failover changes it between commands,
            // retry discovery instead of assigning metadata to a different primary.
            RespireEndpoint? configuredPrimary = null;
            long? configurationEpoch = null;
            var failoverInProgress = false;

            try
            {
                using var metadata = await connection.SendAsync(new Cmd1(SentinelMaster, serviceName), cancellationToken)
                    .ConfigureAwait(false);

                if (TryParsePrimaryConfiguration(in metadata, out var configured, out var epoch, out failoverInProgress))
                {
                    configuredPrimary = configured;
                    configurationEpoch = epoch;
                }
            }
            catch (Exception error) when (SentinelExceptionPolicy.IsRecoverable(error))
            {
                callerCancellationToken.ThrowIfCancellationRequested();
                LogOptionalDiscoveryFailure(logger, error, "configuration", sentinel);
            }
            // Sentinel advances config-epoch before replacing its old primary address.
            // Even matching address reads must not bind that address to the new epoch.
            if (failoverInProgress)
            {
                throw new RespireConnectionException("Sentinel failover is still in progress.") { Endpoint = sentinel };
            }

            if (configuredPrimary is { } snapshot && !SentinelEndpointIdentity.EndpointComparer.Instance.Equals(primary, snapshot))
            {
                throw new RespireConnectionException("Sentinel primary changed while reading its configuration epoch.") { Endpoint = sentinel };
            }

            if (configurationEpoch is not null)
            {
                // During promotion, MASTER can expose the new epoch with the old address
                // while GET-MASTER-ADDR-BY-NAME already returns the promoted replica.
                // Bracket metadata with address reads before remembering its epoch.
                using var confirmation = await connection.SendAsync(
                    new Cmd1(Verbs.SentinelGetMasterAddressByName, serviceName), cancellationToken).ConfigureAwait(false);
                var confirmed = ParsePrimaryAddress(in confirmation, sentinel, serviceName);

                if (!SentinelEndpointIdentity.EndpointComparer.Instance.Equals(primary, confirmed))
                {
                    throw new RespireConnectionException("Sentinel primary changed while reading its configuration epoch.") { Endpoint = sentinel };
                }
            }

            return (primary, configurationEpoch);
        }
        finally
        {
            reply.Dispose();
        }
    }

    private static RespireEndpoint ParsePrimaryAddress(in RespValue reply, RespireEndpoint sentinel, string serviceName)
    {
        if (reply.IsError)
        {
            throw new RespireServerException(reply.GetErrorMessage(), "SENTINEL GET-MASTER-ADDR-BY-NAME") { Endpoint = sentinel };
        }

        if (reply.IsNull)
        {
            throw new RespireConnectionException(
                $"Redis Sentinel service '{serviceName}' was not found on {sentinel}. Check RespireOptions.SentinelPrimaryName.")
            { Endpoint = sentinel };
        }

        if (reply.Type != RespireDataType.Array)
        {
            throw new RespireProtocolException($"Redis Sentinel returned an invalid address reply for service '{serviceName}'.") { Endpoint = sentinel };
        }

        var parts = reply.AsArray();

        if (parts.Length < 2)
        {
            throw new RespireProtocolException(
                $"Redis Sentinel returned {parts.Length} fields for service '{serviceName}', expected host and port.")
            { Endpoint = sentinel };
        }

        if (parts[0].Type is not (RespireDataType.BulkString or RespireDataType.SimpleString)
            || parts[1].Type is not (RespireDataType.BulkString or RespireDataType.SimpleString))
        {
            throw new RespireProtocolException($"Redis Sentinel returned non-string host or port fields for service '{serviceName}'.") { Endpoint = sentinel };
        }

        var host = parts[0].AsString();
        var portText = parts[1].AsString();

        if (!TryParseEndpoint(host, portText, out var primary))
        {
            throw new RespireProtocolException(
                $"Redis Sentinel returned an invalid host or port for service '{serviceName}'.")
            { Endpoint = sentinel };
        }

        return primary;
    }

    internal static bool MatchesSwitchSource(RespireEndpoint candidate, in SentinelHint hint, string[]? candidateAddresses = null)
    {
        if (hint.Sources.Length == 0)
        {
            return false;
        }

        var evidence = new SentinelAddressEvidence(candidate, candidateAddresses);

        foreach (var source in hint.Sources)
        {
            if (source.Evidence.CouldMatch(evidence))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool TargetResolvesToSwitchSource(RespireEndpoint target, string[] addresses, in SentinelHint hint)
    {
        if (addresses.Length == 0)
        {
            return false;
        }

        foreach (var address in addresses)
        {
            // Mixed DNS answers cannot identify which peer the connection will reach.
            // The router validates the actual socket separately after ROLE succeeds.
            if (!TargetPeerMatchesSwitchSource(target, new(address, target.Port), in hint))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool TargetPeerMatchesSwitchSource(RespireEndpoint target, RespireEndpoint peer, in SentinelHint hint)
    {
        if (hint.Sources.Length == 0)
        {
            return false;
        }

        var evidence = new SentinelAddressEvidence(peer, null);

        foreach (var source in hint.Sources)
        {
            if (!SentinelEndpointIdentity.EndpointComparer.Instance.Equals(source.Endpoint, target)
                && source.Evidence.CouldMatch(evidence))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool MatchesSwitchSource(RespireEndpoint candidate, SentinelSwitchSource source,
        string[]? candidateAddresses = null)
        => source.Evidence.CouldMatch(new(candidate, candidateAddresses));

    private static void LogOptionalDiscoveryFailure(ILogger? logger, Exception error, string stage, RespireEndpoint sentinel)
    {
        try
        {
            logger?.SentinelOptionalDiscoveryFailed(stage, sentinel, error);
        }
        catch (Exception logError) when (SentinelExceptionPolicy.IsRecoverable(logError))
        {
            // Diagnostic callbacks must not discard the already completed primary reply.
            RespireTelemetry.RecordSentinelGuardedLoggingFailure();
        }
    }

    private static async ValueTask<SentinelValidatedPrimary?> GetReconciliationPrimaryAsync(
        SentinelHint hint, RespireEndpoint reporter, RespireEndpoint candidate,
        Func<string, CancellationToken, Task<IPAddress[]>>? hostResolver, TimeSpan timeout,
        CancellationToken cancellationToken,
        Func<CancellationToken, TimeSpan, CancellationTokenSource>? createConnectTimeout)
    {
        if (hint.ReconciliationPrimary is { } reconciliation)
        {
            return reconciliation;
        }

        if (hint.DownReportPrimary is not { } current)
        {
            return null;
        }
        // Confirming the known numeric peer needs no advisory alias lookup. ROLE still runs.
        if (IPAddress.TryParse(candidate.Host, out _) && current.Matches(candidate, null))
        {
            return current;
        }

        var comparer = SentinelEndpointIdentity.EndpointComparer.Instance;
        List<RespireEndpoint>? aliases = null;

        foreach (var report in hint.DownReports)
        {
            // Unreported fallback Sentinels cannot borrow another reporter's outage proof.
            if (!comparer.Equals(report.Reporter, reporter))
            {
                continue;
            }

            var primary = report.Primary;

            if (primary.Port != (current.Peer ?? current.Endpoint).Port)
            {
                continue;
            }

            if (IPAddress.TryParse(primary.Host, out _))
            {
                if (current.Matches(primary, null))
                {
                    return null;
                }
            }
            else
            {
                if (report.OwnerAtObservation is { } observed)
                {
                    // Fresh DNS cannot turn an old owner's event into proof of a later
                    // owner's outage. Even a known hostname still needs fresh peer proof:
                    // a delayed report may arrive after that name has changed owners.
                    if (!current.Matches(observed.Peer ?? observed.Endpoint, null))
                    {
                        continue;
                    }
                }

                (aliases ??= []).Add(primary);
            }
        }

        if (aliases is null)
        {
            return current;
        }

        using var aliasTimeout = (createConnectTimeout ?? CommandTimeoutCancellation.Create)(cancellationToken, timeout);
        // One slow advisory hostname cannot hide another alias that already proves ownership.
        var pending = aliases.Select(MatchesAliasAsync).ToList();

        try
        {
            while (pending.Count > 0)
            {
                var completed = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(completed);
                var matches = await completed.ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                if (matches)
                {
                    return null;
                }
            }

            return current;
        }
        finally
        {
            try
            {
                await aliasTimeout.CancelAsync().ConfigureAwait(false);
            }
            finally
            {
                if (pending.Count > 0)
                {
                    await Task.WhenAll(pending).ConfigureAwait(false);
                }
            }
        }

        async Task<bool> MatchesAliasAsync(RespireEndpoint primary)
        {
            try
            {
                var resolved = await (hostResolver ?? Dns.GetHostAddressesAsync)(primary.Host, aliasTimeout.Token)
                    .WaitAsync(aliasTimeout.Token).ConfigureAwait(false);
                return resolved.Length > 0 && current.Matches(primary, Array.ConvertAll(resolved, SentinelEndpointIdentity.NormalizeAddress));
            }
            catch (Exception error) when (SentinelExceptionPolicy.IsRecoverable(error))
            {
                // Unknown advisory identity retains the fence; caller cancellation is checked above.
                return false;
            }
        }
    }

    internal static bool TryParsePrimaryConfiguration(in RespValue reply, out RespireEndpoint endpoint, out long epoch,
        out bool failoverInProgress)
    {
        endpoint = default;
        epoch = -1;
        failoverInProgress = false;

        if (reply.Type != RespireDataType.Array)
        {
            return false;
        }

        var fields = reply.AsArray();

        if (fields.Length % 2 != 0)
        {
            return false;
        }

        string? host = null, port = null;

        for (var index = 0; index < fields.Length; index += 2)
        {
            if (fields[index].Type is not (RespireDataType.BulkString or RespireDataType.SimpleString))
            {
                return false;
            }

            var name = fields[index].AsString();

            if (name is not ("ip" or "port" or "config-epoch" or "flags"))
            {
                continue;
            }

            if (fields[index + 1].Type is not (RespireDataType.BulkString or RespireDataType.SimpleString))
            {
                return false;
            }

            var value = fields[index + 1].AsString();

            if (name == "ip")
            {
                host = value;
            }
            else if (name == "port")
            {
                port = value;
            }
            else if (name == "flags")
            {
                failoverInProgress = value.Split(',').Contains("failover_in_progress", StringComparer.Ordinal);
            }
            else if (value.Contains('\0') || !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out epoch))
            {
                return false;
            }
        }

        return epoch >= 0 && TryParseEndpoint(host, port, out endpoint);
    }

    private static async ValueTask DiscoverPeersAsync(RespireConnection connection, string serviceName,
        Action<RespireEndpoint[], bool> reportPeers, ILogger? logger, CancellationToken cancellationToken)
    {
        using var reply = await connection.SendAsync(
            new Cmd1(SentinelPeers, serviceName), cancellationToken).ConfigureAwait(false);

        if (reply.IsError)
        {
            logger?.SentinelPeerDiscoveryUnavailable(in reply);
            return; // Optional discovery permissions must not reject a usable configured Sentinel.
        }

        if (reply.Type != RespireDataType.Array)
        {
            return;
        }

        var peers = new List<RespireEndpoint>();
        var complete = true;

        foreach (ref readonly var peer in reply.AsArray())
        {
            if (peer.Type != RespireDataType.Array)
            {
                complete = false;
                continue;
            }

            var fields = peer.AsArray();

            if (fields.Length % 2 != 0)
            {
                complete = false;
                continue;
            }

            string? host = null, port = null;

            for (var field = 0; field < fields.Length; field += 2)
            {
                if (fields[field].Type is not (RespireDataType.BulkString or RespireDataType.SimpleString)
                    || fields[field + 1].Type is not (RespireDataType.BulkString or RespireDataType.SimpleString))
                {
                    complete = false;
                    continue;
                }

                var name = fields[field].AsString();

                if (name == "ip")
                {
                    host = fields[field + 1].AsString();
                }
                else if (name == "port")
                {
                    port = fields[field + 1].AsString();
                }
            }

            if (!TryParseEndpoint(host, port, out var endpoint))
            {
                complete = false;
                continue;
            }

            peers.Add(endpoint);
        }

        reportPeers(peers.ToArray(), complete);
    }

    private static bool TryParseEndpoint(string? host, string? portText, out RespireEndpoint endpoint)
    {
        endpoint = default;

        if (string.IsNullOrWhiteSpace(host) || host.Any(char.IsWhiteSpace) || host.Contains('\0')
            || portText is null || portText.Contains('\0')
            || !int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
        {
            return false;
        }

        endpoint = new(host, port);
        return true;
    }
}
