using Respire.SignalR.Internal;

namespace Respire.SignalR;

/// <summary>Manages and messages this hub's groups by user ID across every backplane server.</summary>
/// <remarks>Every server applies each operation to its own connections, so the caller needs no
/// connection IDs. Every server must run a Respire backplane that supports these operations;
/// connections on Microsoft or older Respire servers are not affected. On Cluster, the membership
/// changes need <see cref="RespireSignalROptions.UseShardedPubSub"/>. Outside Cluster, every server must
/// subscribe on the writable primary: a primary's receiver count leaves out subscribers on its read
/// replicas, so a server connected directly to a replica can apply a change after the call completes.
/// Each manager also needs its own
/// <see cref="RespireClient"/>: managers for this hub that share one client's subscription do not
/// acknowledge membership changes, and calls from them throw <see cref="NotSupportedException"/>.</remarks>
public interface IRespireHubUserGroups<THub> where THub : Hub
{
    /// <summary>Adds every current connection of the user, on every server, to the group.</summary>
    /// <remarks>Completes once each Respire server has applied the change, so a following group send
    /// reaches the user's connections. Connections the user opens later are not added. Throws
    /// <see cref="TimeoutException"/> if a server does not acknowledge within
    /// <see cref="RespireSignalROptions.GroupAckTimeout"/>; the change can then be partly applied.</remarks>
    Task AddUserToGroupAsync(string userId, string groupName, CancellationToken cancellationToken = default);

    /// <summary>Removes every current connection of the user, on every server, from the group.</summary>
    /// <remarks>Completes once each Respire server has applied the change, so a following group send
    /// does not reach the user's connections. A connection that joins afterwards is a new membership.
    /// Throws <see cref="TimeoutException"/> if a server does not acknowledge within
    /// <see cref="RespireSignalROptions.GroupAckTimeout"/>; the change can then be partly applied.</remarks>
    Task RemoveUserFromGroupAsync(string userId, string groupName, CancellationToken cancellationToken = default);

    /// <summary>Sends to the group's connections, skipping every connection of the excluded users.</summary>
    /// <remarks>Each server skips its own matching connections. Microsoft and older Respire servers
    /// cannot apply the exclusion, so they drop the message and log an error instead of delivering it.</remarks>
    Task SendGroupExceptUsersAsync(string groupName, string methodName, object?[] args,
        IReadOnlyList<string> excludedUserIds, CancellationToken cancellationToken = default);
}

internal sealed class RespireHubUserGroups<THub>(HubLifetimeManager<THub> manager)
    : IRespireHubUserGroups<THub>, IRespireHubUserGroupMoves<THub> where THub : Hub
{
    private RespireHubLifetimeManager<THub> Manager => manager as RespireHubLifetimeManager<THub>
        ?? throw new InvalidOperationException(
            $"{nameof(IRespireHubUserGroups<THub>)} requires the Respire backplane as the hub lifetime manager.");

    public Task AddUserToGroupAsync(string userId, string groupName, CancellationToken cancellationToken = default)
        => Manager.SendUserGroupActionAndWaitForAcks(userId, groupName, GroupAction.Add, cancellationToken);

    public Task RemoveUserFromGroupAsync(string userId, string groupName, CancellationToken cancellationToken = default)
        => Manager.SendUserGroupActionAndWaitForAcks(userId, groupName, GroupAction.Remove, cancellationToken);

    public Task MoveUserBetweenGroupsAsync(string userId, string sourceGroup, string destinationGroup,
        CancellationToken cancellationToken = default)
        => Manager.MoveUserBetweenGroupsAsync(userId, sourceGroup, destinationGroup, cancellationToken);

    public Task SendGroupExceptUsersAsync(string groupName, string methodName, object?[] args,
        IReadOnlyList<string> excludedUserIds, CancellationToken cancellationToken = default)
        => Manager.SendGroupExceptUsersAsync(groupName, methodName, args, excludedUserIds, cancellationToken);
}
