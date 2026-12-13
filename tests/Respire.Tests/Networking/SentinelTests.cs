using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using Respire.Networking;
using Respire.Internal;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class SentinelTests
{
    [Test]
    public async Task MonitorEpochIsCapturedBeforeConnectionClosedCompletes()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply);
        var oldEpoch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        oldEpoch.SetResult(); // A healthy-period publication must not grant a later reconnect budget.
        var currentEpoch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? capturedEpoch = null;
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port, new()
        {
            Protocol = RespireProtocol.Resp2,
            UnexpectedConnectionClosed = _ =>
            {
                capturedEpoch = currentEpoch.Task;
                captured.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            },
        });

        try
        {
            // RESP2 has no handshake commands. Wait until the fake server has accepted the socket.
            var ping = new Respire.Commands.RawCommand("*1\r\n$4\r\nPING\r\n"u8.ToArray());

            using (await connection.SendAsync(in ping))
            {
            }

            server.CloseConnections();
            await captured.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(connection.Closed.IsCompleted).IsFalse();
            await Assert.That(capturedEpoch!.IsCompleted).IsFalse();
            var publication = currentEpoch;
            currentEpoch = new(TaskCreationOptions.RunContinuationsAsynchronously);
            publication.TrySetResult();
            release.TrySetResult();
            await connection.Closed.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(capturedEpoch.IsCompleted).IsTrue();
            await Assert.That(currentEpoch.Task.IsCompleted).IsFalse();
        }
        finally { release.TrySetResult(); }
    }

    private static readonly byte[] PrimaryRole = "*3\r\n$6\r\nmaster\r\n:0\r\n*0\r\n"u8.ToArray();

    [Test]
    public async Task SentinelMonitorOptionsUseSentinelStaticCredentialsAndTransport()
    {
        var dataTls = new SslClientAuthenticationOptions { TargetHost = "redis.example" };
        var sentinelTls = new SslClientAuthenticationOptions { TargetHost = "sentinel.example" };
        var endpoint = new RespireEndpoint("sentinel.example", 26379);
        var reconnectEpisodes = 0;
        var options = SentinelMonitoring.CreateOptions(new RespireOptions
        {
            Endpoints = [new("redis.example", 6379)],
            Username = "data-user",
            Password = "data-password",
            UseTls = true,
            TlsOptions = dataTls,
            SentinelUsername = "sentinel-user",
            SentinelPassword = "sentinel-password",
            SentinelUseTls = false,
            SentinelTlsOptions = sentinelTls,
            SentinelPrimaryName = "mymaster",
        }, endpoint, () => reconnectEpisodes++);

        await Assert.That(options.Endpoints).IsEquivalentTo([endpoint]);
        await Assert.That(options.Username).IsEqualTo("sentinel-user");
        await Assert.That(options.Password).IsEqualTo("sentinel-password");
        await Assert.That(options.UseTls).IsFalse();
        await Assert.That(options.TlsOptions).IsSameReferenceAs(sentinelTls);
        await Assert.That(options.Protocol).IsEqualTo(RespireProtocol.Resp2);
        await Assert.That(options.SentinelPrimaryName).IsNull();
        await Assert.That(options.ReconnectTelemetryScope).IsEqualTo("sentinel-monitor");
        options.ReconnectEpisodeStarted?.Invoke();
        await Assert.That(reconnectEpisodes).IsEqualTo(1);
    }

    [Test]
    public async Task SentinelMonitorOptionsPreserveTransportAndExcludeDataRouting()
    {
        var source = new RespireOptions
        {
            ConnectTimeout = TimeSpan.FromSeconds(11),
            CommandTimeout = TimeSpan.FromSeconds(12),
            ConnectionIdleReadTimeout = TimeSpan.FromSeconds(13),
            ReconnectPolicy = new() { MaxAttempts = 7 },
            CredentialRefreshBeforeExpiry = TimeSpan.FromSeconds(14),
            CredentialRefreshRetryDelay = TimeSpan.FromSeconds(15),
            TcpKeepAliveTime = TimeSpan.FromSeconds(16),
            TcpKeepAliveInterval = TimeSpan.FromSeconds(17),
            TcpKeepAliveRetryCount = 18,
            SubscriptionBufferSize = 19,
            SubscriptionOverflow = RespireSubscriptionOverflow.DropNewest,
            SubscriptionPingInterval = TimeSpan.FromSeconds(23),
            ReceiveBufferSize = 20_000,
            WriteBufferSize = 21_000,
            MaxInflightCommands = 22,
            LoggerFactory = Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            // These are data-client settings, never subscription-monitor settings.
            Database = 3,
            ClientName = "data-client",
            Connections = 4,
            UseCluster = true,
            ReadFrom = RespireReadFrom.Replica,
            ReplicaEndpoints = [new("replica", 6380)],
            SentinelPrimaryName = "service",
            ThreadPoolMonitoring = true,
        };
        var monitor = SentinelMonitoring.CreateOptions(source, new("sentinel", 26379));
        string[] transport =
        [
            nameof(RespireOptions.ConnectTimeout), nameof(RespireOptions.CommandTimeout),
            nameof(RespireOptions.ConnectionIdleReadTimeout), nameof(RespireOptions.ReconnectPolicy),
            nameof(RespireOptions.CredentialRefreshBeforeExpiry), nameof(RespireOptions.CredentialRefreshRetryDelay),
            nameof(RespireOptions.TcpKeepAliveTime), nameof(RespireOptions.TcpKeepAliveInterval),
            nameof(RespireOptions.TcpKeepAliveRetryCount), nameof(RespireOptions.SubscriptionBufferSize),
            nameof(RespireOptions.SubscriptionOverflow), nameof(RespireOptions.SubscriptionPingInterval),
            nameof(RespireOptions.ReceiveBufferSize),
            nameof(RespireOptions.WriteBufferSize), nameof(RespireOptions.MaxInflightCommands),
            nameof(RespireOptions.LoggerFactory),
        ];

        foreach (var name in transport)
        {
            var property = typeof(RespireOptions).GetProperty(name)!;
            await Assert.That(property.GetValue(monitor)).IsEqualTo(property.GetValue(source));
        }

        await Assert.That(monitor.Database).IsEqualTo(0);
        await Assert.That(monitor.ClientName).IsNull();
        await Assert.That(monitor.Connections).IsEqualTo(1);
        await Assert.That(monitor.UseCluster).IsFalse();
        await Assert.That(monitor.ReadFrom).IsEqualTo(RespireReadFrom.Primary);
        await Assert.That(monitor.ReplicaEndpoints.Count).IsEqualTo(0);
        await Assert.That(monitor.SentinelPrimaryName).IsNull();
        await Assert.That(monitor.ThreadPoolMonitoring).IsFalse();
        await Assert.That(monitor.MaintenanceNotifications).IsEqualTo(RespireMaintenanceNotificationMode.Disabled);
    }

    // Each row: which credential sources are configured, and the expected monitor credentials and protocol.
    [Test]
    [Arguments("none", null, null, false, RespireProtocol.Resp2)]
    [Arguments("data-static", "data-user", "data-password", false, RespireProtocol.Resp2)]
    [Arguments("data-provider", null, null, true, RespireProtocol.Resp3)]
    [Arguments("sentinel-static", "sentinel-user", "sentinel-password", false, RespireProtocol.Resp2)]
    [Arguments("sentinel-static+data-provider", "sentinel-user", "sentinel-password", false, RespireProtocol.Resp2)]
    [Arguments("sentinel-username-only+data-provider", "sentinel-user", null, false, RespireProtocol.Resp2)]
    [Arguments("sentinel-provider", null, null, true, RespireProtocol.Resp3)]
    [Arguments("empty-password", null, null, false, RespireProtocol.Resp2)]
    [Arguments("empty-password+sentinel-provider", null, null, false, RespireProtocol.Resp2)]
    [Arguments("empty-password+data-provider", null, null, false, RespireProtocol.Resp2)]
    public async Task SentinelMonitorOptionsCredentialMatrix(string scenario, string? username, string? password,
        bool hasProvider, RespireProtocol protocol)
    {
        var dataProvider = new FixedCredentials("data-user", "data-password");
        var sentinelProvider = new FixedCredentials("sentinel-user", "sentinel-password");
        var options = new RespireOptions { Endpoints = [new("redis.example", 6379)], SentinelPrimaryName = "mymaster" };

        foreach (var part in scenario.Split('+'))
        {
            options = part switch
            {
                "none" => options,
                "data-static" => options with { Username = "data-user", Password = "data-password" },
                "data-provider" => options with { CredentialProvider = dataProvider },
                "sentinel-static" => options with { SentinelUsername = "sentinel-user", SentinelPassword = "sentinel-password" },
                "sentinel-username-only" => options with { SentinelUsername = "sentinel-user" },
                "sentinel-provider" => options with { SentinelCredentialProvider = sentinelProvider },
                "empty-password" => options with { SentinelPassword = "" },
                _ => throw new ArgumentOutOfRangeException(nameof(scenario), part, null),
            };
        }

        var monitor = SentinelMonitoring.CreateOptions(options, new RespireEndpoint("sentinel.example", 26379));

        await Assert.That(monitor.Username).IsEqualTo(username);
        await Assert.That(monitor.Password).IsEqualTo(password);
        await Assert.That(monitor.CredentialProvider is not null).IsEqualTo(hasProvider);

        if (hasProvider)
        {
            await Assert.That(monitor.CredentialProvider).IsSameReferenceAs(
                options.SentinelCredentialProvider is not null ? sentinelProvider : dataProvider);
        }

        await Assert.That(monitor.Protocol).IsEqualTo(protocol);
        await Assert.That(monitor.SentinelUsername).IsNull();
        await Assert.That(monitor.SentinelPassword).IsNull();
        await Assert.That(monitor.SentinelCredentialProvider).IsNull();
    }

    [Test]
    public async Task SentinelMonitorOptionsUseSentinelProviderWithResp3()
    {
        var dataCredentials = new FixedCredentials("data-user", "data-password");
        var sentinelCredentials = new FixedCredentials("sentinel-user", "sentinel-password");
        var endpoint = new RespireEndpoint("sentinel.example", 26379);
        var options = SentinelMonitoring.CreateOptions(new RespireOptions
        {
            Endpoints = [new("redis.example", 6379)],
            CredentialProvider = dataCredentials,
            SentinelCredentialProvider = sentinelCredentials,
            SentinelUseTls = true,
            SentinelPrimaryName = "mymaster",
        }, endpoint);

        await Assert.That(options.CredentialProvider).IsSameReferenceAs(sentinelCredentials);
        await Assert.That(options.Protocol).IsEqualTo(RespireProtocol.Resp3);
        await Assert.That(options.UseTls).IsTrue();
    }

    [Test]
    [Arguments("*1\r\n$5\r\nslave\r\n")]
    [Arguments("*2\r\n$8\r\nsentinel\r\n*0\r\n")]
    [Arguments("+master\r\n")]
    [Arguments("*1\r\n$6\r\nmaster\r\n")]
    [Arguments("-LOADING Redis is loading the dataset in memory\r\n")]
    public async Task ConnectAsync_RejectsStaleOrInvalidPrimaryAndTriesDiscoveredPeer(string invalidRole)
    {
        await using var stale = new FakeRespServer(Encoding.ASCII.GetBytes(invalidRole));
        await using var primary = new FakeRespServer(PrimaryRole, FakeRespServer.PongReply);
        await using var peer = new FakeRespServer(PrimaryReply(primary.Port));
        await using var seed = new FakeRespServer(PrimaryReply(stale.Port), PeersReply(peer.Port));
        var opened = new System.Collections.Concurrent.ConcurrentQueue<int>();
#pragma warning disable RESP010 // Each scenario owns its Sentinel discovery state and disposes the client with its fake topology.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = [new("127.0.0.1", seed.Port)],
            SentinelPrimaryName = "mymaster",
            ConnectTimeout = TimeSpan.FromSeconds(5),
            ConnectionFactory = async (endpoint, token) =>
            {
                opened.Enqueue(endpoint.Port);
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);

                try
                {
                    await socket.ConnectAsync(endpoint.Host, endpoint.Port, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            },
        });
#pragma warning restore RESP010
        await client.PingAsync();
        await stale.PeerClosed.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(stale.ReceivedCommands).IsEquivalentTo(["ROLE"]);
        await Assert.That(primary.ReceivedCommands).IsEquivalentTo(["ROLE", "PING"]);
        await Assert.That(seed.ReceivedCommands).IsEquivalentTo(
            ["SENTINEL GET-MASTER-ADDR-BY-NAME mymaster", "SENTINEL SENTINELS mymaster", "SENTINEL MASTER mymaster"]);
        // A newly learned peer is tried, but is not recursively expanded in this attempt.
        await Assert.That(peer.ReceivedCommands).IsEquivalentTo(["SENTINEL GET-MASTER-ADDR-BY-NAME mymaster", "SENTINEL MASTER mymaster"]);
        await Assert.That(opened.Contains(seed.Port) && opened.Contains(peer.Port)
            && opened.Contains(stale.Port) && opened.Contains(primary.Port)).IsTrue();
    }

    [Test]
    public async Task ConnectAsync_PeerDiscoveryAclFailureDoesNotRejectValidatedPrimary()
    {
        await using var primary = new FakeRespServer(PrimaryRole, FakeRespServer.PongReply);
        await using var seed = new FakeRespServer(PrimaryReply(primary.Port), "-NOPERM SENTINELS is denied\r\n"u8.ToArray());
#pragma warning disable RESP010 // Each scenario owns its Sentinel discovery state and disposes the client with its fake topology.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = [new("127.0.0.1", seed.Port)],
            SentinelPrimaryName = "mymaster",
        });
#pragma warning restore RESP010
        await client.PingAsync();
        await Assert.That(primary.ReceivedCommands).IsEquivalentTo(["ROLE", "PING"]);
    }

    [Test]
    [Arguments("timeout", false)]
    [Arguments("disconnect", false)]
    [Arguments("protocol", false)]
    [Arguments("timeout", true)]
    [Arguments("disconnect", true)]
    [Arguments("protocol", true)]
    public async Task ConnectAsync_OptionalPeerFailurePreservesTheCompletedPrimaryReply(string failure, bool throwingLogger)
    {
        var logger = new OptionalDiscoveryLogger();
        await using var primary = new FakeRespServer(PrimaryRole, FakeRespServer.PongReply);
        await using var sentinel = new FakeRespServer(PrimaryReply(primary.Port), "?invalid RESP\r\n"u8.ToArray())
        {
            CloseConnectionAfterCommand = failure == "disconnect" ? 2 : null,
            SuppressReply = command => failure == "timeout" && command == "SENTINEL SENTINELS mymaster",
        };
#pragma warning disable RESP010 // Each scenario owns its Sentinel discovery state and disposes the client with its fake topology.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = [new("127.0.0.1", sentinel.Port)],
            SentinelPrimaryName = "mymaster",
            CommandTimeout = null,
            ConnectTimeout = TimeSpan.FromSeconds(2),
            LoggerFactory = throwingLogger ? logger : null,
        }).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
#pragma warning restore RESP010
        await client.PingAsync();
        await Assert.That(primary.ReceivedCommands).IsEquivalentTo(["ROLE", "PING"]);
        await Assert.That(logger.Failures > 0).IsEqualTo(throwingLogger);
    }

    [Test]
    [Arguments("timeout")]
    [Arguments("disconnect")]
    [Arguments("protocol")]
    public async Task ConnectAsync_OptionalMetadataLoggerFailurePreservesTheCompletedPrimaryReply(string failure)
    {
        var logger = new OptionalDiscoveryLogger();
        await using var primary = new FakeRespServer(PrimaryRole, FakeRespServer.PongReply);
        await using var sentinel = new FakeRespServer(PrimaryReply(primary.Port), "*0\r\n"u8.ToArray(), "?invalid RESP\r\n"u8.ToArray())
        {
            CloseConnectionAfterCommand = failure == "disconnect" ? 3 : null,
            SuppressReply = command => failure == "timeout" && command == "SENTINEL MASTER mymaster",
        };
#pragma warning disable RESP010 // Each scenario owns its Sentinel discovery state and disposes the client with its fake topology.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = [new("127.0.0.1", sentinel.Port)],
            SentinelPrimaryName = "mymaster",
            CommandTimeout = null,
            ConnectTimeout = TimeSpan.FromSeconds(2),
            LoggerFactory = logger,
        }).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
#pragma warning restore RESP010
        await client.PingAsync();
        await Assert.That(primary.ReceivedCommands).IsEquivalentTo(["ROLE", "PING"]);
        await Assert.That(logger.Failures).IsGreaterThan(0);
    }

    internal sealed class OptionalDiscoveryLogger : Microsoft.Extensions.Logging.ILoggerFactory, Microsoft.Extensions.Logging.ILogger
    {
        private int _failures;

        internal int Failures => Volatile.Read(ref _failures);

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!formatter(state, exception).StartsWith("Optional Sentinel ", StringComparison.Ordinal))
            {
                return;
            }

            Interlocked.Increment(ref _failures);
            throw new InvalidOperationException("Optional discovery logger failed");
        }
    }

    [Test]
    public async Task ConnectAsync_CallerCancellationDuringOptionalPeersIsNotSuppressed()
    {
        var peersRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var primary = new FakeRespServer(PrimaryRole);
        await using var sentinel = new FakeRespServer(PrimaryReply(primary.Port))
        {
            SuppressReply = command =>
            {
                if (command != "SENTINEL SENTINELS mymaster")
                {
                    return false;
                }

                peersRequested.TrySetResult();
                return true;
            },
        };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = [new("127.0.0.1", sentinel.Port)],
            SentinelPrimaryName = "mymaster",
            CommandTimeout = null,
            ConnectTimeout = TimeSpan.FromSeconds(10),
        }, cancellation.Token).AsTask();
        await peersRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        var error = await Assert.That(async () => await pending).Throws<OperationCanceledException>();
        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
        await sentinel.PeerClosed.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(primary.ReceivedCommands).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Discovery_CallerCancellationWinsOverConcurrentConnectionFailure(bool protocolFailure)
    {
        await using var sentinel = new FakeRespServer(PrimaryReply(6379), "*0\r\n"u8.ToArray());
        using var cancellation = new CancellationTokenSource();
        var options = new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = [new("127.0.0.1", sentinel.Port)],
            SentinelPrimaryName = "mymaster",
        };
        var pending = SentinelResolver.ResolveAndConnectPrimaryAsync<int>(options, (_, _, _) =>
        {
            cancellation.Cancel();
            return ValueTask.FromException<int>(protocolFailure
                ? new RespireProtocolException("Malformed response during cancellation.")
                : new RespireConnectionException("Connection lost during cancellation."));
        }, cancellation.Token).AsTask();
        var error = await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(5)))
            .Throws<OperationCanceledException>();
        await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
    }

    [Test]
    public async Task Discovery_PrimaryConnectDeadlineReportsConnectTimeout()
    {
        await using var sentinel = new FakeRespServer(PrimaryReply(6379), "*0\r\n"u8.ToArray());
        var options = new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = [new("127.0.0.1", sentinel.Port)],
            SentinelPrimaryName = "mymaster",
            CommandTimeout = TimeSpan.FromSeconds(5),
            ConnectTimeout = TimeSpan.FromMilliseconds(200),
        };
        var pending = SentinelResolver.ResolveAndConnectPrimaryAsync<int>(options, async (_, _, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return 0;
        }, CancellationToken.None).AsTask();
        var error = await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(10)))
            .Throws<RespireConnectionException>();
        await Assert.That(error!.InnerException is RespireTimeoutException).IsTrue();
        var timeout = (RespireTimeoutException)error.InnerException!;
        await Assert.That(timeout.CommandName).IsEqualTo("CONNECT");
        await Assert.That(timeout.Timeout).IsEqualTo(TimeSpan.FromMilliseconds(200));
    }

    [Test]
    public async Task Discovery_PeerDiscoveryTimeoutDoesNotReclassifyPrimaryConnectTimeout()
    {
        // Optional peer discovery hits the discovery deadline after the primary reply arrived.
        // The later primary connection deadline must still surface as CONNECT.
        await using var sentinel = new FakeRespServer(PrimaryReply(6379), "*0\r\n"u8.ToArray())
        {
            SuppressReply = command => command == "SENTINEL SENTINELS mymaster",
        };
        var options = new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = [new("127.0.0.1", sentinel.Port)],
            SentinelPrimaryName = "mymaster",
            CommandTimeout = TimeSpan.FromMilliseconds(200),
            ConnectTimeout = TimeSpan.FromMilliseconds(300),
        };
        var pending = SentinelResolver.ResolveAndConnectPrimaryAsync<int>(options, async (_, _, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return 0;
        }, CancellationToken.None).AsTask();
        var error = await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(10)))
            .Throws<RespireConnectionException>();
        await Assert.That(error!.InnerException is RespireTimeoutException).IsTrue();
        var timeout = (RespireTimeoutException)error.InnerException!;
        await Assert.That(timeout.CommandName).IsEqualTo("CONNECT");
        await Assert.That(timeout.Timeout).IsEqualTo(TimeSpan.FromMilliseconds(300));
    }

    private static byte[] PeersReply(int port)
        => Encoding.ASCII.GetBytes($"*1\r\n*4\r\n$2\r\nip\r\n$9\r\n127.0.0.1\r\n$4\r\nport\r\n${port.ToString().Length}\r\n{port}\r\n");

    [Test]
    public async Task DiscoveryStateRetainsSeedsBoundsPeersAndReturnsOwnedSnapshots()
    {
        var state = new SentinelDiscoveryState([new("seed.example", 26379), new("SEED.example", 26379)]);
        await Assert.That(state.TryAdd(new("Seed.Example", 26379))).IsFalse();

        for (var index = 0; index < SentinelDiscoveryState.MaximumDiscoveredEndpoints; index++)
        {
            await Assert.That(state.TryAdd(new("peer.example", 10000 + index))).IsTrue();
        }

        await Assert.That(state.TryAdd(new("overflow.example", 26379))).IsFalse();
        var snapshot = state.Snapshot();
        await Assert.That(snapshot.Length).IsEqualTo(1 + SentinelDiscoveryState.MaximumDiscoveredEndpoints);
        snapshot[0] = new("changed.example", 1);
        await Assert.That(state.Snapshot()[0]).IsEqualTo(new RespireEndpoint("seed.example", 26379));
    }

    [Test]
    [Arguments("6379")]
    [Arguments("6379\0")]
    public async Task DiscoveryRequiresCompletePrimaryPort(string port)
    {
        var reply = $"*2\r\n$9\r\nlocalhost\r\n${port.Length}\r\n{port}\r\n";
        await using var seed = new FakeRespServer(Encoding.ASCII.GetBytes(reply));
        var endpoint = new RespireEndpoint("127.0.0.1", seed.Port);
        var options = new RespireOptions { Protocol = RespireProtocol.Resp2, Endpoints = [endpoint], SentinelPrimaryName = "mymaster" };
        var pending = SentinelResolver.ResolveAndConnectPrimaryAsync(options,
            static (primaryOptions, _, _) => ValueTask.FromResult(primaryOptions.PrimaryEndpoint), default, new SentinelDiscoveryState([endpoint]));

        if (port == "6379")
        {
            await Assert.That(await pending).IsEqualTo(new RespireEndpoint("localhost", 6379));
            return;
        }

        var error = await Assert.That(async () => await pending).ThrowsExactly<RespireConnectionException>();
        await Assert.That(error!.InnerException is RespireProtocolException).IsTrue();
    }

    [Test]
    [Arguments("2", true)]
    [Arguments("2\0", false)]
    public async Task PrimaryConfigurationRequiresCompleteEpoch(string epoch, bool valid)
    {
        using var reply = RespValue.Array(
            RespValue.BulkString("ip"), RespValue.BulkString("localhost"),
            RespValue.BulkString("port"), RespValue.BulkString("6379"),
            RespValue.BulkString("config-epoch"), RespValue.BulkString(epoch));

        await Assert.That(SentinelResolver.TryParsePrimaryConfiguration(in reply, out _, out _, out _)).IsEqualTo(valid);
    }

    [Test]
    public async Task DiscoveryIgnoresMalformedAndDuplicatePeerRecords()
    {
        var records = "*6\r\n" + Record("invalid.example", "26379\0") + Record("", "26379") + Record("bad host", "26379")
            + Record("peer.example", "65536") + Record("peer.example", "26379") + Record("PEER.example", "26379");
        await using var seed = new FakeRespServer(PrimaryReply(6379), Encoding.ASCII.GetBytes(records));
        var endpoint = new RespireEndpoint("127.0.0.1", seed.Port);
        var state = new SentinelDiscoveryState([endpoint]);
        var options = new RespireOptions { Protocol = RespireProtocol.Resp2, Endpoints = [endpoint], SentinelPrimaryName = "mymaster" };
        var result = await SentinelResolver.ResolveAndConnectPrimaryAsync(options,
            static (primaryOptions, _, _) => ValueTask.FromResult(primaryOptions.PrimaryEndpoint), default, state);
        await Assert.That(result).IsEqualTo(new RespireEndpoint("127.0.0.1", 6379));
        await Assert.That(state.Snapshot()).IsEquivalentTo([endpoint, new RespireEndpoint("peer.example", 26379)]);

        static string Record(string host, string port)
            => $"*4\r\n$2\r\nip\r\n${host.Length}\r\n{host}\r\n$4\r\nport\r\n${port.Length}\r\n{port}\r\n";
    }

    [Test]
    public async Task ConnectAsync_CancellationDuringRolePreservesCallerTokenAndDisposesCandidate()
    {
        var roleRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var primary = new FakeRespServer(PrimaryRole)
        {
            SuppressReply = command =>
            {
                if (command == "ROLE")
                {
                    roleRequested.TrySetResult();
                }

                return true;
            },
        };
        await using var sentinel = new FakeRespServer(PrimaryReply(primary.Port), "*0\r\n"u8.ToArray());
        using var cancellation = new CancellationTokenSource();
        var pending = RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = [new("127.0.0.1", sentinel.Port)],
            SentinelPrimaryName = "mymaster",
            ConnectTimeout = TimeSpan.FromSeconds(10),
        }, cancellation.Token).AsTask();
        await roleRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        var failure = await Assert.That(async () => await pending).Throws<OperationCanceledException>();
        await Assert.That(failure!.CancellationToken).IsEqualTo(cancellation.Token);
        await primary.PeerClosed.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task ConnectAsync_RoleTimeoutTriesNextConfiguredSentinel()
    {
        await using var stalled = new FakeRespServer(PrimaryRole) { SuppressReply = _ => true };
        await using var primary = new FakeRespServer(PrimaryRole, FakeRespServer.PongReply);
        await using var first = new FakeRespServer(PrimaryReply(stalled.Port), "*0\r\n"u8.ToArray());
        await using var second = new FakeRespServer(PrimaryReply(primary.Port), "*0\r\n"u8.ToArray());
#pragma warning disable RESP010 // Each scenario owns its Sentinel discovery state and disposes the client with its fake topology.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = [new("127.0.0.1", first.Port), new("127.0.0.1", second.Port)],
            SentinelPrimaryName = "mymaster",
            CommandTimeout = null,
            ConnectTimeout = TimeSpan.FromSeconds(2),
        }).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
#pragma warning restore RESP010
        await client.PingAsync();
        await stalled.PeerClosed.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(primary.ReceivedCommands).IsEquivalentTo(["ROLE", "PING"]);
    }

    [Test]
    public async Task ConnectionString_ParsesSentinelOptions()
    {
        var options = RespireOptions.Parse(
            "redis://sentinel.example?serviceName=mymaster&sentinelUser=sentinel&sentinelPassword=secret&sentinelTls=false");

        await Assert.That(options.PrimaryEndpoint).IsEqualTo(new RespireEndpoint("sentinel.example", 26379));
        await Assert.That(options.SentinelPrimaryName).IsEqualTo("mymaster");
        await Assert.That(options.SentinelUsername).IsEqualTo("sentinel");
        await Assert.That(options.SentinelPassword).IsEqualTo("secret");
        await Assert.That(options.SentinelUseTls).IsFalse();
    }

    [Test]
    public async Task SentinelConnectionOptions_ForceResp2AndAllowPlaintextOverride()
    {
        var options = SentinelResolver.CreateSentinelConnectionOptions(new RespireOptions
        {
            Protocol = RespireProtocol.Resp3,
            UseTls = true,
            SentinelUseTls = false,
            ClientName = "primary-client",
        });

        await Assert.That(options.Protocol).IsEqualTo(RespireProtocol.Resp2);
        await Assert.That(options.UseTls).IsFalse();
        await Assert.That(options.ClientName).IsNull();
    }

    [Test]
    public async Task SentinelConnectionOptions_UseDedicatedTlsOptions()
    {
        var primaryTlsOptions = new SslClientAuthenticationOptions { TargetHost = "primary.example" };
        var sentinelTlsOptions = new SslClientAuthenticationOptions { TargetHost = "sentinel.example" };

        var options = SentinelResolver.CreateSentinelConnectionOptions(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseTls = false,
            TlsOptions = primaryTlsOptions,
            SentinelUseTls = true,
            SentinelTlsOptions = sentinelTlsOptions,
        });

        await Assert.That(options.UseTls).IsTrue();
        await Assert.That(ReferenceEquals(options.TlsOptions, sentinelTlsOptions)).IsTrue();
    }

    [Test]
    public async Task SentinelConnectionString_InheritsPrimaryTlsHostUnlessOverridden()
    {
        var primary = RespireOptions.Parse(
            "sentinel,serviceName=primary,ssl=true,sslHost=shared.example,sslProtocols=Tls12");
        var sentinel = SentinelResolver.CreateSentinelConnectionOptions(primary);

        await Assert.That(sentinel.UseTls).IsTrue();
        await Assert.That(sentinel.TlsOptions!.TargetHost).IsEqualTo("shared.example");
        await Assert.That(sentinel.TlsOptions.EnabledSslProtocols).IsEqualTo(primary.TlsOptions!.EnabledSslProtocols);
    }

    [Test]
    public async Task SentinelConnectionString_SeparatesPrimaryAndSentinelTlsHostnames()
    {
        var primary = RespireOptions.Parse(
            "sentinel-a,sentinel-b,serviceName=primary,sslHost=primary.example," +
            "sentinelSslHost=sentinel.example,sslProtocols=Tls12|Tls13,checkCertificateRevocation=true");
        var sentinel = SentinelResolver.CreateSentinelConnectionOptions(primary);

        await Assert.That(primary.TlsOptions!.TargetHost).IsEqualTo("primary.example");
        await Assert.That(sentinel.TlsOptions!.TargetHost).IsEqualTo("sentinel.example");
        await Assert.That(sentinel.UseTls).IsTrue();
        await Assert.That(sentinel.TlsOptions.EnabledSslProtocols).IsEqualTo(primary.TlsOptions.EnabledSslProtocols);
        await Assert.That(sentinel.TlsOptions.CertificateRevocationCheckMode)
            .IsEqualTo(primary.TlsOptions.CertificateRevocationCheckMode);
    }

    [Test]
    [Arguments("sentinelTls=false,sentinelSslHost=sentinel.example")]
    [Arguments("sentinelSslHost=sentinel.example,sentinelTls=false")]
    public async Task SentinelConnectionString_ExplicitTlsDisableOverridesHost(string settings)
    {
        var primary = RespireOptions.Parse($"sentinel,serviceName=primary,ssl=true,{settings}");
        var sentinel = SentinelResolver.CreateSentinelConnectionOptions(primary);

        await Assert.That(primary.UseTls).IsTrue();
        await Assert.That(sentinel.UseTls).IsFalse();
        await Assert.That(sentinel.TlsOptions!.TargetHost).IsEqualTo("sentinel.example");
    }

    [Test]
    public async Task TlsHostOverride_PreservesConfiguredOptionsWithoutMutation()
    {
        var primary = new SslClientAuthenticationOptions
        {
            TargetHost = "primary.example",
            AllowRenegotiation = false,
            RemoteCertificateValidationCallback = (_, _, _, _) => true,
            ApplicationProtocols = [SslApplicationProtocol.Http2],
        };
        var sentinel = Respire.Networking.RespireConnection.CreateTlsOptions(
            primary, "sentinel.example", overrideTargetHost: true);

        await Assert.That(primary.TargetHost).IsEqualTo("primary.example");
        await Assert.That(sentinel.TargetHost).IsEqualTo("sentinel.example");
        await Assert.That(sentinel.AllowRenegotiation).IsFalse();
        await Assert.That(ReferenceEquals(sentinel.RemoteCertificateValidationCallback,
            primary.RemoteCertificateValidationCallback)).IsTrue();
        await Assert.That(sentinel.ApplicationProtocols).IsEquivalentTo(primary.ApplicationProtocols);
    }

    [Test]
    public async Task ConnectionString_RejectsEmptyServiceName()
    {
        var error = Assert.Throws<RespireConfigurationException>(
            () => RespireOptions.Parse("redis://sentinel.example?serviceName=%20%20"));

        await Assert.That(error.Message).Contains("serviceName");
    }

    [Test]
    public async Task ConnectAsync_DiscoversPrimaryFromSentinel()
    {
        await using var primary = new FakeRespServer(PrimaryRole, FakeRespServer.PongReply);
        await using var sentinel = new FakeRespServer(PrimaryReply(primary.Port));

#pragma warning disable RESP010 // Each scenario owns its Sentinel discovery state and disposes the client with its fake topology.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", sentinel.Port) },
            SentinelPrimaryName = "mymaster",
            ConnectTimeout = TimeSpan.FromSeconds(1),
        });
#pragma warning restore RESP010

        _ = await client.PingAsync();

        await Assert.That(sentinel.ReceivedCommands).IsEquivalentTo(
            ["SENTINEL GET-MASTER-ADDR-BY-NAME mymaster", "SENTINEL SENTINELS mymaster", "SENTINEL MASTER mymaster"]);
        await Assert.That(primary.ReceivedCommands).IsEquivalentTo(["ROLE", "PING"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConnectAsync_UsesSentinelCredentialsForDiscovery(bool useProviders)
    {
        await using var primary = new FakeRespServer(
            FakeRespServer.OkReply,
            PrimaryRole,
            FakeRespServer.PongReply);
        await using var sentinel = new FakeRespServer(
            FakeRespServer.OkReply,
            PrimaryReply(primary.Port));

#pragma warning disable RESP010 // Each scenario owns its Sentinel discovery state and disposes the client with its fake topology.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", sentinel.Port) },
            SentinelPrimaryName = "mymaster",
            Username = "redis-user",
            Password = "redis-secret",
            SentinelUsername = "sentinel-user",
            SentinelPassword = "sentinel-secret",
            CredentialProvider = useProviders ? new FixedCredentials("redis-user", "redis-secret") : null,
            SentinelCredentialProvider = useProviders ? new FixedCredentials("sentinel-user", "sentinel-secret") : null,
            ConnectTimeout = TimeSpan.FromSeconds(1),
        });
#pragma warning restore RESP010

        _ = await client.PingAsync();

        await Assert.That(sentinel.ReceivedCommands).IsEquivalentTo(
        [
            "AUTH sentinel-user sentinel-secret",
            "SENTINEL GET-MASTER-ADDR-BY-NAME mymaster",
            "SENTINEL SENTINELS mymaster",
            "SENTINEL MASTER mymaster",
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(primary.ReceivedCommands).IsEquivalentTo(
        [
            "AUTH redis-user redis-secret",
            "ROLE",
            "PING",
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    private sealed class FixedCredentials(string username, string password) : IRespireCredentialProvider
    {
        public ValueTask<RespireCredentials> GetCredentialsAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new RespireCredentials(username, password));
    }

    [Test]
    public async Task ConnectAsync_EmptySentinelPasswordDisablesInheritedAuthentication()
    {
        await using var primary = new FakeRespServer(
            FakeRespServer.OkReply,
            PrimaryRole,
            FakeRespServer.PongReply);
        await using var sentinel = new FakeRespServer(PrimaryReply(primary.Port));

#pragma warning disable RESP010 // Each scenario owns its Sentinel discovery state and disposes the client with its fake topology.
        await using var client = await RespireClient.ConnectAsync(
            $"redis://:redis-secret@127.0.0.1:{sentinel.Port}?serviceName=mymaster&sentinelPassword=&protocol=2");
#pragma warning restore RESP010

        _ = await client.PingAsync();

        await Assert.That(sentinel.ReceivedCommands).IsEquivalentTo(
            ["SENTINEL GET-MASTER-ADDR-BY-NAME mymaster", "SENTINEL SENTINELS mymaster", "SENTINEL MASTER mymaster"]);
        await Assert.That(primary.ReceivedCommands).IsEquivalentTo(
        [
            "AUTH redis-secret",
            "ROLE",
            "PING",
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConnectAsync_FallsBackWhenSentinelReturnsInvalidPort(bool useConnectionString)
    {
        await using var primary = new FakeRespServer(PrimaryRole, FakeRespServer.PongReply);
        await using var invalidSentinel = new FakeRespServer(PrimaryReply(65536));
        await using var validSentinel = new FakeRespServer(PrimaryReply(primary.Port));

        var options = new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints =
            {
                new RespireEndpoint("127.0.0.1", invalidSentinel.Port),
                new RespireEndpoint("127.0.0.1", validSentinel.Port),
            },
            SentinelPrimaryName = "mymaster",
            ConnectTimeout = TimeSpan.FromSeconds(1),
        };

        if (useConnectionString)
        {
            options = RespireOptions.Parse(
                $"127.0.0.1:{invalidSentinel.Port},127.0.0.1:{validSentinel.Port},serviceName=mymaster,connectTimeout=1000,protocol=2");
        }

#pragma warning disable RESP010 // Each scenario owns its Sentinel discovery state and disposes the client with its fake topology.
        await using var client = await RespireClient.ConnectAsync(options);
#pragma warning restore RESP010

        _ = await client.PingAsync();

        await Assert.That(invalidSentinel.ReceivedCommands).IsEquivalentTo(
            ["SENTINEL GET-MASTER-ADDR-BY-NAME mymaster", "SENTINEL SENTINELS mymaster"]);
        await Assert.That(validSentinel.ReceivedCommands).IsEquivalentTo(
            ["SENTINEL GET-MASTER-ADDR-BY-NAME mymaster", "SENTINEL SENTINELS mymaster", "SENTINEL MASTER mymaster"]);
        await Assert.That(primary.ReceivedCommands).IsEquivalentTo(["ROLE", "PING"]);
    }

    [Test]
    public async Task ConnectAsync_TimesOutUnresponsiveSentinelAndFallsBack()
    {
        await using var primary = new FakeRespServer(PrimaryRole, FakeRespServer.PongReply);
        await using var unresponsiveSentinel = new FakeRespServer(PrimaryReply(primary.Port));
        // Never race a delayed successful reply against the discovery deadline.
        unresponsiveSentinel.SuppressReply = static _ => true;
        await using var responsiveSentinel = new FakeRespServer(PrimaryReply(primary.Port));

#pragma warning disable RESP010 // Each scenario owns its Sentinel discovery state and disposes the client with its fake topology.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints =
            {
                new RespireEndpoint("127.0.0.1", unresponsiveSentinel.Port),
                new RespireEndpoint("127.0.0.1", responsiveSentinel.Port),
            },
            SentinelPrimaryName = "mymaster",
            // Exercise the discovery timeout itself, without a competing command watchdog.
            // Healthy fallback connections need scheduling headroom on parallel CI runners.
            CommandTimeout = null,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        }).AsTask().WaitAsync(TimeSpan.FromSeconds(20));
#pragma warning restore RESP010

        _ = await client.PingAsync();

        await Assert.That(unresponsiveSentinel.ReceivedCommands).IsEquivalentTo(
            ["SENTINEL GET-MASTER-ADDR-BY-NAME mymaster"]);
        await Assert.That(responsiveSentinel.ReceivedCommands).IsEquivalentTo(
            ["SENTINEL GET-MASTER-ADDR-BY-NAME mymaster", "SENTINEL SENTINELS mymaster", "SENTINEL MASTER mymaster"]);
        await Assert.That(primary.ReceivedCommands).IsEquivalentTo(["ROLE", "PING"]);
    }

    [Test]
    public async Task ConnectAsync_GivesPrimaryFreshConnectTimeoutAfterSlowDiscovery()
    {
        await using var primary = new FakeRespServer(
            FakeRespServer.OkReply,
            PrimaryRole,
            FakeRespServer.PongReply);
        primary.DelayReply(0, 2_400);
        await using var sentinel = new FakeRespServer(PrimaryReply(primary.Port));
        sentinel.DelayReply(0, 2_400);

#pragma warning disable RESP010 // Each scenario owns its Sentinel discovery state and disposes the client with its fake topology.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", sentinel.Port) },
            SentinelPrimaryName = "mymaster",
            Password = "redis-secret",
            SentinelPassword = string.Empty,
            // Each 2.4-second phase fits, but together they exceed the 4-second discovery budget,
            // so reusing discovery's token for the primary connection would still fail. Load can
            // only lengthen the sum; each phase keeps 1.6 seconds of scheduling headroom.
            CommandTimeout = TimeSpan.FromSeconds(4),
            ConnectTimeout = TimeSpan.FromSeconds(6),
        });
#pragma warning restore RESP010

        _ = await client.PingAsync();

        await Assert.That(sentinel.ReceivedCommands).IsEquivalentTo(
            ["SENTINEL GET-MASTER-ADDR-BY-NAME mymaster", "SENTINEL SENTINELS mymaster", "SENTINEL MASTER mymaster"]);
        await Assert.That(primary.ReceivedCommands).IsEquivalentTo(
        [
            "AUTH redis-secret",
            "ROLE",
            "PING",
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task ConnectAsync_FallsBackWhenSentinelReportsUnreachablePrimary()
    {
        using var unavailablePrimary = new ReservedUnavailablePort();
        await using var primary = new FakeRespServer(PrimaryRole, FakeRespServer.PongReply);
        await using var staleSentinel = new FakeRespServer(PrimaryReply(unavailablePrimary.Port));
        await using var currentSentinel = new FakeRespServer(PrimaryReply(primary.Port));

#pragma warning disable RESP010 // Each scenario owns its Sentinel discovery state and disposes the client with its fake topology.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints =
            {
                new RespireEndpoint("127.0.0.1", staleSentinel.Port),
                new RespireEndpoint("127.0.0.1", currentSentinel.Port),
            },
            SentinelPrimaryName = "mymaster",
            ConnectTimeout = TimeSpan.FromSeconds(1),
        });
#pragma warning restore RESP010

        _ = await client.PingAsync();

        await Assert.That(staleSentinel.ReceivedCommands).IsEquivalentTo(
            ["SENTINEL GET-MASTER-ADDR-BY-NAME mymaster", "SENTINEL SENTINELS mymaster", "SENTINEL MASTER mymaster"]);
        await Assert.That(currentSentinel.ReceivedCommands).IsEquivalentTo(
            ["SENTINEL GET-MASTER-ADDR-BY-NAME mymaster", "SENTINEL SENTINELS mymaster", "SENTINEL MASTER mymaster"]);
        await Assert.That(primary.ReceivedCommands).IsEquivalentTo(["ROLE", "PING"]);
    }

    [Test]
    [Arguments(null)]
    [Arguments(6379)]
    [Arguments(6380)]
    public async Task DiscoveryKeepsReportingSentinelUnlessSwitchTargetContradictsIt(int? targetPort)
    {
        await using var reporter = new FakeRespServer(PrimaryReply(6379), "*0\r\n"u8.ToArray());
        await using var healthy = new FakeRespServer(PrimaryReply(6380), "*0\r\n"u8.ToArray());
        var reporterEndpoint = new RespireEndpoint("127.0.0.1", reporter.Port);
        var healthyEndpoint = new RespireEndpoint("127.0.0.1", healthy.Port);
        var options = new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = [reporterEndpoint, healthyEndpoint],
            SentinelPrimaryName = "mymaster",
        };

        var resolved = await SentinelResolver.ResolveAndConnectPrimaryAsync(options,
            (primaryOptions, _, _) => ValueTask.FromResult(primaryOptions.PrimaryEndpoint),
            CancellationToken.None,
            new SentinelDiscoveryState([reporterEndpoint, healthyEndpoint]),
            reporterEndpoint,
            new RespireEndpoint("127.0.0.1", 6379),
            targetPort is { } target ? new RespireEndpoint("127.0.0.1", target) : (RespireEndpoint?)null);

        var contradictory = targetPort == 6380;
        await Assert.That(resolved).IsEqualTo(new RespireEndpoint("127.0.0.1", contradictory ? 6380 : 6379));
        await Assert.That(reporter.ReceivedCommands.Count(command => command.StartsWith("SENTINEL GET-MASTER"))).IsEqualTo(1);
        await Assert.That(healthy.ReceivedCommands.Count(command => command.StartsWith("SENTINEL GET-MASTER")))
            .IsEqualTo(contradictory ? 1 : 0);
    }

    [Test]
    public async Task Create_DoesNotContactSentinelBeforeFirstOperation()
    {
#pragma warning disable RESP010 // Each scenario owns its Sentinel discovery state and disposes the client with its fake topology.
        await using var client = RespireClient.Create(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", 26379) },
            SentinelPrimaryName = "mymaster",
        });
#pragma warning restore RESP010

        await Assert.That(client.IsConnected).IsFalse();
    }

    private static byte[] PrimaryReply(int port)
        => Encoding.ASCII.GetBytes($"*2\r\n$9\r\n127.0.0.1\r\n${port.ToString().Length}\r\n{port}\r\n");
}
