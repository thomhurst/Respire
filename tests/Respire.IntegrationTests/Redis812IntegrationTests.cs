using System.Text;
using FluentAssertions;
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
