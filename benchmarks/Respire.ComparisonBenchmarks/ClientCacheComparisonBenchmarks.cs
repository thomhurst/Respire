#if STACKEXCHANGE_REDIS_V4
using BenchmarkDotNet.Attributes;
using StackExchange.Redis;
using StackExchange.Redis.Caching;

namespace Respire.ComparisonBenchmarks;

/// <summary>Like-for-like string GET cache hits using the 4.0 ValueTask API.</summary>
/// <remarks>
/// Each process connects only the measured client. Setup uses a short-lived control connection
/// from the same library to seed the key and read Redis GET counters, and disposes it before timing.
/// </remarks>
[MemoryDiagnoser]
public class ClientCacheComparisonBenchmarks
{
    private BenchmarkServer _server = null!;
    private RespireClient _respire = null!;
    private ConnectionMultiplexer _stackExchange = null!;
    private IDatabase _cachedDb = null!;
    private readonly string _prefix = $"respire:benchmark:cache-comparison:{Guid.NewGuid():N}:";
    private string _key = null!;
    private readonly string _value = "Hello, client cache!";

    [Params(false, true)]
    public bool Missing
    {
        get; set;
    }

    [GlobalSetup(Target = nameof(StackExchange_Get_ClientCacheHit))]
    public async Task SetupStackExchange()
    {
        _server = await BenchmarkServer.StartAsync();
        _key = _prefix + "key";
        var controlOptions = ConfigurationOptions.Parse(_server.Endpoint);
        controlOptions.AllowAdmin = true; // INFO commandstats is a setup-only validation probe.
        await using var control = await ConnectionMultiplexer.ConnectAsync(controlOptions);
        var controlDb = control.GetDatabase();

        if (!Missing)
        {
            await controlDb.StringSetAsync(_key, _value);
        }

        // Both caches use bounded storage, RESP3 broadcast tracking and a long local
        // lifetime so this measures steady hits rather than periodic expiration. Since
        // 4.0.0-rc1, prefixes alone select per-client tracking, so name the mode.
        var options = _server.CreateStackExchangeOptions();
        options.ClientCache = new CacheOptions
        {
            TrackingMode = CacheTrackingMode.Broadcast,
            Prefixes = [_prefix],
            MaxBytes = 64L * 1024 * 1024,
            MaxEntries = 10_000,
            DefaultPolicy = new CachePolicy { TimeToLive = TimeSpan.FromDays(1) },
        };
        _stackExchange = await ConnectionMultiplexer.ConnectAsync(options);
        _cachedDb = _stackExchange.GetDatabase();
        await BenchmarkServer.RequireResp3Async(_cachedDb);

        await VerifyLocalHitsAsync(
            StackExchange_Get_ClientCacheHit,
            async () => (string?)await controlDb.ExecuteAsync("INFO", "commandstats"),
            async () => await controlDb.StringGetAsync(_key));
    }

    [GlobalSetup(Target = nameof(Respire_Get_ClientCacheHit))]
    public async Task SetupRespire()
    {
        _server = await BenchmarkServer.StartAsync();
        _key = _prefix + "key";
        var options = _server.CreateRespireOptions();
        await using var control = await RespireClient.ConnectAsync(options);

        if (!Missing)
        {
            await control.SetAsync(_key, _value);
        }

        _respire = await RespireClient.ConnectAsync(options with
        {
            ClientSideCache = new()
            {
                TrackingMode = RespireClientTrackingMode.Broadcast,
                KeyPrefixes = [_prefix],
                LocalExpiration = TimeSpan.FromDays(1),
            },
        });
        await BenchmarkServer.RequireResp3Async(_respire);

        await VerifyLocalHitsAsync(
            Respire_Get_ClientCacheHit,
            async () => (await control.ExecuteAsync("INFO commandstats")).AsString(),
            async () => await control.GetStringAsync(_key));
    }

    [Benchmark(Baseline = true)]
    public async ValueTask<string?> StackExchange_Get_ClientCacheHit() =>
        (string?)await _cachedDb.Strings.GetAsync(_key);

    [Benchmark]
    public ValueTask<string?> Respire_Get_ClientCacheHit() => _respire.GetStringAsync(_key);

    private async Task VerifyLocalHitsAsync(
        Func<ValueTask<string?>> cachedGet,
        Func<Task<string?>> readCommandStats,
        Func<Task> uncachedGet)
    {
        // The StackExchange.Redis 4.0 default admission policy stores on the second miss.
        for (var i = 0; i < 3; i++)
        {
            await cachedGet();
        }

        // Positive control: the counter must detect an uncached GET. Use an isolated
        // Redis instance; unrelated GET traffic would intentionally fail this check.
        var beforeControl = await GetServerGetCount(readCommandStats);
        await uncachedGet();
        var beforeHits = await GetServerGetCount(readCommandStats);

        if (beforeHits != beforeControl + 1)
        {
            throw new InvalidOperationException("GET counter control failed; use an isolated Redis instance.");
        }

        var expected = Missing ? null : _value;

        for (var i = 0; i < 8; i++)
        {
            if (await cachedGet() != expected)
            {
                throw new InvalidOperationException("Client-cache benchmark returned an unexpected value.");
            }
        }

        if (await GetServerGetCount(readCommandStats) != beforeHits)
        {
            throw new InvalidOperationException("Client-cache benchmark reads reached Redis after priming.");
        }
    }

    private static async Task<long> GetServerGetCount(Func<Task<string?>> readCommandStats)
    {
        var info = await readCommandStats()
            ?? throw new InvalidOperationException("Redis did not return command statistics.");
        var line = info.Split('\n').SingleOrDefault(static line => line.StartsWith("cmdstat_get:", StringComparison.Ordinal));

        if (line is null)
        {
            return 0;
        }

        var calls = line["cmdstat_get:".Length..].Split(',').Single(static field => field.StartsWith("calls=", StringComparison.Ordinal));
        return long.Parse(calls["calls=".Length..], System.Globalization.CultureInfo.InvariantCulture);
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        if (_stackExchange is not null)
        {
            await _cachedDb.KeyDeleteAsync(_key);
            await _stackExchange.DisposeAsync();
        }

        if (_respire is not null)
        {
            await _respire.DeleteAsync(_key);
            await _respire.DisposeAsync();
        }

        await _server.DisposeAsync();
    }
}
#endif
