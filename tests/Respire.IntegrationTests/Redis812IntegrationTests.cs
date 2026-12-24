using System.Text;
using FluentAssertions;
using Respire.Probabilistic;
using Testcontainers.Redis;
using TUnit.Core;
using TUnit.Core.Interfaces;

namespace Respire.IntegrationTests;

// Native bitmaps need a server-wide setting, so these tests own their server.
public sealed class Redis812Container : IAsyncInitializer, IAsyncDisposable
{
    private RedisContainer? _container;

    private RedisContainer Container => _container ?? throw new InvalidOperationException("Redis container has not been initialized.");

    public RespireOptions Options(int protocol) => new()
    {
        Endpoints = [new(Container.Hostname, Container.GetMappedPublicPort(6379))],
        Database = TestContext.Current!.Isolation.UniqueId,
        Protocol = (RespireProtocol)protocol,
        Connections = 1,
    };

    public async Task InitializeAsync() => _container = await ContainerStartRetry.StartRedisAsync(() => new RedisBuilder("redis:8.12-alpine")
        .WithCommand("redis-server", "--databases", "4096", "--notify-keyspace-events", "KEA", "--bitmap-default-roaring", "yes")
        .Build(), RedisBuilder.RedisPort);

    public ValueTask DisposeAsync() => _container?.DisposeAsync() ?? ValueTask.CompletedTask;
}

[Category(TestCategories.ProtocolIndependent)]
[ClassDataSource<Redis812Container>(Shared = SharedType.PerTestSession)]
public class Redis812IntegrationTests(Redis812Container fixture)
{
    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task NativeBitmapsReportAndFilterByBitmapType(int protocol)
    {
        await using var client = await RespireClient.ConnectAsync(fixture.Options(protocol));
        var prefix = $"bitmap:{Guid.NewGuid():N}:";
        var bitmap = prefix + "flags";
        await client.SetAsync(prefix + "text", "value");

        using (var reply = await client.ExecuteAsync(RespireCommands.Bitmap.SETBIT, bitmap, 7, 1))
        {
        }

        (await client.Keys.TypeAsync(bitmap)).Should().Be(RespireKeyType.Bitmap);
        var keys = new List<string>();

        await foreach (string key in client.Keys.ScanAsync(prefix + "*", RespireKeyType.Bitmap))
        {
            keys.Add(key);
        }

        keys.Should().Equal(bitmap);
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task CountMinIncrementsCanLowerAnEstimateButNotBelowZero(int protocol)
    {
        await using var client = await RespireClient.ConnectAsync(fixture.Options(protocol));
        string key = $"count-min:{Guid.NewGuid():N}";
        var probabilistic = new RespireProbabilisticClient(client);
        await probabilistic.CountMinInitializeByDimensionsAsync(key, 100, 5);
        await probabilistic.CountMinIncrementAsync(key, new Dictionary<RespireValue, long> { ["x"] = 5 });

        (await probabilistic.CountMinIncrementAsync(key, new Dictionary<RespireValue, long> { ["x"] = -2 })).Should().Equal(3);

        var underflow = new Dictionary<RespireValue, long> { ["y"] = 1, ["x"] = -20 };
        (await probabilistic.Awaiting(p => p.CountMinIncrementAsync(key, underflow).AsTask())
            .Should().ThrowAsync<RespireServerException>()).Which.Message.Should().Contain("underflow");
        (await probabilistic.CountMinQueryAsync(key, ["x", "y"])).Should().Equal(3, 1);
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task BitmapPositionsReadStringAndNativeBitmaps(int protocol)
    {
        await using var client = await RespireClient.ConnectAsync(fixture.Options(protocol));
        var bitmaps = client.Bitmaps.Should().BeAssignableTo<IRespireBitmapPositionsCommands>().Subject;
        var prefix = $"positions:{Guid.NewGuid():N}:";
        var text = prefix + "text";
        var native = prefix + "native";

        // "@" is 0b01000000 and "A" is 0b01000001, so the set bits are 1, 9 and 15.
        await client.SetAsync(text, "@A");

        foreach (var offset in new long[] { 1, 9, 15 })
        {
            await client.Bitmaps.SetAsync(native, offset, true);
        }

        (await client.Keys.TypeAsync(text)).Should().Be(RespireKeyType.String);
        (await client.Keys.TypeAsync(native)).Should().Be(RespireKeyType.Bitmap);

        foreach (var key in new[] { text, native })
        {
            (await bitmaps.PositionsAsync(key, true, 0, -1)).Should().Equal(1, 9, 15);
            (await bitmaps.PositionsAsync(key, true, 1, 1)).Should().Equal(9, 15);
            (await bitmaps.PositionsAsync(key, true, 2, 10, RespireBitIndexUnit.Bit)).Should().Equal(9);
            (await bitmaps.PositionsAsync(key, false, 0, 7, RespireBitIndexUnit.Bit)).Should().Equal(0, 2, 3, 4, 5, 6, 7);
            (await bitmaps.PositionsAsync(key, true, 0, -1, RespireBitIndexUnit.Bit, limit: 2)).Should().Equal(1, 9);
            (await bitmaps.PositionsAsync(key, false, 8, 15, RespireBitIndexUnit.Bit, limit: 2)).Should().Equal(8, 10);
            (await bitmaps.PositionsAsync(key, true, 0, -1, limit: 0)).Should().BeEmpty();

            // With byte units Redis finishes the byte that holds the last match, so the result can exceed the limit.
            (await bitmaps.PositionsAsync(key, true, 1, 1, limit: 1)).Should().Equal(9, 15);
        }

        (await bitmaps.PositionsAsync(prefix + "missing", true, 0, -1)).Should().BeEmpty();

        using var batch = client.CreateBatch();
        var queue = batch.Bitmaps.Should().BeAssignableTo<IRespireBatchBitmapPositionsCommands>().Subject;
        var batchText = queue.Positions(text, true, 0, -1);
        var batchNative = queue.Positions(native, false, 8, 15, RespireBitIndexUnit.Bit, limit: 1);
        await batch.ExecuteAsync();

        batchText.Result.Should().Equal(1, 9, 15);
        batchNative.Result.Should().Equal(8);

        await using var transaction = client.CreateTransaction();
        var transactionQueue = transaction.Bitmaps.Should().BeAssignableTo<IRespireBatchBitmapPositionsCommands>().Subject;
        var transactionNative = transactionQueue.Positions(native, true, 0, -1, RespireBitIndexUnit.Bit);
        await transaction.CommitAsync();

        transactionNative.Result.Should().Equal(1, 9, 15);
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task SetMemberExpiryAndBlessingEventsAreParsed(int protocol)
    {
        var options = fixture.Options(protocol);
        await using var client = await RespireClient.ConnectAsync(options);
        var key = Encoding.UTF8.GetBytes($"events:{Guid.NewGuid():N}");
        await using var subscription = await client.SubscribeAsync(RespireChannel.KeySpaceSingleKey(key, options.Database));

        foreach (var scenario in new (RespireCommand Command, RespireValue[] Args, RespireKeyNotificationType Type)[]
        {
            (RespireCommands.Set.SADD, [key, "first", "second"], RespireKeyNotificationType.SAdd),
            (RespireCommands.Set.SEXPIRE, [key, 100, "MEMBERS", 1, "first"], RespireKeyNotificationType.SExpire),
            (RespireCommands.Set.SPERSIST, [key, "MEMBERS", 1, "first"], RespireKeyNotificationType.SPersist),
            (RespireCommands.Key.BLESS_SET, [key, "NO-EVICT"], RespireKeyNotificationType.Bless),
            (RespireCommands.Key.BLESS_CLEAR, [key, "NO-EVICT"], RespireKeyNotificationType.Unbless),
            (RespireCommands.Set.SPEXPIRE, [key, 10, "MEMBERS", 1, "second"], RespireKeyNotificationType.SExpire),
        })
        {
            using var reply = await client.ExecuteAsync(scenario.Command, scenario.Args);
            await ReadMatchingAsync(subscription, key, scenario.Type);
        }

        await ReadMatchingAsync(subscription, key, RespireKeyNotificationType.SExpired);
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task KeyProtectionAddsReadsScansAndRemovesNoEvict(int protocol)
    {
        await using var root = await RespireClient.ConnectAsync(fixture.Options(protocol));
        var prefix = $"bless:{Guid.NewGuid():N}:";
        var client = root.WithKeyPrefix(prefix);
        var keys = (IRespireKeyProtectionCommands)client.Keys;
        await client.Strings.SetAsync("protected", "value");
        await client.Strings.SetAsync("plain", "value");

        (await keys.ProtectAsync("protected")).Should().BeTrue();
        (await keys.ProtectAsync("protected")).Should().BeFalse();
        (await keys.GetProtectionAsync("protected")).Should().Be(RespireKeyProtection.NoEvict);
        (await keys.GetProtectionAsync("plain")).Should().Be(RespireKeyProtection.None);

        var scanned = new List<string>();

        await foreach (var key in keys.ScanProtectedAsync(countHint: 1))
        {
            scanned.Add(key);
        }

        scanned.Distinct().Should().Equal("protected");
        await keys.Invoking(async k => await k.GetProtectionAsync("missing"))
            .Should().ThrowAsync<RespireServerException>();

        using var batch = client.CreateBatch();
        var queue = (IRespireBatchKeyProtectionCommands)batch.Keys;
        var protectPlain = queue.Protect("plain");
        var readPlain = queue.GetProtection("plain");
        var unprotectPlain = queue.Unprotect("plain");
        await batch.ExecuteAsync();

        protectPlain.Result.Should().BeTrue();
        readPlain.Result.Should().Be(RespireKeyProtection.NoEvict);
        unprotectPlain.Result.Should().BeTrue();

        (await keys.UnprotectAsync("protected")).Should().BeTrue();
        (await keys.UnprotectAsync("protected")).Should().BeFalse();
        (await keys.GetProtectionAsync("protected")).Should().Be(RespireKeyProtection.None);
    }

    private static async Task ReadMatchingAsync(RespireSubscription subscription, byte[] key, RespireKeyNotificationType type)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await foreach (var message in subscription.WithCancellation(timeout.Token))
        {
            if (message.TryParseKeyNotification(out var notification) && notification.Type == type
                && notification.KeyBytes.Span.SequenceEqual(key))
            {
                return;
            }
        }

        throw new InvalidOperationException($"Subscription ended before {type} was delivered.");
    }
}
