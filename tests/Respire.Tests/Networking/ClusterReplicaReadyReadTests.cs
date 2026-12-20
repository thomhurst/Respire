using System.Text;
using Respire.Infrastructure;
using Respire.Internal;
using Respire.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

/// <summary>
/// The synchronous ready path for warm Cluster reads under replica-capable policies, and the
/// fallbacks that hand a read back to the asynchronous selector.
/// </summary>
public class ClusterReplicaReadyReadTests
{
    private const string Key = "ready";
    private static readonly int Slot = ClusterHash.GetSlot(Key);

    [Test]
    public async Task OneReplicaNeverAdvancesTheCursor()
    {
        await using var only = RespireConnectionMultiplexer.Create("only", 6379);
        var routes = new ClusterReplicaSet([only], TimeSpan.Zero);

        for (var i = 0; i < 3; i++)
        {
            await Assert.That(routes.NextStart(out var ticket)).IsEqualTo(0);
            await Assert.That(ticket).IsEqualTo(0);
        }
    }

    [Test]
    public async Task ReturnedTicketRestartsAtTheSameReplicaButNeverRewindsALaterTicket()
    {
        await using var first = RespireConnectionMultiplexer.Create("first", 6379);
        await using var second = RespireConnectionMultiplexer.Create("second", 6379);
        await using var third = RespireConnectionMultiplexer.Create("third", 6379);
        var routes = new ClusterReplicaSet([first, second, third], TimeSpan.Zero);

        var start = routes.NextStart(out var ticket);
        routes.ReturnStart(ticket);
        await Assert.That(routes.NextStart(out var retaken)).IsEqualTo(start);
        await Assert.That(retaken).IsEqualTo(ticket);

        // Another selector took a ticket after this one: returning the older ticket must not
        // hand that later position out a second time.
        var later = routes.NextStart();
        routes.ReturnStart(retaken);
        await Assert.That(routes.NextStart()).IsEqualTo((later + 1) % 3);
    }

    [Test]
    [Arguments(RespireReadFrom.Replica)]
    [Arguments(RespireReadFrom.ReplicaPreferred)]
    public async Task WarmReplicaReadsAreServedReadyInRoundRobinOrder(RespireReadFrom readFrom)
    {
        await using var cluster = await ReplicatedCluster.StartAsync(replicas: 2);
        await cluster.WarmReplicasAsync();
        var router = cluster.Router;
        var ports = new List<int>();

        for (var i = 0; i < 4; i++)
        {
            var connection = router.TryAcquireReadyReadConnection(Slot, readFrom, default);
            await Assert.That(connection).IsNotNull();
            ports.Add(connection!.Port);
        }

        int[] replicaPorts = [cluster.Replicas[0].Port, cluster.Replicas[1].Port];
        await Assert.That(ports.All(replicaPorts.Contains)).IsTrue();
        await Assert.That(ports[0]).IsNotEqualTo(ports[1]);
        await Assert.That(ports[2]).IsEqualTo(ports[0]);
        await Assert.That(ports[3]).IsEqualTo(ports[1]);
    }

    [Test]
    public async Task PrimaryPreferredIsServedReadyByTheOwner()
    {
        await using var cluster = await ReplicatedCluster.StartAsync(replicas: 1);
        await cluster.WarmReplicasAsync();

        var connection = cluster.Router.TryAcquireReadyReadConnection(Slot, RespireReadFrom.PrimaryPreferred, default);

        await Assert.That(connection).IsNotNull();
        await Assert.That(connection!.Port).IsEqualTo(cluster.Primary.Port);
    }

    [Test]
    [Arguments(RespireReadFrom.Nearest)]
    [Arguments(RespireReadFrom.AzAffinity)]
    [Arguments(RespireReadFrom.AzAffinityReplicasAndPrimary)]
    public async Task SelectorOwnedPoliciesAreNeverServedReady(RespireReadFrom readFrom)
    {
        await using var cluster = await ReplicatedCluster.StartAsync(replicas: 1);
        await cluster.WarmReplicasAsync();

        await Assert.That(cluster.Router.TryAcquireReadyReadConnection(Slot, readFrom, default)).IsNull();
    }

    [Test]
    public async Task LatencyBandSelectionIsNeverServedReady()
    {
        await using var cluster = await ReplicatedCluster.StartAsync(replicas: 1, latencyTolerance: TimeSpan.Zero);
        await cluster.WarmReplicasAsync();

        await Assert.That(cluster.Router.TryAcquireReadyReadConnection(Slot, RespireReadFrom.Replica, default)).IsNull();
    }

    [Test]
    public async Task UndiscoveredReplicaRoutesFallBackToTheSelector()
    {
        await using var cluster = await ReplicatedCluster.StartAsync(replicas: 1);

        await Assert.That(cluster.Router.TryAcquireReadyReadConnection(Slot, RespireReadFrom.Replica, default)).IsNull();
        // The selector discovers the routes; the next read is ready.
        var selected = await cluster.Router.GetReadConnectionAsync(Slot, RespireReadFrom.Replica, default, observation: default);
        await Assert.That(selected.Port).IsEqualTo(cluster.Replicas[0].Port);
        var ready = cluster.Router.TryAcquireReadyReadConnection(Slot, RespireReadFrom.Replica, default);
        await Assert.That(ready?.Port).IsEqualTo(cluster.Replicas[0].Port);
    }

    [Test]
    public async Task RetiredCandidateFallsBackToTheSelectorFromTheSameStart()
    {
        await using var cluster = await ReplicatedCluster.StartAsync(replicas: 2);
        await cluster.WarmReplicasAsync();
        var router = cluster.Router;
        var nodes = router.RoutingSnapshot[Slot].Replicas!.Nodes;
        // Find which replica the next read starts at, then retire it.
        var next = router.TryAcquireReadyReadConnection(Slot, RespireReadFrom.ReplicaPreferred, default)!;
        var retired = nodes.Single(node => node.Port != next.Port);
        var survivor = nodes.Single(node => node.Port == next.Port);
        await retired.RetireAsync();

        // A miss hands the ticket back, so the ready path keeps naming the same candidate.
        await Assert.That(router.TryAcquireReadyReadConnection(Slot, RespireReadFrom.ReplicaPreferred, default)).IsNull();
        await Assert.That(router.TryAcquireReadyReadConnection(Slot, RespireReadFrom.ReplicaPreferred, default)).IsNull();
        // The selector starts at that candidate, skips it, and fails over to the survivor.
        var selected = await router.GetReadConnectionAsync(Slot, RespireReadFrom.ReplicaPreferred, default, observation: default);
        await Assert.That(selected.Port).IsEqualTo(survivor.Port);
        var ready = router.TryAcquireReadyReadConnection(Slot, RespireReadFrom.ReplicaPreferred, default);
        await Assert.That(ready?.Port).IsEqualTo(survivor.Port);
    }

    [Test]
    public async Task CancellationThrowsBeforeSelection()
    {
        await using var cluster = await ReplicatedCluster.StartAsync(replicas: 2);
        await cluster.WarmReplicasAsync();
        var router = cluster.Router;
        var first = router.TryAcquireReadyReadConnection(Slot, RespireReadFrom.Replica, default)!;
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        await Assert.That(() => router.TryAcquireReadyReadConnection(Slot, RespireReadFrom.Replica, canceled.Token))
            .Throws<OperationCanceledException>();
        // The throwing call took no ticket: the rotation continues from the first read.
        var second = router.TryAcquireReadyReadConnection(Slot, RespireReadFrom.Replica, default)!;
        await Assert.That(second.Port).IsNotEqualTo(first.Port);
    }

    [Test]
    [Arguments(RespireReadFrom.Replica)]
    [Arguments(RespireReadFrom.ReplicaPreferred)]
    [Arguments(RespireReadFrom.PrimaryPreferred)]
    public async Task PublicReadsReturnTheSelectedRolesValue(RespireReadFrom readFrom)
    {
        await using var cluster = await ReplicatedCluster.StartAsync(replicas: 1);
        await cluster.WarmReplicasAsync();
        var reads = cluster.Client.WithReadFrom(readFrom);
        var expected = readFrom == RespireReadFrom.PrimaryPreferred ? "primary" : "replica-0";

        for (var i = 0; i < 3; i++)
        {
            await Assert.That(await reads.GetStringAsync(Key, cluster.Timeout)).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task ReplicaMovedReplyIsReplayedOnTheReplicaRoute()
    {
        await using var cluster = await ReplicatedCluster.StartAsync(replicas: 1);
        await cluster.WarmReplicasAsync();
        var moved = 0;
        cluster.ReplicaGetOverride = () => Interlocked.Exchange(ref moved, 1) == 0
            ? Encoding.ASCII.GetBytes($"-MOVED {Slot} 127.0.0.1:{cluster.Primary.Port}\r\n")
            : null;

        var value = await cluster.Client.WithReadFrom(RespireReadFrom.Replica).GetStringAsync(Key, cluster.Timeout);

        await Assert.That(value).IsEqualTo("replica-0");
        await Assert.That(cluster.Replicas[0].ReceivedCommands.Count(command => command == "GET ready")).IsEqualTo(2);
        await Assert.That(cluster.Primary.ReceivedCommands.Count(command => command == "GET ready")).IsEqualTo(0);
    }

    [Test]
    public async Task LoadingReplicaFallsBackToThePrimaryForReplicaPreferred()
    {
        await using var cluster = await ReplicatedCluster.StartAsync(replicas: 1);
        await cluster.WarmReplicasAsync();
        cluster.ReplicaGetOverride = static () => "-LOADING Redis is loading the dataset in memory\r\n"u8.ToArray();

        var value = await cluster.Client.WithReadFrom(RespireReadFrom.ReplicaPreferred).GetStringAsync(Key, cluster.Timeout);

        await Assert.That(value).IsEqualTo("primary");
        await Assert.That(cluster.Replicas[0].ReceivedCommands.Count(command => command == "GET ready")).IsEqualTo(1);
    }

    [Test]
    public async Task LoadingPrimaryFallsBackToTheReplicaForPrimaryPreferred()
    {
        await using var cluster = await ReplicatedCluster.StartAsync(replicas: 1);
        await cluster.WarmReplicasAsync();
        cluster.PrimaryGetOverride = static () => "-LOADING Redis is loading the dataset in memory\r\n"u8.ToArray();

        var value = await cluster.Client.WithReadFrom(RespireReadFrom.PrimaryPreferred).GetStringAsync(Key, cluster.Timeout);

        await Assert.That(value).IsEqualTo("replica-0");
        await Assert.That(cluster.Primary.ReceivedCommands.Count(command => command == "GET ready")).IsEqualTo(1);
    }

    [Test]
    public async Task RoleFallbackSpendsTheRemainingCommandTimeout()
    {
        // Each role answers after 1.3 s. Against a 2 s CommandTimeout, the primary reply lands
        // after the shared deadline but inside a fresh one, so success means the replay restarted it.
        await using var cluster = await ReplicatedCluster.StartAsync(replicas: 1, commandTimeout: TimeSpan.FromSeconds(2));
        await cluster.WarmReplicasAsync();
        cluster.ReplicaGetOverride = static () => "-LOADING Redis is loading the dataset in memory\r\n"u8.ToArray();
        cluster.Replicas[0].DelayCommand("GET ready", 1300);
        cluster.Primary.DelayCommand("GET ready", 1300);

        await Assert.That(async () =>
            await cluster.Client.WithReadFrom(RespireReadFrom.ReplicaPreferred).GetStringAsync(Key, cluster.Timeout))
            .Throws<RespireTimeoutException>();
        await Assert.That(cluster.Replicas[0].ReceivedCommands.Count(command => command == "GET ready")).IsEqualTo(1);
    }

    [Test]
    public async Task StrictReplicaReadDoesNotFollowAskToThePrimary()
    {
        await using var cluster = await ReplicatedCluster.StartAsync(replicas: 1);
        await cluster.WarmReplicasAsync();
        cluster.ReplicaGetOverride = () => Encoding.ASCII.GetBytes($"-ASK {Slot} 127.0.0.1:{cluster.Primary.Port}\r\n");

        var error = await Assert.That(async () =>
            await cluster.Client.WithReadFrom(RespireReadFrom.Replica).GetStringAsync(Key, cluster.Timeout))
            .Throws<RespireConnectionException>();

        await Assert.That(error!.InnerException).IsTypeOf<RespireServerException>();
        await Assert.That(cluster.Primary.ReceivedCommands.Count(command => command == "GET ready")).IsEqualTo(0);
    }

    private sealed class ReplicatedCluster : IAsyncDisposable
    {
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(10));

        private ReplicatedCluster(int replicas)
        {
            Primary = Server("primary", replica: false);
            Replicas = Enumerable.Range(0, replicas).Select(index => Server($"replica-{index}", replica: true)).ToArray();
            var topology = new StringBuilder($"*1\r\n*{3 + replicas}\r\n:0\r\n:16383\r\n");

            foreach (var server in Replicas.Prepend(Primary))
            {
                topology.Append($"*2\r\n$9\r\n127.0.0.1\r\n:{server.Port}\r\n");
            }

            Topology = Encoding.ASCII.GetBytes(topology.ToString());
        }

        public FakeRespServer Primary
        {
            get;
        }

        public FakeRespServer[] Replicas
        {
            get;
        }

        public RespireClient Client
        {
            get; private set;
        } = null!;

        public ClusterRouter Router => Client.Core.Cluster!;

        public CancellationToken Timeout => _timeout.Token;

        public Func<byte[]?>? ReplicaGetOverride
        {
            get; set;
        }

        public Func<byte[]?>? PrimaryGetOverride
        {
            get; set;
        }

        private byte[] Topology
        {
            get;
        }

        public static async Task<ReplicatedCluster> StartAsync(int replicas, TimeSpan? latencyTolerance = null,
            TimeSpan? commandTimeout = null)
        {
            var cluster = new ReplicatedCluster(replicas);
            cluster.Client = await RespireClient.ConnectAsync(new RespireOptions
            {
                Endpoints = [new("127.0.0.1", cluster.Primary.Port)],
                UseCluster = true,
                Protocol = RespireProtocol.Resp2,
                Connections = 1,
                ThreadPoolMonitoring = false,
                ClusterTopologyRefreshInterval = null,
                ReplicaLatencyTolerance = latencyTolerance,
                CommandTimeout = commandTimeout ?? TimeSpan.FromSeconds(10),
            });
            return cluster;
        }

        // The selector discovers the replica routes and connects one candidate per read.
        public async Task WarmReplicasAsync()
        {
            for (var i = 0; i < Replicas.Length * 2; i++)
            {
                await Router.GetReadConnectionAsync(Slot, RespireReadFrom.Replica, Timeout, observation: default);
            }

            foreach (var node in Router.RoutingSnapshot[Slot].Replicas!.Nodes)
            {
                await node.EnsureConnectedAsync(Timeout);
            }
        }

        private FakeRespServer Server(string value, bool replica)
        {
            var server = new FakeRespServer(8, FakeRespServer.OkReply);
            var bulk = Encoding.ASCII.GetBytes($"${value.Length}\r\n{value}\r\n");
            server.ReplyOverride = (_, command) => command switch
            {
                "CLUSTER SLOTS" => Topology,
                "GET ready" when (replica ? ReplicaGetOverride : PrimaryGetOverride)?.Invoke() is { } reply => reply,
                "GET ready" => bulk,
                "PING" => FakeRespServer.PongReply,
                _ => null,
            };
            return server;
        }

        public async ValueTask DisposeAsync()
        {
            if (Client is not null)
            {
                await Client.DisposeAsync();
            }

            await Primary.DisposeAsync();

            foreach (var replica in Replicas)
            {
                await replica.DisposeAsync();
            }

            _timeout.Dispose();
        }
    }
}
