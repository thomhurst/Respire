using Respire.SignalR.Internal;

namespace Respire.SignalR;

/// <summary>Manages, lists and messages this hub's groups by user ID across every backplane server.</summary>
/// <remarks>Every server applies each operation to its own connections, so the caller needs no
/// connection IDs. Every server must run a Respire backplane that supports these operations;
/// connections on Microsoft or older Respire servers are not affected. On Cluster, the membership
/// changes and lists need <see cref="RespireSignalROptions.UseShardedPubSub"/>. Outside Cluster, every server must
/// subscribe on the writable primary: a primary's receiver count leaves out subscribers on its read
/// replicas, so a server connected directly to a replica can apply a change after the call completes.
/// Each manager also needs its own
/// <see cref="RespireClient"/>: managers for this hub that share one client's subscription do not
/// acknowledge membership changes or answer lists, and those calls from them throw <see cref="NotSupportedException"/>.</remarks>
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

    /// <summary>Returns each user that has a connection in any of the groups, on any server, once and in no particular order.</summary>
    /// <remarks>Use it to find whom a permission change affects, then call <see cref="RemoveUserFromGroupAsync"/>.
    /// Connections without a <see cref="HubConnectionContext.UserIdentifier"/> are left out. A user who leaves the
    /// groups during the call can be listed. A connection that joins after its server answers is not, so the hub's
    /// join path must check access as it is after the change. Outside Cluster, groups that no connection is in cause
    /// no request to another server. Throws <see cref="TimeoutException"/>, rather than return a partial list, if a
    /// server does not answer within <see cref="RespireSignalROptions.GroupAckTimeout"/>, which includes Respire
    /// servers too old to support lists. An implementation that does not override this method throws
    /// <see cref="NotSupportedException"/>.</remarks>
    Task<IReadOnlyList<string>> GetUsersInGroupsAsync(IReadOnlyList<string> groupNames,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"This implementation does not support {nameof(GetUsersInGroupsAsync)}.");

    /// <summary>Returns each group that any of the user's connections is in, on any server, once and in no particular order.</summary>
    /// <remarks>A group that a connection joins after its server answers is not listed. Outside Cluster, a user without
    /// connections causes no request to another server. Throws <see cref="TimeoutException"/>, rather than return a
    /// partial list, if a server does not answer within <see cref="RespireSignalROptions.GroupAckTimeout"/>, which
    /// includes Respire servers too old to support lists. An implementation that does not override this method throws
    /// <see cref="NotSupportedException"/>.</remarks>
    Task<IReadOnlyList<string>> GetGroupsOfUserAsync(string userId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"This implementation does not support {nameof(GetGroupsOfUserAsync)}.");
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

    public Task<IReadOnlyList<string>> GetUsersInGroupsAsync(IReadOnlyList<string> groupNames,
        CancellationToken cancellationToken = default)
        => Manager.GetUsersInGroupsAsync(groupNames, cancellationToken);

    public Task<IReadOnlyList<string>> GetGroupsOfUserAsync(string userId, CancellationToken cancellationToken = default)
        => Manager.GetGroupsOfUserAsync(userId, cancellationToken);
}
