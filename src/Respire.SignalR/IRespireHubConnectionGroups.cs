namespace Respire.SignalR;

/// <summary>Changes one connection's membership of several of this hub's groups as a single step.</summary>
/// <remarks><see cref="RespireSignalRServiceCollectionExtensions.AddRespire"/> registers this interface.</remarks>
public interface IRespireHubConnectionGroups<THub> where THub : Hub
{
    /// <summary>Removes the connection, on whichever server holds it, from every listed group.</summary>
    /// <remarks>No other membership change of the connection runs between the removals. A concurrent
    /// <see cref="IRespireHubUserGroupMoves{THub}.MoveUserBetweenGroupsAsync"/> between two of the groups, in
    /// either direction, therefore leaves the connection in neither. Group sends are not held back, so a
    /// send during the call can still reach the connection through some of the groups.
    /// <para>Groups that the connection is not in are ignored, and an empty list does nothing. If a Redis
    /// unsubscribe fails, the connection still leaves every listed group, and the call then reports the
    /// failure.</para>
    /// <para>For a connection on another server, throws <see cref="TimeoutException"/> if that server does not
    /// acknowledge within <see cref="RespireSignalROptions.GroupAckTimeout"/>. That includes a connection that
    /// no longer exists, a failed unsubscribe, and a server that runs Microsoft's backplane or a Respire
    /// version without this operation, which changes nothing.</para></remarks>
    Task RemoveFromGroupsAsync(string connectionId, IReadOnlyList<string> groupNames,
        CancellationToken cancellationToken = default);
}

internal sealed class RespireHubConnectionGroups<THub>(HubLifetimeManager<THub> manager)
    : IRespireHubConnectionGroups<THub> where THub : Hub
{
    private RespireHubLifetimeManager<THub> Manager => manager as RespireHubLifetimeManager<THub>
        ?? throw new InvalidOperationException(
            $"{nameof(IRespireHubConnectionGroups<THub>)} requires the Respire backplane as the hub lifetime manager.");

    public Task RemoveFromGroupsAsync(string connectionId, IReadOnlyList<string> groupNames,
        CancellationToken cancellationToken = default)
        => Manager.RemoveFromGroupsAsync(connectionId, groupNames, cancellationToken);
}
