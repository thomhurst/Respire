using Reservoir;
using Respire.Commands;
using Respire.Networking;
using Respire.Protocol;

namespace Respire.Internal;

// One logical send owns this rental until every awaited attempt ends. Transports copy the
// frame synchronously before publishing a reply slot; FIFO retirement owns those copies.
// Write evidence remains attempt-local and unpooled, independent of this reusable owner.
// The rental also holds the typed command, so the commands that replay it are not generic. Dispatch then
// compiles once for all retried commands, without a box: the typed owner is itself pooled.
internal abstract class ImmediateRetryState
{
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
        var state = Owner<TCommand>.Pool.Rent();

        try
        {
            state.Command = command;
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
        ReturnToPool();
    }

    internal abstract ReadCommandKind ReadKind
    {
        get;
    }

    internal abstract RespireCommandRetryCategory RetryCategory
    {
        get;
    }

    internal abstract int CursorArgumentIndex
    {
        get;
    }

    internal abstract bool HasOpaqueCursor
    {
        get;
    }

    internal abstract bool IsConnectionProtocol
    {
        get;
    }

    internal abstract RespireCacheMutation GetCacheMutation(string operation);

    internal abstract ClientCacheCommandMetadata GetClientCacheMetadata(string operation);

    internal abstract ClientSideCacheCoordinator.MutationFence GetMutationFence();

    internal abstract void ValidateAdmission();

    internal abstract CancellationToken GetResponseCancellationToken(CancellationToken admissionToken);

    internal abstract void OnAccepted();

    internal abstract bool TryGetArgument(int index, out RespireValue value);

    internal abstract bool TryGetPrimaryKey(out RespireValue key);

    /// <summary>Returns the command's own key, which can borrow the caller's storage.</summary>
    internal abstract bool TryGetCommandTraceKey(out RespireValue key);

    internal abstract bool TryCreateQuery(string operation, out ClientSideCacheCoordinator.QueryRequest request);

    private protected abstract void ReturnToPool();

    private sealed class Owner<TCommand> : ImmediateRetryState where TCommand : struct, IRespCommand
    {
        internal static readonly ObjectPool<Owner<TCommand>, PoolPolicy<TCommand>> Pool = new(256);
        internal TCommand Command;

        internal override ReadCommandKind ReadKind => Command.ReadKind;

        internal override RespireCommandRetryCategory RetryCategory => Command.RetryCategory;

        internal override int CursorArgumentIndex => Command.CursorArgumentIndex;

        internal override bool HasOpaqueCursor => Command.HasOpaqueCursor;

        internal override bool IsConnectionProtocol => CommandDispatchAdmission<TCommand>.IsConnectionProtocol(in Command);

        internal override RespireCacheMutation GetCacheMutation(string operation) => Command.GetCacheMutation(operation);

        internal override ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => Command.GetClientCacheMetadata(operation);

        internal override ClientSideCacheCoordinator.MutationFence GetMutationFence()
            => CommandDispatchAdmission<TCommand>.GetMutationFence(in Command);

        internal override void ValidateAdmission() => CommandDispatchAdmission<TCommand>.ValidateAdmission(in Command);

        internal override CancellationToken GetResponseCancellationToken(CancellationToken admissionToken)
            => CommandDispatchAdmission<TCommand>.GetResponseCancellationToken(in Command, admissionToken);

        internal override void OnAccepted() => CommandDispatchAdmission<TCommand>.OnAccepted(in Command);

        internal override bool TryGetArgument(int index, out RespireValue value) => Command.TryGetArgument(index, out value);

        internal override bool TryGetPrimaryKey(out RespireValue key) => Command.TryGetPrimaryKey(out key);

        internal override bool TryGetCommandTraceKey(out RespireValue key) => Command.TryGetTraceKey(out key);

        internal override bool TryCreateQuery(string operation, out ClientSideCacheCoordinator.QueryRequest request)
            => ClientSideCacheCoordinator.TryCreateQuery(operation, in Command, out request);

        private protected override void ReturnToPool()
        {
            Command = default;
            Pool.Return(this);
        }
    }

    private readonly struct PoolPolicy<TCommand> : IPooledObjectPolicy<Owner<TCommand>> where TCommand : struct, IRespCommand
    {
        public Owner<TCommand> Create() => new();

        public bool TryReset(Owner<TCommand> state) => true;
    }
}
