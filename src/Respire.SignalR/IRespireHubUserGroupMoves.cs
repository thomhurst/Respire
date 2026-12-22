namespace Respire.SignalR;

/// <summary>Optional capability that moves a user's connections between this hub's groups on every backplane server.</summary>
/// <remarks><see cref="RespireSignalRServiceCollectionExtensions.AddRespire"/> registers this interface, so inject it
/// directly. The built-in <see cref="IRespireHubUserGroups{THub}"/> also implements it. A decorator of that interface
/// that should expose moves must implement this interface and forward to the wrapped service. The server, Cluster and
/// client requirements of <see cref="IRespireHubUserGroups{THub}"/> membership changes also apply to moves.</remarks>
public interface IRespireHubUserGroupMoves<THub> where THub : Hub
{
    /// <summary>Moves the user's connections that are in <paramref name="sourceGroup"/>, on every server, to
    /// <paramref name="destinationGroup"/>. The user's other connections are not changed.</summary>
    /// <remarks>Completes once each Respire server has applied the change, so a following group send
    /// reaches the moved connections through the destination group only. Each connection joins the
    /// destination before it leaves the source, so a send during the move can reach it through both.
    /// Repeating a completed move does nothing, and so does a move to the same group.
    /// <para>A connection's move never interleaves with its other membership changes. To leave both groups
    /// while a move can run, use <see cref="IRespireHubConnectionGroups{THub}.RemoveFromGroupsAsync"/>: a move
    /// between two separate leaves can put the connection back in the group it left first.</para>
    /// Throws <see cref="TimeoutException"/> if a server does not acknowledge within
    /// <see cref="RespireSignalROptions.GroupAckTimeout"/>, which includes Respire servers too old to
    /// support moves; the change can then be partly applied, and the call can be repeated.</remarks>
    Task MoveUserBetweenGroupsAsync(string userId, string sourceGroup, string destinationGroup,
        CancellationToken cancellationToken = default);
}
