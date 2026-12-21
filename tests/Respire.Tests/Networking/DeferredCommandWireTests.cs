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
