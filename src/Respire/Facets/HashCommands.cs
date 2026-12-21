using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;
using Respire.Serialization;

namespace Respire;

/// <summary>
/// Hash (field → value map) commands. Collection cardinality uses <see cref="CountAsync"/>.
/// </summary>
public partial interface IRespireHashCommands
{
    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<long> SetAsync(RespireKey key, (string Field, RespireValue Value) field, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<string?[]> GetManyAsync(RespireKey key, string field, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<long> RemoveAsync(RespireKey key, string field, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(RespireKey key, string field, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(RespireKey key, RespireExpiryTimePrecision precision, string field, CancellationToken cancellationToken);

    /// <summary>Expiry state for one field, in milliseconds. Redis: HPTTL.</summary>
    ValueTask<RespireTtlResult> ExpiryAsync(RespireKey key, string field, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<RespireHashFieldExpiryResult[]> ExpireAsync(RespireKey key, RespireExpiry expiry, string field, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<RespireHashFieldExpiryResult[]> ExpireAsync(RespireKey key, RespireExpiry expiry, RespireExpireWhen when, string field, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<string?[]> GetAndRemoveAsync(RespireKey key, string field, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<string?[]> GetAndExpireAsync(RespireKey key, RespireExpiry expiry, string field, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<bool> SetExpireAsync(RespireKey key, RespireExpiry expiry, (string Field, RespireValue Value) field, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<bool> SetExpireAsync(RespireKey key, RespireExpiry expiry, RespireSetWhen when, (string Field, RespireValue Value) field, CancellationToken cancellationToken);

    /// <summary>Sets one field. Returns true when the field was newly created. Redis: HSET.</summary>
    ValueTask<bool> SetAsync(
        RespireKey key, string field, RespireValue value,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets one field. Returns true when an unconditional write creates the field, or when a
    /// conditional write is applied. Redis: HSET/HSETNX/HSETEX.
    /// </summary>
    ValueTask<bool> SetAsync(
        RespireKey key, string field, RespireValue value, RespireSetWhen when,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets one field to a serialized <typeparamref name="T"/>; the write partner of
    /// <see cref="GetAsync{T}"/>. Returns true when an unconditional write creates the field, or
    /// when a conditional write is applied. Redis: HSET/HSETNX/HSETEX.
    /// <para>
    /// Overload resolution mirrors <see cref="IRespireStringCommands.SetAsync{T}"/>:
    /// text and binary payloads have exact non-generic overloads; other inferred types pick
    /// this one. Specify the type argument explicitly to select the generic payload overload.
    /// The two write identical bytes for strings, byte payloads, numbers,
    /// and booleans. Boolean writes use Redis-native <c>1</c>/<c>0</c>; <see cref="GetAsync{T}"/>
    /// also reads <c>true</c>/<c>false</c> for compatibility with existing data.
    /// </para>
    /// </summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<bool> SetAsync<T>(
        RespireKey key, string field, T value,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Conditionally sets one field to a serialized <typeparamref name="T"/>. Redis:
    /// HSET/HSETNX/HSETEX.
    /// </summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<bool> SetAsync<T>(
        RespireKey key, string field, T value, RespireSetWhen when,
        CancellationToken cancellationToken = default);

    /// <summary>Sets many fields in one round trip; returns how many were newly created. Redis: HSET.</summary>
    ValueTask<long> SetAsync(RespireKey key, params ReadOnlySpan<(string Field, RespireValue Value)> fields);

    /// <summary>Sets many fields in one round trip; returns how many were newly created. Redis: HSET.</summary>
    ValueTask<long> SetAsync(
        RespireKey key,
        ReadOnlySpan<(string Field, RespireValue Value)> fields,
        CancellationToken cancellationToken);

    /// <summary>Gets a field as a string, or null when missing. Redis: HGET.</summary>
    ValueTask<string?> GetStringAsync(RespireKey key, string field, CancellationToken cancellationToken = default);

    /// <summary>Gets a field deserialized as <typeparamref name="T"/>. Redis: HGET.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<T?> GetAsync<T>(RespireKey key, string field, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a field deserialized as <typeparamref name="T"/>, reporting presence separately so a
    /// missing field is distinguishable from a stored <c>default(T)</c>. Redis: HGET.
    /// </summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<RespireGetResult<T>> TryGetAsync<T>(RespireKey key, string field, CancellationToken cancellationToken = default);

    /// <summary>Gets a field's raw bytes, or null when missing. Redis: HGET.</summary>
    ValueTask<byte[]?> GetBytesAsync(RespireKey key, string field, CancellationToken cancellationToken = default);

    /// <summary>Gets a binary field's raw bytes, or null when missing. Redis: HGET.</summary>
    ValueTask<byte[]?> GetBytesAsync(RespireKey key, RespireKey field, CancellationToken cancellationToken = default);

    /// <summary>Gets many fields in one round trip; missing fields yield null. Redis: HMGET.</summary>
    /// <remarks>With ClientSideCache.ReuseHashFields enabled, only uncached fields are fetched;
    /// hash invalidation evicts all fields. Cached and fetched values can come from different
    /// times; the result is not an atomic hash snapshot.</remarks>
    ValueTask<string?[]> GetManyAsync(RespireKey key, params ReadOnlySpan<string> fields);

    /// <summary>Gets many fields in one round trip; missing fields yield null. Redis: HMGET.</summary>
    /// <remarks>With ClientSideCache.ReuseHashFields enabled, only uncached fields are fetched;
    /// hash invalidation evicts all fields. Cached and fetched values can come from different
    /// times; the result is not an atomic hash snapshot.</remarks>
    ValueTask<string?[]> GetManyAsync(
        RespireKey key, ReadOnlySpan<string> fields, CancellationToken cancellationToken);

    /// <summary>The whole hash as a dictionary. Redis: HGETALL.</summary>
    /// <remarks>Field names are decoded as UTF-8 with replacement for invalid bytes.
    /// When distinct names decode to the same string, the last occurrence in the reply
    /// supplies the value for that dictionary key.</remarks>
    ValueTask<Dictionary<string, string>> GetAllAsync(RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>The whole hash with values deserialized as <typeparamref name="T"/>. Redis: HGETALL.</summary>
    /// <remarks>Field names are decoded as UTF-8 with replacement for invalid bytes.
    /// When distinct names decode to the same string, the last occurrence in the reply
    /// supplies the value for that dictionary key, including when <typeparamref name="T"/> is a byte array.</remarks>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<Dictionary<string, T>> GetAllAsync<T>(
        RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>Iterates fields and values incrementally. Redis: HSCAN.</summary>
    IAsyncEnumerable<KeyValuePair<string, string>> ScanAsync(
        RespireKey key, string? match = null, int countHint = 250,
        CancellationToken cancellationToken = default);

    /// <summary>Removes fields; returns how many existed. Redis: HDEL.</summary>
    ValueTask<long> RemoveAsync(RespireKey key, params ReadOnlySpan<string> fields);

    /// <summary>Removes fields; returns how many existed. Redis: HDEL.</summary>
    ValueTask<long> RemoveAsync(RespireKey key, ReadOnlySpan<string> fields, CancellationToken cancellationToken);

    /// <summary>Whether the named field exists. Redis: HEXISTS.</summary>
    ValueTask<bool> ExistsAsync(RespireKey key, string field, CancellationToken cancellationToken = default);

    /// <summary>Number of fields in the hash. Redis: HLEN.</summary>
    ValueTask<long> CountAsync(RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>Atomically adds to a numeric field and returns the new value. Redis: HINCRBY.</summary>
    ValueTask<long> IncrementAsync(RespireKey key, string field, long by = 1, CancellationToken cancellationToken = default);

    /// <summary>Atomically adds a floating-point delta to a field. Redis: HINCRBYFLOAT.</summary>
    ValueTask<double> IncrementAsync(RespireKey key, string field, double by, CancellationToken cancellationToken = default);

    /// <summary>All field names. Redis: HKEYS.</summary>
    ValueTask<string[]> FieldsAsync(RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>All values. Redis: HVALS.</summary>
    ValueTask<string[]> ValuesAsync(RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>Byte length of a field's value, or zero when the key or field is missing. Redis: HSTRLEN.</summary>
    ValueTask<long> LengthAsync(RespireKey key, string field, CancellationToken cancellationToken = default);

    /// <summary>A random field name, or null when the hash is missing. Redis: HRANDFIELD (Redis 6.2+).</summary>
    ValueTask<string?> RandomFieldAsync(RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>Random field names. Positive count selects distinct fields; negative count allows repeats. Redis: HRANDFIELD (Redis 6.2+).</summary>
    ValueTask<string[]> RandomFieldsAsync(RespireKey key, long count, CancellationToken cancellationToken = default);

    /// <summary>Random field/value pairs, preserving repeated fields for negative count. Redis: HRANDFIELD WITHVALUES (Redis 6.2+).</summary>
    ValueTask<KeyValuePair<string, string>[]> RandomFieldsWithValuesAsync(
        RespireKey key, long count, CancellationToken cancellationToken = default);

    /// <summary>Absolute field expiry times with millisecond resolution. Redis: HPEXPIRETIME (Redis 7.4+).</summary>
    ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(RespireKey key, params ReadOnlySpan<string> fields);

    /// <summary>Absolute field expiry times with millisecond resolution. Redis: HPEXPIRETIME (Redis 7.4+).</summary>
    ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(
        RespireKey key, ReadOnlySpan<string> fields, CancellationToken cancellationToken);

    /// <summary>Absolute field expiry times at the requested resolution. Redis: HEXPIRETIME/HPEXPIRETIME (Redis 7.4+).</summary>
    ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(
        RespireKey key, RespireExpiryTimePrecision precision, params ReadOnlySpan<string> fields);

    /// <summary>Absolute field expiry times at the requested resolution. Redis: HEXPIRETIME/HPEXPIRETIME (Redis 7.4+).</summary>
    ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(
        RespireKey key, RespireExpiryTimePrecision precision, ReadOnlySpan<string> fields, CancellationToken cancellationToken);

    /// <summary>Expiry state for fields, in milliseconds. Redis: HPTTL.</summary>
    ValueTask<RespireTtlResult[]> ExpiryAsync(RespireKey key, params ReadOnlySpan<string> fields);

    /// <summary>Expiry state for fields, in milliseconds. Redis: HPTTL.</summary>
    ValueTask<RespireTtlResult[]> ExpiryAsync(
        RespireKey key, ReadOnlySpan<string> fields, CancellationToken cancellationToken);

    /// <summary>Expiry state for binary fields, in milliseconds. Redis: HPTTL (Redis 7.4+).</summary>
    ValueTask<RespireTtlResult[]> ExpiryAsync(
        RespireKey key, ReadOnlySpan<RespireKey> fields, CancellationToken cancellationToken);

    /// <summary>Expiry state for one binary field, in milliseconds. Redis: HPTTL (Redis 7.4+).</summary>
    ValueTask<RespireTtlResult> ExpiryAsync(RespireKey key, RespireKey field, CancellationToken cancellationToken = default);

    /// <summary>Sets, updates, or removes field expiry metadata. Redis: HPEXPIRE/HPEXPIREAT/HPERSIST.</summary>
    ValueTask<RespireHashFieldExpiryResult[]> ExpireAsync(
        RespireKey key, RespireExpiry expiry, params ReadOnlySpan<string> fields);

    /// <summary>Sets, updates, or removes field expiry metadata. Redis: HPEXPIRE/HPEXPIREAT/HPERSIST.</summary>
    ValueTask<RespireHashFieldExpiryResult[]> ExpireAsync(
        RespireKey key, RespireExpiry expiry, ReadOnlySpan<string> fields, CancellationToken cancellationToken);

    /// <summary>Sets field expiry with an NX, XX, GT, or LT condition. Redis: HPEXPIRE/HPEXPIREAT.</summary>
    ValueTask<RespireHashFieldExpiryResult[]> ExpireAsync(
        RespireKey key, RespireExpiry expiry, RespireExpireWhen when, params ReadOnlySpan<string> fields);

    /// <summary>Sets field expiry with an NX, XX, GT, or LT condition. Redis: HPEXPIRE/HPEXPIREAT.</summary>
    ValueTask<RespireHashFieldExpiryResult[]> ExpireAsync(
        RespireKey key,
        RespireExpiry expiry,
        RespireExpireWhen when,
        ReadOnlySpan<string> fields,
        CancellationToken cancellationToken);

    /// <summary>Gets fields and removes them atomically. Redis: HGETDEL.</summary>
    ValueTask<string?[]> GetAndRemoveAsync(RespireKey key, params ReadOnlySpan<string> fields);

    /// <summary>Gets fields and removes them atomically. Redis: HGETDEL.</summary>
    ValueTask<string?[]> GetAndRemoveAsync(
        RespireKey key, ReadOnlySpan<string> fields, CancellationToken cancellationToken);

    /// <summary>Gets fields and updates or removes their expiry metadata. Redis: HGETEX.</summary>
    ValueTask<string?[]> GetAndExpireAsync(
        RespireKey key, RespireExpiry expiry, params ReadOnlySpan<string> fields);

    /// <summary>Gets fields and updates or removes their expiry metadata. Redis: HGETEX.</summary>
    ValueTask<string?[]> GetAndExpireAsync(
        RespireKey key, RespireExpiry expiry, ReadOnlySpan<string> fields, CancellationToken cancellationToken);

    /// <summary>Sets fields and sets, keeps, or clears their TTLs with HSETEX.</summary>
    ValueTask<bool> SetExpireAsync(
        RespireKey key, RespireExpiry expiry, params ReadOnlySpan<(string Field, RespireValue Value)> fields);

    /// <summary>Sets fields and sets, keeps, or clears their TTLs with HSETEX.</summary>
    ValueTask<bool> SetExpireAsync(
        RespireKey key,
        RespireExpiry expiry,
        ReadOnlySpan<(string Field, RespireValue Value)> fields,
        CancellationToken cancellationToken);

    /// <summary>Conditionally sets fields and sets, keeps, or clears their TTLs with HSETEX.</summary>
    ValueTask<bool> SetExpireAsync(
        RespireKey key, RespireExpiry expiry, RespireSetWhen when, params ReadOnlySpan<(string Field, RespireValue Value)> fields);

    /// <summary>Conditionally sets fields and sets, keeps, or clears their TTLs with HSETEX.</summary>
    ValueTask<bool> SetExpireAsync(
        RespireKey key,
        RespireExpiry expiry,
        RespireSetWhen when,
        ReadOnlySpan<(string Field, RespireValue Value)> fields,
        CancellationToken cancellationToken);
}

internal sealed partial class HashCommands(RespireClient client) : IRespireHashCommands
{
    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<long> SetAsync(RespireKey key, (string Field, RespireValue Value) field, CancellationToken cancellationToken)
        => SetAsync(key, [field], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<string?[]> GetManyAsync(RespireKey key, string field, CancellationToken cancellationToken)
        => GetManyAsync(key, [field], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<long> RemoveAsync(RespireKey key, string field, CancellationToken cancellationToken)
        => RemoveAsync(key, [field], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(RespireKey key, string field, CancellationToken cancellationToken)
        => ExpiryTimeAsync(key, [field], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(RespireKey key, RespireExpiryTimePrecision precision, string field, CancellationToken cancellationToken)
        => ExpiryTimeAsync(key, precision, [field], cancellationToken);

    /// <summary>Expiry state for one field, in milliseconds. Redis: HPTTL.</summary>
    public ValueTask<RespireTtlResult> ExpiryAsync(RespireKey key, string field, CancellationToken cancellationToken)
        => ExpiryAsync(key, (RespireKey)field, cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<RespireHashFieldExpiryResult[]> ExpireAsync(RespireKey key, RespireExpiry expiry, string field, CancellationToken cancellationToken)
        => ExpireAsync(key, expiry, [field], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<RespireHashFieldExpiryResult[]> ExpireAsync(RespireKey key, RespireExpiry expiry, RespireExpireWhen when, string field, CancellationToken cancellationToken)
        => ExpireAsync(key, expiry, when, [field], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<string?[]> GetAndRemoveAsync(RespireKey key, string field, CancellationToken cancellationToken)
        => GetAndRemoveAsync(key, [field], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<string?[]> GetAndExpireAsync(RespireKey key, RespireExpiry expiry, string field, CancellationToken cancellationToken)
        => GetAndExpireAsync(key, expiry, [field], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<bool> SetExpireAsync(RespireKey key, RespireExpiry expiry, (string Field, RespireValue Value) field, CancellationToken cancellationToken)
        => SetExpireAsync(key, expiry, [field], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<bool> SetExpireAsync(RespireKey key, RespireExpiry expiry, RespireSetWhen when, (string Field, RespireValue Value) field, CancellationToken cancellationToken)
        => SetExpireAsync(key, expiry, when, [field], cancellationToken);

    // Hot single-field commands own only their preflight and pass an empty observation, so
    // the default standalone route dispatches natively. See RespireClient.RecordPreflightFailure.
    public ValueTask<bool> SetAsync(
        RespireKey key, string field, RespireValue value,
        CancellationToken cancellationToken = default)
        => SetAlwaysAsync(key, field, value, cancellationToken);

    private ValueTask<bool> SetAlwaysAsync(
        RespireKey key, string field, RespireValue value, CancellationToken cancellationToken)
        => client.FlagAsync("HSET", new Cmd3(Verbs.HSet, client.PreflightKey(in key), field, value), cancellationToken);

    public ValueTask<bool> SetAsync(
        RespireKey key, string field, RespireValue value, RespireSetWhen when,
        CancellationToken cancellationToken = default)
    {
        if (when == RespireSetWhen.Always)
        {
            return SetAlwaysAsync(key, field, value, cancellationToken);
        }

        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            return owner.Attach(SetBorrowedAsync(key, field, value, when, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<bool> SetBorrowedAsync(
        RespireKey key, string field, RespireValue value, RespireSetWhen when,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => SetCoreAsync(key, field, value, when, cancellationToken, observation);

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<bool> SetAsync<T>(
        RespireKey key, string field, T value,
        CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            return owner.Attach(SetBorrowedAsync<T>(key, field, value, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private ValueTask<bool> SetBorrowedAsync<T>(
        RespireKey key, string field, T value,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => SetCoreAsync(
            key, field, client.SerializeTypedScalar(value), RespireSetWhen.Always, cancellationToken, observation);

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<bool> SetAsync<T>(
        RespireKey key, string field, T value, RespireSetWhen when,
        CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            return owner.Attach(SetBorrowedAsync<T>(key, field, value, when, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private ValueTask<bool> SetBorrowedAsync<T>(
        RespireKey key, string field, T value, RespireSetWhen when,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => SetCoreAsync(key, field, client.SerializeTypedScalar(value), when, cancellationToken, observation);

    private ValueTask<bool> SetCoreAsync(
        RespireKey key, string field, RespireValue value, RespireSetWhen when, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation) => when switch
        {
            RespireSetWhen.Always => client.FlagAsync(
                "HSET", new Cmd3(Verbs.HSet, client.Key(in key), field, value), cancellationToken, observation: observation),
            RespireSetWhen.NotExists => client.FlagAsync(
                "HSETNX", new Cmd3(Verbs.HSetNx, client.Key(in key), field, value), cancellationToken, observation: observation),
            RespireSetWhen.Exists => client.FlagAsync(
                "HSETEX",
                new Cmd1N(
                    RespireCommands.Hash.HSETEX.Verb,
                    client.Key(in key),
                    SetExFieldsBlock(option: null, 0, hasValue: false, when, [(field, value)])),
                cancellationToken, observation: observation),
            _ => throw new ArgumentOutOfRangeException(nameof(when), when, null),
        };

    // Without a command hook, multi-field HSET, HMGET and HDEL own only their preflight (key
    // resolution) and pass an empty observation, as the single-field commands above do. With
    // a hook they keep a result owner, so hook rejection and early cancellation are reported
    // (see RespireClient.HasCommandHook). One or two HSET pairs and up to four HMGET or HDEL
    // fields are sent without an array; longer HMGET and HDEL lists copy only the field strings.
    public ValueTask<long> SetAsync(RespireKey key, params ReadOnlySpan<(string Field, RespireValue Value)> fields)
        => SetManyFieldsAsync(key, fields, CancellationToken.None);

    public ValueTask<long> SetAsync(
        RespireKey key,
        ReadOnlySpan<(string Field, RespireValue Value)> fields,
        CancellationToken cancellationToken)
        => SetManyFieldsAsync(key, fields, cancellationToken);

    private ValueTask<long> SetManyFieldsAsync(
        RespireKey key, ReadOnlySpan<(string Field, RespireValue Value)> fields, CancellationToken cancellationToken)
    {
        if (!client.HasCommandHook)
        {
            return SetManyFieldsAsync(key, fields, cancellationToken, default);
        }

        var owner = DispatchResponseSource<long>.Start();

        try
        {
            return owner.Attach(SetManyFieldsAsync(key, fields, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<long> SetManyFieldsAsync(
        RespireKey key, ReadOnlySpan<(string Field, RespireValue Value)> fields, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation) => fields.Length switch
        {
            1 => client.IntegerAsync(
                "HSET", new Cmd3(Verbs.HSet, client.ObservedKey(in key, observation), fields[0].Field, fields[0].Value),
                cancellationToken, observation: observation),
            2 => client.IntegerAsync(
                "HSET",
                new Cmd5(
                    Verbs.HSet, client.ObservedKey(in key, observation), fields[0].Field, fields[0].Value, fields[1].Field,
                    fields[1].Value),
                cancellationToken, observation: observation),
            _ => client.IntegerAsync(
                "HSET", new Cmd1N(Verbs.HSet, client.ObservedKey(in key, observation), FieldValuePairs(fields)),
                cancellationToken, observation: observation),
        };

    public ValueTask<string?> GetStringAsync(RespireKey key, string field, CancellationToken cancellationToken = default)
        => client.CachedHashGetStringAsync(client.PreflightKey(in key), field, cancellationToken);

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<T?> GetAsync<T>(RespireKey key, string field, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<T?>.Start();

        try
        {
            return owner.Attach(GetBorrowedAsync<T>(key, field, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private ValueTask<T?> GetBorrowedAsync<T>(RespireKey key, string field, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.DeserializeAsync<T, Cmd2>("HGET", new Cmd2(Verbs.HGet, client.Key(in key), field), cancellationToken, observation: observation);

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<RespireGetResult<T>> TryGetAsync<T>(RespireKey key, string field, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireGetResult<T>>.Start();

        try
        {
            return owner.Attach(TryGetBorrowedAsync<T>(key, field, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private ValueTask<RespireGetResult<T>> TryGetBorrowedAsync<T>(RespireKey key, string field, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.TryDeserializeAsync<T, Cmd2>("HGET", new Cmd2(Verbs.HGet, client.Key(in key), field), cancellationToken, observation: observation);

    public ValueTask<byte[]?> GetBytesAsync(RespireKey key, string field, CancellationToken cancellationToken = default)
        => client.BytesOrNullAsync("HGET", new Cmd2(Verbs.HGet, client.PreflightKey(in key), field), cancellationToken);

    public ValueTask<byte[]?> GetBytesAsync(RespireKey key, RespireKey field, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<byte[]?>.Start();

        try
        {
            return owner.Attach(GetBytesBorrowedAsync(key, field, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<byte[]?> GetBytesBorrowedAsync(RespireKey key, RespireKey field, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        var fieldSnapshot = field.Snapshot();
        return client.BytesOrNullAsync("HGET", new Cmd2(Verbs.HGet, client.Key(in key), fieldSnapshot.AsValue()), cancellationToken, observation: observation);
    }

    public ValueTask<string?[]> GetManyAsync(RespireKey key, params ReadOnlySpan<string> fields)
        => GetManyFieldsAsync(key, fields, CancellationToken.None);

    public ValueTask<string?[]> GetManyAsync(
        RespireKey key, ReadOnlySpan<string> fields, CancellationToken cancellationToken)
        => GetManyFieldsAsync(key, fields, cancellationToken);

    private ValueTask<string?[]> GetManyFieldsAsync(
        RespireKey key, ReadOnlySpan<string> fields, CancellationToken cancellationToken)
    {
        if (!client.HasCommandHook && client.ReadCache is null)
        {
            return GetManyFieldsAsync(key, fields, cancellationToken, default);
        }

        var owner = DispatchResponseSource<string?[]>.Start();

        try
        {
            return owner.Attach(GetManyFieldsAsync(key, fields, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    // A client-side cache serves HMGET from memory, and that hit path ran slower with the
    // fixed-arity frames (the cache-query-hash gate confirmed it twice), so cached reads keep
    // the facet owner and the RespireValue[] frame they used before.
    private ValueTask<string?[]> GetManyFieldsAsync(
        RespireKey key, ReadOnlySpan<string> fields, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation) => client.ReadCache is null
        ? GetManyFieldsUncachedAsync(key, fields, cancellationToken, observation)
        : client.NullableStringArrayAsync(
            "HMGET", new Cmd1N(Verbs.HMGet, client.ObservedKey(in key, observation), ToValues(fields)), cancellationToken,
            observation: observation);

    private ValueTask<string?[]> GetManyFieldsUncachedAsync(
        RespireKey key, ReadOnlySpan<string> fields, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation) => fields.Length switch
        {
            1 => client.NullableStringArrayAsync(
                "HMGET", new Cmd2(Verbs.HMGet, client.ObservedKey(in key, observation), fields[0]), cancellationToken,
                observation: observation),
            2 => client.NullableStringArrayAsync(
                "HMGET", new Cmd3(Verbs.HMGet, client.ObservedKey(in key, observation), fields[0], fields[1]), cancellationToken,
                observation: observation),
            3 => client.NullableStringArrayAsync(
                "HMGET", new Cmd4(Verbs.HMGet, client.ObservedKey(in key, observation), fields[0], fields[1], fields[2]),
                cancellationToken, observation: observation),
            4 => client.NullableStringArrayAsync(
                "HMGET",
                new Cmd5(Verbs.HMGet, client.ObservedKey(in key, observation), fields[0], fields[1], fields[2], fields[3]),
                cancellationToken, observation: observation),
            _ => client.NullableStringArrayAsync(
                "HMGET", new Cmd1Strings(Verbs.HMGet, client.ObservedKey(in key, observation), fields.ToArray()), cancellationToken,
                observation: observation),
        };

    public ValueTask<Dictionary<string, string>> GetAllAsync(RespireKey key, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<Dictionary<string, string>>.Start();

        try
        {
            return owner.Attach(GetAllBorrowedAsync(key, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<Dictionary<string, string>> GetAllBorrowedAsync(RespireKey key, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.StringMapAsync("HGETALL", new Cmd1(Verbs.HGetAll, client.Key(in key)), cancellationToken, observation: observation);

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<Dictionary<string, T>> GetAllAsync<T>(
        RespireKey key, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<Dictionary<string, T>>.Start();

        try
        {
            return owner.Attach(GetAllBorrowedAsync<T>(key, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private ValueTask<Dictionary<string, T>> GetAllBorrowedAsync<T>(
        RespireKey key, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.DeserializeMapAsync<T, Cmd1>(
            "HGETALL", new Cmd1(Verbs.HGetAll, client.Key(in key)), cancellationToken, observation: observation);

    public IAsyncEnumerable<KeyValuePair<string, string>> ScanAsync(
        RespireKey key, string? match = null, int countHint = 250,
        CancellationToken cancellationToken = default)
        => CollectionScan.EnumerateAsync(
            client, "HSCAN", RespireCommands.Hash.HSCAN.Verb, key, match, countHint,
            ParseScanEntries, cancellationToken);

    public ValueTask<long> RemoveAsync(RespireKey key, params ReadOnlySpan<string> fields)
        => RemoveFieldsAsync(key, fields, CancellationToken.None);

    public ValueTask<long> RemoveAsync(RespireKey key, ReadOnlySpan<string> fields, CancellationToken cancellationToken)
        => RemoveFieldsAsync(key, fields, cancellationToken);

    private ValueTask<long> RemoveFieldsAsync(RespireKey key, ReadOnlySpan<string> fields, CancellationToken cancellationToken)
    {
        if (!client.HasCommandHook)
        {
            return RemoveFieldsAsync(key, fields, cancellationToken, default);
        }

        var owner = DispatchResponseSource<long>.Start();

        try
        {
            return owner.Attach(RemoveFieldsAsync(key, fields, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<long> RemoveFieldsAsync(
        RespireKey key, ReadOnlySpan<string> fields, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation) => fields.Length switch
        {
            1 => client.IntegerAsync(
                "HDEL", new Cmd2(Verbs.HDel, client.ObservedKey(in key, observation), fields[0]), cancellationToken,
                observation: observation),
            2 => client.IntegerAsync(
                "HDEL", new Cmd3(Verbs.HDel, client.ObservedKey(in key, observation), fields[0], fields[1]), cancellationToken,
                observation: observation),
            3 => client.IntegerAsync(
                "HDEL", new Cmd4(Verbs.HDel, client.ObservedKey(in key, observation), fields[0], fields[1], fields[2]),
                cancellationToken, observation: observation),
            4 => client.IntegerAsync(
                "HDEL",
                new Cmd5(Verbs.HDel, client.ObservedKey(in key, observation), fields[0], fields[1], fields[2], fields[3]),
                cancellationToken, observation: observation),
            _ => client.IntegerAsync(
                "HDEL", new Cmd1Strings(Verbs.HDel, client.ObservedKey(in key, observation), fields.ToArray()), cancellationToken,
                observation: observation),
        };

    public ValueTask<bool> ExistsAsync(RespireKey key, string field, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            return owner.Attach(ExistsBorrowedAsync(key, field, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<bool> ExistsBorrowedAsync(RespireKey key, string field, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.FlagAsync("HEXISTS", new Cmd2(Verbs.HExists, client.Key(in key), field), cancellationToken, observation: observation);

    public ValueTask<long> CountAsync(RespireKey key, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<long>.Start();

        try
        {
            return owner.Attach(CountBorrowedAsync(key, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<long> CountBorrowedAsync(RespireKey key, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.IntegerAsync("HLEN", new Cmd1(Verbs.HLen, client.Key(in key)), cancellationToken, observation: observation);

    public ValueTask<long> IncrementAsync(RespireKey key, string field, long by = 1, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<long>.Start();

        try
        {
            return owner.Attach(IncrementBorrowedAsync(key, field, by, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<long> IncrementBorrowedAsync(RespireKey key, string field, long by, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.IntegerAsync("HINCRBY", new Cmd3(Verbs.HIncrBy, client.Key(in key), field, by), cancellationToken, observation: observation);

    public ValueTask<double> IncrementAsync(RespireKey key, string field, double by, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<double>.Start();

        try
        {
            return owner.Attach(IncrementBorrowedAsync(key, field, by, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<double> IncrementBorrowedAsync(RespireKey key, string field, double by, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.DoubleAsync("HINCRBYFLOAT", new Cmd3(Verbs.HIncrByFloat, client.Key(in key), field, by), cancellationToken, observation: observation);

    public ValueTask<string[]> FieldsAsync(RespireKey key, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<string[]>.Start();

        try
        {
            return owner.Attach(FieldsBorrowedAsync(key, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<string[]> FieldsBorrowedAsync(RespireKey key, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.StringArrayAsync("HKEYS", new Cmd1(Verbs.HKeys, client.Key(in key)), cancellationToken, observation: observation);

    public ValueTask<string[]> ValuesAsync(RespireKey key, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<string[]>.Start();

        try
        {
            return owner.Attach(ValuesBorrowedAsync(key, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<string[]> ValuesBorrowedAsync(RespireKey key, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.StringArrayAsync("HVALS", new Cmd1(Verbs.HVals, client.Key(in key)), cancellationToken, observation: observation);

    public ValueTask<long> LengthAsync(RespireKey key, string field, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<long>.Start();

        try
        {
            return owner.Attach(LengthBorrowedAsync(key, field, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<long> LengthBorrowedAsync(RespireKey key, string field, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.IntegerAsync("HSTRLEN",
            new Cmd2(RespireCommands.Hash.HSTRLEN.Verb, client.Key(in key), field), cancellationToken, observation: observation);

    public ValueTask<string?> RandomFieldAsync(RespireKey key, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<string?>.Start();

        try
        {
            return owner.Attach(RandomFieldBorrowedAsync(key, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<string?> RandomFieldBorrowedAsync(RespireKey key, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.StringOrNullAsync("HRANDFIELD",
            new Cmd1(RespireCommands.Hash.HRANDFIELD.Verb, client.Key(in key)), cancellationToken, observation: observation);

    public ValueTask<string[]> RandomFieldsAsync(RespireKey key, long count, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<string[]>.Start();

        try
        {
            return owner.Attach(RandomFieldsBorrowedAsync(key, count, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<string[]> RandomFieldsBorrowedAsync(RespireKey key, long count, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.StringArrayAsync("HRANDFIELD",
            new Cmd2(RespireCommands.Hash.HRANDFIELD.Verb, client.Key(in key), count), cancellationToken, observation: observation);

    public ValueTask<KeyValuePair<string, string>[]> RandomFieldsWithValuesAsync(
        RespireKey key, long count, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<KeyValuePair<string, string>[]>.Start();

        try
        {
            return owner.Attach(RandomFieldsWithValuesBorrowedAsync(key, count, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<KeyValuePair<string, string>[]> RandomFieldsWithValuesBorrowedAsync(
        RespireKey key, long count, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.ConvertResponseAsync("HRANDFIELD",
            new Cmd3(RespireCommands.Hash.HRANDFIELD.Verb, client.Key(in key), count, "WITHVALUES"),
            cancellationToken, this,
            static (HashCommands _, in RespValue value) => ParseRandomPairs(in value), observation: observation);

    // Params spans must be last, so each default/explicit-precision form has a separate
    // span-plus-token overload. Keep all four forms for variadic calls and cancellation.
    public ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(RespireKey key, params ReadOnlySpan<string> fields)
    {
        var owner = DispatchResponseSource<RespireExpiryTimeResult[]>.Start();

        try
        {
            return owner.Attach(ExpiryTimeBorrowedAsync(key, fields, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<RespireExpiryTimeResult[]> ExpiryTimeBorrowedAsync(RespireKey key, ReadOnlySpan<string> fields, RespireTelemetry.ErrorObservation observation)
        => ExpiryTimeBorrowedAsync(key, RespireExpiryTimePrecision.Milliseconds, fields, CancellationToken.None, observation);

    public ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(
        RespireKey key, ReadOnlySpan<string> fields, CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<RespireExpiryTimeResult[]>.Start();

        try
        {
            return owner.Attach(ExpiryTimeBorrowedAsync(key, fields, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<RespireExpiryTimeResult[]> ExpiryTimeBorrowedAsync(
        RespireKey key, ReadOnlySpan<string> fields, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => ExpiryTimeBorrowedAsync(key, RespireExpiryTimePrecision.Milliseconds, fields, cancellationToken, observation);

    public ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(
        RespireKey key, RespireExpiryTimePrecision precision, params ReadOnlySpan<string> fields)
    {
        var owner = DispatchResponseSource<RespireExpiryTimeResult[]>.Start();

        try
        {
            return owner.Attach(ExpiryTimeBorrowedAsync(key, precision, fields, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<RespireExpiryTimeResult[]> ExpiryTimeBorrowedAsync(
        RespireKey key, RespireExpiryTimePrecision precision, ReadOnlySpan<string> fields, RespireTelemetry.ErrorObservation observation)
        => ExpiryTimeBorrowedAsync(key, precision, fields, CancellationToken.None, observation);

    public ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(
        RespireKey key, RespireExpiryTimePrecision precision, ReadOnlySpan<string> fields, CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<RespireExpiryTimeResult[]>.Start();

        try
        {
            return owner.Attach(ExpiryTimeBorrowedAsync(key, precision, fields, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<RespireExpiryTimeResult[]> ExpiryTimeBorrowedAsync(
        RespireKey key, RespireExpiryTimePrecision precision, ReadOnlySpan<string> fields, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        var (operation, verb) = ExpiryTimeCommand(precision);
        return client.ConvertResponseAsync(operation,
            new Cmd1N(verb, client.Key(in key), FieldsBlock(fields)), cancellationToken, precision,
            static (RespireExpiryTimePrecision p, in RespValue value) => ParseExpiryTimes(in value, p), observation: observation);
    }

    internal static (string Operation, Verb Verb) ExpiryTimeCommand(RespireExpiryTimePrecision precision) => precision switch
    {
        RespireExpiryTimePrecision.Milliseconds => ("HPEXPIRETIME", RespireCommands.Hash.HPEXPIRETIME.Verb),
        RespireExpiryTimePrecision.Seconds => ("HEXPIRETIME", RespireCommands.Hash.HEXPIRETIME.Verb),
        _ => throw new ArgumentOutOfRangeException(nameof(precision), precision, null),
    };

    internal static RespireExpiryTimeResult[] ParseExpiryTimes(in RespValue value, RespireExpiryTimePrecision precision)
    {
        var elements = value.AsArray();
        var result = new RespireExpiryTimeResult[elements.Length];

        for (var i = 0; i < elements.Length; i++)
        {
            result[i] = RespireExpiryTimeResult.FromRedis(elements[i].AsInteger(), precision);
        }

        return result;
    }

    internal static KeyValuePair<string, string>[] ParseRandomPairs(in RespValue value)
    {
        var elements = value.AsArray();

        if (elements.Length == 0)
        {
            return [];
        }

        // RESP3 returns nested pairs; RESP2 returns a flat field/value array.
        var nested = elements[0].Type == RespireDataType.Array;

        if (!nested && elements.Length % 2 != 0)
        {
            throw new RespireProtocolException("Expected complete field/value pairs from HRANDFIELD.");
        }

        var result = new KeyValuePair<string, string>[nested ? elements.Length : elements.Length / 2];

        for (var i = 0; i < result.Length; i++)
        {
            var pair = nested ? elements[i].AsArray() : elements.Slice(i * 2, 2);

            if (pair.Length != 2)
            {
                throw new RespireProtocolException("Expected two elements per HRANDFIELD pair.");
            }

            result[i] = new KeyValuePair<string, string>(pair[0].AsString(), pair[1].AsString());
        }

        return result;
    }

    private static KeyValuePair<string, string>[] ParseScanEntries(in RespValue page)
    {
        var elements = page.AsArray();
        var entries = new KeyValuePair<string, string>[elements.Length / 2];

        for (var i = 0; i < entries.Length; i++)
        {
            entries[i] = new KeyValuePair<string, string>(
                elements[i * 2].AsString(), elements[i * 2 + 1].AsString());
        }

        return entries;
    }

    public ValueTask<RespireTtlResult[]> ExpiryAsync(RespireKey key, params ReadOnlySpan<string> fields)
    {
        var owner = DispatchResponseSource<RespireTtlResult[]>.Start();

        try
        {
            return owner.Attach(ExpiryBorrowedAsync(key, fields, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<RespireTtlResult[]> ExpiryBorrowedAsync(RespireKey key, ReadOnlySpan<string> fields, RespireTelemetry.ErrorObservation observation)
        => ExpiryBorrowedAsync(key, fields, CancellationToken.None, observation);

    public ValueTask<RespireTtlResult[]> ExpiryAsync(
        RespireKey key, ReadOnlySpan<string> fields, CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<RespireTtlResult[]>.Start();

        try
        {
            return owner.Attach(ExpiryBorrowedAsync(key, fields, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<RespireTtlResult[]> ExpiryBorrowedAsync(
        RespireKey key, ReadOnlySpan<string> fields, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.TtlArrayAsync(
            "HPTTL",
            new Cmd1N(RespireCommands.Hash.HPTTL.Verb, client.Key(in key), FieldsBlock(fields)),
            cancellationToken, observation: observation);

    public ValueTask<RespireTtlResult[]> ExpiryAsync(
        RespireKey key, ReadOnlySpan<RespireKey> fields, CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<RespireTtlResult[]>.Start();

        try
        {
            return owner.Attach(ExpiryBorrowedAsync(key, fields, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<RespireTtlResult[]> ExpiryBorrowedAsync(
        RespireKey key, ReadOnlySpan<RespireKey> fields, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        if (fields.IsEmpty)
        {
            throw new ArgumentException("At least one hash field is required.", nameof(fields));
        }

        var fieldSnapshots = new RespireKey[fields.Length];

        for (var i = 0; i < fields.Length; i++)
        {
            fieldSnapshots[i] = fields[i].Snapshot();
        }

        return client.TtlArrayAsync(
            "HPTTL",
            new Cmd1N(RespireCommands.Hash.HPTTL.Verb, client.Key(in key), FieldsBlock(fieldSnapshots)),
            cancellationToken, observation: observation);
    }

    public ValueTask<RespireTtlResult> ExpiryAsync(
        RespireKey key, RespireKey field, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireTtlResult>.Start();

        try
        {
            return owner.Attach(ExpiryBorrowedAsync(key, field, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask<RespireTtlResult> ExpiryBorrowedAsync(
        RespireKey key, RespireKey field, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => await client.SingleTtlArrayAsync(
            "HPTTL", new Cmd1N(RespireCommands.Hash.HPTTL.Verb, client.Key(in key), FieldsBlock([field])),
            cancellationToken, observation: observation).ConfigureAwait(false);

    public ValueTask<RespireHashFieldExpiryResult[]> ExpireAsync(
        RespireKey key, RespireExpiry expiry, params ReadOnlySpan<string> fields)
    {
        var owner = DispatchResponseSource<RespireHashFieldExpiryResult[]>.Start();

        try
        {
            return owner.Attach(ExpireBorrowedAsync(key, expiry, fields, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<RespireHashFieldExpiryResult[]> ExpireBorrowedAsync(
        RespireKey key, RespireExpiry expiry, ReadOnlySpan<string> fields, RespireTelemetry.ErrorObservation observation)
        => ExpireBorrowedAsync(key, expiry, RespireExpireWhen.Always, fields, CancellationToken.None, observation);

    public ValueTask<RespireHashFieldExpiryResult[]> ExpireAsync(
        RespireKey key, RespireExpiry expiry, ReadOnlySpan<string> fields, CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<RespireHashFieldExpiryResult[]>.Start();

        try
        {
            return owner.Attach(ExpireBorrowedAsync(key, expiry, fields, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<RespireHashFieldExpiryResult[]> ExpireBorrowedAsync(
        RespireKey key, RespireExpiry expiry, ReadOnlySpan<string> fields, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => ExpireBorrowedAsync(key, expiry, RespireExpireWhen.Always, fields, cancellationToken, observation);

    public ValueTask<RespireHashFieldExpiryResult[]> ExpireAsync(
        RespireKey key, RespireExpiry expiry, RespireExpireWhen when, params ReadOnlySpan<string> fields)
    {
        var owner = DispatchResponseSource<RespireHashFieldExpiryResult[]>.Start();

        try
        {
            return owner.Attach(ExpireBorrowedAsync(key, expiry, when, fields, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<RespireHashFieldExpiryResult[]> ExpireBorrowedAsync(
        RespireKey key, RespireExpiry expiry, RespireExpireWhen when, ReadOnlySpan<string> fields, RespireTelemetry.ErrorObservation observation)
        => ExpireBorrowedAsync(key, expiry, when, fields, CancellationToken.None, observation);

    public ValueTask<RespireHashFieldExpiryResult[]> ExpireAsync(
        RespireKey key,
        RespireExpiry expiry,
        RespireExpireWhen when,
        ReadOnlySpan<string> fields,
        CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<RespireHashFieldExpiryResult[]>.Start();

        try
        {
            return owner.Attach(ExpireBorrowedAsync(key, expiry, when, fields, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<RespireHashFieldExpiryResult[]> ExpireBorrowedAsync(
        RespireKey key,
        RespireExpiry expiry,
        RespireExpireWhen when,
        ReadOnlySpan<string> fields,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        if (expiry.IsPersist)
        {
            if (when != RespireExpireWhen.Always)
            {
                throw new ArgumentException("HPERSIST does not support NX, XX, GT, or LT.", nameof(when));
            }

            return client.HashFieldExpiryResultArrayAsync(
                "HPERSIST",
                new Cmd1N(RespireCommands.Hash.HPERSIST.Verb, client.Key(in key), FieldsBlock(fields)),
                cancellationToken, observation: observation);
        }

        if (expiry.TryGetRelativeMilliseconds(out var milliseconds))
        {
            return ExpireCore(
                "HPEXPIRE", RespireCommands.Hash.HPEXPIRE.Verb, key, milliseconds, when, fields, cancellationToken, observation);
        }

        if (expiry.TryGetAbsoluteUnixMilliseconds(out var unixMilliseconds))
        {
            return ExpireCore(
                "HPEXPIREAT", RespireCommands.Hash.HPEXPIREAT.Verb, key, unixMilliseconds, when, fields, cancellationToken, observation);
        }

        throw new ArgumentException(
            "Hash expiry must be relative, absolute, or RespireExpiry.Persist.", nameof(expiry));
    }

    private ValueTask<RespireHashFieldExpiryResult[]> ExpireCore(
        string operation,
        Verb verb,
        RespireKey key,
        long value,
        RespireExpireWhen when,
        ReadOnlySpan<string> fields,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.HashFieldExpiryResultArrayAsync(
            operation,
            new Cmd1N(verb, client.Key(in key), ExpireFieldsBlock(value, when, fields)),
            cancellationToken, observation: observation);

    public ValueTask<string?[]> GetAndRemoveAsync(RespireKey key, params ReadOnlySpan<string> fields)
    {
        var owner = DispatchResponseSource<string?[]>.Start();

        try
        {
            return owner.Attach(GetAndRemoveBorrowedAsync(key, fields, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<string?[]> GetAndRemoveBorrowedAsync(RespireKey key, ReadOnlySpan<string> fields, RespireTelemetry.ErrorObservation observation)
        => GetAndRemoveBorrowedAsync(key, fields, CancellationToken.None, observation);

    public ValueTask<string?[]> GetAndRemoveAsync(
        RespireKey key, ReadOnlySpan<string> fields, CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<string?[]>.Start();

        try
        {
            return owner.Attach(GetAndRemoveBorrowedAsync(key, fields, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<string?[]> GetAndRemoveBorrowedAsync(
        RespireKey key, ReadOnlySpan<string> fields, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.NullableStringArrayAsync(
            "HGETDEL",
            new Cmd1N(RespireCommands.Hash.HGETDEL.Verb, client.Key(in key), FieldsBlock(fields)),
            cancellationToken, observation: observation);

    public ValueTask<string?[]> GetAndExpireAsync(
        RespireKey key, RespireExpiry expiry, params ReadOnlySpan<string> fields)
    {
        var owner = DispatchResponseSource<string?[]>.Start();

        try
        {
            return owner.Attach(GetAndExpireBorrowedAsync(key, expiry, fields, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<string?[]> GetAndExpireBorrowedAsync(
        RespireKey key, RespireExpiry expiry, ReadOnlySpan<string> fields, RespireTelemetry.ErrorObservation observation)
        => GetAndExpireBorrowedAsync(key, expiry, fields, CancellationToken.None, observation);

    public ValueTask<string?[]> GetAndExpireAsync(
        RespireKey key, RespireExpiry expiry, ReadOnlySpan<string> fields, CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<string?[]>.Start();

        try
        {
            return owner.Attach(GetAndExpireBorrowedAsync(key, expiry, fields, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<string?[]> GetAndExpireBorrowedAsync(
        RespireKey key, RespireExpiry expiry, ReadOnlySpan<string> fields, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        if (expiry.TryGetRelativeMilliseconds(out var milliseconds))
        {
            return GetExpireCore(key, "PX", milliseconds, hasValue: true, fields, cancellationToken, observation);
        }

        if (expiry.TryGetAbsoluteUnixMilliseconds(out var unixMilliseconds))
        {
            return GetExpireCore(key, "PXAT", unixMilliseconds, hasValue: true, fields, cancellationToken, observation);
        }

        if (expiry.IsPersist)
        {
            return GetExpireCore(key, "PERSIST", optionValue: 0, hasValue: false, fields, cancellationToken, observation);
        }

        throw new ArgumentException(
            "HGETEX expiry must be relative, absolute, or RespireExpiry.Persist.", nameof(expiry));
    }

    public ValueTask<bool> SetExpireAsync(
        RespireKey key, RespireExpiry expiry, params ReadOnlySpan<(string Field, RespireValue Value)> fields)
    {
        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            return owner.Attach(SetExpireBorrowedAsync(key, expiry, fields, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<bool> SetExpireBorrowedAsync(
        RespireKey key, RespireExpiry expiry, ReadOnlySpan<(string Field, RespireValue Value)> fields, RespireTelemetry.ErrorObservation observation)
        => SetExpireBorrowedAsync(key, expiry, RespireSetWhen.Always, fields, CancellationToken.None, observation);

    public ValueTask<bool> SetExpireAsync(
        RespireKey key,
        RespireExpiry expiry,
        ReadOnlySpan<(string Field, RespireValue Value)> fields,
        CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            return owner.Attach(SetExpireBorrowedAsync(key, expiry, fields, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<bool> SetExpireBorrowedAsync(
        RespireKey key,
        RespireExpiry expiry,
        ReadOnlySpan<(string Field, RespireValue Value)> fields,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => SetExpireBorrowedAsync(key, expiry, RespireSetWhen.Always, fields, cancellationToken, observation);

    public ValueTask<bool> SetExpireAsync(
        RespireKey key, RespireExpiry expiry, RespireSetWhen when, params ReadOnlySpan<(string Field, RespireValue Value)> fields)
    {
        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            return owner.Attach(SetExpireBorrowedAsync(key, expiry, when, fields, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<bool> SetExpireBorrowedAsync(
        RespireKey key, RespireExpiry expiry, RespireSetWhen when, ReadOnlySpan<(string Field, RespireValue Value)> fields, RespireTelemetry.ErrorObservation observation)
        => SetExpireBorrowedAsync(key, expiry, when, fields, CancellationToken.None, observation);

    public ValueTask<bool> SetExpireAsync(
        RespireKey key,
        RespireExpiry expiry,
        RespireSetWhen when,
        ReadOnlySpan<(string Field, RespireValue Value)> fields,
        CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            return owner.Attach(SetExpireBorrowedAsync(key, expiry, when, fields, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<bool> SetExpireBorrowedAsync(
        RespireKey key,
        RespireExpiry expiry,
        RespireSetWhen when,
        ReadOnlySpan<(string Field, RespireValue Value)> fields,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        if (expiry.TryGetRelativeMilliseconds(out var milliseconds))
        {
            return SetExpireCore(key, "PX", milliseconds, hasValue: true, when, fields, cancellationToken, observation);
        }

        if (expiry.TryGetAbsoluteUnixMilliseconds(out var unixMilliseconds))
        {
            return SetExpireCore(key, "PXAT", unixMilliseconds, hasValue: true, when, fields, cancellationToken, observation);
        }

        if (expiry.IsKeep)
        {
            return SetExpireCore(key, "KEEPTTL", optionValue: 0, hasValue: false, when, fields, cancellationToken, observation);
        }

        if (expiry.IsNone)
        {
            return SetExpireCore(key, option: null, optionValue: 0, hasValue: false, when, fields, cancellationToken, observation);
        }

        throw new ArgumentException(
            "HSETEX expiry must be relative, absolute, RespireExpiry.Keep, or RespireExpiry.None.", nameof(expiry));
    }

    private ValueTask<string?[]> GetExpireCore(
        RespireKey key,
        string option,
        long optionValue,
        bool hasValue,
        ReadOnlySpan<string> fields,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.NullableStringArrayAsync(
            "HGETEX",
            new Cmd1N(
                RespireCommands.Hash.HGETEX.Verb,
                client.Key(in key),
                GetExFieldsBlock(option, optionValue, hasValue, fields)),
            cancellationToken, observation: observation);

    private ValueTask<bool> SetExpireCore(
        RespireKey key,
        string? option,
        long optionValue,
        bool hasValue,
        RespireSetWhen when,
        ReadOnlySpan<(string Field, RespireValue Value)> fields,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.FlagAsync(
            "HSETEX",
            new Cmd1N(
                RespireCommands.Hash.HSETEX.Verb,
                client.Key(in key),
                SetExFieldsBlock(option, optionValue, hasValue, when, fields)),
            cancellationToken, observation: observation);

    /// <summary>field value… — shared with the deferred (batch/transaction) facet.</summary>
    internal static RespireValue[] FieldValuePairs(ReadOnlySpan<(string Field, RespireValue Value)> fields)
    {
        var args = new RespireValue[fields.Length * 2];

        for (var i = 0; i < fields.Length; i++)
        {
            args[i * 2] = fields[i].Field;
            args[i * 2 + 1] = fields[i].Value;
        }

        return args;
    }

    internal static RespireValue[] ToValues(ReadOnlySpan<string> items)
    {
        var values = new RespireValue[items.Length];

        for (var i = 0; i < items.Length; i++)
        {
            values[i] = items[i];
        }

        return values;
    }

    internal static RespireValue[] FieldsBlock(ReadOnlySpan<string> fields)
    {
        ValidateFields(fields);
        var args = new RespireValue[2 + fields.Length];
        args[0] = "FIELDS";
        args[1] = fields.Length;

        for (var i = 0; i < fields.Length; i++)
        {
            args[2 + i] = fields[i];
        }

        return args;
    }

    internal static RespireValue[] FieldsBlock(ReadOnlySpan<RespireKey> fields)
    {
        if (fields.IsEmpty)
        {
            throw new ArgumentException("At least one hash field is required.", nameof(fields));
        }

        var args = new RespireValue[fields.Length + 2];
        args[0] = "FIELDS";
        args[1] = fields.Length;

        for (var i = 0; i < fields.Length; i++)
        {
            args[i + 2] = fields[i].Snapshot().AsValue();
        }

        return args;
    }

    internal static RespireValue[] ExpireFieldsBlock(
        long milliseconds, RespireExpireWhen when, ReadOnlySpan<string> fields)
    {
        ValidateFields(fields);
        var condition = KeyCommands.ExpireWhenToken(when);
        var args = new RespireValue[1 + (condition is null ? 0 : 1) + 2 + fields.Length];
        var index = 0;
        args[index++] = milliseconds;

        if (condition is not null)
        {
            args[index++] = condition;
        }

        args[index++] = "FIELDS";
        args[index++] = fields.Length;

        for (var i = 0; i < fields.Length; i++)
        {
            args[index++] = fields[i];
        }

        return args;
    }

    internal static RespireValue[] GetExFieldsBlock(
        string option, long optionValue, bool hasValue, ReadOnlySpan<string> fields)
    {
        ValidateFields(fields);
        var args = new RespireValue[1 + (hasValue ? 1 : 0) + 2 + fields.Length];
        var index = 0;
        args[index++] = option;

        if (hasValue)
        {
            args[index++] = optionValue;
        }

        args[index++] = "FIELDS";
        args[index++] = fields.Length;

        for (var i = 0; i < fields.Length; i++)
        {
            args[index++] = fields[i];
        }

        return args;
    }

    internal static RespireValue[] SetExFieldsBlock(
        string? option,
        long optionValue,
        bool hasValue,
        RespireSetWhen when,
        ReadOnlySpan<(string Field, RespireValue Value)> fields)
    {
        ValidateFieldPairs(fields);
        var condition = HashSetWhenToken(when);
        var args = new RespireValue[(condition is null ? 0 : 1) + (option is null ? 0 : 1) + 2
            + (hasValue ? 1 : 0) + fields.Length * 2];
        var index = 0;

        if (condition is not null)
        {
            args[index++] = condition;
        }

        if (option is not null)
        {
            args[index++] = option;
        }

        if (hasValue)
        {
            args[index++] = optionValue;
        }

        args[index++] = "FIELDS";
        args[index++] = fields.Length;

        for (var i = 0; i < fields.Length; i++)
        {
            args[index++] = fields[i].Field;
            args[index++] = fields[i].Value;
        }

        return args;
    }

    private static string? HashSetWhenToken(RespireSetWhen when) => when switch
    {
        RespireSetWhen.Always => null,
        RespireSetWhen.NotExists => "FNX",
        RespireSetWhen.Exists => "FXX",
        _ => throw new ArgumentOutOfRangeException(nameof(when), when, null),
    };

    private static void ValidateFields(ReadOnlySpan<string> fields)
    {
        if (fields.Length == 0)
        {
            throw new ArgumentException("At least one field is required.", nameof(fields));
        }
    }

    private static void ValidateFieldPairs(ReadOnlySpan<(string Field, RespireValue Value)> fields)
    {
        if (fields.Length == 0)
        {
            throw new ArgumentException("At least one field/value pair is required.", nameof(fields));
        }
    }
}
