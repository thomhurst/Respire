using System.Text;

namespace Respire.Testing;

public sealed partial class RespireFakeServer
{
    private enum SubscriptionKind
    {
        Channel,
        Pattern,
        Shard,
    }

    // Command dispatch invokes these handlers synchronously while holding _gate.
    private readonly Dictionary<byte[], HashSet<Connection>> _subscribers = new(BinaryKeyComparer.Instance);
    private readonly Dictionary<byte[], HashSet<Connection>> _patternSubscribers = new(BinaryKeyComparer.Instance);
    private readonly Dictionary<byte[], HashSet<Connection>> _shardSubscribers = new(BinaryKeyComparer.Instance);

    private static FakeReply Ping(Connection connection, byte[][] args)
    {
        // Redis RESP2 subscribed mode uses the two-element pong frame, even without a payload.
        if (connection.IsResp2Subscribed)
        {
            return FakeReply.Array([FakeReply.Text("pong"), FakeReply.Bulk(args.Length == 1 ? [] : args[1])]);
        }

        return args.Length == 1 ? FakeReply.Simple("PONG") : FakeReply.Bulk(args[1]);
    }

    private static bool IsSubscriptionCommand(string command)
        => command is "SUBSCRIBE" or "UNSUBSCRIBE" or "PSUBSCRIBE" or "PUNSUBSCRIBE" or "SSUBSCRIBE" or "SUNSUBSCRIBE";

    private static FakeReply SubscribedContextError(string command)
        => FakeReply.Error($"ERR Can't execute '{command.ToLowerInvariant()}': only (P|S)SUBSCRIBE / (P|S)UNSUBSCRIBE / PING / QUIT / RESET are allowed in this context");

    private Dictionary<byte[], HashSet<Connection>> Routes(SubscriptionKind kind) => kind switch
    {
        SubscriptionKind.Pattern => _patternSubscribers,
        SubscriptionKind.Shard => _shardSubscribers,
        _ => _subscribers,
    };

    private static HashSet<byte[]> OwnedRoutes(Connection connection, SubscriptionKind kind) => kind switch
    {
        SubscriptionKind.Pattern => connection.Patterns,
        SubscriptionKind.Shard => connection.ShardChannels,
        _ => connection.Channels,
    };

    // Redis counts channels and patterns together; shard channels have their own count.
    private static int SubscriptionCount(Connection connection, SubscriptionKind kind)
        => kind == SubscriptionKind.Shard ? connection.ShardChannels.Count : connection.Channels.Count + connection.Patterns.Count;

    private FakeReply Subscribe(Connection connection, byte[][] args, SubscriptionKind kind)
    {
        var verb = kind switch
        {
            SubscriptionKind.Pattern => "psubscribe",
            SubscriptionKind.Shard => "ssubscribe",
            _ => "subscribe",
        };
        var owned = OwnedRoutes(connection, kind);
        var routes = Routes(kind);
        var replies = new FakeReply[args.Length - 1];

        for (var index = 1; index < args.Length; index++)
        {
            var name = args[index];

            if (owned.Add(name))
            {
                if (!routes.TryGetValue(name, out var listeners))
                {
                    routes[name] = listeners = [];
                }

                listeners.Add(connection);
            }

            replies[index - 1] = SubscriptionReply(verb, name, SubscriptionCount(connection, kind));
        }

        return FakeReply.Sequence(replies);
    }

    private FakeReply Unsubscribe(Connection connection, byte[][] args, SubscriptionKind kind)
    {
        var verb = kind switch
        {
            SubscriptionKind.Pattern => "punsubscribe",
            SubscriptionKind.Shard => "sunsubscribe",
            _ => "unsubscribe",
        };
        var owned = OwnedRoutes(connection, kind);
        var names = args.Length == 1 ? owned.ToArray() : args[1..];

        if (names.Length == 0)
        {
            return SubscriptionReply(verb, null, SubscriptionCount(connection, kind));
        }

        var replies = new FakeReply[names.Length];

        for (var index = 0; index < names.Length; index++)
        {
            RemoveSubscriptionLocked(connection, names[index], kind);
            replies[index] = SubscriptionReply(verb, names[index], SubscriptionCount(connection, kind));
        }

        return FakeReply.Sequence(replies);
    }

    private static FakeReply SubscriptionReply(string kind, byte[]? channel, int count)
        => FakeReply.Push([FakeReply.Text(kind), FakeReply.Bulk(channel), FakeReply.Integer(count)]);

    private FakeReply Publish(byte[][] args, bool sharded)
    {
        var channel = args[1];
        var payload = args[2];

        if (sharded)
        {
            return FakeReply.Integer(DeliverLocked(_shardSubscribers.GetValueOrDefault(channel),
                FakeReply.Push([FakeReply.Text("smessage"), FakeReply.Bulk(channel), FakeReply.Bulk(payload)])));
        }

        // Redis delivers to channel subscribers first, then to each matching pattern. A connection
        // subscribed through both routes receives one frame per route, and each counts as a receiver.
        var receivers = DeliverLocked(_subscribers.GetValueOrDefault(channel),
            FakeReply.Push([FakeReply.Text("message"), FakeReply.Bulk(channel), FakeReply.Bulk(payload)]));

        if (_patternSubscribers.Count != 0)
        {
            // Overflow may remove a slow connection's patterns while we publish.
            foreach (var (pattern, listeners) in _patternSubscribers.ToArray())
            {
                if (PubSubGlob(channel, pattern))
                {
                    receivers += DeliverLocked(listeners, FakeReply.Push([FakeReply.Text("pmessage"),
                        FakeReply.Bulk(pattern), FakeReply.Bulk(channel), FakeReply.Bulk(payload)]));
                }
            }
        }

        return FakeReply.Integer(receivers);
    }

    private int DeliverLocked(HashSet<Connection>? listeners, FakeReply message)
    {
        if (listeners is null)
        {
            return 0;
        }

        byte[]? resp2 = null, resp3 = null;
        var receivers = 0;
        // Overflow may remove a slow connection from this route while we publish.
        foreach (var listener in listeners.ToArray())
        {
            if (!IsActive(listener))
            {
                continue;
            }
            // Count the active route even if this publication triggers its output limit.
            // As with Redis, a receiver count is not an acknowledgement of delivery.
            receivers++;
            var bytes = listener.Resp3 ? resp3 ??= message.Encode(true) : resp2 ??= message.Encode(false);
            QueueOutputLocked(listener, bytes, push: true)?.Ready.TrySetResult();
        }

        return receivers;
    }

    private static bool IsActive(Connection connection) => !connection.Closed && !connection.Lifetime.IsCancellationRequested;

    private FakeReply PubSub(byte[][] args)
    {
        // Execute has already validated the subcommand and its minimum arity.
        switch (Token(args[1]))
        {
            case "CHANNELS":
            case "SHARDCHANNELS":
                if (args.Length > 3)
                {
                    return FakeReply.Error($"ERR unknown subcommand or wrong number of arguments for '{Encoding.UTF8.GetString(args[1])}'. Try PUBSUB HELP.");
                }

                var routes = Token(args[1]) == "CHANNELS" ? _subscribers : _shardSubscribers;
                var channels = new List<FakeReply>();

                foreach (var (channel, listeners) in routes)
                {
                    if (listeners.Any(IsActive) && (args.Length == 2 || PubSubGlob(channel, args[2])))
                    {
                        channels.Add(FakeReply.Bulk(channel));
                    }
                }

                return FakeReply.Array(channels.ToArray());
            case "NUMSUB":
            case "SHARDNUMSUB":
                var counted = Token(args[1]) == "NUMSUB" ? _subscribers : _shardSubscribers;
                var counts = new FakeReply[(args.Length - 2) * 2];

                for (var index = 2; index < args.Length; index++)
                {
                    counts[(index - 2) * 2] = FakeReply.Bulk(args[index]);
                    counts[(index - 2) * 2 + 1] = FakeReply.Integer(counted.TryGetValue(args[index], out var listeners)
                        ? listeners.Count(IsActive)
                        : 0);
                }

                return FakeReply.Array(counts);
            default:
                return FakeReply.Integer(_patternSubscribers.Values.Count(listeners => listeners.Any(IsActive)));
        }
    }

    private static bool PubSubGlob(ReadOnlySpan<byte> channel, ReadOnlySpan<byte> pattern)
    {
        // Redis's matcher accepts an empty channel only for an empty pattern, even for '*'.
        if (channel.IsEmpty)
        {
            return pattern.IsEmpty;
        }

        // The matcher only retries the latest star, so its work is bounded by channel x pattern.
        // Redis matches such patterns in full, so a fixed budget would silently drop valid routes.
        var remainingWork = int.MaxValue;
        return ArrayGlob(channel, pattern, ignoreCase: false, ref remainingWork);
    }

    private void RemoveSubscriptionLocked(Connection connection, byte[] name, SubscriptionKind kind)
    {
        var routes = Routes(kind);

        if (!OwnedRoutes(connection, kind).Remove(name) || !routes.TryGetValue(name, out var listeners))
        {
            return;
        }

        listeners.Remove(connection);

        if (listeners.Count == 0)
        {
            routes.Remove(name);
        }
    }

    private void RemoveSubscriptionsLocked(Connection connection)
    {
        foreach (var kind in (ReadOnlySpan<SubscriptionKind>)[SubscriptionKind.Channel, SubscriptionKind.Pattern, SubscriptionKind.Shard])
        {
            foreach (var name in OwnedRoutes(connection, kind).ToArray())
            {
                RemoveSubscriptionLocked(connection, name, kind);
            }
        }
    }
}
