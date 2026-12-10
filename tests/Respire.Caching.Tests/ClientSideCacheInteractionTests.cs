using System.Buffers;
using Microsoft.Extensions.Caching.Distributed;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Caching.Tests;

[ClassDataSource<RedisTestContainer>(Shared = SharedType.PerTestSession)]
public class ClientSideCacheInteractionTests(RedisTestContainer fixture)
{
    [Test]
    public async Task AbsoluteOnlyReadsShareLocalHitsAndObserveExternalWrites()
    {
        await using RespireClient reader = await ConnectWithClientCacheAsync();
        await using RespireClient writer = await RespireClient.ConnectAsync(fixture.IsolatedConnectionString);
        var options = new RespireCacheOptions { InstanceName = "cache:", DisableSlidingExpiration = true };
        await using var cache = reader.AsDistributedCache(options);
        await using var other = writer.AsDistributedCache(options);
        var expiry = new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5) };
        await other.SetAsync("key", [1], expiry);
        byte[]? first = await cache.GetAsync("key");
        await Assert.That(first).IsEquivalentTo(new byte[] { 1 });
        first![0] = 99;

        var local = reader.ClientSideCache!;
        long hits = local.GetStatistics().Hits;
        var destination = new ArrayBufferWriter<byte>();
        await Assert.That(cache.TryGet("key", destination)).IsTrue();
        await Assert.That(destination.WrittenSpan.ToArray()).IsEquivalentTo(new byte[] { 1 });
        await Assert.That(local.GetStatistics().Hits).IsEqualTo(hits + 1);

        var invalidated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = local.SubscribeInvalidations("cache:key", _ => invalidated.TrySetResult());
        await other.SetAsync("key", [2], expiry);
        await invalidated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(cache.Get("key")).IsEquivalentTo(new byte[] { 2 });

        await cache.RemoveAsync("key");
        await Assert.That(await cache.TryGetAsync("key", destination)).IsFalse();
        await Assert.That(await cache.GetAsync("key")).IsNull();
        await Assert.That(destination.WrittenCount).IsEqualTo(1);
    }

    [Test]
    public async Task CacheOperationsKeepUnrelatedClientSideCacheEntries()
    {
        await using RespireClient client = await ConnectWithClientCacheAsync();
        var cache = new RespireDistributedCache(client);
        string unrelated = $"unrelated:{Guid.NewGuid():N}";
        string entry = $"entry:{Guid.NewGuid():N}";
        await client.SetAsync(unrelated, (RespireValue)"value");
        await client.GetStringAsync(unrelated);
        int resident = client.ClientSideCache!.Count;
        await Assert.That(resident).IsGreaterThanOrEqualTo(1);

        // The cache scripts touch only their own key, so they must not flush other local entries.
        await cache.SetAsync(entry, new byte[16], new DistributedCacheEntryOptions { SlidingExpiration = TimeSpan.FromMinutes(5) });
        await cache.GetAsync(entry);
        await cache.TryGetAsync(entry, new ArrayBufferWriter<byte>());
        await cache.RefreshAsync(entry);

        long hits = client.ClientSideCache.GetStatistics().Hits;
        await Assert.That(await client.GetStringAsync(unrelated)).IsEqualTo("value");
        await Assert.That(client.ClientSideCache.GetStatistics().Hits).IsEqualTo(hits + 1);
        await Assert.That(client.ClientSideCache.Count).IsEqualTo(resident);
    }

    // Process-wide bytes, because reply continuations run on the receive loop. The budget is a
    // fixed ceiling well above the ~1.3 KB a hit costs, and far below the ~6.9 KB it cost when every
    // read flushed the client-side cache twice. The test runner records Respire command spans, so
    // command spans stay off here: each recorded span adds about 1.6 KB per call and would push the
    // measurement over the budget without any change to the hit path.
    [Test, NotInParallel]
    public async Task BufferWriterHitStaysWithinAllocationBudget()
    {
        const int Iterations = 2_000;
        const long BudgetPerCall = 2_048;
        var tracing = RespireTracing.Configuration;
        RespireTracing.Configure(new() { CommandFilter = static _ => false });
        long perCall;

        try
        {
            await using RespireClient client = await ConnectWithClientCacheAsync();
            var cache = new RespireDistributedCache(client);
            string key = $"budget:{Guid.NewGuid():N}";
            await cache.SetAsync(key, new byte[64], new DistributedCacheEntryOptions());
            var writer = new ArrayBufferWriter<byte>(256);

            for (int i = 0; i < Iterations; i++)
            {
                writer.ResetWrittenCount();
                await cache.TryGetAsync(key, writer);
            }

            long before = GC.GetTotalAllocatedBytes(precise: true);

            for (int i = 0; i < Iterations; i++)
            {
                writer.ResetWrittenCount();
                await cache.TryGetAsync(key, writer);
            }

            perCall = (GC.GetTotalAllocatedBytes(precise: true) - before) / Iterations;
        }
        finally
        {
            RespireTracing.Configure(tracing);
        }

        await Assert.That(perCall).IsLessThanOrEqualTo(BudgetPerCall);
    }

    private async Task<RespireClient> ConnectWithClientCacheAsync()
    {
        return await RespireClient.ConnectAsync(RespireOptions.Parse(fixture.IsolatedConnectionString) with
        {
            ClientSideCache = new RespireClientSideCacheOptions(),
        });
    }
}
