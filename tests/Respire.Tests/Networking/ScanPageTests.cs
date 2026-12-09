using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class ScanPageTests
{
    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task KeyPagesResumeFromOpaqueCursorsAndStripThePrefix(int execution)
    {
        var first = "*2\r\n$9\r\nnode-a:17\r\n*2\r\n$8\r\ntenant:a\r\n$7\r\nother:b\r\n"u8.ToArray();
        var last = "*2\r\n$1\r\n0\r\n*1\r\n$8\r\ntenant:c\r\n"u8.ToArray();
        byte[][] replies = execution == 2
            ? [FakeRespServer.OkReply, "+QUEUED\r\n"u8.ToArray(), "+QUEUED\r\n"u8.ToArray(), [.. "*2\r\n"u8, .. first, .. last]]
            : [first, last];
        await using var server = new FakeRespServer(replies);
        await using var owner = await FakeRespServer.ConnectClientAsync(server.Port);
        var client = owner.WithKeyPrefix("tenant:");
        RespireKeyScanPage page, next;

        if (execution == 0)
        {
            page = await client.Keys.ScanPageAsync();
            next = await client.Keys.ScanPageAsync(page.Cursor, "c*", RespireKeyType.String, 5);
        }
        else
        {
            using var batch = client.CreateBatch();
            await using var tx = client.CreateTransaction();
            IRespireCommandQueue queue = execution == 2 ? tx : batch;
            var pendingFirst = queue.Keys.ScanPage();
            var pendingNext = queue.Keys.ScanPage("node-a:17", "c*", RespireKeyType.String, 5);

            if (execution == 2)
            {
                await tx.CommitAsync();
            }
            else
            {
                await batch.ExecuteAsync();
            }

            page = pendingFirst.Result;
            next = pendingNext.Result;
        }

        await Assert.That(page.Cursor).IsEqualTo("node-a:17");
        await Assert.That(page.IsComplete).IsFalse();
        await Assert.That(page.Keys).IsEquivalentTo(new[] { "a" });
        await Assert.That(next.IsComplete).IsTrue();
        await Assert.That(next.Keys).IsEquivalentTo(new[] { "c" });
        await Assert.That(server.ReceivedCommands.Where(command => command.StartsWith("SCAN", StringComparison.Ordinal)).ToArray())
            .IsEquivalentTo(new[] { "SCAN 0 MATCH tenant:*", "SCAN node-a:17 MATCH tenant:c* COUNT 5 TYPE string" });
    }

    [Test]
    public async Task KeyEnumerationAcceptsNonNumericProxyCursors()
    {
        await using var server = new FakeRespServer(
            "*2\r\n$9\r\nnode-a:17\r\n*1\r\n$1\r\na\r\n"u8.ToArray(),
            "*2\r\n$1\r\n0\r\n*1\r\n$1\r\nb\r\n"u8.ToArray());
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var keys = new List<string>();

        await foreach (var key in client.Keys.ScanAsync(countHint: 3))
        {
            keys.Add(key);
        }

        await Assert.That(keys).IsEquivalentTo(new[] { "a", "b" });
        await Assert.That(server.ReceivedCommands.Where(command => command.StartsWith("SCAN", StringComparison.Ordinal)).ToArray())
            .IsEquivalentTo(new[] { "SCAN 0 COUNT 3", "SCAN node-a:17 COUNT 3" });
    }

    [Test]
    [Arguments("*2\r\n$0\r\n\r\n*0\r\n")]
    [Arguments("*2\r\n:5\r\n*0\r\n")]
    [Arguments("*1\r\n$1\r\n0\r\n")]
    public async Task KeyPagesRejectMalformedCursors(string reply)
    {
        await using var server = new FakeRespServer(System.Text.Encoding.ASCII.GetBytes(reply));
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        await Assert.That(async () => await client.Keys.ScanPageAsync()).Throws<RespireProtocolException>();
    }

    [Test]
    public async Task KeyPagesValidateArgumentsBeforeSending()
    {
        await using var server = new FakeRespServer();
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        await Assert.That(() =>
        {
            _ = client.Keys.ScanPageAsync("");
        }).Throws<ArgumentException>();
        await Assert.That(() =>
        {
            _ = client.Keys.ScanPageAsync(countHint: 0);
        }).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() =>
        {
            _ = client.Keys.ScanPageAsync(type: RespireKeyType.None);
        }).Throws<ArgumentOutOfRangeException>();
        await Assert.That(server.ReceivedCommands.Any(command => command.StartsWith("SCAN", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task KeyPagesRejectClusterClients()
    {
        await using var server = new FakeRespServer(8, FakeRespServer.OkReply);
        var topology = System.Text.Encoding.ASCII.GetBytes(
            $"*1\r\n*3\r\n:0\r\n:16383\r\n*2\r\n$9\r\n127.0.0.1\r\n:{server.Port}\r\n");
        server.ReplyOverride = (_, command) => command == "CLUSTER SLOTS" ? topology : FakeRespServer.OkReply;
#pragma warning disable RESP010 // The Cluster rejection needs its own Cluster client.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = true,
            ClusterTopologyRefreshInterval = null,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
        });
#pragma warning restore RESP010
        using var batch = client.CreateBatch();

        await Assert.That(() =>
        {
            _ = client.Keys.ScanPageAsync();
        }).Throws<InvalidOperationException>();
        await Assert.That(() =>
        {
            _ = batch.Keys.ScanPage();
        }).Throws<InvalidOperationException>();
        await Assert.That(server.ReceivedCommands.Any(command => command.StartsWith("SCAN", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SetPagesPreserveOptionsAndCursor(bool queued)
    {
        var reply = "*2\r\n$20\r\n18446744073709551615\r\n*2\r\n$1\r\na\r\n$1\r\nb\r\n"u8.ToArray();
        await using var server = new FakeRespServer(reply, reply);
        await using var owner = await FakeRespServer.ConnectClientAsync(server.Port);
        var client = owner.WithKeyPrefix("tenant:");
        RespireSetScanPage first, next;

        if (queued)
        {
            using var batch = client.CreateBatch();
            var pendingFirst = batch.Sets.ScanPage("set");
            var pendingNext = batch.Sets.ScanPage("set", ulong.MaxValue, "m*", 7);
            await batch.ExecuteAsync();
            first = pendingFirst.Result;
            next = pendingNext.Result;
        }
        else
        {
            first = await client.Sets.ScanPageAsync("set");
            next = await client.Sets.ScanPageAsync("set", first.Cursor, "m*", 7);
        }

        await Assert.That(first.Cursor).IsEqualTo(ulong.MaxValue);
        await Assert.That(first.IsComplete).IsFalse();
        await Assert.That(first.Members).IsEquivalentTo(new[] { "a", "b" });
        await Assert.That(next.Members).IsEquivalentTo(new[] { "a", "b" });
        await Assert.That(server.ReceivedCommands.Where(command => command.StartsWith("SSCAN", StringComparison.Ordinal)).ToArray())
            .IsEquivalentTo(new[] { "SSCAN tenant:set 0", "SSCAN tenant:set 18446744073709551615 MATCH m* COUNT 7" });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SortedSetPagesReturnMembersWithScores(bool queued)
    {
        var first = "*2\r\n$2\r\n12\r\n*4\r\n$1\r\na\r\n$3\r\n1.5\r\n$1\r\nb\r\n$1\r\n2\r\n"u8.ToArray();
        var last = "*2\r\n$1\r\n0\r\n*0\r\n"u8.ToArray();
        await using var server = new FakeRespServer(first, last);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        RespireSortedSetScanPage page, next;

        if (queued)
        {
            using var batch = client.CreateBatch();
            var pendingFirst = batch.SortedSets.ScanPage("zset", countHint: 2);
            var pendingNext = batch.SortedSets.ScanPage("zset", 12, countHint: 2);
            await batch.ExecuteAsync();
            page = pendingFirst.Result;
            next = pendingNext.Result;
        }
        else
        {
            page = await client.SortedSets.ScanPageAsync("zset", countHint: 2);
            next = await client.SortedSets.ScanPageAsync("zset", page.Cursor, countHint: 2);
        }

        await Assert.That(page.Cursor).IsEqualTo(12UL);
        await Assert.That(page.Entries.Select(entry => (entry.Member, entry.Score)).ToArray())
            .IsEquivalentTo(new[] { ("a", 1.5), ("b", 2d) });
        await Assert.That(next.IsComplete).IsTrue();
        await Assert.That(next.Entries).IsEmpty();
        await Assert.That(server.ReceivedCommands.Where(command => command.StartsWith("ZSCAN", StringComparison.Ordinal)).ToArray())
            .IsEquivalentTo(new[] { "ZSCAN zset 0 COUNT 2", "ZSCAN zset 12 COUNT 2" });
    }
}
