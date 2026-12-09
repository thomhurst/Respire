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

    // Lifecycle-gated. A failed attempt doubles it; a published replacement resets it.
    private TimeSpan _readOnlyReplacementBackoff = InitialReadOnlyReplacementBackoff;
    private long _readOnlyReplacementNotBefore = long.MinValue;

    /// <summary>
    /// Called on the receive loop before a <c>READONLY</c> reply completes its caller. Starts at
    /// most one replacement per socket, so a retry of that reply can wait for the new socket.
    /// </summary>
    internal void ObserveReadOnlyReply(RespireConnection connection)
    {
        if (!IsOperational || connection.ReadOnlyReplacement is { IsCompleted: false }
            || _options.ConnectionLifetimeTimeProvider.GetTimestamp() < Volatile.Read(ref _readOnlyReplacementNotBefore))
        {
            return;
        }

        // Completes when the socket is replaced or kept, before the old socket drains.
        var decided = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        if (connection.TryBeginReadOnlyReplacement(decided.Task))
        {
            // Connecting, ROLE validation and publication never run on the receive loop.
            _ = Task.Run(() => ReplaceReadOnlyConnectionAsync(connection, decided));
        }
    }

    private async Task ReplaceReadOnlyConnectionAsync(RespireConnection original, TaskCompletionSource decided)
    {
        var slot = original.MultiplexerSlot;

        lock (_lifecycleGate)
        {
            if (!IsOperational || (uint)slot >= (uint)_connections.Length
                || !ReferenceEquals(original, _connections[slot]) || !original.IsAcceptingCommands)
            {
                decided.TrySetResult();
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
            var endpoint = Volatile.Read(ref _activeEndpoint);

            try
            {
                // A fresh connect resolves the endpoint name again.
                replacement = await ConnectMovingReplacementAsync(
                    new(endpoint.Host, endpoint.Port), _stopConnecting.Token).ConfigureAwait(false);

                if (!await ReachesPrimaryAsync(replacement).ConfigureAwait(false))
                {
                    // The name still points at a replica (stale DNS, or a deliberate replica endpoint).
                    // Keep the original, which still serves reads, and back off.
                    DeferReadOnlyReplacement(endpoint, error: null);
                    return;
                }
            }
            catch (Exception error) when (!_stopConnecting.IsCancellationRequested)
            {
                DeferReadOnlyReplacement(endpoint, error);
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
                    _readOnlyReplacementBackoff = InitialReadOnlyReplacementBackoff;
                }
            }

            if (!published)
            {
                DeferReadOnlyReplacement(endpoint, error: null);
                return;
            }

            _logger?.ConnectionReplacedAfterReadOnly(endpoint.Host, endpoint.Port);
            drain = CompleteReplacementPublication(slot, original, replacement, cacheEvictions);
            replacement = null;
        }
        catch (OperationCanceledException) when (_stopConnecting.IsCancellationRequested || _abortCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            // Never leak a fire-and-forget failure or make diagnostic observers part of ownership.
            RespireTelemetry.RecordError(error, internallyHandled: true);
        }
        finally
        {
            decided.TrySetResult();
            await FinishReplacementAsync(original, published ? null : replacement, published, drain).ConfigureAwait(false);
        }
    }

    private async Task<bool> ReachesPrimaryAsync(RespireConnection connection)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopConnecting.Token);
        timeout.CancelAfter(_options.CommandTimeout ?? _options.ConnectTimeout);
        using var role = await connection.SendAsync(new Cmd(Verbs.Role), timeout.Token).ConfigureAwait(false);
        // A server that refuses ROLE cannot prove its role; the new socket still resolved the name again.
        return role.IsError || SentinelRouter.Generation.IsPrimary(in role);
    }

    private void DeferReadOnlyReplacement(ActiveEndpoint endpoint, Exception? error)
    {
        var clock = _options.ConnectionLifetimeTimeProvider;
        TimeSpan delay;

        lock (_lifecycleGate)
        {
            var now = clock.GetTimestamp();
            var previous = Volatile.Read(ref _readOnlyReplacementNotBefore);
            // A demotion long after the last failed attempt starts again at the shortest delay.
            if (previous != long.MinValue && clock.GetElapsedTime(previous, now) > MaximumReadOnlyReplacementBackoff)
            {
                _readOnlyReplacementBackoff = InitialReadOnlyReplacementBackoff;
            }

            delay = _readOnlyReplacementBackoff;
            var next = delay + delay;
            _readOnlyReplacementBackoff = next < MaximumReadOnlyReplacementBackoff ? next : MaximumReadOnlyReplacementBackoff;
            Volatile.Write(ref _readOnlyReplacementNotBefore, now + (long)(delay.TotalSeconds * clock.TimestampFrequency));
        }

        _logger?.ReadOnlyReplacementDeferred(endpoint.Host, endpoint.Port, delay, error);
    }
}
