using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using StackExchange.Redis;

namespace Respire.ComparisonBenchmarks;

/// <summary>
/// Compares Respire client-cache hits with ordinary server reads from Respire and
/// StackExchange.Redis. These methods always use uncached network-read baselines;
/// ClientCacheComparisonBenchmarks separately compares both clients' local hits on 4.0.
/// </summary>
/// <remarks>
/// Both clients use RESP3, and setup verifies the negotiated protocol. Each BenchmarkDotNet process
/// connects only the client it measures. Methods that decode a reply await it inside an
/// <c>async ValueTask</c> wrapper on both clients; a synchronously completed cache hit allocates
/// no wrapper.
/// </remarks>
[MemoryDiagnoser]
[OperationsPerSecond]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class ClientSideCachingBenchmarks
{
    private const string HashField = "field";
    private const string Value = "Hello, client cache!";

    private BenchmarkServer _server = null!;
    private RespireClient _respire = null!;
    private RespireClient _respireCached = null!;
    private ConnectionMultiplexer _stackExchange = null!;
    private IDatabase _stackExchangeDb = null!;

    private string ExistingKey
    {
        get;
    }

    private string MissingKey
    {
        get;
    }

    private string HashKey
    {
        get;
    }

    public ClientSideCachingBenchmarks()
    {
        var prefix = $"respire:benchmark:client-cache:{Guid.NewGuid():N}";
        ExistingKey = $"{prefix}:existing";
        MissingKey = $"{prefix}:missing";
        HashKey = $"{prefix}:hash";
    }

    // Every StackExchange_* benchmark must be listed here; the untargeted setup connects Respire.
    [GlobalSetup(Targets = [
        nameof(StackExchange_Get_ServerRead), nameof(StackExchange_GetMissing_ServerRead),
        nameof(StackExchange_HGet_ServerRead), nameof(StackExchange_Exists_ServerRead),
    ])]
    public async Task SetupStackExchange()
    {
        _server = await BenchmarkServer.StartAsync();
        _stackExchange = await ConnectionMultiplexer.ConnectAsync(_server.CreateStackExchangeOptions());
        _stackExchangeDb = _stackExchange.GetDatabase();
        await BenchmarkServer.RequireResp3Async(_stackExchangeDb);

        await _stackExchangeDb.StringSetAsync(ExistingKey, Value);
        await _stackExchangeDb.KeyDeleteAsync(MissingKey);
        await _stackExchangeDb.HashSetAsync(HashKey, HashField, Value);

        if (await StackExchange_Get_ServerRead() != Value ||
            await StackExchange_GetMissing_ServerRead() is not null ||
            await StackExchange_HGet_ServerRead() != Value)
        {
            throw new InvalidOperationException("StackExchange.Redis did not read the seeded benchmark values.");
        }
    }

    [GlobalSetup]
    public async Task SetupRespire()
    {
        _server = await BenchmarkServer.StartAsync();
        var options = _server.CreateRespireOptions();
        _respire = await RespireClient.ConnectAsync(options);
        _respireCached = await RespireClient.ConnectAsync(options with { ClientSideCache = new() });
        await BenchmarkServer.RequireResp3Async(_respire);
        await BenchmarkServer.RequireResp3Async(_respireCached);

        await _respire.SetAsync(ExistingKey, Value);
        await _respire.DeleteAsync(MissingKey);
        await _respire.Hashes.SetAsync(HashKey, HashField, Value);

        if (await Respire_Get_ServerRead() != Value ||
            await Respire_GetMissing_ServerRead() is not null ||
            await Respire_HGet_ServerRead() != Value)
        {
            throw new InvalidOperationException("Respire did not read the seeded benchmark values.");
        }

        await _respireCached.GetStringAsync(ExistingKey);
        await _respireCached.GetStringAsync(MissingKey);
        await _respireCached.Hashes.GetStringAsync(HashKey, HashField);
        await _respireCached.ExistsAsync(ExistingKey);

        // Verify every measured cached operation takes its local-hit path before timing starts.
        await _respireCached.GetStringAsync(ExistingKey);
        await _respireCached.GetStringAsync(MissingKey);
        await _respireCached.Hashes.GetStringAsync(HashKey, HashField);
        await _respireCached.ExistsAsync(ExistingKey);

        if (_respireCached.ClientSideCache?.GetStatistics().Hits != 4)
        {
            throw new InvalidOperationException("Failed to prime Respire client-cache benchmark entries.");
        }
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        if (_stackExchange is not null)
        {
            await _stackExchangeDb.KeyDeleteAsync([ExistingKey, MissingKey, HashKey]);
            await _stackExchange.DisposeAsync();
        }

        if (_respire is not null)
        {
            await _respire.DeleteAsync(ExistingKey, MissingKey, HashKey);
            await _respire.DisposeAsync();
            await _respireCached.DisposeAsync();
        }

        await _server.DisposeAsync();
    }

    // Existing GET: optimized per-key value-cache path.

    [Benchmark(Baseline = true), BenchmarkCategory("GET hot")]
    public async ValueTask<string?> StackExchange_Get_ServerRead() =>
        await _stackExchangeDb.StringGetAsync(ExistingKey);

    [Benchmark, BenchmarkCategory("GET hot")]
    public async ValueTask<string?> Respire_Get_ServerRead() => await _respire.GetStringAsync(ExistingKey);

    [Benchmark, BenchmarkCategory("GET hot")]
    public async ValueTask<string?> Respire_Get_ClientCacheHit() => await _respireCached.GetStringAsync(ExistingKey);

    // Missing GET: negative-cache path.

    [Benchmark(Baseline = true), BenchmarkCategory("GET missing hot")]
    public async ValueTask<string?> StackExchange_GetMissing_ServerRead() =>
        await _stackExchangeDb.StringGetAsync(MissingKey);

    [Benchmark, BenchmarkCategory("GET missing hot")]
    public async ValueTask<string?> Respire_GetMissing_ServerRead() => await _respire.GetStringAsync(MissingKey);

    [Benchmark, BenchmarkCategory("GET missing hot")]
    public async ValueTask<string?> Respire_GetMissing_ClientCacheHit() => await _respireCached.GetStringAsync(MissingKey);

    // HGET: canonical command-query cache path.

    [Benchmark(Baseline = true), BenchmarkCategory("HGET hot")]
    public async ValueTask<string?> StackExchange_HGet_ServerRead() =>
        await _stackExchangeDb.HashGetAsync(HashKey, HashField);

    [Benchmark, BenchmarkCategory("HGET hot")]
    public async ValueTask<string?> Respire_HGet_ServerRead() => await _respire.Hashes.GetStringAsync(HashKey, HashField);

    [Benchmark, BenchmarkCategory("HGET hot")]
    public async ValueTask<string?> Respire_HGet_ClientCacheHit() =>
        await _respireCached.Hashes.GetStringAsync(HashKey, HashField);

    // EXISTS: cached scalar response path without string materialization.

    [Benchmark(Baseline = true), BenchmarkCategory("EXISTS hot")]
    public Task<bool> StackExchange_Exists_ServerRead() => _stackExchangeDb.KeyExistsAsync(ExistingKey);

    [Benchmark, BenchmarkCategory("EXISTS hot")]
    public ValueTask<bool> Respire_Exists_ServerRead() => _respire.ExistsAsync(ExistingKey);

    [Benchmark, BenchmarkCategory("EXISTS hot")]
    public ValueTask<bool> Respire_Exists_ClientCacheHit() => _respireCached.ExistsAsync(ExistingKey);
}
