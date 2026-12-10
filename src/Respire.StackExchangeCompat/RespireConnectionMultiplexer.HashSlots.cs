using Respire.Internal;
using StackExchange.Redis;

namespace Respire.StackExchangeCompat;

public sealed partial class RespireConnectionMultiplexer
{
    private const int NoSlot = -1;

    /// <summary>
    /// Returns the Redis Cluster hash slot of the physical key this adapter sends, including
    /// <c>{hash tag}</c> semantics and the native <see cref="RespireOptions.KeyPrefix"/>.
    /// </summary>
    /// <remarks>Returns -1 for a null key and for any configuration other than
    /// <see cref="RespireOptions.UseCluster"/>, as StackExchange.Redis does on a standalone server.</remarks>
    public int HashSlot(RedisKey key)
    {
        if (!_configuration.UseCluster)
        {
            return NoSlot;
        }

        byte[]? bytes = key;

        if (bytes is null)
        {
            return NoSlot;
        }

        var logical = new RespireKey(bytes);
        return (_wrappedClient is { } client ? client.ResolveKey(logical)
            : _keyPrefix is { } prefix ? logical.Prepend(prefix) : logical).ClusterSlot;
    }

    /// <inheritdoc cref="HashSlot(RedisKey)" />
    public int GetHashSlot(RedisKey key) => HashSlot(key);

    /// <summary>
    /// Returns the Redis Cluster hash slot of the physical channel this adapter publishes to,
    /// including the native <see cref="RespireOptions.PubSubPrefix"/>.
    /// </summary>
    /// <remarks>
    /// Returns -1 for a null channel and for any configuration other than <see cref="RespireOptions.UseCluster"/>.
    /// The adapter treats every channel as an ordinary channel, so a keyspace or keyevent channel built with a
    /// <see cref="RedisChannel"/> notification factory hashes its full name with the prefix. StackExchange.Redis
    /// returns -1 for multi-node notification channels and hashes only the key of a single-key keyspace channel.
    /// </remarks>
    public int HashSlot(RedisChannel channel)
    {
        if (!_configuration.UseCluster)
        {
            return NoSlot;
        }

        byte[]? bytes = channel;

        if (bytes is null)
        {
            return NoSlot;
        }

        if (_wrappedClient is { } client)
        {
            return ClusterHash.GetSlot(client.ResolveChannel(new RespireChannel(bytes)).Span);
        }

        if (_pubSubPrefix is not { } prefix)
        {
            return ClusterHash.GetSlot(bytes);
        }

        var physical = new byte[checked(prefix.Length + bytes.Length)];
        prefix.CopyTo(physical, 0);
        bytes.CopyTo(physical, prefix.Length);
        return ClusterHash.GetSlot(physical);
    }
}
