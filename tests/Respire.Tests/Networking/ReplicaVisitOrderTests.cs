using Respire.Internal;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class ReplicaVisitOrderTests
{
    [Test]
    public async Task EmptySetHasNoPosition()
    {
        var order = new ReplicaVisitOrder(0, 0);
        await Assert.That(order.TryNext(out _)).IsFalse();
    }

    [Test]
    [Arguments(1, 0)]
    [Arguments(3, 2)]
    [Arguments(64, 17)]
    [Arguments(65, 64)]
    [Arguments(130, 5)]
    public async Task VisitsTheFirstPositionThenEveryOtherPositionOnce(int count, int first)
    {
        var order = new ReplicaVisitOrder(count, first, new Random(count));
        var visited = new List<int>();

        while (order.TryNext(out var index))
        {
            visited.Add(index);
        }

        await Assert.That(visited[0]).IsEqualTo(first);
        await Assert.That(visited.Order()).IsEquivalentTo(Enumerable.Range(0, count));
    }

    [Test]
    [Arguments(3, new[] { 1 })]
    [Arguments(5, new[] { 1, 2 })]
    [Arguments(5, new[] { 0, 3, 4 })]
    public async Task SkippedPositionsShareSpreadsEvenlyOverEligiblePositions(int count, int[] skipped)
    {
        var random = new Random(2927);
        var counts = new int[count];
        var eligible = count - skipped.Length;
        var passes = 2_000 * eligible;

        for (var pass = 0; pass < passes; pass++)
        {
            var order = new ReplicaVisitOrder(count, pass % count, random);
            int index;

            do
            {
                await Assert.That(order.TryNext(out index)).IsTrue();
            }
            while (skipped.Contains(index));

            counts[index]++;
        }

        for (var index = 0; index < count; index++)
        {
            if (skipped.Contains(index))
            {
                await Assert.That(counts[index]).IsEqualTo(0);
            }
            else
            {
                // Each eligible position expects 2,000 selections; plain rotation gives a
                // skipped position's neighbour at least 2,400 in every case above.
                await Assert.That(counts[index]).IsBetween(1_800, 2_200);
            }
        }
    }

    [Test]
    public async Task HealthyFirstPositionDrawsNoRandomNumber()
    {
        var random = new CountingRandom();
        var order = new ReplicaVisitOrder(3, 1, random);
        await Assert.That(order.TryNext(out var index)).IsTrue();
        await Assert.That(index).IsEqualTo(1);
        await Assert.That(random.Draws).IsEqualTo(0);
    }

    private sealed class CountingRandom : Random
    {
        internal int Draws
        {
            get;
            private set;
        }

        public override int Next(int maxValue)
        {
            Draws++;
            return base.Next(maxValue);
        }
    }
}
