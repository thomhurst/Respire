using Respire.Commands;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class SortedSetMoveTests
{
    private static readonly byte[] Moved = "*2\r\n*2\r\n$1\r\na\r\n$1\r\n1\r\n*2\r\n$1\r\nb\r\n$3\r\n2.5\r\n"u8.ToArray();

    [Test]
    [Arguments("immediate", "ZMOVE tenant:source tenant:destination MAX COUNT 2")]
    [Arguments("blocking", "BZMOVE tenant:source tenant:destination MAX 0.25 COUNT 2")]
    [Arguments("range", "ZMOVE tenant:source tenant:destination BYSCORE (1 +inf COUNT 2")]
    [Arguments("range-all", "ZMOVE tenant:source tenant:destination BYSCORE -inf +inf")]
    [Arguments("members", "ZMOVEMEMBER tenant:source tenant:destination MEMBERS 2 a b")]
    [Arguments("members-nx", "ZMOVEMEMBER tenant:source tenant:destination NX MEMBERS 2 a b")]
    [Arguments("members-xx", "ZMOVEMEMBER tenant:source tenant:destination XX MEMBERS 2 a b")]
    public async Task ImmediateWireAndEntries(string mode, string expected)
    {
        await using var server = new FakeRespServer(2, Moved);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var sortedSets = (IRespireSortedSetMoveCommands)client.WithKeyPrefix("tenant:").SortedSets;
        var result = mode switch
        {
            "immediate" => await sortedSets.MoveAsync("source", "destination", 2, descending: true),
            "blocking" => await sortedSets.MoveAsync("source", "destination", TimeSpan.FromMilliseconds(250), 2, descending: true),
            "range" => await sortedSets.MoveRangeByScoreAsync("source", "destination",
                new RespireScoreRange(RespireScoreBound.Exclusive(1), RespireScoreBound.Max), 2),
            "range-all" => await sortedSets.MoveRangeByScoreAsync("source", "destination", RespireScoreRange.All),
            "members" => await sortedSets.MoveMembersAsync("source", "destination", ["a", "b"]),
            "members-nx" => await sortedSets.MoveMembersAsync("source", "destination", ["a", "b"], RespireSetWhen.NotExists),
            _ => await sortedSets.MoveMembersAsync("source", "destination", ["a", "b"], RespireSetWhen.Exists),
        };

        await client.DisposeAsync();
        await Assert.That(result!).IsEquivalentTo(
            [new RespireSortedSetEntry("a", 1), new RespireSortedSetEntry("b", 2.5)], CollectionOrdering.Matching);
        await Assert.That(server.ReceivedCommands).IsEquivalentTo([expected]);
    }

    [Test]
    [Arguments("batch")]
    [Arguments("transaction")]
    public async Task QueuedMovesSendNonblockingCommands(string mode)
    {
        byte[][] replies = mode == "transaction"
            ? [FakeRespServer.OkReply, "+QUEUED\r\n"u8.ToArray(), "+QUEUED\r\n"u8.ToArray(), "+QUEUED\r\n"u8.ToArray(),
                "*3\r\n"u8.ToArray().Concat(Moved).Concat("*-1\r\n"u8.ToArray()).Concat(Moved).ToArray()]
            : [Moved, "*-1\r\n"u8.ToArray(), Moved];
        await using var server = new FakeRespServer(2, replies);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var view = client.WithKeyPrefix("tenant:");
        using var batch = mode == "batch" ? view.CreateBatch() : null;
        await using var transaction = mode == "transaction" ? view.CreateTransaction() : null;
        IRespireCommandQueue queue = transaction ?? (IRespireCommandQueue)batch!;
        var rank = ((IRespireBatchSortedSetMoveCommands)queue.SortedSets).Move("source", "destination");
        var range = ((IRespireBatchSortedSetMoveCommands)queue.SortedSets).MoveRangeByScore("source", "destination", new RespireScoreRange(1, 2), count: 3);
        var members = ((IRespireBatchSortedSetMoveCommands)queue.SortedSets).MoveMembers("source", "destination", ["a"], RespireSetWhen.NotExists);

        if (transaction is not null)
        {
            await transaction.CommitAsync();
        }
        else
        {
            await batch!.ExecuteAsync();
        }

        await client.DisposeAsync();
        await Assert.That(rank.Result!.Length).IsEqualTo(2);
        await Assert.That(range.Result).IsNull();
        await Assert.That(members.Result![1]).IsEqualTo(new RespireSortedSetEntry("b", 2.5));
        await Assert.That(server.ReceivedCommands.Where(x => x is not "MULTI" and not "EXEC")).IsEquivalentTo(
            [
                "ZMOVE tenant:source tenant:destination MIN COUNT 1",
                "ZMOVE tenant:source tenant:destination BYSCORE 1 2 COUNT 3",
                "ZMOVEMEMBER tenant:source tenant:destination NX MEMBERS 1 a",
            ], CollectionOrdering.Matching);
    }

    [Test]
    public async Task NullRepliesAndZeroWaitPreserveSemantics()
    {
        await using var server = new FakeRespServer(2, "*-1\r\n"u8.ToArray());
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        await Assert.That(await ((IRespireSortedSetMoveCommands)client.SortedSets).MoveAsync("s", "d")).IsNull();
        await Assert.That(await ((IRespireSortedSetMoveCommands)client.SortedSets).MoveAsync("s", "d", waitFor: TimeSpan.Zero)).IsNull();
        await Assert.That(await ((IRespireSortedSetMoveCommands)client.SortedSets).MoveAsync("s", "d", waitFor: null)).IsNull();
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(
            ["ZMOVE s d MIN COUNT 1", "BZMOVE s d MIN 0.001 COUNT 1", "BZMOVE s d MIN 0 COUNT 1"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task InvalidOptionsAndCancellationDoNotSendOrEnqueue()
    {
        await using var server = new FakeRespServer();
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        Func<ValueTask<RespireSortedSetEntry[]?>>[] outOfRange =
        [
            () => ((IRespireSortedSetMoveCommands)client.SortedSets).MoveAsync("s", "d", 0),
            () => ((IRespireSortedSetMoveCommands)client.SortedSets).MoveAsync("s", "d", -1),
            () => ((IRespireSortedSetMoveCommands)client.SortedSets).MoveAsync("s", "d", waitFor: TimeSpan.FromSeconds(-2)),
            () => ((IRespireSortedSetMoveCommands)client.SortedSets).MoveRangeByScoreAsync("s", "d", RespireScoreRange.All, 0),
            () => ((IRespireSortedSetMoveCommands)client.SortedSets).MoveMembersAsync("s", "d", ["a"], (RespireSetWhen)99),
        ];

        foreach (var call in outOfRange)
        {
            await Assert.That(() =>
            {
                _ = call();
            }).Throws<ArgumentOutOfRangeException>();
        }

        await Assert.That(() =>
        {
            _ = ((IRespireSortedSetMoveCommands)client.SortedSets).MoveMembersAsync("s", "d", []);
        }).Throws<ArgumentException>();

        using var batch = client.CreateBatch();
        await using var transaction = client.CreateTransaction();

        foreach (var sortedSets in new[] { (IRespireBatchSortedSetMoveCommands)batch.SortedSets, (IRespireBatchSortedSetMoveCommands)transaction.SortedSets })
        {
            await Assert.That(() => sortedSets.Move("s", "d", 0)).Throws<ArgumentOutOfRangeException>();
            await Assert.That(() => sortedSets.MoveRangeByScore("s", "d", RespireScoreRange.All, -1)).Throws<ArgumentOutOfRangeException>();
            await Assert.That(() => sortedSets.MoveMembers("s", "d", [])).Throws<ArgumentException>();
        }

        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        foreach (var wait in new TimeSpan?[] { null, Timeout.InfiniteTimeSpan })
        {
            await Assert.That(async () => await ((IRespireSortedSetMoveCommands)client.SortedSets).MoveAsync("s", "d", waitFor: wait, cancellationToken: cancel.Token))
                .Throws<OperationCanceledException>();
        }

        await Assert.That(server.ReceivedCommands).IsEmpty();
    }

    [Test]
    public async Task BlockingCancellationLeavesMultiplexerUsable()
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRespServer(2, FakeRespServer.PongReply)
        {
            SuppressReply = command =>
            {
                if (!command.StartsWith("BZMOVE ", StringComparison.Ordinal))
                {
                    return false;
                }

                received.TrySetResult();
                return true;
            },
        };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        using var cancel = new CancellationTokenSource();
        var pending = ((IRespireSortedSetMoveCommands)client.SortedSets).MoveAsync("s", "d", waitFor: Timeout.InfiniteTimeSpan, cancellationToken: cancel.Token).AsTask();
        await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var pong = await client.ExecuteAsync("PING").AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(pong.AsString()).IsEqualTo("PONG");
        cancel.Cancel();
        await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(10))).Throws<OperationCanceledException>();
        await Assert.That(server.ReceivedCommands).Contains("BZMOVE s d MIN 0 COUNT 1");
        await Assert.That(server.ReceivedConnectionIds.Distinct().Count()).IsEqualTo(2);
    }

    [Test]
    public async Task CrossSlotValidationDoesNotPoisonQueues()
    {
        await using var server = new FakeRespServer("*0\r\n"u8.ToArray());
#pragma warning disable RESP010 // This sorted-set move scenario owns its client and isolated cluster queue validation state.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            UseCluster = true,
            Connections = 1,
            Endpoints = [new("127.0.0.1", server.Port)],
        });
#pragma warning restore RESP010
        var view = client.WithKeyPrefix("tenant:");
        Action[] immediate =
        [
            () => _ = ((IRespireSortedSetMoveCommands)view.SortedSets).MoveAsync("{a}:s", "{b}:d"),
            () => _ = ((IRespireSortedSetMoveCommands)view.SortedSets).MoveAsync("{a}:s", "{b}:d", waitFor: TimeSpan.Zero),
            () => _ = ((IRespireSortedSetMoveCommands)view.SortedSets).MoveRangeByScoreAsync("{a}:s", "{b}:d", RespireScoreRange.All),
            () => _ = ((IRespireSortedSetMoveCommands)view.SortedSets).MoveMembersAsync("{a}:s", "{b}:d", ["m"]),
        ];

        foreach (var call in immediate)
        {
            await Assert.That(call).Throws<RespireCrossSlotException>();
        }

        using var batch = view.CreateBatch();
        await using var transaction = view.CreateTransaction();

        foreach (var sortedSets in new[] { (IRespireBatchSortedSetMoveCommands)batch.SortedSets, (IRespireBatchSortedSetMoveCommands)transaction.SortedSets })
        {
            await Assert.That(() => sortedSets.Move("{a}:s", "{b}:d")).Throws<RespireCrossSlotException>();
            await Assert.That(() => sortedSets.MoveRangeByScore("{a}:s", "{b}:d", RespireScoreRange.All)).Throws<RespireCrossSlotException>();
            await Assert.That(() => sortedSets.MoveMembers("{a}:s", "{b}:d", ["m"])).Throws<RespireCrossSlotException>();
            _ = sortedSets.Move("{a}:s", "{a}:d");
        }

        await Assert.That(server.ReceivedCommands).IsEquivalentTo(["CLUSTER SLOTS"]);
    }

    [Test]
    public async Task MutationMetadataIncludesBothPrefixedKeys()
    {
        await using var server = new FakeRespServer();
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var prefixed = (RespireClient)client.WithKeyPrefix("p:");
        (string Operation, CmdN Command)[] commands =
        [
            SortedSetCommands.MoveCommand(prefixed, "s", "d", 1, descending: false, waitFor: null),
            SortedSetCommands.MoveCommand(prefixed, "s", "d", 1, descending: false, waitFor: TimeSpan.Zero),
            ("ZMOVE", SortedSetCommands.MoveRangeByScoreCommand(prefixed, "s", "d", RespireScoreRange.All, null)),
            ("ZMOVEMEMBER", SortedSetCommands.MoveMembersCommand(prefixed, "s", "d", ["m"], RespireSetWhen.Always)),
        ];

        foreach (var (operation, command) in commands)
        {
            await Assert.That(command.TryGetClientCacheKey(operation, out var arguments)).IsTrue();
            await Assert.That(RawCommandKeyLayouts.TryGetMutationLayout(operation, in arguments, out var layout)).IsTrue();
            await Assert.That(layout.Count).IsEqualTo(2);
            await Assert.That(arguments.GetArgument(0).AsKey()).IsEqualTo((RespireKey)"p:s");
            await Assert.That(arguments.GetArgument(1).AsKey()).IsEqualTo((RespireKey)"p:d");
        }
    }
}
