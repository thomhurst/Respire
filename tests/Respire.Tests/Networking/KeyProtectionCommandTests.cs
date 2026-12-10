using System.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class KeyProtectionCommandTests
{
    [Test]
    public async Task ProtectionCommands_WriteBlessSubcommandsInImmediateBatchAndTransaction()
    {
        var flags = "*1\r\n$8\r\nNO-EVICT\r\n"u8.ToArray();
        var none = "*0\r\n"u8.ToArray();
        await using var server = new FakeRespServer(
            ":1\r\n"u8.ToArray(), ":0\r\n"u8.ToArray(), flags, none,
            ":1\r\n"u8.ToArray(), "*1\r\n$8\r\nno-evict\r\n"u8.ToArray(), ":0\r\n"u8.ToArray(),
            "+OK\r\n"u8.ToArray(), "+QUEUED\r\n"u8.ToArray(), "+QUEUED\r\n"u8.ToArray(), "+QUEUED\r\n"u8.ToArray(),
            "*3\r\n:1\r\n*1\r\n$8\r\nNO-EVICT\r\n:1\r\n"u8.ToArray());
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var keys = (IRespireKeyProtectionCommands)client.Keys;

        await Assert.That(await keys.ProtectAsync("session")).IsTrue();
        await Assert.That(await keys.UnprotectAsync("session", RespireKeyProtection.NoEvict)).IsFalse();
        await Assert.That(await keys.GetProtectionAsync("session")).IsEqualTo(RespireKeyProtection.NoEvict);
        await Assert.That(await keys.GetProtectionAsync("plain")).IsEqualTo(RespireKeyProtection.None);

        using var batch = client.CreateBatch();
        var queue = (IRespireBatchKeyProtectionCommands)batch.Keys;
        var batchProtect = queue.Protect("a");
        var batchGet = queue.GetProtection("a");
        var batchUnprotect = queue.Unprotect("a");
        await batch.ExecuteAsync();

        await Assert.That(batchProtect.Result).IsTrue();
        await Assert.That(batchGet.Result).IsEqualTo(RespireKeyProtection.NoEvict);
        await Assert.That(batchUnprotect.Result).IsFalse();

        await using (var transaction = client.CreateTransaction())
        {
            var transactionQueue = (IRespireBatchKeyProtectionCommands)transaction.Keys;
            var transactionProtect = transactionQueue.Protect("b");
            var transactionGet = transactionQueue.GetProtection("b");
            var transactionUnprotect = transactionQueue.Unprotect("b");
            await transaction.CommitAsync();

            await Assert.That(transactionProtect.Result).IsTrue();
            await Assert.That(transactionGet.Result).IsEqualTo(RespireKeyProtection.NoEvict);
            await Assert.That(transactionUnprotect.Result).IsTrue();
        }

        await AssertCommands(server.ReceivedCommands,
            "BLESS SET session NO-EVICT",
            "BLESS CLEAR session NO-EVICT",
            "BLESS GET session",
            "BLESS GET plain",
            "BLESS SET a NO-EVICT",
            "BLESS GET a",
            "BLESS CLEAR a NO-EVICT",
            "MULTI",
            "BLESS SET b NO-EVICT",
            "BLESS GET b",
            "BLESS CLEAR b NO-EVICT",
            "EXEC");
    }

    [Test]
    public async Task ProtectionCommands_RejectInvalidFlagsBeforeSending()
    {
        await using var server = new FakeRespServer();
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var keys = (IRespireKeyProtectionCommands)client.Keys;
        using var batch = client.CreateBatch();
        var queue = (IRespireBatchKeyProtectionCommands)batch.Keys;

        foreach (var invalid in new[] { RespireKeyProtection.None, (RespireKeyProtection)2, (RespireKeyProtection)3 })
        {
            await Assert.That(async () => await keys.ProtectAsync("key", invalid)).Throws<ArgumentOutOfRangeException>();
            await Assert.That(async () => await keys.UnprotectAsync("key", invalid)).Throws<ArgumentOutOfRangeException>();
            await Assert.That(() => queue.Protect("key", invalid)).Throws<ArgumentOutOfRangeException>();
            await Assert.That(() => queue.Unprotect("key", invalid)).Throws<ArgumentOutOfRangeException>();
            await Assert.That(async () =>
            {
                await foreach (var _ in keys.ScanProtectedAsync(invalid))
                {
                }
            }).Throws<ArgumentOutOfRangeException>();
        }

        await Assert.That(async () =>
        {
            await foreach (var _ in keys.ScanProtectedAsync(countHint: 0))
            {
            }
        }).Throws<ArgumentOutOfRangeException>();

        await Assert.That(server.ReceivedCommands).IsEmpty();
    }

    [Test]
    public async Task GetProtection_RejectsMalformedReplies()
    {
        await using var server = new FakeRespServer(":1\r\n"u8.ToArray(), "*1\r\n:1\r\n"u8.ToArray());
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var keys = (IRespireKeyProtectionCommands)client.Keys;

        await Assert.That(async () => await keys.GetProtectionAsync("key")).Throws<RespireProtocolException>();
        await Assert.That(async () => await keys.GetProtectionAsync("key")).Throws<RespireProtocolException>();
    }

    [Test]
    public async Task ScanProtected_FollowsTheCursorAndRemovesTheKeyPrefix()
    {
        await using var server = new FakeRespServer(
            "*2\r\n$2\r\n17\r\n*2\r\n$7\r\napp:one\r\n$9\r\nother:two\r\n"u8.ToArray(),
            "*2\r\n$1\r\n0\r\n*1\r\n$9\r\napp:three\r\n"u8.ToArray(),
            "*2\r\n$1\r\n0\r\n*1\r\n$4\r\nfour\r\n"u8.ToArray());
        await using var root = await FakeRespServer.ConnectClientAsync(server.Port);
        var prefixed = (IRespireKeyProtectionCommands)root.WithKeyPrefix("app:").Keys;
        var keys = new List<string>();

        await foreach (var key in prefixed.ScanProtectedAsync(countHint: 50))
        {
            keys.Add(key);
        }

        await Assert.That(keys).IsEquivalentTo(["one", "three"], TUnit.Assertions.Enums.CollectionOrdering.Matching);

        keys.Clear();

        await foreach (var key in ((IRespireKeyProtectionCommands)root.Keys).ScanProtectedAsync())
        {
            keys.Add(key);
        }

        await Assert.That(keys).IsEquivalentTo(["four"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await AssertCommands(server.ReceivedCommands,
            "BLESS SCAN 0 NO-EVICT COUNT 50",
            "BLESS SCAN 17 NO-EVICT COUNT 50",
            "BLESS SCAN 0 NO-EVICT");
    }

    [Test]
    public async Task ScanProtected_InClusterWalksEachPrimaryCursorOnThatPrimary()
    {
        await using var firstNode = new FakeRespServer(
            "*2\r\n$1\r\n5\r\n*1\r\n$1\r\na\r\n"u8.ToArray(),
            "*2\r\n$1\r\n0\r\n*1\r\n$1\r\nb\r\n"u8.ToArray());
        await using var secondNode = new FakeRespServer(
            "*2\r\n$1\r\n0\r\n*1\r\n$1\r\nc\r\n"u8.ToArray());
        var topology = Encoding.ASCII.GetBytes(
            $"*2\r\n" +
            $"*3\r\n:0\r\n:8191\r\n*2\r\n$9\r\n127.0.0.1\r\n:{firstNode.Port}\r\n" +
            $"*3\r\n:8192\r\n:16383\r\n*2\r\n$9\r\n127.0.0.1\r\n:{secondNode.Port}\r\n");
        await using var seed = new FakeRespServer(topology);
#pragma warning disable RESP010 // Test-owned client isolates the scripted Cluster topology for this scenario.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = true,
            Endpoints = { new RespireEndpoint("127.0.0.1", seed.Port) },
            RetainClusterSeedTransports = true, // The nodes answer data commands only; the seed answers CLUSTER SLOTS.
        });
#pragma warning restore RESP010
        var keys = new List<string>();

        await foreach (var key in ((IRespireKeyProtectionCommands)client.Keys).ScanProtectedAsync(countHint: 10))
        {
            keys.Add(key);
        }

        await Assert.That(keys).IsEquivalentTo(["a", "b", "c"], TUnit.Assertions.Enums.CollectionOrdering.Any);
        await AssertCommands(firstNode.ReceivedCommands,
            "BLESS SCAN 0 NO-EVICT COUNT 10",
            "BLESS SCAN 5 NO-EVICT COUNT 10");
        await AssertCommands(secondNode.ReceivedCommands, "BLESS SCAN 0 NO-EVICT COUNT 10");
    }

    private static async Task AssertCommands(IReadOnlyList<string> actual, params string[] expected)
    {
        await Assert.That(actual.Count).IsEqualTo(expected.Length);

        for (var i = 0; i < expected.Length; i++)
        {
            await Assert.That(actual[i]).IsEqualTo(expected[i]);
        }
    }
}
