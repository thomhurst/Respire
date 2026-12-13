using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public class RespireOptionsTests
{
    [Test]
    public async Task LibraryName_DefaultAndControlOptions()
    {
        var options = ValidOptions();
        await Assert.That(options.LibraryName).IsEqualTo("Respire");
        await Assert.That(options.ToConnectionOptions().LibraryName).IsEqualTo("Respire");
        await Assert.That((options with { LibraryName = "Respire(wrapper)" }).ToConnectionOptions().LibraryName).IsEqualTo("Respire(wrapper)");
        await Assert.That(options.ToControlConnectionOptions().LibraryName).IsNull();
        await Assert.That((options with { LibraryName = null }).ToConnectionOptions().LibraryName).IsNull();
    }

    [Test]
    [Arguments("")]
    [Arguments("library name")]
    [Arguments("library\r\nname")]
    [Arguments("library\0name")]
    [Arguments("Respiré")]
    [Arguments("library\u007fname")]
    [Arguments("library\u0085name")]
    public async Task LibraryName_RejectsInvalidTokens(string name)
    {
        await Assert.That(() => (ValidOptions() with { LibraryName = name }).ValidateAndSnapshot())
            .ThrowsExactly<RespireConfigurationException>();
    }

    [Test]
    public async Task LibraryName_RejectsUnpairedSurrogate()
    {
        // Built in the body: an unpaired surrogate in [Arguments] lands in the test name, which Mutato cannot run.
        var name = "library" + (char)0xD800 + "name";

        await Assert.That(() => (ValidOptions() with { LibraryName = name }).ValidateAndSnapshot())
            .ThrowsExactly<RespireConfigurationException>();
    }

    [Test]
    public async Task LibraryVersion_DefaultsToPackageVersionAndForwardsOverride()
    {
        var options = ValidOptions();
        await Assert.That(options.LibraryVersion).IsNull();
        await Assert.That(options.ToConnectionOptions().LibraryVersion).IsNull();
        await Assert.That((options with { LibraryVersion = "1.2.3-wrapper" }).ToConnectionOptions().LibraryVersion).IsEqualTo("1.2.3-wrapper");
        await Assert.That((options with { LibraryVersion = "!1.0~" }).ValidateAndSnapshot().LibraryVersion).IsEqualTo("!1.0~");
    }

    [Test]
    [Arguments("")]
    [Arguments("1.0 beta")]
    [Arguments("1.0\r\n")]
    [Arguments("1.0é")]
    [Arguments("1.0\u007f")]
    public async Task LibraryVersion_RejectsInvalidTokens(string version)
    {
        await Assert.That(() => (ValidOptions() with { LibraryVersion = version }).ValidateAndSnapshot())
            .ThrowsExactly<RespireConfigurationException>();
    }

    [Test]
    public async Task LibraryName_AcceptsPrintableAsciiBoundaries()
    {
        var options = ValidOptions() with { LibraryName = "!Respire(wrapper)~" };
        await Assert.That(options.ValidateAndSnapshot().LibraryName).IsEqualTo("!Respire(wrapper)~");
    }

    [Test]
    public async Task ReadRoutingRequiresReplicaTopologyAndKeepsStandaloneEndpointRules()
    {
        await Assert.That(() => RespireClient.Create(ValidOptions() with { ReadFrom = RespireReadFrom.Replica }))
            .ThrowsExactly<RespireConfigurationException>();
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate configuration and connection state.
        await using var clusterClient = RespireClient.Create(ValidOptions() with
        {
            UseCluster = true,
            ReadFrom = RespireReadFrom.Replica,
        });
#pragma warning restore RESP010
        await Assert.That(clusterClient.WithReadFrom(RespireReadFrom.Replica)).IsNotNull();
        await Assert.That(() => RespireClient.Create(ValidOptions() with
        {
            Endpoints = [new("primary"), new("replica")],
        })).ThrowsExactly<RespireConfigurationException>();

#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate configuration and connection state.
        await using var client = RespireClient.Create(ValidOptions() with
        {
            ReplicaEndpoints = [new("replica")],
            ReadFrom = RespireReadFrom.Replica,
        });
#pragma warning restore RESP010
        await Assert.That(client.WithReadFrom(RespireReadFrom.Primary)).IsNotNull();
    }

    [Test]
    public async Task ReplicaRefreshIntervalMustBeBetweenZeroAndOneHour()
    {
        await Assert.That(() => RespireClient.Create(ValidOptions() with { ReplicaRefreshInterval = TimeSpan.FromMilliseconds(-1) }))
            .ThrowsExactly<RespireConfigurationException>();
        await Assert.That(() => RespireClient.Create(ValidOptions() with { ReplicaRefreshInterval = TimeSpan.FromHours(2) }))
            .ThrowsExactly<RespireConfigurationException>();

#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate configuration and connection state.
        await using var client = RespireClient.Create(ValidOptions() with
        {
            ReplicaEndpoints = [new("replica")],
            ReplicaRefreshInterval = TimeSpan.Zero,
        });
#pragma warning restore RESP010
        await Assert.That(client.Core.ReadRouter.RoleRevalidationInterval).IsEqualTo(TimeSpan.Zero);
        await Assert.That(client.Core.ReadRouter.SentinelRefreshInterval).IsEqualTo(TimeSpan.Zero);
        await Assert.That(client.Core.ReadRouter.FailedReplicaCooldown).IsEqualTo(TimeSpan.Zero);
    }

    [Test]
    public async Task StructuredOptionsRejectClusterAndSentinelBeforeConnecting()
    {
        var options = ValidOptions() with { UseCluster = true, SentinelPrimaryName = "mymaster" };
        await Assert.That(() => RespireClient.Create(options)).ThrowsExactly<RespireConfigurationException>();
        await Assert.That(async () => await RespireClient.ConnectAsync(options)).ThrowsExactly<RespireConfigurationException>();
    }

    [Test]
    public async Task Defaults_AreExplicitAndBounded()
    {
        var options = new RespireOptions();

        await Assert.That(options.Endpoints).IsEmpty();
        await Assert.That(options.Connections).IsEqualTo(1);
        await Assert.That(options.CommandTimeout).IsEqualTo(TimeSpan.FromSeconds(10));
        await Assert.That(options.Protocol).IsEqualTo(RespireProtocol.Auto);
        await Assert.That(options.ClientSideCache).IsNull();
        await Assert.That(options.ReadFrom).IsEqualTo(RespireReadFrom.Primary);
    }

    [Test]
    public async Task ReadFrom_RequiresClusterAndDefinedPolicy()
    {
        await Assert.That(() => RespireClient.Create(ValidOptions() with
        {
            ReadFrom = RespireReadFrom.Replica,
        })).ThrowsExactly<RespireConfigurationException>();
        await Assert.That(() => RespireClient.Create(ValidOptions() with
        {
            UseCluster = true,
            ReadFrom = (RespireReadFrom)99,
        })).ThrowsExactly<RespireConfigurationException>();
    }

    [Test]
    public async Task ClientSideCache_PromotesValidatedSnapshotToResp3()
    {
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate configuration and connection state.
        await using var client = RespireClient.Create(ValidOptions() with
        {
            Protocol = RespireProtocol.Resp2,
            ClientSideCache = new(),
            MaintenanceNotifications = RespireMaintenanceNotificationMode.Enabled,
        });
#pragma warning restore RESP010

        await Assert.That(client.Core.Options.Protocol).IsEqualTo(RespireProtocol.Resp3);
        await Assert.That(client.Core.Options.MaintenanceNotifications)
            .IsEqualTo(RespireMaintenanceNotificationMode.Enabled);
        await Assert.That(client.ClientSideCache).IsNotNull();
    }

    [Test]
    [Arguments("cache.eastus.redis.azure.net", RespireMaintenanceNotificationMode.Auto)]
    [Arguments("CACHE.EASTUS.REDIS.AZURE.NET.", RespireMaintenanceNotificationMode.Auto)]
    [Arguments("cache.redis.chinacloudapi.cn", RespireMaintenanceNotificationMode.Auto)]
    [Arguments("cache.eastus.redisenterprise.cache.azure.net", RespireMaintenanceNotificationMode.Auto)]
    [Arguments("redis-12345.c1.us-east-1-2.ec2.cloud.redislabs.com", RespireMaintenanceNotificationMode.Auto)]
    [Arguments("redis-12345.c1.us-east-1-2.ec2.cloud.redis.io", RespireMaintenanceNotificationMode.Auto)]
    [Arguments("localhost", RespireMaintenanceNotificationMode.Disabled)]
    [Arguments("cache.redis.cache.windows.net", RespireMaintenanceNotificationMode.Disabled)]
    [Arguments("myredis.azure.net", RespireMaintenanceNotificationMode.Disabled)]
    [Arguments("redislabs.com.example.org", RespireMaintenanceNotificationMode.Disabled)]
    public async Task MaintenanceNotifications_DefaultFollowsHostedEndpoints(
        string host, RespireMaintenanceNotificationMode expected)
    {
        var options = new RespireOptions { Endpoints = [new(host, 10000)] };

        await Assert.That(options.MaintenanceNotifications).IsEqualTo(expected);
        await Assert.That(options.ToConnectionOptions(enableMaintenanceNotifications: true).MaintenanceNotifications)
            .IsEqualTo(expected);
    }

    [Test]
    public async Task MaintenanceNotifications_HostedDefaultRequiresEveryEndpointToMatch()
    {
        var options = new RespireOptions
        {
            Endpoints = [new("cache.eastus.redis.azure.net", 10000), new("localhost", 6379)],
            UseCluster = true,
        };

        await Assert.That(options.MaintenanceNotifications).IsEqualTo(RespireMaintenanceNotificationMode.Disabled);
        await Assert.That(new RespireOptions { Endpoints = [] }.MaintenanceNotifications)
            .IsEqualTo(RespireMaintenanceNotificationMode.Disabled);
    }

    [Test]
    public async Task MaintenanceNotifications_ExplicitValueOverridesHostedDefault()
    {
        var hosted = new RespireOptions { Endpoints = [new("cache.eastus.redis.azure.net", 10000)] };
        var disabled = hosted with { MaintenanceNotifications = RespireMaintenanceNotificationMode.Disabled };
        var enabledLocal = new RespireOptions { MaintenanceNotifications = RespireMaintenanceNotificationMode.Enabled };

        await Assert.That(disabled.MaintenanceNotifications).IsEqualTo(RespireMaintenanceNotificationMode.Disabled);
        await Assert.That((disabled with { Endpoints = [new("other.redis.azure.net", 10000)] }).MaintenanceNotifications)
            .IsEqualTo(RespireMaintenanceNotificationMode.Disabled);
        await Assert.That(enabledLocal.MaintenanceNotifications).IsEqualTo(RespireMaintenanceNotificationMode.Enabled);
    }

    [Test]
    public async Task MaintenanceNotifications_UnsetDefaultFollowsLaterEndpointChanges()
    {
        var local = ValidOptions();
        var hosted = local with { Endpoints = [new("cache.eastus.redis.azure.net", 10000)] };

        await Assert.That(local.MaintenanceNotifications).IsEqualTo(RespireMaintenanceNotificationMode.Disabled);
        await Assert.That(hosted.MaintenanceNotifications).IsEqualTo(RespireMaintenanceNotificationMode.Auto);
        await Assert.That(hosted.ValidateAndSnapshot().MaintenanceNotifications)
            .IsEqualTo(RespireMaintenanceNotificationMode.Auto);
    }

    [Test]
    [Arguments("cache.eastus.redis.azure.net:10000,ssl=true", RespireMaintenanceNotificationMode.Auto)]
    [Arguments("cache.eastus.redis.azure.net:10000,ssl=true,maintNotifications=Disabled", RespireMaintenanceNotificationMode.Disabled)]
    [Arguments("rediss://default:secret@redis-12345.c1.us-east-1-2.ec2.cloud.redislabs.com:12345", RespireMaintenanceNotificationMode.Auto)]
    [Arguments("localhost:6379", RespireMaintenanceNotificationMode.Disabled)]
    [Arguments("localhost:6379,maintNotifications=Auto", RespireMaintenanceNotificationMode.Auto)]
    public async Task MaintenanceNotifications_ConnectionStringDefaultFollowsHostedEndpoints(
        string connectionString, RespireMaintenanceNotificationMode expected)
        => await Assert.That(RespireOptions.Parse(connectionString).MaintenanceNotifications).IsEqualTo(expected);

    [Test]
    public async Task MaintenanceNotifications_HostedDefaultAllowsResp2()
    {
        var options = new RespireOptions
        {
            Endpoints = [new("cache.eastus.redis.azure.net", 10000)],
            Protocol = RespireProtocol.Resp2,
        };

        await Assert.That(options.ValidateAndSnapshot().MaintenanceNotifications)
            .IsEqualTo(RespireMaintenanceNotificationMode.Auto);
    }

    [Test]
    public async Task MaintenanceNotifications_RequireEffectiveResp3Protocol()
    {
        var options = ValidOptions() with
        {
            Protocol = RespireProtocol.Resp2,
            MaintenanceNotifications = RespireMaintenanceNotificationMode.Enabled,
        };

        await Assert.That(() => RespireClient.Create(options))
            .ThrowsExactly<RespireConfigurationException>();
    }

    [Test]
    [Arguments(0L, 1L, 1)]
    [Arguments(1L, 0L, 1)]
    [Arguments(1L, 1L, 0)]
    [Arguments(-1L, 1L, 1)]
    [Arguments(1L, -1L, 1)]
    [Arguments(1L, 1L, -1)]
    public async Task ClientSideCache_RejectsInvalidBounds(
        long maxEntries,
        long maxSizeBytes,
        int ttlMilliseconds)
    {
        var options = ValidOptions() with
        {
            ClientSideCache = new RespireClientSideCacheOptions
            {
                MaxEntries = (int)maxEntries,
                MaxSizeBytes = maxSizeBytes,
                LocalExpiration = TimeSpan.FromMilliseconds(ttlMilliseconds),
            },
        };

        await Assert.That(() => RespireClient.Create(options))
            .ThrowsExactly<RespireConfigurationException>();
    }

    [Test]
    public async Task ClientSideCache_RequiresTwoInflightSlots()
    {
        var options = ValidOptions() with
        {
            MaxInflightCommands = 1,
            ClientSideCache = new(),
        };

        await Assert.That(() => RespireClient.Create(options))
            .ThrowsExactly<RespireConfigurationException>();
    }

    [Test]
    public async Task ClusterOptInCache_RequiresTwoInflightSlotsForAskRedirects()
    {
        var options = ValidOptions() with
        {
            UseCluster = true,
            MaxInflightCommands = 1,
            ClientSideCache = new(),
        };

        await Assert.That(() => RespireClient.Create(options))
            .ThrowsExactly<RespireConfigurationException>();

        // An ASK resend carries ASKING alone, never CLIENT CACHING, so two slots suffice.
        await using var client = RespireClient.Create(options with { MaxInflightCommands = 2 });
    }

    [Test]
    public async Task CompatibilityAliases_AreAbsent()
    {
        var properties = typeof(RespireOptions).GetProperties().Select(static property => property.Name);

        await Assert.That(properties).DoesNotContain("Cluster");
        await Assert.That(properties).DoesNotContain("ServiceName");
        await Assert.That(properties).DoesNotContain("ResponseTimeout");
    }

    [Test]
    [Arguments("redis://localhost?connections=0")]
    [Arguments("redis://localhost?connections=-1")]
    public async Task ConnectionString_RejectsNonPositiveConnectionCount(string connectionString)
    {
        await Assert.That(() => RespireOptions.Parse(connectionString))
            .Throws<RespireConfigurationException>();
    }

    [Test]
    public async Task Create_RejectsEmptyEndpointsAndNonPositiveConnections()
    {
        await Assert.That(() => RespireClient.Create(new RespireOptions { Endpoints = [] }))
            .ThrowsExactly<RespireConfigurationException>();
        await Assert.That(() => RespireClient.Create(new RespireOptions
        {
            Connections = 0,
            Endpoints = { new RespireEndpoint("localhost") },
        }))
            .ThrowsExactly<RespireConfigurationException>();
    }

    [Test]
    [Arguments(nameof(RespireOptions.Database))]
    [Arguments(nameof(RespireOptions.ConnectTimeout))]
    [Arguments(nameof(RespireOptions.CommandTimeout))]
    [Arguments(nameof(RespireOptions.ConnectionIdleReadTimeout))]
    [Arguments(nameof(RespireOptions.GatheredWriteStallTimeout))]
    [Arguments(nameof(RespireOptions.ReceiveBufferSize))]
    [Arguments(nameof(RespireOptions.WriteBufferSize))]
    [Arguments(nameof(RespireOptions.MaxInflightCommands))]
    [Arguments(nameof(RespireOptions.SubscriptionBufferSize))]
    [Arguments(nameof(RespireOptions.SubscriptionPingInterval))]
    [Arguments(nameof(RespireOptions.TcpKeepAliveTime))]
    [Arguments(nameof(RespireOptions.TcpKeepAliveInterval))]
    [Arguments(nameof(RespireOptions.TcpKeepAliveRetryCount))]
    public async Task Create_RejectsInvalidOptionRanges(string optionName)
    {
        var options = optionName switch
        {
            nameof(RespireOptions.Database) => ValidOptions() with { Database = -1 },
            nameof(RespireOptions.ConnectTimeout) => ValidOptions() with { ConnectTimeout = TimeSpan.Zero },
            nameof(RespireOptions.CommandTimeout) => ValidOptions() with { CommandTimeout = TimeSpan.Zero },
            nameof(RespireOptions.ConnectionIdleReadTimeout) => ValidOptions() with
            {
                ConnectionIdleReadTimeout = TimeSpan.Zero,
            },
            nameof(RespireOptions.ReceiveBufferSize) => ValidOptions() with { ReceiveBufferSize = 0 },
            nameof(RespireOptions.GatheredWriteStallTimeout) => ValidOptions() with { GatheredWriteStallTimeout = TimeSpan.Zero },
            nameof(RespireOptions.WriteBufferSize) => ValidOptions() with { WriteBufferSize = 0 },
            nameof(RespireOptions.MaxInflightCommands) => ValidOptions() with { MaxInflightCommands = 0 },
            nameof(RespireOptions.SubscriptionBufferSize) => ValidOptions() with { SubscriptionBufferSize = 0 },
            nameof(RespireOptions.SubscriptionPingInterval) => ValidOptions() with { SubscriptionPingInterval = TimeSpan.Zero },
            nameof(RespireOptions.TcpKeepAliveTime) => ValidOptions() with
            {
                TcpKeepAliveTime = TimeSpan.FromMilliseconds(999),
            },
            nameof(RespireOptions.TcpKeepAliveInterval) => ValidOptions() with
            {
                TcpKeepAliveTime = TimeSpan.FromSeconds(1),
                TcpKeepAliveInterval = TimeSpan.FromMilliseconds(999),
            },
            nameof(RespireOptions.TcpKeepAliveRetryCount) => ValidOptions() with
            {
                TcpKeepAliveTime = TimeSpan.FromSeconds(1),
                TcpKeepAliveRetryCount = 0,
            },
            _ => throw new ArgumentOutOfRangeException(nameof(optionName)),
        };

        var exception = Assert.Throws<RespireConfigurationException>(() => RespireClient.Create(options));

        await Assert.That(exception.Message).Contains($"RespireOptions.{optionName}");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConnectTimeout_RejectsValuesAboveTimerLimit(bool connectEagerly)
    {
        RespireOptions options = ValidOptions() with
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(4_294_967_295L),
        };

#pragma warning disable RESP010 // This test owns and disposes any client returned by the creation path.
        await Assert.That(async () =>
        {
            await using RespireClient client = connectEagerly
                ? await RespireClient.ConnectAsync(options)
                : RespireClient.Create(options);
        }).ThrowsExactly<RespireConfigurationException>().WithMessageContaining("RespireOptions.ConnectTimeout");
#pragma warning restore RESP010
    }

    [Test]
    [Arguments(0L)]
    [Arguments(TimeSpan.TicksPerMillisecond - 1)]
    public async Task ConnectTimeout_AcceptsTimerLimit(long fractionalTicks)
    {
        TimeSpan timeout = TimeSpan.FromMilliseconds(4_294_967_294L) + TimeSpan.FromTicks(fractionalTicks);
        RespireOptions options = ValidOptions() with
        {
            ConnectTimeout = timeout,
        };

#pragma warning disable RESP010 // This test owns and disposes the client to isolate configuration.
        await using var client = RespireClient.Create(options);
#pragma warning restore RESP010

        await Assert.That(client.Core.Options.ConnectTimeout).IsEqualTo(timeout);
    }

    [Test]
    [Arguments("localhost:notaport")]
    [Arguments("localhost:")]
    [Arguments("localhost:0")]
    [Arguments("localhost:65536")]
    [Arguments("[::1]:0")]
    [Arguments("[::1]:65536")]
    public async Task Endpoint_RejectsInvalidPorts(string endpoint)
    {
        var exception = Assert.Throws<ArgumentException>(() => RespireEndpoint.Parse(endpoint));

        await Assert.That(exception.Message).Contains("port");
    }

    [Test]
    [Arguments("[]")]
    [Arguments("[]:6379")]
    [Arguments("[ \t]:6379")]
    [Arguments("[]:6379,ssl=false")]
    public async Task ConnectionString_RejectsBlankTcpHost(string connectionString)
    {
        RespireConfigurationException exception = Assert.Throws<RespireConfigurationException>(() => RespireOptions.Parse(connectionString));

        await Assert.That(exception.Message).Contains("RespireOptions.Endpoints");
        await Assert.That(exception.Message).Contains("TCP host");
    }

    [Test]
    [Arguments(null, nameof(RespireOptions.Endpoints))]
    [Arguments("", nameof(RespireOptions.Endpoints))]
    [Arguments(" \t", nameof(RespireOptions.Endpoints))]
    [Arguments(null, nameof(RespireOptions.ReplicaEndpoints))]
    [Arguments("", nameof(RespireOptions.ReplicaEndpoints))]
    [Arguments(" \t", nameof(RespireOptions.ReplicaEndpoints))]
    public async Task Create_RejectsBlankTcpHost(string? host, string optionName)
    {
        var endpoint = new RespireEndpoint(host!, 6379);
        RespireOptions options = optionName == nameof(RespireOptions.Endpoints)
            ? ValidOptions() with
            {
                Endpoints = [endpoint],
            }
            : ValidOptions() with
            {
                ReplicaEndpoints = [endpoint],
            };

        RespireConfigurationException? exception = await Assert.That(async () =>
        {
            await using var client = RespireClient.Create(options);
        }).ThrowsExactly<RespireConfigurationException>();

        await Assert.That(exception!.Message).Contains($"RespireOptions.{optionName}");
        await Assert.That(exception.Message).Contains("TCP host");
    }

    [Test]
    [Arguments("cache.example:6380", "cache.example", 6380)]
    [Arguments("127.0.0.1:6380", "127.0.0.1", 6380)]
    [Arguments("[::1]:6380", "::1", 6380)]
    [Arguments("unix:///tmp/redis.sock", "/tmp/redis.sock", 0)]
    public async Task ParseAndCreate_AcceptValidEndpoints(string connectionString, string host, int port)
    {
        var endpoint = new RespireEndpoint(host, port);
        var options = RespireOptions.Parse(connectionString);
        await Assert.That(options.Endpoints.Single()).IsEqualTo(endpoint);

        await using var client = RespireClient.Create(new RespireOptions { Endpoints = [endpoint] });
        await Assert.That(client.Endpoint).IsEqualTo(endpoint);
    }

    [Test]
    [Arguments(0)]
    [Arguments(65536)]
    public async Task Create_RejectsEndpointPortOutsideTcpRange(int port)
    {
        var options = new RespireOptions
        {
            Endpoints = { new RespireEndpoint("localhost", port) },
        };

        var exception = Assert.Throws<RespireConfigurationException>(() => RespireClient.Create(options));

        await Assert.That(exception.Message).Contains("RespireOptions.Endpoints");
    }

    [Test]
    public async Task Create_SnapshotsMutableEndpoints()
    {
        List<RespireEndpoint> endpoints = [new RespireEndpoint("first", 6379)];
        var options = new RespireOptions { Endpoints = endpoints };
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate configuration and connection state.
        await using var client = RespireClient.Create(options);
#pragma warning restore RESP010

        endpoints[0] = new RespireEndpoint("second", 6380);

        await Assert.That(client.Endpoint).IsEqualTo(new RespireEndpoint("first", 6379));
        await Assert.That(client.Core.Options.Endpoints)
            .IsEquivalentTo([new RespireEndpoint("first", 6379)]);
    }

    [Test]
    public async Task UriOptions_ExposeDescriptivePropertyNames()
    {
        var options = RespireOptions.Parse(
            "redis://localhost?useCluster=true&connectionIdleReadTimeoutMs=2500");
        var sentinel = RespireOptions.Parse("redis://localhost?sentinelPrimaryName=primary");

        await Assert.That(options.UseCluster).IsTrue();
        await Assert.That(sentinel.SentinelPrimaryName).IsEqualTo("primary");
        await Assert.That(options.ConnectionIdleReadTimeout)
            .IsEqualTo(TimeSpan.FromMilliseconds(2500));
    }

    [Test]
    [Arguments("redis://[::1]", "[::1]:6379")]
    [Arguments("redis://[fe80::1%1]:6379", "[fe80::1%1]:6379")]
    [Arguments("rediss://user:password@[fe80::1%251]:6380/2", "[fe80::1%251]:6380")]
    [Arguments("redis://[::1]?sentinelPrimaryName=primary", "[::1]:26379")]
    public async Task UriEndpoint_PreservesIpv6AddressAndScope(string uri, string expectedEndpoint)
    {
        RespireEndpoint endpoint = RespireOptions.Parse(uri).Endpoints[0];

        await Assert.That(endpoint).IsEqualTo(RespireEndpoint.Parse(expectedEndpoint));
        await Assert.That(endpoint.ToString()).IsEqualTo(expectedEndpoint);
        await Assert.That(RespireEndpoint.Parse(endpoint.ToString())).IsEqualTo(endpoint);
    }

    [Test]
    public async Task StackExchangeConnectionString_ParsesEndpointPasswordAndTls()
    {
        var options = RespireOptions.Parse("localhost:6379,password=secret,ssl=true");

        await Assert.That(options.Endpoints).IsEquivalentTo([new RespireEndpoint("localhost", 6379)]);
        await Assert.That(options.Password).IsEqualTo("secret");
        await Assert.That(options.UseTls).IsTrue();
    }

    [Test]
    public async Task StackExchangeConnectionString_MapsCommonOptions()
    {
        var options = RespireOptions.Parse(
            "cache-a:6380,user=app,password=secret,clientName=api," +
            "defaultDatabase=2,connectTimeout=1500,asyncTimeout=2500,protocol=resp3," +
            "allowAdmin=true");

        await Assert.That(options.Endpoints).IsEquivalentTo([new RespireEndpoint("cache-a", 6380)]);
        await Assert.That(options.Username).IsEqualTo("app");
        await Assert.That(options.Password).IsEqualTo("secret");
        await Assert.That(options.ClientName).IsEqualTo("api");
        await Assert.That(options.Database).IsEqualTo(2);
        await Assert.That(options.ConnectTimeout).IsEqualTo(TimeSpan.FromMilliseconds(1500));
        await Assert.That(options.CommandTimeout).IsEqualTo(TimeSpan.FromMilliseconds(2500));
        await Assert.That(options.Protocol).IsEqualTo(RespireProtocol.Resp3);
        await Assert.That(options.AllowAdmin).IsTrue();
    }

    [Test]
    public async Task StackExchangeConnectionString_MultipleEndpointsFailClearly()
    {
        var exception = Assert.Throws<RespireConfigurationException>(
            () => RespireOptions.Parse("cache-a:6380,cache-b,password=secret"));

        await Assert.That(exception.Message).Contains("multiple endpoints");
        await Assert.That(exception.Message).Contains("RespireOptions");
    }

    [Test]
    [Arguments("cache-a:6380,cache-b,cluster=true")]
    [Arguments("UseCluster=true,cache-a:6380,cache-b")]
    public async Task StackExchangeConnectionString_ClusterRetainsEverySeed(string connectionString)
    {
        var options = RespireOptions.Parse(connectionString);

        await Assert.That(options.UseCluster).IsTrue();
        await Assert.That(options.Endpoints).IsEquivalentTo([
            new RespireEndpoint("cache-a", 6380), new RespireEndpoint("cache-b", 6379)]);
    }

    [Test]
    public async Task StackExchangeConnectionString_SentinelDefaultsOnlyUnspecifiedPorts()
    {
        var options = RespireOptions.Parse(
            "sentinel-a,[::1],sentinel-b:6379,serviceName=primary,password=a=b://c," +
            "sentinelUser=observer,sentinelPassword=,sentinelTls=false");

        await Assert.That(options.Endpoints).IsEquivalentTo([
            new RespireEndpoint("sentinel-a", 26379), new RespireEndpoint("::1", 26379),
            new RespireEndpoint("sentinel-b", 6379)]);
        await Assert.That(options.SentinelPrimaryName).IsEqualTo("primary");
        await Assert.That(options.Password).IsEqualTo("a=b://c");
        await Assert.That(options.SentinelUsername).IsEqualTo("observer");
        await Assert.That(options.SentinelPassword).IsEqualTo(string.Empty);
        await Assert.That(options.SentinelUseTls.GetValueOrDefault(true)).IsFalse();
    }

    [Test]
    [Arguments("cache-a,cache-b,cluster=false")]
    [Arguments("cache-a,cache-b")]
    public async Task StackExchangeConnectionString_AmbiguousModeExplainsChoices(string connectionString)
    {
        var error = Assert.Throws<RespireConfigurationException>(() => RespireOptions.Parse(connectionString));

        await Assert.That(error.Message).Contains("cluster=true");
        await Assert.That(error.Message).Contains("serviceName");
        await Assert.That(error.Message).Contains("ConnectAnyAsync");
    }

    [Test]
    [Arguments("cache-a,cache-b,cluster=true,serviceName=primary")]
    [Arguments("redis://cache?cluster=true&serviceName=primary")]
    [Arguments("redis://cache?serviceName=primary&cluster=true")]
    [Arguments("cache-a,cache-b,serviceName= ")]
    [Arguments("redis://cache?serviceName=%20")]
    [Arguments("cache,sslHost= ")]
    [Arguments("cache,serviceName=primary,sentinelSslHost= ")]
    public async Task ConnectionString_RejectsInvalidModesAndEmptyHosts(string connectionString)
    {
        var error = Assert.Throws<RespireConfigurationException>(() => RespireOptions.Parse(connectionString));
        await Assert.That(((ArgumentException)error.InnerException!).ParamName).IsEqualTo("connectionString");
    }

    [Test]
    [Arguments("cache,serviceName= ", "serviceName")]
    [Arguments("redis://cache?serviceName=%20", "serviceName")]
    [Arguments("cache,sslHost= ", "sslHost")]
    [Arguments("cache,serviceName=primary,sentinelSslHost= ", "sentinelSslHost")]
    public async Task EmptyOption_DiagnosticNamesOptionAndPublicParameter(string connectionString, string option)
    {
        var error = Assert.Throws<RespireConfigurationException>(() => RespireOptions.Parse(connectionString));
        await Assert.That(((ArgumentException)error.InnerException!).ParamName).IsEqualTo("connectionString");
        await Assert.That(error.Message).Contains(option);
    }

    [Test]
    public async Task StandaloneOptions_RejectIgnoredEndpoints()
    {
        var options = new RespireOptions { Endpoints = { new("first"), new("second") } };
        var error = Assert.Throws<RespireConfigurationException>(() => RespireClient.Create(options));

        await Assert.That(error.Message).Contains("ConnectAnyAsync");
    }

    [Test]
    public async Task StackExchangeConnectionString_MapsTlsAndNameEquivalents()
    {
        var options = RespireOptions.Parse(
            "cache,name=api,sslHost=cache.example,sslProtocols=Tls12|Tls13,checkCertificateRevocation=true");

        await Assert.That(options.ClientName).IsEqualTo("api");
        await Assert.That(options.UseTls).IsTrue();
        await Assert.That(options.TlsOptions!.TargetHost).IsEqualTo("cache.example");
        await Assert.That(options.TlsOptions.EnabledSslProtocols).IsEqualTo(
            System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13);
        await Assert.That(options.TlsOptions.CertificateRevocationCheckMode)
            .IsEqualTo(System.Security.Cryptography.X509Certificates.X509RevocationMode.Online);
    }

    [Test]
    [Arguments("15360")]
    [Arguments("Tls12|12288")]
    public async Task StackExchangeConnectionString_AcceptsCombinedTlsMasks(string protocols)
    {
        var options = RespireOptions.Parse($"cache,ssl=true,sslProtocols={protocols}");

        await Assert.That(options.TlsOptions!.EnabledSslProtocols).IsEqualTo(
            System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13);
    }

    [Test]
    [Arguments("cache,ssl=false,sslHost=cache.example")]
    [Arguments("cache,sslHost=cache.example,ssl=false")]
    public async Task StackExchangeConnectionString_ExplicitTlsDisableOverridesHost(string connectionString)
    {
        var options = RespireOptions.Parse(connectionString);

        await Assert.That(options.UseTls).IsFalse();
        await Assert.That(options.TlsOptions!.TargetHost).IsEqualTo("cache.example");
    }

    [Test]
    public async Task StackExchangeConnectionString_TlsSettingsDoNotEnableTls()
    {
        var options = RespireOptions.Parse("cache,sslProtocols=Tls12,checkCertificateRevocation=true");

        await Assert.That(options.UseTls).IsFalse();
        await Assert.That(options.TlsOptions!.EnabledSslProtocols)
            .IsEqualTo(System.Security.Authentication.SslProtocols.Tls12);
        await Assert.That(options.TlsOptions.CertificateRevocationCheckMode)
            .IsEqualTo(System.Security.Cryptography.X509Certificates.X509RevocationMode.Online);
    }

    [Test]
    [Arguments("cache,cluster=invalid")]
    [Arguments("cache,ssl=invalid")]
    [Arguments("cache,checkCertificateRevocation=invalid")]
    [Arguments("redis://cache?sentinelTls=invalid")]
    public async Task ConnectionString_RejectsInvalidBooleanOptions(string connectionString)
    {
        var error = await Assert.That(() => RespireOptions.Parse(connectionString)).Throws<RespireConfigurationException>();
        await Assert.That(((ArgumentException)error!.InnerException!).ParamName).IsEqualTo("connectionString");
    }

    [Test]
    [Arguments("3072\0")]
    [Arguments("3072\0|Tls13")]
    public async Task StackExchangeConnectionString_RejectsNullCharactersInTlsProtocols(string protocols)
    {
        var error = await Assert.That(() => RespireOptions.Parse($"localhost,ssl=true,sslProtocols={protocols}"))
            .Throws<RespireConfigurationException>();

        await Assert.That(error!.Message).Contains("sslProtocols");
    }

    [Test]
    [Arguments("999")]
    [Arguments("Tls12|999")]
    [Arguments("Unknown")]
    [Arguments("1024")]
    [Arguments("2048")]
    [Arguments("4096")]
    [Arguments("8192")]
    [Arguments("Tls13|1024")]
    [Arguments("-1")]
    public async Task StackExchangeConnectionString_RejectsUndefinedTlsProtocols(string protocols)
    {
        var error = await Assert.That(() => RespireOptions.Parse($"cache,sslProtocols={protocols}"))
            .Throws<RespireConfigurationException>();
        await Assert.That(((ArgumentException)error!.InnerException!).ParamName).IsEqualTo("connectionString");
    }

    [Test]
    public async Task StackExchangeConnectionString_MapsReconnectLimit()
    {
        var options = RespireOptions.Parse("localhost,connectRetry=3");
        await Assert.That(options.ReconnectPolicy!.MaxAttempts).IsEqualTo(3);
    }

    [Test]
    public async Task StackExchangeConnectionString_MapsKeepAliveSeconds()
    {
        var options = RespireOptions.Parse("localhost,keepAlive=60");
        await Assert.That(options.TcpKeepAliveTime).IsEqualTo(TimeSpan.FromSeconds(60));
    }

    [Test]
    public async Task StackExchangeConnectionString_AllowsUriMarkerInsideOptionValue()
    {
        var options = RespireOptions.Parse("localhost,password=p://secret");

        await Assert.That(options.Endpoints).IsEquivalentTo([new RespireEndpoint("localhost")]);
        await Assert.That(options.Password).IsEqualTo("p://secret");
    }

    [Test]
    public async Task StackExchangeConnectionString_AsyncTimeoutTakesPrecedenceRegardlessOfOrder()
    {
        var asyncFirst = RespireOptions.Parse("localhost,asyncTimeout=1500,syncTimeout=2500");
        var asyncLast = RespireOptions.Parse("localhost,syncTimeout=2500,asyncTimeout=1500");

        await Assert.That(asyncFirst.CommandTimeout).IsEqualTo(TimeSpan.FromMilliseconds(1500));
        await Assert.That(asyncLast.CommandTimeout).IsEqualTo(TimeSpan.FromMilliseconds(1500));
    }

    [Test]
    public async Task Endpoint_TrimsWhitespaceForTcp()
        => await Assert.That(RespireEndpoint.Parse(" localhost:6380 ")).IsEqualTo(new RespireEndpoint("localhost", 6380));

    [Test]
    [Arguments("unix:///tmp/redis.sock")]
    [Arguments("redis+unix:///tmp/redis.sock")]
    [Arguments("UNIX:///tmp/redis.sock")]
    [Arguments("unix:///tmp/redis.sock \t")]
    public async Task Endpoint_ParsesUnixSocketUris(string endpoint)
        => await Assert.That(RespireEndpoint.Parse(endpoint)).IsEqualTo(RespireEndpoint.UnixSocket("/tmp/redis.sock"));

    [Test]
    public async Task Endpoint_RejectsUnixSocketUrisWithOptionsOrAuthority()
    {
        await Assert.That(() => RespireEndpoint.Parse("unix:///tmp/redis.sock?db=1")).Throws<ArgumentException>();
        await Assert.That(() => RespireEndpoint.Parse("unix://host/tmp/redis.sock")).Throws<ArgumentException>();
    }

    [Test]
    public async Task Endpoint_ParsesBareAndBracketedIpv6()
    {
        await Assert.That(RespireEndpoint.Parse("::1")).IsEqualTo(new RespireEndpoint("::1"));
        await Assert.That(RespireEndpoint.Parse("[::1]")).IsEqualTo(new RespireEndpoint("::1"));
        await Assert.That(RespireEndpoint.Parse("[::1]:6380")).IsEqualTo(new RespireEndpoint("::1", 6380));
        await Assert.That(new RespireEndpoint("::1").ToString()).IsEqualTo("[::1]:6379");
    }

    [Test]
    public async Task ConnectionString_DefaultsAllowAdminToFalse()
    {
        var hostOnly = RespireOptions.Parse("localhost");
        var uri = RespireOptions.Parse("redis://localhost");

        await Assert.That(hostOnly.AllowAdmin).IsFalse();
        await Assert.That(uri.AllowAdmin).IsFalse();
    }

    [Test]
    public async Task ConnectionString_ParsesAllowAdmin()
    {
        var enabled = RespireOptions.Parse("redis://localhost?allowAdmin=true");
        var disabled = RespireOptions.Parse("redis://localhost?allowAdmin=false");

        await Assert.That(enabled.AllowAdmin).IsTrue();
        await Assert.That(disabled.AllowAdmin).IsFalse();
    }

    private static RespireOptions ValidOptions() => new()
    {
        Endpoints = { new RespireEndpoint("localhost") },
    };
}
