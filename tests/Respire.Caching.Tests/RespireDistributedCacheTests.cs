using System.Diagnostics;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Caching.Distributed;
using Respire.Commands;
using Respire.Infrastructure;
using Respire.Networking;
using Respire.Tests.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Caching.Tests;

[ClassDataSource<RedisTestContainer>(Shared = SharedType.PerTestSession)]
public class RespireDistributedCacheTests(RedisTestContainer fixture)
{
    // CLIENT PAUSE ALL stalls every client of a server, so the pause tests run on a server only they
    // use, one at a time, instead of pausing the session-wide server under every other test.
    private const string ClientPause = "client-pause";

    [ClassDataSource<RedisTestContainer>(Shared = SharedType.Keyed, Key = ClientPause)]
    public required RedisTestContainer PausableServer
    {
        get; init;
    }

    private RedisTestContainer Server =>
        TestContext.Current!.Metadata.TestDetails.Categories.Contains(ClientPause) ? PausableServer : fixture;

    [Test]
    public async Task DecoratorForwardsCacheAsideConfigurationErrorWithoutRunningFactory()
    {
        IRespireClient decorator = new ScriptInterceptingClient(Client, static (_, send) => send());
        var calls = 0;
        await Assert.That(async () => await decorator.GetOrSetAsync<string>("key", _ =>
        {
            calls++;
            return ValueTask.FromResult<string?>("unused");
        }, TimeSpan.FromSeconds(1))).ThrowsExactly<InvalidOperationException>();
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task DecoratorForwardsCacheAsideToEnabledClient()
    {
        await using var client = await RespireClient.ConnectAsync(RespireOptions.Parse(Server.IsolatedConnectionString) with
        {
            ClientSideCache = new RespireClientSideCacheOptions()
        });
        IRespireClient decorator = new ScriptInterceptingClient(client, static (_, send) => send());
        var calls = 0;
        var key = $"decorator-cache-aside:{Guid.NewGuid():N}";

        var value = await decorator.GetOrSetAsync<string>(key, _ =>
        {
            calls++;
            return ValueTask.FromResult<string?>("created");
        }, TimeSpan.FromMinutes(1));

        await Assert.That(value).IsEqualTo("created");
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(await Client.GetStringAsync(key)).IsEqualTo("created");
    }

    private RespireClient? _client;
    private RespireDistributedCache? _cache;
    // TUnit creates a test instance per case; retain its pause only for failure cleanup.
    private Task? _serverPause;

    private RespireClient Client => _client!;

    private RespireDistributedCache Cache => _cache!;

    [Before(Test)]
    public async Task InitializeAsync()
    {
        _client = await RespireClient.ConnectAsync(Server.IsolatedConnectionString);
        _cache = new RespireDistributedCache(_client);
    }

    [After(Test)]
    public async ValueTask DisposeAsync()
    {
        try
        {
            // A failed assertion must not leave the shared server paused for the next test.
            if (_serverPause is not null)
            {
                await _serverPause.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            if (_cache is not null)
            {
                await Cache.DisposeAsync();
            }

            if (_client is not null)
            {
                await Client.DisposeAsync();
            }
        }
    }

    private async Task<long> PttlAsync(string key)
    {
        using var result = await Client.ExecuteAsync("PTTL", key);
        return result.AsInteger();
    }

    [Test]
    public async Task AbsoluteOnlyDecoratorReadsExistingSlidingEntryWithoutExtendingItsTtl()
    {
        const string Key = "legacy-sliding";
        byte[] value = [0, 255];
        await Cache.SetAsync(Key, value, new() { SlidingExpiration = TimeSpan.FromMinutes(5) });
        await Client.Keys.ExpireAsync(Key, TimeSpan.FromMinutes(1));

        var decorator = new ScriptInterceptingClient(Client, static (_, send) => send());
        await using var cache = decorator.AsDistributedCache(new() { DisableSlidingExpiration = true });
        await Assert.That(await cache.GetAsync(Key)).IsEquivalentTo(value);
        await cache.RefreshAsync(Key);
        long ttl = await PttlAsync(Key);
        await Assert.That(ttl).IsGreaterThan(0);
        await Assert.That(ttl).IsLessThanOrEqualTo(60_000);
        await Assert.That(decorator.ScriptCalls).IsEqualTo(0);
    }

    [Test]
    public async Task SetAndGet_RoundTripsBytes()
    {
        var value = Encoding.UTF8.GetBytes("hello distributed cache");

        await Cache.SetAsync("roundtrip", value, new DistributedCacheEntryOptions());
        var fetched = await Cache.GetAsync("roundtrip");

        await Assert.That(fetched).IsNotNull();
        await Assert.That(fetched!.SequenceEqual(value)).IsTrue();
    }

    [Test]
    public async Task TrackedCacheOperations_AcceptLongCommandTimeout()
    {
        await using var client = await RespireClient.ConnectAsync(
            RespireOptions.Parse(Server.IsolatedConnectionString) with { CommandTimeout = TimeSpan.FromDays(50) });
        await using var cache = new RespireDistributedCache(client);
        var options = new DistributedCacheEntryOptions { SlidingExpiration = TimeSpan.FromMinutes(5) };
        byte[] value = [42];

        await Cache.SetAsync("long-timeout-read", value, options);
        await cache.SetAsync("long-timeout-write", value, options);
        await Assert.That(await Cache.GetAsync("long-timeout-write")).IsEquivalentTo(value);
        await Assert.That(await cache.GetAsync("long-timeout-read")).IsEquivalentTo(value);

        // Age only the Redis TTL so Refresh must restore it from the sliding metadata.
        await Client.Keys.ExpireAsync("long-timeout-read", TimeSpan.FromMinutes(1));
        await cache.RefreshAsync("long-timeout-read");
        await Assert.That(await PttlAsync("long-timeout-read")).IsGreaterThan(60_000);
    }

    [Test]
    public async Task Get_MissingKey_ReturnsNull()
    {
        var fetched = await Cache.GetAsync("does-not-exist");

        await Assert.That(fetched).IsNull();
    }

    [Test]
    public async Task Remove_DeletesEntry()
    {
        await Cache.SetAsync("removable", [1, 2, 3], new DistributedCacheEntryOptions());

        await Cache.RemoveAsync("removable");

        await Assert.That(await Cache.GetAsync("removable")).IsNull();
    }

    [Test]
    public async Task Remove_WithLongCommandTimeout_DeletesEntry()
    {
        const string key = "remove-long-timeout";
        await Cache.SetAsync(key, [1, 2, 3], new DistributedCacheEntryOptions());

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await RespireClient.ConnectAsync(
            RespireOptions.Parse(Server.IsolatedConnectionString) with { CommandTimeout = TimeSpan.FromDays(50) },
            limit.Token);
        await using var cache = new RespireDistributedCache(client);

        await cache.RemoveAsync(key, limit.Token);

        await Assert.That(await Cache.GetAsync(key)).IsNull();
    }

    [Test]
    public async Task Set_WithoutExpiration_HasNoTtl()
    {
        await Cache.SetAsync("no-ttl", [42], new DistributedCacheEntryOptions());

        await Assert.That(await PttlAsync("no-ttl")).IsEqualTo(-1);
    }

    [Test]
    public async Task Overwrite_WithoutExpiration_ClearsPreviousTtl()
    {
        var options = new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5) };
        await Cache.SetAsync("clear-ttl", [1], options);
        await Assert.That(await PttlAsync("clear-ttl")).IsGreaterThan(0);

        await Cache.SetAsync("clear-ttl", [2], new DistributedCacheEntryOptions());

        await Assert.That(await PttlAsync("clear-ttl")).IsEqualTo(-1);
    }

    [Test]
    public async Task AbsoluteExpirationRelativeToNow_ExpiresEntry()
    {
        var options = new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(1) };
        await Cache.SetAsync("short-lived", [1], options);

        await Assert.That(await Cache.GetAsync("short-lived")).IsNotNull();

        await Task.Delay(TimeSpan.FromSeconds(2));
        await Assert.That(await Cache.GetAsync("short-lived")).IsNull();
    }

    [Test]
    public async Task AbsoluteExpiration_InThePast_Throws()
    {
        var options = new DistributedCacheEntryOptions { AbsoluteExpiration = DateTimeOffset.UtcNow.AddMinutes(-1) };

        var threw = false;

        try
        {
            await Cache.SetAsync("past", [1], options);
        }
        catch (ArgumentOutOfRangeException)
        {
            threw = true;
        }

        await Assert.That(threw).IsTrue();
    }

    [Test]
    public async Task StaleAbsoluteExpiration_IsIgnoredWhenRelativeTakesPrecedence()
    {
        // A reused options instance can carry a passed AbsoluteExpiration alongside a later,
        // valid AbsoluteExpirationRelativeToNow; the relative value wins, so the dead absolute
        // must not be validated.
        var options = new DistributedCacheEntryOptions
        {
            AbsoluteExpiration = DateTimeOffset.UtcNow.AddMinutes(-1),
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5),
        };

        await Cache.SetAsync("stale-absolute", [1], options);

        await Assert.That(await Cache.GetAsync("stale-absolute")).IsNotNull();
        var pttl = await PttlAsync("stale-absolute");
        await Assert.That(pttl).IsGreaterThan(0);
        await Assert.That(pttl).IsLessThanOrEqualTo((long)TimeSpan.FromMinutes(5).TotalMilliseconds);
    }

    [Test]
    public async Task SlidingExpiration_GetExtendsLife()
    {
        var slidingWindow = TimeSpan.FromMinutes(5);
        var options = new DistributedCacheEntryOptions { SlidingExpiration = slidingWindow };
        await Cache.SetAsync("sliding", [7], options);

        // Age the Redis TTL without changing the sliding metadata. Timer delays can exceed
        // a short expiry under CI contention before Get has any chance to refresh it.
        for (var i = 0; i < 3; i++)
        {
            await Client.Keys.ExpireAsync("sliding", TimeSpan.FromMinutes(1));
            await Assert.That(await PttlAsync("sliding")).IsLessThanOrEqualTo(60_000);
            await Assert.That(await Cache.GetAsync("sliding")).IsNotNull();
            var refreshedTtl = await PttlAsync("sliding");
            await Assert.That(refreshedTtl).IsGreaterThan(60_000);
            await Assert.That(refreshedTtl).IsLessThanOrEqualTo((long)slidingWindow.TotalMilliseconds);
        }

        // Redis expiry remains authoritative: a read must not resurrect an expired entry.
        await Client.Keys.ExpireAsync("sliding", TimeSpan.Zero);
        await Assert.That(await Cache.GetAsync("sliding")).IsNull();
    }

    [Test]
    public async Task Refresh_ExtendsSlidingEntry()
    {
        var slidingWindow = TimeSpan.FromMinutes(5);
        var options = new DistributedCacheEntryOptions { SlidingExpiration = slidingWindow };
        await Cache.SetAsync("refreshable", [9], options);

        // Age only the server TTL; retain the sliding-window metadata that Refresh must apply.
        await Client.Keys.ExpireAsync("refreshable", TimeSpan.FromMinutes(1));
        var beforeRefresh = await PttlAsync("refreshable");
        await Assert.That(beforeRefresh).IsGreaterThan(0);
        await Assert.That(beforeRefresh).IsLessThanOrEqualTo(60_000);

        await Cache.RefreshAsync("refreshable");

        // Inspect Redis directly before Get, which would itself refresh the entry.
        var afterRefresh = await PttlAsync("refreshable");
        await Assert.That(afterRefresh).IsGreaterThan(60_000);
        await Assert.That(afterRefresh).IsLessThanOrEqualTo((long)slidingWindow.TotalMilliseconds);
        await Assert.That(await Cache.GetAsync("refreshable")).IsNotNull();
    }

    [Test]
    public async Task SlidingExpiration_AbsoluteCapWins()
    {
        var options = new DistributedCacheEntryOptions
        {
            SlidingExpiration = TimeSpan.FromSeconds(2),
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(3),
        };
        await Cache.SetAsync("capped", [5], options);

        // Keep touching well within the sliding window; the absolute cap must still kill it.
        for (var i = 0; i < 7; i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(600));
            await Cache.GetAsync("capped");
        }

        await Assert.That(await Cache.GetAsync("capped")).IsNull();
    }

    [Test]
    public async Task InstanceName_IsolatesCachesAndPrefixesKeys()
    {
        var cacheA = new RespireDistributedCache(Client, new RespireCacheOptions { InstanceName = "a:" });
        var cacheB = new RespireDistributedCache(Client, new RespireCacheOptions { InstanceName = "b:" });

        await cacheA.SetAsync("shared-key", [1], new DistributedCacheEntryOptions());

        await Assert.That(await cacheA.GetAsync("shared-key")).IsNotNull();
        await Assert.That(await cacheB.GetAsync("shared-key")).IsNull();
        await Assert.That(await Client.ExistsAsync("a:shared-key")).IsTrue();
    }

    [Test]
    public async Task SyncApis_RoundTrip()
    {
        var value = new byte[] { 10, 20, 30 };
        var options = new DistributedCacheEntryOptions { SlidingExpiration = TimeSpan.FromMinutes(1) };

        await Task.Run(() =>
        {
            Cache.Set("sync-key", value, options);
            var fetched = Cache.Get("sync-key");

            if (fetched is null || !fetched.SequenceEqual(value))
            {
                throw new InvalidOperationException("Sync Get returned a different value than Set stored.");
            }

            Cache.Refresh("sync-key");
            Cache.Remove("sync-key");
        });

        await Assert.That(await Cache.GetAsync("sync-key")).IsNull();
    }

    [Test]
    public async Task RemoveAsync_PreCanceledToken_ThrowsAndLeavesEntry()
    {
        await Cache.SetAsync("cancel-remove", [1], new DistributedCacheEntryOptions());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var threw = false;

        try
        {
            await Cache.RemoveAsync("cancel-remove", cts.Token);
        }
        catch (OperationCanceledException)
        {
            threw = true;
        }

        await Assert.That(threw).IsTrue();
        await Assert.That(await Cache.GetAsync("cancel-remove")).IsNotNull();
    }

    [Test]
    public async Task RemoveAsync_WrappedClient_CancellationStopsTheWait()
    {
        var keys = new BlockingUnlinkKeyCommands(Client.Keys);
        var removalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRemoval = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var removalResult = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wrappedClient = new ScriptInterceptingClient(Client, async (_, send) =>
        {
            removalStarted.TrySetResult();
            await releaseRemoval.Task;
            var result = await send();
            removalResult.TrySetResult(result.AsInteger());
            return result;
        }, keys, ignoreScriptCancellation: true);
        await using var cache = new RespireDistributedCache(wrappedClient);
        using var cts = new CancellationTokenSource();
        var removal = cache.RemoveAsync("cancel-wrapped-remove", cts.Token);

        try
        {
            // Cancel only once the wrapped script is pending. A startup timer can expire
            // during lease placement on a loaded runner, before there is a late send to test.
            await removalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cts.Cancel();
            await Assert.That(async () => await removal.WaitAsync(TimeSpan.FromSeconds(2)))
                .Throws<OperationCanceledException>();
            keys.Complete();
            await Cache.SetAsync("cancel-wrapped-remove", [2], new DistributedCacheEntryOptions());

            releaseRemoval.TrySetResult();
            await Assert.That(await removalResult.Task.WaitAsync(TimeSpan.FromSeconds(2))).IsEqualTo(0);
            var survivor = await Cache.GetAsync("cancel-wrapped-remove");
            await Assert.That(survivor).IsNotNull();
            await Assert.That(survivor!.SequenceEqual(new byte[] { 2 })).IsTrue();
        }
        finally
        {
            cts.Cancel();
            keys.Complete();
            releaseRemoval.TrySetResult();
        }
    }

    [Test]
    public async Task RemoveAsync_WrappedClient_GrowsLeaseAfterExpiredRemovalAttempt()
    {
        await Cache.SetAsync("slow-wrapped-remove", [1], new DistributedCacheEntryOptions());
        var observedLeases = new List<TimeSpan>();
        ScriptInterceptingClient? slowClient = null;
        slowClient = new ScriptInterceptingClient(Client, async (call, send) =>
        {
            observedLeases.Add(slowClient!.LastSetExpiry.TimeToLive!.Value);

            if (call == 1)
            {
                // Expire the first lease explicitly. Fixed sleeps can overrun both the
                // original lease and its replacement on a loaded CI runner.
                await Client.ExpireAsync(slowClient.LastSetKey, TimeSpan.Zero);
                var rejected = await send();
                await Assert.That(rejected.AsInteger()).IsEqualTo(0);
                await Assert.That(await Cache.GetAsync("slow-wrapped-remove")).IsNotNull();
                return rejected;
            }

            return await send();
        });
        await using var cache = new RespireDistributedCache(slowClient)
        {
            WrappedRemovalMinimumLeaseTtl = TimeSpan.FromSeconds(1),
            WrappedRemovalMaximumLeaseTtl = TimeSpan.FromSeconds(4)
        };

        await cache.RemoveAsync("slow-wrapped-remove").WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(slowClient.ScriptCalls).IsEqualTo(2);
        await Assert.That(observedLeases[1]).IsGreaterThan(observedLeases[0]);
        await Assert.That(observedLeases[1]).IsLessThanOrEqualTo(TimeSpan.FromSeconds(4));
        await Assert.That(await Cache.GetAsync("slow-wrapped-remove")).IsNull();
    }

    [Test]
    public async Task RemoveAsync_WrappedClient_CoLocatesLeaseWithCacheKey()
    {
        const string key = "wrapped-remove";
        var prefixedClient = (RespireClient)Client.WithKeyPrefix("tenant:");
        var wrappedClient = new ScriptInterceptingClient(prefixedClient, (_, send) => send());
        await using var cache = new RespireDistributedCache(wrappedClient);
        await cache.SetAsync(key, [1], new DistributedCacheEntryOptions());

        await cache.RemoveAsync(key);

        await Assert.That(prefixedClient.ResolveKey(wrappedClient.LastSetKey).ClusterSlot)
            .IsEqualTo(wrappedClient.ResolveKey(key).ClusterSlot);
    }

    [Test]
    public async Task RemoveAsync_WrappedClient_AttemptsRemovalAtLeaseCap()
    {
        await Cache.SetAsync("slow-lease-placement", [1], new DistributedCacheEntryOptions());
        var slowClient = new ScriptInterceptingClient(
            Client,
            (_, send) => send(),
            setDelay: TimeSpan.FromMilliseconds(500));
        await using var cache = new RespireDistributedCache(slowClient)
        {
            WrappedRemovalTimeout = TimeSpan.FromSeconds(3),
        };

        await cache.RemoveAsync("slow-lease-placement").WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(slowClient.SetCalls).IsEqualTo(2);
        await Assert.That(slowClient.ScriptCalls).IsEqualTo(1);
        await Assert.That(await Cache.GetAsync("slow-lease-placement")).IsNull();
    }

    [Test]
    public async Task RemoveAsync_MemberPinningClient_KeepsWrappedLeaseOnPinnedMember()
    {
        const string key = "pinned-wrapped-remove";
        await Cache.SetAsync(key, [1], new DistributedCacheEntryOptions());
        // The leased delete loses its reply, so the cache revokes the lease. Every call of the
        // removal, the revocation included, must reach the member pinned when the removal started.
        // The slow placement would outlast half of the default 250 ms lease, so a member cache
        // that ignored this cache's 10-second lease would place the lease twice.
        var pinned = new ScriptInterceptingClient(
            Client,
            (_, _) => throw new IOException("reply lost"),
            setDelay: TimeSpan.FromMilliseconds(200));
        var switching = MemberPinningProxy.Create(Client, pinned);
        await using var cache = new RespireDistributedCache(switching.Client)
        {
            // Revocation on the pinned member returns at once; a missed revocation would wait for expiry.
            WrappedRemovalMinimumLeaseTtl = TimeSpan.FromSeconds(10),
            WrappedRemovalMaximumLeaseTtl = TimeSpan.FromSeconds(20),
            WrappedRemovalTimeout = TimeSpan.FromSeconds(30),
        };
        switching.UnpinnedCalls.Clear();
        Exception? failure = null;

        try
        {
            await cache.RemoveAsync(key).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception error)
        {
            failure = error;
        }

        await Assert.That(failure).IsTypeOf<IOException>();
        await Assert.That(switching.PinCount).IsEqualTo(1);
        await Assert.That(switching.UnpinnedCalls).IsEmpty();
        await Assert.That(pinned.SetCalls).IsEqualTo(1);
        await Assert.That(pinned.ScriptCalls).IsEqualTo(1);
        await Assert.That(await Client.Keys.ExistsAsync(pinned.LastSetKey)).IsFalse();
        await Assert.That(await Cache.GetAsync(key)).IsNotNull();
    }

    [Test]
    public async Task RemoveAsync_MemberPinningClient_UsesGuardedRemovalOfPinnedRespireClient()
    {
        const string key = "pinned-wire-remove";
        await Cache.SetAsync(key, [1], new DistributedCacheEntryOptions());
        var unpinned = new ScriptInterceptingClient(Client, (_, send) => send());
        var switching = MemberPinningProxy.Create(unpinned, Client);
        await using var cache = new RespireDistributedCache(switching.Client);
        switching.UnpinnedCalls.Clear();

        await cache.RemoveAsync(key).WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(switching.PinCount).IsEqualTo(1);
        await Assert.That(switching.UnpinnedCalls).IsEmpty();
        await Assert.That(unpinned.SetCalls).IsEqualTo(0);
        await Assert.That(unpinned.ScriptCalls).IsEqualTo(0);
        await Assert.That(await Cache.GetAsync(key)).IsNull();
    }

    [Test]
    public async Task SetAsync_MemberPinningClient_SendsDelayedTtlCorrectionToPinnedMember()
    {
        const string key = "pinned-delayed-set";
        // The set's reply arrives after the delay tolerance, so the cache sends a TTL correction.
        // The set and its correction must both reach the member pinned when the set started.
        var pinned = new ScriptInterceptingClient(Client, async (call, send) =>
        {
            if (call == 1)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1200));
            }

            return await send();
        });
        var unpinned = new ScriptInterceptingClient(Client, (_, send) => send());
        var switching = MemberPinningProxy.Create(unpinned, pinned);
        await using var cache = new RespireDistributedCache(switching.Client);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);

        await cache.SetAsync(key, [1], new DistributedCacheEntryOptions { AbsoluteExpiration = deadline })
            .WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(switching.PinCount).IsEqualTo(1);
        await Assert.That(switching.UnpinnedCalls).IsEmpty();
        await Assert.That(unpinned.ScriptCalls).IsEqualTo(0);
        await Assert.That(pinned.ScriptCalls).IsEqualTo(2);

        // The corrected TTL is derived from the server's clock and the uncorrected one would exceed the
        // remaining time by about the 1200 ms delay, so allow a small clock skew between test host and server.
        var remaining = (long)(deadline - DateTimeOffset.UtcNow).TotalMilliseconds;
        await Assert.That(await PttlAsync(key)).IsLessThanOrEqualTo(remaining + 250);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReadOrRefresh_MemberPinningClient_SendsDelayedTtlCorrectionToPinnedMember(bool refresh)
    {
        var key = refresh ? "pinned-delayed-refresh" : "pinned-delayed-get";
        await Cache.SetAsync(key, [1], new DistributedCacheEntryOptions
        {
            AbsoluteExpiration = DateTimeOffset.UtcNow.AddMinutes(5),
            SlidingExpiration = TimeSpan.FromMinutes(1),
        });
        // The sliding re-arm's reply arrives after the delay tolerance, so the cache sends a TTL
        // correction. The re-arm and its correction must both reach the pinned member.
        var pinned = new ScriptInterceptingClient(Client, async (call, send) =>
        {
            if (call == 1)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1200));
            }

            return await send();
        });
        var unpinned = new ScriptInterceptingClient(Client, (_, send) => send());
        var switching = MemberPinningProxy.Create(unpinned, pinned);
        await using var cache = new RespireDistributedCache(switching.Client);

        if (refresh)
        {
            await cache.RefreshAsync(key).WaitAsync(TimeSpan.FromSeconds(10));
        }
        else
        {
            await Assert.That(await cache.GetAsync(key).WaitAsync(TimeSpan.FromSeconds(10)))
                .IsEquivalentTo(new byte[] { 1 });
        }

        await Assert.That(switching.PinCount).IsEqualTo(1);
        await Assert.That(switching.UnpinnedCalls).IsEmpty();
        await Assert.That(unpinned.ScriptCalls).IsEqualTo(0);
        await Assert.That(pinned.ScriptCalls).IsEqualTo(2);
    }

    [Test]
    public async Task MemberPinningClient_ReusesTheCacheOfAnUnchangedMember()
    {
        const string key = "pinned-wire-roundtrip";
        var unpinned = new ScriptInterceptingClient(Client, (_, send) => send());
        var switching = MemberPinningProxy.Create(unpinned, Client);
        await using var cache = new RespireDistributedCache(switching.Client);

        await cache.SetAsync(key, [7], new DistributedCacheEntryOptions { SlidingExpiration = TimeSpan.FromMinutes(1) });
        await cache.RefreshAsync(key);

        await Assert.That(await cache.GetAsync(key)).IsEquivalentTo(new byte[] { 7 });
        await Assert.That(switching.PinCount).IsEqualTo(3);
        await Assert.That(switching.UnpinnedCalls).IsEmpty();
        await Assert.That(unpinned.ScriptCalls).IsEqualTo(0);
    }

    [Test]
    [NotInParallel(ClientPause), Category(ClientPause)]
    public async Task DelayedSet_CrossingAbsoluteDeadlineWithinDelayTolerance_ExpiresEntry()
    {
        const string Key = "delayed-set";
        await using var writer = await RespireClient.ConnectAsync(Server.IsolatedConnectionString);
        await using var cache = new RespireDistributedCache(writer);
        await cache.SetAsync(Key, [0], new DistributedCacheEntryOptions());

        using var pause = await Client.ExecuteAsync("CLIENT", "PAUSE", 550, "WRITE");
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(350);
        await cache.SetAsync(Key, [1], new DistributedCacheEntryOptions { AbsoluteExpiration = deadline });

        await Assert.That(DateTimeOffset.UtcNow).IsGreaterThanOrEqualTo(deadline);
        await Assert.That(await Cache.GetAsync(Key)).IsNull();
        await Assert.That(await PttlAsync(Key)).IsEqualTo(-2L);
    }

    // Exercise specific correction inputs directly: first run the set script with a stale TTL,
    // then run the correction with the remainder a delayed sender would derive after its reply.

    private async Task RunDelayedSetAsync(string key, long absexp, long staleTtlMs, long sldexp = -1L)
        => (await Client.Scripts.ExecuteAsync(
            RespireDistributedCache.SetScript, [key],
            [absexp, sldexp, staleTtlMs, new byte[] { 1 }])).Dispose();

    private async Task RunTtlCorrectionAsync(string key, long absexp, long remainingMs, long sldexp = -1L)
        => (await Client.Scripts.ExecuteAsync(
            RespireDistributedCache.CapTtlScript, [key], [absexp, sldexp, remainingMs])).Dispose();

    private async Task RunRefreshCorrectionAsync(string key, long nowTicks)
        => (await Client.Scripts.ExecuteAsync(
            RespireDistributedCache.CapRefreshedTtlScript, [key], [nowTicks])).Dispose();

    [Test]
    public async Task DelayedSet_DeadlinePassedInTransit_CorrectionRemovesEntry()
    {
        var absexp = DateTimeOffset.UtcNow.AddSeconds(30).UtcTicks;
        await RunDelayedSetAsync("dead-on-arrival", absexp, staleTtlMs: 30_000);

        // After the reply the sender found the deadline already behind it.
        await RunTtlCorrectionAsync("dead-on-arrival", absexp, remainingMs: -100);

        await Assert.That(await Cache.GetAsync("dead-on-arrival")).IsNull();
    }

    [Test]
    public async Task DelayedSet_StaleTtlIsShrunkToTheRemainder()
    {
        // The sender computed a 5-minute TTL before the stall; only ~5s of deadline remained
        // once the reply arrived.
        var absexp = DateTimeOffset.UtcNow.AddMinutes(5).UtcTicks;
        await RunDelayedSetAsync("stale-ttl", absexp, staleTtlMs: 300_000);

        await RunTtlCorrectionAsync("stale-ttl", absexp, remainingMs: 5_000);

        var pttl = await PttlAsync("stale-ttl");
        await Assert.That(pttl).IsGreaterThan(0);
        await Assert.That(pttl).IsLessThanOrEqualTo(5_000);
    }

    [Test]
    public async Task DelayedSet_CorrectionNeverExtendsTheTtl()
    {
        var absexp = DateTimeOffset.UtcNow.AddSeconds(5).UtcTicks;
        await RunDelayedSetAsync("shrink-only", absexp, staleTtlMs: 5_000);

        // A correction computed from an even staler clock must not push the TTL out.
        await RunTtlCorrectionAsync("shrink-only", absexp, remainingMs: 300_000);

        await Assert.That(await PttlAsync("shrink-only")).IsLessThanOrEqualTo(5_000);
    }

    [Test]
    public async Task DelayedSet_CorrectionSkipsAConcurrentlyOverwrittenEntry()
    {
        // Another writer overwrote the key (different absexp) between the delayed set and its
        // correction; the correction must leave the newer entry untouched.
        var staleAbsexp = DateTimeOffset.UtcNow.AddSeconds(30).UtcTicks;
        var newerAbsexp = DateTimeOffset.UtcNow.AddMinutes(5).UtcTicks;
        await RunDelayedSetAsync("overwritten", newerAbsexp, staleTtlMs: 300_000);

        await RunTtlCorrectionAsync("overwritten", staleAbsexp, remainingMs: -100);

        await Assert.That(await Cache.GetAsync("overwritten")).IsNotNull();
        await Assert.That(await PttlAsync("overwritten")).IsGreaterThan(250_000);
    }

    [Test]
    public async Task DelayedSet_CorrectionSkipsAnEntryWithADifferentSlidingWindow()
    {
        // Both writers chose the same explicit absolute deadline, but the newer entry slides
        // over a minute while the delayed one slid over 5s; matching on absexp alone would let
        // the old correction shrink the newer entry to its smaller window.
        var absexp = DateTimeOffset.UtcNow.AddMinutes(5).UtcTicks;
        var newerSliding = TimeSpan.FromMinutes(1).Ticks;
        var oldSliding = TimeSpan.FromSeconds(5).Ticks;
        await RunDelayedSetAsync("resliding", absexp, staleTtlMs: 60_000, sldexp: newerSliding);

        await RunTtlCorrectionAsync("resliding", absexp, remainingMs: 5_000, sldexp: oldSliding);

        await Assert.That(await PttlAsync("resliding")).IsGreaterThan(55_000);
    }

    // Same simulation approach for the read path: a sliding read whose send stalled re-arms
    // the TTL from a "now" that was sampled before the stall. The tests run the production
    // get script with that stale timestamp, then the correction with a fresh one.

    private async Task RunDelayedRefreshAsync(string key, long staleNowTicks)
        => (await Client.Scripts.ExecuteAsync(
            RespireDistributedCache.GetAndRefreshScript, [key], ["0", staleNowTicks])).Dispose();

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task DelayedGet_CrossingAbsoluteDeadline_ExpiresOnlyItsOwnReArm(bool replace, bool retryCorrection)
    {
        const string Key = "delayed-get";
        var deadline = DateTimeOffset.UtcNow.AddSeconds(retryCorrection ? 5 : 3);
        var sliding = TimeSpan.FromSeconds(30);
        await Cache.SetAsync(Key, [1], new DistributedCacheEntryOptions
        {
            AbsoluteExpiration = deadline,
            SlidingExpiration = sliding,
        });

        var delayedClient = new ScriptInterceptingClient(Client, async (call, send) =>
        {
            if (call > (retryCorrection ? 2 : 1))
            {
                return await send();
            }

            await Task.Delay(TimeSpan.FromSeconds(retryCorrection && call == 1 ? 2 : 1));
            long previousTtl = call == 2 ? await PttlAsync(Key) : 0;
            var reply = await send();

            try
            {
                var untilDeadline = deadline - DateTimeOffset.UtcNow;
                long ttl = await PttlAsync(Key);
                await Assert.That(ttl).IsGreaterThan((long)untilDeadline.TotalMilliseconds + 500);

                if (retryCorrection && call == 1)
                {
                    return reply;
                }

                if (call == 2)
                {
                    // This pass shortened the original TTL and changed the timestamp the retry must match.
                    await Assert.That(ttl).IsLessThan(previousTtl - 500);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(0, untilDeadline.TotalMilliseconds) + 100));

                if (replace)
                {
                    // An offset-written replacement can share the raw metadata while having
                    // a different live Redis expiration.
                    await RunDelayedSetAsync(Key, deadline.UtcTicks, staleTtlMs: 30_000, sldexp: sliding.Ticks);
                }

                return reply;
            }
            catch
            {
                reply.Dispose();
                throw;
            }
        });
        await using var delayedCache = new RespireDistributedCache(delayedClient);

        await Assert.That(await delayedCache.GetAsync(Key)).IsEquivalentTo(new byte[] { 1 });
        var freshRead = await Cache.GetAsync(Key);

        if (replace)
        {
            await Assert.That(freshRead).IsEquivalentTo(new byte[] { 1 });
        }
        else
        {
            await Assert.That(freshRead).IsNull();
            await Assert.That(await PttlAsync(Key)).IsEqualTo(-2L);
        }
    }

    [Test]
    public async Task GetScript_FlagsOnlyAbsoluteCappedSlidingReArms()
    {
        // Only a sliding re-arm with an absolute deadline in play can be over-extended by a
        // stale "now", so only that shape may trigger the correction round trip.
        var now = DateTimeOffset.UtcNow;
        var sliding = TimeSpan.FromSeconds(30).Ticks;
        await RunDelayedSetAsync("both", now.AddMinutes(5).UtcTicks, staleTtlMs: 30_000, sldexp: sliding);
        await RunDelayedSetAsync("sliding-only", -1L, staleTtlMs: 30_000, sldexp: sliding);
        await RunDelayedSetAsync("absolute-only", now.AddMinutes(5).UtcTicks, staleTtlMs: 300_000);

        using var both = await Client.Scripts.ExecuteAsync(
            RespireDistributedCache.GetAndRefreshScript, ["both"], ["1", now.UtcTicks]);
        using var slidingOnly = await Client.Scripts.ExecuteAsync(
            RespireDistributedCache.GetAndRefreshScript, ["sliding-only"], ["1", now.UtcTicks]);
        using var absoluteOnly = await Client.Scripts.ExecuteAsync(
            RespireDistributedCache.GetAndRefreshScript, ["absolute-only"], ["1", now.UtcTicks]);

        await Assert.That(both[0].AsInteger()).IsEqualTo(1);
        await Assert.That(slidingOnly[0].AsInteger()).IsEqualTo(0);
        await Assert.That(absoluteOnly[0].AsInteger()).IsEqualTo(0);
        await Assert.That(both[1].AsBytes()).IsEquivalentTo(new byte[] { 1 });
    }

    [Test]
    public async Task DelayedRefresh_StaleReArmIsShrunkToTheRemainder()
    {
        // 10s of deadline left, 30s sliding window. A refresh queued a minute "ago" re-arms
        // the full window, stretching the entry ~20s past its deadline.
        var now = DateTimeOffset.UtcNow;
        var absexp = now.AddSeconds(10).UtcTicks;
        var sliding = TimeSpan.FromSeconds(30).Ticks;
        await RunDelayedSetAsync("stale-refresh", absexp, staleTtlMs: 10_000, sldexp: sliding);
        await RunDelayedRefreshAsync("stale-refresh", now.AddMinutes(-1).UtcTicks);
        await Assert.That(await PttlAsync("stale-refresh")).IsGreaterThan(10_000);

        await RunRefreshCorrectionAsync("stale-refresh", DateTimeOffset.UtcNow.UtcTicks);

        var pttl = await PttlAsync("stale-refresh");
        await Assert.That(pttl).IsGreaterThan(0);
        await Assert.That(pttl).IsLessThanOrEqualTo(10_000);
    }

    [Test]
    public async Task DelayedRefresh_CorrectionNeverExtendsTheTtl()
    {
        // A correction computed from an even staler clock sees a large remainder; the PTTL
        // guard must keep it from pushing the TTL out.
        var now = DateTimeOffset.UtcNow;
        var absexp = now.AddSeconds(5).UtcTicks;
        var sliding = TimeSpan.FromSeconds(30).Ticks;
        await RunDelayedSetAsync("no-extend", absexp, staleTtlMs: 5_000, sldexp: sliding);

        await RunRefreshCorrectionAsync("no-extend", now.AddMinutes(-1).UtcTicks);

        await Assert.That(await PttlAsync("no-extend")).IsLessThanOrEqualTo(5_000);
    }

    [Test]
    public async Task DelayedRefresh_CorrectionNeverDeletesASkewedEntry()
    {
        // A Microsoft writer's negative clock offset makes absexp read as already past on a
        // live key. The correction must skip — not unlink — and let the write-time TTL govern.
        var absexp = DateTimeOffset.UtcNow.AddHours(-1).UtcTicks;
        var sliding = TimeSpan.FromSeconds(30).Ticks;
        await RunDelayedSetAsync("skewed", absexp, staleTtlMs: 10_000, sldexp: sliding);

        await RunRefreshCorrectionAsync("skewed", DateTimeOffset.UtcNow.UtcTicks);

        await Assert.That(await Cache.GetAsync("skewed")).IsNotNull();
        var pttl = await PttlAsync("skewed");
        await Assert.That(pttl).IsGreaterThan(0);
        await Assert.That(pttl).IsLessThanOrEqualTo(10_000);
    }

    [Test]
    public async Task NullKey_Throws()
    {
        var threw = false;

        try
        {
            await Cache.GetAsync(null!);
        }
        catch (ArgumentNullException)
        {
            threw = true;
        }

        await Assert.That(threw).IsTrue();
    }

    // These tests pause command processing with a server-owned deadline. Unlike a Lua TIME
    // loop, CLIENT PAUSE does not depend on the script's frozen command-time snapshot.
    // Its acknowledgement proves the pause began before the timed operation is submitted.

    private async Task<RespireClient> ConnectTimeoutClientAsync()
    {
        var client = await RespireClient.ConnectAsync(
            RespireOptions.Parse(Server.IsolatedConnectionString) with { CommandTimeout = TimeSpan.FromSeconds(1) });

        // Allow handshake replies time to arrive while CI runs other suites concurrently.
        // The deliberate server pauses below exceed this deadline. Reliable
        // corrections lazily capture CLIENT ID once per connection; prime that setup before
        // deliberately stalling Redis.
        await client.Core.Multiplexer.EnsureReliableCorrectionOrderingAsync();
        return client;
    }

    private async Task<Task> StartServerPauseAsync(int milliseconds)
    {
        using var reply = await Client.ExecuteAsync("CLIENT", "PAUSE", milliseconds, "ALL");
        // PING queues behind the pause and completes after normal command processing resumes.
        return _serverPause = Client.PingAsync().AsTask();
    }

    [Test]
    public async Task FirstCommand_ClientIdSetupHonorsCommandTimeout()
    {
        // Park only CLIENT ID. RESP2/database 0 needs no wire handshake, so the 50ms
        // command deadline cannot expire during unrelated HELLO/SELECT setup on a busy runner.
        var peerReadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var identityReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRespServer(FakeRespServer.PongReply)
        {
            ReadGate = peerReadGate.Task,
            SuppressReply = command =>
            {
                if (command != "CLIENT ID")
                {
                    return false;
                }

                identityReceived.TrySetResult();
                return true;
            },
        };
        // Recovery checks FIFO draining, not the short identity deadline.
        server.DelayCommand("PING", 100);
        await using var timeoutClient = await RespireClient.ConnectAsync(
            new RespireOptions
            {
                Endpoints = [new("127.0.0.1", server.Port)],
                Protocol = RespireProtocol.Resp2,
                MaintenanceNotifications = RespireMaintenanceNotificationMode.Disabled,
                LibraryName = null,
                CommandTimeout = TimeSpan.FromMilliseconds(50),
            });
        await using var timeoutCache = new RespireDistributedCache(timeoutClient);
        await Assert.That(server.CommandsSeen).IsEqualTo(0);

        var started = Stopwatch.GetTimestamp();
        RespireTimeoutException? failure = null;

        try
        {
            await timeoutCache.SetAsync("identity-timeout", [1], new DistributedCacheEntryOptions());
        }
        catch (RespireTimeoutException ex)
        {
            failure = ex;
        }

        await Assert.That(failure).IsNotNull();
        await Assert.That(failure!.CommandName).IsEqualTo("CLIENT ID / CLIENT KILL");
        await Assert.That(failure.Timeout).IsEqualTo(TimeSpan.FromMilliseconds(50));
        await Assert.That(Stopwatch.GetElapsedTime(started)).IsLessThan(TimeSpan.FromSeconds(1));
        // Client timeout completion does not mean the peer's read task has run yet.
        // Hold reads until now to exercise that ordering deterministically.
        await Assert.That(server.CommandsSeen).IsEqualTo(0);
        peerReadGate.TrySetResult();
        await identityReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(server.ReceivedCommands.SequenceEqual(["CLIENT ID"])).IsTrue();
        // A late identity reply still drains through FIFO; no cache mutation reached this peer.
        await server.SendRawAsync(":123\r\n"u8.ToArray());
        // Use the same connection with a separate recovery budget. The 50ms deadline
        // above tests CLIENT ID setup, not scheduling of the follow-up PING on busy CI.
        using var pong = await timeoutClient.Core.Multiplexer.GetConnection().SendCheckedAsync(
            new RawCommand(FakeRespServer.PingFrame), commandName: "PING", commandDeadline: CommandDeadline.After(5_000));
        await Assert.That(pong.AsString()).IsEqualTo("PONG");
        await Assert.That(server.ReceivedCommands.SequenceEqual(["CLIENT ID", "PING"])).IsTrue();
    }

    [Test]
    [Arguments(0)]
    [Arguments(1_500)]
    public async Task ClientIdSetup_DisposalTerminatesPendingOperation(int schedulingDelayMilliseconds)
    {
        var identityReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRespServer(FakeRespServer.PongReply)
        {
            SuppressReply = command =>
            {
                if (command != "CLIENT ID")
                {
                    return false;
                }

                identityReceived.TrySetResult();
                return true;
            },
        };
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", server.Port)],
            Protocol = RespireProtocol.Resp2,
            MaintenanceNotifications = RespireMaintenanceNotificationMode.Disabled,
            CommandTimeout = null,
        });
        await using var cache = new RespireDistributedCache(client);

        // Keep CLIENT ID unanswered until disposal, regardless of runner scheduling.
        var pending = cache.GetAsync("dispose-during-identity");
        await identityReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(pending.IsCompleted).IsFalse();

        // Exercise a continuation delayed beyond the old one-second CLIENT PAUSE window.
        // Receipt, not this delay, establishes ordering; the reply stays suppressed throughout.
        await Task.Delay(schedulingDelayMilliseconds);
        await Assert.That(pending.IsCompleted).IsFalse();

        await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Exception? failure = null;

        try
        {
            await pending.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (TimeoutException)
        {
            Assert.Fail("Disposal did not terminate the pending CLIENT ID operation.");
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        await Assert.That(failure).IsNotNull();
        await Assert.That(failure is RespireConnectionException or ObjectDisposedException).IsTrue();
        await Assert.That(server.ReceivedCommands.SequenceEqual(["CLIENT ID"])).IsTrue();
    }

    [Test]
    public async Task ClientIdSetup_FailsWhenClientKillIsDeniedByAcl()
    {
        var username = $"cache-no-kill-{Guid.NewGuid():N}";
        const string password = "cache-test-password";
        (await Client.ExecuteAsync(
            "ACL", "SETUSER", username, "reset", "on", $">{password}", "~*", "+@all", "-client|kill")).Dispose();

        RespireClient? restrictedClient = null;

        try
        {
            var options = RespireOptions.Parse(Server.IsolatedConnectionString) with
            {
                Username = username,
                Password = password,
                CommandTimeout = TimeSpan.FromSeconds(1),
            };
            restrictedClient = await RespireClient.ConnectAsync(options);
            await using var restrictedCache = new RespireDistributedCache(restrictedClient);

            RespireServerException? failure = null;

            try
            {
                await restrictedCache.SetAsync(
                    "acl-permission", [1], new DistributedCacheEntryOptions());
            }
            catch (RespireServerException ex)
            {
                failure = ex;
            }

            await Assert.That(failure).IsNotNull();
            await Assert.That(failure!.Code).IsEqualTo("NOPERM");
            await Assert.That(await Cache.GetAsync("acl-permission")).IsNull();
        }
        finally
        {
            if (restrictedClient is not null)
            {
                await restrictedClient.DisposeAsync();
            }

            (await Client.ExecuteAsync("ACL", "DELUSER", username)).Dispose();
        }
    }

    [Test]
    [Arguments("NOPERM this user has no permissions to run the 'client|id' command", true)]
    [Arguments("ERR unknown command 'CLIENT'", true)]
    [Arguments("ERR unknown subcommand 'ID'", true)]
    [Arguments("ERR wrong number of arguments for 'client|kill' command", true)]
    [Arguments("LOADING Redis is loading the dataset in memory", false)]
    [Arguments("TRYAGAIN Temporary failure", false)]
    public async Task ClientIdSetup_CachesOnlyDefinitiveCapabilityFailures(
        string message,
        bool expected)
    {
        var exception = new RespireServerException(message);

        await Assert.That(
            RespireConnectionMultiplexer.IsDefinitiveCorrectionOrderingFailure(exception))
            .IsEqualTo(expected);
    }

    [Test]
    public async Task NonCancelableAccess_DoesNotRequireClientAclCommands()
    {
        var username = $"cache-no-client-{Guid.NewGuid():N}";
        const string password = "cache-test-password";
        (await Client.ExecuteAsync(
            "ACL", "SETUSER", username, "reset", "on", $">{password}", "~*", "+@all", "-client")).Dispose();

        RespireClient? restrictedClient = null;

        try
        {
            var options = RespireOptions.Parse(Server.IsolatedConnectionString) with
            {
                Username = username,
                Password = password,
                CommandTimeout = null,
            };
            restrictedClient = await RespireClient.ConnectAsync(options);
            await using var restrictedCache = new RespireDistributedCache(restrictedClient);

            await restrictedCache.SetAsync(
                "no-client-permission", [1], new DistributedCacheEntryOptions());
            var value = await restrictedCache.GetAsync("no-client-permission");

            await Assert.That(value).IsNotNull();
            await Assert.That(value!.SequenceEqual(new byte[] { 1 })).IsTrue();

            // Failed optional identity setup must not poison replacement connections with the
            // denied CLIENT ID requirement.
            var connection = await restrictedClient.AcquireConnectionAsync(CancellationToken.None);
            await connection.DisposeAsync();

            try
            {
                await restrictedClient.PingAsync();
            }
            catch (RespireConnectionException)
            {
            }

            for (var attempt = 0; attempt < 200 && !restrictedClient.IsConnected; attempt++)
            {
                await Task.Delay(25);
            }

            await Assert.That(restrictedClient.IsConnected).IsTrue();
            await Assert.That(await restrictedCache.GetAsync("no-client-permission")).IsNotNull();
        }
        finally
        {
            if (restrictedClient is not null)
            {
                await restrictedClient.DisposeAsync();
            }

            (await Client.ExecuteAsync("ACL", "DELUSER", username)).Dispose();
        }
    }

    [Test]
    public async Task NonCancelableAccess_TracksConnectionWhenClientCommandsAreAllowed()
    {
        await using var client = await RespireClient.ConnectAsync(Server.IsolatedConnectionString);
        await using var cache = new RespireDistributedCache(client);

        await cache.SetAsync("tracked-default", [1], new DistributedCacheEntryOptions());

        await Assert.That(client.Core.Multiplexer.HasReliableCorrectionOrdering).IsTrue();
    }

    [Test]
    public async Task Reconnect_ClientIdFailure_DoesNotLeakReplacementConnections()
    {
        var username = $"cache-reconnect-{Guid.NewGuid():N}";
        var clientName = $"respire-reconnect-{Guid.NewGuid():N}";
        const string password = "cache-test-password";
        (await Client.ExecuteAsync(
            "ACL", "SETUSER", username, "reset", "on", $">{password}", "~*", "+@all")).Dispose();

        RespireClient? restrictedClient = null;

        try
        {
            var options = RespireOptions.Parse(Server.IsolatedConnectionString) with
            {
                Username = username,
                Password = password,
                ClientName = clientName,
                Connections = 1,
                // Each ping drives one failed replacement so its cleanup can be inspected.
                BacklogPolicy = RespireBacklogPolicy.FailFast,
            };
            restrictedClient = await RespireClient.ConnectAsync(options);
            await restrictedClient.EnsureReliableCorrectionOrderingAsync();
            using var reconnectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await Assert.That(await CountNamedClientsAsync()).IsEqualTo(1);

            // Replacements authenticate and complete their handshake, then fail CLIENT ID.
            // None is published, so each failed candidate must close its own socket.
            (await Client.ExecuteAsync("ACL", "SETUSER", username, "-client|id")).Dispose();
            var connection = await restrictedClient.AcquireConnectionAsync(CancellationToken.None);
            await connection.DisposeAsync();

            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    await restrictedClient.PingAsync();
                }
                catch (RespireConnectionException)
                {
                }

                // Ping can fail immediately after scheduling recovery. Await that attempt's
                // cleanup instead of sampling CLIENT LIST while its handshake is still live.
                while (restrictedClient.Core.Multiplexer.IsReconnecting)
                {
                    await Task.Delay(10, reconnectTimeout.Token);
                }
            }

            // Closing a local socket does not synchronously remove its server-side client.
            // Once recovery is quiescent, allow Redis to process EOF without starting a new
            // candidate. A genuinely leaked socket remains visible through the whole bound.
            var closedAt = Stopwatch.GetTimestamp();
            int leaked;

            do
            {
                leaked = await CountNamedClientsAsync();

                if (leaked == 0)
                {
                    break;
                }

                await Task.Delay(10, reconnectTimeout.Token);
            }
            while (Stopwatch.GetElapsedTime(closedAt) < TimeSpan.FromSeconds(5));

            await Assert.That(leaked).IsEqualTo(0);

            async Task<int> CountNamedClientsAsync()
            {
                using var list = await Client.ExecuteAsync("CLIENT", ["LIST"], cancellationToken: reconnectTimeout.Token);
                return list.AsString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Count(line => line.Contains($"name={clientName}", StringComparison.Ordinal));
            }
        }
        finally
        {
            if (restrictedClient is not null)
            {
                await restrictedClient.DisposeAsync();
            }

            (await Client.ExecuteAsync("ACL", "DELUSER", username)).Dispose();
        }
    }

    [Test]
    [NotInParallel(ClientPause), Category(ClientPause)]
    public async Task Remove_TimedOutWait_FailsBounded_AndTheLatentUnlinkCannotDeleteAReplacement()
    {
        await Cache.SetAsync("timeout-remove", [1], new DistributedCacheEntryOptions());
        await using var timeoutClient = await ConnectTimeoutClientAsync();
        await using var timeoutCache = new RespireDistributedCache(timeoutClient);

        // Warm the dedicated pool while the server is responsive, so nothing below fails
        // during connection setup.
        await timeoutCache.RemoveAsync("warmup");

        var stallObserved = await StartServerPauseAsync(2000);

        var threw = false;

        try
        {
            await timeoutCache.RemoveAsync("timeout-remove");
        }
        catch (RespireTimeoutException)
        {
            threw = true;
        }

        // The wait is bounded — a wedged server cannot hang removal forever. Under a stall the
        // abandonment lands in the lease-placement stage, before the removal script was ever
        // sent, so nothing latent exists and the failure surfaces immediately; a replacement
        // written after the observed failure must survive the stall clearing (the script-level
        // tests below pin the latent case, where the script itself was flushed).
        await Assert.That(threw).IsTrue();
        await Cache.SetAsync("timeout-remove", [2], new DistributedCacheEntryOptions());

        await stallObserved;
        await Task.Delay(200);

        await timeoutCache.RemoveAsync("proves-the-pool-recovered");
        var survivor = await Cache.GetAsync("timeout-remove");
        await Assert.That(survivor).IsNotNull();
        await Assert.That(survivor!.SequenceEqual(new byte[] { 2 })).IsTrue();
    }

    [Test]
    [NotInParallel(ClientPause), Category(ClientPause)]
    public async Task Remove_WithoutConfiguredTimeout_IsBoundedByLeaseTtl()
    {
        await using var client = await RespireClient.ConnectAsync(
            RespireOptions.Parse(Server.IsolatedConnectionString) with { CommandTimeout = null });
        await using var cache = new RespireDistributedCache(client);
        await cache.SetAsync("default-timeout-remove", [1], new DistributedCacheEntryOptions());
        client.RemovalLeaseTtl = TimeSpan.FromMilliseconds(100);

        var stallObserved = await StartServerPauseAsync(500);

        RespireTimeoutException? failure = null;

        try
        {
            await cache.RemoveAsync("default-timeout-remove").WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (RespireTimeoutException ex)
        {
            failure = ex;
        }
        catch (TimeoutException)
        {
            Assert.Fail("Default removal bound did not terminate the operation.");
        }

        await stallObserved;
        await Assert.That(failure).IsNotNull();
        await Assert.That(failure!.Timeout).IsEqualTo(TimeSpan.FromMilliseconds(100));
        await Assert.That(await cache.GetAsync("default-timeout-remove")).IsNotNull();
    }

    [Test]
    public async Task Remove_LeasedScript_DeletesOnlyWhileTheLeaseIsAlive()
    {
        // The production removal script executed both ways: with its lease alive the delete
        // runs and consumes the lease; without one it must refuse and report so.
        await Cache.SetAsync("leased", [1], new DistributedCacheEntryOptions());
        (await Client.ExecuteAsync("SET", "lease-key", "1", "PX", "30000")).Dispose();

        using var withLease = await Client.Scripts.ExecuteAsync(
            RespireClient.LeasedUnlinkScript, ["leased", "lease-key"]);
        await Assert.That(withLease.AsInteger()).IsEqualTo(1);
        await Assert.That(await Cache.GetAsync("leased")).IsNull();
        await Assert.That((await Client.ExecuteAsync("EXISTS", "lease-key")).AsInteger()).IsEqualTo(0);

        await Cache.SetAsync("leased", [1], new DistributedCacheEntryOptions());
        using var withoutLease = await Client.Scripts.ExecuteAsync(
            RespireClient.LeasedUnlinkScript, ["leased", "lease-key"]);
        await Assert.That(withoutLease.AsInteger()).IsEqualTo(0);
        await Assert.That(await Cache.GetAsync("leased")).IsNotNull();
    }

    [Test]
    public async Task Remove_LatentLeasedScript_CannotDeleteAReplacement_AfterRevocation()
    {
        // The failure path's fast half: the lease is revoked and the revocation's reply seen
        // before the failure surfaces, so a latent script draining afterwards must no-op on the
        // replacement the caller then wrote.
        await Cache.SetAsync("revoked", [1], new DistributedCacheEntryOptions());
        (await Client.ExecuteAsync("SET", "revoked-lease", "1", "PX", "30000")).Dispose();

        (await Client.ExecuteAsync("UNLINK", "revoked-lease")).Dispose();
        await Cache.SetAsync("revoked", [2], new DistributedCacheEntryOptions());

        using var latent = await Client.Scripts.ExecuteAsync(
            RespireClient.LeasedUnlinkScript, ["revoked", "revoked-lease"]);
        await Assert.That(latent.AsInteger()).IsEqualTo(0);
        var survivor = await Cache.GetAsync("revoked");
        await Assert.That(survivor).IsNotNull();
        await Assert.That(survivor!.SequenceEqual(new byte[] { 2 })).IsTrue();
    }

    [Test]
    public async Task Remove_LatentLeasedScript_CannotDeleteAReplacement_AfterLeaseExpiry()
    {
        // The failure path's slow half: no revocation ever confirmed — the client only outwaits
        // the TTL. The server expires the lease on its own clock, so a latent script draining
        // after that is harmless with no client action at all.
        await Cache.SetAsync("expired", [1], new DistributedCacheEntryOptions());
        (await Client.ExecuteAsync("SET", "expired-lease", "1", "PX", "100")).Dispose();

        await Task.Delay(300);
        await Cache.SetAsync("expired", [2], new DistributedCacheEntryOptions());

        using var latent = await Client.Scripts.ExecuteAsync(
            RespireClient.LeasedUnlinkScript, ["expired", "expired-lease"]);
        await Assert.That(latent.AsInteger()).IsEqualTo(0);
        var survivor = await Cache.GetAsync("expired");
        await Assert.That(survivor).IsNotNull();
        await Assert.That(survivor!.SequenceEqual(new byte[] { 2 })).IsTrue();
    }

    [Test]
    [NotInParallel(ClientPause), Category(ClientPause)]
    public async Task Set_TimedOutWait_StillStoresTheQueuedEntry()
    {
        // Preload so the timed-out EVALSHA cannot fall into an unobserved NOSCRIPT.
        await Client.Scripts.LoadAsync(RespireDistributedCache.SetScript);
        await using var timeoutClient = await ConnectTimeoutClientAsync();
        await using var timeoutCache = new RespireDistributedCache(timeoutClient);

        var stallObserved = await StartServerPauseAsync(2000);

        var threw = false;

        try
        {
            await timeoutCache.SetAsync("timeout-set", [1],
                new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5) });
        }
        catch (RespireTimeoutException)
        {
            threw = true;
        }

        await Assert.That(threw).IsTrue();
        await stallObserved;

        // The abandoned wait did not abandon the queued set; the correction the catch sent is
        // FIFO-ordered after it and leaves the TTL no larger than the true remainder.
        await Assert.That(await Cache.GetAsync("timeout-set")).IsNotNull();
        var pttl = await PttlAsync("timeout-set");
        await Assert.That(pttl).IsGreaterThan(0);
        await Assert.That(pttl).IsLessThanOrEqualTo((long)TimeSpan.FromMinutes(5).TotalMilliseconds);
    }

    [Test]
    [NotInParallel(ClientPause), Category(ClientPause)]
    [Arguments(0)]
    [Arguments(2500)]
    public async Task Set_TimedOutWithoutExpiration_CannotOverwriteReplacementAfterFailure(int dispatchDelayMs)
    {
        await Client.Scripts.LoadAsync(RespireDistributedCache.SetScript);
        await using var timeoutClient = await ConnectTimeoutClientAsync();
        await using var timeoutCache = new RespireDistributedCache(timeoutClient);
        using var clientIdResponse = await timeoutClient.ExecuteAsync("CLIENT", "ID");
        var originalClientId = clientIdResponse.AsInteger();

        // WRITE parks EVALSHA but lets the control connection's CLIENT KILL finish.
        // Release explicitly after the timeout/fence; the long expiry is only a safety net.
        // A short ALL pause can expire before a busy runner submits the cache operation.
        try
        {
            (await Client.ExecuteAsync("CLIENT", "PAUSE", 60_000, "WRITE")).Dispose();
            // Exercise dispatch after the old two-second pause would already have expired.
            await Task.Delay(dispatchDelayMs);
            RespireTimeoutException? failure = null;

            try
            {
                await timeoutCache.SetAsync(
                    "fenced-no-expiration", [1], new DistributedCacheEntryOptions())
                    .WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (RespireTimeoutException ex)
            {
                failure = ex;
            }
            catch (TimeoutException)
            {
                Assert.Fail("Exact-connection fencing did not complete within 5 seconds.");
            }

            await Assert.That(failure).IsNotNull();
            // Prove fencing removed the original connection, even while its write is paused.
            // Key absence alone cannot distinguish a killed write from one still queued.
            using var originalConnection = await Client.ExecuteAsync("CLIENT", "LIST", "ID", originalClientId);
            await Assert.That(originalConnection.AsString()).IsEqualTo(string.Empty);
            using var exists = await Client.ExecuteAsync("EXISTS", "fenced-no-expiration");
            await Assert.That(exists.AsInteger()).IsEqualTo(0);
        }
        finally
        {
            // Restore the dedicated server even if setup, timeout, or an assertion fails.
            (await Client.ExecuteAsync("CLIENT", "UNPAUSE")).Dispose();
        }

        await Cache.SetAsync("fenced-no-expiration", [2], new DistributedCacheEntryOptions());
        await Task.Delay(100);

        var survivor = await Cache.GetAsync("fenced-no-expiration");
        await Assert.That(survivor).IsNotNull();
        await Assert.That(survivor!.SequenceEqual(new byte[] { 2 })).IsTrue();
    }

    [Test]
    [NotInParallel(ClientPause), Category(ClientPause)]
    public async Task Get_TimedOutWait_CorrectsWithoutExtendingTheTtl()
    {
        await Cache.SetAsync("timeout-get", [1], new DistributedCacheEntryOptions
        {
            SlidingExpiration = TimeSpan.FromSeconds(30),
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5),
        });
        await Client.Scripts.LoadAsync(RespireDistributedCache.GetAndRefreshScript);
        await using var timeoutClient = await ConnectTimeoutClientAsync();
        await using var timeoutCache = new RespireDistributedCache(timeoutClient);

        var stallObserved = await StartServerPauseAsync(2000);

        var threw = false;

        try
        {
            await timeoutCache.GetAsync("timeout-get");
        }
        catch (RespireTimeoutException)
        {
            threw = true;
        }

        await Assert.That(threw).IsTrue();
        await stallObserved;

        // The queued read re-armed the sliding window; the correction the catch sent must have
        // left the TTL within it.
        await Assert.That(await Cache.GetAsync("timeout-get")).IsNotNull();
        var pttl = await PttlAsync("timeout-get");
        await Assert.That(pttl).IsGreaterThan(0);
        await Assert.That(pttl).IsLessThanOrEqualTo((long)TimeSpan.FromSeconds(30).TotalMilliseconds);
    }

    [Test]
    public async Task Set_TimedOutWait_CorrectionChasesTheStall_UntilTheRemainderIsFresh()
    {
        var firstCorrection = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var freshCorrection = new TaskCompletionSource<(string Command, DateTimeOffset Received)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var scriptCalls = 0;
        await using var server = new FakeRespServer(":0\r\n"u8.ToArray())
        {
            ReplyOverride = (_, command) => command == "CLIENT ID" ? ":42\r\n"u8.ToArray() : null,
            SuppressReply = command =>
            {
                if (!command.StartsWith("EVALSHA ", StringComparison.Ordinal)
                    && !command.StartsWith("EVAL ", StringComparison.Ordinal))
                {
                    return false;
                }

                var call = Interlocked.Increment(ref scriptCalls);

                if (call == 2)
                {
                    firstCorrection.TrySetResult(command);
                }

                if (call == 3)
                {
                    freshCorrection.TrySetResult((command, DateTimeOffset.UtcNow));
                }
                // Keep the original set and its FIFO correction pending until the test releases them.
                return call <= 2;
            },
        };
        await using var timeoutClient = await RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", server.Port)],
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            MaintenanceNotifications = RespireMaintenanceNotificationMode.Disabled,
            CommandTimeout = TimeSpan.FromSeconds(1),
        });
        await timeoutClient.EnsureReliableCorrectionOrderingAsync();
        await using var timeoutCache = new RespireDistributedCache(timeoutClient);

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        var set = timeoutCache.SetAsync("chased-set", [1],
            new DistributedCacheEntryOptions { AbsoluteExpiration = deadline });

        var staleCommand = await firstCorrection.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // Start the delay only after the correction arrives. A fixed CLIENT PAUSE measured
        // from before SetAsync can end less than SendDelayTolerance after a late timeout,
        // legitimately allowing one pass to finish with up to one second of stale TTL.
        await Task.Delay(TimeSpan.FromMilliseconds(1100));
        await Assert.That(set.IsCompleted).IsFalse();
        await server.SendRawAsync(":0\r\n:0\r\n"u8.ToArray());

        var fresh = await freshCorrection.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(async () => await set.WaitAsync(TimeSpan.FromSeconds(10)))
            .ThrowsExactly<RespireTimeoutException>();

        // The final argument is the relative TTL. Prove both that a second pass ran and
        // that it re-derived the remainder rather than resending the first pass's stale value.
        var staleTtl = long.Parse(staleCommand.AsSpan(staleCommand.LastIndexOf(' ') + 1));
        var freshTtl = long.Parse(fresh.Command.AsSpan(fresh.Command.LastIndexOf(' ') + 1));
        var remaining = (long)(deadline - fresh.Received).TotalMilliseconds;
        await Assert.That(freshTtl).IsGreaterThan(0);
        await Assert.That(freshTtl).IsLessThanOrEqualTo(staleTtl - 1000);
        await Assert.That(freshTtl).IsLessThanOrEqualTo(remaining + 500);
    }

    [Test]
    public async Task Correction_BroadcastReachesEveryConnection_AndShrinksTheTtl()
    {
        // Round-robin makes the connection that carried a delayed set unknowable, so the
        // correction is sent on all of them; on a multi-connection client the one sharing the
        // set's connection must still shrink the stale TTL.
        await using var multiClient = await RespireClient.ConnectAsync(
            RespireOptions.Parse(Server.IsolatedConnectionString) with { Connections = 3 });

        var absexp = DateTimeOffset.UtcNow.AddSeconds(30).UtcTicks;
        await RunDelayedSetAsync("broadcast-cap", absexp, staleTtlMs: 120_000);

        await multiClient.ExecuteOnAllConnectionsAsync(
            RespireDistributedCache.CapTtlScript, ["broadcast-cap"], [absexp, -1L, 30_000L]);

        var pttl = await PttlAsync("broadcast-cap");
        await Assert.That(pttl).IsGreaterThan(0);
        await Assert.That(pttl).IsLessThanOrEqualTo(30_000);
    }

    [Test]
    public async Task Correction_BroadcastFencesDeadSlot_AndRetriesOnReplacement()
    {
        await using var client = await RespireClient.ConnectAsync(
            RespireOptions.Parse(Server.IsolatedConnectionString) with { Connections = 1 });
        await client.EnsureReliableCorrectionOrderingAsync();

        // Kill the only local socket after its Redis client ID has been captured. The
        // correction must not treat IsConnected == false as proof that flushed bytes died: it
        // fences that ID with CLIENT KILL, waits for a replacement, then runs the correction.
        var dead = await client.AcquireConnectionAsync(CancellationToken.None);
        await dead.DisposeAsync();

        await client.ExecuteOnAllConnectionsAsync(
                RespireDistributedCache.CapTtlScript,
                ["dead-slot"],
                [DateTimeOffset.UtcNow.AddSeconds(30).UtcTicks, -1L, 30_000L])
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(client.IsConnected).IsTrue();
    }

    [Test]
    public async Task Correction_BroadcastPropagatesRedisErrors()
    {
        var username = $"cache-no-eval-{Guid.NewGuid():N}";
        const string password = "cache-test-password";
        (await Client.ExecuteAsync(
            "ACL", "SETUSER", username, "reset", "on", $">{password}", "~*", "+@all", "-eval")).Dispose();

        RespireClient? restrictedClient = null;

        try
        {
            var options = RespireOptions.Parse(Server.IsolatedConnectionString) with
            {
                Username = username,
                Password = password,
                Connections = 2,
            };
            restrictedClient = await RespireClient.ConnectAsync(options);
            await restrictedClient.EnsureReliableCorrectionOrderingAsync();

            RespireServerException? failure = null;

            try
            {
                await restrictedClient.ExecuteOnAllConnectionsAsync(
                    RespireDistributedCache.CapTtlScript,
                    ["broadcast-error"],
                    [DateTimeOffset.UtcNow.AddMinutes(1).UtcTicks, -1L, 60_000L]);
            }
            catch (RespireServerException ex)
            {
                failure = ex;
            }

            await Assert.That(failure).IsNotNull();
            await Assert.That(failure!.Code).IsEqualTo("NOPERM");
        }
        finally
        {
            if (restrictedClient is not null)
            {
                await restrictedClient.DisposeAsync();
            }

            (await Client.ExecuteAsync("ACL", "DELUSER", username)).Dispose();
        }
    }

    [Test]
    public async Task Set_CorrectionTimeoutFencesExactOriginalConnection()
    {
        var controlHandshake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var killReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selectCount = 0;
        var fenced = 0;
        // Leave room for reconnect attempts if a replacement handshake times out under load.
        await using var server = new FakeRespServer(16, FakeRespServer.OkReply)
        {
            ReplyOverride = (connection, command) => command == "CLIENT ID"
                ? Encoding.UTF8.GetBytes($":{connection + 100}\r\n")
                : command.StartsWith("EVAL ", StringComparison.Ordinal)
                    || command.StartsWith("CLIENT KILL ", StringComparison.Ordinal) ? ":0\r\n"u8.ToArray() : null,
            SuppressReply = command =>
            {
                if (command == "SELECT 1" && Interlocked.Increment(ref selectCount) == 2)
                {
                    controlHandshake.TrySetResult();
                    return true;
                }

                if (command.StartsWith("CLIENT KILL ", StringComparison.Ordinal)
                    && !command.EndsWith("SKIPME yes", StringComparison.Ordinal))
                {
                    killReceived.TrySetResult();
                    return true;
                }
                // Keep both the original set and its FIFO correction unanswered until
                // the fence. A fixed CLIENT PAUSE can end before correction starts on CI.
                return command.StartsWith("EVALSHA ", StringComparison.Ordinal)
                    || command.StartsWith("EVAL ", StringComparison.Ordinal) && Volatile.Read(ref fenced) == 0;
            },
        };
        await using var timeoutClient = await RespireClient.ConnectAsync(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", server.Port)],
            Protocol = RespireProtocol.Resp2,
            Database = 1,
            Connections = 1,
            MaintenanceNotifications = RespireMaintenanceNotificationMode.Disabled,
            CommandTimeout = TimeSpan.FromSeconds(1),
        });
        await timeoutClient.EnsureReliableCorrectionOrderingAsync();
        await using var timeoutCache = new RespireDistributedCache(timeoutClient)
        {
            CorrectionWaitBound = TimeSpan.FromMilliseconds(100),
        };
        var originalClientId = (await timeoutClient.AcquireConnectionAsync(CancellationToken.None)).ServerClientId;

        var set = timeoutCache.SetAsync(
            "fenced-original", [1],
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5) });

        await controlHandshake.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var controlIndex = server.ReceivedCommands.ToList().FindLastIndex(command => command == "SELECT 1");
        var controlConnection = server.ReceivedConnectionIds[controlIndex];
        // The cold control handshake must survive the ordinary 1s command deadline.
        // Only this test releases SELECT, so scheduler delays cannot bypass the fence.
        await Task.Delay(TimeSpan.FromMilliseconds(1100));
        await Assert.That(set.IsCompleted).IsFalse();
        await Assert.That(killReceived.Task.IsCompleted).IsFalse();
        await server.SendRawAsync(FakeRespServer.OkReply, controlConnection);
        await killReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var killIndex = server.ReceivedCommands.ToList().FindIndex(command =>
            command.StartsWith("CLIENT KILL ", StringComparison.Ordinal)
            && !command.EndsWith("SKIPME yes", StringComparison.Ordinal));
        await Assert.That(server.ReceivedCommands[killIndex]).IsEqualTo($"CLIENT KILL ID {originalClientId}");
        await Assert.That(server.ReceivedConnectionIds[killIndex]).IsEqualTo(controlConnection);
        await Assert.That(set.IsCompleted).IsFalse();
        Volatile.Write(ref fenced, 1);
        await server.SendRawAsync(":1\r\n"u8.ToArray(), controlConnection);

        RespireTimeoutException? failure = null;

        try
        {
            await set.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (RespireTimeoutException ex)
        {
            failure = ex;
        }
        catch (TimeoutException)
        {
            Assert.Fail("Exact-connection fencing did not complete within 10 seconds.");
        }

        await Assert.That(failure).IsNotNull();
        // Exact-connection fencing closes the old socket; wait for the replacement's handshake.
        _ = await timeoutClient.Core.Multiplexer.GetHealthyConnectionAsync(CancellationToken.None)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        var replacementClientId = (await timeoutClient.AcquireConnectionAsync(CancellationToken.None)).ServerClientId;
        await Assert.That(replacementClientId).IsNotEqualTo(originalClientId);
    }

    [Test]
    public async Task Set_SustainedLatency_CorrectionStopsAfterBoundedPasses()
    {
        // Latency that never clears: every script round trip exceeds SendDelayTolerance, so a
        // "retry until one pass is fresh" loop would never return. A pass that fails to improve
        // on the previous one proves the floor is the latency itself, and the correction must
        // stop there instead of livelocking the set.
        var slowClient = new ScriptInterceptingClient(Client, async (_, send) =>
        {
            var result = await send();
            await Task.Delay(TimeSpan.FromMilliseconds(1200));
            return result;
        });
        await using var slowCache = new RespireDistributedCache(slowClient);

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        await slowCache.SetAsync("sustained", [1],
                new DistributedCacheEntryOptions { AbsoluteExpiration = deadline })
            .WaitAsync(TimeSpan.FromSeconds(15));

        // One set, then exactly two correction passes: the first is allowed to chase, the
        // second round-trips no better and ends the loop.
        await Assert.That(slowClient.ScriptCalls).IsEqualTo(3);

        // Stopping early must not abandon the correction's job: the TTL is pinned to the
        // remainder, stale by at most one round trip.
        var pttl = await PttlAsync("sustained");
        var remaining = (long)(deadline - DateTimeOffset.UtcNow).TotalMilliseconds;
        await Assert.That(pttl).IsGreaterThan(0);
        await Assert.That(pttl).IsLessThanOrEqualTo(remaining + 2_000);
    }

    [Test]
    public async Task Set_CorrectionReplyNeverArrives_WaitIsAbandonedAndSetCompletes()
    {
        // A blackholed correction: the set's own reply is slow enough to trigger the
        // correction, whose pass then never completes. The pass wait must be bounded — the
        // queued shrink-only pass can land in the background, but the caller must not hang.
        var blackholeClient = new ScriptInterceptingClient(Client, async (call, send) =>
        {
            if (call > 1)
            {
                await new TaskCompletionSource().Task;
            }

            var result = await send();
            await Task.Delay(TimeSpan.FromMilliseconds(1200));
            return result;
        });
        await using var blackholeCache = new RespireDistributedCache(blackholeClient)
        {
            CorrectionWaitBound = TimeSpan.FromSeconds(2),
        };

        await blackholeCache.SetAsync("blackholed", [1],
                new DistributedCacheEntryOptions { AbsoluteExpiration = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30) })
            .WaitAsync(TimeSpan.FromSeconds(10));

        // The set, then a single correction pass whose wait was abandoned — no retries pile up
        // behind the same wedge. The entry itself was stored before the correction hung.
        await Assert.That(blackholeClient.ScriptCalls).IsEqualTo(2);
        await Assert.That(await Cache.GetAsync("blackholed")).IsNotNull();
    }

    /// <summary>
    /// Delegates to a real client but routes every script call through the test's interceptor
    /// (called with the 1-based call number and the real send). Deliberately not a
    /// RespireClient, so the cache degrades to the single-send correction path.
    /// </summary>
    internal sealed class ScriptInterceptingClient(
        RespireClient inner,
        Func<int, Func<ValueTask<RespireResult>>, ValueTask<RespireResult>> onScript,
        IRespireKeyCommands? keys = null,
        bool ignoreScriptCancellation = false,
        TimeSpan? setDelay = null) : IRespireClient, IRespireNameResolver
    {
        private int _scriptCalls;
        private int _setCalls;
        private RespireKey _lastSetKey;

        public int ScriptCalls => _scriptCalls;

        public int SetCalls => _setCalls;

        public RespireKey LastSetKey => _lastSetKey;

        public RespireExpiry LastSetExpiry
        {
            get; private set;
        }

        public IRespireScriptCommands Scripts => new InterceptedScripts(this, inner.Scripts);

        public IRespireFunctionCommands Functions => inner.Functions;

        private sealed class InterceptedScripts(ScriptInterceptingClient owner, IRespireScriptCommands inner) : IRespireScriptCommands
        {
            public ValueTask<RespireResult> ExecuteAsync(
                RespireScript script, RespireKey[]? keys = null, RespireValue[]? args = null,
                CancellationToken cancellationToken = default)
            {
                var call = Interlocked.Increment(ref owner._scriptCalls);
                var sendToken = owner._ignoreScriptCancellation
                    ? CancellationToken.None
                    : cancellationToken;
                return owner._onScript(call, () => inner.ExecuteAsync(script, keys, args, sendToken));
            }

            public ValueTask<RespireResult> ExecuteSpanAsync(
                RespireScript script, ReadOnlySpan<RespireKey> keys, ReadOnlySpan<RespireValue> args,
                CancellationToken cancellationToken = default)
                // This test interceptor retains a callback to simulate delayed sends, so it owns copies.
                => ExecuteAsync(script, keys.ToArray(), args.ToArray(), cancellationToken);

            public ValueTask<bool[]> ExistsAsync(ReadOnlySpan<string> sha1s, CancellationToken cancellationToken)
                => inner.ExistsAsync(sha1s, cancellationToken);

            public ValueTask FlushAsync(RespireScriptFlushMode mode = RespireScriptFlushMode.Default, CancellationToken cancellationToken = default)
                => inner.FlushAsync(mode, cancellationToken);

            public ValueTask<string> LoadAsync(RespireScript script, CancellationToken cancellationToken = default)
                => inner.LoadAsync(script, cancellationToken);
        }

        private readonly Func<int, Func<ValueTask<RespireResult>>, ValueTask<RespireResult>> _onScript = onScript;
        private readonly bool _ignoreScriptCancellation = ignoreScriptCancellation;

        public RespireEndpoint Endpoint => inner.Endpoint;

        public bool IsConnected => inner.IsConnected;

        public ValueTask RegisterKeyTrackingAsync(RespireKey key, RespireKey? field = null,
            CancellationToken cancellationToken = default)
            => inner.RegisterKeyTrackingAsync(key, field, cancellationToken);

        public event Action<RespireConnectionStateChange>? ConnectionStateChanged
        {
            add => inner.ConnectionStateChanged += value;
            remove => inner.ConnectionStateChanged -= value;
        }

        public IRespireStringCommands Strings => inner.Strings;

        public IRespireKeyCommands Keys => keys ?? inner.Keys;

        public IRespireLockCommands Locks => inner.Locks;

        public IRespireHashCommands Hashes => inner.Hashes;

        public IRespirePathHashCommands PathHashes => inner.PathHashes;

        public IRespireListCommands Lists => inner.Lists;

        public IRespireArrayCommands Arrays => inner.Arrays;

        public IRespireSetCommands Sets => inner.Sets;

        public IRespireSortedSetCommands SortedSets => inner.SortedSets;

        public IRespireStreamCommands Streams => inner.Streams;

        public IRespireBitmapCommands Bitmaps => inner.Bitmaps;

        public IRespireHyperLogLogCommands HyperLogLog => inner.HyperLogLog;

        public IRespireGeoCommands Geo => inner.Geo;

        public IRespireVectorSetCommands VectorSets => inner.VectorSets;

        public IRespireServerCommands Server => inner.Server;

        public ValueTask<string?> GetStringAsync(RespireKey key, CancellationToken cancellationToken = default)
            => inner.GetStringAsync(key, cancellationToken);

        public ValueTask<T?> GetAsync<T>(RespireKey key, CancellationToken cancellationToken = default)
            => inner.GetAsync<T>(key, cancellationToken);

        public ValueTask<RespireGetResult<T>> TryGetAsync<T>(RespireKey key, CancellationToken cancellationToken = default)
            => inner.TryGetAsync<T>(key, cancellationToken);

        public ValueTask<byte[]?> GetBytesAsync(RespireKey key, CancellationToken cancellationToken = default)
            => inner.GetBytesAsync(key, cancellationToken);

        public async ValueTask<bool> SetAsync(
            RespireKey key, RespireValue value, RespireExpiry expiry = default, RespireSetWhen when = RespireSetWhen.Always,
            CancellationToken cancellationToken = default)
        {
            _lastSetKey = key;
            LastSetExpiry = expiry;
            await DelaySetAsync(cancellationToken);
            return await inner.SetAsync(key, value, expiry, when, cancellationToken);
        }

        public async ValueTask<bool> SetAsync<T>(
            RespireKey key, T value, RespireExpiry expiry = default, RespireSetWhen when = RespireSetWhen.Always,
            CancellationToken cancellationToken = default)
        {
            _lastSetKey = key;
            LastSetExpiry = expiry;
            await DelaySetAsync(cancellationToken);
            return await inner.SetAsync(key, value, expiry, when, cancellationToken);
        }

        private async ValueTask DelaySetAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _setCalls);

            if (setDelay is { } delay)
            {
                await Task.Delay(delay, cancellationToken);
            }
        }

        public ValueTask<long> DeleteAsync(params ReadOnlySpan<RespireKey> keys) => inner.DeleteAsync(keys);

        public ValueTask<long> DeleteAsync(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken)
            => inner.DeleteAsync(keys, cancellationToken);

        public ValueTask<bool> ExistsAsync(RespireKey key, CancellationToken cancellationToken = default)
            => inner.ExistsAsync(key, cancellationToken);

        public ValueTask<long> IncrementAsync(RespireKey key, long by = 1, CancellationToken cancellationToken = default)
            => inner.IncrementAsync(key, by, cancellationToken);

        public ValueTask<long> DecrementAsync(RespireKey key, long by = 1, CancellationToken cancellationToken = default)
            => inner.DecrementAsync(key, by, cancellationToken);

        public ValueTask<bool> ExpireAsync(
            RespireKey key,
            RespireExpiry expiry,
            RespireExpireWhen when = RespireExpireWhen.Always,
            CancellationToken cancellationToken = default)
            => inner.ExpireAsync(key, expiry, when, cancellationToken);

        public ValueTask<TimeSpan> PingAsync(CancellationToken cancellationToken = default)
            => inner.PingAsync(cancellationToken);

        public ValueTask<long> PublishAsync(RespireChannel channel, RespireValue message, CancellationToken cancellationToken = default)
            => inner.PublishAsync(channel, message, cancellationToken);

        public ValueTask<long> PublishShardedAsync(RespireChannel channel, RespireValue message, CancellationToken cancellationToken = default)
            => inner.PublishShardedAsync(channel, message, cancellationToken);

        public ValueTask<RespireSubscription> SubscribeAsync(RespireChannel channel, RespireSubscriptionOptions options = default, CancellationToken cancellationToken = default)
            => inner.SubscribeAsync(channel, options, cancellationToken: cancellationToken);

        public ValueTask<RespireSubscription> SubscribeAsync(ReadOnlySpan<RespireChannel> channels, RespireSubscriptionOptions options = default, CancellationToken cancellationToken = default)
            => inner.SubscribeAsync(channels, options, cancellationToken: cancellationToken);

        public ValueTask<RespireSubscription> SubscribePatternAsync(RespireChannel channel, RespireSubscriptionOptions options = default, CancellationToken cancellationToken = default)
            => inner.SubscribePatternAsync(channel, options, cancellationToken: cancellationToken);

        public ValueTask<RespireSubscription> SubscribePatternAsync(ReadOnlySpan<RespireChannel> channels, RespireSubscriptionOptions options = default, CancellationToken cancellationToken = default)
            => inner.SubscribePatternAsync(channels, options, cancellationToken: cancellationToken);

        public ValueTask<RespireSubscription> SubscribeShardedAsync(RespireChannel channel, RespireSubscriptionOptions options = default, CancellationToken cancellationToken = default)
            => inner.SubscribeShardedAsync(channel, options, cancellationToken: cancellationToken);

        public ValueTask<RespireSubscription> SubscribeShardedAsync(ReadOnlySpan<RespireChannel> channels, RespireSubscriptionOptions options = default, CancellationToken cancellationToken = default)
            => inner.SubscribeShardedAsync(channels, options, cancellationToken: cancellationToken);

        public ValueTask<long> PublishAsync(string channel, RespireValue message, CancellationToken cancellationToken = default)
            => inner.PublishAsync(channel, message, cancellationToken);

        public ValueTask<long> PublishShardedAsync(string channel, RespireValue message, CancellationToken cancellationToken = default)
            => inner.PublishShardedAsync(channel, message, cancellationToken);

        public RespireBatch CreateBatch() => inner.CreateBatch();

        public RespireTransaction CreateTransaction() => inner.CreateTransaction();

        public ValueTask<RespireWatchedTransaction> CreateTransactionAsync(
            RespireKey[] watchKeys, CancellationToken cancellationToken = default)
            => inner.CreateTransactionAsync(watchKeys, cancellationToken);

        public ValueTask<RespireWatchedTransaction> CreateTransactionAsync(params ReadOnlySpan<RespireKey> watchKeys)
            => inner.CreateTransactionAsync(watchKeys);

        public ValueTask<RespireWatchedTransaction> CreateTransactionAsync(
            ReadOnlySpan<RespireKey> watchKeys, CancellationToken cancellationToken)
            => inner.CreateTransactionAsync(watchKeys, cancellationToken);

        public ValueTask<RespireResult> ExecuteAsync(RespireCommand command, params RespireValue[] args)
            => inner.ExecuteAsync(command, args);

        public ValueTask<RespireResult> ExecuteAsync(
            RespireCommand command,
            RespireValue[] args,
            RespireCommandFlags flags = RespireCommandFlags.None,
            CancellationToken cancellationToken = default)
            => inner.ExecuteAsync(command, args, flags, cancellationToken);

        public ValueTask<RespireResult> ExecuteAsync(
            RespireCommandInterpolatedStringHandler command,
            RespireCommandFlags flags = RespireCommandFlags.None,
            CancellationToken cancellationToken = default)
            => inner.ExecuteAsync(command, flags, cancellationToken);

        public ValueTask ExecuteFireAndForgetAsync(RespireCommand command, params RespireValue[] args)
            => inner.ExecuteFireAndForgetAsync(command, args);

        public ValueTask ExecuteFireAndForgetAsync(
            RespireCommand command, RespireValue[] args, CancellationToken cancellationToken = default)
            => inner.ExecuteFireAndForgetAsync(command, args, cancellationToken);

        public ValueTask ExecuteFireAndForgetAsync(
            RespireCommandInterpolatedStringHandler command,
            CancellationToken cancellationToken = default)
            => inner.ExecuteFireAndForgetAsync(command, cancellationToken);

        public IRespireClient WithKeyPrefix(string prefix) => inner.WithKeyPrefix(prefix);

        public IRespireClient WithReadFrom(RespireReadFrom readFrom) => inner.WithReadFrom(readFrom);

        public IRespireClient WithoutClientCache() => inner.WithoutClientCache();

        public IRespireClient WithKeyPrefix(RespireKey prefix) => inner.WithKeyPrefix(prefix);

        public IRespireClient WithPubSubPrefix(string prefix) => inner.WithPubSubPrefix(prefix);

        public IRespireClient WithPubSubPrefix(RespireKey prefix) => inner.WithPubSubPrefix(prefix);

        public ValueTask<T?> GetOrSetAsync<T>(RespireKey key, Func<CancellationToken, ValueTask<T?>> factory,
            RespireExpiry expiry, CancellationToken cancellationToken = default)
            => inner.GetOrSetAsync(key, factory, expiry, cancellationToken);

        public ValueTask<T?> GetOrSetAsync<T>(RespireKey key, RespireCacheAsideOptions options,
            Func<CancellationToken, ValueTask<T?>> factory, RespireExpiry expiry, CancellationToken cancellationToken = default)
            => inner.GetOrSetAsync(key, options, factory, expiry, cancellationToken);

        public RespireKey ResolveKey(RespireKey key) => inner.ResolveKey(key);

        public RespireChannel ResolveChannel(RespireChannel channel) => inner.ResolveChannel(channel);

        // The test owns the wrapped client's lifetime.
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    internal interface IMemberPinningClient : IRespireClient, IRespireNameResolver, IRespireMemberPinning;

    /// <summary>
    /// Stands in for a client that switches members per call, such as a failover group's client:
    /// <see cref="IRespireMemberPinning.PinMember"/> returns <see cref="Pinned"/>, and every other
    /// call goes to <see cref="Unpinned"/> and is recorded.
    /// </summary>
    public class MemberPinningProxy : DispatchProxy
    {
        public IRespireClient Unpinned
        {
            get; private set;
        } = null!;

        public IRespireClient Pinned
        {
            get; private set;
        } = null!;

        public IRespireClient Client => (IRespireClient)(object)this;

        public List<string> UnpinnedCalls
        {
            get;
        } = [];

        public int PinCount
        {
            get; private set;
        }

        internal static MemberPinningProxy Create(IRespireClient unpinned, IRespireClient pinned)
        {
            var proxy = (MemberPinningProxy)(object)Create<IMemberPinningClient, MemberPinningProxy>();
            proxy.Unpinned = unpinned;
            proxy.Pinned = pinned;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            if (method!.Name == nameof(IRespireMemberPinning.PinMember))
            {
                PinCount++;
                return Pinned;
            }

            lock (UnpinnedCalls)
            {
                UnpinnedCalls.Add(method.Name);
            }

            try
            {
                return method.Invoke(Unpinned, arguments);
            }
            catch (TargetInvocationException error) when (error.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.InnerException);
                throw;
            }
        }
    }

    private sealed class BlockingUnlinkKeyCommands(IRespireKeyCommands inner) : IRespireKeyCommands
    {
        public ValueTask<long> DeleteAsync(RespireKey key, CancellationToken cancellationToken)
            => DeleteAsync([key], cancellationToken);

        public ValueTask<long> UnlinkAsync(RespireKey key, CancellationToken cancellationToken)
            => UnlinkAsync([key], cancellationToken);

        public ValueTask<long> TouchAsync(RespireKey key, CancellationToken cancellationToken)
            => TouchAsync([key], cancellationToken);

        public ValueTask<string?[]> SortAsync(RespireKey key, RespireSortOptions? options = null, CancellationToken cancellationToken = default) => inner.SortAsync(key, options, cancellationToken);

        public ValueTask<T?[]> SortAsync<T>(RespireKey key, RespireSortOptions? options = null, CancellationToken cancellationToken = default) => inner.SortAsync<T>(key, options, cancellationToken);

        public ValueTask<long> SortStoreAsync(RespireKey key, RespireKey destination, RespireSortOptions? options = null, CancellationToken cancellationToken = default) => inner.SortStoreAsync(key, destination, options, cancellationToken);

        public ValueTask<RespireKey?> RandomAsync(CancellationToken cancellationToken = default) => inner.RandomAsync(cancellationToken);

        public ValueTask<bool> MoveAsync(RespireKey key, int database, CancellationToken cancellationToken = default) => inner.MoveAsync(key, database, cancellationToken);

        public ValueTask<bool> MoveAsync(RespireKey key, int database, bool replace, CancellationToken cancellationToken = default) => inner.MoveAsync(key, database, replace, cancellationToken);

        private readonly TaskCompletionSource<long> _unlink =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Complete() => _unlink.TrySetResult(0);

        public ValueTask<long> DeleteAsync(params ReadOnlySpan<RespireKey> keys) => inner.DeleteAsync(keys);

        public ValueTask<long> DeleteAsync(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken)
            => inner.DeleteAsync(keys, cancellationToken);

        public ValueTask<long> UnlinkAsync(params ReadOnlySpan<RespireKey> keys) => new(_unlink.Task);

        public ValueTask<long> UnlinkAsync(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken)
            => new(_unlink.Task);

        public ValueTask<byte[]?> DumpAsync(RespireKey key, CancellationToken cancellationToken = default)
            => inner.DumpAsync(key, cancellationToken);

        public ValueTask<bool> RestoreAsync(RespireKey key, ReadOnlyMemory<byte> payload,
            RespireExpiry expiry = default, RespireRestoreOptions options = default, CancellationToken cancellationToken = default)
            => inner.RestoreAsync(key, payload, expiry, options, cancellationToken);

        public ValueTask<bool> ExistsAsync(RespireKey key, CancellationToken cancellationToken = default)
            => inner.ExistsAsync(key, cancellationToken);

        public ValueTask<bool> ExpireAsync(
            RespireKey key,
            RespireExpiry expiry,
            RespireExpireWhen when = RespireExpireWhen.Always,
            CancellationToken cancellationToken = default)
            => inner.ExpireAsync(key, expiry, when, cancellationToken);

        public ValueTask<RespireTtlResult> ExpiryAsync(RespireKey key, CancellationToken cancellationToken = default)
            => inner.ExpiryAsync(key, cancellationToken);

        public ValueTask<RespireExpiryTimeResult> ExpiryTimeAsync(RespireKey key, CancellationToken cancellationToken = default)
            => inner.ExpiryTimeAsync(key, cancellationToken);

        public ValueTask<string?> EncodingAsync(RespireKey key, CancellationToken cancellationToken = default)
            => inner.EncodingAsync(key, cancellationToken);

        public ValueTask<TimeSpan?> IdleTimeAsync(RespireKey key, CancellationToken cancellationToken = default)
            => inner.IdleTimeAsync(key, cancellationToken);

        public ValueTask<long?> FrequencyAsync(RespireKey key, CancellationToken cancellationToken = default)
            => inner.FrequencyAsync(key, cancellationToken);

        public ValueTask<long?> ReferenceCountAsync(RespireKey key, CancellationToken cancellationToken = default)
            => inner.ReferenceCountAsync(key, cancellationToken);

        public ValueTask<RespireExpiryTimeResult> ExpiryTimeAsync(RespireKey key, RespireExpiryTimePrecision precision, CancellationToken cancellationToken = default)
            => inner.ExpiryTimeAsync(key, precision, cancellationToken);

        public ValueTask<RespireKeyType> TypeAsync(RespireKey key, CancellationToken cancellationToken = default)
            => inner.TypeAsync(key, cancellationToken);

        public ValueTask<bool> RenameAsync(
            RespireKey key, RespireKey newKey, CancellationToken cancellationToken = default)
            => inner.RenameAsync(key, newKey, cancellationToken);

        public ValueTask<bool> TryRenameAsync(
            RespireKey key, RespireKey newKey, CancellationToken cancellationToken = default)
            => inner.TryRenameAsync(key, newKey, cancellationToken);

        public ValueTask<bool> CopyAsync(
            RespireKey source,
            RespireKey destination,
            bool replace = false,
            CancellationToken cancellationToken = default)
            => inner.CopyAsync(source, destination, replace, cancellationToken);

        public ValueTask<bool> CopyAsync(
            RespireKey source, RespireKey destination, int destinationDatabase, bool replace = false,
            CancellationToken cancellationToken = default)
            => inner.CopyAsync(source, destination, destinationDatabase, replace, cancellationToken);

        public ValueTask<long> TouchAsync(params ReadOnlySpan<RespireKey> keys) => inner.TouchAsync(keys);

        public ValueTask<long> TouchAsync(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken)
            => inner.TouchAsync(keys, cancellationToken);

        public ValueTask<RespireClusterScanPage> ScanClusterPageAsync(
            RespireClusterScanCursor cursor, string? match = null, RespireKeyType? type = null,
            int countHint = 250, CancellationToken cancellationToken = default)
            => inner.ScanClusterPageAsync(cursor, match, type, countHint, cancellationToken);

        public ValueTask<RespireValkeyClusterScanPage> ScanValkeyClusterPageAsync(
            string cursor = "0", string? match = null, RespireKeyType? type = null,
            int countHint = 250, int? slot = null, CancellationToken cancellationToken = default)
            => inner.ScanValkeyClusterPageAsync(cursor, match, type, countHint, slot, cancellationToken);

        public IAsyncEnumerable<string> ScanAsync(
            string? match = null,
            RespireKeyType? type = null,
            int countHint = 250,
            CancellationToken cancellationToken = default)
            => inner.ScanAsync(match, type, countHint, cancellationToken);
    }
}
