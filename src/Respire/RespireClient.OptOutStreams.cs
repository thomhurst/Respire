using Respire.Commands;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;

namespace Respire;

public sealed partial class RespireClient
{
    private ValueTask<Stream?> SendBulkStreamOnConnectionUncheckedAsync<TCommand>(
        string operation, RespireConnection connection, TCommand command,
        CancellationToken cancellationToken, bool sendAsking,
        Action<Exception?>? onFrameCompleted = null,
        RespireTelemetry.ErrorObservation observation = default, bool pinToConnection = false,
        CommandDeadline commandDeadline = default)
        where TCommand : struct, IRespCommand
    {
        var preferredZone = GetTransportReadZone(in command);

        // CLIENT CACHING would clear the ASKING flag, so an ASK resend sends ASKING alone.
        // The target may then track this uncached read, which only costs a spare invalidation.
        if (!sendAsking && ShouldSkipTracking(operation, in command) && connection.ClientTrackingEnabled)
        {
            var caching = new ClientCachingCommand(optOut: true);
            return connection.SendPrefixedBulkStreamAsync(
                in caching, in command, cancellationToken, operation, onFrameCompleted,
                preferredZone, observation, pinToConnection, commandDeadline);
        }

        return sendAsking
            ? ClusterRouter.SendAskingBulkStreamAsync(connection, in command, cancellationToken, operation,
                onFrameCompleted, preferredZone, observation, pinToConnection, commandDeadline)
            : connection.SendBulkStreamAsync(in command, cancellationToken, operation, onFrameCompleted,
                preferredZone, observation, pinToConnection, commandDeadline);
    }
}
