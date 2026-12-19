using System.Diagnostics;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Respire.Internal;
using Respire.Networking;

namespace Respire.Benchmarks;

/// <summary>
/// Validated standalone replica routes and actual reads, with primary controls, for one replica on one
/// connection, two replicas on one connection each, and one replica on two connections.
/// </summary>
[MemoryDiagnoser]
[ThreadingDiagnoser]
public class StandaloneReplicaRoutingBenchmarks
{
    private readonly RespireKey _key = "standalone-replica:read";
    private readonly string _payload = new('x', 32);
    private readonly Task<string?>[] _reads = new Task<string?>[50];
    private readonly Process _process = Process.GetCurrentProcess();
    private RespireClient _client = null!;
    private IRespireClient _replica = null!;
    private RespireClient _twoReplicaClient = null!;
    private IRespireClient _twoReplicas = null!;
    private RespireClient _twoConnectionClient = null!;
    private IRespireClient _twoConnections = null!;
    private int _primaryPort;
    private int _replicaPort;
    private int _secondReplicaPort;
    private TimeSpan _cpuAt;
    private long _startedAt;
    private long _operations;
    private string? _operation;

    [GlobalSetup]
    public async Task Setup()
    {
        var host = Environment.GetEnvironmentVariable("REDIS_HOST") ?? "127.0.0.1";
        _primaryPort = int.TryParse(Environment.GetEnvironmentVariable("REDIS_PORT"), out var port) ? port : 6380;
        _replicaPort = int.TryParse(Environment.GetEnvironmentVariable("REDIS_REPLICA_PORT"), out port) ? port : 6381;
        _secondReplicaPort = int.TryParse(Environment.GetEnvironmentVariable("REDIS_SECOND_REPLICA_PORT"), out port) ? port : 6382;
        _client = await ConnectAsync(host, [_replicaPort], connections: 1).ConfigureAwait(false);
        _replica = _client.WithReadFrom(RespireReadFrom.Replica);
        _twoReplicaClient = await ConnectAsync(host, [_replicaPort, _secondReplicaPort], connections: 1).ConfigureAwait(false);
        _twoReplicas = _twoReplicaClient.WithReadFrom(RespireReadFrom.Replica);
        _twoConnectionClient = await ConnectAsync(host, [_replicaPort], connections: 2).ConfigureAwait(false);
        _twoConnections = _twoConnectionClient.WithReadFrom(RespireReadFrom.Replica);

        if (RespireTelemetry.IsOperationEnabled("GET"))
        {
            throw new InvalidOperationException("Standalone replica benchmarks require uninstrumented dispatch.");
        }

        if (!await _client.SetAsync(_key, _payload).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Failed to initialize the replica benchmark payload.");
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await WaitForReplicaAsync(_replica, deadline.Token).ConfigureAwait(false);
        await WaitForReplicaAsync(_twoConnections, deadline.Token).ConfigureAwait(false);

        // The two-replica client spreads reads across both servers, so one matching read does not show
        // that the second replica has the payload. Wait on that replica alone.
        var secondReplicaClient = await ConnectAsync(host, [_secondReplicaPort], connections: 1).ConfigureAwait(false);

        await using (secondReplicaClient.ConfigureAwait(false))
        {
            await WaitForReplicaAsync(secondReplicaClient.WithReadFrom(RespireReadFrom.Replica), deadline.Token).ConfigureAwait(false);
        }

        for (var i = 0; i < 50; i++)
        {
            if (await _client.GetStringAsync(_key).ConfigureAwait(false) != _payload
                || await _replica.GetStringAsync(_key).ConfigureAwait(false) != _payload
                || await _twoReplicas.GetStringAsync(_key).ConfigureAwait(false) != _payload
                || await _twoConnections.GetStringAsync(_key).ConfigureAwait(false) != _payload
                || PreparedReplicaRoute() != _replicaPort || PreparedPrimaryRoute() != _primaryPort
                || await PreparedTwoConnectionReplicaRoute().ConfigureAwait(false) != _replicaPort)
            {
                throw new InvalidOperationException("A standalone read selected the wrong role or returned a wrong reply.");
            }
        }

        // Reads take one round-robin ticket each, so consecutive selections alternate replicas.
        var twoReplicaPorts = new HashSet<int>();

        for (var i = 0; i < 4; i++)
        {
            twoReplicaPorts.Add(await PreparedTwoReplicaRoute().ConfigureAwait(false));
        }

        if (!twoReplicaPorts.SetEquals([_replicaPort, _secondReplicaPort]))
        {
            throw new InvalidOperationException("Two-replica selection did not use both replicas.");
        }

        if ((await ReplicaStringConcurrent50().ConfigureAwait(false)).Any(value => value != _payload)
            || (await PrimaryStringConcurrent50().ConfigureAwait(false)).Any(value => value != _payload))
        {
            throw new InvalidOperationException("A concurrent standalone read returned a wrong reply.");
        }

        _operation = null;
        _operations = 0;
        _process.Refresh();
        _cpuAt = _process.TotalProcessorTime;
        _startedAt = Stopwatch.GetTimestamp();
    }

    [Benchmark]
    public int PreparedReplicaRoute()
    {
        Count(nameof(PreparedReplicaRoute), 1);
        return PreparedRoute(RespireReadFrom.Replica, _replicaPort);
    }

    [Benchmark]
    public int PreparedPrimaryRoute()
    {
        Count(nameof(PreparedPrimaryRoute), 1);
        return PreparedRoute(RespireReadFrom.Primary, _primaryPort);
    }

    // On a build where these topologies have no synchronous ready path, selection may
    // complete asynchronously. Await it then, so one fixture measures both builds.
    [Benchmark]
    public ValueTask<int> PreparedTwoReplicaRoute()
    {
        Count(nameof(PreparedTwoReplicaRoute), 1);
        return PreparedReplicaRoute(_twoReplicaClient);
    }

    [Benchmark]
    public ValueTask<int> PreparedTwoConnectionReplicaRoute()
    {
        Count(nameof(PreparedTwoConnectionReplicaRoute), 1);
        return PreparedReplicaRoute(_twoConnectionClient);
    }

    private ValueTask<int> PreparedReplicaRoute(RespireClient client)
    {
        var pending = client.Core.ReadRouter.GetConnectionAsync(RespireReadFrom.Replica, default, observation: default);

        if (!pending.IsCompletedSuccessfully)
        {
            return AwaitReplicaRouteAsync(pending);
        }

#pragma warning disable RESP009 // The completion check above guarantees this result is available without blocking.
        return new(ReplicaPort(pending.GetAwaiter().GetResult()));
#pragma warning restore RESP009
    }

    private async ValueTask<int> AwaitReplicaRouteAsync(ValueTask<RespireConnection> pending) =>
        ReplicaPort(await pending.ConfigureAwait(false));

    private int ReplicaPort(RespireConnection connection)
    {
        if (connection.Port != _replicaPort && connection.Port != _secondReplicaPort)
        {
            throw new InvalidOperationException("A prepared standalone selection chose the wrong role.");
        }

        return connection.Port;
    }

    private int PreparedRoute(RespireReadFrom policy, int expectedPort)
    {
        var pending = _client.Core.ReadRouter.GetConnectionAsync(policy, default, observation: default);

        if (!pending.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("A prepared standalone selection did not complete synchronously.");
        }

#pragma warning disable RESP009 // The completion check above guarantees synchronous prepared-route selection.
        var connection = pending.GetAwaiter().GetResult();

#pragma warning restore RESP009
        if (connection.Port != expectedPort)
        {
            throw new InvalidOperationException("A prepared standalone selection chose the wrong role.");
        }

        return connection.Port;
    }

    [Benchmark]
    public ValueTask<string?> ReplicaStringSingle()
    {
        Count(nameof(ReplicaStringSingle), 1);
        return _replica.GetStringAsync(_key);
    }

    [Benchmark]
    public ValueTask<string?> PrimaryStringSingle()
    {
        Count(nameof(PrimaryStringSingle), 1);
        return _client.GetStringAsync(_key);
    }

    [Benchmark]
    public ValueTask<string?> TwoReplicaStringSingle()
    {
        Count(nameof(TwoReplicaStringSingle), 1);
        return _twoReplicas.GetStringAsync(_key);
    }

    [Benchmark]
    public ValueTask<string?> TwoConnectionReplicaStringSingle()
    {
        Count(nameof(TwoConnectionReplicaStringSingle), 1);
        return _twoConnections.GetStringAsync(_key);
    }

    [Benchmark(OperationsPerInvoke = 50)]
    public Task<string?[]> ReplicaStringConcurrent50()
    {
        Count(nameof(ReplicaStringConcurrent50), 50);

        for (var i = 0; i < _reads.Length; i++)
        {
            _reads[i] = _replica.GetStringAsync(_key).AsTask();
        }

        return Task.WhenAll(_reads);
    }

    [Benchmark(OperationsPerInvoke = 50)]
    public Task<string?[]> PrimaryStringConcurrent50()
    {
        Count(nameof(PrimaryStringConcurrent50), 50);

        for (var i = 0; i < _reads.Length; i++)
        {
            _reads[i] = _client.GetStringAsync(_key).AsTask();
        }

        return Task.WhenAll(_reads);
    }

    private ValueTask<RespireClient> ConnectAsync(string host, int[] replicaPorts, int connections) =>
        RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = [new(host, _primaryPort)],
            ReplicaEndpoints = [.. replicaPorts.Select(replicaPort => new RespireEndpoint(host, replicaPort))],
            Protocol = RespireProtocol.Resp2,
            Connections = connections,
            ThreadPoolMonitoring = false,
            // These cases isolate prepared reads. Expiry/revalidation is covered by routing tests.
            ReplicaRefreshInterval = TimeSpan.FromHours(1),
        });

    private async Task WaitForReplicaAsync(IRespireClient replica, CancellationToken cancellationToken)
    {
        while (await replica.GetStringAsync(_key, cancellationToken).ConfigureAwait(false) != _payload)
        {
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        }
    }

    private void Count(string operation, int count)
    {
        _operation = operation;
        _operations += count;
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _process.Refresh();
        // Raw per-launch counters include calibration, warmup and completion work, not server CPU.
        Console.WriteLine("STANDALONE_REPLICA_PROCESS_METRICS " + JsonSerializer.Serialize(new
        {
            operation = _operation,
            operations = _operations,
            cpuMilliseconds = (_process.TotalProcessorTime - _cpuAt).TotalMilliseconds,
            elapsedSeconds = Stopwatch.GetElapsedTime(_startedAt).TotalSeconds,
        }));

        try
        {
            foreach (var client in new[] { _client, _twoReplicaClient, _twoConnectionClient })
            {
                if (client is not null)
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally { _process.Dispose(); }
    }
}
