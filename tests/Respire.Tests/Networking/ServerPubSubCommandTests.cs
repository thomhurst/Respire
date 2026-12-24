using System.Text;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class ServerPubSubCommandTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FanOutLimitsActiveNodesAndAttributesQueuedCancellation(bool cancel)
    {
        var servers = Enumerable.Range(0, 10).Select(index => new FakeRespServer(index == 0 ? 2 : 1, Integer(index))).ToArray();

        try
        {
            var started = new System.Collections.Concurrent.ConcurrentQueue<(FakeRespServer Server, int Connection)>();
            var firstWave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var topology = string.Join('\n', servers.Select((server, index) =>
                $"n{index} 127.0.0.1:{server.Port}@2 {(index == 0 ? "myself,master" : "slave")} {(index == 0 ? "-" : "n0")} 0 0 1 connected"));

            foreach (var server in servers)
            {
                server.SuppressReply = command =>
                {
                    if (command == "CLUSTER SLOTS")
                    {
                        _ = server.SendRawAsync(Slots(server.Port));
                        return true;
                    }

                    if (command == "CLUSTER NODES")
                    {
                        _ = server.SendRawAsync(Bulk(Encoding.ASCII.GetBytes(topology)));
                        return true;
                    }

                    if (command != "PUBSUB NUMPAT")
                    {
                        return false;
                    }

                    started.Enqueue((server, server.ReceivedConnectionIds[^1]));

                    if (started.Count == 8)
                    {
                        firstWave.TrySetResult();
                    }

                    if (started.Count == 10)
                    {
                        allStarted.TrySetResult();
                    }

                    return true;
                };
            }

#pragma warning disable RESP010 // This fan-out test owns its cluster client and ten fake nodes to inspect the concurrency cap and queued cancellation.
            await using var client = await RespireClient.ConnectAsync(new RespireOptions
            {
                Protocol = RespireProtocol.Resp2,
                UseCluster = true,
                Connections = 1,
                Endpoints = [new("127.0.0.1", servers[0].Port)],
            });
#pragma warning restore RESP010
            using var cancellation = new CancellationTokenSource();
            var executing = client.Server.PubSubPatternCountOnAllNodesAsync(cancellation.Token).AsTask();
            await firstWave.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(started.Count).IsEqualTo(8);

            if (cancel)
            {
                cancellation.Cancel();
            }
            else
            {
                foreach (var item in started.ToArray())
                {
                    await item.Server.SendRawAsync(Integer(1), item.Connection);
                }

                await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                foreach (var item in started.ToArray().Skip(8))
                {
                    await item.Server.SendRawAsync(Integer(1), item.Connection);
                }
            }

            var results = await executing.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(results.Select(result => result.Endpoint.Port)).IsEquivalentTo(servers.Select(server => server.Port));

            foreach (var result in results)
            {
                if (cancel)
                {
                    await Assert.That(result.Error).IsAssignableTo<OperationCanceledException>();
                    await Assert.That(((OperationCanceledException)result.Error!).CancellationToken).IsEqualTo(cancellation.Token);
                }
                else
                {
                    await Assert.That(result.Value).IsEqualTo(1);
                }
            }

            await Assert.That(started.Count).IsEqualTo(cancel ? 8 : 10);
        }
        finally
        {
            foreach (var server in servers)
            {
                await server.DisposeAsync();
            }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Resp3SetsAndMapsProduceOwnedBinaryResults(bool sharded)
    {
        byte[] name = [255, 0, 13, 10];
        byte[] set = [.. "~2\r\n"u8, .. Bulk(name), .. Bulk([])];
        byte[] map = [.. "%2\r\n"u8, .. Bulk(name), .. Integer(2), .. Bulk([]), .. Integer(0)];
        await using var server = new FakeRespServer(set, map);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var channels = await client.Server.PubSubChannelsAsync(sharded: sharded);
        var counts = await client.Server.PubSubSubscriberCountsAsync([name, default], sharded);
        await client.DisposeAsync();
        await Assert.That(channels[0].Bytes.ToArray()).IsEquivalentTo(name);
        await Assert.That(channels[1].Bytes.IsEmpty).IsTrue();
        await Assert.That(counts[0].Channel.Bytes.ToArray()).IsEquivalentTo(name);
        await Assert.That(counts[0].Subscribers).IsEqualTo(2);
        await Assert.That(counts[1].Channel.Bytes.IsEmpty).IsTrue();
        await Assert.That(counts[1].Subscribers).IsEqualTo(0);
        await Assert.That(counts[0].Channel.Kind).IsEqualTo(sharded ? RespireSubscriptionKind.Sharded : RespireSubscriptionKind.Channel);
    }

    [Test]
    public async Task FanOutClosesConnectionsWhenReplicaMembershipChanges()
    {
        await using var firstReplica = new FakeRespServer(Integer(7));
        await using var nextReplica = new FakeRespServer(Integer(9));
        await using var seed = new FakeRespServer(3, Integer(3));
        using var logger = new DisconnectLogger();
        var replicaPort = firstReplica.Port;
        seed.SuppressReply = command =>
        {
            if (command == "CLUSTER SLOTS")
            {
                _ = seed.SendRawAsync(Slots(seed.Port));
                return true;
            }

            if (command != "CLUSTER NODES")
            {
                return false;
            }

            var topology = $"self 127.0.0.1:{seed.Port}@2 myself,master - 0 0 1 connected 0-16383\n" +
                $"replica{replicaPort} 127.0.0.1:{replicaPort}@2 slave self 0 0 1 connected\n";
            _ = seed.SendRawAsync(Bulk(Encoding.ASCII.GetBytes(topology)));
            return true;
        };
#pragma warning disable RESP010 // This membership test owns its cluster client and logger to count sockets closed between fan-out discoveries.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = true,
            Connections = 1,
            Endpoints = [new("127.0.0.1", seed.Port)],
            LoggerFactory = logger,
        });
#pragma warning restore RESP010
        var first = await client.Server.PubSubPatternCountOnAllNodesAsync();
        await Assert.That(first.Single(x => x.Endpoint.Port == firstReplica.Port).Value).IsEqualTo(7);
        await Assert.That(logger.DisconnectCount).IsEqualTo(2);
        replicaPort = nextReplica.Port;
        var next = await client.Server.PubSubPatternCountOnAllNodesAsync();
        await Assert.That(next.Single(x => x.Endpoint.Port == nextReplica.Port).Value).IsEqualTo(9);
        await Assert.That(next.Any(x => x.Endpoint.Port == firstReplica.Port)).IsFalse();
        await Assert.That(logger.DisconnectCount).IsEqualTo(4);
        await Assert.That(seed.ReceivedConnectionIds.Distinct().Count()).IsEqualTo(3);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ClientDisposalAbortsAnInFlightFanOut(bool duringHandshake)
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selects = 0;
        await using var server = new FakeRespServer(2, FakeRespServer.OkReply)
        {
            SuppressReply = command =>
            {
                if (command == "SELECT 1" && Interlocked.Increment(ref selects) == 2 && duringHandshake)
                {
                    received.TrySetResult();
                    return true;
                }

                if (duringHandshake || command != "PUBSUB NUMPAT")
                {
                    return false;
                }

                received.TrySetResult();
                return true;
            },
        };
#pragma warning disable RESP010 // This disposal test owns the client whose fan-out handshake or command reply is deliberately withheld.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            Database = 1,
            Endpoints = [new("127.0.0.1", server.Port)],
        });
#pragma warning restore RESP010
        var execution = client.Server.PubSubPatternCountOnAllNodesAsync().AsTask();
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var results = await execution.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(results.Length).IsEqualTo(1);
        await Assert.That(results[0].Endpoint.Port).IsEqualTo(server.Port);
        await Assert.That(results[0].IsSuccess).IsFalse();

        if (duringHandshake)
        {
            await Assert.That(results[0].Error).IsAssignableTo<OperationCanceledException>();
        }
        else
        {
            await Assert.That(results[0].Error).IsTypeOf<RespireConnectionException>();
        }

        await Assert.That(selects).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ChannelsAndCountsPreserveBinaryNamesWithoutKeyPrefixes(bool sharded)
    {
        byte[] name = [255, 0, 13, 10];
        await using var server = new FakeRespServer(
            Array(Bulk(name), Bulk([])), Array(Bulk(name), Integer(2), Bulk([]), Integer(0)), Integer(3));
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var view = client.WithKeyPrefix("not-a-channel-prefix:");
        RespireChannel pattern = name;
        var channels = await view.Server.PubSubChannelsAsync(pattern, sharded);
        var counts = await view.Server.PubSubSubscriberCountsAsync([pattern, default], sharded);
        await Assert.That(await view.Server.PubSubPatternCountAsync()).IsEqualTo(3);
        await client.DisposeAsync();
        await Assert.That(channels[0].Bytes.ToArray()).IsEquivalentTo(name);
        await Assert.That(channels[1].Bytes.IsEmpty).IsTrue();
        await Assert.That(channels[0].Kind).IsEqualTo(sharded ? RespireSubscriptionKind.Sharded : RespireSubscriptionKind.Channel);
        await Assert.That(counts[0].Channel.Bytes.ToArray()).IsEquivalentTo(name);
        await Assert.That(counts[0].Subscribers).IsEqualTo(2);
        await Assert.That(counts[1].Subscribers).IsEqualTo(0);
        var frames = server.ReceivedArguments;
        await Assert.That(Encoding.ASCII.GetString(frames[0][1])).IsEqualTo(sharded ? "SHARDCHANNELS" : "CHANNELS");
        await Assert.That(frames[0][2]).IsEquivalentTo(name);
        await Assert.That(Encoding.ASCII.GetString(frames[1][1])).IsEqualTo(sharded ? "SHARDNUMSUB" : "NUMSUB");
        await Assert.That(frames[1][2]).IsEquivalentTo(name);
        await Assert.That(frames[1][3]).IsEmpty();
    }

    [Test]
    public async Task EmptyArgumentsRemainValidAndStandaloneFanOutHasOneEndpoint()
    {
        await using var server = new FakeRespServer(2, Array());
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        await Assert.That(await client.Server.PubSubChannelsAsync()).IsEmpty();
        await Assert.That(await client.Server.PubSubSubscriberCountsAsync([])).IsEmpty();
        var results = await client.Server.PubSubChannelsOnAllNodesAsync(sharded: true);
        await Assert.That(results.Length).IsEqualTo(1);
        await Assert.That(results[0].Endpoint.Port).IsEqualTo(server.Port);
        await Assert.That(results[0].IsSuccess).IsTrue();
        await Assert.That(results[0].Value).IsEmpty();
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(["PUBSUB CHANNELS", "PUBSUB NUMSUB", "PUBSUB SHARDCHANNELS"]);
    }

    [Test]
    [Arguments("channels", "+OK\r\n")]
    [Arguments("channels", "*1\r\n$-1\r\n")]
    [Arguments("counts", "*1\r\n$1\r\nx\r\n")]
    [Arguments("counts", "*2\r\n$1\r\nx\r\n:-1\r\n")]
    [Arguments("patterns", ":-1\r\n")]
    public async Task MalformedRepliesFail(string operation, string reply)
    {
        await using var server = new FakeRespServer(Encoding.ASCII.GetBytes(reply));
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        await Assert.That(async () =>
        {
            if (operation == "channels")
            {
                await client.Server.PubSubChannelsAsync();
            }
            else if (operation == "counts")
            {
                await client.Server.PubSubSubscriberCountsAsync(["x"]);
            }
            else
            {
                await client.Server.PubSubPatternCountAsync();
            }
        }).Throws<RespireProtocolException>();
    }

    [Test]
    public async Task ClusterFanOutIncludesReplicaAndPreservesNodeErrors()
    {
        await using var replica = new FakeRespServer(Integer(7));
        await using var failed = new FakeRespServer("-ERR unavailable\r\n"u8.ToArray());
        await using var seed = new FakeRespServer(2, Integer(3));
        var topology = $"self 10.0.0.1:1@2 myself,master - 0 0 1 connected 0-16383\n" +
            $"replica 127.0.0.1:{replica.Port}@2 slave self 0 0 1 connected\n" +
            $"other 127.0.0.1:{failed.Port}@2 master,fail - 0 0 2 disconnected\n";
        var step = 0;
        seed.SuppressReply = command =>
        {
            if (command == "CLUSTER SLOTS")
            {
                _ = seed.SendRawAsync(Slots(seed.Port));
                return true;
            }

            if (command == "CLUSTER NODES")
            {
                Interlocked.Increment(ref step);
                _ = seed.SendRawAsync(Bulk(Encoding.ASCII.GetBytes(topology)));
                return true;
            }

            return false;
        };
#pragma warning disable RESP010 // This fan-out test owns its cluster client and distinct seed, replica and failing-node outcomes.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = true,
            Connections = 1,
            Endpoints = [new("127.0.0.1", seed.Port)],
        });
#pragma warning restore RESP010
        var results = await client.Server.PubSubPatternCountOnAllNodesAsync();
        await Assert.That(results.Length).IsEqualTo(3);
        await Assert.That(results.Single(x => x.Endpoint.Port == seed.Port).Value).IsEqualTo(3);
        await Assert.That(results.Single(x => x.Endpoint.Port == replica.Port).Value).IsEqualTo(7);
        await Assert.That(results.Single(x => x.Endpoint.Port == replica.Port).TryGetValue(out var subscribers)).IsTrue();
        await Assert.That(subscribers).IsEqualTo(7);
        var failure = results.Single(x => x.Endpoint.Port == failed.Port);
        await Assert.That(failure.Error).IsTypeOf<RespireServerException>();
        await Assert.That(failure.TryGetValue(out var missing)).IsFalse();
        await Assert.That(missing).IsEqualTo(0);
        await Assert.That(() => failure.Value).Throws<InvalidOperationException>();
        await Assert.That(replica.ReceivedCommands).IsEquivalentTo(["PUBSUB NUMPAT"]);
        await Assert.That(failed.ReceivedCommands).IsEquivalentTo(["PUBSUB NUMPAT"]);
        await Assert.That(step).IsEqualTo(1);
    }

    [Test]
    public async Task CancellationAfterDiscoveryIsAttributedToTheEndpoint()
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRespServer(2, Integer(0))
        {
            SuppressReply = command =>
            {
                if (command != "PUBSUB NUMPAT")
                {
                    return false;
                }

                received.TrySetResult();
                return true;
            },
        };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        using var cancellation = new CancellationTokenSource();
        var execution = client.Server.PubSubPatternCountOnAllNodesAsync(cancellation.Token).AsTask();
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        var results = await execution.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(results.Length).IsEqualTo(1);
        await Assert.That(results[0].Endpoint.Port).IsEqualTo(server.Port);
        await Assert.That(results[0].IsSuccess).IsFalse();
        await Assert.That(results[0].Error).IsAssignableTo<OperationCanceledException>();
        await Assert.That(((OperationCanceledException)results[0].Error!).CancellationToken).IsEqualTo(cancellation.Token);
    }

    [Test]
    public async Task CancellationBeforeDiscoveryDoesNotSend()
    {
        await using var server = new FakeRespServer();
#pragma warning disable RESP010 // This pre-cancellation test creates an unconnected client to verify discovery never sends a command.
        await using var client = RespireClient.Create($"localhost:{server.Port},protocol=2");
#pragma warning restore RESP010
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.That(async () => await client.Server.PubSubPatternCountOnAllNodesAsync(cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(server.ReceivedCommands).IsEmpty();
    }

    [Test]
    [Arguments("::1:6380\0@16380")]
    [Arguments("::1:6380\0\0@16380")]
    [Arguments("::1:6380\0")]
    [Arguments("::1:6380\0\0")]
    public async Task TopologyParsingRejectsNulTerminatedClientPorts(string address)
    {
        var source = new RespireEndpoint("mapped", 9000);
        var topology = "a :0@0 myself,master - 0 0 0 connected\n" +
            $"b {address} slave a 0 0 0 connected\n";

        await Assert.That(() => ServerCommands.ParseServerEndpoints(topology, source))
            .Throws<RespireProtocolException>();
    }

    [Test]
    public async Task TopologyParsingPreservesIpv6HostnamesAndConfiguredSelfAddress()
    {
        var source = new RespireEndpoint("mapped", 9000);
        var endpoints = ServerCommands.ParseServerEndpoints(
            "a :0@0 myself,master - 0 0 0 connected\n" +
            "b ::1:6380@16380 slave a 0 0 0 connected\n" +
            "c 10.0.0.2:6381@16381,replica.example slave a 0 0 0 connected\n" +
            "d :0@0 handshake - 0 0 0 disconnected\n", source);
        await Assert.That(endpoints).IsEquivalentTo([source, new RespireEndpoint("::1", 6380), new RespireEndpoint("replica.example", 6381)]);
        await Assert.That(() => ServerCommands.ParseServerEndpoints("a :0@0 noaddr,master - 0 0 0 disconnected", source))
            .Throws<RespireConnectionException>();
    }

    [Test]
    [Arguments("b 10.0.0.2:6380@16380 slave a 0 0 0")]
    [Arguments("b")]
    public async Task TopologyParsingRejectsIncompleteRows(string row)
    {
        await Assert.That(() => ParseWithSelf(row))
            .Throws<RespireProtocolException>()
            .WithMessage("CLUSTER NODES contains an incomplete node row.");
    }

    [Test]
    [Arguments("?:6380@16380")]
    [Arguments("?:6380@16380,")]
    [Arguments("?:6380@16380,?")]
    [Arguments("[]:6380@16380")]
    public async Task TopologyParsingRejectsNodesWithoutAUsableHost(string address)
    {
        await Assert.That(() => ParseWithSelf($"b {address} slave a 0 0 0 connected"))
            .Throws<RespireConnectionException>()
            .WithMessage("Cluster node b has no usable host; fan-out was not started.");
    }

    [Test]
    [Arguments("10.0.0.3:6380@16380")]
    [Arguments("10.0.0.2:6381@16381")]
    public async Task TopologyParsingRejectsConflictingAddressesForOneNodeId(string secondAddress)
    {
        await Assert.That(() => ParseWithSelf(
                "b 10.0.0.2:6380@16380 slave a 0 0 0 connected\n" +
                $"b {secondAddress} slave a 0 0 0 connected"))
            .Throws<RespireProtocolException>()
            .WithMessage("CLUSTER NODES contains conflicting endpoints for a node id.");
    }

    [Test]
    [Arguments("10.0.0.2:6380@16380", "10.0.0.2:6380@16380")]
    [Arguments("10.0.0.2:6380@16380,replica.example", "10.0.0.3:6380@16380,Replica.EXAMPLE")]
    public async Task TopologyParsingRejectsOneAddressForTwoNodeIds(string firstAddress, string secondAddress)
    {
        await Assert.That(() => ParseWithSelf(
                $"b {firstAddress} slave a 0 0 0 connected\n" +
                $"c {secondAddress} slave a 0 0 0 connected"))
            .Throws<RespireProtocolException>()
            .WithMessage("CLUSTER NODES associates multiple node ids with one endpoint.");
    }

    [Test]
    [Arguments("")]
    [Arguments("a 10.0.0.1:6379@16379 handshake - 0 0 0 connected\nb 10.0.0.2:6380@16380 master,handshake - 0 0 0 connected\n")]
    public async Task TopologyParsingRejectsListsWithoutUsableMembers(string topology)
    {
        await Assert.That(() => ServerCommands.ParseServerEndpoints(topology, new RespireEndpoint("mapped", 9000)))
            .Throws<RespireProtocolException>()
            .WithMessage("CLUSTER NODES returned no usable members.");
    }

    [Test]
    [Arguments("replica.example")]
    [Arguments("Replica.EXAMPLE")]
    public async Task TopologyParsingAcceptsARepeatedRowOnce(string repeatedHost)
    {
        var endpoints = ParseWithSelf(
            "b 10.0.0.2:6380@16380,replica.example slave a 0 0 0 connected\n" +
            $"b 10.0.0.2:6380@16380,{repeatedHost} slave a 0 0 0 connected");

        await Assert.That(endpoints).IsEquivalentTo([new RespireEndpoint("mapped", 9000), new RespireEndpoint("replica.example", 6380)]);
    }

    [Test]
    public async Task RejectedTopologySendsTheCommandToNoNode()
    {
        await using var replica = new FakeRespServer("+OK\r\n"u8.ToArray());
        await using var seed = new FakeRespServer(2, "+OK\r\n"u8.ToArray());
        // The first two rows are valid, so a fan-out that ignored the damaged third row would reach both servers.
        var topology = "a :0@0 myself,master - 0 0 1 connected 0-16383\n" +
            $"b 127.0.0.1:{replica.Port}@2 slave a 0 0 1 connected\n" +
            "c 127.0.0.1\n";
        seed.SuppressReply = command =>
        {
            if (command == "CLUSTER SLOTS")
            {
                _ = seed.SendRawAsync(Slots(seed.Port));
                return true;
            }

            if (command == "CLUSTER NODES")
            {
                _ = seed.SendRawAsync(Bulk(Encoding.ASCII.GetBytes(topology)));
                return true;
            }

            return false;
        };
#pragma warning disable RESP010 // This fan-out test owns its cluster client and both fake nodes to inspect every command they receive.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = true,
            AllowAdmin = true,
            Connections = 1,
            Endpoints = [new("127.0.0.1", seed.Port)],
        });
#pragma warning restore RESP010
        var allNodes = (IRespireServerAllNodesCommands)client.Server;

        await Assert.That(async () => await allNodes.SetConfigOnAllNodesAsync("maxmemory-policy", "allkeys-lru"))
            .Throws<RespireProtocolException>()
            .WithMessage("CLUSTER NODES contains an incomplete node row.");
        await Assert.That(seed.ReceivedCommands).Contains("CLUSTER NODES");
        await Assert.That(seed.ReceivedCommands.Where(command => command.StartsWith("CONFIG", StringComparison.Ordinal))).IsEmpty();
        await Assert.That(replica.ReceivedCommands).IsEmpty();
    }

    private static RespireEndpoint[] ParseWithSelf(string otherRows)
        => ServerCommands.ParseServerEndpoints(
            $"a :0@0 myself,master - 0 0 0 connected\n{otherRows}\n", new RespireEndpoint("mapped", 9000));

    private sealed class DisconnectLogger : ILoggerFactory, ILogger
    {
        internal int DisconnectCount;

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Debug && formatter(state, exception).StartsWith("Disconnected from", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref DisconnectCount);
            }
        }
    }

    private static byte[] Integer(long value) => Encoding.ASCII.GetBytes($":{value}\r\n");

    private static byte[] Bulk(byte[] value) => [.. Encoding.ASCII.GetBytes($"${value.Length}\r\n"), .. value, .. "\r\n"u8];

    private static byte[] Array(params byte[][] values) => [.. Encoding.ASCII.GetBytes($"*{values.Length}\r\n"), .. values.SelectMany(x => x)];

    private static byte[] Slots(int port) => Array(Array(Integer(0), Integer(16383), Array(Bulk("127.0.0.1"u8.ToArray()), Integer(port))));
}
