using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using DotNet.Testcontainers.Containers;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace Respire.Benchmarks;

// The job comes from the command line, so the benchmark runs on the host runtime.
// Each category compares Respire with StackExchange.Redis as its baseline, so a Ratio below 1.00 means Respire is faster.
[MemoryDiagnoser]
[CategoriesColumn]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[Config(typeof(Config))]
public class RedisThroughputBenchmarks
{
    private const string SetGetCategory = "SetGet";
    private const string IncrCategory = "Incr";

    // The local fallback runs the Redis image the benchmark workflows pin, with persistence off,
    // so no snapshot fork runs during a measurement.
    private const string RedisImage =
        "mirror.gcr.io/library/redis:8.12@sha256:e490f9a6ba3361161b216cfd6f2fc4126c6e41d63b4c3611fb36dd3f14757030";

    private IContainer? _redisContainer;
    private RespireClient _kevaClient = null!;
    private ConnectionMultiplexer _stackExchangeRedis = null!;
    private IDatabase _stackExchangeDb = null!;

    // BenchmarkDotNet has no command-line override for [Params], so the workflow
    // passes its inputs through RESPIRE_THROUGHPUT_CLIENTS and RESPIRE_THROUGHPUT_OPERATIONS.
    [ParamsSource(nameof(ConcurrentClientCounts))]
    public int ConcurrentClients
    {
        get; set;
    }

    [ParamsSource(nameof(OperationCounts))]
    public int OperationsPerClient
    {
        get; set;
    }

    public static IEnumerable<int> ConcurrentClientCounts() => ReadCounts("RESPIRE_THROUGHPUT_CLIENTS", "1,10,50");

    public static IEnumerable<int> OperationCounts() => ReadCounts("RESPIRE_THROUGHPUT_OPERATIONS", "100");

    private static int[] ReadCounts(string variable, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        var raw = string.IsNullOrWhiteSpace(value) ? fallback : value;
        var counts = raw
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(count => int.TryParse(
                count,
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsed) && parsed > 0
                    ? parsed
                    : throw new InvalidOperationException(
                        $"{variable} must be a comma-separated list of positive integers, but '{count}' in '{raw}' is not."))
            .ToArray();

        if (counts.Length == 0)
        {
            throw new InvalidOperationException(
                $"{variable} must contain at least one positive integer, but was '{raw}'.");
        }

        return counts;
    }

    private class Config : ManualConfig
    {
        public Config()
        {
            AddColumn(StatisticColumn.Min);
            AddColumn(StatisticColumn.Max);
            AddColumn(StatisticColumn.Mean);
            AddColumn(StatisticColumn.Median);
            AddColumn(StatisticColumn.P95);
            AddColumn(new ThroughputColumn());
        }
    }

    /// <summary>
    /// Reports Redis commands per second. One invocation sends
    /// <c>ConcurrentClients * OperationsPerClient</c> operations, and a SET+GET operation is two commands.
    /// </summary>
    internal sealed class ThroughputColumn : IColumn
    {
        public string Id => nameof(ThroughputColumn);

        public string ColumnName => "Commands/sec";

        public bool AlwaysShow => true;

        public ColumnCategory Category => ColumnCategory.Custom;

        public int PriorityInCategory => 0;

        public bool IsNumeric => true;

        public UnitType UnitType => UnitType.Dimensionless;

        public string Legend => "Redis commands completed per second across all concurrent clients";

        public string GetValue(Summary summary, BenchmarkCase benchmarkCase)
        {
            var report = summary[benchmarkCase];

            if (report == null || !report.Success)
            {
                return "N/A";
            }

            var meanNs = report.ResultStatistics?.Mean ?? 0;

            if (meanNs <= 0)
            {
                return "N/A";
            }

            var commandsPerSec = CommandsPerInvocation(benchmarkCase) * 1_000_000_000.0 / meanNs;
            return commandsPerSec.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
        }

        public string GetValue(Summary summary, BenchmarkCase benchmarkCase, SummaryStyle style)
            => GetValue(summary, benchmarkCase);

        public bool IsDefault(Summary summary, BenchmarkCase benchmarkCase) => false;

        public bool IsAvailable(Summary summary) => true;

        internal static long CommandsPerInvocation(BenchmarkCase benchmarkCase)
        {
            var clients = Convert.ToInt64(
                benchmarkCase.Parameters[nameof(ConcurrentClients)],
                System.Globalization.CultureInfo.InvariantCulture);
            var operations = Convert.ToInt64(
                benchmarkCase.Parameters[nameof(OperationsPerClient)],
                System.Globalization.CultureInfo.InvariantCulture);
            var commandsPerOperation = benchmarkCase.Descriptor.HasCategory(SetGetCategory) ? 2 : 1;

            return clients * operations * commandsPerOperation;
        }
    }

    [GlobalSetup]
    public async Task Setup()
    {
        var host = Environment.GetEnvironmentVariable("REDIS_HOST");
        var port = int.TryParse(Environment.GetEnvironmentVariable("REDIS_PORT"), out var configuredPort)
            ? configuredPort : 6379;

        if (string.IsNullOrEmpty(host))
        {
            _redisContainer = new RedisBuilder(RedisImage)
                .WithCommand("redis-server", "--save", "", "--appendonly", "no")
                .Build();
            await _redisContainer.StartAsync();
            host = "127.0.0.1";
            port = _redisContainer.GetMappedPublicPort(6379);
        }

        // One multiplexed connection each, matching StackExchange.Redis's single multiplexer.
        _kevaClient = await RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = { new RespireEndpoint(host, port) },
            Connections = 1
        });

        var options = ConfigurationOptions.Parse($"{host}:{port}");
        options.ConnectTimeout = 5000;
        options.SyncTimeout = 5000;
        options.AsyncTimeout = 5000;
        _stackExchangeRedis = await ConnectionMultiplexer.ConnectAsync(options);
        _stackExchangeDb = _stackExchangeRedis.GetDatabase();

        // Warm both connections the same way before BenchmarkDotNet's own warmup.
        for (var i = 0; i < 100; i++)
        {
            await _kevaClient.SetAsync($"warmup_{i}", $"value_{i}");
            await _stackExchangeDb.StringSetAsync($"warmup_{i}", $"value_{i}");
        }
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _kevaClient.DisposeAsync();
        _stackExchangeRedis?.Dispose();

        if (_redisContainer is not null)
        {
            await _redisContainer.StopAsync();
            await _redisContainer.DisposeAsync();
        }
    }

    [Benchmark]
    [BenchmarkCategory(SetGetCategory)]
    public async Task Respire_Concurrent_SetGet()
    {
        var tasks = new Task[ConcurrentClients];

        for (var client = 0; client < ConcurrentClients; client++)
        {
            var clientId = client;
            tasks[client] = Task.Run(async () =>
            {
                for (var op = 0; op < OperationsPerClient; op++)
                {
                    var key = $"client_{clientId}_op_{op}";
                    await _kevaClient.SetAsync(key, $"value_{op}");
                    _ = await _kevaClient.GetStringAsync(key);
                }
            });
        }

        await Task.WhenAll(tasks);
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory(SetGetCategory)]
    public async Task StackExchange_Concurrent_SetGet()
    {
        var tasks = new Task[ConcurrentClients];

        for (var client = 0; client < ConcurrentClients; client++)
        {
            var clientId = client;
            tasks[client] = Task.Run(async () =>
            {
                for (var op = 0; op < OperationsPerClient; op++)
                {
                    var key = $"client_{clientId}_op_{op}";
                    await _stackExchangeDb.StringSetAsync(key, $"value_{op}");

                    // Decode to string, as Respire's GetStringAsync does, so both sides do the same work.
                    _ = (string?)await _stackExchangeDb.StringGetAsync(key);
                }
            });
        }

        await Task.WhenAll(tasks);
    }

    [Benchmark]
    [BenchmarkCategory(IncrCategory)]
    public async Task Respire_Concurrent_Incr()
    {
        var tasks = new Task[ConcurrentClients];

        for (var client = 0; client < ConcurrentClients; client++)
        {
            var clientId = client;
            tasks[client] = Task.Run(async () =>
            {
                var key = $"counter_{clientId}";

                for (var op = 0; op < OperationsPerClient; op++)
                {
                    await _kevaClient.IncrementAsync(key);
                }
            });
        }

        await Task.WhenAll(tasks);
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory(IncrCategory)]
    public async Task StackExchange_Concurrent_Incr()
    {
        var tasks = new Task[ConcurrentClients];

        for (var client = 0; client < ConcurrentClients; client++)
        {
            var clientId = client;
            tasks[client] = Task.Run(async () =>
            {
                var key = $"counter_{clientId}";

                for (var op = 0; op < OperationsPerClient; op++)
                {
                    await _stackExchangeDb.StringIncrementAsync(key);
                }
            });
        }

        await Task.WhenAll(tasks);
    }
}
