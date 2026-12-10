using Respire.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public class FakeSortedSetMoveTests
{
    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task MovesKeepScoresAndApplyConditions(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with { Protocol = (RespireProtocol)protocol });
#pragma warning restore RESP010
        await client.SortedSets.AddAsync("src", ("a", 1), ("b", 2), ("c", 3), ("d", 4));
        await client.SortedSets.AddAsync("dst", "d", 40);

        await Assert.That((await ((IRespireSortedSetMoveCommands)client.SortedSets).MoveAsync("src", "dst", 2, descending: true))!).IsEquivalentTo(
            [new RespireSortedSetEntry("d", 4), new RespireSortedSetEntry("c", 3)], CollectionOrdering.Matching);
        await Assert.That(await client.SortedSets.ScoreAsync("dst", "d")).IsEqualTo(4);
        await Assert.That((await ((IRespireSortedSetMoveCommands)client.SortedSets).MoveRangeByScoreAsync("src", "dst",
            new RespireScoreRange(RespireScoreBound.Exclusive(1), RespireScoreBound.Max)))!).IsEquivalentTo(
            [new RespireSortedSetEntry("b", 2)], CollectionOrdering.Matching);
        await Assert.That(await ((IRespireSortedSetMoveCommands)client.SortedSets).MoveMembersAsync("src", "dst", ["a"], RespireSetWhen.Exists)).IsNull();
        await Assert.That((await ((IRespireSortedSetMoveCommands)client.SortedSets).MoveMembersAsync("src", "dst", ["a", "a", "zz"], RespireSetWhen.NotExists))!)
            .IsEquivalentTo([new RespireSortedSetEntry("a", 1)], CollectionOrdering.Matching);
        await Assert.That(await client.Keys.ExistsAsync("src")).IsFalse();
        await Assert.That(await ((IRespireSortedSetMoveCommands)client.SortedSets).MoveAsync("src", "dst")).IsNull();
    }

    [Test]
    public async Task BlockedMoveWakesOnSourceAddAndNeverWaitsOnItself()
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions());
#pragma warning restore RESP010
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var observed = server.InjectFault("BZMOVE", RespireFakeFault.Delay(TimeSpan.Zero));
        var move = ((IRespireSortedSetMoveCommands)client.SortedSets).MoveAsync("src", "dst", Timeout.InfiniteTimeSpan, cancellationToken: deadline.Token).AsTask();
        await observed.Matched.WaitAsync(deadline.Token);

        while (observed.ExecutionCount == 0)
        {
            await Task.Delay(1, deadline.Token);
        }

        await client.SortedSets.AddAsync("other", "x", 1);
        await Assert.That(move.IsCompleted).IsFalse();
        await client.SortedSets.AddAsync("src", "x", 7);
        await Assert.That((await move.WaitAsync(deadline.Token))!).IsEquivalentTo(
            [new RespireSortedSetEntry("x", 7)], CollectionOrdering.Matching);

        await Assert.That(await ((IRespireSortedSetMoveCommands)client.SortedSets).MoveAsync("dst", "dst", Timeout.InfiniteTimeSpan, cancellationToken: deadline.Token)).IsNull();
        await Assert.That(await ((IRespireSortedSetMoveCommands)client.SortedSets).MoveAsync("missing", "dst", TimeSpan.FromMilliseconds(20), cancellationToken: deadline.Token)).IsNull();

    }

    [Test]
    [Arguments("ZMOVE s d MIDDLE", "ERR unsupported or invalid ZMOVE arguments")]
    [Arguments("ZMOVE s d MIN COUNT 0", "ERR count should be greater than 0")]
    [Arguments("ZMOVE s d BYSCORE x 1", "ERR min or max is not a float")]
    [Arguments("BZMOVE s d BYSCORE 1", "ERR unsupported or invalid BZMOVE arguments")]
    [Arguments("ZMOVEMEMBER s d NX XX MEMBERS 1 a", "ERR XX and NX options at the same time are not compatible")]
    [Arguments("ZMOVEMEMBER s d NX NX MEMBERS 1 a", "ERR syntax error")]
    [Arguments("ZMOVEMEMBER s d MEMBERS 3 a b", "ERR The `num-members` parameter must match the number of arguments")]
    [Arguments("ZMOVEMEMBER s d XX NX a b", "ERR syntax error")]
    public async Task InvalidArgumentsMatchRedisErrors(string command, string error)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions());
#pragma warning restore RESP010
        var parts = command.Split(' ');
        var arguments = parts.Skip(1).Select(part => (RespireValue)part).ToArray();

        await Assert.That(async () =>
        {
            using var reply = await client.ExecuteAsync(parts[0], arguments);
        }).Throws<RespireServerException>().WithMessageContaining(error);
    }
}
