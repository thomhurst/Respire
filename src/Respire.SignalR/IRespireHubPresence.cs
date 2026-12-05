namespace Respire.SignalR;

/// <summary>Reports when a user's first connection to a hub opens and their last connection closes, across all backplane servers.</summary>
/// <remarks>
/// The server that handled the connection raises <see cref="UserPresenceChanged"/> after it applies the user channel
/// subscription change. Before subscribing a user's first local connection, it checks whether any server already has a
/// subscriber; after unsubscribing the user's last local connection, it checks whether any server still has one. Apps that
/// attach no handler make no extra Redis requests.
/// <para>Servers that change a user's subscription at the same time can each report the same transition. Handlers for
/// one user can also finish out of order, even on one server: the server releases its subscription lock before awaiting
/// handlers, so a reconnect can report the user as connected while the handler for their previous disconnection is still
/// running. Publish idempotent state rather than counting events, and re-read current presence when order matters.
/// A server that stops without closing its connections, such as after a crash, reports nothing. Use
/// <see cref="IRespireHubSubscribers{THub}.GetConnectedUsersAsync"/> for current presence.</para>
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
public readonly record struct RespireUserPresenceTransition(string UserId, bool Connected);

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
