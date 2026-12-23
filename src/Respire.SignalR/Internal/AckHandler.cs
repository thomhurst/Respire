using System.Collections.Concurrent;

namespace Respire.SignalR.Internal;

internal sealed class AckHandler : IDisposable
{
    private readonly ConcurrentDictionary<int, PendingAck> _pending = new();
    private readonly Lock _gate = new();
    private bool _disposed;

    /// <summary>Creates a wait that completes after <paramref name="expected"/> acknowledgements.</summary>
    /// <remarks>Pass null when the count is known only after publishing, then call <see cref="SetExpected"/>.
    /// Acknowledgements that arrive first are counted. The names they carry are added to
    /// <paramref name="names"/>, which the caller may read only after the wait completes.</remarks>
    internal Task CreateAck(int id, long? expected = 1, HashSet<string>? names = null)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var pending = new PendingAck(expected, names);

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

    internal void TriggerAck(int id, string[]? names = null)
    {
        if (_pending.TryGetValue(id, out var pending) && pending.Receive(names))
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

    private sealed class PendingAck(long? expected, HashSet<string>? names)
    {
        private readonly Lock _gate = new();
        private long? _expected = expected;
        private long _received;

        internal TaskCompletionSource Completion
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal bool Receive(string[]? received)
        {
            lock (_gate)
            {
                // Once the wait can complete, the caller may be reading the names.
                if (received is not null && !IsComplete())
                {
                    names?.UnionWith(received);
                }

                _received++;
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

        private bool IsComplete() => _received >= _expected;
    }
}
