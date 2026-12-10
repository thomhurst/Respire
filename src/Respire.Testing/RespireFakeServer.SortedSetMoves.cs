namespace Respire.Testing;

public sealed partial class RespireFakeServer
{
    // A null move that must not wait: BZMOVE from a key to itself can never succeed.
    private static readonly FakeReply FinalNullArray = new((byte)'*', null);

    private FakeReply SortedSetMove(byte[][] args, bool blocking)
    {
        var position = Token(args[3]);

        if (position is not ("MIN" or "MAX") && (blocking || position != "BYSCORE"))
        {
            return Syntax(Token(args[0]));
        }

        var byScore = position == "BYSCORE";
        var countIndex = byScore ? 6 : blocking ? 5 : 4;
        ScoreBoundary minimum = default;
        ScoreBoundary maximum = default;

        if (byScore)
        {
            if (args.Length < 6)
            {
                return FakeReply.Error("ERR wrong number of arguments for 'zmove' command");
            }

            if (!ScoreBoundary.TryParse(args[4], out minimum) || !ScoreBoundary.TryParse(args[5], out maximum))
            {
                return FakeReply.Error("ERR min or max is not a float");
            }
        }

        if (blocking && !TryListMoveTimeout(args[4], out _))
        {
            return FakeReply.Error("ERR timeout is not a float or out of range");
        }

        var count = byScore ? long.MaxValue : 1L;

        if (args.Length != countIndex)
        {
            if (args.Length != countIndex + 2 || Token(args[countIndex]) != "COUNT")
            {
                return Syntax(Token(args[0]));
            }

            count = Integer(args[countIndex + 1]);

            if (count <= 0)
            {
                return FakeReply.Error("ERR count should be greater than 0");
            }
        }

        if (!TryBeginSortedSetMove(args, out var source, out var destinationEntry))
        {
            // Redis never blocks on a move from a key to itself.
            return blocking && BinaryKeyComparer.Instance.Equals(args[1], args[2]) ? FinalNullArray : FakeReply.NullArray;
        }

        var reverse = position == "MAX";
        var selected = OrderedSortedSet(source, reverse)
            .Where(entry => !byScore || minimum.Allows(entry.Value, minimum: true) && maximum.Allows(entry.Value, minimum: false))
            .Take((int)Math.Min(count, int.MaxValue))
            .ToArray();
        return CompleteSortedSetMove(args, source, destinationEntry, selected, condition: null);
    }

    private FakeReply SortedSetMoveMembers(byte[][] args)
    {
        var nx = false;
        var xx = false;
        var first = 0;
        var memberCount = 0L;

        for (var index = 3; index < args.Length; index++)
        {
            var option = Token(args[index]);

            if (option == "NX" && !nx)
            {
                nx = true;
            }
            else if (option == "XX" && !xx)
            {
                xx = true;
            }
            else if (option == "MEMBERS" && first == 0 && index + 1 < args.Length)
            {
                memberCount = Integer(args[index + 1]);

                if (memberCount <= 0)
                {
                    return FakeReply.Error("ERR Number of members must be a positive integer");
                }

                first = index + 2;

                if (memberCount > args.Length - first)
                {
                    return FakeReply.Error("ERR The `num-members` parameter must match the number of arguments");
                }

                index += (int)memberCount + 1;
            }
            else
            {
                return FakeReply.Error("ERR syntax error");
            }
        }

        if (first == 0)
        {
            return FakeReply.Error("ERR Mandatory argument MEMBERS is missing");
        }

        if (nx && xx)
        {
            return FakeReply.Error("ERR XX and NX options at the same time are not compatible");
        }

        var condition = nx ? "NX" : xx ? "XX" : null;

        if (!TryBeginSortedSetMove(args, out var source, out var destinationEntry))
        {
            return FakeReply.NullArray;
        }

        var selected = new List<KeyValuePair<byte[], double>>();
        var seen = new HashSet<byte[]>(BinaryKeyComparer.Instance);

        for (var index = first; index < first + memberCount; index++)
        {
            if (source.TryGetValue(args[index], out var score) && seen.Add(args[index]))
            {
                selected.Add(new(args[index], score));
            }
        }

        return CompleteSortedSetMove(args, source, destinationEntry, selected, condition);
    }

    private bool TryBeginSortedSetMove(byte[][] args, out Dictionary<byte[], double> source, out Entry? destinationEntry)
    {
        source = null!;
        destinationEntry = null;
        var sourceEntry = Find(args[1]);
        // A missing source replies nil before the destination type is checked.
        if (sourceEntry is null)
        {
            return false;
        }

        source = sourceEntry.SortedSet;
        destinationEntry = Find(args[2]);
        _ = destinationEntry?.SortedSet;
        return !BinaryKeyComparer.Instance.Equals(args[1], args[2]);
    }

    private FakeReply CompleteSortedSetMove(
        byte[][] args, Dictionary<byte[], double> source, Entry? destinationEntry,
        IReadOnlyList<KeyValuePair<byte[], double>> selected, string? condition)
    {
        var destination = destinationEntry?.SortedSet;
        var moved = new List<FakeReply>(selected.Count);

        foreach (var (member, score) in selected)
        {
            var exists = destination?.ContainsKey(member) == true;

            // NX and XX test destination membership; excluded members stay in the source.
            if (condition == "NX" && exists || condition == "XX" && !exists)
            {
                continue;
            }

            if (destination is null)
            {
                destination = new Dictionary<byte[], double>(BinaryKeyComparer.Instance);
                _entries[args[2]] = new Entry(destination);
            }

            destination[member] = score;
            source.Remove(member);
            moved.Add(FakeReply.Array([FakeReply.Bulk(member), FakeReply.Double(score)]));
        }

        if (moved.Count == 0)
        {
            return FakeReply.NullArray;
        }

        if (source.Count == 0)
        {
            _entries.Remove(args[1]);
        }

        TouchWatchedKey(args[1]);
        TouchWatchedKey(args[2]);
        return FakeReply.Array(moved.ToArray());
    }
}
