using System.Text;
using StackExchange.Redis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.StackExchangeCompat.Tests;

// The oracle is StackExchange.Redis itself. Its Twemproxy mode hashes keys and channels like a cluster
// without discovering a topology, so the comparison needs no server.
public class HashSlotTests
{
    private static readonly RedisKey[] s_keys =
    [
        "123456789",
        "{user1000}.following",
        "{user1000}.followers",
        "foo{}{bar}",
        "foo{{bar}}zap",
        "foo{bar}{zap}",
        "{}",
        "",
        "Grüße 🫁",
        new byte[] { 0xff, 0, 0x80, (byte)'{', 0xfe, (byte)'}' },
        new string('k', 300),
    ];

    private static readonly RedisChannel[] s_channels =
    [
        RedisChannel.Literal("news"),
        RedisChannel.Literal("{user1000}.events"),
        RedisChannel.Literal(new byte[] { 0xff, 0, 0x80 }),
        RedisChannel.Pattern("news.*"),
        RedisChannel.Sharded("orders"),
        RedisChannel.Literal(new string('c', 300)),
    ];

    [Test]
    public async Task KeySlotsMatchStackExchangeRedis()
    {
        using var oracle = await ConnectOracleAsync(channelPrefix: null);
        await using var adapter = RespireConnectionMultiplexer.Create(ClusterOptions());

        foreach (var key in s_keys)
        {
            var expected = oracle.HashSlot(key);
            await Assert.That(expected).IsBetween(0, 16383);
            await Assert.That(adapter.HashSlot(key)).IsEqualTo(expected);
            await Assert.That(adapter.GetHashSlot(key)).IsEqualTo(expected);
        }

        await Assert.That(oracle.HashSlot((RedisKey)"123456789")).IsEqualTo(12739);
        await Assert.That(adapter.HashSlot(default(RedisKey))).IsEqualTo(oracle.HashSlot(default(RedisKey)));
        await Assert.That(adapter.HashSlot(default(RedisKey))).IsEqualTo(-1);
    }

    [Test]
    public async Task KeySlotsIncludeTheStackExchangeKeyPrefix()
    {
        using var oracle = await ConnectOracleAsync(channelPrefix: null);
        await using var adapter = RespireConnectionMultiplexer.Create(ClusterOptions());
        var key = ((RedisKey)"order:1").Prepend("tenant:");

        await Assert.That(adapter.HashSlot(key)).IsEqualTo(oracle.HashSlot(key));
        await Assert.That(adapter.HashSlot(key)).IsEqualTo(oracle.HashSlot((RedisKey)"tenant:order:1"));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task KeySlotsIncludeTheNativeKeyPrefixTheAdapterSends(bool wrap)
    {
        using var oracle = await ConnectOracleAsync(channelPrefix: null);
        var options = ClusterOptions() with { KeyPrefix = "app:" };
        await using var adapter = wrap
            ? RespireConnectionMultiplexer.Wrap(RespireClient.Create(options), ownsClient: true)
            : RespireConnectionMultiplexer.Create(options);

        foreach (var key in s_keys)
        {
            await Assert.That(adapter.HashSlot(key)).IsEqualTo(oracle.HashSlot(key.Prepend("app:")));
        }

        await Assert.That(adapter.HashSlot((RedisKey)"{user1000}.a")).IsEqualTo(oracle.HashSlot((RedisKey)"user1000"));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ChannelSlotsMatchStackExchangeRedis(bool wrap)
    {
        using var oracle = await ConnectOracleAsync(channelPrefix: null);
        var options = ClusterOptions();
        await using var adapter = wrap
            ? RespireConnectionMultiplexer.Wrap(RespireClient.Create(options), ownsClient: true)
            : RespireConnectionMultiplexer.Create(options);

        foreach (var channel in s_channels)
        {
            var expected = oracle.HashSlot(channel);
            await Assert.That(expected).IsBetween(0, 16383);
            await Assert.That(adapter.HashSlot(channel)).IsEqualTo(expected);
        }

        await Assert.That(adapter.HashSlot(default(RedisChannel))).IsEqualTo(oracle.HashSlot(default(RedisChannel)));
        await Assert.That(adapter.HashSlot(default(RedisChannel))).IsEqualTo(-1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ChannelSlotsIncludeThePubSubPrefixLikeTheChannelPrefix(bool wrap)
    {
        using var oracle = await ConnectOracleAsync(channelPrefix: "chan:");
        var options = ClusterOptions() with { PubSubPrefix = "chan:" };
        await using var adapter = wrap
            ? RespireConnectionMultiplexer.Wrap(RespireClient.Create(options), ownsClient: true)
            : RespireConnectionMultiplexer.Create(options);

        foreach (var channel in s_channels)
        {
            await Assert.That(adapter.HashSlot(channel)).IsEqualTo(oracle.HashSlot(channel));
        }
    }

    [Test]
    public async Task StandaloneReturnsNoSlotLikeStackExchangeRedis()
    {
        using var oracle = await ConnectionMultiplexer.ConnectAsync(OracleConfiguration(null, Proxy.None));
        await using var adapter = RespireConnectionMultiplexer.Create(new RespireOptions
        {
            Endpoints = [new("127.0.0.1", 1)],
            KeyPrefix = "app:",
            PubSubPrefix = "chan:",
        });

        await Assert.That(oracle.HashSlot((RedisKey)"123456789")).IsEqualTo(-1);
        await Assert.That(adapter.HashSlot((RedisKey)"123456789")).IsEqualTo(-1);
        await Assert.That(adapter.GetHashSlot((RedisKey)"123456789")).IsEqualTo(-1);
        await Assert.That(oracle.HashSlot(RedisChannel.Literal("news"))).IsEqualTo(-1);
        await Assert.That(adapter.HashSlot(RedisChannel.Literal("news"))).IsEqualTo(-1);
    }

    [Test]
    public async Task NotificationChannelsHashAsOrdinaryChannels()
    {
        await using var adapter = RespireConnectionMultiplexer.Create(ClusterOptions() with { PubSubPrefix = "chan:" });
        RedisKey key = "user:1";
        var channel = RedisChannel.KeySpaceSingleKey(key, 0);
        var physical = Encoding.UTF8.GetBytes("chan:" + channel);

        await Assert.That(adapter.HashSlot(channel)).IsEqualTo(new RespireKey(physical).ClusterSlot);
    }

    private static RespireOptions ClusterOptions() => new()
    {
        Endpoints = [new("127.0.0.1", 1)],
        UseCluster = true,
    };

    private static Task<ConnectionMultiplexer> ConnectOracleAsync(string? channelPrefix)
        => ConnectionMultiplexer.ConnectAsync(OracleConfiguration(channelPrefix, Proxy.Twemproxy));

    private static ConfigurationOptions OracleConfiguration(string? channelPrefix, Proxy proxy)
    {
        var configuration = new ConfigurationOptions
        {
            EndPoints = { { "127.0.0.1", 1 } },
            AbortOnConnectFail = false,
            ConnectTimeout = 100,
            ConnectRetry = 0,
            Proxy = proxy,
        };

        if (channelPrefix is not null)
        {
            configuration.ChannelPrefix = RedisChannel.Literal(channelPrefix);
        }

        return configuration;
    }
}
