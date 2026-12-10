using System.Numerics;

namespace Respire.Internal;

/// <summary>
/// One pass over a replica set's positions: the round-robin position first, then every other
/// position once, in random order.
/// </summary>
/// <remarks>
/// A plain rotation hands a skipped replica's whole share to its next neighbour, so with three
/// replicas and one cooling down the split is two thirds and one third. Visiting the rest in
/// random order spreads the skipped share evenly over the replicas that remain eligible. A healthy
/// first candidate never draws a random number. The order allocates nothing; a set with more than
/// 64 replicas visits the rest as a rotation from a random position instead.
/// </remarks>
internal struct ReplicaVisitOrder
{
    private const int MaskCapacity = 64;

    private readonly int _count;
    private readonly int _first;
    private readonly Random _random;
    private ulong _untried;
    private int _rotation;
    private int _visited;

    /// <param name="count">Number of positions in the replica set.</param>
    /// <param name="first">Round-robin position, already reduced to <c>[0, count)</c>.</param>
    /// <param name="random">Source for the order after the first position; tests pass a seeded instance.</param>
    internal ReplicaVisitOrder(int count, int first, Random? random = null)
    {
        _count = count;
        _first = first;
        _random = random ?? Random.Shared;
    }

    internal bool TryNext(out int index)
    {
        if (_visited >= _count)
        {
            index = -1;
            return false;
        }

        if (_visited == 0)
        {
            _visited = 1;
            index = _first;
            return true;
        }

        var remaining = _count - _visited;

        if (_visited == 1)
        {
            if (_count <= MaskCapacity)
            {
                var all = _count == MaskCapacity ? ulong.MaxValue : (1UL << _count) - 1;
                _untried = all & ~(1UL << _first);
            }
            else
            {
                _rotation = _random.Next(remaining);
            }
        }

        if (_count <= MaskCapacity)
        {
            var bits = _untried;

            for (var skip = _random.Next(remaining); skip > 0; skip--)
            {
                bits &= bits - 1;
            }

            index = BitOperations.TrailingZeroCount(bits);
            _untried &= ~(1UL << index);
        }
        else
        {
            var others = _count - 1;
            index = (_first + 1 + ((_rotation + _visited - 1) % others)) % _count;
        }

        _visited++;
        return true;
    }
}
