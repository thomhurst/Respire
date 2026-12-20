using System.Threading.Tasks.Sources;

namespace Respire.Internal;

/// <summary>Bounds data messages while retaining ordered, coalesced continuity markers.</summary>
/// <remarks>
/// One <see cref="Reader"/> at a time waits for data. A writer that finds it waiting hands it the next item under
/// <see cref="_gate"/>, so each delivered message takes this buffer's lock once on the write side and not at all on
/// the woken read side.
/// </remarks>
internal sealed class SubscriptionBuffer(int capacity, RespireSubscriptionOverflow overflow) : IAsyncEnumerable<RespireMessage>
{
    private const int InitialEntries = 4;
    private readonly Lock _gate = new();
    // Grows to capacity as messages queue. Most channels of an application with one per user never queue many.
    private Entry[] _entries = CreateEntries(capacity);
    // The reader waiting for data. Set only while the buffer is empty and not completed.
    private Reader? _waiter;
    private int _head;
    private int _count;
    private bool _completed;
    private RespireSubscriptionGap? _tailGap;

    private static Entry[] CreateEntries(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        return new Entry[Math.Min(capacity, InitialEntries)];
    }

    private void Grow()
    {
        var entries = new Entry[(int)Math.Min(_entries.Length * 2L, capacity)];
        int untilEnd = _entries.Length - _head;
        Array.Copy(_entries, _head, entries, 0, untilEnd);
        Array.Copy(_entries, 0, entries, untilEnd, _head);
        _entries = entries;
        _head = 0;
    }

    internal RespireSubscriptionGap? Write(RespireMessage message)
    {
        var unversioned = 0L;
        return Write(message, ref unversioned, 0);
    }

    /// <summary>Writes unless the buffer completed or <paramref name="currentEpoch"/> no longer equals <paramref name="epoch"/>.</summary>
    /// <remarks>
    /// The epoch is read under this buffer's lock. A writer that advances the epoch and then writes a marker
    /// here therefore always places the marker after any message this call admitted.
    /// </remarks>
    internal RespireSubscriptionGap? Write(RespireMessage message, ref long currentEpoch, long epoch)
    {
        Reader? woken;
        RespireSubscriptionGap? dropped = null;

        lock (_gate)
        {
            if (_completed || Volatile.Read(ref currentEpoch) != epoch)
            {
                return null;
            }

            woken = _waiter;

            if (woken is not null)
            {
                // A waiting reader means the buffer is empty: deliver the message without queueing it.
                _waiter = null;
                woken.SetCurrent(message);
            }
            else
            {
                dropped = EnqueueLocked(message);
            }
        }

        woken?.Wake(true);
        return dropped;
    }

    private RespireSubscriptionGap? EnqueueLocked(RespireMessage message)
    {
        RespireSubscriptionGap? dropped = null;

        if (_count == capacity)
        {
            var now = DateTimeOffset.UtcNow;
            dropped = new(RespireSubscriptionGapReason.BufferOverflow, now, now, 1);

            if (overflow == RespireSubscriptionOverflow.DropNewest)
            {
                _tailGap = RespireSubscriptionGap.Merge(_tailGap, dropped);
                return dropped;
            }

            var before = RespireSubscriptionGap.Merge(_entries[_head].GapBefore, dropped);
            _entries[_head] = default;
            _head = (_head + 1) % _entries.Length;
            _count--;

            if (_count == 0)
            {
                _tailGap = RespireSubscriptionGap.Merge(before, _tailGap);
            }
            else
            {
                _entries[_head].GapBefore = RespireSubscriptionGap.Merge(before, _entries[_head].GapBefore);
            }
        }
        else if (_count == _entries.Length)
        {
            Grow();
        }

        _entries[(_head + _count) % _entries.Length] = new Entry { Message = message, GapBefore = _tailGap };
        _tailGap = null;
        _count++;
        return dropped;
    }

    internal bool WriteGap(RespireSubscriptionGap gap)
    {
        var unversioned = 0L;
        return WriteGap(gap, ref unversioned, 0);
    }

    /// <summary>Adds a marker unless the buffer completed or the epoch moved on, as for <see cref="Write(RespireMessage, ref long, long)"/>.</summary>
    internal bool WriteGap(RespireSubscriptionGap gap, ref long currentEpoch, long epoch)
    {
        Reader? woken;

        lock (_gate)
        {
            if (_completed || Volatile.Read(ref currentEpoch) != epoch)
            {
                return false;
            }

            woken = _waiter;

            if (woken is not null)
            {
                _waiter = null;
                woken.SetCurrent(new RespireMessage(gap));
            }
            else
            {
                _tailGap = RespireSubscriptionGap.Merge(_tailGap, gap);
            }
        }

        woken?.Wake(true);
        return true;
    }

    private bool TryReadLocked(out RespireMessage message)
    {
        if (_count > 0)
        {
            ref var entry = ref _entries[_head];

            if (entry.GapBefore is { } gap)
            {
                entry.GapBefore = null;
                message = new RespireMessage(gap);
                return true;
            }

            message = entry.Message;
            entry = default;
            _head = (_head + 1) % _entries.Length;
            _count--;
            return true;
        }

        if (_tailGap is { } tail)
        {
            _tailGap = null;
            message = new RespireMessage(tail);
            return true;
        }

        message = default;
        return false;
    }

    /// <summary>Starts reading this buffer. Only one reader may wait at a time.</summary>
    public IAsyncEnumerator<RespireMessage> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        => new Reader(this, cancellationToken, owner: null);

    internal IAsyncEnumerator<RespireMessage> GetAsyncEnumerator(RespireSubscription owner, CancellationToken cancellationToken)
        => new Reader(this, cancellationToken, owner);

    internal void Complete()
    {
        Reader? woken;

        lock (_gate)
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            woken = _waiter;
            _waiter = null;
        }

        // A waiting reader means the buffer is empty, so enumeration ends.
        woken?.Wake(false);
    }

    /// <summary>Reads buffered items in order, then waits for the next write.</summary>
    /// <remarks>
    /// The wait completes its continuation asynchronously, so a writer on the receive path never runs the consumer.
    /// Whoever clears <see cref="_waiter"/> under the buffer's lock owns the pending wait and completes it exactly once.
    /// </remarks>
    private sealed class Reader : IAsyncEnumerator<RespireMessage>, IValueTaskSource<bool>
    {
        private readonly SubscriptionBuffer _buffer;
        private readonly CancellationToken _cancellationToken;
        private readonly CancellationTokenRegistration _cancellation;
        private RespireSubscription? _owner;
        private ManualResetValueTaskSourceCore<bool> _wait = new() { RunContinuationsAsynchronously = true };
        private RespireMessage _current;
        private bool _finished;
        private bool _disposed;

        internal Reader(SubscriptionBuffer buffer, CancellationToken cancellationToken, RespireSubscription? owner)
        {
            _buffer = buffer;
            _cancellationToken = cancellationToken;
            _owner = owner;

            if (cancellationToken.CanBeCanceled)
            {
                _cancellation = cancellationToken.UnsafeRegister(static state => ((Reader)state!).Cancel(), this);
            }
        }

        public RespireMessage Current => _current;

        public ValueTask<bool> MoveNextAsync()
        {
            if (_finished)
            {
                return new ValueTask<bool>(false);
            }

            var buffer = _buffer;

            lock (buffer._gate)
            {
                if (_disposed)
                {
                    return new ValueTask<bool>(false);
                }

                if (_cancellationToken.IsCancellationRequested)
                {
                    _finished = true;
                    return ValueTask.FromException<bool>(new OperationCanceledException(_cancellationToken));
                }

                if (buffer.TryReadLocked(out _current))
                {
                    return new ValueTask<bool>(true);
                }

                if (buffer._completed)
                {
                    _finished = true;
                    return new ValueTask<bool>(false);
                }

                if (buffer._waiter is not null)
                {
                    throw new InvalidOperationException("Another reader is already waiting for this subscription buffer.");
                }

                _wait.Reset();
                buffer._waiter = this;
            }

            return new ValueTask<bool>(this, _wait.Version);
        }

        public ValueTask DisposeAsync()
        {
            bool wasWaiting;

            lock (_buffer._gate)
            {
                if (_disposed)
                {
                    return ValueTask.CompletedTask;
                }

                _disposed = true;
                wasWaiting = _buffer._waiter == this;

                if (wasWaiting)
                {
                    _buffer._waiter = null;
                }
            }

            if (wasWaiting)
            {
                Wake(false);
            }

            _cancellation.Dispose();

            if (Interlocked.Exchange(ref _owner, null) is { } owner)
            {
                owner.ReleaseEnumerator();
            }

            return ValueTask.CompletedTask;
        }

        internal void SetCurrent(RespireMessage message) => _current = message;

        internal void Wake(bool hasItem)
        {
            if (!hasItem)
            {
                _finished = true;
            }

            _wait.SetResult(hasItem);
        }

        private void Cancel()
        {
            lock (_buffer._gate)
            {
                if (_buffer._waiter != this)
                {
                    return;
                }

                _buffer._waiter = null;
            }

            _finished = true;
            _wait.SetException(new OperationCanceledException(_cancellationToken));
        }

        bool IValueTaskSource<bool>.GetResult(short token) => _wait.GetResult(token);

        ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _wait.GetStatus(token);

        void IValueTaskSource<bool>.OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags)
            => _wait.OnCompleted(continuation, state, token, flags);
    }

    private struct Entry
    {
        internal RespireMessage Message;
        internal RespireSubscriptionGap? GapBefore;
    }
}
