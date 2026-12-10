using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class ScriptCacheCommandTests
{
    [Test]
    public async Task ImmediateCacheCommandsPreserveDigestOrderAndFlushModes()
    {
        await using var server = new FakeRespServer(
            "*3\r\n:1\r\n:0\r\n:1\r\n"u8.ToArray(),
            FakeRespServer.OkReply, FakeRespServer.OkReply, FakeRespServer.OkReply);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var flags = await client.WithKeyPrefix("tenant:").Scripts.ExistsAsync("first", "missing", "first");
        await client.Scripts.FlushAsync();
        await client.Scripts.FlushAsync(RespireScriptFlushMode.Sync);
        await client.Scripts.FlushAsync(RespireScriptFlushMode.Async);
        await Assert.That(flags).IsEquivalentTo([true, false, true]);
        await Assert.That(server.ReceivedCommands).IsEquivalentTo([
            "SCRIPT EXISTS first missing first", "SCRIPT FLUSH", "SCRIPT FLUSH SYNC", "SCRIPT FLUSH ASYNC"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeferredCommandsUseReadOnlyEvalAndNodeLocalCache(bool transaction)
    {
        var script = RespireScript.Create("return KEYS[1]", readOnly: true);
        var shaReply = System.Text.Encoding.UTF8.GetBytes($"$40\r\n{script.Sha1}\r\n");
        byte[][] replies = [shaReply, "*1\r\n:1\r\n"u8.ToArray(), FakeRespServer.OkReply, "$10\r\ntenant:key\r\n"u8.ToArray()];

        if (transaction)
        {
            replies = [FakeRespServer.OkReply, "+QUEUED\r\n"u8.ToArray(), "+QUEUED\r\n"u8.ToArray(),
                "+QUEUED\r\n"u8.ToArray(), "+QUEUED\r\n"u8.ToArray(), [.. "*4\r\n"u8, .. replies.SelectMany(x => x)]];
        }

        await using var server = new FakeRespServer(replies);
        await using var owner = await FakeRespServer.ConnectClientAsync(server.Port);
        var client = owner.WithKeyPrefix("tenant:");
        using var batch = client.CreateBatch();
        await using var tx = client.CreateTransaction();
        var scripts = transaction ? tx.Scripts : batch.Scripts;
        var load = scripts.Load(script);
        var exists = scripts.Exists(script.Sha1);
        var flush = scripts.Flush(RespireScriptFlushMode.Sync);
        var evaluation = scripts.Evaluate(script, ["key"]);

        if (transaction)
        {
            await tx.CommitAsync();
        }
        else
        {
            await batch.ExecuteAsync();
        }

        await Assert.That(load.Result).IsEqualTo(script.Sha1);
        await Assert.That(exists.Result).IsEquivalentTo([true]);
        await Assert.That(flush.Result).IsTrue();
        using var result = evaluation.Result;
        await Assert.That(result.AsString()).IsEqualTo("tenant:key");
        var commands = server.ReceivedCommands.Where(x => x != "MULTI" && x != "EXEC").ToArray();
        await Assert.That(commands).IsEquivalentTo([
            "SCRIPT LOAD return KEYS[1]", $"SCRIPT EXISTS {script.Sha1}", "SCRIPT FLUSH SYNC",
            "EVAL_RO return KEYS[1] 1 tenant:key"]);
    }

    [Test]
    public async Task BatchesSendScriptSourceByDefault()
    {
        var script = RespireScript.Create("return ARGV[1]");
        await using var server = new FakeRespServer("$1\r\na\r\n"u8.ToArray(), "$1\r\nb\r\n"u8.ToArray());
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        for (var round = 0; round < 2; round++)
        {
            using var batch = client.CreateBatch();
            var pending = batch.Scripts.Evaluate(script, args: [round == 0 ? "a" : "b"]);
            await batch.ExecuteAsync();
            pending.Result.Dispose();
        }

        await Assert.That(server.ReceivedCommands).IsEquivalentTo(
            new[] { "EVAL return ARGV[1] 0 a", "EVAL return ARGV[1] 0 b" },
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task BatchesSendScriptSourceOncePerConnectionThenDigest()
    {
        var script = RespireScript.Create("return ARGV[1]");
        await using var server = new FakeRespServer(
            "$1\r\na\r\n"u8.ToArray(), "$1\r\nb\r\n"u8.ToArray(), "$1\r\nc\r\n"u8.ToArray());
        await using var client = await ConnectDigestClientAsync(server.Port);

        using var first = client.CreateBatch();
        var a = first.Scripts.Evaluate(script, args: ["a"]);
        var b = first.Scripts.Evaluate(script, args: ["b"]);
        await first.ExecuteAsync();

        using var second = client.CreateBatch();
        var c = second.Scripts.Evaluate(script, args: ["c"]);
        await second.ExecuteAsync();

        using (var result = a.Result)
        {
            await Assert.That(result.AsString()).IsEqualTo("a");
        }

        using (var result = b.Result)
        {
            await Assert.That(result.AsString()).IsEqualTo("b");
        }

        using (var result = c.Result)
        {
            await Assert.That(result.AsString()).IsEqualTo("c");
        }

        await Assert.That(server.ReceivedCommands).IsEquivalentTo(
            new[] { "EVAL return ARGV[1] 0 a", $"EVALSHA {script.Sha1} 0 b", $"EVALSHA {script.Sha1} 0 c" },
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task BatchDigestResendsSourceAfterNoScript()
    {
        var script = RespireScript.Create("return KEYS[1]", readOnly: true);
        await using var server = new FakeRespServer(
            "$1\r\nk\r\n"u8.ToArray(),
            "-NOSCRIPT No matching script. Please use EVAL.\r\n"u8.ToArray(),
            "$5\r\nvalue\r\n"u8.ToArray(),
            "$1\r\nk\r\n"u8.ToArray());
        await using var client = await ConnectDigestClientAsync(server.Port);

        using var warm = client.CreateBatch();
        var warmed = warm.Scripts.Evaluate(script, ["k"]);
        await warm.ExecuteAsync();
        warmed.Result.Dispose();

        using var batch = client.CreateBatch();
        var evaluation = batch.Scripts.Evaluate(script, ["k"]);
        var get = batch.Strings.GetString("other");
        var result = await batch.TryExecuteAsync();

        await Assert.That(result.Failures).IsEmpty();

        using (var value = evaluation.Result)
        {
            await Assert.That(value.AsString()).IsEqualTo("k");
        }

        await Assert.That(get.Result).IsEqualTo("value");
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(
            new[] { "EVAL_RO return KEYS[1] 1 k", $"EVALSHA_RO {script.Sha1} 1 k", "GET other", "EVAL_RO return KEYS[1] 1 k" },
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task TransactionsKeepScriptSourceAfterBatchDigest()
    {
        var script = RespireScript.Create("return 1");
        await using var server = new FakeRespServer(
            ":1\r\n"u8.ToArray(), FakeRespServer.OkReply, "+QUEUED\r\n"u8.ToArray(), "*1\r\n:1\r\n"u8.ToArray());
        await using var client = await ConnectDigestClientAsync(server.Port);

        using var batch = client.CreateBatch();
        var warmed = batch.Scripts.Evaluate(script);
        await batch.ExecuteAsync();
        warmed.Result.Dispose();

        await using var transaction = client.CreateTransaction();
        var evaluation = transaction.Scripts.Evaluate(script);
        await transaction.CommitAsync();
        evaluation.Result.Dispose();

        await Assert.That(server.ReceivedCommands).IsEquivalentTo(
            new[] { "EVAL return 1 0", "MULTI", "EVAL return 1 0", "EXEC" },
            CollectionOrdering.Matching);
    }

    [Test]
    public async Task ReadOnlyCancellationDoesNotRetryOrAbandonFollowingReply()
    {
        await using var server = new FakeRespServer(":1\r\n"u8.ToArray(), FakeRespServer.PongReply)
        {
            MinimumCommandsBeforeReply = 2,
        };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        using var cancellation = new CancellationTokenSource();
        var pending = client.Scripts.ExecuteIntegerAsync(RespireScript.Create("return 1", readOnly: true),
            cancellationToken: cancellation.Token).AsTask();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (server.CommandsSeen == 0)
        {
            await Task.Delay(10, deadline.Token);
        }

        cancellation.Cancel();
        await Assert.That(async () => await pending).Throws<OperationCanceledException>();
        using var pong = await client.ExecuteAsync("PING");
        await Assert.That(pong.AsString()).IsEqualTo("PONG");
        await Assert.That(server.CommandsSeen).IsEqualTo(2);
    }

    [Test]
    public async Task InvalidInputsAreRejectedBeforeSending()
    {
        // An unconnected client verifies script argument validation without sending commands.
#pragma warning disable RESP010
        await using var client = RespireClient.Create(new RespireOptions { Protocol = RespireProtocol.Resp2, Endpoints = { new RespireEndpoint("localhost") } });
#pragma warning restore RESP010
        await Assert.That(async () => await client.Scripts.ExistsAsync()).ThrowsExactly<ArgumentException>();
        await Assert.That(async () => await client.Scripts.FlushAsync((RespireScriptFlushMode)99)).ThrowsExactly<ArgumentOutOfRangeException>();
        using var batch = client.CreateBatch();
        await Assert.That(() => batch.Scripts.Exists()).ThrowsExactly<ArgumentException>();
        await Assert.That(() => batch.Scripts.Flush((RespireScriptFlushMode)99)).ThrowsExactly<ArgumentOutOfRangeException>();
    }

    private static ValueTask<RespireClient> ConnectDigestClientAsync(int port)
        => RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", port) },
            Connections = 1,
            BatchScriptDigests = true,
        });
}
