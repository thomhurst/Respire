using System.Threading.RateLimiting;
using Respire.Commands;
using Respire.Protocol;
using Respire.Testing.Containers;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Coordination.Tests;

// Standalone cases share session containers and isolate themselves by unique keys.
public class RedisRateLimiterTests
{
    [ClassDataSource<SharedRedis74>(Shared = SharedType.PerTestSession)]
    public required SharedRedis74 Redis74
    {
        get; init;
    }

    [ClassDataSource<SharedRedis810>(Shared = SharedType.PerTestSession)]
    public required SharedRedis810 Redis810
    {
        get; init;
    }

    [ClassDataSource<SharedRedis74Cluster>(Shared = SharedType.PerTestSession)]
    public required SharedRedis74Cluster Cluster
    {
        get; init;
    }

    [Test]
    public async Task FixedWindowUsesIncrexOnRedis88AndLimitsPermits()
    {
        var fixture = Redis810;
        await using var client = await RespireClient.ConnectAsync(fixture.CreateOptions());
        await using var limiter = new RespireCoordination(client).RateLimiters.FixedWindow(
            SharedRespireContainer.Key("fixed"), permitLimit: 2, TimeSpan.FromSeconds(5));

        using var acquired = await limiter.AcquireAsync(2);
        await Assert.That(acquired.IsAcquired).IsTrue();
        using var denied = await limiter.AcquireAsync(1);
        await Assert.That(denied.IsAcquired).IsFalse();
        await Assert.That(denied.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retry)).IsTrue();
        await Assert.That(retry > TimeSpan.Zero).IsTrue();
        await Assert.That(((RedisRateLimiter)limiter).IncrexUnsupported).IsFalse();

        var statistics = limiter.GetStatistics()!;
        await Assert.That(statistics.TotalSuccessfulLeases).IsEqualTo(1);
        await Assert.That(statistics.TotalFailedLeases).IsEqualTo(1);
        await Assert.That(statistics.CurrentAvailablePermits).IsEqualTo(0);
        await Assert.That(statistics.CurrentQueuedCount).IsEqualTo(0);
        await Assert.That(limiter.IdleDuration).IsNotNull();
    }

    [Test]
    public async Task FixedWindowIncrexDenialDoesNotConsumePartialPermits()
    {
        var fixture = Redis810;
        await using var client = await RespireClient.ConnectAsync(fixture.CreateOptions());
        await using var limiter = new RespireCoordination(client).RateLimiters.FixedWindow(
            SharedRespireContainer.Key("fixed-bulk"), permitLimit: 3, TimeSpan.FromSeconds(30));

        using var first = await limiter.AcquireAsync(1);
        await Assert.That(first.IsAcquired).IsTrue();
        // UBOUND must reject the whole increment; a clamped partial increment would leave no room below.
        using var denied = await limiter.AcquireAsync(3);
        await Assert.That(denied.IsAcquired).IsFalse();
        using var remaining = await limiter.AcquireAsync(2);
        await Assert.That(remaining.IsAcquired).IsTrue();
        await Assert.That(((RedisRateLimiter)limiter).IncrexUnsupported).IsFalse();
    }

    [Test]
    public async Task SynchronousAttemptAcquireDefersToAsynchronousAcquisition()
    {
        var fixture = Redis810;
        await using var client = await RespireClient.ConnectAsync(fixture.CreateOptions());
        await using var limiter = new RespireCoordination(client).RateLimiters.FixedWindow(
            SharedRespireContainer.Key("sync"), permitLimit: 1, TimeSpan.FromSeconds(5));

        // ASP.NET Core middleware and chained limiters probe synchronously first, then await AcquireAsync.
        using var probe = limiter.AttemptAcquire();
        await Assert.That(probe.IsAcquired).IsFalse();
        await Assert.That(probe.MetadataNames).IsEmpty();
        using var oversized = limiter.AttemptAcquire(2);
        await Assert.That(oversized.IsAcquired).IsFalse();
        await Assert.That(() => limiter.AttemptAcquire(-1)).Throws<ArgumentOutOfRangeException>();

        using var acquired = await limiter.AcquireAsync(1);
        await Assert.That(acquired.IsAcquired).IsTrue();
        await Assert.That(limiter.GetStatistics()!.TotalFailedLeases).IsEqualTo(0);
    }

    [Test]
    public async Task AcquireAbovePermitLimitReturnsRejectedLease()
    {
        await using var client = RespireClient.Create(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", 6379)],
        });
        await using var limiter = new RespireCoordination(client).RateLimiters.FixedWindow(
            "over-limit", permitLimit: 1, TimeSpan.FromSeconds(1));

        using var lease = await limiter.AcquireAsync(2);
        await Assert.That(lease.IsAcquired).IsFalse();
    }

    [Test]
    public async Task FixedWindowFallsBackOnRedis74AndExpiresWindow()
    {
        var fixture = Redis74;
        await using var client = await RespireClient.ConnectAsync(fixture.CreateOptions());
        var coordination = new RespireCoordination(client);
        await using var limiter = coordination.RateLimiters.FixedWindow(
            SharedRespireContainer.Key("fixed"), permitLimit: 1, TimeSpan.FromSeconds(2));
        await using var partition = coordination.RateLimiters.FixedWindow(
            SharedRespireContainer.Key("fixed-partition"), permitLimit: 1, TimeSpan.FromSeconds(2));
        await Assert.That(((RedisRateLimiter)partition).IncrexUnsupported).IsFalse();

        using var recovered = await limiter.AcquireAsync(1);
        await Assert.That(recovered.IsAcquired).IsTrue();
        await Assert.That(((RedisRateLimiter)limiter).IncrexUnsupported).IsTrue();
        // The probe result is shared per connection, so other limiters skip INCREX from their first call.
        await Assert.That(((RedisRateLimiter)partition).IncrexUnsupported).IsTrue();
        using var partitionLease = await partition.AcquireAsync(1);
        await Assert.That(partitionLease.IsAcquired).IsTrue();
        using var denied = await limiter.AcquireAsync(1);
        await Assert.That(denied.IsAcquired).IsFalse();
        // The Docker VM clock can lag the host under load, so wait well past the 2 s window.
        await Task.Delay(2600);
        using var acquired = await limiter.AcquireAsync(1);
        await Assert.That(acquired.IsAcquired).IsTrue();
    }

    [Test]
    public async Task FixedWindowSerializesContentionAcrossPrefixedClientsAndBinaryKey()
    {
        var fixture = Redis74;
        await using var firstClient = await RespireClient.ConnectAsync(fixture.CreateOptions());
        await using var secondClient = await RespireClient.ConnectAsync(fixture.CreateOptions());
        RespireKey key = new byte[] { 0xff, 0x00, 0x42 };
        var prefix = SharedRespireContainer.Prefix("tenant");
        await using var first = new RespireCoordination(firstClient.WithKeyPrefix(prefix)).RateLimiters.FixedWindow(
            key, permitLimit: 3, TimeSpan.FromSeconds(10));
        await using var second = new RespireCoordination(secondClient.WithKeyPrefix(prefix)).RateLimiters.FixedWindow(
            key, permitLimit: 3, TimeSpan.FromSeconds(10));

        var acquisitions = Enumerable.Range(0, 20).Select(async index =>
        {
            using var lease = await (index % 2 == 0 ? first : second).AcquireAsync(1);
            return lease.IsAcquired;
        });
        var outcomes = await Task.WhenAll(acquisitions);
        await Assert.That(outcomes.Count(acquired => acquired)).IsEqualTo(3);
    }

    [Test]
    public async Task TokenBucketRunsAtomicallyOnClusterSlotOwner()
    {
        await using var client = await RespireClient.ConnectAsync(Cluster.CreateOptions() with
        {
            Protocol = RespireProtocol.Resp3,
            Connections = 1,
        });
        await using var limiter = new RespireCoordination(client).RateLimiters.TokenBucket(
            $"{{rate-limit}}:{SharedRespireContainer.Key("bucket")}", tokenLimit: 1, tokensPerPeriod: 1,
            replenishmentPeriod: TimeSpan.FromMilliseconds(250));

        using var first = await limiter.AcquireAsync(1);
        await Task.Delay(300);
        using var second = await limiter.AcquireAsync(1);
        await Assert.That(first.IsAcquired).IsTrue();
        await Assert.That(second.IsAcquired).IsTrue();
    }

    [Test]
    public async Task FixedWindowStateSurvivesSentinelPrimaryFailover()
    {
        await using var fixture = await RespireContainerFixture.StartAsync(new() { Topology = RespireContainerTopology.Sentinel });
        await using var client = await RespireClient.ConnectAsync(fixture.CreateOptions());
        await using var sentinel = await RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = [fixture.SentinelEndpoints[0]],
            Protocol = RespireProtocol.Resp2,
        });
        await using var limiter = new RespireCoordination(client).RateLimiters.FixedWindow(
            "failover", permitLimit: 1, TimeSpan.FromSeconds(90));
        using var acquired = await limiter.AcquireAsync(1);
        await Assert.That(acquired.IsAcquired).IsTrue();

        using (var replicated = await client.Core.Sentinel!.Current!.Multiplexer.GetConnection().SendAsync(
                   new Cmd2(new Verb(-1, "WAIT"), 1, 5000), default))
        {
            await Assert.That(replicated.AsInteger()).IsEqualTo(1);
        }

        using (var failover = await sentinel.ExecuteAsync(
            RespireCommands.Sentinel.SENTINEL_FAILOVER, RespireContainerFixture.SentinelServiceName))
        {
            await Assert.That(failover.AsString()).IsEqualTo("OK");
        }

        var oldPort = fixture.DataEndpoints[0].Port;
        var newPort = oldPort;
        // Under load a forced failover can time out once (10 s) and retry; allow for that retry.
        for (var attempt = 0; attempt < 450 && newPort == oldPort; attempt++)
        {
            await Task.Delay(100);
            using var response = await sentinel.ExecuteAsync(
                RespireCommands.Sentinel.SENTINEL_GET_MASTER_ADDR_BY_NAME,
                RespireContainerFixture.SentinelServiceName);
            newPort = int.Parse(response[1].AsString(), System.Globalization.CultureInfo.InvariantCulture);
        }

        await Assert.That(newPort != oldPort).IsTrue();

        await using var afterFailover = await RespireClient.ConnectAsync(fixture.CreateOptions());
        await using var limiterAfterFailover = new RespireCoordination(afterFailover).RateLimiters.FixedWindow(
            "failover", permitLimit: 1, TimeSpan.FromSeconds(90));
        using var denied = await limiterAfterFailover.AcquireAsync(1);
        await Assert.That(denied.IsAcquired).IsFalse();
    }

    [Test]
    public async Task SlidingWindowExpiresOldestSegment()
    {
        var fixture = Redis74;
        await using var client = await RespireClient.ConnectAsync(fixture.CreateOptions());
        await using var limiter = new RespireCoordination(client).RateLimiters.SlidingWindow(
            SharedRespireContainer.Key("sliding"), permitLimit: 1, TimeSpan.FromMilliseconds(200), segments: 2,
            queueLimit: 1, QueueProcessingOrder.OldestFirst);

        using var acquired = await limiter.AcquireAsync(1);
        await Assert.That(acquired.IsAcquired).IsTrue();
        await Task.Delay(330);
        using var expired = await limiter.AcquireAsync(1).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(expired.IsAcquired).IsTrue();
    }

    [Test]
    public async Task SlidingWindowHonorsCancellationAfterQueueAdmission()
    {
        await using var client = await RespireClient.ConnectAsync(Redis74.CreateOptions());
        // Queue cancellation must not race a short Redis window or a timer callback.
        await using var limiter = new RespireCoordination(client).RateLimiters.SlidingWindow(
            SharedRespireContainer.Key("sliding-cancellation"), permitLimit: 1, TimeSpan.FromMinutes(1), segments: 2,
            queueLimit: 1, QueueProcessingOrder.OldestFirst);
        using var acquired = await limiter.AcquireAsync(1);
        await Assert.That(acquired.IsAcquired).IsTrue();
        using var cancellation = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var queued = limiter.AcquireAsync(1, cancellation.Token).AsTask();

        try
        {
            while (limiter.GetStatistics()!.CurrentQueuedCount != 1)
            {
                await Task.Delay(1, deadline.Token);
            }

            cancellation.Cancel();
            var error = await Assert.That(async () => await queued.WaitAsync(deadline.Token))
                .Throws<OperationCanceledException>();
            await Assert.That(error!.CancellationToken).IsEqualTo(cancellation.Token);
            await Assert.That(limiter.GetStatistics()!.CurrentQueuedCount).IsEqualTo(0);
        }
        finally
        {
            cancellation.Cancel();

            try
            {
                using var lease = await queued.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException) { }
        }
    }

    [Test]
    public async Task SlidingWindowDoesNotExpirePermitsBeforeAFullWindow()
    {
        var fixture = Redis74;
        await using var client = await RespireClient.ConnectAsync(fixture.CreateOptions());
        const int widthMs = 800;
        await WaitForRedisWindowPhaseAsync(client, widthMs, 300, 350);
        await using var limiter = new RespireCoordination(client).RateLimiters.SlidingWindow(
            SharedRespireContainer.Key("sliding-safe-expiry"), permitLimit: 1, TimeSpan.FromMilliseconds(widthMs), segments: 1);

        using var acquired = await limiter.AcquireAsync(1);
        await Assert.That(acquired.IsAcquired).IsTrue();
        await Task.Delay(600);
        using var tooEarly = await limiter.AcquireAsync(1);
        await Assert.That(tooEarly.IsAcquired).IsFalse();
        // The permit expires at its segment end plus a full window, 1250-1300 ms after acquisition.
        await Task.Delay(1100);
        using var expired = await limiter.AcquireAsync(1);
        await Assert.That(expired.IsAcquired).IsTrue();
    }

    [Test]
    public async Task SlidingWindowBulkRetryWaitsForEnoughSegments()
    {
        var fixture = Redis74;
        await using var client = await RespireClient.ConnectAsync(fixture.CreateOptions());
        const int segmentMs = 2_000;
        await WaitForRedisSegmentPhaseAsync(client, segmentMs, segmentChanged: false, previousSegment: 0);
        var firstSegment = (await client.Server.TimeAsync()).ToUnixTimeMilliseconds() / segmentMs;
        await using var limiter = new RespireCoordination(client).RateLimiters.SlidingWindow(
            SharedRespireContainer.Key("sliding-bulk-retry"), permitLimit: 2, TimeSpan.FromSeconds(4), segments: 2);

        using var first = await limiter.AcquireAsync(1);
        await Assert.That(first.IsAcquired).IsTrue();
        await WaitForRedisSegmentPhaseAsync(client, segmentMs, segmentChanged: true, previousSegment: firstSegment);
        using var second = await limiter.AcquireAsync(1);
        await Assert.That(second.IsAcquired).IsTrue();

        var deniedAt = (await client.Server.TimeAsync()).ToUnixTimeMilliseconds();
        var expectedRetryMs = (firstSegment + 2) * segmentMs + 2L * segmentMs - deniedAt;
        using var denied = await limiter.AcquireAsync(2);
        await Assert.That(denied.IsAcquired).IsFalse();
        await Assert.That(denied.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retry)).IsTrue();
        var expectedRetry = TimeSpan.FromMilliseconds(expectedRetryMs);
        await Assert.That((retry - expectedRetry).Duration() < TimeSpan.FromSeconds(1)).IsTrue();
    }

    [Test]
    public async Task QueueRejectionDoesNotExposeSyntheticRetryDelay()
    {
        var fixture = Redis74;
        await using var client = await RespireClient.ConnectAsync(fixture.CreateOptions());
        await using var limiter = new RespireCoordination(client).RateLimiters.FixedWindow(
            SharedRespireContainer.Key("queue-no-synthetic-retry"), permitLimit: 1, TimeSpan.FromSeconds(30), queueLimit: 1);

        using var initial = await limiter.AcquireAsync(1);
        using var cancellation = new CancellationTokenSource();
        var queued = limiter.AcquireAsync(1, cancellation.Token).AsTask();
        await WaitForQueuedPermitsAsync(limiter, 1);
        using var rejected = await limiter.AcquireAsync(1);
        await Assert.That(rejected.IsAcquired).IsFalse();
        await Assert.That(rejected.TryGetMetadata(MetadataName.RetryAfter, out _)).IsFalse();
        cancellation.Cancel();
        await Assert.That(async () => await queued).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task SlidingWindowAggregatesLargeBulkAcquisitions()
    {
        var fixture = Redis74;
        await using var client = await RespireClient.ConnectAsync(fixture.CreateOptions());
        await using var limiter = new RespireCoordination(client).RateLimiters.SlidingWindow(
            SharedRespireContainer.Key("sliding-bulk"), permitLimit: 1_000_000, TimeSpan.FromMinutes(1), segments: 60);

        using var lease = await limiter.AcquireAsync(1_000_000).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(lease.IsAcquired).IsTrue();
    }

    [Test]
    public async Task TokenBucketPreservesElapsedRefillAfterSuccessfulAcquisition()
    {
        var fixture = Redis74;
        await using var client = await RespireClient.ConnectAsync(fixture.CreateOptions());
        await using var limiter = new RespireCoordination(client).RateLimiters.TokenBucket(
            SharedRespireContainer.Key("bucket-refill-boundary"), tokenLimit: 2, tokensPerPeriod: 1, TimeSpan.FromSeconds(10));

        using var first = await limiter.AcquireAsync(1);
        // Two seconds short of a refill leaves headroom for a lagging Docker VM clock.
        await Task.Delay(8000);
        using var second = await limiter.AcquireAsync(1);
        await Assert.That(second.IsAcquired).IsTrue();
        using var denied = await limiter.AcquireAsync(1);
        await Assert.That(denied.IsAcquired).IsFalse();
        await Assert.That(denied.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retry)).IsTrue();
        await Assert.That(retry < TimeSpan.FromSeconds(4)).IsTrue();
    }

    [Test]
    public async Task TokenBucketProbeLeavesUnusedKeyAbsent()
    {
        await using var client = await RespireClient.ConnectAsync(Redis74.CreateOptions());
        var key = SharedRespireContainer.Key("bucket-probe-unused");
        await using var limiter = client.Coordination.RateLimiters.TokenBucket(key, 1, 1, TimeSpan.FromHours(1));

        using var probe = await limiter.AcquireAsync(0);

        await Assert.That(probe.IsAcquired).IsTrue();
        await Assert.That(await client.Keys.ExistsAsync(key)).IsFalse();
    }

    [Test]
    [Arguments(0, false)]
    [Arguments(2, true)]
    public async Task TokenBucketProbeLeavesExistingStateAndExpiryUnchanged(int elapsedPeriods, bool expectedAvailability)
    {
        await using var client = await RespireClient.ConnectAsync(Redis74.CreateOptions());
        var key = SharedRespireContainer.Key("bucket-probe-existing");
        await using var limiter = client.Coordination.RateLimiters.TokenBucket(key, 4, 1, TimeSpan.FromHours(1));
        long now = (await client.Server.TimeAsync()).ToUnixTimeMilliseconds();
        long lastRefill = now - elapsedPeriods * 3_600_000L;
        long expiresAt = now + 3_600_000;
        using var seeded = await client.ExecuteAsync("HSET", [key, "time", lastRefill, "tokens", 0]);
        using var expiry = await client.ExecuteAsync("PEXPIREAT", [key, expiresAt]);
        using var before = await client.ExecuteAsync("HGET", [key, "time"]);

        using var probe = await limiter.AcquireAsync(0);

        await Assert.That(probe.IsAcquired).IsEqualTo(expectedAvailability);
        using var time = await client.ExecuteAsync("HGET", [key, "time"]);
        using var tokens = await client.ExecuteAsync("HGET", [key, "tokens"]);
        using var expiryAfterProbe = await client.ExecuteAsync("PEXPIRETIME", [key]);
        await Assert.That(time.AsString()).IsEqualTo(before.AsString());
        await Assert.That(tokens.AsString()).IsEqualTo("0");
        await Assert.That(expiryAfterProbe.AsInteger()).IsEqualTo(expiresAt);
    }

    [Test]
    public async Task TokenBucketRejectsRefillExpiryOutsideLuaExactIntegerRange()
    {
        await using var client = RespireClient.Create(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", 6379)],
        });
        var rateLimiters = new RespireCoordination(client).RateLimiters;

        await Assert.That(() => rateLimiters.TokenBucket("huge-bucket", int.MaxValue, 1, TimeSpan.FromDays(30)))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task TokenBucketClampsRetryToTimeSpanRange()
    {
        var fixture = Redis74;
        await using var client = await RespireClient.ConnectAsync(fixture.CreateOptions());
        await using var limiter = new RespireCoordination(client).RateLimiters.TokenBucket(
            SharedRespireContainer.Key("bucket-long-retry"), tokenLimit: int.MaxValue, tokensPerPeriod: 1, TimeSpan.FromHours(1));

        using var depleted = await limiter.AcquireAsync(int.MaxValue);
        using var denied = await limiter.AcquireAsync(int.MaxValue);
        await Assert.That(depleted.IsAcquired).IsTrue();
        await Assert.That(denied.IsAcquired).IsFalse();
        await Assert.That(denied.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retry)).IsTrue();
        await Assert.That(retry > TimeSpan.FromDays(300)).IsTrue();
    }

    [Test]
    public async Task QueueChangesDoNotRestartHeadRetryDelay()
    {
        var fixture = Redis74;
        await using var client = await RespireClient.ConnectAsync(fixture.CreateOptions());
        await using var limiter = new RespireCoordination(client).RateLimiters.FixedWindow(
            SharedRespireContainer.Key("queue-deadline"), permitLimit: 1, TimeSpan.FromSeconds(4), queueLimit: 2);

        using var initial = await limiter.AcquireAsync(1);
        using var cancelSecond = new CancellationTokenSource();
        var first = limiter.AcquireAsync(1).AsTask();
        await Task.Delay(1000);
        var second = limiter.AcquireAsync(1, cancelSecond.Token).AsTask();
        using var granted = await first.WaitAsync(TimeSpan.FromSeconds(4));
        await Assert.That(granted.IsAcquired).IsTrue();
        cancelSecond.Cancel();
        await Assert.That(async () => await second).Throws<OperationCanceledException>();
    }

    private static async Task WaitForRedisSegmentPhaseAsync(
        RespireClient client, int segmentMs, bool segmentChanged, long previousSegment)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));

        while (true)
        {
            var now = await client.Server.TimeAsync(timeout.Token);
            var milliseconds = now.ToUnixTimeMilliseconds();
            var segment = milliseconds / segmentMs;
            var phase = milliseconds % segmentMs;

            if ((!segmentChanged || segment != previousSegment) && phase is >= 100 and <= 500)
            {
                return;
            }

            await Task.Delay(10, timeout.Token);
        }
    }

    [Test]
    [Arguments(QueueProcessingOrder.OldestFirst)]
    [Arguments(QueueProcessingOrder.NewestFirst)]
    public async Task QueueAccountingHandlesLargePermitCounts(QueueProcessingOrder order)
    {
        var fixture = Redis74;
        await using var client = await RespireClient.ConnectAsync(fixture.CreateOptions());
        await using var limiter = new RespireCoordination(client).RateLimiters.FixedWindow(
            SharedRespireContainer.Key("queue-large-count"), permitLimit: int.MaxValue, TimeSpan.FromSeconds(30),
            queueLimit: int.MaxValue, queueProcessingOrder: order);

        using var initial = await limiter.AcquireAsync(int.MaxValue);
        var first = limiter.AcquireAsync(int.MaxValue).AsTask();
        // Both requests could otherwise reach Redis before either is queued, and queue in reply order.
        await WaitForQueuedPermitsAsync(limiter, int.MaxValue);

        if (order == QueueProcessingOrder.OldestFirst)
        {
            using var rejected = await limiter.AcquireAsync(10);
            await Assert.That(rejected.IsAcquired).IsFalse();
        }
        else
        {
            var replacement = limiter.AcquireAsync(10).AsTask();
            using var evicted = await first.WaitAsync(TimeSpan.FromSeconds(1));
            await Assert.That(evicted.IsAcquired).IsFalse();
            limiter.Dispose();
            await Assert.That(async () => await replacement).Throws<ObjectDisposedException>();
            return;
        }

        limiter.Dispose();
        await Assert.That(async () => await first).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task TokenBucketRefillsFromRedisTimeAndWaitsForQueuedPermit()
    {
        var fixture = Redis74;
        await using var client = await RespireClient.ConnectAsync(fixture.CreateOptions());
        await using var limiter = new RespireCoordination(client).RateLimiters.TokenBucket(
            SharedRespireContainer.Key("bucket"), tokenLimit: 2, tokensPerPeriod: 1, TimeSpan.FromMilliseconds(100), queueLimit: 1);

        using var acquired = await limiter.AcquireAsync(2);
        await Assert.That(acquired.IsAcquired).IsTrue();
        var waiting = limiter.AcquireAsync(1).AsTask();
        using var lease = await waiting.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.That(lease.IsAcquired).IsTrue();
    }

    [Test]
    public async Task NewestFirstQueueDropsOldestWaiter()
    {
        var fixture = Redis74;
        await using var client = await RespireClient.ConnectAsync(fixture.CreateOptions());
        await using var limiter = new RespireCoordination(client).RateLimiters.FixedWindow(
            SharedRespireContainer.Key("newest"), permitLimit: 1, window: TimeSpan.FromSeconds(2), queueLimit: 1,
            queueProcessingOrder: QueueProcessingOrder.NewestFirst);
        using var initial = await limiter.AcquireAsync(1);
        await Assert.That(initial.IsAcquired).IsTrue();

        var oldest = limiter.AcquireAsync(1).AsTask();
        await WaitForQueuedPermitsAsync(limiter, 1);
        var newest = limiter.AcquireAsync(1).AsTask();
        using var evicted = await oldest.WaitAsync(TimeSpan.FromSeconds(1));
        await Assert.That(evicted.IsAcquired).IsFalse();
        await Assert.That(evicted.TryGetMetadata(MetadataName.RetryAfter, out _)).IsFalse();
        using var granted = await newest.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(granted.IsAcquired).IsTrue();
    }

    [Test]
    public async Task DisposingLimiterFailsQueuedAcquisition()
    {
        var fixture = Redis74;
        await using var client = await RespireClient.ConnectAsync(fixture.CreateOptions());
        var limiter = new RespireCoordination(client).RateLimiters.FixedWindow(
            SharedRespireContainer.Key("dispose"), permitLimit: 1, window: TimeSpan.FromSeconds(10), queueLimit: 1);
        using var initial = await limiter.AcquireAsync(1);
        var queued = limiter.AcquireAsync(1).AsTask();

        await limiter.DisposeAsync();
        await Assert.That(async () => await queued).Throws<ObjectDisposedException>();
    }

    private static async Task WaitForQueuedPermitsAsync(RateLimiter limiter, int permits)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (limiter.GetStatistics()!.CurrentQueuedCount != permits)
        {
            await Task.Delay(1, timeout.Token);
        }
    }

    private static async Task WaitForRedisWindowPhaseAsync(RespireClient client, int widthMs, int minimum, int maximum)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (true)
        {
            using var response = await client.ExecuteAsync("TIME", [], cancellationToken: timeout.Token);
            var seconds = long.Parse(response[0].AsString(), System.Globalization.CultureInfo.InvariantCulture);
            var microseconds = long.Parse(response[1].AsString(), System.Globalization.CultureInfo.InvariantCulture);
            var milliseconds = seconds * 1000 + microseconds / 1000;
            var phase = (int)(milliseconds % widthMs);

            if (phase >= minimum && phase <= maximum)
            {
                return;
            }

            await Task.Delay(5, timeout.Token);
        }
    }
}
