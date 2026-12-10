using System.Text;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class ServerAllNodesCommandTests
{
    // Every explicit node call opens its own connection, so replies are chosen by command text.
    private const int Connections = 16;

    [Test]
    public async Task StandaloneFanOutReturnsOneResultPerCallWithExactFrames()
    {
        await using var server = Server(command => command switch
        {
            "INFO server" => Bulk("# Server\r\nredis_version:7.2.0\r\n"u8.ToArray()),
            "CONFIG GET max*" => "*2\r\n$9\r\nmaxmemory\r\n$1\r\n0\r\n"u8.ToArray(),
            "CONFIG SET maxmemory 1mb" => FakeRespServer.OkReply,
            "DBSIZE" => ":7\r\n"u8.ToArray(),
            _ => null,
        });
        await using var client = await Connect(server, admin: true);
        var facet = (IRespireServerAllNodesCommands)client.WithKeyPrefix("ignored:").Server;

        var info = await facet.InfoOnAllNodesAsync("server");
        var config = await facet.ConfigOnAllNodesAsync("max*");
        var set = await facet.SetConfigOnAllNodesAsync("maxmemory", "1mb");
        var raw = await facet.ExecuteOnAllNodesAsync("DBSIZE");

        await Assert.That(info.Length).IsEqualTo(1);
        await Assert.That(info[0].Endpoint.Port).IsEqualTo(server.Port);
        await Assert.That(info[0].Value).Contains("redis_version:7.2.0");
        await Assert.That(config.Single().Value["maxmemory"]).IsEqualTo("0");
        await Assert.That(set.Single().Value).IsTrue();
        await Assert.That(raw.Single().Value.AsInteger()).IsEqualTo(7);
        string[] expected = ["INFO server", "CONFIG GET max*", "CONFIG SET maxmemory 1mb", "DBSIZE"];
        await Assert.That(ApplicationCommands(server)).IsEquivalentTo(expected);
    }

    [Test]
    public async Task SetConfigRequiresAdminButRawCommandsDoNotAndInvalidCommandsFailBeforeIo()
    {
        await using var server = Server(command => command switch
        {
            "CONFIG GET maxmemory" => "*2\r\n$9\r\nmaxmemory\r\n$1\r\n0\r\n"u8.ToArray(),
            "ECHO ok" => Bulk("ok"u8.ToArray()),
            "CLIENT LIST" or "SCRIPT EXISTS abc" => "+OK\r\n"u8.ToArray(),
            _ => null,
        });
        await using var client = await Connect(server, admin: false);
        var node = client.Server.OnNode(new RespireEndpoint("127.0.0.1", server.Port));

        await Assert.That(async () => await ((IRespireServerAllNodesCommands)client.Server).SetConfigOnAllNodesAsync("maxmemory", "1mb")).ThrowsExactly<NotSupportedException>();
        await Assert.That(async () => await ((IRespireServerAllNodesCommands)client.Server).ExecuteOnAllNodesAsync("WATCH", ["key"])).ThrowsExactly<NotSupportedException>();
        await Assert.That(async () => await ((IRespireServerAllNodesCommands)client.Server).ExecuteOnAllNodesAsync(" subscribe ", ["channel"])).ThrowsExactly<NotSupportedException>();
        await Assert.That(async () => await node.ExecuteAsync("MULTI")).ThrowsExactly<NotSupportedException>();
        await Assert.That(async () => await ((IRespireServerAllNodesCommands)client.Server).ExecuteOnAllNodesAsync("WATCH key")).ThrowsExactly<NotSupportedException>();
        await Assert.That(async () => await node.ExecuteAsync("watch  key")).ThrowsExactly<NotSupportedException>();
        await Assert.That(async () => await ((IRespireServerAllNodesCommands)client.Server).ExecuteOnAllNodesAsync("CLIENT REPLY OFF")).ThrowsExactly<NotSupportedException>();
        await Assert.That(async () => await node.ExecuteAsync("client", ["reply", "off"])).ThrowsExactly<NotSupportedException>();
        await Assert.That(async () => await node.ExecuteAsync("SCRIPT DEBUG YES")).ThrowsExactly<NotSupportedException>();
        await Assert.That(async () => await node.ExecuteAsync("blpop", ["jobs", 0])).ThrowsExactly<NotSupportedException>();
        await Assert.That(async () => await ((IRespireServerAllNodesCommands)client.Server).ExecuteOnAllNodesAsync("XREAD BLOCK 0 STREAMS s $")).ThrowsExactly<NotSupportedException>();
        await Assert.That(async () => await ((IRespireServerAllNodesCommands)client.Server).ExecuteOnAllNodesAsync("XREAD", ["block", 0, "STREAMS", "s", "$"])).ThrowsExactly<NotSupportedException>();
        await Assert.That(async () => await ((IRespireServerAllNodesCommands)client.Server).ExecuteOnAllNodesAsync(default)).Throws<ArgumentException>();
        await Assert.That(async () => await node.ExecuteAsync("ECHO", [RespireValue.Null])).Throws<ArgumentException>();
        await Assert.That(async () => await ((IRespireServerAllNodesCommands)client.Server).ConfigOnAllNodesAsync(null!)).Throws<ArgumentNullException>();
        await Assert.That(ApplicationCommands(server)).IsEmpty();

        var reply = await node.ExecuteAsync("CONFIG GET", ["maxmemory"]);
        var echoes = await ((IRespireServerAllNodesCommands)client.Server).ExecuteOnAllNodesAsync("ECHO", ["ok"]);
        var clientList = await node.ExecuteAsync("CLIENT", ["LIST"]);
        var xread = await node.ExecuteAsync("XREAD COUNT 1", ["STREAMS", "s", "0"]);
        var scriptExists = await ((IRespireServerAllNodesCommands)client.Server).ExecuteOnAllNodesAsync("SCRIPT EXISTS", ["abc"]);

        await Assert.That(clientList.AsString()).IsEqualTo("OK");
        await Assert.That(xread.AsString()).IsEqualTo("OK");
        await Assert.That(scriptExists.Single().Value.AsString()).IsEqualTo("OK");
        await Assert.That(reply.Count).IsEqualTo(2);
        await Assert.That(reply[1].AsString()).IsEqualTo("0");
        await Assert.That(echoes.Single().Value.AsString()).IsEqualTo("ok");
    }

    [Test]
    public async Task ArgumentsAreSentUnprefixedAndServerErrorsAreAttributed()
    {
        byte[] argument = [255, 0];
        await using var server = Server(command => command.StartsWith("CONFIG NOPE", StringComparison.Ordinal)
            ? "-ERR unknown subcommand\r\n"u8.ToArray()
            : command.StartsWith("ECHO", StringComparison.Ordinal) ? Bulk(argument) : null);
        await using var client = await Connect(server, admin: false);
        var facet = client.WithKeyPrefix("ignored:").Server;
        var node = facet.OnNode(new RespireEndpoint("127.0.0.1", server.Port));

        var error = await Assert.That(async () => await node.ExecuteAsync("CONFIG NOPE", [argument])).ThrowsExactly<RespireServerException>();
        var results = await ((IRespireServerAllNodesCommands)facet).ExecuteOnAllNodesAsync("CONFIG NOPE", [argument]);
        var echo = await node.ExecuteAsync("ECHO", [argument]);

        await Assert.That(error!.Message).Contains("unknown subcommand");
        await Assert.That(results.Single().IsSuccess).IsFalse();
        await Assert.That(results.Single().Error).IsTypeOf<RespireServerException>();
        await Assert.That(echo.AsBytes()).IsEquivalentTo(argument);
        var frames = server.ReceivedArguments.Where(frame => Encoding.ASCII.GetString(frame[0]) is "CONFIG" or "ECHO").ToArray();
        await Assert.That(frames.Length).IsEqualTo(3);
        await Assert.That(Encoding.ASCII.GetString(frames[0][1])).IsEqualTo("NOPE");
        await Assert.That(frames[0][2]).IsEquivalentTo(argument);
        await Assert.That(frames[1][2]).IsEquivalentTo(argument);
        await Assert.That(frames[2][1]).IsEquivalentTo(argument);
    }

    [Test]
    public async Task ClusterFanOutReachesEveryDiscoveredNode()
    {
        await using var replica = Server(command => command == "ECHO x" ? Bulk("replica"u8.ToArray()) : null);
        await using var seed = Server(command => command == "ECHO x" ? Bulk("seed"u8.ToArray()) : null);
        seed.ReplyOverride = (_, command) => command switch
        {
            "CLUSTER SLOTS" => Slots(seed.Port),
            "CLUSTER NODES" => Bulk(Encoding.ASCII.GetBytes(
                $"self 127.0.0.1:{seed.Port}@2 myself,master - 0 0 1 connected 0-16383\n" +
                $"replica 127.0.0.1:{replica.Port}@2 slave self 0 0 1 connected\n")),
            "ECHO x" => Bulk("seed"u8.ToArray()),
            _ => null,
        };
#pragma warning disable RESP010 // This fan-out test owns the cluster client whose discovery is scripted.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = true,
            AllowAdmin = true,
            Connections = 1,
            Endpoints = [new("127.0.0.1", seed.Port)],
        });
#pragma warning restore RESP010

        var set = await ((IRespireServerAllNodesCommands)client.Server).SetConfigOnAllNodesAsync("maxmemory-policy", "allkeys-lru").AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        var echoes = await ((IRespireServerAllNodesCommands)client.Server).ExecuteOnAllNodesAsync("ECHO", ["x"]).AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(set.Length).IsEqualTo(2);
        await Assert.That(set.All(result => result.Value)).IsTrue();
        await Assert.That(echoes.Single(result => result.Endpoint.Port == seed.Port).Value.AsString()).IsEqualTo("seed");
        await Assert.That(echoes.Single(result => result.Endpoint.Port == replica.Port).Value.AsString()).IsEqualTo("replica");

        foreach (var node in new[] { seed, replica })
        {
            await Assert.That(node.ReceivedCommands).Contains("CONFIG SET maxmemory-policy allkeys-lru");
            await Assert.That(node.ReceivedCommands).Contains("ECHO x");
        }
    }

    [Test]
    public async Task RawNodeCommandsUseDeclaredCachePolicyAndNormalizedSpelling()
    {
        // Client-side caching negotiates RESP3, so the fake server confirms HELLO 3.
        await using var server = Server(command => command.StartsWith("HELLO ", StringComparison.Ordinal)
            ? "%1\r\n$5\r\nproto\r\n:3\r\n"u8.ToArray() : null);
#pragma warning disable RESP010 // This test owns its cached client to observe raw node command fences.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", server.Port)],
            Connections = 1,
            ClientSideCache = new(),
        });
#pragma warning restore RESP010
        var cache = client.Core.ClientCache!;
        var node = client.Server.OnNode(new RespireEndpoint("127.0.0.1", server.Port));
        var readOnly = RespireCommand.Create("MYMODULE.GET", RespireCacheMutation.ReadOnly);
        Insert();

        await node.ExecuteAsync(" get ", ["key"]);
        await node.ExecuteAsync(readOnly, ["key"]);
        await ((IRespireServerAllNodesCommands)client.Server).ExecuteOnAllNodesAsync(" GET  ", ["key"]);
        await ((IRespireServerAllNodesCommands)client.Server).ExecuteOnAllNodesAsync(readOnly, ["key"]);

        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(server.ReceivedCommands).Contains("GET key");

        await ((IRespireServerAllNodesCommands)client.Server).ExecuteOnAllNodesAsync("MYMODULE.SET", ["key"]);
        await Assert.That(cache.Count).IsEqualTo(0);
        Insert();
        await node.ExecuteAsync("MYMODULE.SET", ["key"]);
        await Assert.That(cache.Count).IsEqualTo(0);

        void Insert()
        {
            RespireKey key = "cached";
            var token = cache.BeginRead(in key);
            var reply = RespValue.BulkString("stale");
            cache.CompleteRead(in token, in reply, allowInsert: true);
        }
    }

    [Test]
    public async Task InlineArgumentsReachTheWireButNotCommandHooks()
    {
        await using var server = Server(command => command.StartsWith("CONFIG SET", StringComparison.OrdinalIgnoreCase) ? FakeRespServer.OkReply : null);
        var hook = new RecordingHook();
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = [new("127.0.0.1", server.Port)],
            Connections = 1,
            CommandHook = hook,
        });
        var node = client.Server.OnNode(new RespireEndpoint("127.0.0.1", server.Port));

        await node.ExecuteAsync("config  set requirepass secret");
        await ((IRespireServerAllNodesCommands)client.Server).ExecuteOnAllNodesAsync("CONFIG SET requirepass secret");

        string[] expected = ["CONFIG SET", "CONFIG SET"];
        await Assert.That(hook.Commands).IsEquivalentTo(expected);
        await Assert.That(server.ReceivedCommands.Count(command => string.Equals(command, "CONFIG SET requirepass secret", StringComparison.OrdinalIgnoreCase))).IsEqualTo(2);
    }

    private static FakeRespServer Server(Func<string, byte[]?> reply)
        => new(Connections, FakeRespServer.OkReply) { ReplyOverride = (_, command) => reply(command) };

    private static IEnumerable<string> ApplicationCommands(FakeRespServer server)
        => server.ReceivedCommands.Where(command => !command.StartsWith("CLIENT", StringComparison.Ordinal));

    private static ValueTask<RespireClient> Connect(FakeRespServer server, bool admin)
        => RespireClient.ConnectAsync(new RespireOptions { Protocol = RespireProtocol.Resp2, Endpoints = [new("127.0.0.1", server.Port)], Connections = 1, AllowAdmin = admin });

    private static byte[] Bulk(byte[] value) => [.. Encoding.ASCII.GetBytes($"${value.Length}\r\n"), .. value, 13, 10];

    private sealed class RecordingHook : RespireCommandHook
    {
        internal readonly List<string> Commands = [];

        public override object? OnExecuting(RespireCommandContext context)
        {
            lock (Commands)
            {
                Commands.Add(context.Command);
            }

            return null;
        }

        public override void OnCompleted(RespireCommandContext context, object? state, RespireCommandOutcome outcome, Exception? error)
        {
        }
    }

    private static byte[] Slots(int port) => Encoding.ASCII.GetBytes($"*1\r\n*3\r\n:0\r\n:16383\r\n*3\r\n$9\r\n127.0.0.1\r\n:{port}\r\n$4\r\nself\r\n");
}
