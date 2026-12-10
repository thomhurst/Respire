namespace Respire.Internal;

/// <summary>
/// Rejects a new subscription while recovery owns the pub/sub connection. The subscribe path
/// catches it, waits for <see cref="Recovery"/> and tries again; callers see a plain
/// <see cref="RespireConnectionException"/> if the wait runs out.
/// </summary>
internal sealed class PubSubRecoveryPendingException(string message, Task recovery) : RespireConnectionException(message)
{
    /// <summary>Completes when the recovery episode ends, whether it restored the connection or not.</summary>
    internal Task Recovery
    {
        get;
    } = recovery;
}
