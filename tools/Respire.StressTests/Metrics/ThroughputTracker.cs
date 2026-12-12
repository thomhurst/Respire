using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Respire.StressTests.Metrics;

/// <summary>
/// Throughput tracker for one stress pass. Each worker counts completed operations in
/// its own cache-line-padded counter, so the measured loop performs no shared atomic
/// operations; readers sum the counters. Errors are rare and use a shared atomic
/// counter. The runner calls <see cref="SampleInterval"/> once per second to build the
/// per-interval rate series used for drift analysis.
/// </summary>
internal sealed class ThroughputTracker
{
    private const int MaxErrorSamples = 5;

    private readonly OperationCounter[] _operationCounters;
    private long _errorCount;
    private readonly Stopwatch _stopwatch = new();
    private readonly List<double> _operationsPerSecondSamples = [];
    private readonly object _samplesLock = new();
    private readonly List<string> _errorSamples = [];
    private readonly object _errorsLock = new();
    // Lock-free fast path once the sample list is full, so error storms don't contend
    // the worker loops just to discard samples.
    private volatile bool _errorSamplesFull;
    private long _lastSampleOperationCount;
    private long _lastSampleTimestamp;
    private TimeSpan _cpuTimeStart;
    private double _cpuTimeSeconds;

    public ThroughputTracker(int workerCount)
    {
        _operationCounters = new OperationCounter[workerCount];

        for (var i = 0; i < _operationCounters.Length; i++)
        {
            _operationCounters[i] = new OperationCounter();
        }
    }

    public long OperationCount
    {
        get
        {
            long total = 0;

            foreach (var counter in _operationCounters)
            {
                total += counter.Value;
            }

            return total;
        }
    }

    public long ErrorCount => Interlocked.Read(ref _errorCount);

    public TimeSpan Elapsed => _stopwatch.Elapsed;

    /// <summary>
    /// Process CPU time consumed over the Start/Stop window (valid after Stop).
    /// CPU cost per operation differentiates client efficiency even when both
    /// clients are capped by the same Redis server.
    /// </summary>
    public double CpuTimeSeconds => _cpuTimeSeconds;

    public void Start()
    {
        _stopwatch.Start();
        _cpuTimeStart = Process.GetCurrentProcess().TotalProcessorTime;
        _lastSampleTimestamp = Stopwatch.GetTimestamp();
        _lastSampleOperationCount = 0;
    }

    public void Stop()
    {
        _stopwatch.Stop();
        _cpuTimeSeconds = (Process.GetCurrentProcess().TotalProcessorTime - _cpuTimeStart).TotalSeconds;
    }

    /// <summary>The operation counter owned by one worker. Only that worker may increment it.</summary>
    public OperationCounter ForWorker(int workerIndex) => _operationCounters[workerIndex];

    public void RecordError(Exception exception)
    {
        _ = Interlocked.Increment(ref _errorCount);

        if (_errorSamplesFull)
        {
            return;
        }

        lock (_errorsLock)
        {
            if (_errorSamples.Count >= MaxErrorSamples)
            {
                _errorSamplesFull = true;
                return;
            }

            _errorSamples.Add($"{exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>
    /// Records the operation rate since the previous sample. Called by the runner's
    /// sampling loop; rate is computed from actual elapsed time between calls, so
    /// timer jitter does not skew the series.
    /// </summary>
    public void SampleInterval()
    {
        var now = Stopwatch.GetTimestamp();
        var operations = OperationCount;
        var elapsedSeconds = (now - _lastSampleTimestamp) / (double)Stopwatch.Frequency;

        if (elapsedSeconds <= 0)
        {
            return;
        }

        var rate = (operations - _lastSampleOperationCount) / elapsedSeconds;

        lock (_samplesLock)
        {
            _operationsPerSecondSamples.Add(rate);
        }

        _lastSampleTimestamp = now;
        _lastSampleOperationCount = operations;
    }

    public IReadOnlyList<double> GetSamples()
    {
        lock (_samplesLock)
        {
            return _operationsPerSecondSamples.ToArray();
        }
    }

    public IReadOnlyList<string> GetErrorSamples()
    {
        lock (_errorsLock)
        {
            return _errorSamples.ToArray();
        }
    }
}

/// <summary>
/// Single-writer operation counter. The value has at least 64 bytes of padding on
/// each side, so counters of different workers never share a cache line.
/// </summary>
internal sealed class OperationCounter
{
    private PaddedLong _count;

    public long Value => Volatile.Read(ref _count.Value);

    public void Increment() => Volatile.Write(ref _count.Value, _count.Value + 1);

    [StructLayout(LayoutKind.Explicit, Size = 192)]
    private struct PaddedLong
    {
        [FieldOffset(64)]
        public long Value;
    }
}
