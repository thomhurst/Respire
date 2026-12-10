using Respire.Infrastructure;

namespace Respire.Internal;

/// <summary>
/// A single pass over a range's replicas: its next round-robin position first, then the rest in
/// random order, so a skipped replica's share spreads evenly over the others.
/// </summary>
/// <remarks>
/// The selector owns no transports and allocates nothing. The router connects each candidate
/// and checks retirement again after connection readiness, which can race topology changes.
/// </remarks>
internal struct ClusterReplicaSelector
{
    private readonly RespireConnectionMultiplexer[] _nodes;
    private ReplicaVisitOrder _order;

    internal ClusterReplicaSelector(ClusterReplicaSet routes, Random? random = null)
    {
        _nodes = routes.Nodes;
        _order = new(_nodes.Length, _nodes.Length == 0 ? 0 : routes.NextStart(), random);
    }

    internal bool TryNext(out RespireConnectionMultiplexer node)
    {
        while (_order.TryNext(out var index))
        {
            node = _nodes[index];

            if (!node.IsRetired)
            {
                return true;
            }
        }

        node = null!;
        return false;
    }
}
