using System.Diagnostics;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Respire.Coordination;

namespace Respire.Benchmarks;

/// <summary>Uncontended acquire-and-release cost, including generated owner tokens and managed cleanup.</summary>
[MemoryDiagnoser]
public class FencedLockBenchmarks
{
    private RespireClient _client = null!;
    private RespireKey _key;
    private RespireKey _counter;
    private readonly TimeSpan _duration = TimeSpan.FromSeconds(30);
    private readonly Process _process = Process.GetCurrentProcess();
    private TimeSpan _cpu;
    private long _started;
    private long _operations;
    private RespireCoordination _coordination = null!;

    [Params(false, true)]
    public bool Fenced
    {
        get; set;
    }

    [GlobalSetup]
    public async Task Setup()
    {
        _client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = [new(Environment.GetEnvironmentVariable("REDIS_HOST") ?? "127.0.0.1",
                int.Parse(Environment.GetEnvironmentVariable("REDIS_PORT") ?? "6379"))],
            Connections = 1,
            Protocol = RespireProtocol.Resp3,
        });
        var tag = Guid.NewGuid().ToString("N");
        _key = $"{{{tag}}}:lease";
        _counter = $"{{{tag}}}:counter";
        _coordination = new RespireCoordination(_client);
        await AcquireRelease(); // Resolve script/capability setup outside measurement.
        _operations = 0;
        _process.Refresh();
        _cpu = _process.TotalProcessorTime;
        _started = Stopwatch.GetTimestamp();
    }

    [Benchmark]
    public Task<long> AcquireRelease()
    {
        _operations++;

        return Fenced ? AcquireFencedAsync() : AcquireStandardAsync();
    }

    // Separate async methods keep the fenced-lease locals out of the standard lease's state machine.
    private async Task<long> AcquireStandardAsync()
    {
        await using var standard = await _client.Locks.AcquireAsync(_key, _duration);

        if (!standard.Acquired)
        {
            throw new InvalidOperationException("Uncontended benchmark lease was not acquired.");
        }

        return 1;
    }

    private async Task<long> AcquireFencedAsync()
    {
        await using var attempt = await _coordination.TryAcquireFencedLockAsync(_key, _counter, _duration);
        return attempt.Lock.FencingToken;
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _process.Refresh();
        Console.WriteLine("FENCED_LOCK_PROCESS_METRICS " + JsonSerializer.Serialize(new
        {
            Fenced,
            operations = _operations,
            cpuMilliseconds = (_process.TotalProcessorTime - _cpu).TotalMilliseconds,
            elapsedSeconds = Stopwatch.GetElapsedTime(_started).TotalSeconds,
        }));
        // Unique benchmark-only keys; real applications must retain counter history.
        await _client.DeleteAsync(_key);
        await _client.DeleteAsync(_counter);
        await _client.DisposeAsync();
        _process.Dispose();
    }
}
