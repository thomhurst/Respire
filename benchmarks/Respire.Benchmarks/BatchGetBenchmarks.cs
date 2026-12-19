using BenchmarkDotNet.Attributes;
using DotNet.Testcontainers.Containers;

namespace Respire.Benchmarks;

/// <summary>Per-command cost of a 200-command standalone batch of string and binary GETs.</summary>
[MemoryDiagnoser]
public class BatchGetBenchmarks
{
    private const int BatchSize = 200;
    private const string Key = "bench:batch-get";

    private IContainer? _container;
    private RespireClient _client = null!;
    private readonly RespirePending<string?>[] _strings = new RespirePending<string?>[BatchSize];
    private readonly RespirePending<byte[]?>[] _bytes = new RespirePending<byte[]?>[BatchSize];

    [GlobalSetup]
    public async Task Setup()
    {
        var host = Environment.GetEnvironmentVariable("REDIS_HOST");
        var port = int.TryParse(Environment.GetEnvironmentVariable("REDIS_PORT"), out var configuredPort)
            ? configuredPort : 6379;

        if (string.IsNullOrEmpty(host))
        {
            _container = BenchmarkRedisServer.Build();
            await _container.StartAsync();
            host = "127.0.0.1";
            port = _container.GetMappedPublicPort(6379);
        }

        _client = await RespireClient.ConnectAsync($"{host}:{port}");
        await _client.SetAsync(Key, "value");

        if (await GetStringBatch() != "value" || (await GetBytesBatch())?.Length != 5)
        {
            throw new InvalidOperationException("A batched GET did not return the seeded value.");
        }
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public async Task<string?> GetStringBatch()
    {
        await using var batch = _client.CreateBatch();

        for (var i = 0; i < BatchSize; i++)
        {
            _strings[i] = batch.Strings.GetString(Key);
        }

        await batch.ExecuteAsync();
        string? result = null;

        for (var i = 0; i < BatchSize; i++)
        {
            result = _strings[i].Result;
        }

        return result;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public async Task<byte[]?> GetBytesBatch()
    {
        await using var batch = _client.CreateBatch();

        for (var i = 0; i < BatchSize; i++)
        {
            _bytes[i] = batch.Strings.GetBytes(Key);
        }

        await batch.ExecuteAsync();
        byte[]? result = null;

        for (var i = 0; i < BatchSize; i++)
        {
            result = _bytes[i].Result;
        }

        return result;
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
