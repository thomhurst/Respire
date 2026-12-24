using Respire.Internal;
using Respire.Protocol;

namespace Respire.Commands;

/// <summary>Hides a wrapped command's type before it re-enters generic dispatch.</summary>
/// <remarks>Dispatch is generic over the command struct, so each wrapper type that re-enters it compiles
/// the whole pipeline again for every command, and nested wrappers multiply. ReadyToRun and Native AOT
/// images contain all of those copies. Use this on paths that already allocate, such as a queued or
/// replayed snapshot: it costs one box and keeps every admission callback of the wrapped command.</remarks>
internal readonly struct ErasedCommand : IRespCommandWrapper
{
    private readonly IRespCommand _command;

    private ErasedCommand(IRespCommand command) => _command = command;

    /// <summary>Boxes <paramref name="command"/>, or returns it unchanged when it is already erased.</summary>
    internal static ErasedCommand From<TCommand>(in TCommand command) where TCommand : struct, IRespCommand
        => command is ErasedCommand erased ? erased : new(command);

    public void Write(ref RespWriter writer) => _command.Write(ref writer);

    public int GetWriteSizeHint() => _command.GetWriteSizeHint();

    public bool TryGetClusterSlot(out int slot) => _command.TryGetClusterSlot(out slot);

    public bool TryGetArgument(int index, out RespireValue value) => _command.TryGetArgument(index, out value);

    public bool TryGetPrimaryKey(out RespireValue key) => _command.TryGetPrimaryKey(out key);

    public bool TryGetTraceKey(out RespireValue key) => _command.TryGetTraceKey(out key);

    public bool TryGetClientCacheKey(string operation, out ClientCacheCommandKey key)
        => _command.TryGetClientCacheKey(operation, out key);

    public ReadCommandKind ReadKind => _command.ReadKind;

    public RespireCommandRetryCategory RetryCategory => _command.RetryCategory;

    public int CursorArgumentIndex => _command.CursorArgumentIndex;

    public bool HasOpaqueCursor => _command.HasOpaqueCursor;

    public bool IsConnectionProtocol => _command.IsConnectionProtocol;

    public ClientSideCacheCoordinator.MutationFence GetMutationFence() => _command.GetMutationFence();

    public RespireCacheMutation GetCacheMutation(string operation) => _command.GetCacheMutation(operation);

    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => _command.GetClientCacheMetadata(operation);

    public void ValidateAdmission() => _command.ValidateAdmission();

    public CancellationToken GetResponseCancellationToken(CancellationToken token) => _command.GetResponseCancellationToken(token);

    public CancellationToken GetRedirectCancellationToken(CancellationToken callerToken)
        => _command.GetRedirectCancellationToken(callerToken);

    public void OnAccepted() => _command.OnAccepted();
}
