using BenchmarkDotNet.Attributes;
using Respire.Protocol;

namespace Respire.Benchmarks;

/// <summary>Publication into a full cache, where every insert evicts, and invalidation of a populated GET-only cache.</summary>
[MemoryDiagnoser]
public class ClientCacheCapacityBenchmarks
{
    private const int Capacity = 4096;
    private const int InsertsPerInvoke = 1024;
    private const int Writers = 8;
    private const int InsertsPerWriter = InsertsPerInvoke / Writers;

    // Twice the capacity, cycled in order, so most inserts publish a key that is not cached.
    private readonly RespireKey[] _keys = Enumerable.Range(0, Capacity * 2)
        .Select(index => new RespireKey($"cache:capacity:{index}"))
        .ToArray();

    private readonly RespireKey _absent = "cache:capacity:absent";
    private ClientSideCacheCoordinator _cache = null!;
    private RespValue _response;
    private int _next;
    private int _concurrentNext;

    [GlobalSetup]
    public void Setup()
    {
        _cache = new(new()
        {
            MaxEntries = Capacity,
            MaxSizeBytes = 1_000_000_000,
            LocalExpiration = null,
        });
        _response = RespValue.BulkString(new byte[64]);

        for (var index = 0; index < Capacity; index++)
        {
            Insert(index);
        }
    }

    [Benchmark(OperationsPerInvoke = InsertsPerInvoke)]
    public void InsertAtCapacity()
    {
        for (var index = 0; index < InsertsPerInvoke; index++)
        {
            Insert(_next++);
        }
    }

    [Benchmark(OperationsPerInvoke = InsertsPerInvoke)]
    public void InsertAtCapacityConcurrent()
    {
        var start = _concurrentNext;
        _concurrentNext += InsertsPerInvoke;
        Parallel.For(0, Writers, writer =>
        {
            var first = start + writer * InsertsPerWriter;

            for (var index = 0; index < InsertsPerWriter; index++)
            {
                Insert(first + index);
            }
        });
    }

    // The cache holds only GET entries, so an invalidation needs no query dependency lookup.
    [Benchmark]
    public void InvalidatePopulatedGetOnly() => _cache.Invalidate(in _absent);

    [GlobalCleanup]
    public void Cleanup() => _response.Dispose();

    private void Insert(int sequence)
    {
        var key = _keys[(int)((uint)sequence % (uint)_keys.Length)];
        var token = _cache.BeginRead(in key);
        _cache.CompleteRead(in token, in _response, allowInsert: true);
    }
}
