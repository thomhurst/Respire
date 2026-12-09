using Respire.Commands;
using Respire.Internal;
using Respire.Networking;

namespace Respire.Infrastructure;

// A standalone endpoint name can move to another server after a failover (DNS-based primaries,
// for example). A socket that still reaches the demoted primary answers every write with
// READONLY, so it is replaced by a fresh connection once that connection confirms a primary role.
internal sealed partial class RespireConnectionMultiplexer
{
    private static readonly TimeSpan InitialReadOnlyReplacementBackoff = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaximumReadOnlyReplacementBackoff = TimeSpan.FromSeconds(30);

    // Lifecycle-gated. Every attempt doubles it, whether it replaced or kept the
    // socket, so an endpoint that keeps answering READONLY after a replacement (a replica that
    // refuses ROLE, or a flapping failover) cannot cause reconnect churn. A quiet period resets it.
    private TimeSpan _readOnlyReplacementBackoff = InitialReadOnlyReplacementBackoff;
    private long _readOnlyReplacementNotBefore = long.MinValue;
    private Task? _readOnlyReplacement;

    private enum ReadOnlyReplacementResult
    {
        // The socket is no longer current, or the multiplexer is stopping.
        Skipped,
        Replaced,
        // The fresh connection failed or still reached a replica.
        Rejected,
    }

    /// <summary>
    /// The replacement started after a socket answered <c>READONLY</c>, if any. It completes once
    /// every socket has been replaced or kept, before replaced sockets drain.
    /// </summary>
    internal Task? ReadOnlyReplacement => Volatile.Read(ref _readOnlyReplacement);

    /// <summary>
    /// Called on the receive loop before a <c>READONLY</c> reply completes its caller. Starts at
    /// most one replacement for the whole multiplexer, so a retry of that reply can wait for it
    /// and sockets that answer <c>READONLY</c> while it runs do not open extra connections.
    /// </summary>
    internal void ObserveReadOnlyReply(RespireConnection connection)
    {
        var current = Volatile.Read(ref _readOnlyReplacement);
        var slot = connection.MultiplexerSlot;
        var connections = _connections;

        // A late reply on a socket that was already replaced starts no work.
        if (!IsOperational || current is { IsCompleted: false }
            || (uint)slot >= (uint)connections.Length || !ReferenceEquals(connection, Volatile.Read(ref connections[slot]))
            || _options.ConnectionLifetimeTimeProvider.GetTimestamp() < Volatile.Read(ref _readOnlyReplacementNotBefore))
        {
            return;
        }

        var decided = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        if (ReferenceEquals(Interlocked.CompareExchange(ref _readOnlyReplacement, decided.Task, current), current))
        {
            // Connecting, ROLE validation and publication never run on the receive loop.
            _ = Task.Run(() => ReplaceReadOnlyConnectionsAsync(connection, decided));
        }
    }

    private async Task ReplaceReadOnlyConnectionsAsync(RespireConnection first, TaskCompletionSource decided)
    {
        try
        {
            var endpoint = Volatile.Read(ref _activeEndpoint);
            RespireConnection?[] others;

            lock (_lifecycleGate)
            {
                others = (RespireConnection?[])_connections.Clone();
            }

            var (result, error) = await StartReadOnlyReplacement(first, endpoint).ConfigureAwait(false);

            if (result == ReadOnlyReplacementResult.Replaced && others.Length > 1)
            {
                // The name now reaches a primary, so every other socket opened before the failover
                // still reaches the demoted server. Replace them all before a retry selects one.
                var pending = new List<Task<(ReadOnlyReplacementResult, Exception?)>>(others.Length);

                foreach (var other in others)
                {
                    if (other is not null && !ReferenceEquals(other, first))
                    {
                        pending.Add(StartReadOnlyReplacement(other, endpoint));
                    }
                }

                foreach (var other in pending)
                {
                    var (otherResult, otherError) = await other.ConfigureAwait(false);

                    if (otherResult == ReadOnlyReplacementResult.Rejected && result != ReadOnlyReplacementResult.Rejected)
                    {
                        (result, error) = (otherResult, otherError);
                    }
                }
            }

            if (result != ReadOnlyReplacementResult.Skipped)
            {
                // One backoff step per attempt, however many sockets it covered.
                var delay = ScheduleNextReadOnlyReplacement();

                if (result == ReadOnlyReplacementResult.Rejected)
                {
                    _logger?.ReadOnlyReplacementDeferred(endpoint.Host, endpoint.Port, delay, error);
                }
            }
        }
        catch (Exception error)
        {
            // Never leak a fire-and-forget failure or make diagnostic observers part of ownership.
            RespireTelemetry.RecordError(error, internallyHandled: true);
        }
        finally
        {
            decided.TrySetResult();
        }
    }

    // The returned task completes when the socket is replaced or kept, before the old socket drains.
    private Task<(ReadOnlyReplacementResult, Exception?)> StartReadOnlyReplacement(RespireConnection original, ActiveEndpoint endpoint)
    {
        var decided = new TaskCompletionSource<(ReadOnlyReplacementResult, Exception?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = ReplaceReadOnlyConnectionAsync(original, endpoint, decided);
        return decided.Task;
    }

    private async Task ReplaceReadOnlyConnectionAsync(RespireConnection original, ActiveEndpoint endpoint,
        TaskCompletionSource<(ReadOnlyReplacementResult, Exception?)> decided)
    {
        var slot = original.MultiplexerSlot;

        lock (_lifecycleGate)
        {
            if (!IsOperational || (uint)slot >= (uint)_connections.Length
                || !ReferenceEquals(original, _connections[slot]) || !original.IsAcceptingCommands)
            {
                decided.TrySetResult((ReadOnlyReplacementResult.Skipped, null));
                return;
            }
            // Share reconnect ownership so retirement and disposal join this worker.
            _activeReconnects++;
        }

        RespireConnection? replacement = null;
        var published = false;
        Task? drain = null;

        try
        {
            try
            {
                // A fresh connect resolves the endpoint name again.
                replacement = await ConnectMovingReplacementAsync(
                    new(endpoint.Host, endpoint.Port), _stopConnecting.Token).ConfigureAwait(false);

                if (!await ReachesPrimaryAsync(replacement).ConfigureAwait(false))
                {
                    // The name still points at a replica (stale DNS, or a deliberate replica endpoint).
                    // Keep the original, which still serves reads.
                    decided.TrySetResult((ReadOnlyReplacementResult.Rejected, null));
                    return;
                }
            }
            catch (Exception error) when (!_stopConnecting.IsCancellationRequested)
            {
                decided.TrySetResult((ReadOnlyReplacementResult.Rejected, error));
                return;
            }

            int? cacheEvictions = null;

            lock (_lifecycleGate)
            {
                if (!IsOperational || !original.IsAcceptingCommands
                    || !ReferenceEquals(original, _connections[slot])
                    || !ReferenceEquals(endpoint, _activeEndpoint))
                {
                    // Another owner already replaced or retired the socket.
                    return;
                }

                if (replacement.IsAcceptingCommands)
                {
                    cacheEvictions = PublishReplacementLocked(slot, original, replacement);
                    published = true;
                }
            }

            if (!published)
            {
                decided.TrySetResult((ReadOnlyReplacementResult.Rejected, null));
                return;
            }

            drain = CompleteReplacementPublication(slot, original, replacement, cacheEvictions);
            replacement = null;
            decided.TrySetResult((ReadOnlyReplacementResult.Replaced, null));
            // Log last: a throwing logger must not skip publication bookkeeping or turn the result into Skipped.
            _logger?.ConnectionReplacedAfterReadOnly(endpoint.Host, endpoint.Port);
        }
        catch (OperationCanceledException) when (_stopConnecting.IsCancellationRequested || _abortCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            // Never leak a fire-and-forget failure or make diagnostic observers part of ownership.
            RespireTelemetry.RecordError(error, internallyHandled: true);
        }
        finally
        {
            decided.TrySetResult((ReadOnlyReplacementResult.Skipped, null));
            await FinishReplacementAsync(original, published ? null : replacement, published, drain).ConfigureAwait(false);
        }
    }

    private async Task<bool> ReachesPrimaryAsync(RespireConnection connection)
    {
        // Supports every allowed CommandTimeout, including those beyond the timer limit.
        using var timeout = CommandTimeoutCancellation.CreateForTimeout(
            _stopConnecting.Token, _options.CommandTimeout ?? _options.ConnectTimeout);
        using var role = await connection.SendAsync(new Cmd(Verbs.Role), timeout.Token).ConfigureAwait(false);
        // A server that refuses ROLE cannot prove its role; the new socket still resolved the name again.
        return role.IsError || SentinelRouter.Generation.IsPrimary(in role);
    }

    // Sets the earliest time of the next attempt and returns the wait. The backoff and its
    // deadline change together under the gate.
    private TimeSpan ScheduleNextReadOnlyReplacement()
    {
        var clock = _options.ConnectionLifetimeTimeProvider;

        lock (_lifecycleGate)
        {
            var now = clock.GetTimestamp();
            var previous = Volatile.Read(ref _readOnlyReplacementNotBefore);
            // A demotion long after the last attempt's wait ended starts again at the shortest delay.
            if (previous != long.MinValue && clock.GetElapsedTime(previous, now) > MaximumReadOnlyReplacementBackoff)
            {
                _readOnlyReplacementBackoff = InitialReadOnlyReplacementBackoff;
            }

            var delay = _readOnlyReplacementBackoff;
            var next = delay + delay;
            _readOnlyReplacementBackoff = next < MaximumReadOnlyReplacementBackoff ? next : MaximumReadOnlyReplacementBackoff;
            Volatile.Write(ref _readOnlyReplacementNotBefore, now + (long)(delay.TotalSeconds * clock.TimestampFrequency));
            return delay;
        }
    }
}
