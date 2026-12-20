using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Respire.Internal;

/// <summary>Bounds data messages while retaining ordered, coalesced continuity markers.</summary>
internal sealed class SubscriptionBuffer(int capacity, RespireSubscriptionOverflow overflow)
{
    private const int InitialEntries = 4;
    private readonly Lock _gate = new();
    // Grows to capacity as messages queue. Most channels of an application with one per user never queue many.
    private Entry[] _entries = CreateEntries(capacity);
    private readonly Channel<byte> _ready = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });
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
        lock (_gate)
        {
            if (_completed || Volatile.Read(ref currentEpoch) != epoch)
            {
                return null;
            }

            RespireSubscriptionGap? dropped = null;

            if (_count == capacity)
            {
                var now = DateTimeOffset.UtcNow;
                dropped = new(RespireSubscriptionGapReason.BufferOverflow, now, now, 1);

                if (overflow == RespireSubscriptionOverflow.DropNewest)
                {
                    _tailGap = RespireSubscriptionGap.Merge(_tailGap, dropped);
                    _ready.Writer.TryWrite(0);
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
            _ready.Writer.TryWrite(0);
            return dropped;
        }
    }

    internal bool WriteGap(RespireSubscriptionGap gap)
    {
        var unversioned = 0L;
        return WriteGap(gap, ref unversioned, 0);
    }

    /// <summary>Adds a marker unless the buffer completed or the epoch moved on, as for <see cref="Write(RespireMessage, ref long, long)"/>.</summary>
    internal bool WriteGap(RespireSubscriptionGap gap, ref long currentEpoch, long epoch)
    {
        lock (_gate)
        {
            if (_completed || Volatile.Read(ref currentEpoch) != epoch)
            {
                return false;
            }

            _tailGap = RespireSubscriptionGap.Merge(_tailGap, gap);
            _ready.Writer.TryWrite(0);
            return true;
        }
    }

    private bool TryRead(out RespireMessage message)
    {
        lock (_gate)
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
    }

    internal async IAsyncEnumerable<RespireMessage> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (true)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!TryRead(out var message))
                {
                    break;
                }

                yield return message;
            }

            if (!await _ready.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                yield break;
            }

            _ready.Reader.TryRead(out _);
        }
    }

    internal void Complete()
    {
        lock (_gate)
        {
            _completed = true;
            _ready.Writer.TryComplete();
        }
    }

    private struct Entry
    {
        internal RespireMessage Message;
        internal RespireSubscriptionGap? GapBefore;
    }
}
