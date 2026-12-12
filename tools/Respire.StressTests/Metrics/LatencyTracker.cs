using System.Diagnostics;
using System.Numerics;

namespace Respire.StressTests.Metrics;

/// <summary>
/// Latency recording for one stress pass. Each worker records into its own
/// <see cref="LatencyHistogram"/>, so the measured loop performs no shared atomic
/// operations; histograms are merged once, after the workers have stopped.
/// </summary>
internal sealed class LatencyTracker
{
    private readonly LatencyHistogram[] _histograms;

    public LatencyTracker(int workerCount)
    {
        _histograms = new LatencyHistogram[workerCount];

        for (var i = 0; i < _histograms.Length; i++)
        {
            _histograms[i] = new LatencyHistogram();
        }
    }

    /// <summary>The histogram owned by one worker. Only that worker may record into it.</summary>
    public LatencyHistogram ForWorker(int workerIndex) => _histograms[workerIndex];

    /// <summary>Merges every worker's histogram. Call only after all workers have stopped.</summary>
    public LatencySnapshot ToSnapshot()
    {
        var merged = new long[LatencyHistogram.BucketCount];
        long count = 0;
        var minTicks = long.MaxValue;
        long maxTicks = 0;

        foreach (var histogram in _histograms)
        {
            if (histogram.Count == 0)
            {
                continue;
            }

            histogram.AddTo(merged);
            count += histogram.Count;
            minTicks = Math.Min(minTicks, histogram.MinTicks);
            maxTicks = Math.Max(maxTicks, histogram.MaxTicks);
        }

        if (count == 0)
        {
            return new LatencySnapshot
            {
                Count = 0,
                MinMs = 0,
                MaxMs = 0,
                P50Ms = 0,
                P95Ms = 0,
                P99Ms = 0,
                P999Ms = 0
            };
        }

        return new LatencySnapshot
        {
            Count = count,
            MinMs = TicksToMs(minTicks),
            MaxMs = TicksToMs(maxTicks),
            P50Ms = GetPercentileMs(merged, count, maxTicks, 0.50),
            P95Ms = GetPercentileMs(merged, count, maxTicks, 0.95),
            P99Ms = GetPercentileMs(merged, count, maxTicks, 0.99),
            P999Ms = GetPercentileMs(merged, count, maxTicks, 0.999)
        };
    }

    private static double TicksToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>
    /// Returns the upper edge of the bucket holding the target rank, capped at the
    /// observed maximum so a sparse top bucket never reports beyond what was seen.
    /// </summary>
    private static double GetPercentileMs(long[] buckets, long count, long maxTicks, double percentile)
    {
        var target = Math.Max(1, (long)Math.Ceiling(count * percentile));
        long cumulative = 0;

        for (var i = 0; i < buckets.Length; i++)
        {
            cumulative += buckets[i];

            if (cumulative >= target)
            {
                return TicksToMs(Math.Min(LatencyHistogram.UpperEdgeTicks(i), maxTicks));
            }
        }

        return TicksToMs(maxTicks);
    }
}

/// <summary>
/// Single-writer log-linear histogram of <see cref="Stopwatch"/> ticks. Values below
/// 2^<see cref="SubBucketBits"/> ticks are exact; above that each power-of-two range
/// is split into 2^<see cref="SubBucketBits"/> buckets, so a bucket's width is at most
/// 1/128 of its value. The whole positive <see cref="long"/> range fits in about 58 KB,
/// which stays off the large object heap.
/// </summary>
internal sealed class LatencyHistogram
{
    private const int SubBucketBits = 7;
    private const int SubBucketCount = 1 << SubBucketBits;

    /// <summary>Exact range plus one sub-bucket set for every shift up to bit 62.</summary>
    public const int BucketCount = (63 - SubBucketBits + 1) * SubBucketCount;

    private readonly long[] _buckets = new long[BucketCount];

    public long Count
    {
        get; private set;
    }

    public long MinTicks
    {
        get; private set;
    } = long.MaxValue;

    public long MaxTicks
    {
        get; private set;
    }

    public void Record(long ticks)
    {
        if (ticks < 0)
        {
            ticks = 0;
        }

        _buckets[BucketIndex(ticks)]++;
        Count++;

        if (ticks < MinTicks)
        {
            MinTicks = ticks;
        }

        if (ticks > MaxTicks)
        {
            MaxTicks = ticks;
        }
    }

    public void AddTo(long[] merged)
    {
        for (var i = 0; i < _buckets.Length; i++)
        {
            merged[i] += _buckets[i];
        }
    }

    internal static int BucketIndex(long ticks)
    {
        var highestBit = 63 - BitOperations.LeadingZeroCount((ulong)ticks | 1);

        if (highestBit < SubBucketBits)
        {
            return (int)ticks;
        }

        var shift = highestBit - SubBucketBits;
        return ((shift + 1) << SubBucketBits) + (int)((ticks >> shift) - SubBucketCount);
    }

    internal static long UpperEdgeTicks(int index)
    {
        if (index < SubBucketCount)
        {
            return index;
        }

        var shift = (index >> SubBucketBits) - 1;
        var lower = (long)(SubBucketCount + (index & (SubBucketCount - 1))) << shift;
        return lower + (1L << shift) - 1;
    }
}

internal sealed class LatencySnapshot
{
    public required long Count
    {
        get; init;
    }

    public required double MinMs
    {
        get; init;
    }

    public required double MaxMs
    {
        get; init;
    }

    public required double P50Ms
    {
        get; init;
    }

    public required double P95Ms
    {
        get; init;
    }

    public required double P99Ms
    {
        get; init;
    }

    public required double P999Ms
    {
        get; init;
    }
}
