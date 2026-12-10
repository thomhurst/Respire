using System.Runtime.CompilerServices;
using Respire.Commands;
using Respire.Infrastructure;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;

namespace Respire;

public sealed partial class RespireClient
{
    private CircuitAdmission AcquireCircuit(RespireConnection connection, CancellationToken cancellationToken)
        => _core.Circuits!.Acquire(new(connection.Host, connection.Port), cancellationToken);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool UsesCircuitResponsePath(string operation, bool pinToConnection)
        // Standalone queues own their guard; Cluster queues use this dispatch path,
        // including recovery through their snapshotting deferred view.
        => _core.Circuits is not null && (!_snapshotPrefixedBinaryKeys || _core.Cluster is not null)
            && (!pinToConnection || _core.Cluster is not null)
            && operation != "MULTI";

    private CommandDeadline CreateCircuitDeadline(CommandDeadline deadline = default)
        => deadline.IsSet || _core.Options.CommandTimeout is not { } timeout
            ? deadline : CommandDeadline.After(Math.Max(1L, (long)timeout.TotalMilliseconds));

    // A replacement selection can wait for Sentinel to resolve a primary. The command deadline
    // that already spans the first attempt also bounds that wait, and its expiry is a timeout.
    internal async ValueTask<RespireConnection> SelectCircuitReplacementAsync(string operation,
        Func<CancellationToken, ValueTask<RespireConnection>> select, CommandDeadline deadline,
        CancellationToken cancellationToken)
    {
        if (!deadline.IsSet)
        {
            return await select(cancellationToken).ConfigureAwait(false);
        }

        var commandTimeout = _core.Options.CommandTimeout.GetValueOrDefault();

        if (deadline.RemainingMilliseconds == 0)
        {
            throw new RespireTimeoutException(operation, commandTimeout);
        }

        using var timeout = CommandTimeoutCancellation.CreateForDeadline(cancellationToken, deadline, out var token);

        try
        {
            return await select(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (RespireConnection.IsDeadlineCancellation(error, token, cancellationToken))
        {
            throw new RespireTimeoutException(operation, commandTimeout, error, RespireTimeoutDiagnostics.Capture());
        }
        catch (OperationCanceledException error) when (CommandTimeoutCancellation.IsFromLinkedToken(error, cancellationToken, token))
        {
            throw new OperationCanceledException(error.Message, error, cancellationToken);
        }
    }

    // Only retirement rejection reaches this helper: no application frame was accepted.
    // A Sentinel generation cannot reroute inside its retired multiplexer. Select the
    // freshly validated generation, then let the next dispatch acquire its own circuit.
    internal bool TryRerouteCircuit(RespireConnection connection, CommandDeadline deadline,
        out RespireConnection target, out CommandDeadline reroutedDeadline, string? preferredZone)
    {
        if (connection.TryReroute(false, deadline, out target, out reroutedDeadline, preferredZone))
        {
            return true;
        }

        if (_core.Sentinel is not null
            && connection.Multiplexer?.Options.Generation is SentinelRouter.Generation { IsRetired: true }
            && _core.TryGetReadyPrimaryMultiplexer(out var current)
            && !ReferenceEquals(current, connection.Multiplexer))
        {
            target = preferredZone is null ? current.GetConnection() : current.GetConnectionForZone(preferredZone);
            reroutedDeadline = connection.GetReroutedCommandDeadline(deadline);
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private RespireConnection GetCircuitAwareConnection(RespireConnectionMultiplexer multiplexer, CancellationToken cancellationToken)
        => _core.Circuits is null || _snapshotPrefixedBinaryKeys
            ? multiplexer.GetConnection()
            : GetCircuitConnectionSlow(multiplexer, cancellationToken);

    private RespireConnection GetCircuitConnectionSlow(RespireConnectionMultiplexer multiplexer, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (_core.Sentinel is not null && _core.TryGetReadyPrimaryMultiplexer(out var current))
            {
                multiplexer = current;
            }

            var routing = multiplexer.CaptureMovingPublication();

            try
            {
                return multiplexer.GetConnection();
            }
            catch (RespireConnectionRetiredException) when (_core.Sentinel is not null
                && _core.TryGetReadyPrimaryMultiplexer(out var replacement)
                && !ReferenceEquals(multiplexer, replacement))
            {
                multiplexer = replacement;
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (RespireConnectionException error)
            {
                if (_core.Sentinel is not null && _core.TryGetReadyPrimaryMultiplexer(out var replacement)
                    && !ReferenceEquals(multiplexer, replacement))
                {
                    multiplexer = replacement;
                    cancellationToken.ThrowIfCancellationRequested();
                    continue;
                }
                // A retired Sentinel generation is a stale route, not endpoint health evidence.
                // Ready queue selection catches retirement and enters validated discovery.
                if (multiplexer.Options.Generation is SentinelRouter.Generation { IsRetired: true })
                {
                    throw new RespireConnectionRetiredException(multiplexer.Host, multiplexer.Port);
                }
                // A handoff can publish after selection observes the dead source. Retry that
                // stale selection before rejecting or recording availability for either endpoint.
                if (!ReferenceEquals(routing.Publication, multiplexer.MovingPublication))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    continue;
                }
                // Selection can fail before reaching the dispatch guard. Prefer circuit rejection
                // when the selected endpoint is open; otherwise record its lost availability.
                var admission = _core.Circuits!.Acquire(routing.Endpoint, cancellationToken);

                try
                {
                    admission.Failed(error, cancellationToken);
                }
                finally { admission.Dispose(); }

                throw;
            }
        }
    }

    private ValueTask<RespValue> SendBlockingOnConnectionAsync<TCommand>(
        DedicatedConnectionPool pool, RespireConnection connection, TCommand command, CancellationToken cancellationToken, int errorAttempts = 0,
        RespireTelemetry.ErrorObservation observation = default)
        where TCommand : struct, IRespCommand
        => _core.Circuits is not null
            ? SendCircuitBlockingAsync(pool, connection, command, cancellationToken, errorAttempts, observation)
            : SendBlockingWithCancellationAsync(pool, connection, command, cancellationToken, errorAttempts, observation);

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<RespValue> SendCircuitBlockingAsync<TCommand>(
        DedicatedConnectionPool pool, RespireConnection connection, TCommand command, CancellationToken cancellationToken, int errorAttempts,
        RespireTelemetry.ErrorObservation observation)
        where TCommand : struct, IRespCommand
    {
        connection.ThrowIfRetired();
        var admission = AcquireCircuit(connection, cancellationToken);

        try
        {
            var response = await SendBlockingWithCancellationAsync(pool, connection, command, cancellationToken, errorAttempts,
                observation).ConfigureAwait(false);
            admission.Success();
            return response;
        }
        catch (Exception error)
        {
            admission.Failed(error, cancellationToken);
            throw;
        }
        finally { admission.Dispose(); }
    }

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<RespValue> SendCircuitResponseAsync<TCommand>(
        string operation, RespireConnection connection, TCommand command, CancellationToken cancellationToken,
        bool sendAsking, CommandDeadline commandDeadline, bool allowStreamingConnectionReroute,
        RespireTelemetry.ErrorObservation observation, RespireTelemetry.OperationScope telemetry = default,
        string? storedProcedureName = null, Func<CancellationToken, ValueTask<RespireConnection>>? reselect = null)
        where TCommand : struct, IRespCommand
    {
        commandDeadline = CreateCircuitDeadline(commandDeadline);
        RespValue response;

        try
        {
            while (true)
            {
                CircuitAdmission admission = default;

                try
                {
                    // Check retirement before admission so an old open endpoint cannot reject
                    // a command that will be sent on its healthy maintenance replacement.
                    connection.ThrowIfRetired();
                    admission = AcquireCircuit(connection, cancellationToken);
                    response = await SendOnConnectionUncheckedAsync(operation, connection, command, cancellationToken,
                        sendAsking, commandDeadline, allowStreamingConnectionReroute, pinToConnection: true,
                        observation: observation).ConfigureAwait(false);
                    admission.Success();
                    break;
                }
                catch (RespireConnectionRetiredException error) when (allowStreamingConnectionReroute
                    && !CursorCommandMetadata.IsServerCursorContinuation(in command)
                    && TryRerouteCircuit(connection, commandDeadline, out var target, out var rerouted, GetTransportReadZone(in command)))
                {
                    observation.Handled(error, new(connection.Host, connection.Port));
                    connection = target;
                    commandDeadline = rerouted;
                    telemetry.UpdateServerEndpoint(connection.Host, connection.Port);
                }
                catch (RespireConnectionRetiredException error) when (reselect is not null
                    && !cancellationToken.IsCancellationRequested)
                {
                    // The caller's routing owns the replacement (for example a read pin). Select once;
                    // the original deadline bounds the selection and, with the telemetry scope,
                    // carries over to the replacement.
                    observation.Handled(error, new(connection.Host, connection.Port));
                    var selectReplacement = reselect;
                    reselect = null;
                    admission.Dispose();
                    admission = default;
                    connection = await SelectCircuitReplacementAsync(operation, selectReplacement, commandDeadline,
                        cancellationToken).ConfigureAwait(false);
                    telemetry.UpdateServerEndpoint(connection.Host, connection.Port);
                }
                catch (Exception error)
                {
                    admission.Failed(error, cancellationToken);
                    throw;
                }
                finally { admission.Dispose(); }
            }
        }
        catch (Exception error)
        {
            telemetry.Complete(_core, operation, storedProcedureName, error, connection);
            throw;
        }
        // Listener callbacks run only after the final admission records its outcome.
        // A callback failure must not rewrite a successful endpoint response.
        telemetry.Complete(_core, operation, storedProcedureName, connection: connection);
        return response;
    }

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<TResult> SendCircuitReadyAsync<TCommand, TResult, TSend>(
        string operation, RespireConnection connection, TCommand command, CancellationToken cancellationToken,
        TSend sender, RespireTelemetry.OperationStart durationStarted, ClientSideCacheCoordinator? cache,
        ClientSideCacheCoordinator.MutationFence mutationFence, RespireTelemetry.ErrorObservation observation,
        CommandDeadline commandDeadline = default)
        where TCommand : struct, IRespCommand
        where TSend : struct, IReadySend<TResult>
    {
        commandDeadline = CreateCircuitDeadline(commandDeadline);
        var attemptStarted = durationStarted with { SuppressRetirement = true };
        var durationOwnedByTransport = false;
        var succeeded = false;
        Exception? finalError = null;
        // Circuit rejection must release the logical command's mutation fence too.
        try
        {
            while (true)
            {
                durationOwnedByTransport = false;
                CircuitAdmission admission = default;

                try
                {
                    connection.ThrowIfRetired();
                    admission = AcquireCircuit(connection, cancellationToken);
                    durationOwnedByTransport = true;
                    var response = mutationFence.IsRequired
                        ? await sender.Send(connection, operation, new MutationCommand<TCommand>(command, mutationFence),
                            cancellationToken, attemptStarted, commandDeadline, pinToConnection: true,
                            errorObservation: observation).ConfigureAwait(false)
                        : await sender.Send(connection, operation, command, cancellationToken, attemptStarted,
                            commandDeadline, pinToConnection: true, errorObservation: observation).ConfigureAwait(false);
                    succeeded = true;
                    admission.Success();
                    return response;
                }
                // A cursor continuation is server-local; another generation cannot resume it.
                catch (RespireConnectionRetiredException error) when (!CursorCommandMetadata.IsServerCursorContinuation(in command)
                    && TryRerouteCircuit(connection, commandDeadline,
                    out var target, out var rerouted, GetTransportReadZone(in command)))
                {
                    observation.Handled(error, new(connection.Host, connection.Port));
                    connection = target;
                    commandDeadline = rerouted;
                }
                catch (Exception error)
                {
                    admission.Failed(error, cancellationToken);
                    throw;
                }
                finally { admission.Dispose(); }
            }
        }
        catch (Exception error)
        {
            finalError = error;
            // Final response sources own completion before user conversion. Undispatched
            // retirement retains the original start for retry or terminal failure here.
            if (!durationOwnedByTransport || error is RespireConnectionRetiredException)
            {
                var duration = new RespireTelemetry.DurationObservation(connection, durationStarted);
                duration.Complete(operation, error);
            }

            throw;
        }
        finally
        {
            try
            {
                if (mutationFence.IsRequired)
                {
                    cache!.CompleteMutation(in mutationFence, succeeded);
                }
            }
            catch (Exception) when (finalError is not null)
            {
                // Cleanup cannot replace the response failure or turn cancellation into a fault.
            }
            catch (Exception error)
            {
                finalError = error;
                throw;
            }
            finally
            {
                if (finalError is not null)
                {
                    observation.Final(finalError);
                }
            }
        }
    }

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<RespValue> SendCircuitTrackedAsync<TCommand>(
        string operation, RespireConnection connection, TCommand command, CancellationToken cancellationToken,
        bool sendAsking, bool track, RespireTelemetry.ErrorObservation observation,
        RespireTelemetry.OperationScope telemetry = default, CommandDeadline retryDeadline = default) where TCommand : struct, IRespCommand
    {
        var commandDeadline = retryDeadline.IsSet ? retryDeadline : CreateCircuitDeadline();
        RespValue response;

        try
        {
            while (true)
            {
                CircuitAdmission admission = default;

                try
                {
                    connection.ThrowIfRetired();
                    admission = AcquireCircuit(connection, cancellationToken);
                    response = await SendTrackedOnConnectionUncheckedAsync(operation, connection, command,
                        cancellationToken, sendAsking, track, commandDeadline, pinToConnection: true,
                        observation: observation).ConfigureAwait(false);
                    admission.Success();
                    break;
                }
                catch (RespireConnectionRetiredException error) when (!CursorCommandMetadata.IsServerCursorContinuation(in command)
                    && TryRerouteCircuit(connection, commandDeadline,
                    out var target, out var rerouted, GetTransportReadZone(in command)))
                {
                    observation.Handled(error, new(connection.Host, connection.Port));
                    connection = target;
                    commandDeadline = rerouted;
                    // One logical read owns one scope, attributed to the endpoint that accepts it.
                    telemetry.UpdateServerEndpoint(connection.Host, connection.Port);
                }
                catch (Exception error)
                {
                    admission.Failed(error, cancellationToken);
                    throw;
                }
                finally { admission.Dispose(); }
            }
        }
        catch (Exception error)
        {
            telemetry.Complete(_core, operation, error: error, connection: connection);
            throw;
        }

        telemetry.Complete(_core, operation,
            error: response.IsError ? ResponseReader.ServerError(in response, operation) : null, connection: connection);
        return response;
    }

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask SendCircuitFireAndForgetAsync<TCommand>(
        string operation, RespireConnection connection, TCommand command, CancellationToken cancellationToken,
        string? storedProcedureName, RespireTelemetry.ErrorObservation observation,
        CommandDeadline commandDeadline = default) where TCommand : struct, IRespCommand
    {
        commandDeadline = CreateCircuitDeadline(commandDeadline);
        // One logical send owns one scope; a handled retirement must not complete it early.
        var telemetry = RespireTelemetry.IsOperationEnabled(operation)
            ? RespireTelemetry.StartOperation(operation, connection, _core.Options.Database, in command,
                storedProcedureName: storedProcedureName)
            : default;

        try
        {
            while (true)
            {
                CircuitAdmission admission = default;

                try
                {
                    connection.ThrowIfRetired();
                    admission = AcquireCircuit(connection, cancellationToken);
                    await connection.SendFireAndForgetAsync(in command, cancellationToken, operation,
                        capacityDeadline: commandDeadline, preferredZone: GetTransportReadZone(in command),
                        pinToConnection: true, observation: observation,
                        skipTracking: ShouldSkipTracking(operation, in command)).ConfigureAwait(false);
                    // Queue acceptance cannot establish endpoint health without observing its reply.
                    break;
                }
                catch (RespireConnectionRetiredException error) when (!CursorCommandMetadata.IsServerCursorContinuation(in command)
                    && TryRerouteCircuit(connection, commandDeadline,
                    out var target, out var rerouted, GetTransportReadZone(in command)))
                {
                    observation.Handled(error, new(connection.Host, connection.Port));
                    connection = target;
                    commandDeadline = rerouted;
                    telemetry.UpdateServerEndpoint(connection.Host, connection.Port);
                }
                catch (Exception error)
                {
                    admission.Failed(error, cancellationToken);
                    throw;
                }
                finally { admission.Dispose(); }
            }
        }
        catch (Exception error)
        {
            telemetry.Complete(_core, operation, storedProcedureName, error, connection);
            throw;
        }

        telemetry.Complete(_core, operation, storedProcedureName, connection: connection);
    }
}
