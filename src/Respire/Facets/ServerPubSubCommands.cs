using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;

namespace Respire;

/// <summary>An owned channel name and its node-local subscriber count.</summary>
public readonly record struct RespireChannelSubscriberCount(RespireChannel Channel, long Subscribers);

public partial interface IRespireServerCommands
{
    /// <summary>Lists literal channels on one execution node. Set sharded for PUBSUB SHARDCHANNELS (Redis 7+).</summary>
    /// <remarks>Pattern and channel bytes are not key-prefixed. Pattern subscriptions are excluded.</remarks>
    ValueTask<RespireChannel[]> PubSubChannelsAsync(RespireChannel? pattern = null, bool sharded = false, CancellationToken cancellationToken = default);

    /// <summary>Counts literal subscribers on one execution node. Set sharded for PUBSUB SHARDNUMSUB (Redis 7+).</summary>
    /// <remarks>Names are copied before asynchronous work. Subscription kind does not alter the supplied bytes.</remarks>
    ValueTask<RespireChannelSubscriberCount[]> PubSubSubscriberCountsAsync(ReadOnlySpan<RespireChannel> channels, bool sharded = false, CancellationToken cancellationToken = default);

    /// <summary>Counts unique subscribed patterns on one execution node. Redis: PUBSUB NUMPAT.</summary>
    ValueTask<long> PubSubPatternCountAsync(CancellationToken cancellationToken = default);

    /// <summary>Lists channels separately on every discovered Cluster node, including replicas; one result on standalone.</summary>
    /// <remarks>Cancellation during discovery throws. After discovery it becomes per-node errors in the returned
    /// results, preserving completed successes. Inspect each result's IsSuccess or Error.</remarks>
    ValueTask<RespireServerResult<RespireChannel[]>[]> PubSubChannelsOnAllNodesAsync(RespireChannel? pattern = null, bool sharded = false, CancellationToken cancellationToken = default);

    /// <summary>Counts subscribers separately on every discovered node; results are not aggregated.</summary>
    /// <remarks>Cancellation during discovery throws. After discovery it becomes per-node errors in the returned
    /// results, preserving completed successes. Inspect each result's IsSuccess or Error.</remarks>
    ValueTask<RespireServerResult<RespireChannelSubscriberCount[]>[]> PubSubSubscriberCountsOnAllNodesAsync(ReadOnlySpan<RespireChannel> channels, bool sharded = false, CancellationToken cancellationToken = default);

    /// <summary>Counts unique patterns separately on every discovered node; results are not aggregated.</summary>
    /// <remarks>Cancellation during discovery throws. After discovery it becomes per-node errors in the returned
    /// results, preserving completed successes. Inspect each result's IsSuccess or Error.</remarks>
    ValueTask<RespireServerResult<long>[]> PubSubPatternCountOnAllNodesAsync(CancellationToken cancellationToken = default);
}

internal sealed partial class ServerCommands
{
    // Channel names and patterns are never routing keys, including for sharded introspection.
    private static readonly Verb PubSubChannels = new(-1, "PUBSUB", "CHANNELS");
    private static readonly Verb PubSubShardChannels = new(-1, "PUBSUB", "SHARDCHANNELS");
    private static readonly Verb PubSubNumSub = new(-1, "PUBSUB", "NUMSUB");
    private static readonly Verb PubSubShardNumSub = new(-1, "PUBSUB", "SHARDNUMSUB");
    private static readonly Verb PubSubNumPat = new(-1, "PUBSUB", "NUMPAT");

    private readonly record struct PubSubCall<T>(string Operation, CmdN Command, ResponseConverter<ServerCommands, T> Convert);
    private static readonly PubSubCall<long> PatternCountCall = new("PUBSUB NUMPAT", new CmdN(PubSubNumPat, []),
        static (ServerCommands _, in RespValue value) => ParseSubscriptionCount(in value));

    public ValueTask<RespireChannel[]> PubSubChannelsAsync(RespireChannel? pattern = null, bool sharded = false, CancellationToken cancellationToken = default)
        => ExecutePubSubCallAsync(CreateChannelsCall(pattern, sharded), cancellationToken);

    public ValueTask<RespireChannelSubscriberCount[]> PubSubSubscriberCountsAsync(ReadOnlySpan<RespireChannel> channels, bool sharded = false, CancellationToken cancellationToken = default)
        => ExecutePubSubCallAsync(CreateCountsCall(channels, sharded), cancellationToken);

    public ValueTask<long> PubSubPatternCountAsync(CancellationToken cancellationToken = default)
        => ExecutePubSubCallAsync(PatternCountCall, cancellationToken);

    public ValueTask<RespireServerResult<RespireChannel[]>[]> PubSubChannelsOnAllNodesAsync(RespireChannel? pattern = null, bool sharded = false, CancellationToken cancellationToken = default)
        => ExecutePubSubCallOnAllNodesAsync(CreateChannelsCall(pattern, sharded), cancellationToken);

    public ValueTask<RespireServerResult<RespireChannelSubscriberCount[]>[]> PubSubSubscriberCountsOnAllNodesAsync(ReadOnlySpan<RespireChannel> channels, bool sharded = false, CancellationToken cancellationToken = default)
        => ExecutePubSubCallOnAllNodesAsync(CreateCountsCall(channels, sharded), cancellationToken);

    public ValueTask<RespireServerResult<long>[]> PubSubPatternCountOnAllNodesAsync(CancellationToken cancellationToken = default)
        => ExecutePubSubCallOnAllNodesAsync(PatternCountCall, cancellationToken);

    internal async ValueTask<HashSet<RespireChannel>> GetSubscribedChannelsAsync(
        RespireChannel[] channels, bool sharded, CancellationToken cancellationToken)
    {
        var subscribed = new HashSet<RespireChannel>();

        if (client.Core.Cluster is not { } cluster)
        {
            AddSubscribers(await PubSubSubscriberCountsAsync(channels, sharded, cancellationToken).ConfigureAwait(false));
        }
        else if (!sharded)
        {
            var nodes = await PubSubSubscriberCountsOnAllNodesAsync(channels, false, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            foreach (var node in nodes)
            {
                AddSubscribers(node.Value);
            }
        }
        else
        {
            // Respire opens SSUBSCRIBE on the slot primary. SHARDNUMSUB is node-local
            // and accepts channels in different slots, so one command covers each owner.
            client.AdmitInitialDispatch(cancellationToken);
            await cluster.EnsureConnectedAsync(cancellationToken, discovery: null, observation: default).ConfigureAwait(false);
            var topology = cluster.RoutingSnapshot;

            foreach (var group in channels.GroupBy(channel => topology[channel.ClusterSlot].Primary))
            {
                if (group.Key is null)
                {
                    throw new RespireConnectionException("The cluster has no known primary for a requested channel.");
                }

                var connection = await cluster.GetConnectionAsync(group.First().ClusterSlot, cancellationToken,
                    discovery: null, observation: default).ConfigureAwait(false);

                if (connection.Multiplexer != group.Key)
                {
                    throw new RespireConnectionException("Channel ownership changed during the subscriber query.");
                }

                var call = CreateCountsCall(group.ToArray(), sharded: true);
                AddSubscribers(await client.ConvertOnConnectionAsync(call.Operation, connection, call.Command,
                    cancellationToken, this, call.Convert, admit: true).ConfigureAwait(false));
            }

            if (!ReferenceEquals(topology, cluster.RoutingSnapshot))
            {
                throw new RespireConnectionException("Channel ownership changed during the subscriber query.");
            }
        }

        return subscribed;

        void AddSubscribers(RespireChannelSubscriberCount[] counts)
        {
            foreach (var count in counts)
            {
                if (count.Subscribers > 0)
                {
                    subscribed.Add(count.Channel);
                }
            }
        }
    }

    private ValueTask<T> ExecutePubSubCallAsync<T>(PubSubCall<T> call, CancellationToken cancellationToken)
        => ConvertAsync(call.Operation, call.Command, cancellationToken, call.Convert);

    private ValueTask<RespireServerResult<T>[]> ExecutePubSubCallOnAllNodesAsync<T>(PubSubCall<T> call, CancellationToken cancellationToken)
        => FanOutAsync(call.Operation, call.Command, cancellationToken, call.Convert);

    private static PubSubCall<RespireChannel[]> CreateChannelsCall(RespireChannel? pattern, bool sharded)
        => new(sharded ? "PUBSUB SHARDCHANNELS" : "PUBSUB CHANNELS",
            new CmdN(sharded ? PubSubShardChannels : PubSubChannels, PatternArguments(pattern)),
            sharded ? static (ServerCommands _, in RespValue value) => ParseChannels(in value, true)
                : static (ServerCommands _, in RespValue value) => ParseChannels(in value, false));

    private static PubSubCall<RespireChannelSubscriberCount[]> CreateCountsCall(ReadOnlySpan<RespireChannel> channels, bool sharded)
        => new(sharded ? "PUBSUB SHARDNUMSUB" : "PUBSUB NUMSUB",
            new CmdN(sharded ? PubSubShardNumSub : PubSubNumSub, ChannelArguments(channels)),
            sharded ? static (ServerCommands _, in RespValue value) => ParseSubscriberCounts(in value, true)
                : static (ServerCommands _, in RespValue value) => ParseSubscriberCounts(in value, false));

    private static RespireValue[] PatternArguments(RespireChannel? pattern)
        => pattern is { } value ? [value.AsValue()] : [];

    private static RespireValue[] ChannelArguments(ReadOnlySpan<RespireChannel> channels)
    {
        var arguments = new RespireValue[channels.Length];

        for (var index = 0; index < channels.Length; index++)
        {
            arguments[index] = channels[index].AsValue();
        }

        return arguments;
    }

    private static RespireChannel[] ParseChannels(in RespValue value, bool sharded)
    {
        if (value.Type is not (RespireDataType.Array or RespireDataType.Set))
        {
            throw new RespireProtocolException("PUBSUB channels must be an array.");
        }

        var items = value.AsArray();
        var result = new RespireChannel[items.Length];

        for (var index = 0; index < items.Length; index++)
        {
            result[index] = ParseChannel(in items[index], sharded);
        }

        return result;
    }

    private static RespireChannel ParseChannel(in RespValue value, bool sharded)
    {
        if (value.Type is not (RespireDataType.BulkString or RespireDataType.SimpleString))
        {
            throw new RespireProtocolException("PUBSUB channel names must be strings.");
        }

        var channel = RespireChannel.FromOwnedBytes(value.AsSpan().ToArray());
        return sharded ? RespireChannel.Sharded(channel) : channel;
    }

    private static long ParseSubscriptionCount(in RespValue value)
    {
        if (value.Type != RespireDataType.Integer || value.AsInteger() < 0)
        {
            throw new RespireProtocolException("PUBSUB counts must be nonnegative integers.");
        }

        return value.AsInteger();
    }

    private static RespireChannelSubscriberCount[] ParseSubscriberCounts(in RespValue value, bool sharded)
    {
        if (value.Type is not (RespireDataType.Array or RespireDataType.Map))
        {
            throw new RespireProtocolException("PUBSUB subscriber counts must contain channel/count pairs.");
        }

        var items = value.AsArray();

        if (items.Length % 2 != 0)
        {
            throw new RespireProtocolException("PUBSUB subscriber counts must contain complete channel/count pairs.");
        }

        var result = new RespireChannelSubscriberCount[items.Length / 2];

        for (var index = 0; index < result.Length; index++)
        {
            result[index] = new(ParseChannel(in items[index * 2], sharded), ParseSubscriptionCount(in items[index * 2 + 1]));
        }

        return result;
    }
}
