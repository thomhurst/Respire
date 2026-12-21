using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.IntegrationTests;

[ClassDataSource<RedisTestContainer>(Shared = SharedType.Keyed, Key = TestConstraints.ClientCacheServer)]
public class ProtectedCacheParityTests(RedisTestContainer fixture)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(1);
    private static readonly RespireCacheAsideOptions Options = new() { StaleWhileRevalidate = Ttl };

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReplacementAndDeletionFencePendingFills(bool useFake)
    {
        await using var fake = useFake ? new RespireFakeServer() : null;
        await using var first = await ConnectAsync(fake);
        await using var second = await ConnectAsync(fake);
        string key = Guid.NewGuid().ToString();

        var result = await first.GetOrSetAsync<string>(key, Options, async ct =>
        {
            await Assert.That((await second.GetProtectedAsync<string>(key, ct)).Found).IsFalse();
            await second.SetProtectedAsync(key, "winner", Options, Ttl, ct);
            return "late";
        }, Ttl);

        await Assert.That(result).IsEqualTo("winner");

        foreach (RespireClient client in new[] { first, second })
        {
            var read = await client.GetProtectedAsync<string>(key);
            await Assert.That(read.Found).IsTrue();
            await Assert.That(read.IsStale).IsFalse();
            await Assert.That(read.Value).IsEqualTo("winner");
        }

        using var remaining = await first.ExecuteAsync("PTTL", key);
        await Assert.That(remaining.AsInteger() is > 60_000 and <= 120_000).IsTrue();
        await first.DeleteAsync(key);
        await first.GetOrSetAsync<string>(key, Options, async ct =>
        {
            await second.DeleteAsync(key, ct);
            return "deleted";
        }, Ttl);
        await Assert.That((await second.GetProtectedAsync<string>(key)).Found).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NullRefreshOnlyRemovesItsOwnGeneration(bool useFake)
    {
        await using var fake = useFake ? new RespireFakeServer() : null;
        await using var first = await ConnectAsync(fake);
        await using var second = await ConnectAsync(fake);
        string key = Guid.NewGuid().ToString();
        var options = Options with
        {
            RemoveOnNull = true
        };

        await first.SetProtectedAsync(key, "old", options, Ttl);
        await first.ExpireAsync(key, TimeSpan.FromSeconds(45));
        await Assert.That((await second.GetProtectedAsync<string>(key)).IsStale).IsTrue();
        await first.GetOrSetAsync<string>(key, options, async ct =>
        {
            var contender = await second.GetOrSetAsync<string>(key, options, _ => throw new Exception(), Ttl, ct);
            await Assert.That(contender).IsEqualTo("old");
            await second.SetProtectedAsync(key, "new", options, DateTimeOffset.UtcNow.AddMinutes(1), ct);
            return null;
        }, Ttl);
        await Assert.That((await second.GetProtectedAsync<string>(key)).Value).IsEqualTo("new");

        await first.ExpireAsync(key, TimeSpan.FromSeconds(45));
        await first.GetOrSetAsync<string>(key, Options, _ => ValueTask.FromResult<string?>(null), Ttl);
        await Assert.That((await second.GetProtectedAsync<string>(key)).Value).IsEqualTo("new");
        await first.GetOrSetAsync<string>(key, options, _ => ValueTask.FromResult<string?>(null), Ttl);
        await Assert.That(await second.ExistsAsync(key)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ErrorFallbackRechecksGenerationAndNeverHidesCancellation(bool useFake)
    {
        await using var fake = useFake ? new RespireFakeServer() : null;
        await using var client = await ConnectAsync(fake);
        string key = Guid.NewGuid().ToString();
        var options = Options with
        {
            ServeStaleOnError = true
        };

        await client.SetProtectedAsync(key, 0, options, Ttl);
        await client.ExpireAsync(key, TimeSpan.FromSeconds(45));
        var fallback = await client.GetOrSetAsync<int>(key, options, _ => throw new InvalidOperationException(), Ttl);
        await Assert.That(fallback).IsEqualTo(0);
        using var remaining = await client.ExecuteAsync("PTTL", key);
        await Assert.That(remaining.AsInteger() is > 0 and <= 45_000).IsTrue();
        await Assert.That((await client.GetProtectedAsync<int>(key)).IsStale).IsTrue();
        await Assert.That(async () => await client.GetOrSetAsync<int>(key, options,
            _ => throw new OperationCanceledException(), Ttl)).ThrowsExactly<OperationCanceledException>();

        await Assert.That(async () => await client.GetOrSetAsync<int>(key, options, async ct =>
        {
            await client.DeleteAsync(key, ct);
            throw new InvalidOperationException();
        }, Ttl)).ThrowsExactly<InvalidOperationException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RetainingTheGenerationDoesNotExtendFallback(bool useFake)
    {
        await using var fake = useFake ? new RespireFakeServer() : null;
        await using var client = await ConnectAsync(fake);
        string key = Guid.NewGuid().ToString();
        var options = Options with
        {
            ServeStaleOnError = true,
            LockTimeout = Ttl
        };

        await client.GetOrSetAsync<string>(key, options, _ => ValueTask.FromResult<string?>("old"), Ttl);
        await client.ExpireAsync(key, TimeSpan.FromSeconds(45));
        await Assert.That(async () => await client.GetOrSetAsync<string>(key, options, async ct =>
        {
            // Acquisition added at least 15 seconds of retention. Only that retention remains.
            await client.ExpireAsync(key, TimeSpan.FromSeconds(10), cancellationToken: ct);
            throw new InvalidOperationException();
        }, Ttl)).ThrowsExactly<InvalidOperationException>();
        await Assert.That(await client.ExistsAsync(key)).IsTrue();
        await Assert.That((await client.GetProtectedAsync<string>(key)).Found).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NullEarlyRefreshWithoutALeaseStillChecksTheGeneration(bool useFake)
    {
        await using var fake = useFake ? new RespireFakeServer() : null;
        await using var client = await ConnectAsync(fake);
        string key = Guid.NewGuid().ToString();
        var options = new RespireCacheAsideOptions
        {
            DistributedSingleFlight = false,
            EarlyRefreshBeta = double.MaxValue,
            RemoveOnNull = true
        };

        await client.SetProtectedAsync(key, "old", options, Ttl);
        await client.GetOrSetAsync<string>(key, options, async ct =>
        {
            await client.SetProtectedAsync(key, "new", options, Ttl, ct);
            return null;
        }, Ttl);
        await Assert.That((await client.GetProtectedAsync<string>(key)).Value).IsEqualTo("new");
        await client.GetOrSetAsync<string>(key, options, _ => ValueTask.FromResult<string?>(null), Ttl);
        await Assert.That(await client.ExistsAsync(key)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InterfaceViewsReplaceAndReadThePrefixedEntry(bool useFake)
    {
        await using var fake = useFake ? new RespireFakeServer() : null;
        await using var client = await ConnectAsync(fake);
        string prefix = Guid.NewGuid() + ":";
        IRespireClient view = client.WithKeyPrefix(prefix).WithoutClientCache();

        await view.SetProtectedAsync("key", "value", Options, Ttl);

        var read = await view.GetProtectedAsync<string>("key");
        await Assert.That(read.Value).IsEqualTo("value");
        await Assert.That(read.IsStale).IsFalse();
        await Assert.That((await client.GetProtectedAsync<string>(prefix + "key")).Value).IsEqualTo("value");
        await Assert.That((await client.GetProtectedAsync<string>("key")).Found).IsFalse();
    }

    private ValueTask<RespireClient> ConnectAsync(RespireFakeServer? fake)
    {
        return RespireClient.ConnectAsync(fake?.CreateOptions() ?? RespireOptions.Parse(fixture.IsolatedConnectionString));
    }
}
