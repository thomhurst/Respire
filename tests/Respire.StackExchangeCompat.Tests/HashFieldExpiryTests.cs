using Respire.StackExchangeCompat;
using StackExchange.Redis;
using TUnit.Core;
using Assert = Xunit.Assert;

namespace Respire.StackExchangeCompat.Tests;

/// <summary>Redis 8 adds HGETDEL, HGETEX and HSETEX; the reference Redis 7.0 server lacks hash-field expiry.</summary>
public sealed class HashFieldExpiryRedis : RedisTestContainer
{
    protected override string ServerImage => "redis:8.10-alpine";
}

[ClassDataSource<HashFieldExpiryRedis>(Shared = SharedType.PerTestSession)]
public class HashFieldExpiryTests(HashFieldExpiryRedis redis)
{
    private RespireOptions Options(int protocol) => RespireOptions.Parse(redis.IsolatedConnectionString) with
    {
        Connections = 1,
        Protocol = protocol == 2 ? RespireProtocol.Resp2 : RespireProtocol.Resp3,
    };

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task HashFieldExpireAndPersistReturnPerFieldResults(int protocol)
    {
        await using var connection = RespireConnectionMultiplexer.Create(Options(protocol));
        using var control = await ConnectionMultiplexer.ConnectAsync(redis.IsolatedStackExchangeConnectionString);
        var database = connection.GetDatabase();
        var expected = control.GetDatabase();
        await expected.HashSetAsync("hash", [new("a", "1"), new("b", "2"), new("c", "3"), new("d", "4")]);

        Assert.Equal([ExpireResult.Success, ExpireResult.NoSuchField],
            database.HashFieldExpire("hash", ["a", "missing"], TimeSpan.FromMinutes(1)));
        Assert.Equal([ExpireResult.ConditionNotMet],
            await database.HashFieldExpireAsync("hash", ["a"], TimeSpan.FromMinutes(2), ExpireWhen.HasNoExpiry));
        Assert.Equal([ExpireResult.Success],
            await database.HashFieldExpireAsync("hash", ["a"], TimeSpan.FromMilliseconds(90_500), ExpireWhen.HasExpiry));

        var absolute = DateTime.UtcNow.AddMinutes(5).AddMilliseconds(123);
        Assert.Equal([ExpireResult.Success], database.HashFieldExpire("hash", ["b"], absolute));
        Assert.Equal([ExpireResult.ConditionNotMet],
            await database.HashFieldExpireAsync("hash", ["b"], absolute.AddMinutes(-1), ExpireWhen.GreaterThanCurrentExpiry));
        Assert.Equal([ExpireResult.Due], await database.HashFieldExpireAsync("hash", ["d"], TimeSpan.Zero));
        Assert.False(await expected.HashExistsAsync("hash", "d"));

        var absoluteMilliseconds = new DateTimeOffset(absolute).ToUnixTimeMilliseconds();
        Assert.Equal(await expected.HashFieldGetExpireDateTimeAsync("hash", ["a", "b", "c", "missing"]),
            database.HashFieldGetExpireDateTime("hash", ["a", "b", "c", "missing"]));
        Assert.Equal(absoluteMilliseconds, (await database.HashFieldGetExpireDateTimeAsync("hash", ["b"]))[0]);

        var ttls = await database.HashFieldGetTimeToLiveAsync("hash", ["a", "b", "c", "missing"]);
        Assert.InRange(ttls[0], 80_000, 90_500);
        Assert.InRange(ttls[1], 290_000, 300_123);
        Assert.Equal([-1L, -2L], ttls[2..]);
        Assert.Equal(4, database.HashFieldGetTimeToLive("hash", ["a", "b", "c", "missing"]).Length);

        Assert.Equal([PersistResult.Success, PersistResult.ConditionNotMet, PersistResult.NoSuchField],
            database.HashFieldPersist("hash", ["a", "c", "missing"]));
        Assert.Equal([PersistResult.Success], await database.HashFieldPersistAsync("hash", ["b"]));
        Assert.Equal(new long[] { -1L, -1L }, await database.HashFieldGetTimeToLiveAsync("hash", ["a", "b"]));

        RedisValue[] missingKeyFields = ["a", "b"];
        Assert.Equal(await expected.HashFieldExpireAsync("absent", missingKeyFields, TimeSpan.FromMinutes(1)),
            await database.HashFieldExpireAsync("absent", missingKeyFields, TimeSpan.FromMinutes(1)));
        Assert.Equal(await expected.HashFieldPersistAsync("absent", missingKeyFields),
            await database.HashFieldPersistAsync("absent", missingKeyFields));
        Assert.Equal(await expected.HashFieldGetTimeToLiveAsync("absent", missingKeyFields),
            await database.HashFieldGetTimeToLiveAsync("absent", missingKeyFields));
        Assert.Equal(await expected.HashFieldGetExpireDateTimeAsync("absent", missingKeyFields),
            await database.HashFieldGetExpireDateTimeAsync("absent", missingKeyFields));

        await Assert.ThrowsAsync<ArgumentNullException>(() => database.HashFieldExpireAsync("hash", null!, TimeSpan.FromMinutes(1)));
        await Assert.ThrowsAsync<ArgumentException>(() => database.HashFieldExpireAsync(
            "hash", ["a"], new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Unspecified)));
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task HashFieldGetAndDeleteReturnsValuesAndRemovesFields(int protocol)
    {
        await using var connection = RespireConnectionMultiplexer.Create(Options(protocol));
        using var control = await ConnectionMultiplexer.ConnectAsync(redis.IsolatedStackExchangeConnectionString);
        var database = connection.GetDatabase();
        var expected = control.GetDatabase();
        byte[] binary = [0xfe, 0, 0x81];
        await expected.HashSetAsync("hash", [new("a", binary), new("b", "2"), new("c", "3"), new("d", "4"), new("e", "5")]);

        Assert.Equal(binary, (byte[]?)database.HashFieldGetAndDelete("hash", "a"));
        Assert.Equal("2", (string?)await database.HashFieldGetAndDeleteAsync("hash", "b"));
        Assert.True(database.HashFieldGetAndDelete("hash", "missing").IsNull);
        Assert.True((await database.HashFieldGetAndDeleteAsync("absent", "a")).IsNull);

        using (var lease = database.HashFieldGetLeaseAndDelete("hash", "c"))
        {
            Assert.Equal("3"u8.ToArray(), lease!.Memory.ToArray());
        }

        Assert.Null(await database.HashFieldGetLeaseAndDeleteAsync("hash", "missing"));

        var values = await database.HashFieldGetAndDeleteAsync("hash", ["d", "missing", "e"]);
        Assert.Equal(["4", RedisValue.Null, "5"], values);
        Assert.Empty(database.HashFieldGetAndDelete("hash", Array.Empty<RedisValue>()));
        Assert.Equal([RedisValue.Null, RedisValue.Null], database.HashFieldGetAndDelete("absent", ["a", "b"]));
        Assert.False(await expected.KeyExistsAsync("hash"));
        Assert.Throws<ArgumentNullException>(() => database.HashFieldGetAndDelete("hash", (RedisValue[])null!));
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task HashFieldGetAndSetExpiryReturnsValuesAndChangesExpiry(int protocol)
    {
        await using var connection = RespireConnectionMultiplexer.Create(Options(protocol));
        using var control = await ConnectionMultiplexer.ConnectAsync(redis.IsolatedStackExchangeConnectionString);
        var database = connection.GetDatabase();
        var expected = control.GetDatabase();
        await expected.HashSetAsync("hash", [new("a", "1"), new("b", "2"), new("c", "3"), new("d", "4")]);

        Assert.Equal("1", (string?)database.HashFieldGetAndSetExpiry("hash", "a", TimeSpan.FromMinutes(1)));
        Assert.InRange((await expected.HashFieldGetTimeToLiveAsync("hash", ["a"]))[0], 50_000, 60_000);
        Assert.Equal("1", (string?)await database.HashFieldGetAndSetExpiryAsync("hash", "a", persist: true));
        Assert.Equal(-1, (await expected.HashFieldGetTimeToLiveAsync("hash", ["a"]))[0]);
        Assert.Equal("1", (string?)database.HashFieldGetAndSetExpiry("hash", "a"));

        var absolute = DateTime.UtcNow.AddMinutes(5).AddMilliseconds(456);
        Assert.Equal("2", (string?)await database.HashFieldGetAndSetExpiryAsync("hash", "b", absolute));
        Assert.Equal(new DateTimeOffset(absolute).ToUnixTimeMilliseconds(), (await expected.HashFieldGetExpireDateTimeAsync("hash", ["b"]))[0]);
        Assert.True(database.HashFieldGetAndSetExpiry("hash", "missing", TimeSpan.FromMinutes(1)).IsNull);
        Assert.True((await database.HashFieldGetAndSetExpiryAsync("absent", "a", TimeSpan.FromMinutes(1))).IsNull);

        using (var lease = database.HashFieldGetLeaseAndSetExpiry("hash", "c", TimeSpan.FromMilliseconds(70_250)))
        {
            Assert.Equal("3"u8.ToArray(), lease!.Memory.ToArray());
        }

        Assert.InRange((await expected.HashFieldGetTimeToLiveAsync("hash", ["c"]))[0], 60_000, 70_250);

        using (var lease = await database.HashFieldGetLeaseAndSetExpiryAsync("hash", "c", absolute))
        {
            Assert.Equal("3"u8.ToArray(), lease!.Memory.ToArray());
        }

        Assert.Null(await database.HashFieldGetLeaseAndSetExpiryAsync("hash", "missing", TimeSpan.FromMinutes(1)));

        Assert.Equal(["3", RedisValue.Null, "4"],
            database.HashFieldGetAndSetExpiry("hash", ["c", "missing", "d"], persist: true));
        Assert.Equal(new long[] { -1L, -2L, -1L }, await expected.HashFieldGetTimeToLiveAsync("hash", ["c", "missing", "d"]));
        Assert.Equal(["3", "4"], await database.HashFieldGetAndSetExpiryAsync("hash", ["c", "d"], absolute));
        Assert.Equal(["3", "4"], await database.HashFieldGetAndSetExpiryAsync("hash", ["c", "d"], TimeSpan.FromMinutes(2)));
        Assert.Equal([RedisValue.Null], await database.HashFieldGetAndSetExpiryAsync("absent", ["a"], TimeSpan.FromMinutes(1)));
        Assert.Empty(database.HashFieldGetAndSetExpiry("hash", Array.Empty<RedisValue>(), TimeSpan.FromMinutes(1)));

        Assert.Equal("persist", Assert.Throws<ArgumentException>(
            () => database.HashFieldGetAndSetExpiry("hash", "a", TimeSpan.FromMinutes(1), persist: true)).ParamName);
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => database.HashFieldGetAndSetExpiryAsync("hash", (RedisValue[])null!, TimeSpan.FromMinutes(1)));
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task HashFieldSetAndSetExpiryHonorsConditionsAndExpiryOptions(int protocol)
    {
        await using var connection = RespireConnectionMultiplexer.Create(Options(protocol));
        using var control = await ConnectionMultiplexer.ConnectAsync(redis.IsolatedStackExchangeConnectionString);
        var database = connection.GetDatabase();
        var expected = control.GetDatabase();

        Assert.Equal(1, (long)database.HashFieldSetAndSetExpiry("hash", "a", "1", TimeSpan.FromMinutes(1)));
        Assert.InRange((await expected.HashFieldGetTimeToLiveAsync("hash", ["a"]))[0], 50_000, 60_000);
        Assert.Equal(0, (long)await database.HashFieldSetAndSetExpiryAsync("hash", "a", "x", TimeSpan.FromMinutes(1), when: When.NotExists));
        Assert.Equal("1", (string?)await expected.HashGetAsync("hash", "a"));
        Assert.Equal(1, (long)await database.HashFieldSetAndSetExpiryAsync("hash", "a", "2", keepTtl: true, when: When.Exists));
        Assert.Equal("2", (string?)await expected.HashGetAsync("hash", "a"));
        Assert.InRange((await expected.HashFieldGetTimeToLiveAsync("hash", ["a"]))[0], 1, 60_000);
        Assert.Equal(1, (long)database.HashFieldSetAndSetExpiry("hash", "a", "3"));
        Assert.Equal(-1, (await expected.HashFieldGetTimeToLiveAsync("hash", ["a"]))[0]);
        Assert.Equal(0, (long)database.HashFieldSetAndSetExpiry("absent", "a", "1", TimeSpan.FromMinutes(1), when: When.Exists));
        Assert.False(await expected.KeyExistsAsync("absent"));

        var absolute = DateTime.UtcNow.AddMinutes(5).AddMilliseconds(789);
        Assert.Equal(1, (long)await database.HashFieldSetAndSetExpiryAsync("hash", "b", "1", absolute));
        Assert.Equal(new DateTimeOffset(absolute).ToUnixTimeMilliseconds(), (await expected.HashFieldGetExpireDateTimeAsync("hash", ["b"]))[0]);

        HashEntry[] entries = [new("c", "1"), new("d", new byte[] { 0xff, 0 })];
        Assert.Equal(1, (long)database.HashFieldSetAndSetExpiry("hash", entries, TimeSpan.FromMilliseconds(80_500)));
        Assert.Equal(new byte[] { 0xff, 0 }, (byte[]?)await expected.HashGetAsync("hash", "d"));
        Assert.Equal(0, (long)await database.HashFieldSetAndSetExpiryAsync("hash", [new("c", "x"), new("e", "x")], absolute, When.NotExists));
        Assert.Equal(1, (long)await database.HashFieldSetAndSetExpiryAsync("hash", [new("c", "2"), new("d", "2")], absolute, When.Exists));
        Assert.Equal([new DateTimeOffset(absolute).ToUnixTimeMilliseconds(), new DateTimeOffset(absolute).ToUnixTimeMilliseconds()],
            await expected.HashFieldGetExpireDateTimeAsync("hash", ["c", "d"]));
        Assert.Equal(1, (long)await database.HashFieldSetAndSetExpiryAsync("hash", [new("c", "3"), new("d", "3")], keepTtl: true));
        Assert.Equal("3", (string?)await expected.HashGetAsync("hash", "d"));

        Assert.Equal("keepTtl", (await Assert.ThrowsAsync<ArgumentException>(
            () => database.HashFieldSetAndSetExpiryAsync("hash", "a", "1", TimeSpan.FromMinutes(1), keepTtl: true))).ParamName);
        Assert.Throws<ArgumentNullException>(() => database.HashFieldSetAndSetExpiry("hash", (HashEntry[])null!, TimeSpan.FromMinutes(1)));
    }

    [Test]
    public async Task HashFieldExpiryCommandsQueueInBatchesAndTransactions()
    {
        await using var connection = RespireConnectionMultiplexer.Create(Options(3));
        using var control = await ConnectionMultiplexer.ConnectAsync(redis.IsolatedStackExchangeConnectionString);
        var database = connection.GetDatabase();
        var expected = control.GetDatabase();
        await expected.HashSetAsync("hash", [new("a", "1"), new("b", "2")]);

        var batch = database.CreateBatch();
        var expire = batch.HashFieldExpireAsync("hash", ["a", "missing"], TimeSpan.FromMinutes(1));
        var ttl = batch.HashFieldGetTimeToLiveAsync("hash", ["a"]);
        var set = batch.HashFieldSetAndSetExpiryAsync("hash", "c", "3", TimeSpan.FromMinutes(1));
        batch.Execute();
        Assert.Equal([ExpireResult.Success, ExpireResult.NoSuchField], await expire);
        Assert.InRange((await ttl)[0], 50_000, 60_000);
        Assert.Equal(1, (long)await set);

        var transaction = database.CreateTransaction();
        var persisted = transaction.HashFieldPersistAsync("hash", ["a"]);
        var deleted = transaction.HashFieldGetAndDeleteAsync("hash", "b");
        var read = transaction.HashFieldGetAndSetExpiryAsync("hash", ["c"], persist: true);
        Assert.True(await transaction.ExecuteAsync());
        Assert.Equal([PersistResult.Success], await persisted);
        Assert.Equal("2", (string?)await deleted);
        Assert.Equal(["3"], await read);
        Assert.Equal(new long[] { -1L, -2L, -1L }, await expected.HashFieldGetTimeToLiveAsync("hash", ["a", "b", "c"]));
    }
}
