using FluentAssertions;
using Testcontainers.Redis;
using TUnit.Core;

namespace Respire.IntegrationTests;

[Category(TestCategories.ProtocolIndependent)]
public class ScriptCacheIntegrationTests
{
    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task ReadOnlyScriptsAndCacheCommandsRoundTrip(int protocol)
    {
        // SCRIPT FLUSH is server-wide, so these tests must not use the shared Redis fixture.
        await using var server = await ContainerStartRetry.StartRedisAsync(() => new RedisBuilder("redis:7.4.11-alpine").Build(), 6379);
        await using var owner = await RespireClient.ConnectAsync(
            $"redis://{server.Hostname}:{server.GetMappedPublicPort(6379)}?protocol={protocol}");
        var client = owner.WithKeyPrefix("tenant:");
        await client.SetAsync("key", "value");
        var script = RespireScript.Create("return redis.call('GET', KEYS[1])", readOnly: true);
        (await client.Scripts.ExistsAsync(script.Sha1)).Should().Equal(false);
        (await client.Scripts.ExecuteStringAsync(script, ["key"])).Should().Be("value");
        (await client.Scripts.ExistsAsync(script.Sha1)).Should().Equal(true);

        foreach (var mode in new[] { RespireScriptFlushMode.Default, RespireScriptFlushMode.Sync, RespireScriptFlushMode.Async })
        {
            await client.Scripts.FlushAsync(mode);
            (await client.Scripts.ExistsAsync(script.Sha1)).Should().Equal(false);
            (await client.Scripts.LoadAsync(script)).Should().Be(script.Sha1);
        }

        var writes = RespireScript.Create("return redis.call('SET', KEYS[1], 'changed')", readOnly: true);
        Func<Task> execute = async () =>
        {
            using var result = await client.Scripts.ExecuteAsync(writes, ["key"]);
        };
        await execute.Should().ThrowAsync<RespireServerException>();
        (await client.GetStringAsync("key")).Should().Be("value");

        using (var batch = client.CreateBatch())
        {
            var flush = batch.Scripts.Flush();
            var read = batch.Scripts.Evaluate(script, ["key"]);
            await batch.ExecuteAsync();
            flush.Result.Should().BeTrue();
            using var result = read.Result;
            result.AsString().Should().Be("value");
        }

        await using var transaction = client.CreateTransaction();
        var cleared = transaction.Scripts.Flush();
        var absent = transaction.Scripts.Exists(script.Sha1);
        var readOnly = transaction.Scripts.Evaluate(script, ["key"]);
        var loaded = transaction.Scripts.Load(script);
        var present = transaction.Scripts.Exists(script.Sha1);
        await transaction.CommitAsync();
        cleared.Result.Should().BeTrue();
        absent.Result.Should().Equal(false);
        using var final = readOnly.Result;
        final.AsString().Should().Be("value");
        loaded.Result.Should().Be(script.Sha1);
        present.Result.Should().Equal(true);
    }

    [Test]
    public async Task BatchDigestReloadsScriptAfterFlush()
    {
        // SCRIPT FLUSH is server-wide, so this test must not use the shared Redis fixture.
        await using var server = await ContainerStartRetry.StartRedisAsync(() => new RedisBuilder("redis:7.4.11-alpine").Build(), 6379);
        await using var client = await RespireClient.ConnectAsync(
            RespireOptions.Parse($"redis://{server.Hostname}:{server.GetMappedPublicPort(6379)}?connections=1") with
            {
                BatchScriptDigests = true,
            });
        var script = RespireScript.Create("return redis.call('INCR', KEYS[1])");

        for (var round = 1; round <= 3; round++)
        {
            if (round == 3)
            {
                await client.Scripts.FlushAsync();
            }

            using var batch = client.CreateBatch();
            var first = batch.Scripts.Evaluate(script, ["counter"]);
            var second = batch.Scripts.Evaluate(script, ["counter"]);
            var read = batch.Strings.GetString("counter");
            await batch.ExecuteAsync();

            using (var result = first.Result)
            {
                result.AsInteger().Should().Be((round * 2) - 1);
            }

            using (var result = second.Result)
            {
                result.AsInteger().Should().Be(round * 2);
            }

            // After the flush both digests miss, GET runs, then the scripts rerun from source in queue order.
            var expectedRead = round == 3 ? 4 : round * 2;
            read.Result.Should().Be(expectedRead.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        (await client.Scripts.ExistsAsync(script.Sha1)).Should().Equal(true);
    }
}
