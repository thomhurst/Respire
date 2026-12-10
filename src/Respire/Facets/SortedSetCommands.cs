using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;
using Respire.Serialization;

namespace Respire;

/// <summary>A sorted-set read result containing a UTF-8 member and its score.</summary>
public readonly record struct RespireSortedSetEntry(string Member, double Score);

/// <summary>A deserialized sorted-set member with its score.</summary>
public readonly record struct RespireSortedSetEntry<T>(T Member, double Score);

/// <summary>An inclusive or exclusive score boundary used by sorted-set range commands.</summary>
public readonly record struct RespireScoreBound
{
    private RespireScoreBound(double value, bool exclusive)
    {
        if (double.IsNaN(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), "A score boundary cannot be NaN.");
        }

        Value = value;
        IsExclusive = exclusive;
    }

    /// <summary>The numeric boundary value.</summary>
    public double Value
    {
        get;
    }

    /// <summary>Whether the boundary excludes <see cref="Value"/>.</summary>
    public bool IsExclusive
    {
        get;
    }

    /// <summary>Negative infinity.</summary>
    public static RespireScoreBound Min => new(double.NegativeInfinity, exclusive: false);

    /// <summary>Positive infinity.</summary>
    public static RespireScoreBound Max => new(double.PositiveInfinity, exclusive: false);

    /// <summary>Creates an inclusive score boundary.</summary>
    public static RespireScoreBound Inclusive(double value) => new(value, exclusive: false);

    /// <summary>Creates an exclusive score boundary, including at infinity.</summary>
    public static RespireScoreBound Exclusive(double value) => new(value, exclusive: true);

    /// <summary>Creates an inclusive score boundary.</summary>
    public static implicit operator RespireScoreBound(double value) => Inclusive(value);

    internal RespireValue ToRespireValue()
    {
        if (double.IsNegativeInfinity(Value))
        {
            return IsExclusive ? "(-inf" : "-inf";
        }

        if (double.IsPositiveInfinity(Value))
        {
            return IsExclusive ? "(+inf" : "+inf";
        }

        return string.Concat(
            IsExclusive ? "(" : null,
            Value.ToString("R", CultureInfo.InvariantCulture));
    }
}

/// <summary>A minimum and maximum score boundary.</summary>
public readonly record struct RespireScoreRange(RespireScoreBound Minimum, RespireScoreBound Maximum)
{
    /// <summary>Creates an inclusive score range.</summary>
    public RespireScoreRange(double minimum, double maximum)
        : this((RespireScoreBound)minimum, (RespireScoreBound)maximum)
    {
    }

    /// <summary>All possible scores.</summary>
    public static RespireScoreRange All => new(RespireScoreBound.Min, RespireScoreBound.Max);
}

/// <summary>An inclusive or exclusive member boundary used by lexicographical sorted-set ranges.</summary>
/// <remarks>
/// A string converts to an inclusive boundary for that exact member. Redis range syntax inside the
/// string is not interpreted: <c>"(a"</c> is the member <c>(a</c>, not an exclusive bound. Use
/// <see cref="Exclusive(string)"/>, <see cref="Min"/> and <see cref="Max"/> instead.
/// </remarks>
public readonly record struct RespireLexBound
{
    private const byte InclusiveKind = 0;
    private const byte ExclusiveKind = 1;
    private const byte MinimumKind = 2;
    private const byte MaximumKind = 3;

    private readonly byte _kind;

    // Holds a binary member. Text members use Value, so a default value means no binary member.
    private readonly RespireValue _binary;

    private RespireLexBound(string? value, byte kind)
    {
        if (kind <= ExclusiveKind)
        {
            ArgumentNullException.ThrowIfNull(value);
        }

        Value = value;
        _kind = kind;
    }

    private RespireLexBound(ReadOnlyMemory<byte> value, byte kind)
    {
        _binary = new RespireValue(value);
        _kind = kind;
    }

    /// <summary>The text member value, or null for an infinite or binary boundary.</summary>
    public string? Value
    {
        get;
    }

    /// <summary>Whether this finite boundary excludes its member.</summary>
    public bool IsExclusive => _kind == ExclusiveKind;

    /// <summary>Negative infinity.</summary>
    public static RespireLexBound Min => new((string?)null, MinimumKind);

    /// <summary>Positive infinity.</summary>
    public static RespireLexBound Max => new((string?)null, MaximumKind);

    /// <summary>Creates an inclusive member boundary.</summary>
    public static RespireLexBound Inclusive(string value) => new(value, InclusiveKind);

    /// <summary>Creates an exclusive member boundary.</summary>
    public static RespireLexBound Exclusive(string value) => new(value, ExclusiveKind);

    /// <summary>Creates an inclusive boundary for a binary member.</summary>
    /// <remarks>The bytes are referenced, not copied. Do not change them until the command is sent.</remarks>
    public static RespireLexBound Inclusive(ReadOnlyMemory<byte> value) => new(value, InclusiveKind);

    /// <summary>Creates an exclusive boundary for a binary member.</summary>
    /// <remarks>The bytes are referenced, not copied. Do not change them until the command is sent.</remarks>
    public static RespireLexBound Exclusive(ReadOnlyMemory<byte> value) => new(value, ExclusiveKind);

    /// <summary>Creates an inclusive boundary for exactly <paramref name="value"/>.</summary>
    /// <remarks>
    /// Redis range syntax is not interpreted: <c>"(a"</c>, <c>"-"</c> and <c>"+"</c> are members.
    /// Use <see cref="Exclusive(string)"/>, <see cref="Min"/> or <see cref="Max"/> for those bounds.
    /// </remarks>
    public static implicit operator RespireLexBound(string value) => Inclusive(value);

    internal RespireValue ToRespireValue()
    {
        if (_kind == MinimumKind)
        {
            return "-";
        }

        if (_kind == MaximumKind)
        {
            return "+";
        }

        var prefix = _kind == ExclusiveKind ? "(" : "[";

        if (Value is not null)
        {
            return string.Concat(prefix, Value);
        }

        if (!_binary.TryGetByteMemory(out var member))
        {
            throw new InvalidOperationException("A default RespireLexBound is not valid.");
        }

        var payload = new byte[member.Length + 1];
        payload[0] = (byte)prefix[0];
        member.Span.CopyTo(payload.AsSpan(1));
        return payload;
    }
}

/// <summary>A minimum and maximum lexicographical member boundary.</summary>
public readonly record struct RespireLexRange(RespireLexBound Minimum, RespireLexBound Maximum)
{
    /// <summary>Creates an inclusive lexicographical range.</summary>
    public RespireLexRange(string minimum, string maximum)
        : this((RespireLexBound)minimum, (RespireLexBound)maximum)
    {
    }

    /// <summary>All possible members.</summary>
    public static RespireLexRange All => new(RespireLexBound.Min, RespireLexBound.Max);
}

/// <summary>
/// Sorted set (score-ordered members) commands. Collection cardinality uses
/// <see cref="CountAsync"/>; score-range cardinality uses
/// <see cref="CountByScoreAsync(RespireKey, double, double, CancellationToken)"/>.
/// </summary>
public partial interface IRespireSortedSetCommands
{
    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<long> AddAsync(RespireKey key, (RespireValue Member, double Score) entry, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<double?[]> ScoresManyAsync(RespireKey key, RespireValue member, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<long> RemoveAsync(RespireKey key, RespireValue member, CancellationToken cancellationToken);

    /// <summary>Combine sorted sets with weights and aggregation. COUNT requires Redis 8.8+.</summary>
    ValueTask<string[]> IntersectAsync(ReadOnlySpan<RespireKey> keys, RespireSortedSetCombineOptions options, CancellationToken cancellationToken = default);

    /// <summary>Applies weights and aggregation to one sorted set. COUNT requires Redis 8.8+.</summary>
    ValueTask<string[]> IntersectAsync(RespireKey key, RespireSortedSetCombineOptions options, CancellationToken cancellationToken = default);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    // Prefer the token for ("key", default); an explicitly typed second key still uses params.
    [OverloadResolutionPriority(1)]
    ValueTask<string[]> IntersectAsync(RespireKey key, CancellationToken cancellationToken);

    /// <summary>Combine sorted sets with weights and aggregation. COUNT requires Redis 8.8+.</summary>
    ValueTask<string[]> UnionAsync(ReadOnlySpan<RespireKey> keys, RespireSortedSetCombineOptions options, CancellationToken cancellationToken = default);

    /// <summary>Applies weights and aggregation to one sorted set. COUNT requires Redis 8.8+.</summary>
    ValueTask<string[]> UnionAsync(RespireKey key, RespireSortedSetCombineOptions options, CancellationToken cancellationToken = default);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    [OverloadResolutionPriority(1)]
    ValueTask<string[]> UnionAsync(RespireKey key, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    [OverloadResolutionPriority(1)]
    ValueTask<string[]> DifferenceAsync(RespireKey key, CancellationToken cancellationToken);

    /// <summary>Combine sorted sets with weights and aggregation. COUNT requires Redis 8.8+.</summary>
    ValueTask<long> IntersectStoreAsync(RespireKey destination, ReadOnlySpan<RespireKey> keys, RespireSortedSetCombineOptions options, CancellationToken cancellationToken = default);

    /// <summary>Stores one sorted set with weights and aggregation. COUNT requires Redis 8.8+.</summary>
    ValueTask<long> IntersectStoreAsync(RespireKey destination, RespireKey key, RespireSortedSetCombineOptions options, CancellationToken cancellationToken = default);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    [OverloadResolutionPriority(1)]
    ValueTask<long> IntersectStoreAsync(RespireKey destination, RespireKey key, CancellationToken cancellationToken);

    /// <summary>Combine sorted sets with weights and aggregation. COUNT requires Redis 8.8+.</summary>
    ValueTask<long> UnionStoreAsync(RespireKey destination, ReadOnlySpan<RespireKey> keys, RespireSortedSetCombineOptions options, CancellationToken cancellationToken = default);

    /// <summary>Stores one sorted set with weights and aggregation. COUNT requires Redis 8.8+.</summary>
    ValueTask<long> UnionStoreAsync(RespireKey destination, RespireKey key, RespireSortedSetCombineOptions options, CancellationToken cancellationToken = default);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    [OverloadResolutionPriority(1)]
    ValueTask<long> UnionStoreAsync(RespireKey destination, RespireKey key, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    [OverloadResolutionPriority(1)]
    ValueTask<long> DifferenceStoreAsync(RespireKey destination, RespireKey key, CancellationToken cancellationToken);

    /// <summary>Adds or updates one member. Returns true when the member was new. Redis: ZADD.</summary>
    ValueTask<bool> AddAsync(RespireKey key, RespireValue member, double score, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds or updates one serialized <typeparamref name="T"/> member. Returns true when the
    /// member was new. Redis: ZADD. Boolean members use the Redis-native <c>1</c>/<c>0</c> encoding.
    /// </summary>
    /// <remarks>Specify the type argument explicitly to select serialization for types with an implicit
    /// <see cref="RespireValue"/> conversion.</remarks>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    [OverloadResolutionPriority(-1)]
    ValueTask<bool> AddAsync<T>(RespireKey key, T member, double score, CancellationToken cancellationToken = default);

    /// <summary>Adds or updates many binary-safe members; returns how many were new. Redis: ZADD.</summary>
    ValueTask<long> AddAsync(RespireKey key, params ReadOnlySpan<(RespireValue Member, double Score)> entries);

    /// <summary>Adds or updates many binary-safe members; returns how many were new. Redis: ZADD.</summary>
    ValueTask<long> AddAsync(RespireKey key, ReadOnlySpan<(RespireValue Member, double Score)> entries, CancellationToken cancellationToken);

    /// <summary>The member's score, or null when absent. Redis: ZSCORE.</summary>
    ValueTask<double?> ScoreAsync(RespireKey key, RespireValue member, CancellationToken cancellationToken = default);

    /// <summary>The scores for each member, preserving nulls for absent members. Redis: ZMSCORE.</summary>
    ValueTask<double?[]> ScoresManyAsync(RespireKey key, params ReadOnlySpan<RespireValue> members);

    /// <summary>The scores for each member, preserving nulls for absent members. Redis: ZMSCORE.</summary>
    ValueTask<double?[]> ScoresManyAsync(
        RespireKey key, ReadOnlySpan<RespireValue> members, CancellationToken cancellationToken);

    /// <summary>Atomically adds to a member's score and returns the new score. Redis: ZINCRBY.</summary>
    ValueTask<double> IncrementAsync(RespireKey key, RespireValue member, double by, CancellationToken cancellationToken = default);

    /// <summary>Removes members; returns how many existed. Redis: ZREM.</summary>
    ValueTask<long> RemoveAsync(RespireKey key, params ReadOnlySpan<RespireValue> members);

    /// <summary>Removes members; returns how many existed. Redis: ZREM.</summary>
    ValueTask<long> RemoveAsync(RespireKey key, ReadOnlySpan<RespireValue> members, CancellationToken cancellationToken);

    /// <summary>Number of members. Redis: ZCARD.</summary>
    ValueTask<long> CountAsync(RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>Iterates members and scores incrementally. Redis: ZSCAN.</summary>
    IAsyncEnumerable<RespireSortedSetEntry> ScanAsync(
        RespireKey key, string? match = null, int countHint = 250,
        CancellationToken cancellationToken = default);

    /// <summary>Removes the lowest-scored member, or the highest when descending; returns null if empty. Redis: ZPOPMIN / ZPOPMAX.</summary>
    /// <remarks>For multiple members, use <c>PopManyAsync</c> (for example, <c>PopManyAsync(key, count: 1)</c> returns an array).</remarks>
    ValueTask<RespireSortedSetEntry?> PopAsync(
        RespireKey key, bool descending = false, CancellationToken cancellationToken = default);

    /// <summary>Removes and deserializes one member with its score, or returns null if empty. Redis: ZPOPMIN / ZPOPMAX.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<RespireSortedSetEntry<T>?> PopAsync<T>(
        RespireKey key, bool descending = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes and returns up to <paramref name="count"/> members, lowest-scored first unless
    /// <paramref name="descending"/> is true. Redis: ZPOPMIN / ZPOPMAX.
    /// </summary>
    ValueTask<RespireSortedSetEntry[]> PopManyAsync(
        RespireKey key, long count, bool descending = false,
        CancellationToken cancellationToken = default);

    /// <summary>Removes members and deserializes them with their scores. Redis: ZPOPMIN / ZPOPMAX.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<RespireSortedSetEntry<T>[]> PopManyAsync<T>(
        RespireKey key, long count, bool descending = false,
        CancellationToken cancellationToken = default);

    /// <summary>Removes members whose scores are within the inclusive range. Redis: ZREMRANGEBYSCORE.</summary>
    ValueTask<long> RemoveRangeByScoreAsync(
        RespireKey key, double min, double max, CancellationToken cancellationToken = default);

    /// <summary>Removes members whose scores are within the range. Redis: ZREMRANGEBYSCORE.</summary>
    ValueTask<long> RemoveRangeByScoreAsync(
        RespireKey key, RespireScoreRange range, CancellationToken cancellationToken = default);

    /// <summary>Removes members whose ranks are within the inclusive range. Redis: ZREMRANGEBYRANK.</summary>
    ValueTask<long> RemoveRangeByRankAsync(
        RespireKey key, long start, long stop, CancellationToken cancellationToken = default);

    /// <summary>Members with scores within the inclusive range. Redis: ZCOUNT.</summary>
    ValueTask<long> CountByScoreAsync(RespireKey key, double min, double max, CancellationToken cancellationToken = default);

    /// <summary>Number of members whose scores are within the range. Redis: ZCOUNT.</summary>
    ValueTask<long> CountByScoreAsync(
        RespireKey key, RespireScoreRange range, CancellationToken cancellationToken = default);

    /// <summary>The member's 0-based rank, or null when absent. Redis: ZRANK / ZREVRANK.</summary>
    ValueTask<long?> RankAsync(RespireKey key, RespireValue member, bool descending = false, CancellationToken cancellationToken = default);

    /// <summary>Members by rank range (inclusive; negative counts from the end). Redis: ZRANGE.</summary>
    ValueTask<string[]> RangeAsync(
        RespireKey key, long start = 0, long stop = -1, bool descending = false, CancellationToken cancellationToken = default);

    /// <summary>Members by rank range deserialized as <typeparamref name="T"/>. Redis: ZRANGE.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<T[]> RangeAsync<T>(
        RespireKey key, long start = 0, long stop = -1, bool descending = false,
        CancellationToken cancellationToken = default);

    /// <summary>Members with scores by rank range. Redis: ZRANGE WITHSCORES.</summary>
    ValueTask<RespireSortedSetEntry[]> RangeWithScoresAsync(
        RespireKey key, long start = 0, long stop = -1, bool descending = false, CancellationToken cancellationToken = default);

    /// <summary>Members and scores by rank range, with members deserialized. Redis: ZRANGE WITHSCORES.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<RespireSortedSetEntry<T>[]> RangeWithScoresAsync<T>(
        RespireKey key, long start = 0, long stop = -1, bool descending = false,
        CancellationToken cancellationToken = default);

    /// <summary>Members with scores within the inclusive score range. Redis: ZRANGE BYSCORE.</summary>
    ValueTask<string[]> RangeByScoreAsync(
        RespireKey key, double min, double max, bool descending = false, CancellationToken cancellationToken = default);

    /// <summary>Members within an inclusive score range, deserialized as <typeparamref name="T"/>.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<T[]> RangeByScoreAsync<T>(
        RespireKey key, double min, double max, bool descending = false,
        CancellationToken cancellationToken = default);

    /// <summary>Members within a score range, optionally paged. Redis: ZRANGE BYSCORE.</summary>
    ValueTask<string[]> RangeByScoreAsync(
        RespireKey key, RespireScoreRange range, long offset = 0, long? count = null,
        bool descending = false, CancellationToken cancellationToken = default);

    /// <summary>Members within a score range, deserialized and optionally paged. Redis: ZRANGE BYSCORE.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<T[]> RangeByScoreAsync<T>(
        RespireKey key, RespireScoreRange range, long offset = 0, long? count = null,
        bool descending = false, CancellationToken cancellationToken = default);

    /// <summary>Members and scores within a score range, optionally paged. Redis: ZRANGE BYSCORE WITHSCORES.</summary>
    ValueTask<RespireSortedSetEntry[]> RangeByScoreWithScoresAsync(
        RespireKey key, RespireScoreRange range, long offset = 0, long? count = null,
        bool descending = false, CancellationToken cancellationToken = default);

    /// <summary>Members and scores within a score range, with members deserialized. Redis: ZRANGE BYSCORE.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<RespireSortedSetEntry<T>[]> RangeByScoreWithScoresAsync<T>(
        RespireKey key, RespireScoreRange range, long offset = 0, long? count = null,
        bool descending = false, CancellationToken cancellationToken = default);

    /// <summary>The intersection of the sorted sets. Redis: ZINTER.</summary>
    ValueTask<string[]> IntersectAsync(params ReadOnlySpan<RespireKey> keys);

    /// <summary>The intersection of the sorted sets. Redis: ZINTER.</summary>
    ValueTask<string[]> IntersectAsync(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken);

    /// <summary>The union of the sorted sets. Redis: ZUNION.</summary>
    ValueTask<string[]> UnionAsync(params ReadOnlySpan<RespireKey> keys);

    /// <summary>The union of the sorted sets. Redis: ZUNION.</summary>
    ValueTask<string[]> UnionAsync(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken);

    /// <summary>Members in the first sorted set but not the rest. Redis: ZDIFF.</summary>
    ValueTask<string[]> DifferenceAsync(params ReadOnlySpan<RespireKey> keys);

    /// <summary>Members in the first sorted set but not the rest. Redis: ZDIFF.</summary>
    ValueTask<string[]> DifferenceAsync(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken);

    /// <summary>Stores the intersection and returns its size. Redis: ZINTERSTORE.</summary>
    ValueTask<long> IntersectStoreAsync(RespireKey destination, params ReadOnlySpan<RespireKey> keys);

    /// <summary>Stores the intersection and returns its size. Redis: ZINTERSTORE.</summary>
    ValueTask<long> IntersectStoreAsync(
        RespireKey destination, ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken);

    /// <summary>Stores the union and returns its size. Redis: ZUNIONSTORE.</summary>
    ValueTask<long> UnionStoreAsync(RespireKey destination, params ReadOnlySpan<RespireKey> keys);

    /// <summary>Stores the union and returns its size. Redis: ZUNIONSTORE.</summary>
    ValueTask<long> UnionStoreAsync(
        RespireKey destination, ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken);

    /// <summary>Stores the difference and returns its size. Redis: ZDIFFSTORE.</summary>
    ValueTask<long> DifferenceStoreAsync(RespireKey destination, params ReadOnlySpan<RespireKey> keys);

    /// <summary>Stores the difference and returns its size. Redis: ZDIFFSTORE.</summary>
    ValueTask<long> DifferenceStoreAsync(
        RespireKey destination, ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken);

    /// <summary>Members within a lexicographical range, optionally paged. Redis: ZRANGE BYLEX.</summary>
    ValueTask<string[]> RangeByLexAsync(
        RespireKey key, RespireLexRange range, long offset = 0, long? count = null,
        bool descending = false, CancellationToken cancellationToken = default);

    /// <summary>Stores a rank range in another sorted set. Redis: ZRANGESTORE.</summary>
    ValueTask<long> StoreRangeAsync(
        RespireKey destination, RespireKey source, long start = 0, long stop = -1,
        bool descending = false, CancellationToken cancellationToken = default);

    /// <summary>Stores a score range in another sorted set. Redis: ZRANGESTORE BYSCORE.</summary>
    ValueTask<long> StoreRangeByScoreAsync(
        RespireKey destination, RespireKey source, RespireScoreRange range,
        long offset = 0, long? count = null, bool descending = false,
        CancellationToken cancellationToken = default);

    /// <summary>Stores a lexicographical range in another sorted set. Redis: ZRANGESTORE BYLEX.</summary>
    ValueTask<long> StoreRangeByLexAsync(
        RespireKey destination, RespireKey source, RespireLexRange range,
        long offset = 0, long? count = null, bool descending = false,
        CancellationToken cancellationToken = default);
}

internal sealed partial class SortedSetCommands(RespireClient client) : IRespireSortedSetCommands
{
    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<long> AddAsync(RespireKey key, (RespireValue Member, double Score) entry, CancellationToken cancellationToken)
        => AddAsync(key, [entry], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<double?[]> ScoresManyAsync(RespireKey key, RespireValue member, CancellationToken cancellationToken)
        => ScoresManyAsync(key, [member], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<long> RemoveAsync(RespireKey key, RespireValue member, CancellationToken cancellationToken)
        => RemoveAsync(key, [member], cancellationToken);

    public ValueTask<string[]> IntersectAsync(ReadOnlySpan<RespireKey> keys, RespireSortedSetCombineOptions options, CancellationToken cancellationToken = default)
        => client.StringArrayAsync(
            "ZINTER", CombineCommand(client, "ZINTER", Verbs.ZInter, keys, options), cancellationToken);

    public ValueTask<string[]> IntersectAsync(RespireKey key, RespireSortedSetCombineOptions options, CancellationToken cancellationToken = default)
        => IntersectAsync([key], options, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    [OverloadResolutionPriority(1)]
    public ValueTask<string[]> IntersectAsync(RespireKey key, CancellationToken cancellationToken)
        => IntersectAsync([key], cancellationToken);

    public ValueTask<string[]> UnionAsync(ReadOnlySpan<RespireKey> keys, RespireSortedSetCombineOptions options, CancellationToken cancellationToken = default)
        => client.StringArrayAsync(
            "ZUNION", CombineCommand(client, "ZUNION", Verbs.ZUnion, keys, options), cancellationToken);

    public ValueTask<string[]> UnionAsync(RespireKey key, RespireSortedSetCombineOptions options, CancellationToken cancellationToken = default)
        => UnionAsync([key], options, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    [OverloadResolutionPriority(1)]
    public ValueTask<string[]> UnionAsync(RespireKey key, CancellationToken cancellationToken)
        => UnionAsync([key], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    [OverloadResolutionPriority(1)]
    public ValueTask<string[]> DifferenceAsync(RespireKey key, CancellationToken cancellationToken)
        => DifferenceAsync([key], cancellationToken);

    public ValueTask<long> IntersectStoreAsync(RespireKey destination, ReadOnlySpan<RespireKey> keys, RespireSortedSetCombineOptions options, CancellationToken cancellationToken = default)
        => client.IntegerAsync(
            "ZINTERSTORE", CombineStoreCommand(client, "ZINTERSTORE", Verbs.ZInterStore, destination, keys, options), cancellationToken);

    public ValueTask<long> IntersectStoreAsync(RespireKey destination, RespireKey key, RespireSortedSetCombineOptions options, CancellationToken cancellationToken = default)
        => IntersectStoreAsync(destination, [key], options, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    [OverloadResolutionPriority(1)]
    public ValueTask<long> IntersectStoreAsync(RespireKey destination, RespireKey key, CancellationToken cancellationToken)
        => IntersectStoreAsync(destination, [key], cancellationToken);

    public ValueTask<long> UnionStoreAsync(RespireKey destination, ReadOnlySpan<RespireKey> keys, RespireSortedSetCombineOptions options, CancellationToken cancellationToken = default)
        => client.IntegerAsync(
            "ZUNIONSTORE", CombineStoreCommand(client, "ZUNIONSTORE", Verbs.ZUnionStore, destination, keys, options), cancellationToken);

    public ValueTask<long> UnionStoreAsync(RespireKey destination, RespireKey key, RespireSortedSetCombineOptions options, CancellationToken cancellationToken = default)
        => UnionStoreAsync(destination, [key], options, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    [OverloadResolutionPriority(1)]
    public ValueTask<long> UnionStoreAsync(RespireKey destination, RespireKey key, CancellationToken cancellationToken)
        => UnionStoreAsync(destination, [key], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    [OverloadResolutionPriority(1)]
    public ValueTask<long> DifferenceStoreAsync(RespireKey destination, RespireKey key, CancellationToken cancellationToken)
        => DifferenceStoreAsync(destination, [key], cancellationToken);

    public ValueTask<bool> AddAsync(RespireKey key, RespireValue member, double score, CancellationToken cancellationToken = default)
        => client.FlagAsync("ZADD", new Cmd3(Verbs.ZAdd, client.Key(in key), score, member), cancellationToken);

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    [OverloadResolutionPriority(-1)]
    public ValueTask<bool> AddAsync<T>(RespireKey key, T member, double score, CancellationToken cancellationToken = default)
        => client.FlagAsync(
            "ZADD",
            new Cmd3(Verbs.ZAdd, client.Key(in key), score, client.SerializeCollectionMember(member)),
            cancellationToken);

    public ValueTask<long> AddAsync(RespireKey key, params ReadOnlySpan<(RespireValue Member, double Score)> entries)
        => AddAsync(key, entries, CancellationToken.None);

    public ValueTask<long> AddAsync(
        RespireKey key, ReadOnlySpan<(RespireValue Member, double Score)> entries, CancellationToken cancellationToken)
        => client.IntegerAsync(
            "ZADD", new Cmd1N(Verbs.ZAdd, client.Key(in key), ScoreMemberPairs(entries)), cancellationToken);

    /// <summary>score member… — shared with the deferred (batch/transaction) facet.</summary>
    internal static RespireValue[] ScoreMemberPairs(ReadOnlySpan<(RespireValue Member, double Score)> entries)
    {
        var args = new RespireValue[entries.Length * 2];

        for (var i = 0; i < entries.Length; i++)
        {
            args[i * 2] = entries[i].Score;
            args[i * 2 + 1] = entries[i].Member;
        }

        return args;
    }

    public ValueTask<double?> ScoreAsync(RespireKey key, RespireValue member, CancellationToken cancellationToken = default)
        => client.DoubleOrNullAsync("ZSCORE", new Cmd2(Verbs.ZScore, client.Key(in key), member), cancellationToken);

    public ValueTask<double?[]> ScoresManyAsync(RespireKey key, params ReadOnlySpan<RespireValue> members)
        => ScoresManyAsync(key, members, CancellationToken.None);

    public ValueTask<double?[]> ScoresManyAsync(
        RespireKey key, ReadOnlySpan<RespireValue> members, CancellationToken cancellationToken)
        => client.NullableDoubleArrayAsync(
            "ZMSCORE", new Cmd1N(Verbs.ZMScore, client.Key(in key), members.ToArray()), cancellationToken);

    public ValueTask<double> IncrementAsync(RespireKey key, RespireValue member, double by, CancellationToken cancellationToken = default)
        => client.DoubleAsync("ZINCRBY", new Cmd3(Verbs.ZIncrBy, client.Key(in key), by, member), cancellationToken);

    public ValueTask<long> RemoveAsync(RespireKey key, params ReadOnlySpan<RespireValue> members)
        => RemoveAsync(key, members, CancellationToken.None);

    public ValueTask<long> RemoveAsync(RespireKey key, ReadOnlySpan<RespireValue> members, CancellationToken cancellationToken)
        => client.IntegerValuesAsync("ZREM", Verbs.ZRem, client.Key(in key), members, cancellationToken);

    public ValueTask<long> CountAsync(RespireKey key, CancellationToken cancellationToken = default)
        => client.IntegerAsync("ZCARD", new Cmd1(Verbs.ZCard, client.Key(in key)), cancellationToken);

    public IAsyncEnumerable<RespireSortedSetEntry> ScanAsync(
        RespireKey key, string? match = null, int countHint = 250,
        CancellationToken cancellationToken = default)
        => CollectionScan.EnumerateAsync(
            client, "ZSCAN", RespireCommands.SortedSet.ZSCAN.Verb, key, match, countHint,
            ParseEntries, cancellationToken);

    public ValueTask<RespireSortedSetEntry?> PopAsync(
        RespireKey key, bool descending = false, CancellationToken cancellationToken = default)
    {
        var command = PopCommand(descending);
        return client.ConvertResponseAsync(
            command.Name, new Cmd1(command.Verb, client.Key(in key)), cancellationToken, this,
            static (SortedSetCommands _, in RespValue value) => ParseEntry(in value));
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<RespireSortedSetEntry<T>?> PopAsync<T>(
        RespireKey key, bool descending = false, CancellationToken cancellationToken = default)
    {
        var command = PopCommand(descending);
        return client.ConvertResponseAsync(
            command.Name, new Cmd1(command.Verb, client.Key(in key)), cancellationToken, client,
            static (RespireClient state, in RespValue value) => ParseEntry<T>(state, in value));
    }

    public ValueTask<RespireSortedSetEntry[]> PopManyAsync(
        RespireKey key, long count, bool descending = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var command = PopCommand(descending);
        return client.ConvertResponseAsync(
            command.Name, new Cmd2(command.Verb, client.Key(in key), count), cancellationToken, this,
            static (SortedSetCommands _, in RespValue value) => ParseEntries(in value));
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<RespireSortedSetEntry<T>[]> PopManyAsync<T>(
        RespireKey key, long count, bool descending = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var command = PopCommand(descending);
        return client.ConvertResponseAsync(
            command.Name, new Cmd2(command.Verb, client.Key(in key), count), cancellationToken, client,
            static (RespireClient state, in RespValue value) => ParseEntries<T>(state, in value));
    }

    public ValueTask<long> RemoveRangeByScoreAsync(
        RespireKey key, double min, double max, CancellationToken cancellationToken = default)
        => RemoveRangeByScoreAsync(key, new RespireScoreRange(min, max), cancellationToken);

    public ValueTask<long> RemoveRangeByScoreAsync(
        RespireKey key, RespireScoreRange range, CancellationToken cancellationToken = default)
        => client.IntegerAsync(
            "ZREMRANGEBYSCORE",
            new Cmd3(
                RespireCommands.SortedSet.ZREMRANGEBYSCORE.Verb,
                client.Key(in key),
                range.Minimum.ToRespireValue(),
                range.Maximum.ToRespireValue()),
            cancellationToken);

    public ValueTask<long> RemoveRangeByRankAsync(
        RespireKey key, long start, long stop, CancellationToken cancellationToken = default)
        => client.IntegerAsync(
            "ZREMRANGEBYRANK",
            new Cmd3(RespireCommands.SortedSet.ZREMRANGEBYRANK.Verb, client.Key(in key), start, stop),
            cancellationToken);

    public ValueTask<long> CountByScoreAsync(RespireKey key, double min, double max, CancellationToken cancellationToken = default)
        => CountByScoreAsync(key, new RespireScoreRange(min, max), cancellationToken);

    public ValueTask<long> CountByScoreAsync(
        RespireKey key, RespireScoreRange range, CancellationToken cancellationToken = default)
        => client.IntegerAsync(
            "ZCOUNT",
            new Cmd3(
                Verbs.ZCount,
                client.Key(in key),
                range.Minimum.ToRespireValue(),
                range.Maximum.ToRespireValue()),
            cancellationToken);

    public ValueTask<long?> RankAsync(
        RespireKey key, RespireValue member, bool descending = false, CancellationToken cancellationToken = default)
        => client.IntegerOrNullAsync(
            descending ? "ZREVRANK" : "ZRANK",
            new Cmd2(descending ? Verbs.ZRevRank : Verbs.ZRank, client.Key(in key), member),
            cancellationToken);

    public ValueTask<string[]> RangeAsync(
        RespireKey key, long start = 0, long stop = -1, bool descending = false, CancellationToken cancellationToken = default)
        => descending
            ? client.StringArrayAsync(
                "ZRANGE", new Cmd4(Verbs.ZRange, client.Key(in key), start, stop, CommandOptionFrames.REVValue), cancellationToken)
            : client.StringArrayAsync(
                "ZRANGE", new Cmd3(Verbs.ZRange, client.Key(in key), start, stop), cancellationToken);

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<T[]> RangeAsync<T>(
        RespireKey key, long start = 0, long stop = -1, bool descending = false,
        CancellationToken cancellationToken = default)
        => descending
            ? client.DeserializeArrayAsync<T, Cmd4>(
                "ZRANGE", new Cmd4(Verbs.ZRange, client.Key(in key), start, stop, CommandOptionFrames.REVValue), cancellationToken)
            : client.DeserializeArrayAsync<T, Cmd3>(
                "ZRANGE", new Cmd3(Verbs.ZRange, client.Key(in key), start, stop), cancellationToken);

    public ValueTask<RespireSortedSetEntry[]> RangeWithScoresAsync(
        RespireKey key, long start = 0, long stop = -1, bool descending = false, CancellationToken cancellationToken = default)
        => descending
            ? client.ConvertResponseAsync(
                "ZRANGE", new Cmd5(Verbs.ZRange, client.Key(in key), start, stop, CommandOptionFrames.REVValue, CommandOptionFrames.WITHSCORESValue),
                cancellationToken, this,
                static (SortedSetCommands _, in RespValue value) => ParseEntries(in value))
            : client.ConvertResponseAsync(
                "ZRANGE", new Cmd4(Verbs.ZRange, client.Key(in key), start, stop, CommandOptionFrames.WITHSCORESValue),
                cancellationToken, this,
                static (SortedSetCommands _, in RespValue value) => ParseEntries(in value));

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<RespireSortedSetEntry<T>[]> RangeWithScoresAsync<T>(
        RespireKey key, long start = 0, long stop = -1, bool descending = false,
        CancellationToken cancellationToken = default)
        => RangeWithScoresCoreAsync<T>(
            new Cmd1N(
                Verbs.ZRange,
                client.Key(in key),
                descending ? [start, stop, CommandOptionFrames.REVValue, CommandOptionFrames.WITHSCORESValue] : [start, stop, CommandOptionFrames.WITHSCORESValue]),
            cancellationToken);

    public ValueTask<string[]> RangeByScoreAsync(
        RespireKey key, double min, double max, bool descending = false, CancellationToken cancellationToken = default)
        => RangeByScoreAsync(
            key, new RespireScoreRange(min, max), descending: descending, cancellationToken: cancellationToken);

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<T[]> RangeByScoreAsync<T>(
        RespireKey key, double min, double max, bool descending = false,
        CancellationToken cancellationToken = default)
        => RangeByScoreAsync<T>(
            key, new RespireScoreRange(min, max), descending: descending, cancellationToken: cancellationToken);

    public ValueTask<string[]> RangeByScoreAsync(
        RespireKey key, RespireScoreRange range, long offset = 0, long? count = null,
        bool descending = false, CancellationToken cancellationToken = default)
        => client.StringArrayAsync(
            "ZRANGE",
            new Cmd1N(
                Verbs.ZRange,
                client.Key(in key),
                RangeArguments(
                    range.Minimum.ToRespireValue(), range.Maximum.ToRespireValue(),
                    "BYSCORE", offset, count, descending, withScores: false)),
            cancellationToken);

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<T[]> RangeByScoreAsync<T>(
        RespireKey key, RespireScoreRange range, long offset = 0, long? count = null,
        bool descending = false, CancellationToken cancellationToken = default)
        => client.DeserializeArrayAsync<T, Cmd1N>(
            "ZRANGE",
            new Cmd1N(
                Verbs.ZRange,
                client.Key(in key),
                RangeArguments(
                    range.Minimum.ToRespireValue(), range.Maximum.ToRespireValue(),
                    "BYSCORE", offset, count, descending, withScores: false)),
            cancellationToken);

    public ValueTask<RespireSortedSetEntry[]> RangeByScoreWithScoresAsync(
        RespireKey key, RespireScoreRange range, long offset = 0, long? count = null,
        bool descending = false, CancellationToken cancellationToken = default)
        => client.ConvertResponseAsync(
            "ZRANGE",
            new Cmd1N(
                Verbs.ZRange,
                client.Key(in key),
                RangeArguments(
                    range.Minimum.ToRespireValue(), range.Maximum.ToRespireValue(),
                    "BYSCORE", offset, count, descending, withScores: true)),
            cancellationToken,
            this,
            static (SortedSetCommands _, in RespValue value) => ParseEntries(in value));

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<RespireSortedSetEntry<T>[]> RangeByScoreWithScoresAsync<T>(
        RespireKey key, RespireScoreRange range, long offset = 0, long? count = null,
        bool descending = false, CancellationToken cancellationToken = default)
        => RangeWithScoresCoreAsync<T>(
            new Cmd1N(
                Verbs.ZRange,
                client.Key(in key),
                RangeArguments(
                    range.Minimum.ToRespireValue(), range.Maximum.ToRespireValue(),
                    "BYSCORE", offset, count, descending, withScores: true)),
            cancellationToken);

    public ValueTask<string[]> IntersectAsync(params ReadOnlySpan<RespireKey> keys)
        => IntersectAsync(keys, CancellationToken.None);

    public ValueTask<string[]> IntersectAsync(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken)
        => AlgebraAsync("ZINTER", Verbs.ZInter, keys, cancellationToken);

    public ValueTask<string[]> UnionAsync(params ReadOnlySpan<RespireKey> keys)
        => UnionAsync(keys, CancellationToken.None);

    public ValueTask<string[]> UnionAsync(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken)
        => AlgebraAsync("ZUNION", Verbs.ZUnion, keys, cancellationToken);

    public ValueTask<string[]> DifferenceAsync(params ReadOnlySpan<RespireKey> keys)
        => DifferenceAsync(keys, CancellationToken.None);

    public ValueTask<string[]> DifferenceAsync(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken)
        => AlgebraAsync("ZDIFF", Verbs.ZDiff, keys, cancellationToken);

    public ValueTask<long> IntersectStoreAsync(RespireKey destination, params ReadOnlySpan<RespireKey> keys)
        => IntersectStoreAsync(destination, keys, CancellationToken.None);

    public ValueTask<long> IntersectStoreAsync(
        RespireKey destination, ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken)
        => AlgebraStoreAsync("ZINTERSTORE", Verbs.ZInterStore, destination, keys, cancellationToken);

    public ValueTask<long> UnionStoreAsync(RespireKey destination, params ReadOnlySpan<RespireKey> keys)
        => UnionStoreAsync(destination, keys, CancellationToken.None);

    public ValueTask<long> UnionStoreAsync(
        RespireKey destination, ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken)
        => AlgebraStoreAsync("ZUNIONSTORE", Verbs.ZUnionStore, destination, keys, cancellationToken);

    public ValueTask<long> DifferenceStoreAsync(RespireKey destination, params ReadOnlySpan<RespireKey> keys)
        => DifferenceStoreAsync(destination, keys, CancellationToken.None);

    public ValueTask<long> DifferenceStoreAsync(
        RespireKey destination, ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken)
        => AlgebraStoreAsync("ZDIFFSTORE", Verbs.ZDiffStore, destination, keys, cancellationToken);

    public ValueTask<string[]> RangeByLexAsync(
        RespireKey key, RespireLexRange range, long offset = 0, long? count = null,
        bool descending = false, CancellationToken cancellationToken = default)
        => client.StringArrayAsync(
            "ZRANGE",
            new Cmd1N(
                Verbs.ZRange,
                client.Key(in key),
                RangeArguments(
                    range.Minimum.ToRespireValue(), range.Maximum.ToRespireValue(),
                    "BYLEX", offset, count, descending, withScores: false)),
            cancellationToken);

    public ValueTask<long> StoreRangeAsync(
        RespireKey destination, RespireKey source, long start = 0, long stop = -1,
        bool descending = false, CancellationToken cancellationToken = default)
        => client.IntegerAsync(
            "ZRANGESTORE",
            new Cmd2N(
                RespireCommands.SortedSet.ZRANGESTORE.Verb,
                client.Key(in destination),
                client.Key(in source),
                descending ? [start, stop, CommandOptionFrames.REVValue] : [start, stop]),
            cancellationToken);

    public ValueTask<long> StoreRangeByScoreAsync(
        RespireKey destination, RespireKey source, RespireScoreRange range,
        long offset = 0, long? count = null, bool descending = false,
        CancellationToken cancellationToken = default)
        => StoreRangeCoreAsync(
            destination, source,
            range.Minimum.ToRespireValue(), range.Maximum.ToRespireValue(),
            "BYSCORE", offset, count, descending, cancellationToken);

    public ValueTask<long> StoreRangeByLexAsync(
        RespireKey destination, RespireKey source, RespireLexRange range,
        long offset = 0, long? count = null, bool descending = false,
        CancellationToken cancellationToken = default)
        => StoreRangeCoreAsync(
            destination, source,
            range.Minimum.ToRespireValue(), range.Maximum.ToRespireValue(),
            "BYLEX", offset, count, descending, cancellationToken);

    private ValueTask<long> StoreRangeCoreAsync(
        RespireKey destination, RespireKey source, RespireValue minimum, RespireValue maximum,
        string mode, long offset, long? count, bool descending, CancellationToken cancellationToken)
        => client.IntegerAsync(
            "ZRANGESTORE",
            new Cmd2N(
                RespireCommands.SortedSet.ZRANGESTORE.Verb,
                client.Key(in destination),
                client.Key(in source),
                RangeArguments(minimum, maximum, mode, offset, count, descending, withScores: false)),
            cancellationToken);

    internal static RespireValue[] RangeArguments(
        RespireValue minimum, RespireValue maximum, string mode,
        long offset, long? count, bool descending, bool withScores)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);

        if (count is null && offset != 0)
        {
            throw new ArgumentException("A count is required when offset is non-zero.", nameof(count));
        }

        var argumentCount = 3 + (descending ? 1 : 0) + (count.HasValue ? 3 : 0) + (withScores ? 1 : 0);
        var arguments = new RespireValue[argumentCount];
        var index = 0;
        arguments[index++] = descending ? maximum : minimum;
        arguments[index++] = descending ? minimum : maximum;
        arguments[index++] = mode;

        if (descending)
        {
            arguments[index++] = CommandOptionFrames.REVValue;
        }

        if (count is { } pageSize)
        {
            arguments[index++] = "LIMIT";
            arguments[index++] = offset;
            arguments[index++] = pageSize;
        }

        if (withScores)
        {
            arguments[index] = CommandOptionFrames.WITHSCORESValue;
        }

        return arguments;
    }

    internal static RespireCommand PopCommand(bool descending)
        => descending ? RespireCommands.SortedSet.ZPOPMAX : RespireCommands.SortedSet.ZPOPMIN;

    internal static RespireSortedSetEntry? ParseEntry(in RespValue reply)
    {
        var pair = SingleEntryPair(in reply);
        return pair.IsEmpty ? null : new RespireSortedSetEntry(pair[0].AsString(), ResponseReader.Double(in pair[1]));
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    internal static RespireSortedSetEntry<T>? ParseEntry<T>(RespireClient client, in RespValue reply)
    {
        var pair = SingleEntryPair(in reply);
        return pair.IsEmpty ? null : new RespireSortedSetEntry<T>(
            client.DeserializeBorrowed<T>(in pair[0])!, ResponseReader.Double(in pair[1]));
    }

    private static ReadOnlySpan<RespValue> SingleEntryPair(in RespValue reply)
    {
        if (reply.IsNull)
        {
            return default;
        }

        if (reply.Type != RespireDataType.Array)
        {
            throw new RespireProtocolException("A single sorted-set pop must return an array.");
        }

        var elements = reply.AsArray();

        if (elements.IsEmpty)
        {
            return default;
        }

        if (elements[0].Type == RespireDataType.Array)
        {
            if (elements.Length != 1)
            {
                throw new RespireProtocolException("A single sorted-set pop returned multiple entries.");
            }

            elements = elements[0].AsArray();
        }

        if (elements.Length != 2)
        {
            throw new RespireProtocolException("A sorted-set entry must contain a member and score.");
        }

        return elements;
    }

    /// <summary>WITHSCORES replies alternate member,score (RESP2 flat array; RESP3 pairs are flattened too).</summary>
    internal static RespireSortedSetEntry[] ParseEntries(in RespValue reply)
    {
        var elements = reply.AsArray();

        // RESP3 returns an array of [member, score] pairs.
        if (elements.Length > 0 && elements[0].Type == RespireDataType.Array)
        {
            var pairEntries = new RespireSortedSetEntry[elements.Length];

            for (var i = 0; i < elements.Length; i++)
            {
                var pair = elements[i].AsArray();
                pairEntries[i] = new RespireSortedSetEntry(pair[0].AsString(), ResponseReader.Double(in pair[1]));
            }

            return pairEntries;
        }

        var entries = new RespireSortedSetEntry[elements.Length / 2];

        for (var i = 0; i < entries.Length; i++)
        {
            entries[i] = new RespireSortedSetEntry(elements[i * 2].AsString(), ResponseReader.Double(in elements[i * 2 + 1]));
        }

        return entries;
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private ValueTask<RespireSortedSetEntry<T>[]> RangeWithScoresCoreAsync<T>(
        Cmd1N command, CancellationToken cancellationToken)
        => client.ConvertResponseAsync(
            "ZRANGE", command, cancellationToken, client,
            static (RespireClient state, in RespValue value) => ParseEntries<T>(state, in value));

    private ValueTask<string[]> AlgebraAsync(
        string operation, Verb verb, ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<string[]>.Start();

        try
        {
            var mappedKeys = client.MapKeys(keys);
            ValidateCombineSlots(client, operation, mappedKeys);
            return owner.Attach(client.StringArrayAsync(
                operation, new CmdN(verb, CountedKeys(mappedKeys)), cancellationToken, observation: owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<long> AlgebraStoreAsync(
        string operation, Verb verb, RespireKey destination, ReadOnlySpan<RespireKey> keys,
        CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<long>.Start();

        try
        {
            var mappedDestination = client.Key(in destination);
            var mappedKeys = client.MapKeys(keys);
            ValidateCombineSlots(client, operation, mappedKeys, mappedDestination);
            return owner.Attach(client.IntegerAsync(
                operation,
                new Cmd1N(verb, mappedDestination, CountedKeys(mappedKeys)),
                cancellationToken, observation: owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    internal static CmdN CombineCommand(
        RespireClient client, string operation, Verb verb, ReadOnlySpan<RespireKey> keys,
        RespireSortedSetCombineOptions options)
    {
        var mappedKeys = client.MapKeys(keys);
        var arguments = CombineArguments(mappedKeys, options);
        ValidateCombineSlots(client, operation, mappedKeys);
        return new CmdN(verb, arguments);
    }

    internal static Cmd1N CombineStoreCommand(
        RespireClient client, string operation, Verb verb, RespireKey destination,
        ReadOnlySpan<RespireKey> keys, RespireSortedSetCombineOptions options)
    {
        var mappedKeys = client.MapKeys(keys);
        var arguments = CombineArguments(mappedKeys, options);
        var mappedDestination = client.Key(in destination);
        ValidateCombineSlots(client, operation, mappedKeys, mappedDestination);
        return new Cmd1N(verb, mappedDestination, arguments);
    }

    private static void ValidateCombineSlots(
        RespireClient client, string operation, RespireValue[] keys, RespireValue? destination = null)
    {
        if (client.Core.Cluster is null)
        {
            return;
        }

        int? slot = destination is { } key && key.TryGetClusterSlot(out var destinationSlot) ? destinationSlot : null;

        foreach (var source in keys)
        {
            if (!source.TryGetClusterSlot(out var current))
            {
                continue;
            }

            if (slot is { } expected && expected != current)
            {
                throw RespireCrossSlotException.Create(client.Core.Options.IncludeCrossSlotKeyContext, operation, expected, current, source);
            }

            slot = current;
        }
    }

    private static RespireValue[] CombineArguments(RespireValue[] keys, RespireSortedSetCombineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (keys.Length == 0)
        {
            throw new ArgumentException("At least one input key is required.", nameof(keys));
        }

        var weights = options.Weights.Span;

        if (!weights.IsEmpty && weights.Length != keys.Length)
        {
            throw new ArgumentException("Supply one weight per input key, or omit weights.", nameof(options));
        }

        var aggregate = options.Aggregate switch
        {
            RespireSortedSetAggregate.Sum => "SUM",
            RespireSortedSetAggregate.Min => "MIN",
            RespireSortedSetAggregate.Max => "MAX",
            RespireSortedSetAggregate.Count => "COUNT",
            _ => throw new ArgumentOutOfRangeException(nameof(options), "Unknown sorted-set aggregate."),
        };
        var arguments = new RespireValue[keys.Length + 3 + (weights.IsEmpty ? 0 : weights.Length + 1)];
        arguments[0] = keys.Length;
        keys.CopyTo(arguments, 1);
        var index = keys.Length + 1;

        if (!weights.IsEmpty)
        {
            arguments[index++] = "WEIGHTS";

            foreach (var weight in weights)
            {
                arguments[index++] = weight;
            }
        }

        arguments[index++] = "AGGREGATE";
        arguments[index] = aggregate;
        return arguments;
    }

    internal static RespireValue[] CountedKeys(RespireValue[] keys)
    {
        var arguments = new RespireValue[keys.Length + 1];
        arguments[0] = keys.Length;
        keys.CopyTo(arguments, 1);
        return arguments;
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    internal static RespireSortedSetEntry<T>[] ParseEntries<T>(RespireClient client, in RespValue reply)
    {
        var elements = reply.AsArray();

        if (elements.Length > 0 && elements[0].Type == RespireDataType.Array)
        {
            var pairEntries = new RespireSortedSetEntry<T>[elements.Length];

            for (var i = 0; i < elements.Length; i++)
            {
                var pair = elements[i].AsArray();
                pairEntries[i] = new RespireSortedSetEntry<T>(
                    client.DeserializeBorrowed<T>(in pair[0])!, ResponseReader.Double(in pair[1]));
            }

            return pairEntries;
        }

        var entries = new RespireSortedSetEntry<T>[elements.Length / 2];

        for (var i = 0; i < entries.Length; i++)
        {
            entries[i] = new RespireSortedSetEntry<T>(
                client.DeserializeBorrowed<T>(in elements[i * 2])!,
                ResponseReader.Double(in elements[i * 2 + 1]));
        }

        return entries;
    }
}
