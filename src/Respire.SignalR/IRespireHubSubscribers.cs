using Microsoft.Extensions.Options;
using Respire.SignalR.Internal;

namespace Respire.SignalR;

/// <summary>Checks which group or user channels for this hub currently have backplane subscribers.</summary>
/// <remarks>Results contain each matching name once, in input order. Membership can change before
/// a subsequent send. A failed query throws so the caller can send to the full audience.</remarks>
public interface IRespireHubSubscribers<THub> where THub : Hub
{
    /// <summary>Returns the requested groups that have a subscriber on any backplane server.</summary>
    ValueTask<IReadOnlyList<string>> GetGroupsWithSubscribersAsync(IReadOnlyList<string> groups,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the requested user IDs that have a subscriber on any backplane server.</summary>
    ValueTask<IReadOnlyList<string>> GetConnectedUsersAsync(IReadOnlyList<string> userIds,
        CancellationToken cancellationToken = default);
}

internal sealed class RespireHubSubscribers<THub>(RespireClient client, IOptions<RespireSignalROptions> options)
    : IRespireHubSubscribers<THub> where THub : Hub
{
    private readonly string _hubPrefix = options.Value.ChannelPrefix + typeof(THub).FullName;
    private readonly bool _sharded = options.Value.UseShardedPubSub;

    public ValueTask<IReadOnlyList<string>> GetGroupsWithSubscribersAsync(IReadOnlyList<string> groups,
        CancellationToken cancellationToken = default)
        => QueryAsync(groups, RedisChannels.Group, cancellationToken);

    public ValueTask<IReadOnlyList<string>> GetConnectedUsersAsync(IReadOnlyList<string> userIds,
        CancellationToken cancellationToken = default)
        => QueryAsync(userIds, RedisChannels.User, cancellationToken);

    // A single-name query for presence checks, without the batch path's de-duplication and result list.
    internal async ValueTask<bool> IsUserConnectedAsync(string userId, CancellationToken cancellationToken)
    {
        var server = (ServerCommands)client.Server;
        RespireChannel[] channels = [client.ResolveChannel(RedisChannels.User(_hubPrefix, userId))];
        var subscribed = await server.GetSubscribedChannelsAsync(channels, _sharded, cancellationToken).ConfigureAwait(false);
        return subscribed.Count != 0;
    }

    private async ValueTask<IReadOnlyList<string>> QueryAsync(IReadOnlyList<string> names,
        Func<string, string, string> channelName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(names);
        cancellationToken.ThrowIfCancellationRequested();

        if (names.Count == 0)
        {
            return [];
        }

        string[] candidates = names.Distinct(StringComparer.Ordinal).ToArray();
        var channels = new RespireChannel[candidates.Length];

        for (int index = 0; index < candidates.Length; index++)
        {
            ArgumentNullException.ThrowIfNull(candidates[index], nameof(names));
            channels[index] = client.ResolveChannel(channelName(_hubPrefix, candidates[index]));
        }

        var server = (ServerCommands)client.Server;
        var subscribed = await server.GetSubscribedChannelsAsync(channels, _sharded, cancellationToken).ConfigureAwait(false);
        var result = new List<string>(subscribed.Count);

        for (int index = 0; index < candidates.Length; index++)
        {
            if (subscribed.Contains(channels[index]))
            {
                result.Add(candidates[index]);
            }
        }

        return result;
    }
}
