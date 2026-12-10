using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;

namespace Respire;

/// <summary>Optional capability that moves members between sorted sets in one atomic step. Redis 8.12+.</summary>
/// <remarks>
/// The built-in <see cref="IRespireClient.SortedSets"/> facet implements this interface. Check for it explicitly:
/// <c>if (redis.SortedSets is IRespireSortedSetMoveCommands sortedSets)</c>. A decorator of
/// <see cref="IRespireSortedSetCommands"/> that should expose these moves must implement this interface and forward
/// to the wrapped facet.
/// </remarks>
public interface IRespireSortedSetMoveCommands
{
    /// <summary>
    /// Moves up to count lowest- or highest-scoring members to another sorted set, keeping their scores.
    /// Returns the moved entries, or null when nothing moved. Redis: ZMOVE / BZMOVE (8.12+).
    /// </summary>
    /// <remarks>
    /// Count must be positive and both keys must share a Cluster slot. Omit waitFor for an immediate
    /// move. A supplied wait rents a dedicated connection and waits for at least one member. Null
    /// waitFor waits indefinitely; TimeSpan.Zero uses a one-millisecond wait. Entries are in ascending
    /// score order, or descending when descending is true. Moving a set to itself returns null.
    /// Invalid options throw synchronously before I/O.
    /// </remarks>
    ValueTask<RespireSortedSetEntry[]?> MoveAsync(
        RespireKey source, RespireKey destination, TimeSpan? waitFor, long count = 1, bool descending = false,
        CancellationToken cancellationToken = default);

    /// <summary>Returns immediately without waiting for new data.</summary>
    ValueTask<RespireSortedSetEntry[]?> MoveAsync(
        RespireKey source, RespireKey destination, long count = 1, bool descending = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves the members whose scores fall in range to another sorted set, keeping their scores.
    /// Returns the moved entries in ascending score order, or null when nothing moved. Redis: ZMOVE BYSCORE (8.12+).
    /// </summary>
    /// <remarks>
    /// A null count moves the whole range; otherwise count must be positive and the lowest-scoring
    /// matches move first. Both keys must share a Cluster slot. This form never blocks.
    /// </remarks>
    ValueTask<RespireSortedSetEntry[]?> MoveRangeByScoreAsync(
        RespireKey source, RespireKey destination, RespireScoreRange range, long? count = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves the given members to another sorted set, keeping their scores. Returns the moved entries
    /// in the order the members were given, or null when nothing moved. Redis: ZMOVEMEMBER (8.12+).
    /// </summary>
    /// <remarks>
    /// Members missing from the source are skipped and duplicates move once. When is checked against
    /// the destination: <see cref="RespireSetWhen.NotExists"/> (NX) moves only members the destination
    /// lacks, and <see cref="RespireSetWhen.Exists"/> (XX) only members it already has, replacing their
    /// scores. Members that fail the condition stay in the source. At least one member is required, and
    /// both keys must share a Cluster slot.
    /// </remarks>
    ValueTask<RespireSortedSetEntry[]?> MoveMembersAsync(
        RespireKey source, RespireKey destination, ReadOnlySpan<RespireValue> members,
        RespireSetWhen when = RespireSetWhen.Always, CancellationToken cancellationToken = default);
}

internal sealed partial class SortedSetCommands : IRespireSortedSetMoveCommands
{
    public ValueTask<RespireSortedSetEntry[]?> MoveAsync(
        RespireKey source, RespireKey destination, TimeSpan? waitFor, long count = 1, bool descending = false,
        CancellationToken cancellationToken = default)
        => MoveCoreAsync(source, destination, count, descending, waitFor ?? Timeout.InfiniteTimeSpan, cancellationToken);

    public ValueTask<RespireSortedSetEntry[]?> MoveAsync(
        RespireKey source, RespireKey destination, long count = 1, bool descending = false,
        CancellationToken cancellationToken = default)
        => MoveCoreAsync(source, destination, count, descending, null, cancellationToken);

    public ValueTask<RespireSortedSetEntry[]?> MoveRangeByScoreAsync(
        RespireKey source, RespireKey destination, RespireScoreRange range, long? count = null,
        CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireSortedSetEntry[]?>.Start();

        try
        {
            var command = MoveRangeByScoreCommand(client, source, destination, range, count);
            return owner.Attach(client.ConvertResponseAsync("ZMOVE", command, cancellationToken, this,
                static (SortedSetCommands _, in RespValue reply) => ParseMovedEntries(in reply), observation: owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<RespireSortedSetEntry[]?> MoveMembersAsync(
        RespireKey source, RespireKey destination, ReadOnlySpan<RespireValue> members,
        RespireSetWhen when = RespireSetWhen.Always, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireSortedSetEntry[]?>.Start();

        try
        {
            var command = MoveMembersCommand(client, source, destination, members, when);
            return owner.Attach(client.ConvertResponseAsync("ZMOVEMEMBER", command, cancellationToken, this,
                static (SortedSetCommands _, in RespValue reply) => ParseMovedEntries(in reply), observation: owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<RespireSortedSetEntry[]?> MoveCoreAsync(
        RespireKey source, RespireKey destination, long count, bool descending, TimeSpan? waitFor,
        CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<RespireSortedSetEntry[]?>.Start();

        try
        {
            // Both converted routes admit configured hooks before observing caller cancellation.
            if (client.Core.Options.CommandHook is null)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var (operation, command) = MoveCommand(client, source, destination, count, descending, waitFor);
            return owner.Attach(waitFor.HasValue
                ? MoveBlockingAsync(operation, command, cancellationToken, owner.Observation)
                : client.ConvertResponseAsync(operation, command, cancellationToken, this,
                    static (SortedSetCommands _, in RespValue reply) => ParseMovedEntries(in reply), observation: owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private async ValueTask<RespireSortedSetEntry[]?> MoveBlockingAsync(
        string operation, CmdN command, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        return await client.ConvertBlockingResponseAsync(operation, command, cancellationToken, 0,
            static (int _, in RespValue reply) => ParseMovedEntries(in reply), observation).ConfigureAwait(false);
    }

    internal static RespireSortedSetEntry[]? ParseMovedEntries(in RespValue reply)
        => reply.IsNull ? null : ParseEntries(in reply);

    internal static (string Operation, CmdN Command) MoveCommand(
        RespireClient client, RespireKey source, RespireKey destination, long count, bool descending, TimeSpan? waitFor)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);

        if (waitFor is { } wait)
        {
            MultiKeyPop.ValidateWait(wait);
        }

        var operation = waitFor.HasValue ? "BZMOVE" : "ZMOVE";
        var arguments = new RespireValue[waitFor.HasValue ? 6 : 5];
        MultiKeyPop.CopyPopKeys(client, [source, destination], arguments.AsSpan(0, 2), operation);
        arguments[2] = descending ? "MAX" : "MIN";
        var index = 3;
        // TimeSpan.Zero maps to 1 ms: Redis interprets a wire timeout of zero as infinite.
        if (waitFor is { } timeout)
        {
            arguments[index++] = MultiKeyPop.ToSeconds(timeout);
        }

        arguments[index++] = "COUNT";
        arguments[index] = count;
        var verb = waitFor.HasValue ? RespireCommands.SortedSet.BZMOVE.Verb : RespireCommands.SortedSet.ZMOVE.Verb;
        return (operation, new CmdN(verb, arguments));
    }

    internal static CmdN MoveRangeByScoreCommand(
        RespireClient client, RespireKey source, RespireKey destination, RespireScoreRange range, long? count)
    {
        if (count is { } limit)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit, nameof(count));
        }

        var arguments = new RespireValue[count.HasValue ? 7 : 5];
        MultiKeyPop.CopyPopKeys(client, [source, destination], arguments.AsSpan(0, 2), "ZMOVE");
        arguments[2] = "BYSCORE";
        arguments[3] = range.Minimum.ToRespireValue();
        arguments[4] = range.Maximum.ToRespireValue();

        if (count is { } value)
        {
            arguments[5] = "COUNT";
            arguments[6] = value;
        }

        return new CmdN(RespireCommands.SortedSet.ZMOVE.Verb, arguments);
    }

    internal static CmdN MoveMembersCommand(
        RespireClient client, RespireKey source, RespireKey destination, ReadOnlySpan<RespireValue> members, RespireSetWhen when)
    {
        if (members.IsEmpty)
        {
            throw new ArgumentException("At least one member is required.", nameof(members));
        }

        string? condition = when switch
        {
            RespireSetWhen.Always => null,
            RespireSetWhen.NotExists => "NX",
            RespireSetWhen.Exists => "XX",
            _ => throw new ArgumentOutOfRangeException(nameof(when), when, null),
        };
        var index = condition is null ? 2 : 3;
        var arguments = new RespireValue[index + 2 + members.Length];
        MultiKeyPop.CopyPopKeys(client, [source, destination], arguments.AsSpan(0, 2), "ZMOVEMEMBER");

        if (condition is not null)
        {
            arguments[2] = condition;
        }

        arguments[index++] = "MEMBERS";
        arguments[index++] = members.Length;
        members.CopyTo(arguments.AsSpan(index));
        return new CmdN(RespireCommands.SortedSet.ZMOVEMEMBER.Verb, arguments);
    }
}
