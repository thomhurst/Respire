using Respire.Infrastructure;
using Respire.Networking;

namespace Respire.Internal;

internal sealed partial class ReadEndpointRouter
{
    private const int BacklogRetryDelayMilliseconds = 25;
    private RespireConnectionMultiplexer.ReconnectBacklog? _backlog;
    // Eligibility survives membership replacement, but a primary fallback does not initialize the strict replica route.
    private const int SelectedConnection = 1;
    private const int SelectedReplica = 2;
    private int _selectionHistory;
    // Tracks read selections, which can connect a replica without the primary. The core tracks primary
    // attempts separately, so a selection that falls back to the primary is recorded in both.
    private readonly InitialConnectionState _initialConnection = new();

    private void RecordSelection(bool replica)
    {
        var required = replica ? SelectedConnection | SelectedReplica : SelectedConnection;
        // A primary selection racing the first replica selection must never clear its bit.
        if ((Volatile.Read(ref _selectionHistory) & required) != required)
        {
            Interlocked.Or(ref _selectionHistory, required);
        }
    }

    internal sealed class BacklogSelectionRequiredException : Exception
    {
    }

    internal bool IsBacklogDraining => Volatile.Read(ref _backlog)?.IsRunning == true;

    internal bool CanQueue(RespireBacklogPolicy policy, RespireReadFrom readFrom) => policy == RespireBacklogPolicy.Queue
        && (Volatile.Read(ref _selectionHistory) & (readFrom == RespireReadFrom.Replica ? SelectedReplica : SelectedConnection)) != 0;

    internal async ValueTask<RespireConnection?> SelectForDispatchAsync(RespireBacklogPolicy policy, RespireReadFrom readFrom,
        CancellationToken token, RespireTelemetry.ErrorObservation observation,
        bool cursorRead = false, ReadAffinity? affinity = null)
    {
        ThrowIfDisposed();
        token.ThrowIfCancellationRequested();
        ThrowIfNoConfiguredReplica(readFrom);

        if (CanQueue(policy, readFrom) && IsBacklogDraining)
        {
            return null;
        }

        var initial = HasConnectedInitially ? null : _initialConnection;

        if (initial is not null && policy == RespireBacklogPolicy.FailFast)
        {
            AdmitInitialRead(initial, readFrom);
        }

        initial?.Begin();
        Exception? failure = null;

        try
        {
            var connection = await SelectBacklogHeadAsync(readFrom, token, observation, cursorRead, affinity,
                readyOnly: CanQueue(policy, readFrom)).ConfigureAwait(false);
            return CanQueue(policy, readFrom) && IsBacklogDraining ? null : connection;
        }
        catch (BacklogSelectionRequiredException) { return null; }
        catch (Exception error) when (CanQueue(policy, readFrom) && IsUnavailable(error, token))
        {
            failure = error;
            ThrowIfTerminal(readFrom, error);
            return null;
        }
        catch (Exception error)
        {
            failure = error;
            throw;
        }
        finally { initial?.Complete(failure); }
    }

    // A connected primary leaves only replica setup, which has its own fallback and cooldown.
    private bool HasConnectedInitially => Volatile.Read(ref _selectionHistory) != 0 || core.HasConnectedInitially;

    private void AdmitInitialRead(InitialConnectionState state, RespireReadFrom readFrom)
    {
        if (state.TryClaimFirstAttempt())
        {
            return;
        }

        state.Retry(async () =>
        {
            try
            {
                // Only the selection matters: it connects the route that later reads use.
                _ = await SelectForDispatchAsync(RespireBacklogPolicy.Queue, readFrom, _lifetime.Token,
                    observation: default).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Selection already recorded each failed candidate, and the state keeps the final
                // error as the cause of later rejections.
            }
        });

        if (!HasConnectedInitially)
        {
            throw core.CreateInitialConnectionFailure(state.LastError);
        }
    }

    internal ValueTask<T> EnqueueAsync<T>(RespireReadFrom readFrom,
        Func<RespireConnection, CancellationToken, ValueTask<T>> dispatch, CancellationToken token,
        RespireTelemetry.ErrorObservation observation, bool cursorRead = false, ReadAffinity? affinity = null)
    {
        ThrowIfNoConfiguredReplica(readFrom);
        // Dispatch only sends fresh cursors here. Selection may have pinned one before a
        // concurrent drain won admission; no server has issued that cursor yet.
        if (cursorRead && affinity is not null)
        {
            affinity.Replica = null;
            affinity.Primary = null;
        }

        RespireConnectionMultiplexer.ReconnectBacklog backlog;

        lock (_entriesGate)
        {
            ThrowIfDisposed();
            backlog = _backlog ??= new(core.Options.BacklogCapacity, _lifetime.Token,
                ThrowIfDisposed, static () => null,
                static _ => throw new InvalidOperationException("A read backlog head must supply its read policy."),
                failAllOnTerminal: false);
        }

        return backlog.EnqueueAsync(dispatch, token, async wait =>
        {
            // A resolver bounds candidates within one round, not the number of rounds.
            // Each queued Sentinel read owns its retry budget, as the primary backlog does.
            var discoveryBudget = core.Sentinel is null ? null : new SentinelRetryBudget(core.Options.ReconnectPolicy);

            while (true)
            {
                ThrowIfDisposed();
                wait.ThrowIfCancellationRequested();
                // A strict replica round cannot attempt recovery while every candidate is
                // cooling down. Poll membership without spending this head's retry budget.
                // Fallback policies still have an eligible primary attempt of their own.
                if (discoveryBudget is not null && readFrom == RespireReadFrom.Replica
                    && !IsSentinelRefreshDue() && AreAllReplicasCoolingDown())
                {
                    await Task.Delay(BacklogRetryDelayMilliseconds, wait).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    return await SelectBacklogHeadAsync(readFrom, wait, observation, cursorRead, affinity,
                    reselectSharedCursor: true).ConfigureAwait(false);
                }
                catch (Exception error) when (IsUnavailable(error, wait))
                {
                    wait.ThrowIfCancellationRequested();
                    ThrowIfDisposed();
                    ThrowIfTerminal(readFrom, error);
                    var delay = TimeSpan.FromMilliseconds(BacklogRetryDelayMilliseconds);

                    if (discoveryBudget is not null)
                    {
                        if (!discoveryBudget.TryStartRetry())
                        {
                            throw new RespireReconnectLimitException("Sentinel read backlog recovery exhausted its configured attempts.", error)
                            { Endpoint = error is RespireException failure ? failure.Endpoint : null, HasAmbiguousEndpoint = true };
                        }

                        var retryDelay = discoveryBudget.GetDelay();

                        if (retryDelay > delay)
                        {
                            delay = retryDelay;
                        }
                    }
                    // The selector owns discovery throttling, ROLE freshness, cooldown and
                    // fallback. Bound demand retries without pinning a retired generation.
                    await Task.Delay(delay, wait).ConfigureAwait(false);
                }
            }
        });
    }

    private bool AreAllReplicasCoolingDown()
    {
        var endpoints = Volatile.Read(ref _replicas);

        if (endpoints.Length == 0)
        {
            return false;
        }

        foreach (var endpoint in endpoints)
        {
            if (!_entries.TryGetValue(endpoint, out var entry) || !entry.IsCoolingDown)
            {
                return false;
            }
        }

        return ReferenceEquals(endpoints, Volatile.Read(ref _replicas));
    }

    private async ValueTask<RespireConnection> SelectBacklogHeadAsync(RespireReadFrom readFrom,
        CancellationToken token, RespireTelemetry.ErrorObservation observation, bool cursorRead, ReadAffinity? affinity,
        bool readyOnly = false, bool reselectSharedCursor = false)
    {
        var connection = cursorRead
            ? await GetCursorConnectionAsync(readFrom, affinity, false, token, observation, readyOnly, reselectSharedCursor).ConfigureAwait(false)
            : await GetConnectionAsync(readFrom, token, observation, readyOnly).ConfigureAwait(false);

        if (cursorRead && (Volatile.Read(ref _selectionHistory) & SelectedReplica) == 0)
        {
            var replica = false;

            foreach (var entry in _entries.Values)
            {
                if (ReferenceEquals(entry.RecoveryOwner, connection.Multiplexer))
                {
                    replica = true;
                    break;
                }
            }

            RecordSelection(replica);
        }

        return connection;
    }

    private void ThrowIfTerminal(RespireReadFrom readFrom, Exception error)
    {
        ThrowIfNoConfiguredReplica(readFrom);
        // Cooldown and Nearest probe throttling may hide a terminal candidate error on
        // the next pass. Inspect current recovery owners without starting another attempt.
        // Sentinel can still replace a primary generation through discovery.
        if (readFrom != RespireReadFrom.Replica
            && (core.Sentinel is not null || !IsExhausted(core.Multiplexer)))
        {
            return;
        }

        var endpoints = Volatile.Read(ref _replicas);

        if (endpoints.Length == 0 && readFrom == RespireReadFrom.Replica)
        {
            return;
        }

        foreach (var endpoint in endpoints)
        {
            if (!_entries.TryGetValue(endpoint, out var entry) || !IsExhausted(entry.RecoveryOwner))
            {
                return;
            }
        }
        // A concurrent topology publication makes this exhaustion snapshot inconclusive.
        // The head retries against that publication instead of failing on retired owners.
        if (!ReferenceEquals(endpoints, Volatile.Read(ref _replicas)))
        {
            return;
        }

        throw TerminalFailure(error);

        static bool IsExhausted(RespireConnectionMultiplexer? owner)
        {
            if (owner is null)
            {
                return false;
            }

            try
            {
                owner.ThrowIfRecoveryExhausted();
                return false;
            }
            catch (RespireReconnectLimitException) { return true; }
        }
    }

    private void ThrowIfNoConfiguredReplica(RespireReadFrom readFrom)
    {
        if (readFrom == RespireReadFrom.Replica && core.Sentinel is null && Volatile.Read(ref _replicas).Length == 0)
        {
            throw new RespireConnectionException("No eligible read replicas are configured or known to Sentinel.");
        }
    }

    private static RespireReconnectLimitException TerminalFailure(Exception error)
        => error as RespireReconnectLimitException
            ?? new RespireReconnectLimitException("All eligible read connections exhausted recovery.", error)
            { HasAmbiguousEndpoint = true };
}
