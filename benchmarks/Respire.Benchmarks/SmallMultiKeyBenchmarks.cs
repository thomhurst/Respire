using BenchmarkDotNet.Attributes;
using DotNet.Testcontainers.Containers;

namespace Respire.Benchmarks;

/// <summary>Small standalone MGET, HMGET, HDEL, MSET and HSET calls through the public facets.</summary>
[MemoryDiagnoser]
public class SmallMultiKeyBenchmarks
{
    private const string Value = "benchmark-value";

    private IContainer? _container;
    private RespireClient _client = null!;
    private readonly RespireKey[] _keys = ["small-multi:one", "small-multi:two"];
    private readonly RespireKey[] _fourKeys = ["small-multi:one", "small-multi:two", "small-multi:three", "small-multi:four"];
    private readonly RespireKey _hash = "small-multi:hash";
    private readonly string[] _fields = ["one", "two"];
    private readonly string[] _missingFields = ["absent-one", "absent-two"];
    private (RespireKey Key, RespireValue Value)[] _pairs = null!;
    private (string Field, RespireValue Value)[] _fieldPairs = null!;

    [GlobalSetup]
    public async Task Setup()
    {
        var host = Environment.GetEnvironmentVariable("REDIS_HOST");
        var port = int.TryParse(Environment.GetEnvironmentVariable("REDIS_PORT"), out var configuredPort) ? configuredPort : 6379;

        if (string.IsNullOrEmpty(host))
        {
            _container = BenchmarkRedisServer.Build();
            await _container.StartAsync();
            host = _container.Hostname;
            port = _container.GetMappedPublicPort(6379);
        }

        _client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = { new RespireEndpoint(host, port) },
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            MaintenanceNotifications = RespireMaintenanceNotificationMode.Disabled,
        });

        _pairs = [(_keys[0], Value), (_keys[1], Value)];
        _fieldPairs = [(_fields[0], Value), (_fields[1], Value)];

        if (!await SetManyTwo() || await HashSetTwo() < 0
            || !await _client.Strings.SetManyAsync([(_fourKeys[2], Value), (_fourKeys[3], Value)]))
        {
            throw new InvalidOperationException("Seed writes failed.");
        }

        if ((await GetManyTwo()).Any(value => value != Value) || (await GetManyFour()).Any(value => value != Value)
            || (await HashGetManyTwo()).Any(value => value != Value) || await HashRemoveTwoMissing() != 0)
        {
            throw new InvalidOperationException("Small multi-key fixture did not preserve all replies.");
        }
    }

    [Benchmark]
    public ValueTask<string?[]> GetManyTwo() => _client.Strings.GetManyAsync(_keys);

    [Benchmark]
    public ValueTask<string?[]> GetManyFour() => _client.Strings.GetManyAsync(_fourKeys);

    [Benchmark]
    public ValueTask<string?[]> HashGetManyTwo() => _client.Hashes.GetManyAsync(_hash, _fields);

    // Missing fields keep the hash unchanged, so every iteration sends the same HDEL.
    [Benchmark]
    public ValueTask<long> HashRemoveTwoMissing() => _client.Hashes.RemoveAsync(_hash, _missingFields);

    [Benchmark]
    public ValueTask<bool> SetManyTwo() => _client.Strings.SetManyAsync(_pairs);

    [Benchmark]
    public ValueTask<long> HashSetTwo() => _client.Hashes.SetAsync(_hash, _fieldPairs);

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
