using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class ScanPageTests
{
    [Test]
    public async Task BuiltInFacetsExposeTheScanPageCapabilities()
    {
        await using var server = new FakeRespServer();
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var view = client.WithKeyPrefix("tenant:");

        await Assert.That(client.Keys is IRespireKeyScanPageCommands).IsTrue();
        await Assert.That(client.Sets is IRespireSetScanPageCommands).IsTrue();
        await Assert.That(client.SortedSets is IRespireSortedSetScanPageCommands).IsTrue();
        await Assert.That(view.Keys is IRespireKeyScanPageCommands).IsTrue();
    }

    [Test]
    public async Task KeyPagesResumeFromStoredCursorsAndStripThePrefix()
    {
        await using var server = new FakeRespServer(
            "*2\r\n$2\r\n17\r\n*2\r\n$8\r\ntenant:a\r\n$7\r\nother:b\r\n"u8.ToArray(),
            "*2\r\n$1\r\n0\r\n*1\r\n$8\r\ntenant:c\r\n"u8.ToArray());
        await using var owner = await FakeRespServer.ConnectClientAsync(server.Port);
        var pages = (IRespireKeyScanPageCommands)owner.WithKeyPrefix("tenant:").Keys;

        var page = await pages.ScanPageAsync();
        var next = await pages.ScanPageAsync(page.Cursor, "c*", RespireKeyType.String, 5);

        await Assert.That(page.Cursor).IsEqualTo("17");
        await Assert.That(page.IsComplete).IsFalse();
        await Assert.That(page.Keys).IsEquivalentTo(new[] { "a" });
        await Assert.That(next.IsComplete).IsTrue();
        await Assert.That(next.Keys).IsEquivalentTo(new[] { "c" });
        await Assert.That(server.ReceivedCommands.Where(command => command.StartsWith("SCAN", StringComparison.Ordinal)).ToArray())
            .IsEquivalentTo(new[] { "SCAN 0 MATCH tenant:*", "SCAN 17 MATCH tenant:c* COUNT 5 TYPE string" });
    }

    [Test]
    public async Task KeyPagesReturnOpaqueProxyCursors()
    {
        await using var server = new FakeRespServer(
            "*2\r\n$9\r\nnode-a:17\r\n*1\r\n$5\r\nfirst\r\n"u8.ToArray(),
            "*2\r\n$1\r\n0\r\n*1\r\n$6\r\nsecond\r\n"u8.ToArray());
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        var page = await Pages(client).ScanPageAsync();
        var next = await Pages(client).ScanPageAsync(page.Cursor);

        await Assert.That(page.Cursor).IsEqualTo("node-a:17");
        await Assert.That(page.IsComplete).IsFalse();
        await Assert.That(page.Keys).IsEquivalentTo(new[] { "first" });
        await Assert.That(next.IsComplete).IsTrue();
        await Assert.That(next.Keys).IsEquivalentTo(new[] { "second" });
        await Assert.That(server.ReceivedCommands.Where(command => command.StartsWith("SCAN", StringComparison.Ordinal)).ToArray())
            .IsEquivalentTo(new[] { "SCAN 0", "SCAN node-a:17" });
    }

    [Test]
    [Arguments("*2\r\n$0\r\n\r\n*0\r\n")]
    [Arguments("*2\r\n:5\r\n*0\r\n")]
    [Arguments("*1\r\n$1\r\n0\r\n")]
    public async Task KeyPagesRejectMalformedCursors(string reply)
    {
        await using var server = new FakeRespServer(System.Text.Encoding.ASCII.GetBytes(reply));
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        await Assert.That(async () => await Pages(client).ScanPageAsync()).Throws<RespireProtocolException>();
    }

    [Test]
    public async Task KeyPagesValidateArgumentsBeforeSending()
    {
        await using var server = new FakeRespServer();
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        await Assert.That(() =>
        {
            _ = Pages(client).ScanPageAsync("");
        }).Throws<ArgumentException>();
        await Assert.That(() =>
        {
            _ = Pages(client).ScanPageAsync(countHint: 0);
        }).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() =>
        {
            _ = Pages(client).ScanPageAsync(type: RespireKeyType.None);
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

        await Assert.That(() =>
        {
            _ = Pages(client).ScanPageAsync();
        }).Throws<InvalidOperationException>();
        await Assert.That(server.ReceivedCommands.Any(command => command.StartsWith("SCAN", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task SetPagesPreserveOptionsAndCursor()
    {
        var reply = "*2\r\n$20\r\n18446744073709551615\r\n*2\r\n$1\r\na\r\n$1\r\nb\r\n"u8.ToArray();
        await using var server = new FakeRespServer(reply, reply);
        await using var owner = await FakeRespServer.ConnectClientAsync(server.Port);
        var pages = (IRespireSetScanPageCommands)owner.WithKeyPrefix("tenant:").Sets;

        var first = await pages.ScanPageAsync("set");
        var next = await pages.ScanPageAsync("set", first.Cursor, "m*", 7);

        await Assert.That(first.Cursor).IsEqualTo(ulong.MaxValue);
        await Assert.That(first.IsComplete).IsFalse();
        await Assert.That(first.Members).IsEquivalentTo(new[] { "a", "b" });
        await Assert.That(next.Members).IsEquivalentTo(new[] { "a", "b" });
        await Assert.That(server.ReceivedCommands.Where(command => command.StartsWith("SSCAN", StringComparison.Ordinal)).ToArray())
            .IsEquivalentTo(new[] { "SSCAN tenant:set 0", "SSCAN tenant:set 18446744073709551615 MATCH m* COUNT 7" });
    }

    [Test]
    public async Task SortedSetPagesReturnMembersWithScores()
    {
        var first = "*2\r\n$2\r\n12\r\n*4\r\n$1\r\na\r\n$3\r\n1.5\r\n$1\r\nb\r\n$1\r\n2\r\n"u8.ToArray();
        var last = "*2\r\n$1\r\n0\r\n*0\r\n"u8.ToArray();
        await using var server = new FakeRespServer(first, last);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var pages = (IRespireSortedSetScanPageCommands)client.SortedSets;

        var page = await pages.ScanPageAsync("zset", countHint: 2);
        var next = await pages.ScanPageAsync("zset", page.Cursor, countHint: 2);

        await Assert.That(page.Cursor).IsEqualTo(12UL);
        await Assert.That(page.Entries.Select(entry => (entry.Member, entry.Score)).ToArray())
            .IsEquivalentTo(new[] { ("a", 1.5), ("b", 2d) });
        await Assert.That(next.IsComplete).IsTrue();
        await Assert.That(next.Entries).IsEmpty();
        await Assert.That(server.ReceivedCommands.Where(command => command.StartsWith("ZSCAN", StringComparison.Ordinal)).ToArray())
            .IsEquivalentTo(new[] { "ZSCAN zset 0 COUNT 2", "ZSCAN zset 12 COUNT 2" });
    }

    private static IRespireKeyScanPageCommands Pages(RespireClient client)
        => (IRespireKeyScanPageCommands)client.Keys;
}
