namespace Respire.SignalR;

/// <summary>Reports when a user's first connection to a hub opens and their last connection closes, across all backplane servers.</summary>
/// <remarks>
/// When a handler is attached, each server records in Redis that it holds a user's connections when their first local
/// connection opens, and removes the record when their last local connection closes. One atomic script makes each change
/// and decides whether it is a transition, so racing servers cannot both miss one: the change that leaves no other server
/// holding the user reports it. Apps that attach no handler make no presence requests.
/// <para>Handlers can finish out of order, across servers and on one server. Each transition carries a
/// <see cref="RespireUserPresenceTransition.Version"/> that increases with every change for the user, so apply a transition
/// only when its version is greater than the last one applied for that user.</para>
/// <para>Every server must attach a handler; servers without one are not recorded. A server that stops without closing its
/// connections, such as after a crash, reports nothing; its records stop counting once its lease expires, after at most
/// 30 seconds. A transition can be reported twice after a Redis failure or a lapsed lease, and is reported late when Redis
/// is unavailable as the connection changes.</para>
/// </remarks>
public interface IRespireHubPresence<THub> where THub : Hub
{
    /// <summary>Raised after a user's first connection opens or their last connection closes.</summary>
    /// <remarks>Attach handlers before the hub accepts connections. The lifetime manager awaits each handler before
    /// completing the connection or disconnection; it logs and ignores handler exceptions. The token is canceled when the
    /// backplane stops.</remarks>
    event Func<RespireUserPresenceTransition, CancellationToken, ValueTask>? UserPresenceChanged;
}

/// <summary>A user's presence transition on a hub.</summary>
/// <param name="UserId">The user identifier from <see cref="HubConnectionContext.UserIdentifier"/>.</param>
/// <param name="Connected"><see langword="true"/> when the user's first connection opened; <see langword="false"/> when their last connection closed.</param>
/// <param name="Version">
/// The user's presence version, which increases with every presence change for the user on this hub, on any server.
/// A transition with a greater version supersedes one with a smaller version. A version is the Redis server's clock in
/// microseconds, or one more than the user's previous version when that is greater, so versions keep increasing after
/// the user's presence record expires unless that clock moves back.
/// </param>
public readonly record struct RespireUserPresenceTransition(string UserId, bool Connected, long Version);

internal sealed class RespireHubPresence<THub>(HubLifetimeManager<THub> manager) : IRespireHubPresence<THub> where THub : Hub
{
    private readonly RespireHubLifetimeManager<THub> _manager = manager as RespireHubLifetimeManager<THub>
        ?? throw new InvalidOperationException($"{nameof(IRespireHubPresence<THub>)} requires the Respire SignalR backplane.");

    public event Func<RespireUserPresenceTransition, CancellationToken, ValueTask>? UserPresenceChanged
    {
        add => _manager.UserPresenceChanged += value;
        remove => _manager.UserPresenceChanged -= value;
    }
}
