using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Respire.Commands;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;

namespace Respire;

/// <summary>
/// A stream entry id ("1526919030474-55"). Entry ids compare by unsigned milliseconds, then
/// sequence; <see cref="Min"/> and <see cref="Max"/> sort outside every numeric id.
/// </summary>
public readonly struct RespireStreamId : IEquatable<RespireStreamId>, IComparable<RespireStreamId>
{
    private readonly string? _value;

    /// <summary>Creates an id from Redis stream-id syntax.</summary>
    public RespireStreamId(string value) => _value = value ?? throw new ArgumentNullException(nameof(value));

    /// <summary>The smallest id ("-"), for range starts.</summary>
    public static readonly RespireStreamId Min = new("-");

    /// <summary>The largest id ("+"), for range ends.</summary>
    public static readonly RespireStreamId Max = new("+");

    /// <summary>"$" — only entries added after now (XGROUP CREATE default).</summary>
    public static readonly RespireStreamId New = new("$");

    /// <summary>"0" — the beginning of the stream.</summary>
    public static readonly RespireStreamId Beginning = new("0");

    internal string Value => _value ?? "0";

    /// <summary>Converts Redis stream-id syntax to a typed id.</summary>
    public static implicit operator RespireStreamId(string value) => new(value);

    /// <inheritdoc/>
    public override string ToString() => Value;

    /// <summary>Compares this stream id with another using Redis's numeric entry-id ordering.</summary>
    /// <exception cref="InvalidOperationException">
    /// Either id is <see cref="New"/>, whose value depends on server state.
    /// </exception>
    /// <exception cref="FormatException">Either id is not numeric or a range sentinel.</exception>
    public int CompareTo(RespireStreamId other)
    {
        var left = Value;
        var right = other.Value;
        var leftParts = ParseComparable(left);
        var rightParts = ParseComparable(right);

        var rankComparison = leftParts.Rank.CompareTo(rightParts.Rank);

        if (rankComparison != 0)
        {
            return rankComparison;
        }

        var millisecondComparison = leftParts.Milliseconds.CompareTo(rightParts.Milliseconds);
        return millisecondComparison != 0
            ? millisecondComparison
            : leftParts.Sequence.CompareTo(rightParts.Sequence);
    }

    /// <summary>Tests whether one stream id sorts before another.</summary>
    public static bool operator <(RespireStreamId left, RespireStreamId right) => left.CompareTo(right) < 0;

    /// <summary>Tests whether one stream id sorts after another.</summary>
    public static bool operator >(RespireStreamId left, RespireStreamId right) => left.CompareTo(right) > 0;

    /// <summary>Tests whether one stream id sorts before or equally to another.</summary>
    public static bool operator <=(RespireStreamId left, RespireStreamId right) => left.CompareTo(right) <= 0;

    /// <summary>Tests whether one stream id sorts after or equally to another.</summary>
    public static bool operator >=(RespireStreamId left, RespireStreamId right) => left.CompareTo(right) >= 0;

    /// <summary>Tests two stream ids for exact token equality.</summary>
    public static bool operator ==(RespireStreamId left, RespireStreamId right) => left.Equals(right);

    /// <summary>Tests two stream ids for exact token inequality.</summary>
    public static bool operator !=(RespireStreamId left, RespireStreamId right) => !left.Equals(right);

    /// <inheritdoc/>
    public bool Equals(RespireStreamId other) => string.Equals(Value, other.Value, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is RespireStreamId other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);

    private static (int Rank, ulong Milliseconds, ulong Sequence) ParseComparable(string value)
    {
        if (value == "-")
        {
            return (-1, 0, 0);
        }

        if (value == "+")
        {
            return (1, 0, 0);
        }

        if (value == "$")
        {
            throw new InvalidOperationException(
                "The '$' stream id depends on server state and cannot be compared to another id.");
        }

        var separator = value.IndexOf('-');
        var millisecondsText = separator < 0 ? value.AsSpan() : value.AsSpan(0, separator);
        var sequenceText = separator < 0 ? ReadOnlySpan<char>.Empty : value.AsSpan(separator + 1);
        var parsedSequence = 0UL;

        if (!RedisNumber.TryParseUInt64(millisecondsText, out var milliseconds)
            || (!sequenceText.IsEmpty && !RedisNumber.TryParseUInt64(sequenceText, out parsedSequence))
            || separator >= 0 && sequenceText.IsEmpty)
        {
            throw new FormatException($"'{value}' is not a comparable Redis stream id.");
        }

        return (0, milliseconds, parsedSequence);
    }
}

/// <summary>
/// One stream entry. Entries read through a consumer group can acknowledge themselves via
/// <see cref="AckAsync"/>.
/// </summary>
public readonly record struct RespireStreamEntry
{
    private readonly RespireClient? _client;
    private readonly RespireValue _resolvedKey;
    private readonly string? _group;

    internal RespireStreamEntry(
        RespireStreamId id,
        KeyValuePair<string, byte[]>[] fields,
        RespireClient? client = null,
        RespireValue resolvedKey = default,
        string? group = null,
        TimeSpan? previousIdleTime = null,
        long? previousDeliveryCount = null)
    {
        Id = id;
        Fields = fields;
        PreviousIdleTime = previousIdleTime;
        PreviousDeliveryCount = previousDeliveryCount;
        _client = client;
        _resolvedKey = resolvedKey;
        _group = group;
    }

    /// <summary>The entry id.</summary>
    public RespireStreamId Id
    {
        get;
    }

    /// <summary>Idle time before this delivery from XREADGROUP CLAIM; null when the server omits this metadata.</summary>
    /// <remarks>Redis 8.4 also supplies zero for new entries delivered with CLAIM.</remarks>
    public TimeSpan? PreviousIdleTime
    {
        get;
    }

    /// <summary>Delivery count before this delivery from XREADGROUP CLAIM; null when the server omits this metadata.</summary>
    /// <remarks>Redis 8.4 also supplies zero for new entries delivered with CLAIM.</remarks>
    public long? PreviousDeliveryCount
    {
        get;
    }

    /// <summary>The entry's field/value pairs.</summary>
    public IReadOnlyList<KeyValuePair<string, byte[]>> Fields
    {
        get;
    }

    /// <summary>The field's raw bytes, or null when absent.</summary>
    public byte[]? this[string field]
    {
        get
        {
            foreach (var pair in Fields)
            {
                if (string.Equals(pair.Key, field, StringComparison.Ordinal))
                {
                    return pair.Value;
                }
            }

            return null;
        }
    }

    /// <summary>The field decoded as a UTF-8 string, or null when absent.</summary>
    public string? GetString(string field)
        => this[field] is { } bytes ? Internal.Utf8String.GetString(bytes) : null;

    /// <summary>Reports stream lag when the application starts processing this entry.</summary>
    /// <remarks>
    /// Call once per processing attempt, only when the ID's milliseconds represent creation time.
    /// Numeric custom IDs cannot be distinguished from timestamps. Client/server clock skew affects
    /// the result; future timestamps and malformed IDs are ignored. Requires the Streaming metric
    /// group and an enabled listener. Does not acknowledge the entry or report processing completion.
    /// Repeated calls record repeated observations. No stream, group, consumer, or ID labels are emitted.
    /// </remarks>
    public void RecordProcessingStart() => Internal.RespireTelemetry.RecordStreamProcessingStart(Id);

    /// <summary>
    /// Acknowledges this entry to its consumer group; returns false when it was already
    /// acknowledged. Only available on entries from a group read. Redis: XACK.
    /// </summary>
    public ValueTask<bool> AckAsync(CancellationToken cancellationToken = default)
    {
        if (_client is null || _group is null)
        {
            throw new InvalidOperationException("Only entries read through a consumer group can be acknowledged.");
        }

        return _client.FlagAsync(
            "XACK", new Cmd3(Verbs.XAck, _resolvedKey, _group, Id.Value), cancellationToken);
    }

    // The constructor always retains this owned array. Reuse its bytes while removing
    // the raw XACK path from entries delivered by the attempt-fenced hosted worker.
    internal RespireStreamEntry WithoutAcknowledgement()
        => new(Id, (KeyValuePair<string, byte[]>[])Fields,
            previousIdleTime: PreviousIdleTime, previousDeliveryCount: PreviousDeliveryCount);
}

/// <summary>A consumer and its pending-entry count from Redis XPENDING.</summary>
public readonly record struct RespireStreamConsumerPendingCount(string Consumer, long Pending);

/// <summary>Summary information returned by Redis XPENDING.</summary>
public readonly record struct RespireStreamPendingSummary(
    long Count,
    RespireStreamId? SmallestId,
    RespireStreamId? GreatestId,
    [param: SuppressMessage("Performance", "CA1819:Properties should not return arrays",
        Justification = "Response DTO retains its existing array storage without copying on access.")]
    RespireStreamConsumerPendingCount[] Consumers);

/// <summary>One detailed pending entry returned by Redis XPENDING.</summary>
public readonly record struct RespireStreamPendingEntry(
    RespireStreamId Id,
    string Consumer,
    TimeSpan IdleTime,
    long DeliveryCount);

/// <summary>The next scan position, claimed entries, and deleted pending ids returned by XAUTOCLAIM.</summary>
public readonly record struct RespireStreamClaimResult(
    RespireStreamId NextStart,
    [param: SuppressMessage("Performance", "CA1819:Properties should not return arrays",
        Justification = "Response DTO retains its existing array storage without copying on access.")]
    RespireStreamEntry[] Entries,
    [param: SuppressMessage("Performance", "CA1819:Properties should not return arrays",
        Justification = "Response DTO retains its existing array storage without copying on access.")]
    RespireStreamId[] DeletedIds);

/// <summary>Stream metadata returned by Redis XINFO STREAM.</summary>
public readonly record struct RespireStreamInfo(
    long Length,
    long RadixTreeKeys,
    long RadixTreeNodes,
    long Groups,
    RespireStreamId LastGeneratedId,
    RespireStreamId? MaxDeletedEntryId,
    long? EntriesAdded,
    RespireStreamId? RecordedFirstEntryId,
    RespireStreamEntry? FirstEntry,
    RespireStreamEntry? LastEntry);

/// <summary>Consumer-group metadata returned by Redis XINFO GROUPS.</summary>
public readonly record struct RespireStreamGroupInfo(
    string Name,
    long Consumers,
    long Pending,
    RespireStreamId LastDeliveredId,
    long? EntriesRead,
    long? Lag);

/// <summary>Consumer metadata returned by Redis XINFO CONSUMERS.</summary>
/// <param name="Name">The consumer name.</param>
/// <param name="Pending">The number of entries delivered to the consumer but not yet acknowledged.</param>
/// <param name="IdleTime">The time since the consumer last attempted to read or claim entries.</param>
/// <param name="InactiveTime">
/// The time since the consumer last read or claimed an entry. Null when the consumer has never read or claimed
/// an entry, or when the server is older than Redis 7.2 and does not report the value.
/// </param>
public readonly record struct RespireStreamConsumerInfo(
    string Name,
    long Pending,
    TimeSpan IdleTime,
    TimeSpan? InactiveTime);

/// <summary>Options controlling stream entry ids, trimming, and stream creation for Redis XADD.</summary>
public readonly record struct RespireStreamAddOptions
{
    private readonly bool? _approximateTrim;
    private readonly bool? _createStream;

    /// <summary>Gets the entry id, or null to let Redis generate one.</summary>
    public RespireStreamId? Id
    {
        get; init;
    }

    /// <summary>Gets the maximum stream length; mutually exclusive with MinId.</summary>
    public long? MaxLength
    {
        get; init;
    }

    /// <summary>Evicts entries older than this numeric stream id. Requires Redis 6.2+.</summary>
    public RespireStreamId? MinId
    {
        get; init;
    }

    /// <summary>Limits approximate trimming work. Requires a threshold and Redis 6.2+; zero disables the limit.</summary>
    public long? Limit
    {
        get; init;
    }

    /// <summary>Redis 8.2+ reference handling when trimming. Null preserves the legacy wire format.</summary>
    public RespireStreamReferencePolicy? ReferencePolicy
    {
        get; init;
    }

    /// <summary>Redis 8.6+ producer deduplication. Requires an automatically generated entry ID; null omits it.</summary>
    public RespireStreamIdempotency? Idempotency
    {
        get; init;
    }

    /// <summary>Gets whether trimming may be approximate. Defaults to true.</summary>
    /// <remarks>Unlike XADD, <see cref="RespireStreamTrimOptions.Approximate"/> defaults to false for XTRIM.</remarks>
    public bool ApproximateTrim
    {
        get => _approximateTrim ?? true;
        init => _approximateTrim = value;
    }

    /// <summary>Gets whether Redis may create the stream when it does not exist. Defaults to true.</summary>
    public bool CreateStream
    {
        get => _createStream ?? true;
        init => _createStream = value;
    }

    internal RespireStreamTrimOptions ToTrimOptions() => new()
    {
        MaxLength = MaxLength,
        MinId = MinId,
        Approximate = ApproximateTrim,
        Limit = Limit,
        ReferencePolicy = ReferencePolicy,
    };

    /// <inheritdoc/>
    public bool Equals(RespireStreamAddOptions other)
        => Id == other.Id
           && MaxLength == other.MaxLength
           && MinId == other.MinId
           && Limit == other.Limit
           && ReferencePolicy == other.ReferencePolicy
           && Idempotency == other.Idempotency
           && ApproximateTrim == other.ApproximateTrim
           && CreateStream == other.CreateStream;

    /// <inheritdoc/>
    public override int GetHashCode()
        => HashCode.Combine(Id, MaxLength, MinId, Limit, ReferencePolicy, Idempotency, ApproximateTrim, CreateStream);
}

/// <summary>
/// Stream commands. Collection cardinality uses <see cref="CountAsync"/>. Group reading is
/// exposed as an endless async stream of entries.
/// </summary>
public partial interface IRespireStreamCommands
{
    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<RespireStreamId> AddAsync(RespireKey key, (string Field, RespireValue Value) field, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<RespireStreamId?> AddAsync(RespireKey key, RespireStreamAddOptions options, (string Field, RespireValue Value) field, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<long> RemoveAsync(RespireKey key, RespireStreamId ids, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<long> AcknowledgeAsync(RespireKey key, string group, RespireStreamId ids, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<RespireStreamEntry[]> ClaimAsync(RespireKey key, string group, string consumer, TimeSpan minIdle, RespireStreamId ids, CancellationToken cancellationToken);

    /// <summary>Appends an entry (id auto-generated) and returns its id. Redis: XADD.</summary>
    ValueTask<RespireStreamId> AddAsync(RespireKey key, params ReadOnlySpan<(string Field, RespireValue Value)> fields);

    /// <summary>Appends an entry (id auto-generated) and returns its id. Redis: XADD.</summary>
    ValueTask<RespireStreamId> AddAsync(
        RespireKey key,
        ReadOnlySpan<(string Field, RespireValue Value)> fields,
        CancellationToken cancellationToken);

    /// <summary>
    /// Appends an entry using id, trimming, and creation options; returns null when creation is
    /// disabled and the stream is absent. Redis: XADD.
    /// </summary>
    ValueTask<RespireStreamId?> AddAsync(
        RespireKey key,
        RespireStreamAddOptions options,
        params ReadOnlySpan<(string Field, RespireValue Value)> fields);

    /// <summary>
    /// Appends an entry using id, trimming, and creation options; returns null when creation is
    /// disabled and the stream is absent. Redis: XADD.
    /// </summary>
    ValueTask<RespireStreamId?> AddAsync(
        RespireKey key,
        RespireStreamAddOptions options,
        ReadOnlySpan<(string Field, RespireValue Value)> fields,
        CancellationToken cancellationToken);

    /// <summary>Number of entries. Redis: XLEN.</summary>
    ValueTask<long> CountAsync(RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>Entries in an inclusive id range, optionally newest first. Redis: XRANGE or XREVRANGE.</summary>
    ValueTask<RespireStreamEntry[]> RangeAsync(
        RespireKey key,
        RespireStreamId? start = null,
        RespireStreamId? end = null,
        int? count = null,
        bool descending = false,
        CancellationToken cancellationToken = default);

    /// <summary>Removes stream entries; returns the number removed. Redis: XDEL.</summary>
    ValueTask<long> RemoveAsync(RespireKey key, params ReadOnlySpan<RespireStreamId> ids);

    /// <summary>Removes stream entries; returns the number removed. Redis: XDEL.</summary>
    ValueTask<long> RemoveAsync(
        RespireKey key, ReadOnlySpan<RespireStreamId> ids, CancellationToken cancellationToken);

    /// <summary>Trims a stream by maximum length; returns the number removed. Redis: XTRIM MAXLEN.</summary>
    ValueTask<long> TrimByMaxLengthAsync(
        RespireKey key,
        long maxLength,
        bool approximate = false,
        CancellationToken cancellationToken = default);

    /// <summary>Trims by MAXLEN or MINID; returns the number removed. Redis: XTRIM.</summary>
    ValueTask<long> TrimAsync(RespireKey key, RespireStreamTrimOptions options, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a consumer group (and, by default, the stream itself if missing). Returns false
    /// when the group already exists. Redis: XGROUP CREATE.
    /// </summary>
    ValueTask<bool> CreateGroupAsync(
        RespireKey key,
        string group,
        RespireStreamId? startAt = null,
        bool createStream = true,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes a consumer group; returns false when it did not exist. Redis: XGROUP DESTROY.</summary>
    ValueTask<bool> DeleteGroupAsync(RespireKey key, string group, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a consumer in an existing group; returns false when the consumer already exists.
    /// Redis 6.2+: XGROUP CREATECONSUMER.
    /// </summary>
    /// <remarks>Immediate-only administration; not exposed by batches or transactions.</remarks>
    ValueTask<bool> CreateConsumerAsync(
        RespireKey key,
        string group,
        string consumer,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets an existing stream's last-generated id (Redis 5.0+: XSETID).
    /// Optional entries-added and maximum-deleted-id metadata require Redis 7.0+.
    /// This advanced restoration operation does not add entries or move consumer groups.
    /// Redis validates ids and their consistency with the existing stream.
    /// </summary>
    /// <remarks>Redis defines XSETID as an internal replication command. Use it only for deliberate stream
    /// restoration, not normal production. Immediate-only; not exposed by batches or transactions.</remarks>
    ValueTask SetLastIdAsync(
        RespireKey key,
        RespireStreamId lastId,
        long? entriesAdded = null,
        RespireStreamId? maxDeletedId = null,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes a consumer from a group; returns its pending entry count. Redis: XGROUP DELCONSUMER.</summary>
    ValueTask<long> DeleteConsumerAsync(
        RespireKey key,
        string group,
        string consumer,
        CancellationToken cancellationToken = default);

    /// <summary>Sets a consumer group's last delivered id. Redis: XGROUP SETID.</summary>
    ValueTask SetGroupPositionAsync(
        RespireKey key,
        string group,
        RespireStreamId id,
        long? entriesRead = null,
        CancellationToken cancellationToken = default);

    /// <summary>Acknowledges entries; returns how many were newly acknowledged. Redis: XACK.</summary>
    ValueTask<long> AcknowledgeAsync(RespireKey key, string group, params ReadOnlySpan<RespireStreamId> ids);

    /// <summary>Acknowledges entries; returns how many were newly acknowledged. Redis: XACK.</summary>
    ValueTask<long> AcknowledgeAsync(
        RespireKey key, string group, ReadOnlySpan<RespireStreamId> ids, CancellationToken cancellationToken);

    /// <summary>Summarizes pending entries for a group. Redis: XPENDING.</summary>
    ValueTask<RespireStreamPendingSummary> PendingSummaryAsync(
        RespireKey key,
        string group,
        CancellationToken cancellationToken = default);

    /// <summary>Returns pending entries in an inclusive id range. Redis: XPENDING range form.</summary>
    ValueTask<RespireStreamPendingEntry[]> PendingAsync(
        RespireKey key,
        string group,
        RespireStreamId? start = null,
        RespireStreamId? end = null,
        int count = RespireStreamPendingOptions.DefaultCount,
        string? consumer = null,
        CancellationToken cancellationToken = default);

    /// <summary>Claims pending entries by id for a consumer. Redis: XCLAIM.</summary>
    ValueTask<RespireStreamEntry[]> ClaimAsync(
        RespireKey key,
        string group,
        string consumer,
        TimeSpan minIdle,
        params ReadOnlySpan<RespireStreamId> ids);

    /// <summary>Claims pending entries by id for a consumer. Redis: XCLAIM.</summary>
    ValueTask<RespireStreamEntry[]> ClaimAsync(
        RespireKey key,
        string group,
        string consumer,
        TimeSpan minIdle,
        ReadOnlySpan<RespireStreamId> ids,
        CancellationToken cancellationToken);

    /// <summary>Scans and claims idle pending entries for a consumer. Redis: XAUTOCLAIM.</summary>
    ValueTask<RespireStreamClaimResult> ClaimPendingAsync(
        RespireKey key,
        string group,
        string consumer,
        TimeSpan minIdle,
        RespireStreamId? start = null,
        int count = 100,
        CancellationToken cancellationToken = default);

    /// <summary>Returns stream metadata. Redis: XINFO STREAM.</summary>
    ValueTask<RespireStreamInfo> InfoAsync(
        RespireKey key,
        CancellationToken cancellationToken = default);

    /// <summary>Returns consumer group metadata for a stream. Redis: XINFO GROUPS.</summary>
    ValueTask<RespireStreamGroupInfo[]> GroupInfoAsync(
        RespireKey key,
        CancellationToken cancellationToken = default);

    /// <summary>Returns consumer metadata for a stream group. Redis: XINFO CONSUMERS.</summary>
    ValueTask<RespireStreamConsumerInfo[]> ConsumerInfoAsync(
        RespireKey key,
        string group,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Continuously reads new entries for a consumer group:
    /// <c>await foreach (var entry in client.Streams.ReadGroupAsync(...))</c>. Blocks server-side
    /// between deliveries on a dedicated pooled connection (never stalling other traffic) and
    /// ends only via the cancellation token. Call <see cref="RespireStreamEntry.AckAsync"/> after
    /// processing each entry. Redis: XREADGROUP.
    /// </summary>
    IAsyncEnumerable<RespireStreamEntry> ReadGroupAsync(
        RespireKey key, string group, string consumer, int batchSize = 64, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replays this consumer's pending entries from an explicit id, or continuously reads new
    /// entries when <paramref name="startAt"/> is null. Redis: XREADGROUP.
    /// </summary>
    IAsyncEnumerable<RespireStreamEntry> ReadGroupAsync(
        RespireKey key, string group, string consumer, RespireStreamId? startAt,
        int batchSize = 64, CancellationToken cancellationToken = default);
}

internal sealed partial class StreamCommands(RespireClient client) : IRespireStreamCommands
{
    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<RespireStreamId> AddAsync(RespireKey key, (string Field, RespireValue Value) field, CancellationToken cancellationToken)
        => AddAsync(key, [field], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<RespireStreamId?> AddAsync(RespireKey key, RespireStreamAddOptions options, (string Field, RespireValue Value) field, CancellationToken cancellationToken)
        => AddAsync(key, options, [field], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<long> RemoveAsync(RespireKey key, RespireStreamId ids, CancellationToken cancellationToken)
        => RemoveAsync(key, [ids], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<long> AcknowledgeAsync(RespireKey key, string group, RespireStreamId ids, CancellationToken cancellationToken)
        => AcknowledgeAsync(key, group, [ids], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<RespireStreamEntry[]> ClaimAsync(RespireKey key, string group, string consumer, TimeSpan minIdle, RespireStreamId ids, CancellationToken cancellationToken)
        => ClaimAsync(key, group, consumer, minIdle, [ids], cancellationToken);

    private static readonly TimeSpan BlockInterval = TimeSpan.FromSeconds(5);
    private static readonly Verb XDel = new("XDEL");
    internal static readonly Verb XTrim = new("XTRIM");
    private static readonly Verb XGroupDestroy = new("XGROUP DESTROY");
    private static readonly Verb XGroupDelConsumer = new("XGROUP DELCONSUMER");
    private static readonly Verb XGroupCreateConsumer = new("XGROUP CREATECONSUMER");
    private static readonly Verb XSetId = new("XSETID");
    private static readonly Verb XGroupSetId = new("XGROUP SETID");
    private static readonly Verb XPending = new("XPENDING");
    private static readonly Verb XClaim = new("XCLAIM");
    private static readonly Verb XAutoClaim = new("XAUTOCLAIM");
    private static readonly Verb XInfoStream = new("XINFO STREAM");
    private static readonly Verb XInfoGroups = new("XINFO GROUPS");
    private static readonly Verb XInfoConsumers = new("XINFO CONSUMERS");

    public ValueTask<RespireStreamId> AddAsync(RespireKey key, params ReadOnlySpan<(string Field, RespireValue Value)> fields)
        => AddRequiredAsync(key, fields, CancellationToken.None);

    public ValueTask<RespireStreamId> AddAsync(
        RespireKey key,
        ReadOnlySpan<(string Field, RespireValue Value)> fields,
        CancellationToken cancellationToken)
        => AddRequiredAsync(key, fields, cancellationToken);

    public ValueTask<RespireStreamId?> AddAsync(
        RespireKey key,
        RespireStreamAddOptions options,
        params ReadOnlySpan<(string Field, RespireValue Value)> fields)
        => AddAsync(key, options, fields, CancellationToken.None);

    public ValueTask<RespireStreamId?> AddAsync(
        RespireKey key,
        RespireStreamAddOptions options,
        ReadOnlySpan<(string Field, RespireValue Value)> fields,
        CancellationToken cancellationToken)
    {
        if (!TryAttachIdempotency(in options, out var attached))
        {
            return AddOptionalAsync(BuildAddCommand(client, key, options, fields), cancellationToken);
        }

        var owner = DispatchResponseSource<RespireStreamId?>.Start();

        try
        {
            var arguments = BuildAddArguments(attached, fields, snapshotValues: true, out var idempotencyOffset);
            return owner.Attach(AddIdempotentAsync(client.Key(in key).Snapshot(), arguments, idempotencyOffset, attached.Idempotency!.ArgumentCount,
                cancellationToken, owner.Observation));
        }
        catch (Exception error)
        {
            owner.Fail(error);
            throw;
        }
    }

    private ValueTask<RespireStreamId> AddRequiredAsync(RespireKey key,
        ReadOnlySpan<(string Field, RespireValue Value)> fields, CancellationToken cancellationToken)
    {
        if (!TryAttachIdempotency(default, out var attached))
        {
            return AddRequiredAsync(BuildAddCommand(client, key, default, fields), cancellationToken);
        }

        var owner = DispatchResponseSource<RespireStreamId>.Start();

        try
        {
            var arguments = BuildAddArguments(attached, fields, snapshotValues: true, out var idempotencyOffset);
            return owner.Attach(AddRequiredIdempotentAsync(client.Key(in key).Snapshot(), arguments, idempotencyOffset, attached.Idempotency!.ArgumentCount,
                cancellationToken, owner.Observation));
        }
        catch (Exception error)
        {
            owner.Fail(error);
            throw;
        }
    }

    // Retry-enabled clients attach a fresh message identity under the client's producer unless the
    // caller chose idempotency or an explicit entry ID.
    private bool TryAttachIdempotency(in RespireStreamAddOptions options, out RespireStreamAddOptions attached)
    {
        attached = options;

        if (options.Idempotency is not null || options.Id is { } id && id.Value != "*"
            || !client.Core.TryGetStreamProducerId(out var producerId))
        {
            return false;
        }

        var messageId = new byte[16];
        _ = Guid.NewGuid().TryWriteBytes(messageId);
        attached = options with { Idempotency = RespireStreamIdempotency.Owned(producerId, messageId) };
        return true;
    }

    // Only configured clients enter a hook wrapper. Internal retries/fallback explicitly borrow
    // this scope; application calls from callbacks still enter their own public boundary.
    private ValueTask<RespireStreamId> AddRequiredIdempotentAsync(RespireValue key, RespireValue[] arguments,
        int idempotencyOffset, int idempotencyArgumentCount, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "XADD", cancellationToken,
                (Commands: this, Key: key, Arguments: arguments, Offset: idempotencyOffset,
                    Count: idempotencyArgumentCount, Token: cancellationToken, Observation: observation),
                static s => s.Commands.AddRequiredIdempotentCoreAsync(s.Key, s.Arguments, s.Offset, s.Count, s.Token, s.Observation))
            : AddRequiredIdempotentCoreAsync(key, arguments, idempotencyOffset, idempotencyArgumentCount, cancellationToken, observation);

    private ValueTask<RespireStreamId?> AddIdempotentAsync(RespireValue key, RespireValue[] arguments,
        int idempotencyOffset, int idempotencyArgumentCount, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "XADD", cancellationToken,
                (Commands: this, Key: key, Arguments: arguments, Offset: idempotencyOffset,
                    Count: idempotencyArgumentCount, Token: cancellationToken, Observation: observation),
                static s => s.Commands.AddIdempotentCoreAsync(s.Key, s.Arguments, s.Offset, s.Count, s.Token, s.Observation))
            : AddIdempotentCoreAsync(key, arguments, idempotencyOffset, idempotencyArgumentCount, cancellationToken, observation);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask<RespireStreamId> AddRequiredIdempotentCoreAsync(RespireValue key, RespireValue[] arguments,
        int idempotencyOffset, int idempotencyArgumentCount, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => await AddIdempotentCoreAsync(key, arguments, idempotencyOffset, idempotencyArgumentCount, cancellationToken, observation).ConfigureAwait(false)
            ?? throw new RespireProtocolException("XADD returned null without NOMKSTREAM.");

    // The key and arguments are snapshots, so the fallback can rebuild ordinary XADD after an await.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask<RespireStreamId?> AddIdempotentCoreAsync(RespireValue key, RespireValue[] arguments,
        int idempotencyOffset, int idempotencyArgumentCount, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // One AddAsync owns one command timeout, so the legacy fallback spends only what the probe left.
        var deadline = LogicalCommandRetry.CreateDeadline(client.Core.Options.CommandTimeout);
        string? id;

        try
        {
            id = await client.StringOrNullUnhookedAsync("XADD", new Cmd1N(Verbs.XAddIdempotent, key, arguments),
                cancellationToken, observation).ConfigureAwait(false);
        }
        catch (RespireServerException error) when (error.Message == "ERR Invalid stream ID specified as stream command argument")
        {
            // Servers before Redis 8.6 parse IDMP as an invalid entry ID and reject XADD before
            // executing it. Ordinary XADD keeps its conservative accumulating retry category.
            // All caller-supplied trim IDs are validated, and our entry ID is always *, so this
            // specific parse error identifies unsupported IDMP. Other errors must reach the caller.
            // Never cache capability: the next call or retry can reach a different server version.
            observation.Handled(error);
            var plain = new RespireValue[arguments.Length - idempotencyArgumentCount];
            arguments.AsSpan(0, idempotencyOffset).CopyTo(plain);
            arguments.AsSpan(idempotencyOffset + idempotencyArgumentCount).CopyTo(plain.AsSpan(idempotencyOffset));
            id = await AddWithinDeadlineAsync(new Cmd1N(Verbs.XAdd, key, plain), deadline, cancellationToken, observation)
                .ConfigureAwait(false);
        }

        return id is null ? default(RespireStreamId?) : new RespireStreamId(id);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask<string?> AddWithinDeadlineAsync(Cmd1N command, CommandDeadline deadline,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        if (!deadline.IsSet)
        {
            return await client.StringOrNullUnhookedAsync("XADD", command, cancellationToken, observation).ConfigureAwait(false);
        }

        var commandTimeout = client.Core.Options.CommandTimeout!.Value;

        if (deadline.RemainingMilliseconds == 0)
        {
            throw new RespireTimeoutException("XADD", commandTimeout);
        }

        using IDisposable? timeout = CommandTimeoutCancellation.CreateForDeadline(cancellationToken, deadline, out CancellationToken token);

        try
        {
            return await client.StringOrNullUnhookedAsync("XADD", command, token, observation).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (RespireConnection.IsDeadlineCancellation(error, token, cancellationToken))
        {
            throw new RespireTimeoutException("XADD", commandTimeout, error, RespireTimeoutDiagnostics.Capture());
        }
        catch (OperationCanceledException error) when (CommandTimeoutCancellation.IsFromLinkedToken(error, cancellationToken, token))
        {
            throw new OperationCanceledException(error.Message, error, cancellationToken);
        }
    }

    internal static Cmd1N BuildAddCommand(
        RespireClient client, RespireKey key,
        RespireStreamAddOptions options,
        ReadOnlySpan<(string Field, RespireValue Value)> fields,
        bool snapshotValues = false)
        => new(options.Idempotency is null ? Verbs.XAdd : Verbs.XAddIdempotent, client.Key(in key),
            BuildAddArguments(options, fields, snapshotValues, out _));

    private static RespireValue[] BuildAddArguments(
        RespireStreamAddOptions options,
        ReadOnlySpan<(string Field, RespireValue Value)> fields,
        bool snapshotValues,
        out int idempotencyOffset)
    {
        var trim = options.ToTrimOptions();

        if (options.Idempotency is not null && options.Id is { } explicitId && explicitId.Value != "*")
        {
            throw new ArgumentException("Idempotency requires an automatically generated entry ID (*).", nameof(options));
        }

        var optionCount = (options.CreateStream ? 0 : 1) + (options.Idempotency?.ArgumentCount ?? 0)
            + trim.ValidateAndCountArguments(requireThreshold: false, nameof(options));
        var args = new RespireValue[optionCount + 1 + fields.Length * 2];
        var offset = 0;

        if (!options.CreateStream)
        {
            args[offset++] = "NOMKSTREAM";
        }

        offset += trim.CopyArgumentsTo(args.AsSpan(offset));
        idempotencyOffset = offset;

        if (options.Idempotency is { } idempotency)
        {
            offset += idempotency.CopyArgumentsTo(args.AsSpan(offset));
        }

        args[offset++] = options.Id?.Value ?? "*";

        for (var i = 0; i < fields.Length; i++)
        {
            args[offset + i * 2] = fields[i].Field;
            args[offset + i * 2 + 1] = snapshotValues ? fields[i].Value.Snapshot() : fields[i].Value;
        }

        return args;
    }

    private ValueTask<RespireStreamId> AddRequiredAsync(Cmd1N command, CancellationToken cancellationToken)
        => client.Core.Options.CommandHook is not null
            ? client.ConvertResponseAsync("XADD", command, cancellationToken, 0,
                static (int _, in RespValue reply) => new RespireStreamId(ResponseReader.String(in reply)))
            : AddRequiredCoreAsync(command, cancellationToken);

    private ValueTask<RespireStreamId?> AddOptionalAsync(Cmd1N command, CancellationToken cancellationToken)
        => client.Core.Options.CommandHook is not null
            ? client.ConvertResponseAsync("XADD", command, cancellationToken, 0,
                static (int _, in RespValue reply) => ResponseReader.StringOrNull(in reply) is { } id
                    ? new RespireStreamId(id) : default(RespireStreamId?))
            : AddOptionalCoreAsync(command, cancellationToken);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask<RespireStreamId> AddRequiredCoreAsync(Cmd1N command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new(await client.StringAsync("XADD", command, cancellationToken).ConfigureAwait(false));
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask<RespireStreamId?> AddOptionalCoreAsync(Cmd1N command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = await client.StringOrNullAsync("XADD", command, cancellationToken).ConfigureAwait(false);
        return id is null ? default(RespireStreamId?) : new RespireStreamId(id);
    }

    public ValueTask<long> CountAsync(RespireKey key, CancellationToken cancellationToken = default)
        => client.IntegerAsync("XLEN", new Cmd1(Verbs.XLen, client.Key(in key)), cancellationToken);

    public ValueTask<RespireStreamEntry[]> RangeAsync(
        RespireKey key, RespireStreamId? start = null, RespireStreamId? end = null, int? count = null,
        bool descending = false, CancellationToken cancellationToken = default)
    {
        var (from, to) = RangeBounds(start, end, descending);
        var operation = descending ? "XREVRANGE" : "XRANGE";
        var verb = descending ? Verbs.XRevRange : Verbs.XRange;
        return count is { } take
            ? client.ConvertResponseAsync(
                operation, new Cmd5(verb, client.Key(in key), from, to, "COUNT", take), cancellationToken, this,
                static (StreamCommands _, in RespValue value) =>
                    ParseEntries(in value, client: null, resolvedKey: default, group: null))
            : client.ConvertResponseAsync(
                operation, new Cmd3(verb, client.Key(in key), from, to), cancellationToken, this,
                static (StreamCommands _, in RespValue value) =>
                    ParseEntries(in value, client: null, resolvedKey: default, group: null));
    }

    internal static (string From, string To) RangeBounds(RespireStreamId? start, RespireStreamId? end, bool descending)
        => ((descending ? end ?? RespireStreamId.Max : start ?? RespireStreamId.Min).Value,
            (descending ? start ?? RespireStreamId.Min : end ?? RespireStreamId.Max).Value);

    public ValueTask<long> RemoveAsync(RespireKey key, params ReadOnlySpan<RespireStreamId> ids)
        => RemoveAsync(key, ids, CancellationToken.None);

    public ValueTask<long> RemoveAsync(
        RespireKey key, ReadOnlySpan<RespireStreamId> ids, CancellationToken cancellationToken)
        => client.IntegerAsync("XDEL", BuildRemoveCommand(client, key, ids), cancellationToken);

    internal static Cmd1N BuildRemoveCommand(RespireClient client, RespireKey key, ReadOnlySpan<RespireStreamId> ids)
    {
        RequireIds(ids);
        var args = new RespireValue[ids.Length];

        for (var i = 0; i < ids.Length; i++)
        {
            args[i] = ids[i].Value;
        }

        return new Cmd1N(XDel, client.Key(in key), args);
    }

    public ValueTask<long> TrimByMaxLengthAsync(
        RespireKey key,
        long maxLength,
        bool approximate = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxLength);
        return approximate
            ? client.IntegerAsync(
                "XTRIM", new Cmd4(XTrim, client.Key(in key), "MAXLEN", "~", maxLength), cancellationToken)
            : client.IntegerAsync(
                "XTRIM", new Cmd3(XTrim, client.Key(in key), "MAXLEN", maxLength), cancellationToken);
    }

    public ValueTask<long> TrimAsync(RespireKey key, RespireStreamTrimOptions options, CancellationToken cancellationToken = default)
        => client.IntegerAsync("XTRIM", BuildTrimCommand(client, key, options), cancellationToken);

    internal static Cmd1N BuildTrimCommand(RespireClient client, RespireKey key, RespireStreamTrimOptions options)
    {
        var args = new RespireValue[options.ValidateAndCountArguments(requireThreshold: true, nameof(options))];
        options.CopyArgumentsTo(args);
        return new Cmd1N(XTrim, client.Key(in key), args);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    public async ValueTask<bool> CreateGroupAsync(
        RespireKey key, string group, RespireStreamId? startAt = null, bool createStream = true,
        CancellationToken cancellationToken = default)
    {
        var from = (startAt ?? RespireStreamId.New).Value;

        if (client.Core.Options.CommandHook is { } hook)
        {
            // Construct before admission; BUSYGROUP reduction belongs inside the scope.
            return createStream
                ? await CreateGroupHookedAsync(hook,
                    new Cmd4(Verbs.XGroupCreate, client.Key(in key), group, from, "MKSTREAM"), cancellationToken).ConfigureAwait(false)
                : await CreateGroupHookedAsync(hook,
                    new Cmd3(Verbs.XGroupCreate, client.Key(in key), group, from), cancellationToken).ConfigureAwait(false);
        }

        try
        {
            if (createStream)
            {
                await client.OkAsync(
                    "XGROUP CREATE", new Cmd4(Verbs.XGroupCreate, client.Key(in key), group, from, "MKSTREAM"),
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await client.OkAsync(
                    "XGROUP CREATE", new Cmd3(Verbs.XGroupCreate, client.Key(in key), group, from), cancellationToken)
                    .ConfigureAwait(false);
            }

            return true;
        }
        catch (RespireServerException ex) when (ex.Code == RespireErrorCodes.BusyGroup)
        {
            return false;
        }
    }

    private ValueTask<bool> CreateGroupHookedAsync<TCommand>(RespireCommandHook hook, TCommand command, CancellationToken token)
        where TCommand : struct, IRespCommand
        => CommandHookScope.RunObservedAsync(hook, "XGROUP CREATE", token,
            (Owner: this, Command: command, Token: token),
            static (s, observation) => s.Owner.CreateGroupUnhookedAsync(s.Command, s.Token, observation));

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask<bool> CreateGroupUnhookedAsync<TCommand>(TCommand command, CancellationToken token,
        RespireTelemetry.ErrorObservation observation) where TCommand : struct, IRespCommand
    {
        try
        {
            _ = await client.ConvertResponseUnhookedAsync("XGROUP CREATE", command, token, this,
                static (StreamCommands _, in RespValue value) => ResponseReader.Ok(in value),
                observation: observation).ConfigureAwait(false);
            return true;
        }
        catch (RespireServerException error) when (error.Code == RespireErrorCodes.BusyGroup)
        {
            observation.Handled(error);
            return false;
        }
    }

    public ValueTask<bool> DeleteGroupAsync(
        RespireKey key,
        string group,
        CancellationToken cancellationToken = default)
        => client.FlagAsync(
            "XGROUP DESTROY", new Cmd2(XGroupDestroy, client.Key(in key), group), cancellationToken);

    public ValueTask<bool> CreateConsumerAsync(
        RespireKey key,
        string group,
        string consumer,
        CancellationToken cancellationToken = default)
    {
        if (client.Core.Options.CommandHook is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return client.FlagAsync(
            "XGROUP CREATECONSUMER", new Cmd3(XGroupCreateConsumer, client.Key(in key), group, consumer),
            cancellationToken);
    }

    public ValueTask SetLastIdAsync(
        RespireKey key,
        RespireStreamId lastId,
        long? entriesAdded = null,
        RespireStreamId? maxDeletedId = null,
        CancellationToken cancellationToken = default)
    {
        if (entriesAdded is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entriesAdded), "Entries added must be non-negative.");
        }

        if (client.Core.Options.CommandHook is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (entriesAdded is { } added && maxDeletedId is { } deleted)
        {
            return client.OkAsync("XSETID", new Cmd2N(XSetId, client.Key(in key), lastId.Value,
                ["ENTRIESADDED", added, "MAXDELETEDID", deleted.Value]), cancellationToken);
        }

        if (entriesAdded is { } count)
        {
            return client.OkAsync("XSETID", new Cmd4(XSetId, client.Key(in key), lastId.Value,
                "ENTRIESADDED", count), cancellationToken);
        }

        if (maxDeletedId is { } maximum)
        {
            return client.OkAsync("XSETID", new Cmd4(XSetId, client.Key(in key), lastId.Value,
                "MAXDELETEDID", maximum.Value), cancellationToken);
        }

        return client.OkAsync("XSETID", new Cmd2(XSetId, client.Key(in key), lastId.Value), cancellationToken);
    }

    public ValueTask<long> DeleteConsumerAsync(
        RespireKey key,
        string group,
        string consumer,
        CancellationToken cancellationToken = default)
        => client.IntegerAsync(
            "XGROUP DELCONSUMER", new Cmd3(XGroupDelConsumer, client.Key(in key), group, consumer),
            cancellationToken);

    public ValueTask SetGroupPositionAsync(
        RespireKey key,
        string group,
        RespireStreamId id,
        long? entriesRead = null,
        CancellationToken cancellationToken = default)
    {
        if (entriesRead is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entriesRead), "Entries read must be non-negative.");
        }

        if (entriesRead is { } read)
        {
            return client.OkAsync(
                "XGROUP SETID",
                new Cmd5(XGroupSetId, client.Key(in key), group, id.Value, "ENTRIESREAD", read),
                cancellationToken);
        }

        return client.OkAsync(
            "XGROUP SETID",
            new Cmd3(XGroupSetId, client.Key(in key), group, id.Value),
            cancellationToken);
    }

    public ValueTask<long> AcknowledgeAsync(RespireKey key, string group, params ReadOnlySpan<RespireStreamId> ids)
        => AcknowledgeAsync(key, group, ids, CancellationToken.None);

    public ValueTask<long> AcknowledgeAsync(
        RespireKey key, string group, ReadOnlySpan<RespireStreamId> ids, CancellationToken cancellationToken)
        => client.IntegerAsync("XACK", BuildAcknowledgeCommand(client, key, group, ids), cancellationToken);

    internal static Cmd2N BuildAcknowledgeCommand(
        RespireClient client, RespireKey key, string group, ReadOnlySpan<RespireStreamId> ids)
    {
        var args = new RespireValue[ids.Length];

        for (var i = 0; i < ids.Length; i++)
        {
            args[i] = ids[i].Value;
        }

        return new Cmd2N(Verbs.XAck, client.Key(in key), group, args);
    }

    public ValueTask<RespireStreamPendingSummary> PendingSummaryAsync(
        RespireKey key,
        string group,
        CancellationToken cancellationToken = default)
        => client.ConvertResponseAsync(
            "XPENDING", new Cmd2(XPending, client.Key(in key), group), cancellationToken, this,
            static (StreamCommands _, in RespValue value) => ParsePendingSummary(in value));

    public ValueTask<RespireStreamPendingEntry[]> PendingAsync(
        RespireKey key,
        string group,
        RespireStreamId? start = null,
        RespireStreamId? end = null,
        int count = RespireStreamPendingOptions.DefaultCount,
        string? consumer = null,
        CancellationToken cancellationToken = default)
        => PendingAsync(new RespireStreamPendingOptions { Start = start, End = end, Count = count, Consumer = consumer },
            key, group, cancellationToken);

    public ValueTask<RespireStreamEntry[]> ClaimAsync(
        RespireKey key,
        string group,
        string consumer,
        TimeSpan minIdle,
        params ReadOnlySpan<RespireStreamId> ids)
        => ClaimAsync(key, group, consumer, minIdle, ids, CancellationToken.None);

    public ValueTask<RespireStreamEntry[]> ClaimAsync(
        RespireKey key,
        string group,
        string consumer,
        TimeSpan minIdle,
        ReadOnlySpan<RespireStreamId> ids,
        CancellationToken cancellationToken)
        => ClaimAsync(default, key, group, consumer, minIdle, ids, cancellationToken);

    private ValueTask<RespireStreamEntry[]> ClaimCoreAsync(
        Cmd1N command, RespireValue resolvedKey, string group, CancellationToken cancellationToken)
        => client.ConvertResponseAsync(
            "XCLAIM", command, cancellationToken, new StreamParseState(client, resolvedKey, group),
            static (StreamParseState state, in RespValue value) =>
                ParseEntries(in value, state.Client, state.ResolvedKey, state.Group));

    public ValueTask<RespireStreamClaimResult> ClaimPendingAsync(
        RespireKey key,
        string group,
        string consumer,
        TimeSpan minIdle,
        RespireStreamId? start = null,
        int count = 100,
        CancellationToken cancellationToken = default)
    {
        var resolvedKey = client.Key(in key);
        return client.ConvertResponseAsync(
            "XAUTOCLAIM",
            BuildAutoClaimCommand(resolvedKey, group, consumer, minIdle, start, count, justIds: false),
            cancellationToken,
            new StreamParseState(client, resolvedKey, group),
            static (StreamParseState state, in RespValue value) =>
                ParseClaimResult(in value, state.Client, state.ResolvedKey, state.Group));
    }

    public ValueTask<RespireStreamInfo> InfoAsync(
        RespireKey key,
        CancellationToken cancellationToken = default)
        => client.ConvertResponseAsync(
            "XINFO STREAM", new Cmd1(XInfoStream, client.Key(in key)), cancellationToken, this,
            static (StreamCommands _, in RespValue value) => ParseStreamInfo(in value));

    public ValueTask<RespireStreamGroupInfo[]> GroupInfoAsync(
        RespireKey key,
        CancellationToken cancellationToken = default)
        => client.ConvertResponseAsync(
            "XINFO GROUPS", new Cmd1(XInfoGroups, client.Key(in key)), cancellationToken, this,
            static (StreamCommands _, in RespValue value) => ParseGroupInfo(in value));

    public ValueTask<RespireStreamConsumerInfo[]> ConsumerInfoAsync(
        RespireKey key,
        string group,
        CancellationToken cancellationToken = default)
        => client.ConvertResponseAsync(
            "XINFO CONSUMERS", new Cmd2(XInfoConsumers, client.Key(in key), group), cancellationToken, this,
            static (StreamCommands _, in RespValue value) => ParseConsumerInfo(in value));

    public IAsyncEnumerable<RespireStreamEntry> ReadGroupAsync(
        RespireKey key, string group, string consumer, int batchSize = 64,
        CancellationToken cancellationToken = default)
        => ReadGroupAsync(key, group, consumer, startAt: null, batchSize, cancellationToken);

    public async IAsyncEnumerable<RespireStreamEntry> ReadGroupAsync(
        RespireKey key, string group, string consumer, RespireStreamId? startAt,
        int batchSize = 64,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        Exception? failure = null;

        try
        {
            RespireValue resolvedKey;

            try
            {
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
                resolvedKey = client.Key(in key);
            }
            catch (Exception error) { failure = error; throw; }

            var cursor = startAt ?? RespireStreamId.Beginning;
            // Admit an initially canceled call, but preserve quiet exit after a fetched batch.
            var admitFirstPage = client.Core.Options.CommandHook is not null;

            while (admitFirstPage || !cancellationToken.IsCancellationRequested)
            {
                admitFirstPage = false;
                RespireStreamEntry[] entries;

                try
                {
                    var state = (Commands: this, Key: resolvedKey, Group: group);

                    if (startAt is null)
                    {
                        entries = await client.ConvertBlockingResponseAsync("XREADGROUP",
                            new CmdN(Verbs.XReadGroup,
                            [
                                "GROUP", group, consumer, "COUNT", batchSize,
                                "BLOCK", (long)BlockInterval.TotalMilliseconds, "STREAMS", resolvedKey, ">",
                            ]), cancellationToken, state,
                            static ((StreamCommands Commands, RespireValue Key, string Group) state, in RespValue reply) =>
                                reply.IsNull ? [] : state.Commands.ParseReadReply(in reply, state.Key, state.Group),
                            owner.Observation).ConfigureAwait(false);
                    }
                    else
                    {
                        entries = await client.ConvertResponseAsync("XREADGROUP",
                            new CmdN(Verbs.XReadGroupReplay,
                            [
                                "GROUP", group, consumer, "COUNT", batchSize, "STREAMS", resolvedKey, cursor.Value,
                            ]), cancellationToken, state,
                            static ((StreamCommands Commands, RespireValue Key, string Group) state, in RespValue reply) =>
                                reply.IsNull ? [] : state.Commands.ParseReadReply(in reply, state.Key, state.Group),
                            observation: owner.Observation).ConfigureAwait(false);
                    }
                }
                catch (Exception error) { failure = error; throw; }

                if (entries.Length == 0 && startAt is not null)
                {
                    yield break;
                }

                foreach (var entry in entries)
                {
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    catch (Exception error)
                    {
                        failure = error;
                        throw;
                    }

                    yield return entry;
                }

                if (startAt is null)
                {
                    continue;
                }

                if (entries[^1].Id == cursor)
                {
                    yield break;
                }

                cursor = entries[^1].Id;
            }
        }
        finally { FinishReadIterator(owner, failure); }
    }

    /// <summary>XREADGROUP replies [[key, entries]] (RESP2 array) or {key: entries} (RESP3 map, pairs flattened).</summary>
    private RespireStreamEntry[] ParseReadReply(in RespValue reply, RespireValue resolvedKey, string group)
    {
        var streams = reply.AsArray();

        if (streams.Length == 0)
        {
            return [];
        }

        if (reply.Type == RespireDataType.Map)
        {
            // Flattened pairs: [key, entries, key, entries, …]; single stream requested.
            return ParseEntries(in streams[1], client, resolvedKey, group);
        }

        var streamPair = streams[0].AsArray();
        return ParseEntries(in streamPair[1], client, resolvedKey, group);
    }

    /// <summary>Entries are [id, [field, value, …]]; trimmed entries can carry a null field list.</summary>
    internal static RespireStreamEntry[] ParseEntries(
        in RespValue entriesValue, RespireClient? client, RespireValue resolvedKey, string? group)
    {
        var elements = entriesValue.AsArray();
        var entries = new RespireStreamEntry[elements.Length];

        for (var i = 0; i < elements.Length; i++)
        {
            entries[i] = ParseEntry(in elements[i], client, resolvedKey, group);
        }

        return entries;
    }

    private static RespireStreamClaimResult ParseClaimResult(
        in RespValue reply, RespireClient client, RespireValue resolvedKey, string group)
    {
        var values = reply.AsArray();
        var nextStart = values.Length > 0
            ? new RespireStreamId(values[0].AsString())
            : RespireStreamId.Beginning;
        var entries = values.Length > 1
            ? ParseEntries(in values[1], client, resolvedKey, group)
            : [];
        var deletedIds = values.Length > 2
            ? ParseStreamIds(in values[2])
            : [];
        return new RespireStreamClaimResult(nextStart, entries, deletedIds);
    }

    private readonly record struct StreamParseState(
        RespireClient Client,
        RespireValue ResolvedKey,
        string Group);

    private static RespireStreamId[] ParseStreamIds(in RespValue value)
    {
        var values = value.AsArray();
        var ids = new RespireStreamId[values.Length];

        for (var i = 0; i < values.Length; i++)
        {
            ids[i] = new RespireStreamId(values[i].AsString());
        }

        return ids;
    }

    private static RespireStreamEntry ParseEntry(
        in RespValue entryValue, RespireClient? client, RespireValue resolvedKey, string? group)
    {
        var entry = entryValue.AsArray();
        var id = new RespireStreamId(entry.Length > 0 ? entry[0].AsString() : string.Empty);
        KeyValuePair<string, byte[]>[] fields = [];

        if (entry.Length > 1 && !entry[1].IsNull)
        {
            var flat = entry[1].AsArray();
            fields = new KeyValuePair<string, byte[]>[flat.Length / 2];

            for (var f = 0; f < fields.Length; f++)
            {
                fields[f] = new KeyValuePair<string, byte[]>(
                    flat[f * 2].AsString(), flat[f * 2 + 1].AsSpan().ToArray());
            }
        }

        if (entry.Length == 3 || entry.Length > 4)
        {
            throw new RespireProtocolException("A stream entry must contain either two or four elements.");
        }

        return new RespireStreamEntry(id, fields, client, resolvedKey, group,
            entry.Length == 4 ? TimeSpan.FromMilliseconds(entry[2].AsInteger()) : null,
            entry.Length == 4 ? entry[3].AsInteger() : null);
    }

    private static RespireStreamEntry? ParseNullableEntry(in RespValue entryValue)
    {
        if (entryValue.IsNull || entryValue.AsArray().Length == 0)
        {
            return null;
        }

        return ParseEntry(in entryValue, client: null, resolvedKey: default, group: null);
    }

    private static RespireStreamPendingSummary ParsePendingSummary(in RespValue reply)
    {
        var values = reply.AsArray();

        if (values.Length == 0)
        {
            return new RespireStreamPendingSummary(0, null, null, []);
        }

        var consumers = values.Length > 3 && !values[3].IsNull
            ? ParsePendingConsumers(in values[3])
            : [];
        return new RespireStreamPendingSummary(
            ReadInteger(in values[0]),
            values.Length > 1 ? ReadNullableStreamId(in values[1]) : null,
            values.Length > 2 ? ReadNullableStreamId(in values[2]) : null,
            consumers);
    }

    private static RespireStreamConsumerPendingCount[] ParsePendingConsumers(in RespValue value)
    {
        var values = value.AsArray();
        var consumers = new RespireStreamConsumerPendingCount[values.Length];

        for (var i = 0; i < values.Length; i++)
        {
            var consumer = values[i].AsArray();
            consumers[i] = new RespireStreamConsumerPendingCount(
                consumer.Length > 0 ? consumer[0].AsString() : string.Empty,
                consumer.Length > 1 ? ReadInteger(in consumer[1]) : 0);
        }

        return consumers;
    }

    private static RespireStreamPendingEntry[] ParsePendingEntries(in RespValue reply)
    {
        var values = reply.AsArray();
        var pending = new RespireStreamPendingEntry[values.Length];

        for (var i = 0; i < values.Length; i++)
        {
            var item = values[i].AsArray();
            pending[i] = new RespireStreamPendingEntry(
                item.Length > 0 ? new RespireStreamId(item[0].AsString()) : default,
                item.Length > 1 ? item[1].AsString() : string.Empty,
                item.Length > 2 ? TimeSpan.FromMilliseconds(ReadInteger(in item[2])) : TimeSpan.Zero,
                item.Length > 3 ? ReadInteger(in item[3]) : 0);
        }

        return pending;
    }

    private static RespireStreamInfo ParseStreamInfo(in RespValue reply)
    {
        var values = reply.AsArray();
        var length = 0L;
        var radixTreeKeys = 0L;
        var radixTreeNodes = 0L;
        var groups = 0L;
        var lastGeneratedId = default(RespireStreamId);
        RespireStreamId? maxDeletedEntryId = null;
        long? entriesAdded = null;
        RespireStreamId? recordedFirstEntryId = null;
        RespireStreamEntry? firstEntry = null;
        RespireStreamEntry? lastEntry = null;

        for (var i = 0; i + 1 < values.Length; i += 2)
        {
            switch (values[i].AsString())
            {
                case "length":
                    length = ReadInteger(in values[i + 1]);
                    break;
                case "radix-tree-keys":
                    radixTreeKeys = ReadInteger(in values[i + 1]);
                    break;
                case "radix-tree-nodes":
                    radixTreeNodes = ReadInteger(in values[i + 1]);
                    break;
                case "groups":
                    groups = ReadInteger(in values[i + 1]);
                    break;
                case "last-generated-id":
                    lastGeneratedId = ReadStreamId(in values[i + 1]);
                    break;
                case "max-deleted-entry-id":
                    maxDeletedEntryId = ReadNullableStreamId(in values[i + 1]);
                    break;
                case "entries-added":
                    entriesAdded = ReadNullableInteger(in values[i + 1]);
                    break;
                case "recorded-first-entry-id":
                    recordedFirstEntryId = ReadNullableStreamId(in values[i + 1]);
                    break;
                case "first-entry":
                    firstEntry = ParseNullableEntry(in values[i + 1]);
                    break;
                case "last-entry":
                    lastEntry = ParseNullableEntry(in values[i + 1]);
                    break;
            }
        }

        return new RespireStreamInfo(
            length,
            radixTreeKeys,
            radixTreeNodes,
            groups,
            lastGeneratedId,
            maxDeletedEntryId,
            entriesAdded,
            recordedFirstEntryId,
            firstEntry,
            lastEntry);
    }

    private static RespireStreamGroupInfo[] ParseGroupInfo(in RespValue reply)
    {
        var values = reply.AsArray();
        var groups = new RespireStreamGroupInfo[values.Length];

        for (var i = 0; i < values.Length; i++)
        {
            var fields = values[i].AsArray();
            var name = string.Empty;
            var consumers = 0L;
            var pending = 0L;
            var lastDeliveredId = default(RespireStreamId);
            long? entriesRead = null;
            long? lag = null;

            for (var field = 0; field + 1 < fields.Length; field += 2)
            {
                switch (fields[field].AsString())
                {
                    case "name":
                        name = fields[field + 1].AsString();
                        break;
                    case "consumers":
                        consumers = ReadInteger(in fields[field + 1]);
                        break;
                    case "pending":
                        pending = ReadInteger(in fields[field + 1]);
                        break;
                    case "last-delivered-id":
                        lastDeliveredId = ReadStreamId(in fields[field + 1]);
                        break;
                    case "entries-read":
                        entriesRead = ReadNullableInteger(in fields[field + 1]);
                        break;
                    case "lag":
                        lag = ReadNullableInteger(in fields[field + 1]);
                        break;
                }
            }

            groups[i] = new RespireStreamGroupInfo(name, consumers, pending, lastDeliveredId, entriesRead, lag);
        }

        return groups;
    }

    private static RespireStreamConsumerInfo[] ParseConsumerInfo(in RespValue reply)
    {
        var values = reply.AsArray();
        var consumers = new RespireStreamConsumerInfo[values.Length];

        for (var i = 0; i < values.Length; i++)
        {
            var fields = values[i].AsArray();
            var name = string.Empty;
            var pending = 0L;
            var idle = TimeSpan.Zero;
            TimeSpan? inactive = null;

            for (var field = 0; field + 1 < fields.Length; field += 2)
            {
                switch (fields[field].AsString())
                {
                    case "name":
                        name = fields[field + 1].AsString();
                        break;
                    case "pending":
                        pending = ReadInteger(in fields[field + 1]);
                        break;
                    case "idle":
                        idle = TimeSpan.FromMilliseconds(ReadInteger(in fields[field + 1]));
                        break;
                    case "inactive":
                        // Redis replies -1 for a consumer that has never read or claimed an entry.
                        inactive = ReadNullableInteger(in fields[field + 1]) is { } milliseconds and >= 0
                            ? TimeSpan.FromMilliseconds(milliseconds)
                            : null;
                        break;
                }
            }

            consumers[i] = new RespireStreamConsumerInfo(name, pending, idle, inactive);
        }

        return consumers;
    }

    private static long ReadInteger(in RespValue value)
    {
        if (value.Type == RespireDataType.Integer)
        {
            return value.AsInteger();
        }

        var span = value.AsSpan();
        return Utf8Parser.TryParse(span, out long parsed, out var consumed) && consumed == span.Length
            ? parsed
            : 0;
    }

    private static long? ReadNullableInteger(in RespValue value) => value.IsNull ? null : ReadInteger(in value);

    private static RespireStreamId ReadStreamId(in RespValue value)
        => ReadNullableStreamId(in value) ?? default;

    private static RespireStreamId? ReadNullableStreamId(in RespValue value)
    {
        if (value.IsNull)
        {
            return null;
        }

        var id = value.AsString();
        return id.Length == 0 ? (RespireStreamId?)null : new RespireStreamId(id);
    }

    private static void RequireIds(ReadOnlySpan<RespireStreamId> ids)
    {
        if (ids.IsEmpty)
        {
            throw new ArgumentException("At least one stream id is required.", nameof(ids));
        }
    }

    internal static long CeilingMilliseconds(TimeSpan value)
    {
        // Callers validate durations. Divide before adding to avoid overflow at TimeSpan.MaxValue.
        return value.Ticks / TimeSpan.TicksPerMillisecond
            + (value.Ticks % TimeSpan.TicksPerMillisecond == 0 ? 0 : 1);
    }

    private static long ToMilliseconds(TimeSpan value, string parameterName)
    {
        if (value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(parameterName, "Minimum idle time must be non-negative.");
        }

        return (long)value.TotalMilliseconds;
    }
}
