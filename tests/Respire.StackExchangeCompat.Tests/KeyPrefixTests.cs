using Respire.StackExchangeCompat;
using Respire.Tests.Networking;
using StackExchange.Redis;
using TUnit.Core;
using Assert = Xunit.Assert;

namespace Respire.StackExchangeCompat.Tests;

[ClassDataSource<RedisTestContainer>(Shared = SharedType.PerTestSession)]
public class KeyPrefixTests(RedisTestContainer redis)
{
    private RespireOptions Options(int protocol) => RespireOptions.Parse(redis.IsolatedConnectionString) with
    {
        Connections = 1,
        Protocol = protocol == 2 ? RespireProtocol.Resp2 : RespireProtocol.Resp3,
        KeyPrefix = "tenant:",
    };

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task DirectCommandsOfEveryDataTypeApplyTheKeyPrefix(int protocol)
    {
        await using var connection = RespireConnectionMultiplexer.Create(Options(protocol));
        using var control = await ConnectionMultiplexer.ConnectAsync(redis.IsolatedStackExchangeConnectionString);
        var database = connection.GetDatabase();
        var expected = control.GetDatabase();

        Assert.Equal(5, await database.StringIncrementAsync("counter", 5));
        Assert.Equal(-2, await database.StringDecrementAsync("other-counter", 2));
        Assert.Equal(new RedisValue[] { "5", "-2" }, await database.StringGetAsync(["counter", "other-counter"]));
        Assert.True(await database.HashSetAsync("hash", "field", "value"));
        Assert.Equal("value", (string?)database.HashGet("hash", "field"));
        Assert.Equal(2, await database.ListRightPushAsync("list", ["a", "b"]));
        Assert.Equal("b", (string?)await database.ListRightPopLeftPushAsync("list", "moved"));
        Assert.Equal(new RedisValue[] { "b" }, await database.ListRangeAsync("moved"));
        Assert.True(await database.SetAddAsync("set", "x"));
        Assert.Equal(new RedisValue[] { "x" }, await database.SetMembersAsync("set"));
        Assert.True(await database.SortedSetAddAsync("sorted", "member", 1.5));
        Assert.Equal(new RedisValue[] { "member" }, await database.SortedSetRangeByRankAsync("sorted"));
        Assert.True(await database.KeyExpireAsync("counter", TimeSpan.FromMinutes(5)));
        Assert.True(await database.KeyTimeToLiveAsync("counter") > TimeSpan.Zero);
        Assert.True(await database.LockTakeAsync("lock", "owner", TimeSpan.FromMinutes(1)));
        Assert.Equal(1, (long)await database.ScriptEvaluateAsync("return redis.call('EXISTS', KEYS[1])", ["hash"]));
        _ = await database.StringIncrementAsync("fire-and-forget", 1, CommandFlags.FireAndForget);
        Assert.Equal("1", (string?)await database.StringGetAsync("fire-and-forget"));
        Assert.Equal(9, await database.KeyExistsAsync(
            ["counter", "other-counter", "hash", "list", "moved", "set", "sorted", "lock", "fire-and-forget"]));

        Assert.Equal("5", (string?)await expected.StringGetAsync("tenant:counter"));
        Assert.True(await expected.KeyTimeToLiveAsync("tenant:counter") > TimeSpan.Zero);
        Assert.Equal("-2", (string?)await expected.StringGetAsync("tenant:other-counter"));
        Assert.Equal("value", (string?)await expected.HashGetAsync("tenant:hash", "field"));
        Assert.Equal("a", (string?)await expected.ListGetByIndexAsync("tenant:list", 0));
        Assert.Equal("b", (string?)await expected.ListGetByIndexAsync("tenant:moved", 0));
        Assert.True(await expected.SetContainsAsync("tenant:set", "x"));
        Assert.Equal(1.5, await expected.SortedSetScoreAsync("tenant:sorted", "member"));
        Assert.Equal("owner", (string?)await expected.StringGetAsync("tenant:lock"));
        Assert.Equal("1", (string?)await expected.StringGetAsync("tenant:fire-and-forget"));
        Assert.Equal(0, await expected.KeyExistsAsync(
            ["counter", "other-counter", "hash", "list", "moved", "set", "sorted", "lock", "fire-and-forget"]));
        Assert.Equal(9, await database.KeyDeleteAsync(
            ["counter", "other-counter", "hash", "list", "moved", "set", "sorted", "lock", "fire-and-forget"]));
        Assert.Equal(0, await expected.KeyExistsAsync(
            ["tenant:counter", "tenant:hash", "tenant:list", "tenant:set", "tenant:sorted", "tenant:fire-and-forget"]));
    }
}
