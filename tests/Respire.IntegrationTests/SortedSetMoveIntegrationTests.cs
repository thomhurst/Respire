using FluentAssertions;
using Respire.Testing;
using TUnit.Core;

namespace Respire.IntegrationTests;

// Each scenario runs against Redis 8.12 and the fake server so the two stay in step.
[ClassDataSource<Redis812Container>(Shared = SharedType.PerTestSession)]
public class SortedSetMoveIntegrationTests(Redis812Container fixture)
{
    [Test]
    [Arguments(2, false)]
    [Arguments(3, false)]
    [Arguments(2, true)]
    [Arguments(3, true)]
    public async Task RankMovesKeepScoresAndDeleteEmptySources(int protocol, bool useFake)
    {
        await using var target = await Connect(protocol, useFake);
        var view = target.Client.WithKeyPrefix($"zmove:{Guid.NewGuid():N}:");

        foreach (var mode in new[] { "immediate", "blocking", "batch", "transaction" })
        {
            await view.Keys.DeleteAsync("{s}:src", "{s}:dst");
            await view.SortedSets.AddAsync("{s}:src", ("a", 1), ("b", 2), ("c", 3));
            await view.SortedSets.AddAsync("{s}:dst", "b", 9);

            var lowest = await Move(view, mode, count: 2, descending: false);
            lowest.Should().Equal(new RespireSortedSetEntry("a", 1), new RespireSortedSetEntry("b", 2));
#pragma warning disable RESP011 // Check the entire two-member destination for extra members and incorrect scores.
            (await view.SortedSets.RangeWithScoresAsync("{s}:dst")).Should().Equal(
                new RespireSortedSetEntry("a", 1), new RespireSortedSetEntry("b", 2));
#pragma warning restore RESP011

            var highest = await Move(view, mode, count: 5, descending: true);
            highest.Should().Equal(new RespireSortedSetEntry("c", 3));
            (await view.Keys.ExistsAsync("{s}:src")).Should().BeFalse();
            (await Move(view, mode, count: 1, descending: false)).Should().BeNull();
        }
    }

    [Test]
    [Arguments(2, false)]
    [Arguments(3, false)]
    [Arguments(2, true)]
    [Arguments(3, true)]
    public async Task ScoreRangeMovesLowestMatchesFirst(int protocol, bool useFake)
    {
        await using var target = await Connect(protocol, useFake);
        var view = target.Client.WithKeyPrefix($"zmove:{Guid.NewGuid():N}:");
        await view.SortedSets.AddAsync("{s}:src", ("a", 1), ("b", 2), ("c", 3), ("d", 4));

        var range = new RespireScoreRange(RespireScoreBound.Exclusive(1), 4);
        (await ((IRespireSortedSetMoveCommands)view.SortedSets).MoveRangeByScoreAsync("{s}:src", "{s}:dst", range, count: 2)).Should().Equal(
            new RespireSortedSetEntry("b", 2), new RespireSortedSetEntry("c", 3));

        using (var batch = view.CreateBatch())
        {
            var pending = ((IRespireBatchSortedSetMoveCommands)batch.SortedSets).MoveRangeByScore("{s}:src", "{s}:dst", RespireScoreRange.All);
            await batch.ExecuteAsync();
            pending.Result.Should().Equal(new RespireSortedSetEntry("a", 1), new RespireSortedSetEntry("d", 4));
        }

        (await ((IRespireSortedSetMoveCommands)view.SortedSets).MoveRangeByScoreAsync("{s}:src", "{s}:dst", RespireScoreRange.All)).Should().BeNull();
        (await view.SortedSets.CountAsync("{s}:dst")).Should().Be(4);
    }

    [Test]
    [Arguments(2, false)]
    [Arguments(3, false)]
    [Arguments(2, true)]
    [Arguments(3, true)]
    public async Task MemberMovesApplyTheDestinationCondition(int protocol, bool useFake)
    {
        await using var target = await Connect(protocol, useFake);
        var view = target.Client.WithKeyPrefix($"zmove:{Guid.NewGuid():N}:");
        await view.SortedSets.AddAsync("{s}:src", ("a", 1), ("b", 2), ("c", 3));

        // XX needs an existing destination member, so nothing moves into a missing destination.
        (await ((IRespireSortedSetMoveCommands)view.SortedSets).MoveMembersAsync("{s}:src", "{s}:dst", ["a"], RespireSetWhen.Exists)).Should().BeNull();
        await view.SortedSets.AddAsync("{s}:dst", "b", 20);

        (await ((IRespireSortedSetMoveCommands)view.SortedSets).MoveMembersAsync("{s}:src", "{s}:dst", ["c", "missing", "b", "c"], RespireSetWhen.NotExists))
            .Should().Equal(new RespireSortedSetEntry("c", 3));
        (await view.SortedSets.ScoreAsync("{s}:src", "b")).Should().Be(2);

        await using (var transaction = view.CreateTransaction())
        {
            var pending = ((IRespireBatchSortedSetMoveCommands)transaction.SortedSets).MoveMembers("{s}:src", "{s}:dst", ["b"], RespireSetWhen.Exists);
            await transaction.CommitAsync();
            pending.Result.Should().Equal(new RespireSortedSetEntry("b", 2));
        }

        (await view.SortedSets.ScoreAsync("{s}:dst", "b")).Should().Be(2);
        (await ((IRespireSortedSetMoveCommands)view.SortedSets).MoveMembersAsync("{s}:src", "{s}:src", ["a"])).Should().BeNull();
        (await ((IRespireSortedSetMoveCommands)view.SortedSets).MoveMembersAsync("{s}:src", "{s}:dst", ["a"])).Should().Equal(new RespireSortedSetEntry("a", 1));
        (await view.Keys.ExistsAsync("{s}:src")).Should().BeFalse();
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task Redis812WatchTracksSortedSetMoveMutations(int protocol)
    {
        // The fake server runs the same vectors in FakeTransactionParityTests; this run checks them against Redis 8.12.
        await FakeTransactionParityTests.AssertWatchTracksMutationsAsync(fixture.Options(protocol), useFake: false, requireSortedSetMoves: true);
    }

    [Test]
    [Arguments(2, false)]
    [Arguments(3, false)]
    [Arguments(2, true)]
    [Arguments(3, true)]
    public async Task BlockingMoveWaitsForAMemberAndRejectsWrongTypes(int protocol, bool useFake)
    {
        await using var target = await Connect(protocol, useFake);
        var view = target.Client.WithKeyPrefix($"zmove:{Guid.NewGuid():N}:");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        (await ((IRespireSortedSetMoveCommands)view.SortedSets).MoveAsync("{s}:src", "{s}:dst", TimeSpan.FromMilliseconds(50), cancellationToken: deadline.Token)).Should().BeNull();
        // A move from a key to itself can never succeed, so it returns at once instead of waiting.
        (await ((IRespireSortedSetMoveCommands)view.SortedSets).MoveAsync("{s}:src", "{s}:src", Timeout.InfiniteTimeSpan, cancellationToken: deadline.Token)).Should().BeNull();

        var waiting = ((IRespireSortedSetMoveCommands)view.SortedSets).MoveAsync("{s}:src", "{s}:dst", null, count: 2, cancellationToken: deadline.Token).AsTask();
        await Task.Delay(100, deadline.Token);
        waiting.IsCompleted.Should().BeFalse();
        await view.SortedSets.AddAsync("{s}:src", ("x", 5), ("y", 6), ("z", 7));
        (await waiting.WaitAsync(deadline.Token)).Should().Equal(new RespireSortedSetEntry("x", 5), new RespireSortedSetEntry("y", 6));

        await view.SetAsync("{s}:text", "value");
        var wrongSource = async () => await ((IRespireSortedSetMoveCommands)view.SortedSets).MoveAsync("{s}:text", "{s}:dst");
        await wrongSource.Should().ThrowAsync<RespireServerException>().Where(error => error.Message.Contains("WRONGTYPE"));
        var wrongDestination = async () => await ((IRespireSortedSetMoveCommands)view.SortedSets).MoveMembersAsync("{s}:src", "{s}:text", ["z"]);
        await wrongDestination.Should().ThrowAsync<RespireServerException>().Where(error => error.Message.Contains("WRONGTYPE"));
        (await view.SortedSets.CountAsync("{s}:src")).Should().Be(1);
    }

    private static async ValueTask<RespireSortedSetEntry[]?> Move(IRespireClient view, string mode, long count, bool descending)
    {
        switch (mode)
        {
            case "immediate":
                return await ((IRespireSortedSetMoveCommands)view.SortedSets).MoveAsync("{s}:src", "{s}:dst", count, descending);
            case "blocking":
                return await ((IRespireSortedSetMoveCommands)view.SortedSets).MoveAsync("{s}:src", "{s}:dst", TimeSpan.FromMilliseconds(50), count, descending);
            case "batch":
                {
                    using var batch = view.CreateBatch();
                    var pending = ((IRespireBatchSortedSetMoveCommands)batch.SortedSets).Move("{s}:src", "{s}:dst", count, descending);
                    await batch.ExecuteAsync();
                    return pending.Result;
                }
            default:
                {
                    await using var transaction = view.CreateTransaction();
                    var pending = ((IRespireBatchSortedSetMoveCommands)transaction.SortedSets).Move("{s}:src", "{s}:dst", count, descending);
                    await transaction.CommitAsync();
                    return pending.Result;
                }
        }
    }

    private async Task<Target> Connect(int protocol, bool useFake)
    {
        if (!useFake)
        {
            return new Target(await RespireClient.ConnectAsync(fixture.Options(protocol)), null);
        }

        var server = new RespireFakeServer();
        var options = server.CreateOptions() with { Protocol = (RespireProtocol)protocol };
        return new Target(await RespireClient.ConnectAsync(options), server);
    }

    private sealed class Target(RespireClient client, RespireFakeServer? server) : IAsyncDisposable
    {
        public RespireClient Client => client;

        public async ValueTask DisposeAsync()
        {
            await client.DisposeAsync();

            if (server is not null)
            {
                await server.DisposeAsync();
            }
        }
    }
}
