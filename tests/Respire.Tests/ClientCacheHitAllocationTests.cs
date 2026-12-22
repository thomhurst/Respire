using System.Runtime.CompilerServices;
using System.Text;
using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;
using Respire.Tests.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public class ClientCacheHitAllocationTests
{
    [Test]
    public async Task DecodedStringsCountAgainstTheLimitAndInvalidationRemovesTheirSize()
    {
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate configuration and connection state.
        await using var client = RespireClient.Create(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", 1)],
            ClientSideCache = new() { MaxSizeBytes = 200 },
        });
#pragma warning restore RESP010
        var cache = client.Core.ClientCache!;
        var key = new RespireKey("key");
        var token = cache.BeginRead(in key);
        var response = RespValue.BulkString(new byte[100]);
        cache.CompleteRead(in token, in response, allowInsert: true);
        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That((await client.GetStringAsync("key"))!.Length).IsEqualTo(100);
        await Assert.That(cache.SizeBytes).IsLessThanOrEqualTo(200);
        await Assert.That(cache.Count).IsEqualTo(0);
        await Assert.That(cache.SizeBytes).IsEqualTo(0);

        response = RespValue.BulkString("é😀"u8.ToArray());
        token = cache.BeginRead(in key);
        cache.CompleteRead(in token, in response, allowInsert: true);
        var binarySize = cache.SizeBytes;
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("é😀");
        var decodedSize = cache.SizeBytes;
        await Assert.That(decodedSize).IsGreaterThan(binarySize);
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("é😀");
        await Assert.That(cache.SizeBytes).IsEqualTo(decodedSize);
        cache.Invalidate(in key);
        await Assert.That(cache.SizeBytes).IsEqualTo(0);
    }

    [Test]
    public async Task ConcurrentHitsAndMissesKeepExactTotalsAndOneDecodedEntry()
    {
        var cache = new ClientSideCacheCoordinator(new());
        var key = new RespireKey("key");
        var missing = new RespireKey("missing");
        var token = cache.BeginRead(in key);
        var response = RespValue.BulkString("é😀"u8.ToArray());
        cache.CompleteRead(in token, in response, allowInsert: true);
        await Task.WhenAll(Enumerable.Range(0, 32).Select(worker => Task.Run(() =>
        {
            for (var index = 0; index < 1000; index++)
            {
                if (!cache.TryGetString(in key, out var value) || value != "é😀")
                {
                    throw new InvalidOperationException("Lost a cached value.");
                }

                if (cache.TryGet(in missing, out _))
                {
                    throw new InvalidOperationException("Unexpected cache hit.");
                }
            }
        })));
        var statistics = cache.GetStatistics();
        await Assert.That(statistics.Hits).IsEqualTo(32_000);
        await Assert.That(statistics.Misses).IsEqualTo(32_000);
        await Assert.That(cache.Count).IsEqualTo(1);
        cache.Invalidate(in key);
        await Assert.That(cache.SizeBytes).IsEqualTo(0);
    }

    [Test]
    public async Task StatisticsKeepCountsOfExitedThreadsAndDropTheirCounters()
    {
        var cache = new ClientSideCacheCoordinator(new());
        var key = new RespireKey("key");
        var missing = new RespireKey("missing");
        var token = cache.BeginRead(in key);
        var response = RespValue.BulkString("value"u8.ToArray());
        cache.CompleteRead(in token, in response, allowInsert: true);
        var threads = Enumerable.Range(0, 16).Select(_ => new Thread(() =>
        {
            for (var index = 0; index < 1000; index++)
            {
                cache.TryGet(in key, out RespValue _);
                cache.TryGet(in missing, out RespValue _);
                cache.TryGet(in missing, out RespValue _);
            }
        })).ToArray();

        foreach (var thread in threads)
        {
            thread.Start();
        }

        foreach (var thread in threads)
        {
            thread.Join();
        }

        var statistics = cache.GetStatistics();
        await Assert.That(statistics.Hits).IsEqualTo(16_000);
        await Assert.That(statistics.Misses).IsEqualTo(32_000);

        // A new recording thread folds the exited threads' counters into the retired totals.
        var last = new Thread(() => cache.TryGet(in key, out RespValue _));
        last.Start();
        last.Join();
        statistics = cache.GetStatistics();
        await Assert.That(statistics.Hits).IsEqualTo(16_001);
        await Assert.That(statistics.Misses).IsEqualTo(32_000);
        await Assert.That(cache.InspectForTests().RequestCounterCellCount).IsLessThanOrEqualTo(2);
    }

    [Test]
    public async Task ThreadsAlternatingBetweenCachesCountEachCacheSeparately()
    {
        var first = new ClientSideCacheCoordinator(new());
        var second = new ClientSideCacheCoordinator(new());
        var key = new RespireKey("key");
        var response = RespValue.BulkString("value"u8.ToArray());
        var token = first.BeginRead(in key);
        first.CompleteRead(in token, in response, allowInsert: true);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (var index = 0; index < 1000; index++)
            {
                first.TryGet(in key, out RespValue _);
                second.TryGet(in key, out RespValue _);
            }
        })));
        var firstStatistics = first.GetStatistics();
        var secondStatistics = second.GetStatistics();
        await Assert.That(firstStatistics.Hits).IsEqualTo(8_000);
        await Assert.That(firstStatistics.Misses).IsEqualTo(0);
        await Assert.That(secondStatistics.Hits).IsEqualTo(0);
        await Assert.That(secondStatistics.Misses).IsEqualTo(8_000);
    }

    [Test]
    public async Task IdleThreadDoesNotKeepReleasedCacheCountersAlive()
    {
        WeakReference[] released = [];
        using var recorded = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            released = RecordAgainstTwoCounters();
            recorded.Set();
            finish.Wait();
        });
        thread.Start();
        recorded.Wait();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var alive = released.Count(reference => reference.IsAlive);

        finish.Set();
        thread.Join();
        await Assert.That(alive).IsEqualTo(0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] RecordAgainstTwoCounters()
    {
        var first = new ClientCacheRequestCounters();
        var second = new ClientCacheRequestCounters();
        first.Record(hit: true);
        second.Record(hit: false);

        return [new(first), new(second)];
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StringMemoizationPreservesNullBinaryCopiesAndInvalidation(bool isNull)
    {
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate configuration and connection state.
        await using var client = RespireClient.Create(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", 1)],
            ClientSideCache = new(),
        });
#pragma warning restore RESP010
        var cache = client.Core.ClientCache!;
        var key = new RespireKey("key");
        var token = cache.BeginRead(in key);
        var response = isNull ? RespValue.Null : RespValue.BulkString(new byte[] { 0xff, 0, 65 });
        cache.CompleteRead(in token, in response, allowInsert: true);
        var first = await client.GetStringAsync("key");
        var second = await client.GetStringAsync("key");
        await Assert.That(second).IsSameReferenceAs(first);
        await Assert.That(first).IsEqualTo(isNull ? null : "�\0A");

        if (!isNull)
        {
            var bytes = (await client.GetBytesAsync("key"))!;
            bytes[0] = 1;
            await Assert.That((await client.GetBytesAsync("key"))![0]).IsEqualTo((byte)0xff);
            await Assert.That(await client.GetStringAsync("key")).IsEqualTo("�\0A");
        }

        cache.Invalidate(in key);
        token = cache.BeginRead(in key);
        response = RespValue.BulkString("new"u8.ToArray());
        cache.CompleteRead(in token, in response, allowInsert: true);
        await Assert.That(await client.GetStringAsync("key")).IsEqualTo("new");
    }

    [Test]
    [NotInParallel]
    [Arguments("ascii-value")]
    [Arguments("é😀value")]
    public async Task WarmPublicStringHitsAllocateNothing(string text)
    {
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate configuration and connection state.
        await using var client = RespireClient.Create(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", 1)],
            ClientSideCache = new(),
        });
#pragma warning restore RESP010
        var cache = client.Core.ClientCache!;
        var key = new RespireKey("key");
        var token = cache.BeginRead(in key);
        var response = RespValue.BulkString(Encoding.UTF8.GetBytes(text));
        cache.CompleteRead(in token, in response, allowInsert: true);

        for (var index = 0; index < 32; index++)
        {
            Measure(client, false);
            Measure(client, true);
        }

        var measured = AllocationMeasurement.WithoutConcurrentGc(() => (
            Actual: Measure(client, false), Control: Measure(client, true)));
        await Assert.That(measured.Actual).IsEqualTo(0);
        await Assert.That(measured.Control).IsGreaterThanOrEqualTo(37_000);
        await Assert.That(cache.GetStatistics().Misses).IsEqualTo(0);
    }

    [Test]
    [NotInParallel]
    [Arguments("ascii-value")]
    [Arguments("é😀value")]
    public async Task WarmPublicHashStringHitsAllocateNothing(string text)
    {
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate configuration and connection state.
        await using var client = RespireClient.Create(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", 1)],
            ClientSideCache = new(),
        });
#pragma warning restore RESP010
        var cache = client.Core.ClientCache!;
        PublishHashField(cache, RespValue.BulkString(Encoding.UTF8.GetBytes(text)));

        for (var index = 0; index < 32; index++)
        {
            MeasureHash(client, false);
            MeasureHash(client, true);
        }

        var measured = AllocationMeasurement.WithoutConcurrentGc(() => (
            Actual: MeasureHash(client, false), Control: MeasureHash(client, true)));
        await Assert.That(measured.Actual).IsEqualTo(0);
        await Assert.That(measured.Control).IsGreaterThanOrEqualTo(37_000);
        await Assert.That(await client.Hashes.GetStringAsync("hash", "field")).IsEqualTo(text);
        await Assert.That(cache.GetStatistics().Misses).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HashStringHitsCountOnceMemoizeTextAndReleaseItsSize(bool isNull)
    {
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate configuration and connection state.
        await using var client = RespireClient.Create(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", 1)],
            ClientSideCache = new(),
        });
#pragma warning restore RESP010
        var cache = client.Core.ClientCache!;
        PublishHashField(cache, isNull ? RespValue.Null : RespValue.BulkString("é😀"u8.ToArray()));
        var binarySize = cache.SizeBytes;
        var first = await client.Hashes.GetStringAsync("hash", "field");
        var second = await client.Hashes.GetStringAsync("hash", "field");
        await Assert.That(first).IsEqualTo(isNull ? null : "é😀");
        await Assert.That(second).IsSameReferenceAs(first);
        // A decoded value counts against the limit once; a null reply has no text to retain.
        if (isNull)
        {
            await Assert.That(cache.SizeBytes).IsEqualTo(binarySize);
        }
        else
        {
            await Assert.That(cache.SizeBytes).IsGreaterThan(binarySize);
        }

        var statistics = cache.GetStatistics();
        await Assert.That(statistics.Hits).IsEqualTo(2);
        await Assert.That(statistics.Misses).IsEqualTo(0);
        cache.Invalidate(new RespireKey("hash"));
        await Assert.That(cache.Count).IsEqualTo(0);
        await Assert.That(cache.SizeBytes).IsEqualTo(0);
    }

    [Test]
    public async Task DecodedHashTextOverTheLimitStillReturnsAndTrimsTheEntry()
    {
        var measured = new ClientSideCacheCoordinator(new());
        PublishHashField(measured, RespValue.BulkString(new byte[100]));
        // The binary entry fits the limit; its decoded text adds 224 bytes and does not.
        var limit = measured.SizeBytes + 100;
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate configuration and connection state.
        await using var client = RespireClient.Create(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", 1)],
            ClientSideCache = new() { MaxSizeBytes = limit },
        });
#pragma warning restore RESP010
        var cache = client.Core.ClientCache!;
        PublishHashField(cache, RespValue.BulkString(new byte[100]));
        await Assert.That(cache.Count).IsEqualTo(1);
        await Assert.That(cache.SizeBytes).IsLessThanOrEqualTo(limit);
        await Assert.That((await client.Hashes.GetStringAsync("hash", "field"))!.Length).IsEqualTo(100);
        await Assert.That(cache.SizeBytes).IsLessThanOrEqualTo(limit);
        await Assert.That(cache.Count).IsEqualTo(0);
        await Assert.That(cache.SizeBytes).IsEqualTo(0);
    }

    [Test]
    public async Task HitOnlyProbesLeaveMissesToTheCountedRoute()
    {
        var cache = new ClientSideCacheCoordinator(new());
        var key = new RespireKey("missing");
        var request = HashFieldRequest();
        await Assert.That(cache.TryGetHit(in key, out _)).IsFalse();
        await Assert.That(cache.TryGetStringHit(in key, out _)).IsFalse();
        await Assert.That(cache.TryGetHit(in request, out _)).IsFalse();
        await Assert.That(cache.TryGetStringHit(in request, out _)).IsFalse();
        var statistics = cache.GetStatistics();
        await Assert.That(statistics.Hits).IsEqualTo(0);
        await Assert.That(statistics.Misses).IsEqualTo(0);
    }

    [Test]
    public async Task WarmConvertedHitsCountOnceAndCompleteSynchronously()
    {
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate configuration and connection state.
        await using var client = RespireClient.Create(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", 1)],
            ClientSideCache = new(),
        });
#pragma warning restore RESP010
        var cache = client.Core.ClientCache!;
        var key = new RespireKey("key");
        var request = new ClientSideCacheCoordinator.QueryRequest(new ClientCacheCommandKey("EXISTS", key.AsValue()), key);
        var token = cache.BeginRead("EXISTS", in request);
        var response = RespValue.Integer(1);
        cache.CompleteRead(in token, in response, allowInsert: true);
        var operation = client.ExistsAsync("key");
        await Assert.That(operation.IsCompletedSuccessfully).IsTrue();
        await Assert.That(await operation).IsTrue();
        var statistics = cache.GetStatistics();
        await Assert.That(statistics.Hits).IsEqualTo(1);
        await Assert.That(statistics.Misses).IsEqualTo(0);
    }

    [Test]
    public async Task DirectExistsAndHashHitsStillRunTheCommandHook()
    {
        var hook = new CommandNameHook();
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate configuration and connection state.
        await using var client = RespireClient.Create(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", 1)],
            ClientSideCache = new(),
            CommandHook = hook,
        });
#pragma warning restore RESP010
        var cache = client.Core.ClientCache!;
        PublishExists(cache, "key", 1);
        PublishHashField(cache, RespValue.BulkString("value"u8.ToArray()));
        await Assert.That(await client.ExistsAsync("key")).IsTrue();
        await Assert.That(await client.Hashes.GetStringAsync("hash", "field")).IsEqualTo("value");
        await Assert.That(hook.Commands).IsEquivalentTo(["EXISTS", "HGET"]);
        var statistics = cache.GetStatistics();
        await Assert.That(statistics.Hits).IsEqualTo(2);
        await Assert.That(statistics.Misses).IsEqualTo(0);
    }

    [Test]
    public async Task DirectExistsAndHashHitsAreSkippedByAViewWithoutTheClientCache()
    {
        using var endpoint = new ReservedUnavailablePort();
#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate configuration and connection state.
        await using var client = RespireClient.Create(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", endpoint.Port)],
            ClientSideCache = new(),
            ConnectTimeout = TimeSpan.FromMilliseconds(200),
            ThreadPoolMonitoring = false,
        });
#pragma warning restore RESP010
        var cache = client.Core.ClientCache!;
        PublishExists(cache, "key", 1);
        PublishHashField(cache, RespValue.BulkString("value"u8.ToArray()));
        var view = client.WithoutClientCache();
        await Assert.That(async () => await view.ExistsAsync("key")).Throws<Exception>();
        await Assert.That(async () => await view.Hashes.GetStringAsync("hash", "field")).Throws<Exception>();
        var statistics = cache.GetStatistics();
        await Assert.That(statistics.Hits).IsEqualTo(0);
        await Assert.That(statistics.Misses).IsEqualTo(0);
        await Assert.That(await client.ExistsAsync("key")).IsTrue();
        await Assert.That(await client.Hashes.GetStringAsync("hash", "field")).IsEqualTo("value");
    }

    [Test]
    public async Task CachedCommandQueryHitsStillRejectADisposedClient()
    {
        var client = RespireClient.Create(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", 1)],
            ClientSideCache = new(),
        });
        var cache = client.Core.ClientCache!;
        PublishHashField(cache, RespValue.BulkString("value"u8.ToArray()));
        await Assert.That(await client.Hashes.GetStringAsync("hash", "field")).IsEqualTo("value");
        await client.DisposeAsync();
        await Assert.That(async () => await client.Hashes.GetStringAsync("hash", "field"))
            .Throws<ObjectDisposedException>();
    }

    [Test]
    [Arguments("key", "field")]
    [Arguments("é😀", "")]
    public async Task DirectExistsAndHashProbesFindEntriesStoredUnderTheGenericKeys(string name, string field)
    {
        var cache = new ClientSideCacheCoordinator(new());
        var primary = new RespireKey(name);
        var key = primary.AsValue();
        await Assert.That(ClientSideCacheCoordinator.TryCreateQueryKey(
            "EXISTS", new Cmd1(Verbs.Exists, key), out var exists)).IsTrue();
        await Assert.That(ClientSideCacheCoordinator.TryCreateQueryKey(
            "HGET", new Cmd2(Verbs.HGet, key, field), out var hashGet)).IsTrue();

        await Assert.That(RespireClient.TryGetDirectExistsHit(cache, key, out _)).IsFalse();
        await Assert.That(RespireClient.TryGetDirectHashGetHit(cache, key, field, out _)).IsFalse();
        Publish(cache, "EXISTS", new(exists, primary), RespValue.Integer(1));
        Publish(cache, "HGET", new(hashGet, primary), RespValue.BulkString("value"u8.ToArray()));

        await Assert.That(RespireClient.TryGetDirectExistsHit(cache, key, out var flag)).IsTrue();
        await Assert.That(flag.AsInteger()).IsEqualTo(1);
        await Assert.That(RespireClient.TryGetDirectHashGetHit(cache, key, field, out var text)).IsTrue();
        await Assert.That(text).IsEqualTo("value");
    }

    private static void Publish(ClientSideCacheCoordinator cache, string operation,
        ClientSideCacheCoordinator.QueryRequest request, RespValue response)
    {
        var token = cache.BeginRead(operation, in request);
        cache.CompleteRead(in token, in response, allowInsert: true);
    }

    private static ClientSideCacheCoordinator.QueryRequest HashFieldRequest()
    {
        var key = new RespireKey("hash");
        return new(new ClientCacheCommandKey("HGET", key.AsValue(), "field"), key);
    }

    private static void PublishExists(ClientSideCacheCoordinator cache, string name, long exists)
    {
        var key = new RespireKey(name);
        var request = new ClientSideCacheCoordinator.QueryRequest(new ClientCacheCommandKey("EXISTS", key.AsValue()), key);
        var token = cache.BeginRead("EXISTS", in request);
        var response = RespValue.Integer(exists);
        cache.CompleteRead(in token, in response, allowInsert: true);
    }

    private sealed class CommandNameHook : RespireCommandHook
    {
        public List<string> Commands
        {
            get;
        } = [];

        public override object? OnExecuting(RespireCommandContext context)
        {
            lock (Commands)
            {
                Commands.Add(context.Command);
            }

            return null;
        }

        public override void OnCompleted(RespireCommandContext context, object? state,
            RespireCommandOutcome outcome, Exception? error)
        {
        }
    }

    private static void PublishHashField(ClientSideCacheCoordinator cache, RespValue response)
    {
        var request = HashFieldRequest();
        var token = cache.BeginRead("HGET", in request);
        cache.CompleteRead(in token, in response, allowInsert: true);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MeasureHash(RespireClient client, bool control)
    {
        var start = GC.GetAllocatedBytesForCurrentThread();

        for (var index = 0; index < 1000; index++)
        {
            var operation = client.Hashes.GetStringAsync("hash", "field");

            if (!operation.IsCompletedSuccessfully)
            {
                throw new InvalidOperationException("Expected a synchronous cache hit.");
            }

#pragma warning disable RESP009 // This warmed synchronous allocation probe consumes an already-completed operation on the measuring thread.
            GC.KeepAlive(operation.Result);

#pragma warning restore RESP009
            if (control)
            {
                GC.KeepAlive(new byte[37]);
            }
        }

        return GC.GetAllocatedBytesForCurrentThread() - start;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Measure(RespireClient client, bool control)
    {
        var start = GC.GetAllocatedBytesForCurrentThread();

        for (var index = 0; index < 1000; index++)
        {
            var operation = client.GetStringAsync("key");

            if (!operation.IsCompletedSuccessfully)
            {
                throw new InvalidOperationException("Expected a synchronous cache hit.");
            }

#pragma warning disable RESP009 // This warmed synchronous allocation probe consumes an already-completed operation on the measuring thread.
            GC.KeepAlive(operation.Result);

#pragma warning restore RESP009
            if (control)
            {
                GC.KeepAlive(new byte[37]);
            }
        }

        return GC.GetAllocatedBytesForCurrentThread() - start;
    }
}
