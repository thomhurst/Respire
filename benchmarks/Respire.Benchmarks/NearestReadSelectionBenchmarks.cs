using BenchmarkDotNet.Attributes;
using Respire.Internal;
using Respire.Networking;

namespace Respire.Benchmarks;

/// <summary>
/// Warm <see cref="RespireReadFrom.Nearest"/> connection selection through the standalone router (primary and
/// one replica) and the Cluster router, with and without a latency band. Each case samples latency, checks
/// connection failures and pending probes, and ranks the candidates. Start infra/response-routing.sh in a
/// Redis container that publishes ports 19580-19583, or on the host network as the performance gate does.
/// </summary>
[MemoryDiagnoser]
public class NearestReadSelectionBenchmarks
{
    private const int StandalonePrimaryPort = 19580;
    private const int StandaloneReplicaPort = 19581;
    private const int ClusterPort = 19583;
    private RespireClient _client = null!;

    [Params("Standalone", "Cluster")]
    public string Route
    {
        get; set;
    } = "Standalone";

    [Params(false, true)]
    public bool LatencyBand
    {
        get; set;
    }

    [GlobalSetup]
    public async Task Setup()
    {
        var options = Route switch
        {
            "Standalone" => new RespireOptions
            {
                Endpoints = [new("127.0.0.1", StandalonePrimaryPort)],
                ReplicaEndpoints = [new("127.0.0.1", StandaloneReplicaPort)],
                ReplicaRefreshInterval = TimeSpan.FromHours(1),
            },
            "Cluster" => new RespireOptions { Endpoints = [new("127.0.0.1", ClusterPort)], UseCluster = true },
            _ => throw new InvalidOperationException($"Unknown route {Route}."),
        };
        _client = await RespireClient.ConnectAsync(options with
        {
            Connections = 1,
            ThreadPoolMonitoring = false,
            // A wide band keeps every local candidate eligible, so the band path ranks all of them.
            ReplicaLatencyTolerance = LatencyBand ? TimeSpan.FromSeconds(1) : null,
        }).ConfigureAwait(false);

        // The first selections start latency probes. Let them answer so measured selections reuse warm samples.
        var ports = new HashSet<int>();

        for (var attempt = 0; attempt < 200; attempt++)
        {
            ports.Add(await Select().ConfigureAwait(false));
            await Task.Delay(5).ConfigureAwait(false);
        }

        int[] expected = Route == "Cluster" ? [ClusterPort] : [StandalonePrimaryPort, StandaloneReplicaPort];

        // The wide band rotates across every in-band candidate, so a standalone band case that never
        // reaches the replica would measure one candidate instead of the primary-and-replica route.
        var requireAll = Route == "Standalone" && LatencyBand;

        if (!ports.IsSubsetOf(expected) || ports.Count == 0 || (requireAll && !ports.SetEquals(expected)))
        {
            throw new InvalidOperationException($"Nearest selection returned unexpected ports: {string.Join(',', ports)}.");
        }
    }

    [Benchmark]
    public ValueTask<int> Select()
    {
        var pending = Route == "Cluster"
            ? _client.Core.Cluster!.GetReadConnectionAsync(0, RespireReadFrom.Nearest, default, observation: default)
            : _client.Core.ReadRouter.GetConnectionAsync(RespireReadFrom.Nearest, default, observation: default);

        // Once per probe interval a selection waits for its connection's PING reply; every other one completes synchronously.
        if (pending.IsCompletedSuccessfully)
        {
#pragma warning disable RESP009 // The completion check above guarantees a synchronous result.
            return new(pending.GetAwaiter().GetResult().Port);
#pragma warning restore RESP009
        }

        return AwaitPortAsync(pending);
    }

    private static async ValueTask<int> AwaitPortAsync(ValueTask<RespireConnection> pending)
        => (await pending.ConfigureAwait(false)).Port;

    [GlobalCleanup]
    public async Task Cleanup()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
        }
    }
}
