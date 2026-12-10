using Respire.Commands;

namespace Respire;

/// <summary>Optional capability that queues moves of members between sorted sets. Redis 8.12+.</summary>
/// <remarks>
/// The built-in batch and transaction <c>SortedSets</c> facets implement this interface. Check for it explicitly:
/// <c>if (batch.SortedSets is IRespireBatchSortedSetMoveCommands sortedSets)</c>.
/// </remarks>
public interface IRespireBatchSortedSetMoveCommands
{
    /// <summary>Queues a move of up to count lowest- or highest-scoring members; null if nothing moved. Redis: ZMOVE (8.12+).</summary>
    /// <remarks>Count must be positive; both keys must share a Cluster slot. Queued moves never wait; BZMOVE has no deferred form.</remarks>
    RespirePending<RespireSortedSetEntry[]?> Move(
        RespireKey source, RespireKey destination, long count = 1, bool descending = false);

    /// <summary>Queues a move of the members scored in range; null if nothing moved. Redis: ZMOVE BYSCORE (8.12+).</summary>
    /// <remarks>A null count moves the whole range; otherwise count must be positive. Both keys must share a Cluster slot.</remarks>
    RespirePending<RespireSortedSetEntry[]?> MoveRangeByScore(
        RespireKey source, RespireKey destination, RespireScoreRange range, long? count = null);

    /// <summary>Queues a move of the given members, checking when against the destination; null if nothing moved. Redis: ZMOVEMEMBER (8.12+).</summary>
    /// <remarks>At least one member is required; both keys must share a Cluster slot.</remarks>
    RespirePending<RespireSortedSetEntry[]?> MoveMembers(
        RespireKey source, RespireKey destination, ReadOnlySpan<RespireValue> members, RespireSetWhen when = RespireSetWhen.Always);
}

internal sealed partial class BatchSortedSetCommands : IRespireBatchSortedSetMoveCommands
{
    public RespirePending<RespireSortedSetEntry[]?> Move(
        RespireKey source, RespireKey destination, long count = 1, bool descending = false)
    {
        var (operation, command) = SortedSetCommands.MoveCommand(sink.Client, source, destination, count, descending, waitFor: null);
        return sink.Add<CmdN, RespireSortedSetEntry[]?>(operation, command, source, destination,
            static (_, reply) => SortedSetCommands.ParseMovedEntries(in reply));
    }

    public RespirePending<RespireSortedSetEntry[]?> MoveRangeByScore(
        RespireKey source, RespireKey destination, RespireScoreRange range, long? count = null)
    {
        var command = SortedSetCommands.MoveRangeByScoreCommand(sink.Client, source, destination, range, count);
        return sink.Add<CmdN, RespireSortedSetEntry[]?>("ZMOVE", command, source, destination,
            static (_, reply) => SortedSetCommands.ParseMovedEntries(in reply));
    }

    public RespirePending<RespireSortedSetEntry[]?> MoveMembers(
        RespireKey source, RespireKey destination, ReadOnlySpan<RespireValue> members, RespireSetWhen when = RespireSetWhen.Always)
    {
        var command = SortedSetCommands.MoveMembersCommand(sink.Client, source, destination, members, when);
        return sink.Add<CmdN, RespireSortedSetEntry[]?>("ZMOVEMEMBER", command, source, destination,
            static (_, reply) => SortedSetCommands.ParseMovedEntries(in reply));
    }
}
