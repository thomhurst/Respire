using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using StackExchange.Redis;

namespace Respire.ComparisonBenchmarks;

/// <summary>
/// Head-to-head comparison of Respire and StackExchange.Redis across common Redis operations.
/// Benchmarks are grouped by operation; within each group StackExchange.Redis is the baseline,
/// so a Ratio below 1.00 means Respire is faster for that operation.
/// </summary>
/// <remarks>
/// <para>
/// Both clients use RESP3, and setup verifies the negotiated protocol. Each BenchmarkDotNet
/// process connects only the client it measures, so the other client's timers and socket threads
/// do not run alongside it.
/// </para>
/// <para>
/// Methods that decode a reply await it inside an <c>async ValueTask</c> wrapper on both clients,
/// so neither pays a benchmark-only wrapper the other avoids. The "x100 sequential" categories
/// amortize that wrapper across 100 operations.
/// </para>
/// </remarks>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class CommonOperationsBenchmarks
{
    private const int ConcurrentOps = 50;
    private const int SteadyStateOps = 100;
    private const int PipelinedOps = 200;
    private const string SmallValue = "Hello, World!";

    private BenchmarkServer _server = null!;
    private RespireClient _respire = null!;
    private ConnectionMultiplexer _stackExchange = null!;
    private IDatabase _stackExchangeDb = null!;

    private readonly string _1KBValue = new('X', 1024);
    private readonly string _10KBValue = new('Y', 10240);
    private readonly Task<RedisValue>[] _stackExchangeConcurrent = new Task<RedisValue>[ConcurrentOps];
    private readonly ValueTask<string?>[] _respireConcurrent = new ValueTask<string?>[ConcurrentOps];
    private readonly Task<RedisValue>[] _stackExchangePipelined = new Task<RedisValue>[PipelinedOps];
    private readonly ValueTask<string?>[] _respirePipelined = new ValueTask<string?>[PipelinedOps];
    private readonly RespirePending<string?>[] _respireBatched = new RespirePending<string?>[PipelinedOps];

    // Every StackExchange_* benchmark must be listed here; the untargeted setup connects Respire.
    [GlobalSetup(Targets = [
        nameof(StackExchange_Ping), nameof(StackExchange_Get), nameof(StackExchange_GetLong),
        nameof(StackExchange_Set_Small), nameof(StackExchange_Set_1KB), nameof(StackExchange_Set_10KB),
        nameof(StackExchange_Ping_SteadyState), nameof(StackExchange_Get_SteadyState), nameof(StackExchange_Set_SteadyState),
        nameof(StackExchange_Incr), nameof(StackExchange_Exists), nameof(StackExchange_SetDel),
        nameof(StackExchange_HSet), nameof(StackExchange_HGet), nameof(StackExchange_LPushLPop),
        nameof(StackExchange_SAdd), nameof(StackExchange_SIsMember), nameof(StackExchange_Get_Concurrent),
        nameof(StackExchange_Get_Pipelined), nameof(StackExchange_Get_Batch),
#if STACKEXCHANGE_REDIS_V4
        nameof(StackExchange_Get_ValueTaskApi), nameof(StackExchange_Get_SteadyState_ValueTaskApi),
#endif
    ])]
    public async Task SetupStackExchange()
    {
        _server = await BenchmarkServer.StartAsync();
        _stackExchange = await ConnectionMultiplexer.ConnectAsync(_server.CreateStackExchangeOptions());
        _stackExchangeDb = _stackExchange.GetDatabase();
        await BenchmarkServer.RequireResp3Async(_stackExchangeDb);

        await _stackExchangeDb.StringSetAsync("seeded:string", SmallValue);
        await _stackExchangeDb.StringSetAsync("seeded:integer", 123456789L);
        await _stackExchangeDb.HashSetAsync("seeded:hash", "field", SmallValue);
        await _stackExchangeDb.SetAddAsync("seeded:set", "member");

        // Positive controls: every decoding path must read the seeded values before timing starts.
        Verify(await StackExchange_Get(), "GET");
        Verify(await StackExchange_HGet(), "HGET");
        Verify(await StackExchange_Get_Batch(), "batched GET");

        for (var i = 0; i < 10; i++)
        {
            await _stackExchangeDb.PingAsync();
        }
    }

    [GlobalSetup]
    public async Task SetupRespire()
    {
        _server = await BenchmarkServer.StartAsync();
        _respire = await RespireClient.ConnectAsync(_server.CreateRespireOptions());
        await BenchmarkServer.RequireResp3Async(_respire);

        await _respire.SetAsync("seeded:string", SmallValue);
        await _respire.SetAsync("seeded:integer", 123456789L);
        await _respire.Hashes.SetAsync("seeded:hash", "field", SmallValue);
        await _respire.Sets.AddAsync("seeded:set", "member");

        Verify(await Respire_Get(), "GET");
        Verify(await Respire_HGet(), "HGET");
        Verify(await Respire_Get_Batch(), "batched GET");

        for (var i = 0; i < 10; i++)
        {
            await _respire.PingAsync();
        }
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        if (_respire is not null)
        {
            await _respire.DisposeAsync();
        }

        if (_stackExchange is not null)
        {
            await _stackExchange.DisposeAsync();
        }

        await _server.DisposeAsync();
    }

    private static void Verify(string? actual, string operation)
    {
        if (actual != SmallValue)
        {
            throw new InvalidOperationException($"{operation} returned '{actual}', expected '{SmallValue}'.");
        }
    }

    // PING

    [Benchmark(Baseline = true), BenchmarkCategory("PING")]
    public Task<TimeSpan> StackExchange_Ping() => _stackExchangeDb.PingAsync();

    [Benchmark, BenchmarkCategory("PING")]
    public ValueTask<TimeSpan> Respire_Ping() => _respire.PingAsync();

    // GET (value read as a string, as a typical caller would). Both clients await inside the
    // same async ValueTask wrapper so the decode costs each of them the same benchmark frame.

    [Benchmark(Baseline = true), BenchmarkCategory("GET")]
    public async ValueTask<string?> StackExchange_Get() => await _stackExchangeDb.StringGetAsync("seeded:string");

    [Benchmark, BenchmarkCategory("GET")]
    public async ValueTask<string?> Respire_Get() => await _respire.GetStringAsync("seeded:string");

    [Benchmark(Baseline = true), BenchmarkCategory("GET long")]
    public async ValueTask<long> StackExchange_GetLong() => (long)await _stackExchangeDb.StringGetAsync("seeded:integer");

    [Benchmark, BenchmarkCategory("GET long")]
    public async ValueTask<long> Respire_GetLong() => await _respire.GetAsync<long>("seeded:integer");

    // SET

    [Benchmark(Baseline = true), BenchmarkCategory("SET 13B")]
    public Task<bool> StackExchange_Set_Small() => _stackExchangeDb.StringSetAsync("bench:set", SmallValue);

    [Benchmark, BenchmarkCategory("SET 13B")]
    public ValueTask<bool> Respire_Set_Small() => _respire.SetAsync("bench:set", SmallValue);

    [Benchmark(Baseline = true), BenchmarkCategory("SET 1KB")]
    public Task<bool> StackExchange_Set_1KB() => _stackExchangeDb.StringSetAsync("bench:set1kb", _1KBValue);

    [Benchmark, BenchmarkCategory("SET 1KB")]
    public ValueTask<bool> Respire_Set_1KB() => _respire.SetAsync("bench:set1kb", _1KBValue);

    [Benchmark(Baseline = true), BenchmarkCategory("SET 10KB")]
    public Task<bool> StackExchange_Set_10KB() => _stackExchangeDb.StringSetAsync("bench:set10kb", _10KBValue);

    [Benchmark, BenchmarkCategory("SET 10KB")]
    public ValueTask<bool> Respire_Set_10KB() => _respire.SetAsync("bench:set10kb", _10KBValue);

    // Batched sequential operations amortize BenchmarkDotNet's async invocation adapter,
    // exposing each client's steady-state allocation rather than benchmark harness overhead.

    [Benchmark(Baseline = true, OperationsPerInvoke = SteadyStateOps), BenchmarkCategory("PING x100 sequential")]
    public async Task<TimeSpan> StackExchange_Ping_SteadyState()
    {
        var result = default(TimeSpan);

        for (var i = 0; i < SteadyStateOps; i++)
        {
            result = await _stackExchangeDb.PingAsync();
        }

        return result;
    }

    [Benchmark(OperationsPerInvoke = SteadyStateOps), BenchmarkCategory("PING x100 sequential")]
    public async Task<TimeSpan> Respire_Ping_SteadyState()
    {
        var result = default(TimeSpan);

        for (var i = 0; i < SteadyStateOps; i++)
        {
            result = await _respire.PingAsync();
        }

        return result;
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = SteadyStateOps), BenchmarkCategory("GET x100 sequential")]
    public async Task<string?> StackExchange_Get_SteadyState()
    {
        string? result = null;

        for (var i = 0; i < SteadyStateOps; i++)
        {
            result = await _stackExchangeDb.StringGetAsync("seeded:string");
        }

        return result;
    }

    [Benchmark(OperationsPerInvoke = SteadyStateOps), BenchmarkCategory("GET x100 sequential")]
    public async Task<string?> Respire_Get_SteadyState()
    {
        string? result = null;

        for (var i = 0; i < SteadyStateOps; i++)
        {
            result = await _respire.GetStringAsync("seeded:string");
        }

        return result;
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = SteadyStateOps), BenchmarkCategory("SET x100 sequential")]
    public async Task<bool> StackExchange_Set_SteadyState()
    {
        var result = false;

        for (var i = 0; i < SteadyStateOps; i++)
        {
            result = await _stackExchangeDb.StringSetAsync("bench:set", SmallValue);
        }

        return result;
    }

    [Benchmark(OperationsPerInvoke = SteadyStateOps), BenchmarkCategory("SET x100 sequential")]
    public async Task<bool> Respire_Set_SteadyState()
    {
        var result = false;

        for (var i = 0; i < SteadyStateOps; i++)
        {
            result = await _respire.SetAsync("bench:set", SmallValue);
        }

        return result;
    }

    // INCR

    [Benchmark(Baseline = true), BenchmarkCategory("INCR")]
    public Task<long> StackExchange_Incr() => _stackExchangeDb.StringIncrementAsync("bench:counter");

    [Benchmark, BenchmarkCategory("INCR")]
    public ValueTask<long> Respire_Incr() => _respire.IncrementAsync("bench:counter");

    // EXISTS

    [Benchmark(Baseline = true), BenchmarkCategory("EXISTS")]
    public Task<bool> StackExchange_Exists() => _stackExchangeDb.KeyExistsAsync("seeded:string");

    [Benchmark, BenchmarkCategory("EXISTS")]
    public ValueTask<bool> Respire_Exists() => _respire.ExistsAsync("seeded:string");

    // SET + DEL (paired so the key always exists when deleted)

    [Benchmark(Baseline = true), BenchmarkCategory("SET+DEL")]
    public async Task<bool> StackExchange_SetDel()
    {
        await _stackExchangeDb.StringSetAsync("bench:del", SmallValue);
        return await _stackExchangeDb.KeyDeleteAsync("bench:del");
    }

    [Benchmark, BenchmarkCategory("SET+DEL")]
    public async Task<long> Respire_SetDel()
    {
        await _respire.SetAsync("bench:del", SmallValue);
        return await _respire.DeleteAsync("bench:del");
    }

    // HSET / HGET

    [Benchmark(Baseline = true), BenchmarkCategory("HSET")]
    public Task<bool> StackExchange_HSet() => _stackExchangeDb.HashSetAsync("bench:hash", "field", SmallValue);

    [Benchmark, BenchmarkCategory("HSET")]
    public ValueTask<bool> Respire_HSet() => _respire.Hashes.SetAsync("bench:hash", "field", SmallValue);

    [Benchmark(Baseline = true), BenchmarkCategory("HGET")]
    public async ValueTask<string?> StackExchange_HGet() => await _stackExchangeDb.HashGetAsync("seeded:hash", "field");

    [Benchmark, BenchmarkCategory("HGET")]
    public async ValueTask<string?> Respire_HGet() => await _respire.Hashes.GetStringAsync("seeded:hash", "field");

    // LPUSH + LPOP (paired so the list stays a constant size)

    [Benchmark(Baseline = true), BenchmarkCategory("LPUSH+LPOP")]
    public async Task<string?> StackExchange_LPushLPop()
    {
        await _stackExchangeDb.ListLeftPushAsync("bench:list", SmallValue);
        return await _stackExchangeDb.ListLeftPopAsync("bench:list");
    }

    [Benchmark, BenchmarkCategory("LPUSH+LPOP")]
    public async Task<string?> Respire_LPushLPop()
    {
        await _respire.Lists.LeftPushAsync("bench:list", SmallValue);
        return await _respire.Lists.LeftPopAsync("bench:list");
    }

    // SADD (same member every time, so set size stays constant)

    [Benchmark(Baseline = true), BenchmarkCategory("SADD")]
    public Task<bool> StackExchange_SAdd() => _stackExchangeDb.SetAddAsync("seeded:set", "member");

    [Benchmark, BenchmarkCategory("SADD")]
    public ValueTask<long> Respire_SAdd() => _respire.Sets.AddAsync("seeded:set", "member");

    // SISMEMBER

    [Benchmark(Baseline = true), BenchmarkCategory("SISMEMBER")]
    public Task<bool> StackExchange_SIsMember() => _stackExchangeDb.SetContainsAsync("seeded:set", "member");

    [Benchmark, BenchmarkCategory("SISMEMBER")]
    public ValueTask<bool> Respire_SIsMember() => _respire.Sets.ContainsAsync("seeded:set", "member");

    // Concurrent GETs: 50 overlapping requests per invocation, reported per operation. Both clients
    // decode every reply to a string.

    [Benchmark(Baseline = true, OperationsPerInvoke = ConcurrentOps), BenchmarkCategory("GET x50 concurrent")]
    public async Task StackExchange_Get_Concurrent()
    {
        for (var i = 0; i < ConcurrentOps; i++)
        {
            _stackExchangeConcurrent[i] = _stackExchangeDb.StringGetAsync("seeded:string");
        }

        for (var i = 0; i < _stackExchangeConcurrent.Length; i++)
        {
            _ = (string?)await _stackExchangeConcurrent[i];
        }
    }

    [Benchmark(OperationsPerInvoke = ConcurrentOps), BenchmarkCategory("GET x50 concurrent")]
    public async Task Respire_Get_Concurrent()
    {
        for (var i = 0; i < ConcurrentOps; i++)
        {
            _respireConcurrent[i] = _respire.GetStringAsync("seeded:string");
        }

        for (var i = 0; i < _respireConcurrent.Length; i++)
        {
            _ = await _respireConcurrent[i];
        }
    }

    // Auto-pipelined GETs: 200 individually issued, overlapping requests that each client
    // pipelines on its own. Deep overlap amortizes round-trip latency far enough that
    // per-response CPU (parse, complete, decode) dominates the measurement.

    [Benchmark(Baseline = true, OperationsPerInvoke = PipelinedOps), BenchmarkCategory("GET x200 auto-pipelined")]
    public async Task StackExchange_Get_Pipelined()
    {
        for (var i = 0; i < PipelinedOps; i++)
        {
            _stackExchangePipelined[i] = _stackExchangeDb.StringGetAsync("seeded:string");
        }

        for (var i = 0; i < _stackExchangePipelined.Length; i++)
        {
            _ = (string?)await _stackExchangePipelined[i];
        }
    }

    [Benchmark(OperationsPerInvoke = PipelinedOps), BenchmarkCategory("GET x200 auto-pipelined")]
    public async Task Respire_Get_Pipelined()
    {
        for (var i = 0; i < PipelinedOps; i++)
        {
            _respirePipelined[i] = _respire.GetStringAsync("seeded:string");
        }

        for (var i = 0; i < _respirePipelined.Length; i++)
        {
            _ = await _respirePipelined[i];
        }
    }

    // Explicit batches: 200 GETs queued on each client's batch API and sent together. Each
    // invocation builds a new batch, as a caller would.

    [Benchmark(Baseline = true, OperationsPerInvoke = PipelinedOps), BenchmarkCategory("GET x200 batch")]
    public async Task<string?> StackExchange_Get_Batch()
    {
        var batch = _stackExchangeDb.CreateBatch();

        for (var i = 0; i < PipelinedOps; i++)
        {
            _stackExchangePipelined[i] = batch.StringGetAsync("seeded:string");
        }

        batch.Execute();
        string? result = null;

        for (var i = 0; i < _stackExchangePipelined.Length; i++)
        {
            result = await _stackExchangePipelined[i];
        }

        return result;
    }

    [Benchmark(OperationsPerInvoke = PipelinedOps), BenchmarkCategory("GET x200 batch")]
    public async Task<string?> Respire_Get_Batch()
    {
        await using var batch = _respire.CreateBatch();

        for (var i = 0; i < PipelinedOps; i++)
        {
            _respireBatched[i] = batch.GetString("seeded:string");
        }

        await batch.ExecuteAsync();
        string? result = null;

        for (var i = 0; i < _respireBatched.Length; i++)
        {
            result = _respireBatched[i].Result;
        }

        return result;
    }

#if STACKEXCHANGE_REDIS_V4
    // StackExchange.Redis 4.0 ValueTask API, measured alongside its established Task API.

    [Benchmark, BenchmarkCategory("GET")]
    public async ValueTask<string?> StackExchange_Get_ValueTaskApi() =>
        await _stackExchangeDb.Strings.GetAsync("seeded:string");

    [Benchmark(OperationsPerInvoke = SteadyStateOps), BenchmarkCategory("GET x100 sequential")]
    public async Task<string?> StackExchange_Get_SteadyState_ValueTaskApi()
    {
        string? result = null;

        for (var i = 0; i < SteadyStateOps; i++)
        {
            result = await _stackExchangeDb.Strings.GetAsync("seeded:string");
        }

        return result;
    }
#endif
}
