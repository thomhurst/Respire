using System.Diagnostics;
using Respire.StressTests.Metrics;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

/// <summary>
/// Covers the stress tool's latency histogram (linked from tools/Respire.StressTests),
/// whose bucket math decides the published stress-test percentiles.
/// </summary>
public class StressLatencyHistogramTests
{
    [Test]
    public async Task Buckets_are_contiguous_and_cover_the_whole_long_range()
    {
        await Assert.That(LatencyHistogram.UpperEdgeTicks(0)).IsEqualTo(0L);
        await Assert.That(LatencyHistogram.UpperEdgeTicks(LatencyHistogram.BucketCount - 1)).IsEqualTo(long.MaxValue);

        var failures = new List<string>();

        for (var index = 1; index < LatencyHistogram.BucketCount; index++)
        {
            var lower = LatencyHistogram.UpperEdgeTicks(index - 1) + 1;
            var upper = LatencyHistogram.UpperEdgeTicks(index);

            // Exact below 128 ticks; above that a bucket is at most 1/128 of its value wide.
            if (upper < lower
                || LatencyHistogram.BucketIndex(lower) != index
                || LatencyHistogram.BucketIndex(upper) != index
                || upper - lower + 1 > Math.Max(1, lower / 128))
            {
                failures.Add($"bucket {index}: [{lower}, {upper}]");
            }
        }

        await Assert.That(failures).IsEmpty();
    }

    [Test]
    [Arguments(0L, 0)]
    [Arguments(127L, 127)]
    [Arguments(128L, 128)]
    [Arguments(255L, 255)]
    [Arguments(256L, 256)]
    [Arguments(257L, 256)]
    [Arguments(long.MaxValue, LatencyHistogram.BucketCount - 1)]
    public async Task Power_of_two_boundaries_map_to_the_expected_bucket(long ticks, int expectedIndex)
    {
        await Assert.That(LatencyHistogram.BucketIndex(ticks)).IsEqualTo(expectedIndex);
    }

    [Test]
    public async Task Tracker_with_no_samples_reports_zeroes()
    {
        var snapshot = new LatencyTracker(workerCount: 4).ToSnapshot();

        await Assert.That(snapshot.Count).IsEqualTo(0L);
        await Assert.That(snapshot.MinMs).IsEqualTo(0d);
        await Assert.That(snapshot.MaxMs).IsEqualTo(0d);
        await Assert.That(snapshot.P50Ms).IsEqualTo(0d);
        await Assert.That(snapshot.P999Ms).IsEqualTo(0d);
    }

    [Test]
    public async Task Snapshot_merges_workers_and_skips_empty_ones()
    {
        var tracker = new LatencyTracker(workerCount: 3);
        tracker.ForWorker(0).Record(500);
        tracker.ForWorker(0).Record(700);
        tracker.ForWorker(2).Record(300);
        tracker.ForWorker(2).Record(-5);

        var snapshot = tracker.ToSnapshot();

        await Assert.That(snapshot.Count).IsEqualTo(4L);
        await Assert.That(snapshot.MinMs).IsEqualTo(TicksToMs(0));
        await Assert.That(snapshot.MaxMs).IsEqualTo(TicksToMs(700));
    }

    [Test]
    public async Task Percentiles_never_exceed_the_observed_maximum()
    {
        // 1000 ticks falls in the bucket [1000, 1003]; its upper edge must be capped at 1000.
        var tracker = new LatencyTracker(workerCount: 1);
        tracker.ForWorker(0).Record(1000);

        var snapshot = tracker.ToSnapshot();

        await Assert.That(snapshot.P50Ms).IsEqualTo(TicksToMs(1000));
        await Assert.That(snapshot.P999Ms).IsEqualTo(TicksToMs(1000));
        await Assert.That(snapshot.MaxMs).IsEqualTo(TicksToMs(1000));
    }

    [Test]
    public async Task Percentiles_are_within_one_bucket_of_the_exact_rank()
    {
        var tracker = new LatencyTracker(workerCount: 2);

        for (long ticks = 1; ticks <= 10_000; ticks++)
        {
            tracker.ForWorker((int)(ticks % 2)).Record(ticks);
        }

        var snapshot = tracker.ToSnapshot();

        await Assert.That(snapshot.Count).IsEqualTo(10_000L);
        await AssertWithinOneBucket(snapshot.P50Ms, 5_000);
        await AssertWithinOneBucket(snapshot.P95Ms, 9_500);
        await AssertWithinOneBucket(snapshot.P99Ms, 9_900);
        await AssertWithinOneBucket(snapshot.P999Ms, 9_990);
    }

    private static async Task AssertWithinOneBucket(double actualMs, long exactTicks)
    {
        await Assert.That(actualMs).IsGreaterThanOrEqualTo(TicksToMs(exactTicks));
        await Assert.That(actualMs).IsLessThanOrEqualTo(TicksToMs(exactTicks + (exactTicks / 128)));
    }

    private static double TicksToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
}
