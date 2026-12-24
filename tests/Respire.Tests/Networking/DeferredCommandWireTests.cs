using System.Text;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

/// <summary>
/// Checks the exact arguments and the decoded result of commands queued on a key-prefixed batch and transaction.
/// Arguments are compared one by one, so a value that moves into its neighbour cannot pass.
/// </summary>
public class DeferredCommandWireTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GetRange_SendsKeyAndBoundsInOrder(bool transaction)
    {
        var result = await QueueAsync(
            transaction,
            "$3\r\nell\r\n",
            ["GETRANGE", "tenant:text", "1", "-2"],
            static queue => queue.Strings.GetRange("text", 1, -2));

        await Assert.That(result).IsEqualTo("ell");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LcsLength_PrefixesBothKeysAndRequestsLength(bool transaction)
    {
        var result = await QueueAsync(
            transaction,
            ":6\r\n",
            ["LCS", "tenant:first", "tenant:second", "LEN"],
            static queue => queue.Strings.LcsLength("first", "second"));

        await Assert.That(result).IsEqualTo(6);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FieldReadOnly_SendsEveryGetAndKeepsNullElements(bool transaction)
    {
        var result = await QueueAsync(
            transaction,
            "*2\r\n:-5\r\n$-1\r\n",
            ["BITFIELD_RO", "tenant:bits", "GET", "i8", "4", "GET", "u16", "#2"],
            static queue => queue.Bitmaps.FieldReadOnly(
                "bits",
                RespireBitFieldOperation.Get(RespireBitFieldEncoding.Signed(8), RespireBitFieldOffset.Bits(4)),
                RespireBitFieldOperation.Get(RespireBitFieldEncoding.Unsigned(16), RespireBitFieldOffset.Fields(2))));

        await Assert.That(result).IsEquivalentTo(new long?[] { -5, null }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FieldReadOnly_RejectsWritesWithoutQueuingThem(bool transaction)
    {
        var encoding = RespireBitFieldEncoding.Unsigned(8);
        var get = RespireBitFieldOperation.Get(encoding, RespireBitFieldOffset.Bits(0));
        RespireBitFieldOperation[] writes =
        [
            RespireBitFieldOperation.Set(encoding, RespireBitFieldOffset.Bits(0), 1),
            RespireBitFieldOperation.Increment(encoding, RespireBitFieldOffset.Bits(0), 1),
            RespireBitFieldOperation.SetOverflow(RespireBitFieldOverflow.Fail),
        ];

        // Only the valid read reaches the server, so a rejected call leaves nothing behind in the queue.
        var result = await QueueAsync(
            transaction,
            "*1\r\n:7\r\n",
            ["BITFIELD_RO", "tenant:bits", "GET", "u8", "0"],
            queue =>
            {
                foreach (var write in writes)
                {
                    Assert.Throws<ArgumentException>(() => _ = queue.Bitmaps.FieldReadOnly("bits", get, write));
                }

                return queue.Bitmaps.FieldReadOnly("bits", get);
            });

        await Assert.That(result).IsEquivalentTo(new long?[] { 7 }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false, RespireSetWhen.Always, "+OK\r\n", true)]
    [Arguments(false, RespireSetWhen.NotExists, "+OK\r\n", true)]
    [Arguments(false, RespireSetWhen.NotExists, "$-1\r\n", false)]
    [Arguments(false, RespireSetWhen.Exists, "$-1\r\n", false)]
    [Arguments(true, RespireSetWhen.Always, "+OK\r\n", true)]
    [Arguments(true, RespireSetWhen.NotExists, "+OK\r\n", true)]
    [Arguments(true, RespireSetWhen.NotExists, "$-1\r\n", false)]
    [Arguments(true, RespireSetWhen.Exists, "$-1\r\n", false)]
    public async Task PathHashSetFields_SendsConditionAndReportsWhetherItApplied(
        bool transaction, RespireSetWhen when, string reply, bool applied)
    {
        string[] condition = when switch
        {
            RespireSetWhen.NotExists => ["FNX"],
            RespireSetWhen.Exists => ["FXX"],
            _ => [],
        };

        // The path and field names are not Redis keys, so only the first argument takes the prefix.
        var result = await QueueAsync(
            transaction,
            reply,
            ["PHSET", "tenant:tree", "/a", .. condition, "FIELDS", "2", "f", "v", "g", "w"],
            queue => queue.PathHashes.SetFields("tree", "/a", [("f", "v"), ("g", "w")], when));

        await Assert.That(result).IsEqualTo(applied);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task FunctionExecuteSpan_SendsTheValuesPresentWhenQueued(bool transaction, bool readOnly)
    {
        RespireKey[] keys = ["ignored", "first", "second"];
        RespireValue[] args = ["ignored", "one", 2];

        using var result = await QueueAsync(
            transaction,
            ":42\r\n",
            [readOnly ? "FCALL_RO" : "FCALL", "function", "2", "tenant:first", "tenant:second", "one", "2"],
            queue =>
            {
                var pending = queue.Functions.ExecuteSpan(
                    RespireFunction.Create("function", readOnly), keys.AsSpan(1), args.AsSpan(1));
                Array.Fill(keys, "changed");
                Array.Fill(args, "changed");
                return pending;
            });

        await Assert.That(result.AsInteger()).IsEqualTo(42);
    }

    [Test]
    [Arguments(false, "$5\r\nvalue\r\n", "value")]
    [Arguments(false, "$-1\r\n", null)]
    [Arguments(true, "$5\r\nvalue\r\n", "value")]
    [Arguments(true, "$-1\r\n", null)]
    public async Task HashGetBytes_SendsKeyAndTextField(bool transaction, string reply, string? expected)
    {
        var result = await QueueAsync(
            transaction,
            reply,
            ["HGET", "tenant:hash", "field"],
            static queue => queue.Hashes.GetBytes("hash", "field"));

        await Assert.That(result is null ? null : Encoding.UTF8.GetString(result)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(false, "$5\r\nvalue\r\n", "value")]
    [Arguments(false, "$-1\r\n", null)]
    [Arguments(true, "$5\r\nvalue\r\n", "value")]
    [Arguments(true, "$-1\r\n", null)]
    public async Task HashGetBytes_SendsTheBinaryFieldPresentWhenQueued(bool transaction, string reply, string? expected)
    {
        var field = "field"u8.ToArray();

        var result = await QueueAsync(
            transaction,
            reply,
            ["HGET", "tenant:hash", "field"],
            queue =>
            {
                var pending = queue.Hashes.GetBytes("hash", new RespireKey(field));
                Array.Fill(field, (byte)'x');
                return pending;
            });

        await Assert.That(result is null ? null : Encoding.UTF8.GetString(result)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HashGetMany_SendsFieldsInOrderAndKeepsMissingValues(bool transaction)
    {
        var result = await QueueAsync(
            transaction,
            "*3\r\n$1\r\na\r\n$-1\r\n$1\r\nc\r\n",
            ["HMGET", "tenant:hash", "first", "missing", "third"],
            static queue => queue.Hashes.GetMany("hash", "first", "missing", "third"));

        await Assert.That(result).IsEquivalentTo(new string?[] { "a", null, "c" }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false, ":1\r\n", true)]
    [Arguments(false, ":0\r\n", false)]
    [Arguments(true, ":1\r\n", true)]
    [Arguments(true, ":0\r\n", false)]
    public async Task HashExists_SendsKeyAndField(bool transaction, string reply, bool expected)
    {
        var result = await QueueAsync(
            transaction,
            reply,
            ["HEXISTS", "tenant:hash", "field"],
            static queue => queue.Hashes.Exists("hash", "field"));

        await Assert.That(result).IsEqualTo(expected);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HashFields_ReturnsEveryName(bool transaction)
    {
        var result = await QueueAsync(
            transaction,
            "*2\r\n$1\r\na\r\n$1\r\nb\r\n",
            ["HKEYS", "tenant:hash"],
            static queue => queue.Hashes.Fields("hash"));

        await Assert.That(result).IsEquivalentTo(new[] { "a", "b" }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HashValues_ReturnsEveryValue(bool transaction)
    {
        var result = await QueueAsync(
            transaction,
            "*2\r\n$1\r\na\r\n$1\r\nb\r\n",
            ["HVALS", "tenant:hash"],
            static queue => queue.Hashes.Values("hash"));

        await Assert.That(result).IsEquivalentTo(new[] { "a", "b" }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PathHashSetMany_SendsEveryPathWithItsFields(bool transaction)
    {
        // The path and field names are not Redis keys, so only the first argument takes the prefix.
        var result = await QueueAsync(
            transaction,
            "+OK\r\n",
            ["PHMSET", "tenant:tree", "/a", "FIELDS", "2", "f", "v", "g", "w", "/b", "FIELDS", "1", "h", "x"],
            static queue => queue.PathHashes.SetMany("tree", [new("/a", [("f", "v"), ("g", "w")]), new("/b", [("h", "x")])]));

        await Assert.That(result).IsTrue();
    }

    [Test]
    [Arguments(false, "*1\r\n$1\r\nv\r\n", "v")]
    [Arguments(false, "*1\r\n$-1\r\n", null)]
    [Arguments(true, "*1\r\n$1\r\nv\r\n", "v")]
    [Arguments(true, "*1\r\n$-1\r\n", null)]
    public async Task PathHashGetString_SendsPathAndField(bool transaction, string reply, string? expected)
    {
        var result = await QueueAsync(
            transaction,
            reply,
            ["PHGET", "tenant:tree", "/a", "f"],
            static queue => queue.PathHashes.GetString("tree", "/a", "f"));

        await Assert.That(result).IsEqualTo(expected);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PathHashGetMany_SendsEveryPathAndKeepsMissingValues(bool transaction)
    {
        var result = await QueueAsync(
            transaction,
            "*3\r\n$1\r\nv\r\n$-1\r\n$1\r\nx\r\n",
            ["PHMGET", "tenant:tree", "/a", "FIELDS", "2", "f", "missing", "/b", "FIELDS", "1", "h"],
            static queue => queue.PathHashes.GetMany("tree", [new("/a", ["f", "missing"]), new("/b", ["h"])]));

        await Assert.That(result.Select(static value => value is null ? null : Encoding.UTF8.GetString(value)))
            .IsEquivalentTo(new string?[] { "v", null, "x" }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SortedSetRemove_SendsMembersInOrder(bool transaction)
    {
        var result = await QueueAsync(
            transaction,
            ":2\r\n",
            ["ZREM", "tenant:scores", "first", "2"],
            static queue => queue.SortedSets.Remove("scores", "first", 2));

        await Assert.That(result).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SortedSetCount_SendsOnlyTheKey(bool transaction)
    {
        var result = await QueueAsync(
            transaction,
            ":4\r\n",
            ["ZCARD", "tenant:scores"],
            static queue => queue.SortedSets.Count("scores"));

        await Assert.That(result).IsEqualTo(4);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SetRemove_SendsMembersInOrder(bool transaction)
    {
        var result = await QueueAsync(
            transaction,
            ":2\r\n",
            ["SREM", "tenant:tags", "first", "2"],
            static queue => queue.Sets.Remove("tags", "first", 2));

        await Assert.That(result).IsEqualTo(2);
    }

    [Test]
    [Arguments(false, "$5\r\nvalue\r\n", "value")]
    [Arguments(false, "$-1\r\n", null)]
    [Arguments(true, "$5\r\nvalue\r\n", "value")]
    [Arguments(true, "$-1\r\n", null)]
    public async Task ListIndex_SendsKeyAndIndex(bool transaction, string reply, string? expected)
    {
        var result = await QueueAsync(
            transaction,
            reply,
            ["LINDEX", "tenant:list", "-2"],
            static queue => queue.Lists.Index("list", -2));

        await Assert.That(result).IsEqualTo(expected);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GeoHash_SendsMembersInOrderAndKeepsMissingValues(bool transaction)
    {
        var result = await QueueAsync(
            transaction,
            "*2\r\n$11\r\nsqc8b49rny0\r\n$-1\r\n",
            ["GEOHASH", "tenant:places", "Palermo", "missing"],
            static queue => queue.Geo.Hash("places", "Palermo", "missing"));

        await Assert.That(result).IsEquivalentTo(new string?[] { "sqc8b49rny0", null }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GeoHash_RejectsNoMembersWithoutQueuing(bool transaction)
    {
        // Only the valid call reaches the server, so the rejected one leaves nothing behind in the queue.
        var result = await QueueAsync(
            transaction,
            "*1\r\n$11\r\nsqc8b49rny0\r\n",
            ["GEOHASH", "tenant:places", "Palermo"],
            static queue =>
            {
                Assert.Throws<ArgumentException>(() => _ = queue.Geo.Hash("places"));
                return queue.Geo.Hash("places", "Palermo");
            });

        await Assert.That(result).IsEquivalentTo(new string?[] { "sqc8b49rny0" }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false, ":1\r\n", true)]
    [Arguments(false, ":0\r\n", false)]
    [Arguments(true, ":1\r\n", true)]
    [Arguments(true, ":0\r\n", false)]
    public async Task BitmapGet_SendsKeyAndOffset(bool transaction, string reply, bool expected)
    {
        var result = await QueueAsync(
            transaction,
            reply,
            ["GETBIT", "tenant:bits", "4294967295"],
            static queue => queue.Bitmaps.Get("bits", uint.MaxValue));

        await Assert.That(result).IsEqualTo(expected);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BitmapGet_RejectsNegativeOffsetWithoutQueuing(bool transaction)
    {
        // Only the valid call reaches the server, so the rejected one leaves nothing behind in the queue.
        var result = await QueueAsync(
            transaction,
            ":1\r\n",
            ["GETBIT", "tenant:bits", "0"],
            static queue =>
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => _ = queue.Bitmaps.Get("bits", -1));
                return queue.Bitmaps.Get("bits", 0);
            });

        await Assert.That(result).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task KeyUnlink_PrefixesEveryKey(bool transaction)
    {
        var result = await QueueAsync(
            transaction,
            ":2\r\n",
            ["UNLINK", "tenant:first", "tenant:second", "tenant:third"],
            static queue => queue.Keys.Unlink("first", "second", "third"));

        await Assert.That(result).IsEqualTo(2);
    }

    /// <summary>
    /// Queues one command under the prefix <c>tenant:</c>, executes it, and checks that the server received exactly
    /// <paramref name="expected"/>, inside MULTI and EXEC for a transaction. Returns the decoded result.
    /// </summary>
    private static async Task<T> QueueAsync<T>(
        bool transaction, string reply, string[] expected, Func<IRespireCommandQueue, RespirePending<T>> queue)
    {
        byte[][] replies = transaction
            ? [FakeRespServer.OkReply, "+QUEUED\r\n"u8.ToArray(), Encoding.ASCII.GetBytes("*1\r\n" + reply)]
            : [Encoding.ASCII.GetBytes(reply)];
        await using var server = new FakeRespServer(replies);
        await using var owner = await FakeRespServer.ConnectClientAsync(server.Port);
        var client = owner.WithKeyPrefix("tenant:");
        RespirePending<T> pending;

        if (transaction)
        {
            await using var commands = client.CreateTransaction();
            pending = queue(commands);
            await commands.CommitAsync();
        }
        else
        {
            using var commands = client.CreateBatch();
            pending = queue(commands);
            await commands.ExecuteAsync();
        }

        string[][] expectedCommands = transaction ? [["MULTI"], expected, ["EXEC"]] : [expected];
        var received = server.ReceivedArguments;
        await Assert.That(received.Count).IsEqualTo(expectedCommands.Length);

        for (var i = 0; i < expectedCommands.Length; i++)
        {
            await Assert.That(received[i].Select(Encoding.UTF8.GetString))
                .IsEquivalentTo(expectedCommands[i], CollectionOrdering.Matching);
        }

        return pending.Result;
    }
}
