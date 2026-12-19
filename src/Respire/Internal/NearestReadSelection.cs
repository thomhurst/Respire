using System.Runtime.CompilerServices;
using Respire.Infrastructure;
using Respire.Networking;

namespace Respire.Internal;

/// <summary>One sampling wait budget shared by every candidate and topology retry.</summary>
internal static class NearestReadSelection
{
    internal static long CreateDeadline() => Environment.TickCount64 + ReadLatencySampler.SamplingWaitMilliseconds;

    /// <summary>
    /// Once the shared budget has expired, a newly started probe could not answer before the read
    /// is queued behind it. Selection then reuses existing evidence and starts no new probe.
    /// </summary>
    internal static bool CanStartProbe(long deadline) => deadline - Environment.TickCount64 > 0;

    /// <summary>
    /// Returns <paramref name="selected"/>, or with Nearest sampling the first socket without an
    /// unanswered probe or ROLE validation reservation. Either excludes only its own socket, so siblings
    /// are checked in a fixed order (independent of concurrent cursor movement) before the endpoint is skipped.
    /// </summary>
    internal static RespireConnection? AvoidPendingProbe(RespireConnectionMultiplexer multiplexer, RespireConnection selected,
        ReadLatencySampler<RespireConnection>? sampler, string? preferredZone = null)
        => AvoidPendingProbe(multiplexer, selected, sampler, preferredZone, out _);

    /// <inheritdoc cref="AvoidPendingProbe(RespireConnectionMultiplexer, RespireConnection, ReadLatencySampler{RespireConnection}?, string?)"/>
    /// <param name="multiplexer">The pool that owns <paramref name="selected"/>.</param>
    /// <param name="selected">The connection chosen by the pool's normal rotation.</param>
    /// <param name="sampler">The Nearest sampler, or null when latency sampling is not used.</param>
    /// <param name="preferredZone">The availability zone whose sockets siblings come from.</param>
    /// <param name="sample">
    /// The sample record of the returned connection when it is <paramref name="selected"/>; pass it to
    /// the sampler's latency read to avoid a second lookup. Null when a sibling or nothing is returned.
    /// </param>
    internal static RespireConnection? AvoidPendingProbe(RespireConnectionMultiplexer multiplexer, RespireConnection selected,
        ReadLatencySampler<RespireConnection>? sampler, string? preferredZone,
        out ReadLatencySampler<RespireConnection>.Sample? sample)
    {
        sample = null;

        if (sampler is null)
        {
            return selected;
        }

        var selectedSample = sampler.GetSample(selected);

        if (!selectedSample.IsOccupied)
        {
            sample = selectedSample;
            return selected;
        }

        for (var index = 0; index < multiplexer.ConnectionCount; index++)
        {
            var sibling = preferredZone is null ? multiplexer.GetConnection(index)
                : multiplexer.GetConnectionForZone(preferredZone, index);

            if (!ReferenceEquals(sibling, selected) && !sampler.IsOccupied(sibling))
            {
                return sibling;
            }
        }

        return null;
    }

    internal static CancellationTokenSource? CreateWaitCancellation(long deadline, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var remaining = deadline - Environment.TickCount64;

        if (remaining <= 0)
        {
            return null;
        }

        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(TimeSpan.FromMilliseconds(remaining));
        return source;
    }

    internal static ValueTask<ReadLatencyResult> GetLatencyAsync(ValueTask<ReadLatencyResult> latency, CancellationTokenSource? wait,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (latency.IsCompletedSuccessfully)
        {
            return latency;
        }

        if (wait is not null)
        {
            return WaitAsync(latency, wait.Token, cancellationToken);
        }
        // The shared budget has expired. An unanswered probe still occupies its connection's FIFO,
        // so a read sent there would queue behind it. Candidates without a probe remain eligible
        // because selection starts no new probe after the budget expires.
        return ValueTask.FromResult(ReadLatencyResult.Pending);
    }

    private static async ValueTask<ReadLatencyResult> WaitAsync(ValueTask<ReadLatencyResult> latency, CancellationToken waitToken,
        CancellationToken cancellationToken)
    {
        try
        {
            return await latency.AsTask().WaitAsync(waitToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (waitToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ReadLatencyResult.Pending;
        }
    }
}

/// <summary>Rotated minimum selection with allocation-free warm samples and bounded pending probes.</summary>
/// <remarks>
/// This type owns the common enumeration, sampling order, tie-breaking and minimum selection.
/// Routers retain connection acquisition and publication checks: configured/Sentinel replicas
/// require ROLE/link validation, while Cluster candidates require current slot membership.
/// <para>The router-owned selection transitions are:</para>
/// <list type="table">
/// <listheader><term>State / observation</term><description>Next action</description></listheader>
/// <item><term>Collect candidates</term><description>
/// Rotate eligible candidates and start all available probes before waiting. Reuse fresh samples.
/// </description></item>
/// <item><term>Pending samples</term><description>
/// Wait under the original shared sampling deadline, then recheck connection and role eligibility.
/// An unanswered probe excludes its connection until the FIFO reply completes. Unsampled
/// candidates and completed probes without latency evidence remain eligible. After the shared
/// budget expires, selection starts no new probe, so a late-discovered candidate stays eligible.
/// </description></item>
/// <item><term>Current winner</term><description>
/// Revalidate its owner/membership and return. A usable candidate need not await background discovery.
/// </description></item>
/// <item><term>No current winner, first pass: configured group</term><description>
/// Reselect once from current entries, preserving the sampling deadline and previous failure.
/// </description></item>
/// <item><term>No current winner, first pass: Sentinel</term><description>
/// Join pending/due replica discovery, then reselect once even when endpoint addresses are unchanged.
/// </description></item>
/// <item><term>No current winner, first pass: Cluster</term><description>
/// If owner or replica membership was replaced, reselect directly. Otherwise join the captured
/// range's pending/due refresh when available; a throttled range does not start another refresh.
/// Reselect once from current publication in either case, retaining the original sampling deadline.
/// </description></item>
/// <item><term>No current winner, second pass</term><description>
/// Fail with the retained candidate/discovery error. Do not repeat the failed-selection refresh/retry.
/// </description></item>
/// <item><term>Caller cancellation</term><description>
/// Stop selection and detach its sampling wait; shared physical probes keep their bounded slots.
/// </description></item>
/// </list>
/// <para>The sampling deadline spans both passes. Connection acquisition and topology discovery
/// retain their own existing cancellation, timeout and refresh-throttle rules.</para>
/// </remarks>
internal struct NearestReadSelection<T>
{
    private const int InlineBandCapacity = 8;
    // One band buffer per thread. A selection takes it when it starts and returns it when the caller
    // calls ReleaseBand, so warm latency-band reads reuse it and minimum-only reads never touch it.
    [ThreadStatic]
    private static BandStorage? t_cachedBand;
    private T _selected;
    private long _latency;
    private bool _linked;
    private bool _hasValue;
    private uint _next;
    private int _remaining;
    private int _candidateCount;
    private List<PendingSample>? _pending;
    private int _nextSample;
    private int _sampleOrder;
    private int _selectedOrder;
    private int _priority;
    private readonly long? _tolerance;
    private readonly uint _start;
    private int _currentIndex;
    private bool _enumerating;
    private BandStorage? _band;
    private int _bandCount;

    [InlineArray(InlineBandCapacity)]
    private struct BandBuffer
    {
        private BandSample _element0;
    }

    /// <summary>Band members in candidate order: small groups stay inline, larger ones use the overflow list.</summary>
    private sealed class BandStorage
    {
        internal BandBuffer Inline;
        internal List<BandSample>? Overflow;

        internal void Clear(int count)
        {
            ((Span<BandSample>)Inline)[..Math.Min(count, InlineBandCapacity)].Clear();
            Overflow?.Clear();
        }
    }

    internal readonly record struct PendingSample(T Candidate, ValueTask<ReadLatencyResult> Latency, bool Linked, int Order, int Priority);

    private readonly record struct BandSample(T Candidate, long Latency, bool Linked, int Order, int Priority);

    internal readonly bool HasPendingSamples => _pending is { Count: > 0 };

    internal readonly bool HasPreferredCandidate => _hasValue && _priority == 0;

    internal readonly int SelectedPriority => _priority;

    internal void QueueSample(T candidate, ValueTask<ReadLatencyResult> latency, bool linked = true, int priority = 0)
    {
        var order = _tolerance is not null && _enumerating ? _currentIndex : _sampleOrder;
        _sampleOrder++;

        if (latency.IsCompletedSuccessfully)
        {
            Consider(candidate, latency.Result, linked, order, priority);
        }
        // Without a band, only cold/expired samples allocate; warm minimum selection stays allocation-free.
        else
        {
            (_pending ??= new(4)).Add(new(candidate, latency, linked, order, priority));
        }
    }

    internal bool TryNextSample(out PendingSample sample)
    {
        sample = default;

        if (_pending is null || _nextSample == _pending.Count)
        {
            return false;
        }

        sample = _pending[_nextSample++];
        return true;
    }

    internal NearestReadSelection(uint start, int candidateCount, TimeSpan? tolerance = null)
    {
        this = default;
        _next = start;
        _start = start;
        _tolerance = tolerance?.Ticks;
        _candidateCount = _remaining = candidateCount;

        if (_tolerance is not null)
        {
            _band = t_cachedBand ?? new();
            t_cachedBand = null;
        }
    }

    /// <summary>
    /// Returns the band buffer to this thread's cache once the caller has finished with the band
    /// (after <see cref="TryGet"/>, <see cref="AllBandCandidatesMatch"/> and <see cref="CaptureSnapshot"/>).
    /// A selection that is never released only loses the reuse.
    /// </summary>
    internal void ReleaseBand()
    {
        if (_band is not { } band)
        {
            return;
        }

        band.Clear(_bandCount);
        _band = null;
        _bandCount = 0;
        t_cachedBand = band;
    }

    internal bool TryNext(out int index)
    {
        index = 0;

        if (_remaining == 0)
        {
            return false;
        }

        _remaining--;
        index = (int)(_next++ % (uint)_candidateCount);
        _currentIndex = index;
        _enumerating = true;
        return true;
    }

    internal void Consider(T candidate, ReadLatencyResult sample, bool linked = true, int order = int.MaxValue, int priority = 0)
    {
        if (sample.Kind == ReadLatencyKind.Pending)
        {
            return;
        }

        var latency = sample.Kind == ReadLatencyKind.Measured ? sample.Ticks : long.MaxValue;

        if (_tolerance is not null)
        {
            AddToBand(new BandSample(candidate, latency, linked, order, priority));
        }

        if (_hasValue && (priority > _priority || priority == _priority
            && (_linked && !linked || _linked == linked
                && (latency > _latency || latency == _latency && order >= _selectedOrder))))
        {
            return;
        }

        _selected = candidate;
        _latency = latency;
        _linked = linked;
        _hasValue = true;
        _selectedOrder = order;
        _priority = priority;
    }

    internal bool TryGet(out T selected)
    {
        selected = _selected;

        if (_bandCount > 0)
        {
            // Candidate indices are stable even though probes start in rotated order. The band is
            // kept in candidate order as samples arrive. Rotate within the eligible set, so gaps left
            // by slow nodes do not bias traffic.
            var count = 0;

            for (var index = 0; index < _bandCount; index++)
            {
                if (IsInBand(BandAt(index)))
                {
                    count++;
                }
            }

            var offset = count == 0 ? 0 : (int)(_start % (uint)count);

            for (var index = 0; index < _bandCount; index++)
            {
                var sample = BandAt(index);

                if (!IsInBand(sample) || offset-- != 0)
                {
                    continue;
                }

                selected = sample.Candidate;
                break;
            }
        }

        return _hasValue;
    }

    // Insertion keeps the band sorted by candidate order. Equal orders keep arrival order.
    private void AddToBand(BandSample value)
    {
        var band = _band!;
        var position = _bandCount;

        while (position > 0 && BandAt(position - 1).Order > value.Order)
        {
            position--;
        }

        if (_bandCount >= InlineBandCapacity)
        {
            (band.Overflow ??= []).Add(default);
        }

        for (var index = _bandCount; index > position; index--)
        {
            SetBandAt(index, BandAt(index - 1));
        }

        SetBandAt(position, value);
        _bandCount++;
    }

    // Subtraction cannot overflow: usable measured ticks are nonnegative, and the minimum
    // belongs to this same tier. Unknown samples join only an entirely unmeasured tier.
    private readonly bool IsInBand(BandSample sample)
        => sample.Priority == _priority && sample.Linked == _linked
            && (sample.Latency == long.MaxValue ? _latency == long.MaxValue
                : sample.Latency - _latency <= _tolerance!.Value);

    /// <summary>Revalidates every eligible member before the router publishes a band snapshot.</summary>
    internal bool AllBandCandidatesMatch<TState>(TState state, Func<T, TState, bool> isCurrent)
    {
        for (var index = 0; index < _bandCount; index++)
        {
            var sample = BandAt(index);

            if (IsInBand(sample) && !isCurrent(sample.Candidate, state))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Captures the band in topology order.</summary>
    internal RespireReadRoutingSnapshot CaptureSnapshot(RespireReadFrom policy, int? slot,
        Func<T, RespireEndpoint> endpoint, RespireReadRoutingSnapshot? previous = null)
    {
        var count = 0;
        var unchanged = previous is not null && previous.ReadFrom == policy && previous.ClusterSlot == slot;

        for (var index = 0; index < _bandCount; index++)
        {
            var sample = BandAt(index);

            if (!IsInBand(sample))
            {
                continue;
            }

            unchanged &= previous is not null && count < previous.EligibleEndpoints.Count
                && previous.EligibleEndpoints[count] == endpoint(sample.Candidate);
            count++;
        }

        if (unchanged && count == previous!.EligibleEndpoints.Count)
        {
            return previous;
        }

        var eligible = new RespireEndpoint[count];
        count = 0;

        for (var index = 0; index < _bandCount; index++)
        {
            var sample = BandAt(index);

            if (IsInBand(sample))
            {
                eligible[count++] = endpoint(sample.Candidate);
            }
        }

        return new(policy, slot, Array.AsReadOnly(eligible));
    }

    private readonly BandSample BandAt(int index) => index < InlineBandCapacity
        ? _band!.Inline[index] : _band!.Overflow![index - InlineBandCapacity];

    private readonly void SetBandAt(int index, BandSample value)
    {
        if (index < InlineBandCapacity)
        {
            _band!.Inline[index] = value;
        }
        else
        {
            _band!.Overflow![index - InlineBandCapacity] = value;
        }
    }
}
