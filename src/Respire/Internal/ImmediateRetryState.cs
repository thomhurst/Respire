using Reservoir;
using Respire.Commands;
using Respire.Networking;
using Respire.Protocol;

namespace Respire.Internal;

// One logical send owns this rental until every awaited attempt ends. Transports copy the
// frame synchronously before publishing a reply slot; FIFO retirement owns those copies.
// Write evidence remains attempt-local and unpooled, independent of this reusable owner.
internal sealed class ImmediateRetryState
{
    private static readonly ObjectPool<ImmediateRetryState, PoolPolicy> Pool = new(256);
    private readonly WriteBuffer _buffer = new(256);
    private int? _slot;
    private RespireValue _traceKey;

    internal RespireCommandRetryCategory Category
    {
        get; private set;
    }

    internal ReadOnlyMemory<byte> Frame => _buffer.WrittenMemory;
    internal bool IsRetry;
    internal bool AcceptedAttempt;
    internal int Retries;

    // A typed cursor scan's first page records the primary multiplexer each attempt is sent to.
    internal ReadAffinity? CursorPin;

    internal static ImmediateRetryState Rent<TCommand>(in TCommand command) where TCommand : struct, IRespCommand
    {
        var state = Pool.Rent();

        try
        {
            state.Category = command.RetryCategory;
            state._slot = command.TryGetClusterSlot(out var slot) ? slot : null;
            state._traceKey = RespireTracing.SnapshotTraceKey(in command);
            var writer = new RespWriter(state._buffer, command.GetWriteSizeHint());
            command.Write(ref writer);
            writer.Complete();
            return state;
        }
        catch
        {
            state.Return();
            throw;
        }
    }

    internal bool TryGetClusterSlot(out int slot)
    {
        slot = _slot.GetValueOrDefault();
        return _slot.HasValue;
    }

    // Attempts can start after the caller reuses its key buffer, for example from the reconnect backlog.
    internal bool TryGetTraceKey(out RespireValue key)
    {
        key = _traceKey;
        return !key.IsNull;
    }

    internal void Accepted()
    {
        AcceptedAttempt = true;

        if (IsRetry)
        {
            Retries++;
        }
    }

    internal void Return()
    {
        // Reset also abandons unfinished serialization. Clear the whole rental, including
        // uncommitted bytes, and return its array instead of retaining large command payloads.
        _buffer.Reset();
        _buffer.GetSpan(_buffer.Capacity).Clear();
        _buffer.Release();
        Category = default;
        _slot = null;
        _traceKey = default;
        IsRetry = false;
        AcceptedAttempt = false;
        Retries = 0;
        CursorPin = null;
        Pool.Return(this);
    }

    private readonly struct PoolPolicy : IPooledObjectPolicy<ImmediateRetryState>
    {
        public ImmediateRetryState Create() => new();

        public bool TryReset(ImmediateRetryState state) => true;
    }
}
