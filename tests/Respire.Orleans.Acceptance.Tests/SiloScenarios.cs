using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Configuration;
using Orleans.Hosting;
using Orleans.Messaging;
using Orleans.Runtime;
using Respire.StackExchangeCompat;
using Respire.Testing.Containers;
using StackExchange.Redis;
using TUnit.Core;
using Assert = Xunit.Assert;

namespace Respire.Orleans.Acceptance.Tests;

// Real hosts use only the adapter. ProviderScenarios supplies the official-client control.
public partial class SiloScenarios
{
    [Test]
    public void SiloAndGatewayListenOnAdvertisedPortsBeforeStartup()
    {
        using var host = new HostBuilder().UseOrleans(silo =>
        {
            silo.UseLocalhostClustering();
            SiloListeners.Register(silo.Services);
        }).Build();
        var options = host.Services.GetRequiredService<IOptions<EndpointOptions>>().Value;
        var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();

        Assert.NotEqual(options.SiloPort, options.GatewayPort);
        Assert.Contains(new IPEndPoint(IPAddress.Loopback, options.SiloPort), listeners);
        Assert.Contains(new IPEndPoint(IPAddress.Loopback, options.GatewayPort), listeners);
    }

    [Test]
    public async Task ClientUsesLoopbackWithoutListingNetworkInterfaces()
    {
        // Building the host opens no connection, so this needs no server.
        await using var connections = new ProviderConnections(RespireOptions.Parse("redis://localhost:6379"), shared: true);
        using var host = BuildClient(connections, "service", "cluster").Host;

        Assert.Equal(IPAddress.Loopback, host.Services.GetRequiredService<IOptions<ClientMessagingOptions>>().Value.LocalAddress);
    }

    [Test]
    [Arguments(RespireContainerTopology.Standalone, true)]
    [Arguments(RespireContainerTopology.Standalone, false)]
    [Arguments(RespireContainerTopology.Cluster, true)]
    public async Task Activation_Reminders_Restart_AndOwnership(RespireContainerTopology topology, bool shared)
    {
        await using var redis = await StartRedis(topology);
        await using var connections = new ProviderConnections(Options(redis), shared);
        var serviceId = Guid.NewGuid().ToString("N");
        var clusterId = Guid.NewGuid().ToString("N");
        var grainKey = Guid.NewGuid().ToString("N");
        Guid firstActivation;

        await using (var silo = BuildSilo(connections, serviceId, clusterId))
        {
            await silo.Start();
            await using var client = BuildClient(connections, serviceId, clusterId);
            await client.Start();
            var grain = client.Host.Services.GetRequiredService<IClusterClient>().GetGrain<ILifecycleGrain>(grainKey);
            firstActivation = await grain.GetActivation();
            await grain.SetValue(42);
            Assert.Equal(42, await grain.GetValue());
            await grain.RegisterReminder();
            Assert.Equal((firstActivation, 42), await Delivery(silo));

            // Dispose the silo while the separate client host still borrows its gateway connection.
            await silo.DisposeAsync();
            await connections.AssertSiloDisposed();
            await connections.AssertClientUsable(client);
        }

        await connections.AssertAllProvidersDisposed();

        await using (var silo = BuildSilo(connections, serviceId, clusterId))
        {
            await silo.Start();
            // No client call or registration: Redis's reminder must activate the persisted grain.
            var delivered = await Delivery(silo);
            Assert.NotEqual(firstActivation, delivered.Activation);
            Assert.Equal(42, delivered.Value);
            await using var client = BuildClient(connections, serviceId, clusterId);
            await client.Start();
            var grain = client.Host.Services.GetRequiredService<IClusterClient>().GetGrain<ILifecycleGrain>(grainKey);
            Assert.Equal(delivered.Activation, await grain.GetActivation());
            Assert.Equal(42, await grain.GetValue());
            await grain.SetValue(43);
            await grain.RemoveReminder();
        }

        await connections.AssertAllProvidersDisposed();
    }

    [Test]
    [Arguments(RespireContainerTopology.Standalone)]
    [Arguments(RespireContainerTopology.Sentinel)]
    public async Task ActiveSilo_RecoversRedisConnection_AndRetainsState(RespireContainerTopology topology)
        => Assert.Equal(0, await RunRecoveryProcess(topology, failedElection: false));

    [Test]
    public async Task Sentinel_FailedElection_ReportsFailureAndCleansUp()
    {
        Assert.Equal(RecoveryDeadlineExitCode, await RunRecoveryProcess(RespireContainerTopology.Sentinel, failedElection: true));
    }

    internal static async Task RecoverRedisConnection(RecoveryDeployment redis, bool failedElection)
    {
        var topology = redis.Topology;
        await using var connections = new ProviderConnections(redis.Options, shared: true);
        var serviceId = Guid.NewGuid().ToString("N");
        var clusterId = Guid.NewGuid().ToString("N");
        await using var silo = BuildSilo(connections, serviceId, clusterId);
        await silo.Start();
        await using var client = BuildClient(connections, serviceId, clusterId);
        await client.Start();
        var grain = client.Host.Services.GetRequiredService<IClusterClient>().GetGrain<ILifecycleGrain>("recovery");
        var activation = await grain.GetActivation();
        await grain.SetValue(42);
        await grain.RegisterReminder();
        Assert.Equal((activation, 42), await Delivery(silo));

        var native = connections.SharedNative;
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = 0;
        native.ConnectionStateChanged += change =>
        {
            if (change.State != RespireConnectionState.Connected)
            {
                Interlocked.Exchange(ref disconnected, 1);
            }

            if (change.State == RespireConnectionState.Connected
                && (topology == RespireContainerTopology.Sentinel
                    ? change.Endpoint == redis.DataEndpoints[1]
                    : Volatile.Read(ref disconnected) != 0))
            {
                recovered.TrySetResult();
            }
        };

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(failedElection ? 30 : 90));

        if (topology == RespireContainerTopology.Sentinel)
        {
            // A later marker on a control connection fences the replication stream containing
            // all completed provider writes. WAIT must run on the marker's own connection.
            using var control = await ConnectionMultiplexer.ConnectAsync($"{redis.DataEndpoints[0]}");
            await control.GetDatabase().StringSetAsync(serviceId + "/replication-fence", "ready");
            Assert.Equal(1, (long)await control.GetDatabase().ExecuteAsync("WAIT", 1, 10000));
            // Removing the only candidate makes a failed election deterministic, including
            // on machines where Sentinel's clock protection does not enter TILT.
            if (failedElection)
            {
                await redis.StopDataNodeAsync(1, deadline.Token);
            }

            await redis.StopDataNodeAsync(0, deadline.Token);
        }
        else
        {
            // Kill real TCP connections without destroying data or replacing the adapter.
            using var control = await ConnectionMultiplexer.ConnectAsync($"{redis.DataEndpoints[0]},allowAdmin=true");
            var killed = (long)await control.GetDatabase().ExecuteAsync("CLIENT", "KILL", "TYPE", "normal", "SKIPME", "yes");
            Assert.True(killed > 0);
        }

        try
        {
            await recovered.Task.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            RecoveryDeadlineExpired = true;
            Console.WriteLine("Recovery deadline expired; collecting server diagnostics.");
            // Capture the election evidence before fixture cleanup removes the server logs.
            using var diagnostics = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            try
            {
                await redis.ReadServerLogsAsync(diagnostics.Token);
            }
            catch (Exception diagnosticsError) { Console.WriteLine($"Server diagnostics unavailable: {diagnosticsError.Message}"); }

            throw;
        }

        Assert.Equal(activation, await grain.GetActivation());
        Assert.Equal(42, await grain.GetValue());
        await grain.SetValue(43);
        // Clear buffered pre-recovery callbacks; require a delivery which observes the new value.
        var reader = silo.Host.Services.GetRequiredService<ReminderDeliveries>().Received.Reader;
        (Guid Activation, int Value) delivery;

        do
        {
            delivery = await reader.ReadAsync(deadline.Token);
        } while (delivery.Value != 43);

        Assert.Equal(activation, delivery.Activation);
        // A second silo joins through the recovered Redis membership provider.
        await using var verification = BuildSilo(connections, serviceId, clusterId);
        await verification.Start();
        var table = silo.Host.Services.GetRequiredService<IMembershipTable>();
        Assert.Equal(2, (await table.ReadAll()).Members.Count(row => row.Item1.Status == SiloStatus.Active));

        if (topology == RespireContainerTopology.Sentinel)
        {
            await redis.StartDataNodeAsync(0, deadline.Token);
            await redis.WaitForDataNodeReplicaAsync(0, deadline.Token);
            await grain.SetValue(44);
            Assert.Equal(redis.DataEndpoints[1], native.Endpoint);
        }

        await client.DisposeAsync();
        await silo.DisposeAsync();
        await using var nextClient = BuildClient(connections, serviceId, clusterId);
        await nextClient.Start();
        var reactivated = nextClient.Host.Services.GetRequiredService<IClusterClient>().GetGrain<ILifecycleGrain>("recovery");
        Assert.NotEqual(activation, await reactivated.GetActivation());
        Assert.Equal(topology == RespireContainerTopology.Sentinel ? 44 : 43, await reactivated.GetValue());
        await reactivated.RemoveReminder();
    }

    private static Task<RespireContainerFixture> StartRedis(RespireContainerTopology topology) =>
        RespireContainerFixture.StartAsync(new() { Topology = topology, Image = "redis:7.0.15" });

    private static RespireOptions Options(RespireContainerFixture redis) => RecoveryOptions(redis.CreateOptions());

    private static RespireOptions RecoveryOptions(RespireOptions options) => options with
    {
        Connections = 1,
        Protocol = Environment.GetEnvironmentVariable("RESPIRE_TEST_PROTOCOL") switch
        {
            "2" => RespireProtocol.Resp2,
            "3" => RespireProtocol.Resp3,
            null or "" => RespireProtocol.Auto,
            var value => throw new InvalidOperationException($"Invalid RESPIRE_TEST_PROTOCOL: {value}")
        },
        ConnectTimeout = TimeSpan.FromSeconds(3),
        CommandTimeout = TimeSpan.FromSeconds(10)
    };

    private static HostedScenario BuildSilo(ProviderConnections connections, string serviceId, string clusterId, bool fastDetection = false)
    {
        var builder = new HostBuilder().ConfigureLogging(log => log.AddConsole().SetMinimumLevel(LogLevel.Warning));
        builder.UseOrleans(silo =>
        {
            silo.Configure<ClusterOptions>(options =>
            {
                options.ServiceId = serviceId;
                options.ClusterId = clusterId;
            });
            // Bound failure detection in the process-death scenario; these are not production defaults.
            if (fastDetection)
            {
                silo.Configure<ClusterMembershipOptions>(options =>
            {
                options.ProbeTimeout = TimeSpan.FromSeconds(1);
                options.TableRefreshTimeout = TimeSpan.FromSeconds(1);
                options.IAmAliveTablePublishTimeout = TimeSpan.FromSeconds(1);
                options.NumMissedProbesLimit = 2;
                options.NumVotesForDeathDeclaration = 1;
            });
            }

            SiloListeners.Register(silo.Services);
            silo.Configure<ReminderOptions>(options =>
            {
                options.MinimumReminderPeriod = TimeSpan.FromSeconds(1);
                options.RefreshReminderListPeriod = TimeSpan.FromSeconds(1);
            });
            silo.UseRedisClustering(options =>
            {
                options.ConfigurationOptions = connections.Configuration;
                options.CreateMultiplexer = _ => connections.Create("membership");
            });
            silo.AddRedisGrainStorageAsDefault(options =>
            {
                options.ConfigurationOptions = connections.Configuration;
                options.CreateMultiplexer = _ => connections.Create("storage");
            });
            silo.UseRedisReminderService(options =>
            {
                options.ConfigurationOptions = connections.Configuration;
                options.CreateMultiplexer = _ => connections.Create("reminders");
            });
            silo.Services.AddSingleton<ReminderDeliveries>();
        });
        return new(builder.Build(), "silo");
    }

    private static HostedScenario BuildClient(ProviderConnections connections, string serviceId, string clusterId)
    {
        var builder = new HostBuilder().ConfigureLogging(log => log.AddConsole().SetMinimumLevel(LogLevel.Warning));
        builder.UseOrleansClient(client =>
        {
            client.Configure<ClusterOptions>(options =>
            {
                options.ServiceId = serviceId;
                options.ClusterId = clusterId;
            });
            // Without an address, Orleans lists the machine's network interfaces, which can fail while they change.
            client.Configure<ClientMessagingOptions>(options => options.LocalAddress = IPAddress.Loopback);
            client.UseRedisClustering(options =>
            {
                options.ConfigurationOptions = connections.Configuration;
                options.CreateMultiplexer = _ => connections.Create("gateway");
            });
        });
        return new(builder.Build(), "client");
    }

    private static async Task<(Guid Activation, int Value)> Delivery(HostedScenario silo)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        return await silo.Host.Services.GetRequiredService<ReminderDeliveries>().Received.Reader.ReadAsync(deadline.Token);
    }

    private sealed class HostedScenario(IHost host, string role) : IAsyncDisposable
    {
        public IHost Host => host;
        private bool _disposed;
        private Exception? _startupError;

        public async Task Start()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));

            try
            {
                await host.StartAsync(deadline.Token);
            }
            catch (Exception error)
            {
                _startupError = error;
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            Console.WriteLine($"{role} StopAsync starting (30s deadline).");

            try
            {
                await host.StopAsync(deadline.Token).WaitAsync(deadline.Token);
            }
            catch (Exception stopError) when (_startupError is not null)
            {
                throw new AggregateException($"{role} failed during startup and shutdown.", _startupError, stopError);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                Console.WriteLine($"{role} StopAsync exceeded its 30s deadline.");
                throw;
            }
            finally
            {
                Console.WriteLine($"{role} DisposeAsync starting (30s deadline).");
                // Disposal has no cancellation contract and may synchronously block.
                await Task.Run(async () =>
                {
                    if (host is IAsyncDisposable disposable)
                    {
                        await disposable.DisposeAsync();
                    }
                    else
                    {
                        host.Dispose();
                    }
                }).WaitAsync(TimeSpan.FromSeconds(30));
                Console.WriteLine($"{role} disposal completed.");
            }
        }
    }

    private sealed class ProviderConnections(RespireOptions options, bool shared) : IAsyncDisposable
    {
        private readonly ConcurrentBag<(string Role, RespireConnectionMultiplexer Mux, RespireClient Native)> _created = [];
        private readonly object _gate = new();
        private readonly RespireClient _sharedNative = RespireClient.Create(options);
        private RespireConnectionMultiplexer? _shared;

        public RespireClient SharedNative => _sharedNative;

        public ConfigurationOptions Configuration => new()
        {
            EndPoints = { { options.Endpoints[0].Host, options.Endpoints[0].Port } },
            ServiceName = options.SentinelPrimaryName,
            DefaultDatabase = options.Database
        };

        public Task<(IConnectionMultiplexer, bool)> Create(string role)
        {
            lock (_gate)
            {
                var native = shared ? _sharedNative : RespireClient.Create(options);
                var mux = shared ? _shared ??= RespireConnectionMultiplexer.Wrap(native) : RespireConnectionMultiplexer.Wrap(native, ownsClient: true);
                _created.Add((role, mux, native));
                return Task.FromResult<(IConnectionMultiplexer, bool)>((mux, shared));
            }
        }

        public async Task AssertSiloDisposed()
        {
            Assert.Contains(_created, entry => entry.Role == "membership");
            Assert.Contains(_created, entry => entry.Role == "storage");
            Assert.Contains(_created, entry => entry.Role == "reminders");

            if (!shared)
            {
                foreach (var entry in _created.Where(entry => entry.Role != "gateway"))
                {
                    Assert.Throws<ObjectDisposedException>(() => entry.Mux.GetDatabase());
                    await Assert.ThrowsAsync<ObjectDisposedException>(() => entry.Native.PingAsync().AsTask());
                }
            }
        }

        public async Task AssertClientUsable(HostedScenario client)
        {
            var gateway = Assert.Single(_created.Where(entry => entry.Role == "gateway"));
            Assert.NotNull(gateway.Mux.GetDatabase());
            Assert.Empty(await client.Host.Services.GetRequiredService<IGatewayListProvider>().GetGateways());
        }

        public async Task AssertAllProvidersDisposed()
        {
            if (!shared)
            {
                foreach (var entry in _created)
                {
                    Assert.Throws<ObjectDisposedException>(() => entry.Mux.GetDatabase());
                    await Assert.ThrowsAsync<ObjectDisposedException>(() => entry.Native.PingAsync().AsTask());
                }
            }
            else
            {
                Assert.NotNull(_shared!.GetDatabase());
                await _sharedNative.PingAsync();
            }

            _created.Clear();
        }

        public async ValueTask DisposeAsync()
        {
            Console.WriteLine("Provider connection disposal starting.");
            // Cleanup also runs after failed assertions; ownership assertions happen before this fallback.
            foreach (var entry in _created)
            {
                await entry.Mux.DisposeAsync();
            }

            if (_shared is not null)
            {
                await _shared.DisposeAsync();
            }

            await _sharedNative.DisposeAsync();
            Console.WriteLine("Provider connection disposal completed.");
        }
    }
}
