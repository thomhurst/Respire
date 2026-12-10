using Respire.StackExchangeCompat;
using Respire.Tests.Networking;
using StackExchange.Redis;
using TUnit.Core;
using Assert = Xunit.Assert;

namespace Respire.StackExchangeCompat.Tests;

[ClassDataSource<RedisTestContainer>(Shared = SharedType.PerTestSession)]
public class StringGetWithExpiryTests(RedisTestContainer redis)
{
    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task StringGetWithExpiryMatchesStackExchangeRedis(int protocol)
    {
        var options = RespireOptions.Parse(redis.IsolatedConnectionString) with
        {
            Connections = 1,
            Protocol = protocol == 2 ? RespireProtocol.Resp2 : RespireProtocol.Resp3,
        };
        await using var connection = RespireConnectionMultiplexer.Create(options);
        using var control = await ConnectionMultiplexer.ConnectAsync(redis.IsolatedStackExchangeConnectionString);
        var database = connection.GetDatabase();
        var expected = control.GetDatabase();
        byte[] binary = [0xfe, 0, 0x81];
        await expected.StringSetAsync("persistent", binary);
        await expected.StringSetAsync("expiring", "leased", TimeSpan.FromSeconds(30));
        await expected.HashSetAsync("hash", "field", "value");

        foreach (var key in new RedisKey[] { "missing", "persistent", "expiring" })
        {
            var reference = await expected.StringGetWithExpiryAsync(key);
            var sync = database.StringGetWithExpiry(key);
            var asynchronous = await database.StringGetWithExpiryAsync(key);

            foreach (var actual in new[] { sync, asynchronous })
            {
                Assert.Equal(reference.Value, actual.Value);
                Assert.Equal(reference.Expiry.HasValue, actual.Expiry.HasValue);
            }
        }

        Assert.InRange((await database.StringGetWithExpiryAsync("expiring")).Expiry!.Value.TotalSeconds, 20, 30);

        var batch = database.CreateBatch();
        var queuedExpiring = batch.StringGetWithExpiryAsync("expiring");
        var queuedMissing = batch.StringGetWithExpiryAsync("missing");
        batch.Execute();
        Assert.Equal("leased", (string?)(await queuedExpiring).Value);
        Assert.NotNull((await queuedExpiring).Expiry);
        Assert.True((await queuedMissing).Value.IsNull);

        var transaction = database.CreateTransaction();
        var committed = transaction.StringGetWithExpiryAsync("persistent");
        Assert.True(await transaction.ExecuteAsync());
        Assert.Equal(binary, (byte[]?)(await committed).Value);
        Assert.Null((await committed).Expiry);

        Assert.Equal("WRONGTYPE", (await Assert.ThrowsAsync<RespireServerException>(
            () => database.StringGetWithExpiryAsync("hash"))).Code);
    }

    [Test]
    public async Task StringGetWithExpiryKeepsClientSideCacheEntry()
    {
        await using var client = await RespireClient.ConnectAsync(RespireOptions.Parse(redis.IsolatedConnectionString) with
        {
            Protocol = RespireProtocol.Resp3,
            ClientSideCache = new(),
            Connections = 1,
        });
        await using var connection = RespireConnectionMultiplexer.Wrap(client);
        using var control = await ConnectionMultiplexer.ConnectAsync(redis.IsolatedStackExchangeConnectionString);
        var database = connection.GetDatabase();
        await control.GetDatabase().StringSetAsync("cached", "value", TimeSpan.FromSeconds(30));
        Assert.Equal("value", (string?)await database.StringGetAsync("cached"));
        Assert.Equal("value", (string?)await database.StringGetAsync("cached"));
        Assert.Equal(1, client.ClientSideCache!.GetStatistics().Hits);

        var withExpiry = await database.StringGetWithExpiryAsync("cached");

        Assert.Equal("value", (string?)withExpiry.Value);
        Assert.NotNull(withExpiry.Expiry);
        Assert.Equal("value", (string?)await database.StringGetAsync("cached"));
        Assert.Equal(2, client.ClientSideCache.GetStatistics().Hits);
    }
}
