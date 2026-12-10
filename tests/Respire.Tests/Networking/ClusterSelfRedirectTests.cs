using System.Text;
using Respire.Internal;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

/// <summary>
/// Some proxies and load balancers answer MOVED or ASK with their own address, and may then close
/// the socket. The client must resend on a new socket instead of the one that redirected.
/// </summary>
public class ClusterSelfRedirectTests
{
    [Test]
    [Arguments("MOVED", false)]
    [Arguments("MOVED", true)]
    [Arguments("ASK", false)]
    [Arguments("ASK", true)]
    public async Task SelfRedirect_ResendsOnNewSocket(string code, bool closeAfterRedirect)
    {
        const string key = "{self-redirect}:key";
        var slot = ClusterHash.GetSlot(key);
        var value = "$5\r\nvalue\r\n"u8.ToArray();
        var redirectingConnection = -1;
        await using var server = new FakeRespServer(4, FakeRespServer.OkReply);
        var topology = Encoding.ASCII.GetBytes(
            $"*1\r\n*3\r\n:0\r\n:16383\r\n*2\r\n$9\r\n127.0.0.1\r\n:{server.Port}\r\n");
        var redirect = Encoding.ASCII.GetBytes($"-{code} {slot} 127.0.0.1:{server.Port}\r\n");
        server.ReplyOverride = (connectionId, command) =>
        {
            if (command == "CLUSTER SLOTS")
            {
                return topology;
            }

            if (!command.StartsWith("GET ", StringComparison.Ordinal))
            {
                return null;
            }

            var first = Interlocked.CompareExchange(ref redirectingConnection, connectionId, -1);

            if (first != -1 && first != connectionId)
            {
                return value;
            }

            if (closeAfterRedirect)
            {
                _ = CloseAfterReplyAsync(server, connectionId);
            }

            return redirect;
        };
#pragma warning disable RESP010 // Test-owned client pins one socket per node, so the redirect must replace it.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = true,
            Connections = 1,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
        });
#pragma warning restore RESP010

        var result = await client.Strings.GetStringAsync(key).AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(result).IsEqualTo("value");
        var gets = GetConnectionIds(server);
        await Assert.That(gets.Count(id => id == Volatile.Read(ref redirectingConnection))).IsEqualTo(1);
        await Assert.That(gets[^1]).IsNotEqualTo(Volatile.Read(ref redirectingConnection));
    }

    [Test]
    public async Task SelfRedirect_FailFastWithoutReplacement_FailsWithinCommandTimeout()
    {
        const string key = "{self-redirect}:key";
        var slot = ClusterHash.GetSlot(key);
        // The server accepts only the sockets the client opens before the redirect. The
        // replacement socket never completes its handshake.
        await using var server = new FakeRespServer(1, FakeRespServer.OkReply);
        var topology = Encoding.ASCII.GetBytes(
            $"*1\r\n*3\r\n:0\r\n:16383\r\n*2\r\n$9\r\n127.0.0.1\r\n:{server.Port}\r\n");
        var redirect = Encoding.ASCII.GetBytes($"-MOVED {slot} 127.0.0.1:{server.Port}\r\n");
        server.ReplyOverride = (connectionId, command) =>
        {
            if (command == "CLUSTER SLOTS")
            {
                return topology;
            }

            if (!command.StartsWith("GET ", StringComparison.Ordinal))
            {
                return null;
            }

            _ = CloseAfterReplyAsync(server, connectionId);
            return redirect;
        };
#pragma warning disable RESP010 // Test-owned client pins one socket per node, so the redirect must replace it.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = true,
            Connections = 1,
            BacklogPolicy = RespireBacklogPolicy.FailFast,
            CommandTimeout = TimeSpan.FromMilliseconds(500),
            ConnectTimeout = TimeSpan.FromMilliseconds(200),
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
        });
#pragma warning restore RESP010

        var get = client.Strings.GetStringAsync(key).AsTask();
        var completed = await Task.WhenAny(get, Task.Delay(TimeSpan.FromSeconds(10)));

        await Assert.That(completed).IsSameReferenceAs(get);
        await Assert.That(async () => await get).Throws<RespireConnectionException>();
    }

    [Test]
    public async Task EvictedIdleSocketIsNotReused()
    {
        await using var server = new FakeRespServer(2, FakeRespServer.PongReply);
        await using var pool = new DedicatedConnectionPool("127.0.0.1", server.Port,
            new() { Protocol = RespireProtocol.Resp2 }, null);
        var connection = await pool.RentAsync(default);
        pool.Return(connection);

        pool.Evict(connection);
        var next = await pool.RentAsync(default);

        await Assert.That(ReferenceEquals(connection, next)).IsFalse();
        await WaitUntilAsync(() => !connection.IsConnected);
        pool.Return(next);
    }

    [Test]
    public async Task EvictedRentedSocketClosesOnReturn()
    {
        await using var server = new FakeRespServer(2, FakeRespServer.PongReply);
        await using var pool = new DedicatedConnectionPool("127.0.0.1", server.Port,
            new() { Protocol = RespireProtocol.Resp2 }, null);
        var connection = await pool.RentAsync(default);

        pool.Evict(connection);
        await Assert.That(connection.IsConnected).IsTrue();
        pool.Return(connection);
        var next = await pool.RentAsync(default);

        await Assert.That(ReferenceEquals(connection, next)).IsFalse();
        await WaitUntilAsync(() => !connection.IsConnected);
        pool.Return(next);
    }

    private static async Task CloseAfterReplyAsync(FakeRespServer server, int connectionId)
    {
        await Task.Delay(20);
        server.CloseConnection(connectionId);
    }

    private static int[] GetConnectionIds(FakeRespServer server)
    {
        var commands = server.ReceivedCommands;
        var connections = server.ReceivedConnectionIds;
        var ids = new List<int>();

        for (var index = 0; index < commands.Count && index < connections.Count; index++)
        {
            if (commands[index].StartsWith("GET ", StringComparison.Ordinal))
            {
                ids.Add(connections[index]);
            }
        }

        return [.. ids];
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);

        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition was not met.");
            }

            await Task.Delay(10);
        }
    }
}
