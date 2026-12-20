using BenchmarkDotNet.Attributes;
using DotNet.Testcontainers.Containers;

namespace Respire.Benchmarks;

/// <summary>A watched transaction committed under client-evaluated numeric conditions.</summary>
/// <remarks>
/// Each commit opens a watched transaction, queues one SET and commits it under
/// <see cref="GuardCount"/> numeric conditions, so the cost includes WATCH, the condition reads and EXEC.
/// </remarks>
[MemoryDiagnoser]
public class GuardedTransactionBenchmarks
{
    private readonly RespireKey _output = "guarded:output";
    private IContainer? _container;
    private RespireClient _client = null!;
    private RespireCondition[] _conditions = [];

    [Params(1, 4)]
    public int GuardCount
    {
        get; set;
    }

    [GlobalSetup]
    public async Task Setup()
    {
        var host = Environment.GetEnvironmentVariable("REDIS_HOST");
        var port = int.TryParse(Environment.GetEnvironmentVariable("REDIS_PORT"), out var configuredPort) ? configuredPort : 6379;

        if (string.IsNullOrEmpty(host))
        {
            _container = BenchmarkRedisServer.Build();
            await _container.StartAsync();
            host = "127.0.0.1";
            port = _container.GetMappedPublicPort(6379);
        }

        _client = await RespireClient.ConnectAsync($"{host}:{port}");
        _conditions = new RespireCondition[GuardCount];

        for (var index = 0; index < GuardCount; index++)
        {
            RespireKey key = "guarded:counter:" + index;
            await _client.SetAsync(key, "5");
            _conditions[index] = RespireCondition.NumberIs(key, RespireComparison.LessThan, 10);
        }

        if (!await CommitGuarded())
        {
            throw new InvalidOperationException("The guarded transaction did not commit.");
        }
    }

    [Benchmark]
    public async Task<bool> CommitGuarded()
    {
        await using var transaction = await _client.CreateTransactionAsync(_output);
        transaction.Set(_output, "value");
        return await transaction.CommitAsync(_conditions);
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync();
        }

        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}
