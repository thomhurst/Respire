using System.Diagnostics;
using System.Runtime.CompilerServices;
using Respire.Commands;
using Respire.Networking;
using Respire.Protocol;

namespace Respire.Internal;

/// <summary>Demand-driven latency samples, weakly keyed by physical connection.</summary>
internal sealed class ReadLatencySampler<TConnection>(
    Func<TConnection, CancellationToken, ValueTask<long>> measure,
    Func<long>? clock = null) : IAsyncDisposable where TConnection : class
{
    /// <summary>No usable latency estimate; the connection can still be eligible for reads.</summary>
    internal const long Unknown = long.MaxValue;
    // Probe cadence is independent of the selection/measurement wait budget.
    internal const long IntervalMilliseconds = 1_000;
    internal const long MaximumAgeMilliseconds = 10_000;
    internal const int MaximumConcurrentProbes = 4;
    private static readonly ConditionalWeakTable<TConnection, Sample>.CreateValueCallback s_createSample = static _ => new();
    private readonly ConditionalWeakTable<TConnection, Sample> _samples = new();
    private readonly ConditionalWeakTable<object, StrongBox<long>> _connectionFailures = new();
    private readonly Lock _gate = new();
    private readonly List<Task> _running = [];
    private readonly CancellationTokenSource _stop = new();
    private int _disposed;
    // Recorded connection failures. Healthy reads skip the failure table while it is zero. A failed
    // key that is collected before it succeeds keeps the count above zero, which only disables the skip.
    private int _failureCount;
    private long _started;
    private long _reservationSequence;

    internal long SamplesStarted => Volatile.Read(ref _started);

    internal int RecordedFailures => Volatile.Read(ref _failureCount);

    private long Now => clock?.Invoke() ?? Environment.TickCount64;

    internal bool HasPendingProbe(TConnection connection)
        => _samples.TryGetValue(connection, out var sample) && sample.Current.Pending is not null;

    /// <summary>
    /// True while an unanswered probe or a ROLE validation reservation owns this connection's FIFO.
    /// Selection treats either as occupied, since sampling reports both as <see cref="ReadLatencyResult.Pending"/>.
    /// </summary>
    internal bool IsOccupied(TConnection connection)
        => _samples.TryGetValue(connection, out var sample) && sample.IsOccupied;

    /// <summary>
    /// Returns this connection's sample record, creating it if needed. Selection checks occupancy on the
    /// record and passes it to <see cref="GetLatencyAsync(TConnection, Sample?, CancellationToken, long?)"/>,
    /// so one table lookup serves both.
    /// </summary>
    internal Sample GetSample(TConnection connection) => _samples.GetValue(connection, s_createSample);

    internal bool TryReserveForValidation(TConnection connection, out ValidationReservation reservation)
    {
        reservation = default;
        var sample = GetSample(connection);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            var state = sample.Current;

            if (state.Pending is not null || state.Reservation != 0)
            {
                return false;
            }

            var identity = ++_reservationSequence;
            sample.Publish(state.WithReservation(identity));
            reservation = new(this, connection, identity);
            return true;
        }
    }

    private void ReleaseValidationReservation(TConnection connection, long identity)
    {
        lock (_gate)
        {
            if (_samples.TryGetValue(connection, out var sample) && sample.Current.Reservation == identity)
            {
                sample.Publish(sample.Current.WithReservation(0));
            }
        }
    }

    internal bool CanConnect(object candidate)
        => Volatile.Read(ref _failureCount) == 0
            || !_connectionFailures.TryGetValue(candidate, out var retry) || Now >= Volatile.Read(ref retry.Value);

    internal void ConnectionFailed(object candidate)
    {
        var retryAt = Now + IntervalMilliseconds;

        lock (_gate)
        {
            if (_connectionFailures.TryGetValue(candidate, out var retry))
            {
                Volatile.Write(ref retry.Value, retryAt);
                return;
            }
            // Publish the entry before the count, so a reader that sees the count also finds the entry.
            _connectionFailures.Add(candidate, new(retryAt));
            Interlocked.Increment(ref _failureCount);
        }
    }

    internal void ConnectionSucceeded(object candidate)
    {
        if (Volatile.Read(ref _failureCount) == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_connectionFailures.Remove(candidate))
            {
                Interlocked.Decrement(ref _failureCount);
            }
        }
    }

    // probeDeadline: selection's shared sampling deadline. It is checked under the probe-publication
    // gate, so a caller delayed past the budget reports only existing evidence instead of starting a
    // probe that could not answer in time. An outstanding probe is still returned so its connection stays excluded.
    internal ValueTask<ReadLatencyResult> GetLatencyAsync(TConnection connection, CancellationToken cancellationToken,
        long? probeDeadline = null)
        => GetLatencyAsync(connection, null, cancellationToken, probeDeadline);

    /// <param name="connection">The connection to sample.</param>
    /// <param name="sample">The record <see cref="GetSample"/> returned for <paramref name="connection"/>, or null to look it up.</param>
    /// <param name="cancellationToken">Cancels this caller's wait for an outstanding probe.</param>
    /// <param name="probeDeadline">The selection's shared sampling deadline.</param>
    internal ValueTask<ReadLatencyResult> GetLatencyAsync(TConnection connection, Sample? sample, CancellationToken cancellationToken,
        long? probeDeadline = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        sample ??= GetSample(connection);
        var now = Now;
        // Writers replace the whole immutable state under _gate, so one read is a consistent snapshot.
        // Read it after the clock: a ROLE reservation taken while the clock was read must still exclude this socket.
        var state = sample.Current;
        // ROLE owns this socket until validation completes. Exclude it without starting
        // a probe or publishing a cached estimate to a concurrent selection.
        if (state.Reservation != 0)
        {
            return ValueTask.FromResult(ReadLatencyResult.Pending);
        }

        if (state.Pending is null && now < state.NextAttempt)
        {
            return ValueTask.FromResult(state.Estimate(now));
        }

        Task<ReadLatencyResult>? pending;
        Probe? start = null;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            // Changed snapshots and probe starts share the ROLE reservation gate.
            // Pending also means ROLE owns the FIFO, not only an outstanding PING.
            state = sample.Current;

            if (state.Reservation != 0)
            {
                return ValueTask.FromResult(ReadLatencyResult.Pending);
            }

            pending = state.Pending;
            // No queue of health checks: callers without a sample can still select a
            // healthy connection without latency evidence when all four slots are busy.
            if (pending is null && now >= state.NextAttempt && _running.Count < MaximumConcurrentProbes
                && (probeDeadline is not { } deadline || NearestReadSelection.CanStartProbe(deadline)))
            {
                start = new();
                _running.Add(start.Finished.Task);
                pending = start.Result.Task;
                sample.Publish(state.WithProbe(pending, now + IntervalMilliseconds));
                Interlocked.Increment(ref _started);
            }

            if (pending is null)
            {
                return ValueTask.FromResult(state.Estimate(now));
            }
        }

        if (start is not null)
        {
            _ = MeasureAsync(connection, sample, start);
        }
        // A fresh estimate cannot bypass an outstanding command in this connection's FIFO.
        return new ValueTask<ReadLatencyResult>(pending.WaitAsync(cancellationToken));
    }

    private async Task MeasureAsync(TConnection connection, Sample sample, Probe probe)
    {
        var latency = Unknown;
        Task<long>? operation = null;

        try
        {
            // The deadline bounds selection's wait, not the lifetime of an accepted PING.
            // Canceling SendAsync would detach its waiter while its reply still owns a FIFO
            // position. Retain the probe slot until that command completes, so a stalled peer
            // cannot accumulate one abandoned PING per second when CommandTimeout is disabled.
            operation = measure(connection, _stop.Token).AsTask();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            deadline.CancelAfter(ReadLatencySampler.SamplingWaitMilliseconds);
            var elapsed = await operation.WaitAsync(deadline.Token).ConfigureAwait(false);

            if (elapsed >= 0 && elapsed != Unknown)
            {
                var previous = sample.Current;
                latency = !previous.HasMeasurement ? elapsed : previous.Latency + (elapsed - previous.Latency) / 4;
            }
        }
        catch
        {
            // Sampling is advisory. ACL denial, timeout, or transport failure removes latency
            // evidence; the router still decides connection and role eligibility independently.
        }
        // An unanswered probe still occupies this connection's FIFO. Distinguish it
        // from an unsampled or ACL-denied candidate that can safely accept a read.
        var result = !_stop.IsCancellationRequested && operation is { IsCompleted: false }
            ? ReadLatencyResult.Pending
            : latency == Unknown ? ReadLatencyResult.Unknown : ReadLatencyResult.Measured(latency);

        lock (_gate)
        {
            // Failure deliberately invalidates even a young estimate: do not retain a known-fast
            // ranking after contrary probe evidence. Recovery starts a new, unsmoothed estimate.
            sample.Publish(result.Kind == ReadLatencyKind.Measured
                ? sample.Current.WithMeasurement(result.Ticks, Now) : sample.Current.WithoutMeasurement());
            probe.Result.TrySetResult(result);
        }
        // A late reply is observed but not used as a latency estimate. Disposal cancels the
        // underlying wait and then closes the client's connections through its normal lifecycle.
        if (operation is not null)
        {
            try
            {
                await operation.ConfigureAwait(false);
            }
            catch (Exception) { }
        }

        lock (_gate)
        {
            sample.Publish(sample.Current.WithProbe(null, sample.Current.NextAttempt));
            _running.Remove(probe.Finished.Task);
            probe.Finished.TrySetResult();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task[] running;

        lock (_gate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            running = _running.ToArray();
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(running).ConfigureAwait(false);
        _samples.Clear();

        lock (_gate)
        {
            _connectionFailures.Clear();
            Volatile.Write(ref _failureCount, 0);
        }

        _stop.Dispose();
    }

    /// <summary>One connection's sampling record. Its state changes at most a few times per probe interval.</summary>
    internal sealed class Sample
    {
        private SampleState _state = SampleState.Initial;

        internal SampleState Current => Volatile.Read(ref _state);

        internal bool IsOccupied
        {
            get
            {
                var state = Current;
                return state.Pending is not null || state.Reservation != 0;
            }
        }

        // Callers hold the sampler's _gate, so read-modify-write updates never race.
        internal void Publish(SampleState state) => Volatile.Write(ref _state, state);
    }

    /// <summary>An immutable snapshot of one connection's measurement, probe and ROLE reservation.</summary>
    internal sealed class SampleState(bool hasMeasurement, long latency, long measuredAt, long nextAttempt,
        Task<ReadLatencyResult>? pending, long reservation)
    {
        internal static readonly SampleState Initial = new(false, 0, 0, 0, null, 0);

        internal bool HasMeasurement
        {
            get;
        } = hasMeasurement;

        internal long Latency
        {
            get;
        } = latency;

        internal long MeasuredAt
        {
            get;
        } = measuredAt;

        internal long NextAttempt
        {
            get;
        } = nextAttempt;

        internal Task<ReadLatencyResult>? Pending
        {
            get;
        } = pending;

        internal long Reservation
        {
            get;
        } = reservation;

        internal ReadLatencyResult Estimate(long now)
            => HasMeasurement && now - MeasuredAt < MaximumAgeMilliseconds ? ReadLatencyResult.Measured(Latency) : ReadLatencyResult.Unknown;

        internal SampleState WithReservation(long identity) => new(HasMeasurement, Latency, MeasuredAt, NextAttempt, Pending, identity);

        internal SampleState WithProbe(Task<ReadLatencyResult>? probe, long nextAttempt)
            => new(HasMeasurement, Latency, MeasuredAt, nextAttempt, probe, Reservation);

        internal SampleState WithMeasurement(long value, long at) => new(true, value, at, NextAttempt, Pending, Reservation);

        internal SampleState WithoutMeasurement() => new(false, 0, 0, NextAttempt, Pending, Reservation);
    }

    internal readonly struct ValidationReservation(
        ReadLatencySampler<TConnection> owner, TConnection connection, long identity) : IDisposable
    {
        // Identity makes repeated disposal (including a copied lease) harmless after
        // another validation has reserved the same connection.
        public void Dispose() => owner?.ReleaseValidationReservation(connection, identity);
    }

    private sealed class Probe
    {
        internal readonly TaskCompletionSource<ReadLatencyResult> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

internal static class ReadLatencySampler
{
    internal const int SamplingWaitMilliseconds = 1_000;
    private static readonly RawCommand s_ping = new(RespCommands.Ping);

    internal static ReadLatencySampler<RespireConnection> Create(Func<long>? clock = null) => new(MeasureAsync, clock);

    internal static async ValueTask<long> MeasureAsync(RespireConnection connection, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        // Keep observing the physical reply after selection's budget expires. Per-command
        // deadlines detach waiters, so this advisory command uses the sampler's wait budget
        // instead; the connection's receive watchdog remains active.
        using var reply = await connection.SendAsync(s_ping, cancellationToken,
            armCommandDeadline: false, pinToConnection: true).ConfigureAwait(false);
        return reply.AsSpan().SequenceEqual("PONG"u8)
            ? Stopwatch.GetElapsedTime(started).Ticks
            : ReadLatencySampler<RespireConnection>.Unknown;
    }
}
