using Respire.Internal;

namespace Respire;

public sealed partial class RespireClient
{
    /// <summary>
    /// Rejects a fail-fast command while the primary or Cluster route has never connected and an
    /// attempt is running or has failed. The first command passes and makes the first attempt.
    /// Call it once per logical command, directly before the acquisition that connects.
    /// </summary>
    internal void AdmitInitialDispatch(CancellationToken cancellationToken)
    {
        if (_backlogPolicy == RespireBacklogPolicy.FailFast && !_core.HasConnectedInitially)
        {
            _core.AdmitInitialDispatch(cancellationToken);
        }
    }

    /// <summary>
    /// Connects a cold Cluster client once before a fail-fast command splits into parallel parts.
    /// Otherwise the first part would make the attempt and the others would be rejected.
    /// </summary>
    internal ValueTask PrepareInitialFanOutAsync(CancellationToken cancellationToken)
        => _backlogPolicy == RespireBacklogPolicy.FailFast && !_core.HasConnectedInitially
            ? _core.PrepareInitialFanOutAsync(cancellationToken) : default;

    /// <summary>
    /// The view that startup and health probes use to make the initial connection. Their purpose is
    /// to wait for it, so a fail-fast client probes with the queue policy until it has connected.
    /// </summary>
    internal RespireClient InitialConnectionView
        => _backlogPolicy == RespireBacklogPolicy.FailFast && !_core.HasConnectedInitially
            ? (RespireClient)WithBacklogPolicy(RespireBacklogPolicy.Queue) : this;
}
