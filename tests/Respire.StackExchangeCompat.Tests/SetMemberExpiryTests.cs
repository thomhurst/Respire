using Respire.StackExchangeCompat;
using StackExchange.Redis;
using TUnit.Core;
using Assert = Xunit.Assert;

// StackExchange.Redis marks the Redis 8.12 set-member expiry API experimental.
#pragma warning disable SER011

namespace Respire.StackExchangeCompat.Tests;

/// <summary>Redis 8.12 adds SADDEX and the set-member expiry commands; earlier servers reject them.</summary>
public sealed class SetMemberExpiryRedis : RedisTestContainer
{
    protected override string ServerImage => "redis:8.12-alpine";
}

[ClassDataSource<SetMemberExpiryRedis>(Shared = SharedType.PerTestSession)]
public class SetMemberExpiryTests(SetMemberExpiryRedis redis)
{
    private RespireOptions Options(int protocol) => RespireOptions.Parse(redis.IsolatedConnectionString) with
    {
        Connections = 1,
        Protocol = protocol == 2 ? RespireProtocol.Resp2 : RespireProtocol.Resp3,
    };

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task SetMemberExpireAndPersistReturnPerMemberResults(int protocol)
    {
        await using var connection = RespireConnectionMultiplexer.Create(Options(protocol));
        using var control = await ConnectionMultiplexer.ConnectAsync(redis.IsolatedStackExchangeConnectionString);
        var database = connection.GetDatabase();
        var expected = control.GetDatabase();
        await expected.SetAddAsync("set", ["a", "b", "c", "d"]);

        Assert.Equal([ExpireResult.Success, ExpireResult.NoSuchField],
            database.SetMemberExpire("set", ["a", "missing"], TimeSpan.FromMinutes(1)));
        Assert.Equal([ExpireResult.ConditionNotMet],
            await database.SetMemberExpireAsync("set", ["a"], TimeSpan.FromMinutes(2), ExpireWhen.HasNoExpiry));
        Assert.Equal([ExpireResult.Success],
            await database.SetMemberExpireAsync("set", ["a"], TimeSpan.FromMilliseconds(90_500), ExpireWhen.HasExpiry));

        var absolute = DateTime.UtcNow.AddMinutes(5).AddMilliseconds(123);
        Assert.Equal([ExpireResult.Success], database.SetMemberExpire("set", ["b"], absolute));
        Assert.Equal([ExpireResult.ConditionNotMet],
            await database.SetMemberExpireAsync("set", ["b"], absolute.AddMinutes(-1), ExpireWhen.GreaterThanCurrentExpiry));
        Assert.Equal([ExpireResult.Due], await database.SetMemberExpireAsync("set", ["d"], TimeSpan.Zero));
        Assert.False(await expected.SetContainsAsync("set", "d"));

        var absoluteMilliseconds = new DateTimeOffset(absolute).ToUnixTimeMilliseconds();
        RedisValue[] queried = ["a", "b", "c", "missing"];
        Assert.Equal(await expected.SetMemberGetExpireDateTimeAsync("set", queried),
            database.SetMemberGetExpireDateTime("set", queried));
        Assert.Equal(absoluteMilliseconds, (await database.SetMemberGetExpireDateTimeAsync("set", ["b"]))[0]);

        var ttls = await database.SetMemberGetTimeToLiveAsync("set", queried);
        Assert.InRange(ttls[0], 80_000, 90_500);
        Assert.InRange(ttls[1], 290_000, 300_123);
        Assert.Equal([-1L, -2L], ttls[2..]);
        Assert.Equal(4, database.SetMemberGetTimeToLive("set", queried).Length);

        RedisValue[] persisted = ["a", "c", "missing"];
        Assert.Equal(await expected.SetMemberPersistAsync("set", ["c"]), [PersistResult.ConditionNotMet]);
        Assert.Equal([PersistResult.Success, PersistResult.ConditionNotMet, PersistResult.NoSuchField],
            database.SetMemberPersist("set", persisted));
        Assert.Equal([PersistResult.Success], await database.SetMemberPersistAsync("set", ["b"]));
        Assert.Equal(new long[] { -1L, -1L }, await database.SetMemberGetTimeToLiveAsync("set", ["a", "b"]));

        RedisValue[] missingKeyMembers = ["a", "b"];
        Assert.Equal(await expected.SetMemberExpireAsync("absent", missingKeyMembers, TimeSpan.FromMinutes(1)),
            await database.SetMemberExpireAsync("absent", missingKeyMembers, TimeSpan.FromMinutes(1)));
        Assert.Equal(await expected.SetMemberExpireAsync("absent", missingKeyMembers, absolute),
            database.SetMemberExpire("absent", missingKeyMembers, absolute));
        Assert.Equal(await expected.SetMemberPersistAsync("absent", missingKeyMembers),
            await database.SetMemberPersistAsync("absent", missingKeyMembers));
        Assert.Equal(await expected.SetMemberGetTimeToLiveAsync("absent", missingKeyMembers),
            await database.SetMemberGetTimeToLiveAsync("absent", missingKeyMembers));
        Assert.Equal(await expected.SetMemberGetExpireDateTimeAsync("absent", missingKeyMembers),
            await database.SetMemberGetExpireDateTimeAsync("absent", missingKeyMembers));
        Assert.False(await expected.KeyExistsAsync("absent"));

        await Assert.ThrowsAsync<ArgumentNullException>(() => database.SetMemberExpireAsync("set", null!, TimeSpan.FromMinutes(1)));
        await Assert.ThrowsAsync<ArgumentException>(() => database.SetMemberExpireAsync(
            "set", ["a"], new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Unspecified)));
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task SetAddWithExpiryMatchesStackExchangeRedis(int protocol)
    {
        await using var connection = RespireConnectionMultiplexer.Create(Options(protocol));
        using var control = await ConnectionMultiplexer.ConnectAsync(redis.IsolatedStackExchangeConnectionString);
        var database = connection.GetDatabase();
        var expected = control.GetDatabase();

        Assert.True(database.SetAdd("set", "a", TimeSpan.FromMinutes(1)));
        Assert.True(await expected.SetAddAsync("control", "a", TimeSpan.FromMinutes(1)));
        Assert.InRange((await expected.SetMemberGetTimeToLiveAsync("set", ["a"]))[0], 50_000, 60_000);

        Assert.True(await database.SetAddAsync("set", ["b", "c"], TimeSpan.FromMilliseconds(90_500)));
        Assert.InRange((await expected.SetMemberGetTimeToLiveAsync("set", ["b"]))[0], 80_000, 90_500);

        var absolute = DateTime.UtcNow.AddMinutes(5).AddMilliseconds(123);
        Assert.True(await database.SetAddAsync("set", "d", absolute));
        Assert.Equal(new DateTimeOffset(absolute).ToUnixTimeMilliseconds(),
            (await expected.SetMemberGetExpireDateTimeAsync("set", ["d"]))[0]);

        var wholeSeconds = new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.True(database.SetAdd("set", "e", wholeSeconds));
        Assert.Equal(new DateTimeOffset(wholeSeconds).ToUnixTimeMilliseconds(),
            (await expected.SetMemberGetExpireDateTimeAsync("set", ["e"]))[0]);

        // KEEPTTL keeps the existing expiry; a new member gets none.
        await database.SetAddAsync("set", ["a", "f"], Expiration.KeepTtl);
        var kept = await expected.SetMemberGetTimeToLiveAsync("set", ["a", "f"]);
        Assert.InRange(kept[0], 1, 60_000);
        Assert.Equal(-1L, kept[1]);

        // The bare form discards an existing member expiry.
        Assert.Equal(await expected.SetAddAsync("control", "a", Expiration.Default), database.SetAdd("set", "a", Expiration.Default));
        Assert.Equal(-1L, (await expected.SetMemberGetTimeToLiveAsync("set", ["a"]))[0]);

        Assert.False(await database.SetAddAsync("set", "a", TimeSpan.FromMinutes(1), When.NotExists));
        Assert.Equal(-1L, (await expected.SetMemberGetTimeToLiveAsync("set", ["a"]))[0]);
        Assert.False(database.SetAdd("set", ["a", "new"], TimeSpan.FromMinutes(1), When.Exists));
        Assert.False(await expected.SetContainsAsync("set", "new"));
        Assert.True(database.SetAdd("set", ["a", "b"], TimeSpan.FromMinutes(2), When.Exists));
        Assert.True(await database.SetAddAsync("set", "new", Expiration.Default, When.NotExists));
        Assert.Equal(
            await expected.SetAddAsync("control", ["x", "y"], TimeSpan.FromMinutes(1), When.Exists),
            await database.SetAddAsync("set", ["x", "y"], TimeSpan.FromMinutes(1), When.Exists));

        Assert.True(await database.SetAddAsync("fresh", ["a"], TimeSpan.FromMinutes(1)));
        Assert.True(await expected.KeyExistsAsync("fresh"));

        Assert.Throws<ArgumentException>(() => database.SetAdd("set", "a", Expiration.Persist));
        await Assert.ThrowsAsync<ArgumentException>(() => database.SetAddAsync(
            "set", "a", new Expiration(TimeSpan.FromMinutes(1), ExpirationFlags.ExpireIfNotExists)));
        Assert.Throws<ArgumentNullException>(() => database.SetAdd("set", (RedisValue[])null!, TimeSpan.FromMinutes(1)));
    }

    [Test]
    public async Task SetMemberExpiryCommandsQueueInBatchesAndTransactions()
    {
        await using var connection = RespireConnectionMultiplexer.Create(Options(3));
        using var control = await ConnectionMultiplexer.ConnectAsync(redis.IsolatedStackExchangeConnectionString);
        var database = connection.GetDatabase();
        var expected = control.GetDatabase();
        await expected.SetAddAsync("set", ["a", "b"]);

        var batch = database.CreateBatch();
        var expire = batch.SetMemberExpireAsync("set", ["a", "missing"], TimeSpan.FromMinutes(1));
        var ttl = batch.SetMemberGetTimeToLiveAsync("set", ["a"]);
        var added = batch.SetAddAsync("set", "c", TimeSpan.FromMinutes(1));
        batch.Execute();
        Assert.Equal([ExpireResult.Success, ExpireResult.NoSuchField], await expire);
        Assert.InRange((await ttl)[0], 50_000, 60_000);
        Assert.True(await added);

        var transaction = database.CreateTransaction();
        var persisted = transaction.SetMemberPersistAsync("set", ["a"]);
        var absolute = transaction.SetMemberExpireAsync("set", ["b"], DateTime.UtcNow.AddMinutes(5));
        var times = transaction.SetMemberGetExpireDateTimeAsync("set", ["a", "missing"]);
        Assert.True(await transaction.ExecuteAsync());
        Assert.Equal([PersistResult.Success], await persisted);
        Assert.Equal([ExpireResult.Success], await absolute);
        Assert.Equal(new long[] { -1L, -2L }, await times);
        Assert.InRange((await expected.SetMemberGetTimeToLiveAsync("set", ["b"]))[0], 290_000, 300_000);
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task SetMemberExpiryCommandsApplyTheKeyPrefix(int protocol)
    {
        await using var connection = RespireConnectionMultiplexer.Create(Options(protocol) with { KeyPrefix = "tenant:" });
        using var control = await ConnectionMultiplexer.ConnectAsync(redis.IsolatedStackExchangeConnectionString);
        var database = connection.GetDatabase();
        var expected = control.GetDatabase();

        Assert.True(await database.SetAddAsync("set", ["a", "b"], TimeSpan.FromMinutes(1)));
        Assert.True(database.SetAdd("set", "c", Expiration.KeepTtl));
        Assert.True(await expected.SetContainsAsync("tenant:set", "a"));
        Assert.False(await expected.KeyExistsAsync("set"));

        Assert.Equal([ExpireResult.Success], database.SetMemberExpire("set", ["c"], TimeSpan.FromMinutes(2)));
        Assert.Equal([ExpireResult.Success],
            await database.SetMemberExpireAsync("set", ["b"], DateTime.UtcNow.AddMinutes(5)));
        Assert.Equal([PersistResult.Success], await database.SetMemberPersistAsync("set", ["a"]));
        Assert.Equal(await expected.SetMemberGetTimeToLiveAsync("tenant:set", ["a"]),
            await database.SetMemberGetTimeToLiveAsync("set", ["a"]));
        Assert.Equal(await expected.SetMemberGetExpireDateTimeAsync("tenant:set", ["b", "c"]),
            database.SetMemberGetExpireDateTime("set", ["b", "c"]));
    }
}
