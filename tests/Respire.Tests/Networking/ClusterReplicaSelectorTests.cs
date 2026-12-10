using Respire.Infrastructure;
using Respire.Internal;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class ClusterReplicaSelectorTests
{
    [Test]
    public async Task EmptySetHasNoCandidate()
    {
        var selector = new ClusterReplicaSelector(new([], TimeSpan.Zero));
        await Assert.That(selector.TryNext(out _)).IsFalse();
    }

    [Test]
    public async Task EachPassStartsAtTheNextRotationAndVisitsEachCandidateOnce()
    {
        await using var first = RespireConnectionMultiplexer.Create("first", 6379);
        await using var second = RespireConnectionMultiplexer.Create("second", 6379);
        await using var third = RespireConnectionMultiplexer.Create("third", 6379);
        var routes = new ClusterReplicaSet([first, second, third], TimeSpan.Zero);
        RespireConnectionMultiplexer[] expectedFirst = [second, third, first];

        foreach (var expected in expectedFirst)
        {
            var selector = new ClusterReplicaSelector(routes);
            var visited = new List<RespireConnectionMultiplexer>();

            while (selector.TryNext(out var candidate))
            {
                visited.Add(candidate);
            }

            await Assert.That(visited[0]).IsSameReferenceAs(expected);
            await Assert.That(visited).Count().IsEqualTo(3);
            await Assert.That(visited.Distinct()).Count().IsEqualTo(3);
        }
    }

    [Test]
    public async Task SkippedCandidateShareSpreadsOverEveryOtherCandidate()
    {
        await using var first = RespireConnectionMultiplexer.Create("first", 6379);
        await using var second = RespireConnectionMultiplexer.Create("second", 6379);
        await using var third = RespireConnectionMultiplexer.Create("third", 6379);
        var routes = new ClusterReplicaSet([first, second, third], TimeSpan.Zero);
        var random = new Random(2927);
        var counts = new Dictionary<RespireConnectionMultiplexer, int> { [first] = 0, [third] = 0 };
        const int Passes = 3_000;

        for (var pass = 0; pass < Passes; pass++)
        {
            var selector = new ClusterReplicaSelector(routes, random);
            // The caller skips the second replica, as it does for one that fails to connect.
            RespireConnectionMultiplexer candidate;

            do
            {
                await Assert.That(selector.TryNext(out candidate)).IsTrue();
            }
            while (ReferenceEquals(candidate, second));

            counts[candidate]++;
        }

        // Plain rotation would give the third replica two thirds of the reads.
        await Assert.That(counts[first]).IsBetween(1_350, 1_650);
        await Assert.That(counts[third]).IsBetween(1_350, 1_650);
    }

    [Test]
    public async Task SkipsCandidatesRetiredAfterSelectionStarts()
    {
        await using var first = RespireConnectionMultiplexer.Create("first", 6379);
        await using var second = RespireConnectionMultiplexer.Create("second", 6379);
        var selector = new ClusterReplicaSelector(new([first, second], TimeSpan.Zero));
        await second.RetireAsync();
        await Assert.That(selector.TryNext(out var candidate)).IsTrue();
        await Assert.That(candidate).IsSameReferenceAs(first);
        await Assert.That(selector.TryNext(out _)).IsFalse();
    }
}
