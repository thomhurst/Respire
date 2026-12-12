using Respire.Internal;
using Respire.Protocol;

namespace Respire.Commands;

/// <summary>Identifies connection-owned session setup, never an application data mutation.</summary>
internal interface IConnectionProtocolCommand : IRespCommand
{
    bool IRespCommand.IsConnectionProtocol => true;
}

/// <summary>Explicit admission for an internal connection protocol step.</summary>
internal readonly struct ProtocolCommand<TCommand>(TCommand command) : IRespCommandWrapper, IConnectionProtocolCommand
    where TCommand : struct, IRespCommand
{
    public void Write(ref RespWriter writer) => command.Write(ref writer);

    public int GetWriteSizeHint() => command.GetWriteSizeHint();

    public ReadCommandKind ReadKind => command.ReadKind;

    public bool IsConnectionProtocol => true;

    public RespireCacheMutation GetCacheMutation(string operation) => command.GetCacheMutation(operation);

    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => command.GetClientCacheMetadata(operation);

    public void OnAccepted() => CommandDispatchAdmission<TCommand>.OnAccepted(in command);

    public void ValidateAdmission() => CommandDispatchAdmission<TCommand>.ValidateAdmission(in command);

    public bool TryGetTraceKey(out RespireValue key) => command.TryGetTraceKey(out key);

    public CancellationToken GetResponseCancellationToken(CancellationToken admissionToken)
        => CommandDispatchAdmission<TCommand>.GetResponseCancellationToken(in command, admissionToken);

    public ClientSideCacheCoordinator.MutationFence GetMutationFence() => CommandDispatchAdmission<TCommand>.GetMutationFence(in command);
}
