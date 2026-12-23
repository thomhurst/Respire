namespace Respire.SignalR;

/// <summary>Lists which users are in this hub's groups, and which groups a user is in, across every backplane server.</summary>
/// <remarks><see cref="RespireSignalRServiceCollectionExtensions.AddRespire"/> registers this interface. Use it to find
/// whom a permission change affects, then remove them with <see cref="IRespireHubUserGroups{THub}.RemoveUserFromGroupAsync"/>.
/// <para>Each server answers from its own connections. A connection that joins a group after its server answers is not
/// listed, so the hub's join path must check access as it is after the change.</para>
/// <para>Both methods throw <see cref="TimeoutException"/> if a server does not answer within
/// <see cref="RespireSignalROptions.GroupAckTimeout"/>, which includes Respire servers too old to support them, rather
/// than return a partial list. The server, Cluster and client requirements of <see cref="IRespireHubUserGroups{THub}"/>
/// membership changes also apply. Connections on servers that run Microsoft's backplane are not listed.</para></remarks>
public interface IRespireHubGroupMembers<THub> where THub : Hub
{
    /// <summary>Returns each user that has a connection in any of the groups, on any server, once and in no particular order.</summary>
    /// <remarks>Connections without a <see cref="HubConnectionContext.UserIdentifier"/> are left out. Outside Cluster,
    /// groups that no connection is in cause no request to another server.</remarks>
    Task<IReadOnlyList<string>> GetUsersInGroupsAsync(IReadOnlyList<string> groupNames,
        CancellationToken cancellationToken = default);

    /// <summary>Returns each group that any of the user's connections is in, on any server, once and in no particular order.</summary>
    /// <remarks>Outside Cluster, a user without connections causes no request to another server.</remarks>
    Task<IReadOnlyList<string>> GetGroupsOfUserAsync(string userId, CancellationToken cancellationToken = default);
}

internal sealed class RespireHubGroupMembers<THub>(HubLifetimeManager<THub> manager)
    : IRespireHubGroupMembers<THub> where THub : Hub
{
    private RespireHubLifetimeManager<THub> Manager => manager as RespireHubLifetimeManager<THub>
        ?? throw new InvalidOperationException(
            $"{nameof(IRespireHubGroupMembers<THub>)} requires the Respire backplane as the hub lifetime manager.");

    public Task<IReadOnlyList<string>> GetUsersInGroupsAsync(IReadOnlyList<string> groupNames,
        CancellationToken cancellationToken = default)
        => Manager.GetUsersInGroupsAsync(groupNames, cancellationToken);

    public Task<IReadOnlyList<string>> GetGroupsOfUserAsync(string userId, CancellationToken cancellationToken = default)
        => Manager.GetGroupsOfUserAsync(userId, cancellationToken);
}
