using System.Collections.Concurrent;

namespace Respire.SignalR.Internal;

internal sealed class AckHandler : IDisposable
{
    private readonly ConcurrentDictionary<int, PendingAck> _pending = new();
    private readonly Lock _gate = new();
    private bool _disposed;

    /// <summary>Creates a wait that completes after <paramref name="expected"/> acknowledgements.</summary>
    /// <remarks>Pass null when the count is known only after publishing, then call <see cref="SetExpected"/>.
    /// Acknowledgements that arrive first are counted.</remarks>
    internal Task CreateAck(int id, long? expected = 1)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var pending = new PendingAck(expected);

            if (!_pending.TryAdd(id, pending))
            {
                throw new InvalidOperationException("Duplicate group acknowledgement.");
            }

            return pending.Completion.Task;
        }
    }

    internal void SetExpected(int id, long expected)
    {
        if (_pending.TryGetValue(id, out var pending) && pending.SetExpected(expected))
        {
            Complete(id, pending);
        }
    }

    /// <summary>Records one acknowledgement from a manager whose Redis subscription <paramref name="sharers"/>
    /// managers share. Redis counts that subscription once, so each such acknowledgement counts 1/sharers.</summary>
    internal void TriggerAck(int id, int sharers = 1)
    {
        if (_pending.TryGetValue(id, out var pending) && pending.Receive(sharers))
        {
            Complete(id, pending);
        }
    }

    internal void RemoveAck(int id) => _pending.TryRemove(id, out _);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            foreach (var id in _pending.Keys)
            {
                if (_pending.TryRemove(id, out var pending))
                {
                    pending.Completion.TrySetCanceled();
                }
            }
        }
    }

    private void Complete(int id, PendingAck pending)
    {
        _pending.TryRemove(KeyValuePair.Create(id, pending));
        pending.Completion.TrySetResult();
    }

    private sealed class PendingAck(long? expected)
    {
        private readonly Lock _gate = new();
        private long? _expected = expected;
        // Received acknowledgements as an exact fraction: _numerator / _denominator.
        private long _numerator;
        private long _denominator = 1;

        internal TaskCompletionSource Completion
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal bool Receive(int sharers)
        {
            lock (_gate)
            {
                _numerator = _numerator * sharers + _denominator;
                _denominator *= sharers;
                var divisor = GreatestCommonDivisor(_numerator, _denominator);
                _numerator /= divisor;
                _denominator /= divisor;
                return IsComplete();
            }
        }

        internal bool SetExpected(long expected)
        {
            lock (_gate)
            {
                _expected = expected;
                return IsComplete();
            }
        }

        private bool IsComplete() => _expected is { } expected && _numerator >= expected * _denominator;

        private static long GreatestCommonDivisor(long left, long right)
        {
            while (right != 0)
            {
                (left, right) = (right, left % right);
            }

            return left;
        }
    }
}
