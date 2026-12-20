using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Respire.Internal;
using Respire.Protocol;

namespace Respire.Networking;

/// <summary>
/// Runs the caller continuations of one connection's replies on the thread pool, one work item
/// per receive drain instead of one per command. Under pipelined load a single socket read
/// carries many replies; waking a pool thread for each burns far more CPU in thread-pool
/// semaphore churn than the continuations themselves cost. Batches execute serially in wire
/// order. Pool-dispatched continuations (<see cref="AdaptiveDispatch"/> or thread-pool mode)
/// keep that order of dispatch while isolating caller code.
/// </summary>
/// <remarks>
/// <para>
/// Completion happens in two phases. <see cref="Add"/> publishes each reply on its source as
/// the receive loop parses it, without running caller code, and queues the source only when
/// its caller had already registered a continuation. The runner then invokes those
/// continuations. A caller that awaits a burst of replies in order therefore resumes once and
/// finds the rest already complete, instead of suspending again for each of them.
/// </para>
/// <para>
/// Single producer: only the receive loop calls <see cref="Add"/> and <see cref="Flush"/>,
/// so the filling buffer needs no synchronization; only the handoff does. Processed buffers
/// return to a small spare list, so steady state allocates nothing.
/// </para>
/// <para>
/// Serial delivery has one escape hatch. When replies have waited behind a runner that made
/// no progress for the stall threshold, <see cref="RescueStalledRunner(long, long)"/> moves
/// them to a new runner so a continuation blocking on another reply from this connection
/// cannot deadlock it. Rescued replies are still delivered in wire order among themselves,
/// but they then run concurrently with the continuation that stalled, so a continuation that
/// is merely slow (not blocked) for longer than the threshold also loses its ordering
/// relative to later replies. Callers must not block inside continuations; the rescue exists
/// so that doing so degrades instead of hanging.
/// </para>
/// </remarks>
internal sealed class CompletionScheduler : IThreadPoolWorkItem
{
    private const int InitialBatchSize = 64;

    /// <summary>Deferring more than this inside one drain flushes early, bounding both the
    /// first reply's added latency and the recycled buffer size.</summary>
    private const int MaxBatchSize = 256;

    // Deep drains can reuse more small batches without retaining more entry storage
    // than four maximum-size batches. Both limits apply under the handoff gate.
    // Only cleared spares count here; pending, filling and active arrays own live
    // work. Array headers and the reference list are additional storage.
    private const int MaxSpareBuffers = 16;
    private const int MaxSpareEntries = 4 * MaxBatchSize;

    /// <summary>While the adaptive dispatch window is open, how many waiting replies dispatch per
    /// window check.</summary>
    private const int DispatchWindowCheckInterval = 16;

    private readonly Lock _gate = new();

    // Fields written for every reply: the receive loop's filling buffer and the runner's claim
    // and dispatch policy. See HotFields for the layout.
    private HotFields _hot = new() { Filling = new PendingResponse[InitialBatchSize] };

    // Gate-protected: batches awaiting the runner (oldest first) and recycled buffers.
    private Batch[] _pending = new Batch[4];
    private int _pendingHead;
    private int _pendingCount;
    private PendingResponse?[]?[] _spares = new PendingResponse?[]?[4];
    private int _spareCount;
    private int _spareEntryCount;

    /// <summary>Copies spare-storage facts for friend tests without exposing pooled arrays or entries.</summary>
    internal SpareStorageSnapshot InspectSpareStorageForTests()
    {
        lock (_gate)
        {
            var lengths = new List<int>();
            var cleared = true;

            foreach (var buffer in _spares)
            {
                if (buffer is null)
                {
                    continue;
                }

                lengths.Add(buffer.Length);

                foreach (var entry in buffer)
                {
                    if (entry is not null)
                    {
                        cleared = false;
                    }
                }
            }

            return new(lengths.ToArray(), Unsafe.SizeOf<PendingResponse>(), cleared, _spareCount, _spareEntryCount);
        }
    }

    internal readonly record struct SpareStorageSnapshot(
        int[] BufferLengths, int EntrySize, bool EntriesCleared, int TrackedBufferCount, int TrackedEntryCount);

    /// <summary>
    /// When set, continuations that keep running long enough to hold up the replies queued
    /// behind them move to the thread pool for a while (see <see cref="AdaptiveDispatch"/>).
    /// Set once by the owning connection before any reply is delivered.
    /// </summary>
    internal bool AdaptiveDispatchEnabled
    {
        get; set;
    }

    /// <summary>How long a tripped dispatch window stays open. Tests lengthen it so runner pauses
    /// cannot close the window mid-batch.</summary>
    internal long AdaptiveDispatchWindowTicks
    {
        get; init;
    } = AdaptiveDispatch.WindowTicks;

    private bool _running;
    private bool _executing;
    private TaskCompletionSource? _idleWaiter;

    // Gate-protected: the batch being delivered and the delivery generation, which advances
    // for every batch and every handoff.
    private PendingResponse?[]? _activeItems;
    private int _activeCount;
    private int _generation;

    // Touched only by the stall watcher.
    private long _observedClaim = -1;
    private long _observedSince;

    // Wakes the connection's stall watcher when replies may be waiting behind a runner, so
    // idle connections pay nothing for the rescue.
    private readonly AsyncFlushSignal _stallWatch = new();

    // 1 while the stall watcher is awake or a wake is pending. Arming signals only on the 0 -> 1
    // transition, so pipelined bursts that arrive while the watcher is awake pay one read.
    private int _stallWatchArmed;

    // A runner thread keeps these after its delivery is handed off. That is safe: the stale
    // generation no longer matches, so a later ReleaseCurrentRunner on this thread is a no-op.
    [ThreadStatic]
    private static CompletionScheduler? t_runnerScheduler;

    [ThreadStatic]
    private static int t_runnerGeneration;

    // Entries are sources whose reply is already published and whose caller continuation is
    // registered; delivering one means invoking that continuation.
    internal readonly struct Batch(PendingResponse?[] items, int count)
    {
        public readonly PendingResponse?[] Items = items;
        public readonly int Count = count;
    }

    /// <summary>
    /// Keeps the fields written for every reply at least 128 bytes from each other and from
    /// the scheduler's other fields, so the receive loop and the runner do not share a 64- or
    /// 128-byte cache line, wherever the runtime places this struct in the object.
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 424)]
    private struct HotFields
    {
        // Producer-owned; touched only by the receive loop, never under the gate.
        [FieldOffset(128)]
        public PendingResponse?[] Filling;

        [FieldOffset(136)]
        public int FillingCount;

        // (generation << 32) | next unclaimed index of the active batch. The runner claims each
        // reply by CAS before delivering it, so a handoff takes the unclaimed tail atomically
        // even while the runner is inside a caller continuation.
        [FieldOffset(272)]
        public long Claim;

        // Deliberately unsynchronized: it is only a heuristic. A racing handoff runner may also
        // update it, and on 32-bit runtimes a torn window end can occur; either way only the
        // window shifts.
        [FieldOffset(280)]
        public AdaptiveDispatch Adaptive;
    }

    /// <summary>
    /// Publishes one reply on its source and, when its caller is already waiting, defers the
    /// continuation. Receive loop only.
    /// </summary>
    public void Add(PendingResponse source, in RespValue value)
    {
        if (!source.TryReserveResult())
        {
            RespireTelemetry.RecordDiscardedError(in value, source.CommandName, source.ErrorAttempts, source.ErrorEndpoint);
            value.Dispose();
            source.ReleaseRef();
            return;
        }

        if (!source.PublishReservedResult(in value))
        {
            // Nobody waits yet (or this was a multi-reply source's intermediate reply): the
            // caller finds the result when it next looks, with no continuation to run.
            source.ReleaseRef();
            return;
        }

        if (_hot.FillingCount == _hot.Filling.Length)
        {
            Array.Resize(ref _hot.Filling, Math.Min(MaxBatchSize, _hot.Filling.Length * 2));
        }

        _hot.Filling[_hot.FillingCount++] = source;

        if (_hot.FillingCount >= MaxBatchSize)
        {
            Flush();
        }
    }

    /// <summary>
    /// Hands deferred completions to the runner. The receive loop calls this before every
    /// await so parsed replies never wait on socket readiness.
    /// </summary>
    public void Flush()
    {
        if (FlushDeferred())
        {
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);
        }
    }

    /// <summary>
    /// Hands deferred completions to the runner like <see cref="Flush"/>, but when that makes
    /// a runner necessary it returns <see langword="true"/> instead of queueing one. The
    /// caller then owns the runner and must call <see cref="Execute()"/> or
    /// <see cref="ScheduleRunner"/> exactly once.
    /// </summary>
    public bool FlushDeferred()
    {
        if (_hot.FillingCount == 0)
        {
            return false;
        }

        var batch = new Batch(_hot.Filling, _hot.FillingCount);
        PendingResponse?[]? replacement = null;
        bool schedule;

        lock (_gate)
        {
            if (_pendingCount == _pending.Length)
            {
                GrowPending();
            }

            _pending[(_pendingHead + _pendingCount) % _pending.Length] = batch;
            _pendingCount++;

            replacement = TakeSpareLocked();

            schedule = !_running;
            _running = true;
        }

        StartFilling(replacement);

        if (!schedule)
        {
            // Queued behind a runner that is already delivering.
            ArmStallWatch();
        }

        return schedule;
    }

    /// <summary>
    /// Hands deferred completions to the runner like <see cref="FlushDeferred"/>, for a caller
    /// that runs the runner on the current thread straight away. When no runner is running,
    /// the drained batch becomes the active batch here, under the same gate acquisition,
    /// instead of being queued and dequeued again. On <see langword="true"/> the caller owns
    /// that runner and must call <see cref="Execute(in ActivatedBatch)"/> with
    /// <paramref name="activated"/> exactly once, without queueing it.
    /// </summary>
    public bool TryFlushForDelivery(out ActivatedBatch activated)
    {
        activated = default;

        if (_hot.FillingCount == 0)
        {
            return false;
        }

        var batch = new Batch(_hot.Filling, _hot.FillingCount);
        PendingResponse?[]? replacement = null;
        bool owned;

        lock (_gate)
        {
            // Nothing is pending while no runner is running: a runner only goes idle with an
            // empty queue, and a handoff keeps one running while replies remain.
            owned = !_running;

            if (owned)
            {
                // The batch is active but neither claimed nor executing until Execute starts
                // delivering it, exactly like a queued batch: the stall rescue only hands off an
                // executing runner, so it cannot move replies past a first reply that this
                // thread has not invoked yet, and the waiting-reply counts include that reply.
                _running = true;
                var generation = ++_generation;
                _activeItems = batch.Items;
                _activeCount = batch.Count;
                Volatile.Write(ref _hot.Claim, (long)generation << 32);
                activated = new ActivatedBatch(batch, generation);
            }
            else
            {
                if (_pendingCount == _pending.Length)
                {
                    GrowPending();
                }

                _pending[(_pendingHead + _pendingCount) % _pending.Length] = batch;
                _pendingCount++;
            }

            replacement = TakeSpareLocked();
        }

        StartFilling(replacement);

        if (!owned)
        {
            // Queued behind a runner that is already delivering.
            ArmStallWatch();
        }

        return owned;
    }

    /// <summary>
    /// A batch that <see cref="TryFlushForDelivery"/> made the active batch, with its first
    /// reply claimed, for the caller to deliver through <see cref="Execute(in ActivatedBatch)"/>.
    /// </summary>
    internal readonly struct ActivatedBatch
    {
        internal ActivatedBatch(Batch batch, int generation)
        {
            Batch = batch;
            Generation = generation;
        }

        internal Batch Batch
        {
            get;
        }

        internal int Generation
        {
            get;
        }
    }

    /// <summary>
    /// Wakes the stall watcher unless it is already awake. Call after publishing the waiting
    /// replies under the gate: <see cref="TryParkStallWatch"/> clears the flag before it checks
    /// for waiting replies under the same gate, so either this call sees the cleared flag or
    /// the watcher sees the replies.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ArmStallWatch()
    {
        if (Volatile.Read(ref _stallWatchArmed) == 0)
        {
            ArmStallWatchSlow();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ArmStallWatchSlow()
    {
        if (Interlocked.CompareExchange(ref _stallWatchArmed, 1, 0) == 0)
        {
            _stallWatch.Signal();
        }
    }

    /// <summary>
    /// Called by the stall watcher when its last checks found nothing waiting. Returns
    /// <see langword="true"/> when it may park on <see cref="WaitForPossibleStallAsync"/>; the
    /// next reply that queues behind a runner wakes it again. Returns <see langword="false"/>
    /// when replies queued meanwhile and the watcher should keep checking.
    /// </summary>
    internal bool TryParkStallWatch()
    {
        // Full fence: the clear is visible before the check below reads the queue.
        Interlocked.Exchange(ref _stallWatchArmed, 0);

        if (!HasWaitingReplies)
        {
            return true;
        }

        // Replies are waiting. Keep watching unless an arming call won the flag first; its
        // signal then wakes the parked watcher at once.
        return Interlocked.CompareExchange(ref _stallWatchArmed, 1, 0) != 0;
    }

    /// <summary>Queues the runner that <see cref="FlushDeferred"/> handed to the caller.</summary>
    public void ScheduleRunner() => ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);

    public void Execute() => Execute(default);

    /// <summary>
    /// Runs the runner that <see cref="FlushDeferred"/> or <see cref="TryFlushForDelivery"/>
    /// handed to the caller. Pass the batch that <see cref="TryFlushForDelivery"/> activated,
    /// or <see langword="default"/> to start from the queue.
    /// </summary>
    internal void Execute(in ActivatedBatch activated)
    {
        var previousScheduler = t_runnerScheduler;
        var previousGeneration = t_runnerGeneration;

        try
        {
            ExecuteCore(activated);
        }
        finally
        {
            t_runnerScheduler = previousScheduler;
            t_runnerGeneration = previousGeneration;
        }
    }

    private void ExecuteCore(ActivatedBatch activated)
    {
        PendingResponse?[]? delivered = null;
        var generation = 0;
        var batch = activated.Batch;

        while (true)
        {
            bool armStallWatch;

            if (delivered is null && batch.Items is not null)
            {
                // TryFlushForDelivery already made this batch the active one under the gate.
                // Claim the first reply, then publish that this runner executes, so a rescue
                // that sees it executing also sees the claim. Neither write needs the gate:
                // until _executing is set nothing else can hand off or claim from this batch.
                generation = activated.Generation;
                Volatile.Write(ref _hot.Claim, ((long)generation << 32) | 1);
                Volatile.Write(ref _executing, true);
                armStallWatch = batch.Count > 1;
            }
            else
            {
                lock (_gate)
                {
                    if (delivered is not null)
                    {
                        RetainSpareLocked(delivered);

                        // Handed off while delivering: the replacement runner owns what is left.
                        if (_generation != generation)
                        {
                            return;
                        }
                    }

                    _activeItems = null;
                    _activeCount = 0;

                    if (_pendingCount == 0)
                    {
                        _running = false;
                        _executing = false;
                        _idleWaiter?.TrySetResult();
                        _idleWaiter = null;
                        return;
                    }

                    _executing = true;
                    batch = _pending[_pendingHead];
                    _pending[_pendingHead] = default;
                    _pendingHead = (_pendingHead + 1) % _pending.Length;
                    _pendingCount--;
                    generation = ++_generation;
                    _activeItems = batch.Items;
                    _activeCount = batch.Count;
                    // The first reply is claimed here rather than by CAS: until this runner leaves the
                    // gate nothing can hand it off, and the runner itself cannot release before it
                    // delivers. A rescue treats the claimed, still populated entry as mid-delivery.
                    Volatile.Write(ref _hot.Claim, ((long)generation << 32) | 1);
                    // A reply can only wait behind this runner if more than one is due.
                    armStallWatch = batch.Count > 1 || _pendingCount > 0;
                }
            }

            t_runnerScheduler = this;
            t_runnerGeneration = generation;

            if (armStallWatch)
            {
                // Armed after the first claim, so the watcher's first observation already sees
                // the claim a blocking continuation would hold.
                ArmStallWatch();
            }

            var items = batch.Items;
            var claim = (long)generation << 32;
            // The end of the previous timed reply doubles as the start of the next one; only
            // the runner's own bookkeeping runs in between.
            long previousFinished = 0;
            // Replies left to dispatch before the window is checked again.
            var dispatchRun = 0;

            for (var i = 0; i < batch.Count; i++, claim++)
            {
                if (i > 0 && Interlocked.CompareExchange(ref _hot.Claim, claim + 1, claim) != claim)
                {
                    // Handed off; the unclaimed tail moved to the replacement runner.
                    break;
                }

                var source = items[i]!;
                long started = 0;
                var dispatch = false;

                if (AdaptiveDispatchEnabled && (i + 1 < batch.Count || Volatile.Read(ref _pendingCount) > 0))
                {
                    // Other replies wait behind this one: dispatch it while the window is open,
                    // otherwise time its inline continuation.
                    if (dispatchRun > 0)
                    {
                        dispatchRun--;
                        dispatch = true;
                    }
                    else
                    {
                        started = previousFinished != 0 ? previousFinished : Stopwatch.GetTimestamp();

                        if (_hot.Adaptive.ShouldDispatch(started))
                        {
                            dispatch = true;
                            started = 0;
                            // The window lasts far longer than delivering a few replies, so an
                            // open window is re-checked only every few dispatches.
                            dispatchRun = DispatchWindowCheckInterval - 1;
                        }
                    }
                }

                previousFinished = 0;
                source.InvokeContinuation(dispatch);

                if (started != 0)
                {
                    var finished = Stopwatch.GetTimestamp();
                    _hot.Adaptive.Record(finished - started, finished, AdaptiveDispatchWindowTicks);
                    previousFinished = finished;
                }

                source.ReleaseRef();
                // Cleared only once delivered, so a claimed entry that is still populated reads
                // as possibly mid-delivery.
                items[i] = null;
            }

            delivered = items;
        }
    }

    // Takes a retained buffer for the next batch, or null when none is spare. Caller holds the gate.
    private PendingResponse?[]? TakeSpareLocked()
    {
        if (_spareCount == 0)
        {
            return null;
        }

        var spare = _spares[--_spareCount];
        _spares[_spareCount] = null;
        _spareEntryCount -= spare!.Length;
        return spare;
    }

    // Starts filling the next batch after a flush handed the current one to the runner.
    private void StartFilling(PendingResponse?[]? replacement)
    {
        _hot.Filling = replacement ?? new PendingResponse[InitialBatchSize];
        _hot.FillingCount = 0;
    }

    private void RetainSpareLocked(PendingResponse?[] delivered)
    {
        if (_spareCount < MaxSpareBuffers && delivered.Length <= MaxSpareEntries - _spareEntryCount)
        {
            if (_spareCount == _spares.Length)
            {
                Array.Resize(ref _spares, Math.Min(MaxSpareBuffers, _spares.Length * 2));
            }

            _spares[_spareCount++] = delivered;
            _spareEntryCount += delivered.Length;
            return;
        }

        // A prior large drain must not permanently consume the budget needed by
        // later small drains. Replace only a cleared, larger spare; live arrays
        // remain with their runner. Scan at most 16 slots, only on a cache miss.
        var largest = -1;
        var largestLength = delivered.Length;

        for (var index = 0; index < _spareCount; index++)
        {
            if (_spares[index]!.Length <= largestLength)
            {
                continue;
            }

            largest = index;
            largestLength = _spares[index]!.Length;
        }

        if (largest >= 0)
        {
            _spareEntryCount += delivered.Length - largestLength;
            _spares[largest] = delivered;
        }
    }

    /// <summary>
    /// A delivered reply's continuation may synchronously wait for retirement. Transfer the
    /// remaining replies to another runner so retirement never waits for that continuation.
    /// </summary>
    internal void ReleaseCurrentRunner()
    {
        if (!ReferenceEquals(t_runnerScheduler, this))
        {
            return;
        }

        lock (_gate)
        {
            if (_generation == t_runnerGeneration)
            {
                HandOffLocked();
            }
        }
    }

    /// <summary>
    /// Hands delivery to a new runner when replies have waited at least
    /// <paramref name="stallMilliseconds"/> behind an executing runner that made no progress
    /// meanwhile. Delivery is serial, so a continuation that blocks on another reply from this
    /// connection (sync-over-async, a blocking join) would otherwise wait on itself forever.
    /// Call periodically from a single thread; a call is cheap while delivery is idle or moving.
    /// </summary>
    /// <returns><see langword="true"/> when delivery was handed off.</returns>
    internal bool RescueStalledRunner(long nowMilliseconds, long stallMilliseconds)
        => RescueStalledRunner(nowMilliseconds, stallMilliseconds, out _);

    /// <inheritdoc cref="RescueStalledRunner(long, long)"/>
    /// <param name="nowMilliseconds">The current monotonic time.</param>
    /// <param name="stallMilliseconds">How long replies may wait behind a runner that is not moving.</param>
    /// <param name="nextCheckMilliseconds">
    /// How soon the caller should check again while replies wait, or -1 when none do and the
    /// caller can park on <see cref="WaitForPossibleStallAsync"/>.
    /// </param>
    internal bool RescueStalledRunner(long nowMilliseconds, long stallMilliseconds, out long nextCheckMilliseconds)
    {
        var claim = Volatile.Read(ref _hot.Claim);
        var executing = Volatile.Read(ref _executing);
        var waiting = executing && MayHaveWaitingReplies(claim);
        // The stall clock starts only once replies are waiting, so a slow continuation with
        // nothing behind it is never handed off as soon as the next reply arrives.
        if (claim != _observedClaim || !waiting)
        {
            // An observation without waiting replies must not seed the clock: forget the claim
            // so the next check that finds replies waiting starts a fresh threshold.
            _observedClaim = waiting ? claim : -1;
            _observedSince = nowMilliseconds;
            // Delivery moved (or replies just started waiting) at some unknown point since the
            // last check, so check again soon: once the claim holds still, the clock then
            // starts at most a fifth of the threshold after the last progress. With nothing
            // waiting, nothing can be stuck until a reply queues behind a runner and wakes the
            // watcher again.
            nextCheckMilliseconds = waiting ? Math.Max(1, stallMilliseconds / 5) : -1;
            return false;
        }

        var remaining = stallMilliseconds - (nowMilliseconds - _observedSince);

        if (remaining > 0)
        {
            nextCheckMilliseconds = remaining;
            return false;
        }

        // Keep watching, and soon: the replacement runner may block as well, and its first
        // claim should start the next clock promptly rather than a full threshold later.
        nextCheckMilliseconds = Math.Max(1, stallMilliseconds / 5);

        lock (_gate)
        {
            // Only an executing runner can be stuck in caller code. A runner still queued
            // behind a starved pool must remain the single owner, or two would deliver.
            if (!_executing || Volatile.Read(ref _hot.Claim) != claim)
            {
                return false;
            }

            var stillWaiting = _pendingCount > 0 || (_activeItems is not null && (int)claim < _activeCount);

            if (!stillWaiting || !TryRescueHandOffLocked(claim))
            {
                return false;
            }
        }

        _observedSince = nowMilliseconds;
        return true;
    }

    /// <summary>
    /// Completes when replies may have started waiting behind a runner (single waiter). The
    /// stall watcher then polls <see cref="RescueStalledRunner(long, long, out long)"/> until
    /// nothing waits.
    /// </summary>
    internal ValueTask WaitForPossibleStallAsync() => _stallWatch.WaitAsync();

    /// <summary>Whether a runner is executing (not merely queued) right now.</summary>
    internal bool IsDeliveryExecuting => Volatile.Read(ref _executing);

    /// <summary>Wakes the stall watcher, for example so it can observe connection teardown.</summary>
    internal void WakeStallWatcher() => _stallWatch.Signal();

    /// <summary>
    /// Whether parsed replies are queued or unclaimed. Callers that keep rescuing during
    /// teardown poll this until delivery no longer depends on the rescue.
    /// </summary>
    internal bool HasWaitingReplies
    {
        get
        {
            lock (_gate)
            {
                return _pendingCount > 0
                    || (_activeItems is not null && (int)Volatile.Read(ref _hot.Claim) < _activeCount);
            }
        }
    }

    /// <summary>How many parsed replies are queued or unclaimed.</summary>
    internal int WaitingReplyCount
    {
        get
        {
            lock (_gate)
            {
                var count = _activeItems is null ? 0 : Math.Max(0, _activeCount - (int)Volatile.Read(ref _hot.Claim));

                for (var i = 0; i < _pendingCount; i++)
                {
                    count += _pending[(_pendingHead + i) % _pending.Length].Count;
                }

                return count;
            }
        }
    }

    /// <summary>
    /// Changes whenever a reply is claimed, a batch starts or delivery is handed off. Teardown
    /// uses it to tell a starved runner from a chain of runners that keep moving.
    /// </summary>
    internal long DeliveryProgress => Volatile.Read(ref _hot.Claim);

    // Unsynchronized pre-filter for the stall clock; the handoff re-checks under the gate.
    private bool MayHaveWaitingReplies(long claim)
        => Volatile.Read(ref _pendingCount) > 0 || (int)claim < Volatile.Read(ref _activeCount);

    /// <summary>
    /// Transfers ownership from the executing runner to a newly queued one, moving the active
    /// batch's unclaimed replies to the front of the queue. The old runner sees the new
    /// generation and exits once its current continuation returns. Caller holds the gate.
    /// Used only by <see cref="ReleaseCurrentRunner"/>, so the caller is the runner itself,
    /// blocked inside a continuation.
    /// </summary>
    private void HandOffLocked()
    {
        var generation = ++_generation;
        var claim = Interlocked.Exchange(ref _hot.Claim, (long)generation << 32);
        TransferUnclaimedLocked((int)claim);
    }

    /// <summary>
    /// Hands off from outside the runner, but only from exactly <paramref name="claim"/>. Every
    /// queued entry is a different source's single continuation (multi-reply sources drain their
    /// intermediate replies in <see cref="Add"/>), so the old runner finishing its claimed entry
    /// never races the new runner on one source. Caller holds the gate.
    /// </summary>
    private bool TryRescueHandOffLocked(long claim)
    {
        var next = (int)claim;
        var generation = _generation + 1;

        if (Interlocked.CompareExchange(ref _hot.Claim, (long)generation << 32, claim) != claim)
        {
            // The runner moved on; the next check re-evaluates from its new claim.
            return false;
        }

        _generation = generation;
        TransferUnclaimedLocked(next);
        return true;
    }

    private void TransferUnclaimedLocked(int next)
    {
        var remaining = _activeItems is null ? 0 : _activeCount - next;

        if (remaining > 0)
        {
            var tail = new PendingResponse?[remaining];
            Array.Copy(_activeItems!, next, tail, 0, remaining);
            Array.Clear(_activeItems!, next, remaining);

            if (_pendingCount == _pending.Length)
            {
                GrowPending();
            }

            _pendingHead = (_pendingHead + _pending.Length - 1) % _pending.Length;
            _pending[_pendingHead] = new Batch(tail, remaining);
            _pendingCount++;
        }

        _activeItems = null;
        _activeCount = 0;
        _executing = false;
        _running = _pendingCount != 0;

        if (_running)
        {
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }
        else
        {
            _idleWaiter?.TrySetResult();
            _idleWaiter = null;
        }
    }

    /// <summary>Called after the receive producer exits and flushes its final batch.</summary>
    internal Task WaitForIdleAsync()
    {
        lock (_gate)
        {
            return _running
                ? (_idleWaiter ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task
                : Task.CompletedTask;
        }
    }

    /// <summary>
    /// Awaits <paramref name="operation"/> and, once the awaiting method has suspended, runs
    /// the runner that <see cref="FlushDeferred"/> handed to the caller on the current thread.
    /// The awaiting loop resumes independently on whichever thread completes the operation,
    /// so a continuation that blocks here never stalls it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// If the operation completes between the caller's completion check and registration, the
    /// socket and task sources still queue the continuation to the pool rather than run it on
    /// this stack, so the loop resumes elsewhere and the runner still executes here.
    /// </para>
    /// <para>
    /// The runner does not isolate exceptions from caller continuations, exactly as when it runs
    /// as a pool work item: an exception escaping one surfaces through the async method
    /// builder's suspension path, which rethrows it on the thread pool, as unhandled pool work
    /// item exceptions are.
    /// </para>
    /// </remarks>
    internal readonly struct RunWhileAwaiting<T>(ValueTask<T> operation, CompletionScheduler scheduler)
        : ICriticalNotifyCompletion
    {
        private readonly ConfiguredValueTaskAwaitable<T>.ConfiguredValueTaskAwaiter _awaiter =
            operation.ConfigureAwait(false).GetAwaiter();

        public RunWhileAwaiting<T> GetAwaiter() => this;

        // Always suspend: completing synchronously would skip OnCompleted and strand the runner.
        public bool IsCompleted => false;

        public T GetResult() => _awaiter.GetResult();

        public void OnCompleted(Action continuation)
        {
            _awaiter.OnCompleted(continuation);
            scheduler.Execute();
        }

        public void UnsafeOnCompleted(Action continuation)
        {
            _awaiter.UnsafeOnCompleted(continuation);
            scheduler.Execute();
        }
    }

    /// <summary>
    /// Decides when inline continuations cost other callers more than a thread-pool hop.
    /// Inline delivery runs every caller's continuation on one runner, so callers that do CPU
    /// work after an await serialize on it. Each continuation that had replies waiting behind
    /// it is timed: a slow one raises a score and a fast one lowers it. Reaching the trip score
    /// opens a window in which waiting replies dispatch their continuations to the pool.
    /// </summary>
    /// <remarks>
    /// A score rather than a single sample keeps an isolated preemption or GC pause from
    /// moving a fast workload to the pool, which costs it about a third of its throughput.
    /// After a window the score stays near the trip point, so a still-slow workload re-trips
    /// after a couple of inline probes. A reply with nothing behind it always runs inline.
    /// </remarks>
    internal struct AdaptiveDispatch
    {
        /// <summary>Continuations slower than this delay the replies behind them measurably.</summary>
        internal static readonly long SlowTicks = Stopwatch.Frequency * 4 / 1_000_000;

        /// <summary>How long dispatch stays on the pool once tripped, before probing inline again.</summary>
        internal static readonly long WindowTicks = Stopwatch.Frequency / 10;

        internal const int TripScore = 4;

        private int _score;
        private long _dispatchUntil;

        internal readonly bool ShouldDispatch(long now) => now < _dispatchUntil;

        internal void Record(long elapsedTicks, long now, long windowTicks)
        {
            if (elapsedTicks > SlowTicks)
            {
                if (++_score < TripScore)
                {
                    return;
                }

                _dispatchUntil = now + windowTicks;
                _score = TripScore - 2;
            }
            else if (_score > 0)
            {
                _score--;
            }
        }
    }

    private void GrowPending()
    {
        var grown = new Batch[_pending.Length * 2];

        for (var i = 0; i < _pendingCount; i++)
        {
            grown[i] = _pending[(_pendingHead + i) % _pending.Length];
        }

        _pending = grown;
        _pendingHead = 0;
    }
}
