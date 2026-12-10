using Respire.Tests.Networking;
using TUnit.Core;
using Assert = Xunit.Assert;

namespace Respire.StackExchangeCompat.Tests;

public class ServerConnectionTests
{
    [Test]
    public async Task ServerHandlesReuseDnsNamesButPreserveUnixSocketPathCase()
    {
        await using var connection = RespireConnectionMultiplexer.Create(new RespireOptions
        {
            Endpoints = [new("localhost", 6379)],
        });

        var server = connection.GetServer("REDIS", 6379);
        Assert.Same(server, connection.GetServer("redis", 6379));
        Assert.NotSame(server, connection.GetServer("redis", 6380));

        var socket = connection.GetServer(new System.Net.Sockets.UnixDomainSocketEndPoint("/tmp/Redis.sock"));
        Assert.Same(socket, connection.GetServer(new System.Net.Sockets.UnixDomainSocketEndPoint("/tmp/Redis.sock")));
        Assert.NotSame(socket, connection.GetServer(new System.Net.Sockets.UnixDomainSocketEndPoint("/tmp/redis.sock")));
    }

    [Test]
    public async Task DiscoveryClosesServerClientsForNodesThatLeftTheTopology()
    {
        await using var live = new FakeRespServer(4, FakeRespServer.OkReply);
        await using var departed = new FakeRespServer(2, FakeRespServer.OkReply);
        await using var connection = RespireConnectionMultiplexer.Create(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", live.Port)],
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            CommandTimeout = TimeSpan.FromSeconds(10),
        });
        var liveHandle = connection.GetServer("127.0.0.1", live.Port);
        var departedHandle = connection.GetServer("127.0.0.1", departed.Port);
        Assert.True(departedHandle.IsConnected);
        Assert.Equal(2, connection.ServerClientCount);

        var servers = connection.GetServers();

        Assert.Same(liveHandle, Assert.Single(servers));
        Assert.Equal(1, connection.ServerClientCount);
        await departed.PeerClosed.WaitAsync(TimeSpan.FromSeconds(10));

        // Repeated discovery must not reopen or retain the departed node's client.
        connection.GetServers();
        Assert.Equal(1, connection.ServerClientCount);

        // A retained handle stays usable: it opens a new client for its node on the next call.
        Assert.True(departedHandle.IsConnected);
        Assert.Equal(2, connection.ServerClientCount);
        Assert.NotSame(departedHandle, connection.GetServer("127.0.0.1", departed.Port));

        await connection.CloseAsync();
        Assert.Throws<ObjectDisposedException>(() =>
        {
            _ = departedHandle.IsConnected;
        });
    }

    [Test]
    public async Task EvictedServerClientsCloseWithoutTheCallersSynchronizationContext()
    {
        await using var live = new FakeRespServer(4, FakeRespServer.OkReply);
        await using var departed = new FakeRespServer(2, FakeRespServer.OkReply);
        await using var connection = RespireConnectionMultiplexer.Create(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", live.Port)],
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            CommandTimeout = TimeSpan.FromSeconds(10),
        });
        Assert.True(connection.GetServer("127.0.0.1", live.Port).IsConnected);
        // Warm discovery completes standalone discovery on the calling thread.
        connection.GetServers();
        Assert.True(connection.GetServer("127.0.0.1", departed.Port).IsConnected);

        // A UI thread that blocks in Close never runs callbacks posted to its context.
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new NeverRunningSynchronizationContext());

        try
        {
            connection.GetServers();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        await departed.PeerClosed.WaitAsync(TimeSpan.FromSeconds(10));
        await connection.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task ServerConnectionProbeTimeoutReportsFalse()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply);
        await using var connection = RespireConnectionMultiplexer.Create(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", server.Port)],
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            UseTls = true,
            CommandTimeout = TimeSpan.FromSeconds(1),
            ConnectTimeout = TimeSpan.FromSeconds(10),
        });
        var handle = connection.GetServer("127.0.0.1", server.Port);
        var connected = Task.Run(() => handle.IsConnected);
        await server.ConnectionAccepted.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(await connected.WaitAsync(TimeSpan.FromSeconds(5)));

        await connection.CloseAsync();
        Assert.Throws<ObjectDisposedException>(() =>
        {
            _ = handle.IsConnected;
        });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FailedServerConnectionReportsFalseAndClosedAdapterStillThrows(bool tls)
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply);

        if (!tls)
        {
            await server.DisposeAsync();
        }

        await using var connection = RespireConnectionMultiplexer.Create(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", server.Port)],
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            UseTls = tls,
        });
        var handle = connection.GetServer("127.0.0.1", server.Port);
        var connected = Task.Run(() => handle.IsConnected);

        if (tls)
        {
            await server.ConnectionAccepted.WaitAsync(TimeSpan.FromSeconds(10));
            await server.SendRawAsync("not a TLS record\r\n"u8.ToArray());
        }

        Assert.False(await connected.WaitAsync(TimeSpan.FromSeconds(10)));

        await connection.CloseAsync();
        Assert.Throws<ObjectDisposedException>(() =>
        {
            _ = handle.IsConnected;
        });
    }

    private sealed class NeverRunningSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }
    }
}
