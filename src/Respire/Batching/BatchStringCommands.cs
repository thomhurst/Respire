using System.Diagnostics.CodeAnalysis;
using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;
using Respire.Serialization;

namespace Respire;

/// <summary>
/// String (plain value) commands queued on a <see cref="RespireBatch"/> or
/// <see cref="RespireTransaction"/>. Mirrors <see cref="IRespireStringCommands"/>: same names and
/// parameter shapes, but each call returns a <see cref="RespirePending{T}"/> instead of awaiting,
/// and cancellation belongs to the execute/commit call. <c>GetLeaseAsync</c> has no deferred form —
/// a lease borrows the reply's pooled memory, which is released once the batch completes.
/// </summary>
public partial interface IRespireBatchStringCommands
{
    /// <summary>Gets a key's value as a string, or null when missing. Redis: GET.</summary>
    RespirePending<string?> GetString(RespireKey key);

    /// <summary>Gets a key's value deserialized as <typeparamref name="T"/>, or default when missing. Redis: GET.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    RespirePending<T?> Get<T>(RespireKey key);

    /// <summary>Gets a typed value while reporting whether the key existed. Redis: GET.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    RespirePending<RespireGetResult<T>> TryGet<T>(RespireKey key);

    /// <summary>Gets a key's raw bytes, or null when missing. Redis: GET.</summary>
    RespirePending<byte[]?> GetBytes(RespireKey key);

    /// <summary>
    /// Sets a key. The pending is false when a <paramref name="when"/> condition was not met. Redis: SET.
    /// </summary>
    RespirePending<bool> Set(
        RespireKey key,
        RespireValue value,
        RespireExpiry expiry = default,
        RespireSetWhen when = RespireSetWhen.Always);

    /// <summary>Sets a key to a serialized <typeparamref name="T"/>. Redis: SET.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    RespirePending<bool> Set<T>(
        RespireKey key,
        T value,
        RespireExpiry expiry = default,
        RespireSetWhen when = RespireSetWhen.Always);

    /// <summary>Sets a key and returns its previous value. Redis: SET … GET.</summary>
    RespirePending<string?> GetAndSet(
        RespireKey key, RespireValue value, RespireExpiry expiry = default, RespireSetWhen when = RespireSetWhen.Always);

    /// <summary>
    /// Sets a serialized <typeparamref name="T"/> and deserializes the previous value.
    /// Redis: SET … GET.
    /// </summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    RespirePending<T?> GetAndSet<T>(
        RespireKey key, T value, RespireExpiry expiry = default, RespireSetWhen when = RespireSetWhen.Always);

    /// <summary>Gets a key's value and deletes the key. Redis: GETDEL.</summary>
    RespirePending<string?> GetAndDelete(RespireKey key);

    /// <summary>Gets and deserializes a key's value, then deletes the key. Redis: GETDEL.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    RespirePending<T?> GetAndDelete<T>(RespireKey key);

    /// <summary>Gets a key's value and updates or removes its expiry. Redis: GETEX.</summary>
    RespirePending<string?> GetAndExpire(RespireKey key, RespireExpiry expiry);

    /// <summary>Gets and deserializes a key's value, then updates or removes its expiry. Redis: GETEX.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    RespirePending<T?> GetAndExpire<T>(RespireKey key, RespireExpiry expiry);

    /// <summary>
    /// Gets a key's value and its remaining time to live in one atomic step. Redis: GET and PTTL in one Lua script (EVAL).
    /// </summary>
    /// <remarks>
    /// The server must allow Lua scripts. Matches <see cref="IRespireStringCommands.GetWithTimeToLiveAsync(RespireKey, CancellationToken)"/>.
    /// </remarks>
    RespirePending<RespireValueWithTtl<string>> GetWithTimeToLive(RespireKey key);

    /// <summary>
    /// Gets and deserializes a key's value and reads its remaining time to live in one atomic step.
    /// Redis: GET and PTTL in one Lua script (EVAL).
    /// </summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    RespirePending<RespireValueWithTtl<T>> GetWithTimeToLive<T>(RespireKey key);

    /// <summary>Appends to a string and returns the new length. Redis: APPEND.</summary>
    RespirePending<long> Append(RespireKey key, RespireValue value);

    /// <summary>The string's length in bytes (0 when missing). Redis: STRLEN.</summary>
    RespirePending<long> Length(RespireKey key);

    /// <summary>A substring by byte offsets (negative offsets count from the end). Redis: GETRANGE.</summary>
    RespirePending<string> GetRange(RespireKey key, long start, long end);

    /// <summary>Overwrites bytes from a zero-based offset and returns the new length. Redis: SETRANGE.</summary>
    RespirePending<long> SetRange(RespireKey key, long offset, RespireValue value);

    /// <summary>Atomically adds <paramref name="by"/> and returns the new value. Redis: INCR when <paramref name="by"/> is 1, INCRBY otherwise.</summary>
    RespirePending<long> Increment(RespireKey key, long by = 1);

    /// <summary>Atomically adds a floating-point delta and returns the new value. Pass a negative delta to subtract. Redis: INCRBYFLOAT.</summary>
    RespirePending<double> Increment(RespireKey key, double by);

    /// <summary>Atomically subtracts <paramref name="by"/> and returns the new value. Redis: DECR when <paramref name="by"/> is 1, DECRBY otherwise.</summary>
    RespirePending<long> Decrement(RespireKey key, long by = 1);

    /// <summary>Gets many keys in one round trip; missing keys yield null. Redis: MGET.</summary>
    RespirePending<string?[]> GetMany(params ReadOnlySpan<RespireKey> keys);

    /// <summary>Gets and deserializes many keys; missing keys yield default. Redis: MGET.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    RespirePending<T?[]> GetMany<T>(params ReadOnlySpan<RespireKey> keys);

    /// <summary>Sets many keys atomically; the pending is true once the server replies OK. Redis: MSET.</summary>
    RespirePending<bool> SetMany(params ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs);

    /// <summary>Atomically sets every pair only when all keys are absent; the pending is false without any writes if a key exists. Redis: MSETNX.</summary>
    /// <remarks>Requires at least one pair. Cluster keys must share a slot after prefixing. Binary buffers must remain unchanged until execution completes.</remarks>
    RespirePending<bool> SetManyIfNotExists(params ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs);

    /// <summary>Atomically sets many keys with a shared expiry. Redis: MSETEX.</summary>
    RespirePending<bool> SetManyExpire(
        RespireExpiry expiry,
        params ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs);

    /// <summary>Atomically sets many keys with a shared expiry and an NX/XX condition. Redis: MSETEX.</summary>
    RespirePending<bool> SetManyExpire(
        RespireExpiry expiry,
        RespireSetWhen when,
        params ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs);

    /// <summary>Returns the longest common subsequence. Redis: LCS.</summary>
    RespirePending<string> Lcs(RespireKey firstKey, RespireKey secondKey);

    /// <summary>Returns the length of the longest common subsequence. Redis: LCS LEN.</summary>
    RespirePending<long> LcsLength(RespireKey firstKey, RespireKey secondKey);
}

internal sealed partial class BatchStringCommands(IPendingSink sink) : IRespireBatchStringCommands
{
    public RespirePending<string?> GetString(RespireKey key)
        => sink.Add<Cmd1, string?>(
            "GET", new Cmd1(Verbs.Get, sink.Client.Key(in key)),
            static (c, v) => ResponseReader.StringOrNull(in v));

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public RespirePending<T?> Get<T>(RespireKey key)
        => sink.Add<Cmd1, T?>(
            "GET", new Cmd1(Verbs.Get, sink.Client.Key(in key)),
            static (c, v) => c.DeserializeBorrowed<T>(in v));

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public RespirePending<RespireGetResult<T>> TryGet<T>(RespireKey key)
        => sink.Add<Cmd1, RespireGetResult<T>>(
            "GET", new Cmd1(Verbs.Get, sink.Client.Key(in key)),
            static (c, v) => c.TryDeserializeBorrowed<T>(in v));

    public RespirePending<byte[]?> GetBytes(RespireKey key)
        => sink.Add<Cmd1, byte[]?>(
            "GET", new Cmd1(Verbs.Get, sink.Client.Key(in key)),
            static (c, v) => ResponseReader.BytesOrNull(in v));

    public RespirePending<bool> Set(
        RespireKey key, RespireValue value, RespireExpiry expiry = default, RespireSetWhen when = RespireSetWhen.Always)
    {
        RespireValue.ThrowIfNull(value, nameof(value));
        SetCommand.ValidateExpiry(expiry);
        SetCommand.ValidateWhen(when);
        return sink.Add<SetCommand, bool>(
            "SET",
            new SetCommand(sink.Client.Key(in key), value, expiry, when, returnOld: false),
            static (c, v) => ResponseReader.OkOrNull(in v));
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public RespirePending<bool> Set<T>(
        RespireKey key, T value, RespireExpiry expiry = default, RespireSetWhen when = RespireSetWhen.Always)
    {
        SetCommand.ValidateExpiry(expiry);
        SetCommand.ValidateWhen(when);
        return sink.Add<SetCommand, bool>(
            "SET",
            new SetCommand(sink.Client.Key(in key), sink.Client.Serialize(value), expiry, when, returnOld: false),
            static (c, v) => ResponseReader.OkOrNull(in v));
    }

    public RespirePending<string?> GetAndSet(
        RespireKey key, RespireValue value, RespireExpiry expiry = default, RespireSetWhen when = RespireSetWhen.Always)
    {
        RespireValue.ThrowIfNull(value, nameof(value));
        SetCommand.ValidateExpiry(expiry);
        SetCommand.ValidateWhen(when);
        return sink.Add<SetCommand, string?>(
            "SET",
            new SetCommand(sink.Client.Key(in key), value, expiry, when, returnOld: true),
            static (c, v) => ResponseReader.StringOrNull(in v));
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public RespirePending<T?> GetAndSet<T>(
        RespireKey key, T value, RespireExpiry expiry = default, RespireSetWhen when = RespireSetWhen.Always)
    {
        SetCommand.ValidateExpiry(expiry);
        SetCommand.ValidateWhen(when);
        return sink.Add<SetCommand, T?>(
            "SET",
            new SetCommand(sink.Client.Key(in key), sink.Client.Serialize(value), expiry, when, returnOld: true),
            static (c, v) => c.DeserializeBorrowed<T>(in v));
    }

    public RespirePending<string?> GetAndDelete(RespireKey key)
        => sink.Add<Cmd1, string?>(
            "GETDEL", new Cmd1(Verbs.GetDel, sink.Client.Key(in key)),
            static (c, v) => ResponseReader.StringOrNull(in v));

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public RespirePending<T?> GetAndDelete<T>(RespireKey key)
        => sink.Add<Cmd1, T?>(
            "GETDEL", new Cmd1(Verbs.GetDel, sink.Client.Key(in key)),
            static (c, v) => c.DeserializeBorrowed<T>(in v));

    public RespirePending<string?> GetAndExpire(RespireKey key, RespireExpiry expiry)
    {
        GetExCommand.ValidateExpiry(expiry);
        return sink.Add<GetExCommand, string?>(
            "GETEX", new GetExCommand(sink.Client.Key(in key), expiry),
            static (c, v) => ResponseReader.StringOrNull(in v));
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public RespirePending<T?> GetAndExpire<T>(RespireKey key, RespireExpiry expiry)
    {
        GetExCommand.ValidateExpiry(expiry);
        return sink.Add<GetExCommand, T?>(
            "GETEX", new GetExCommand(sink.Client.Key(in key), expiry),
            static (c, v) => c.DeserializeBorrowed<T>(in v));
    }

    public RespirePending<RespireValueWithTtl<string>> GetWithTimeToLive(RespireKey key)
        => AddGetWithTimeToLive(key, static (c, v) => v.IsNull
            ? default
            : new RespireValueWithTtl<string>(
                ResponseReader.StringOrNull(in v.AsArray()[0]), ReadTimeToLive(in v)));

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public RespirePending<RespireValueWithTtl<T>> GetWithTimeToLive<T>(RespireKey key)
        => AddGetWithTimeToLive(key, static (c, v) => v.IsNull
            ? default
            : new RespireValueWithTtl<T>(c.DeserializeBorrowed<T>(in v.AsArray()[0]), ReadTimeToLive(in v)));

    private RespirePending<TResult> AddGetWithTimeToLive<TResult>(
        RespireKey key, Func<RespireClient, RespValue, TResult> convert)
    {
        var script = StringCommands.GetWithTimeToLiveScript;
        var tail = sink.Client.BuildScriptTailFromSpans([key], []);
        var command = new BatchScriptCommand(script.EvalVerb, script.Source, tail, keyCount: 1, script.RetryCategory, script: script);
        return sink.Add<BatchScriptCommand, TResult>(script.EvalOperation, command, [key], convert);
    }

    private static RespireTtlResult ReadTimeToLive(in RespValue value)
        => RespireTtlResult.FromRedisMilliseconds(ResponseReader.Integer(in value.AsArray()[1]));

    public RespirePending<long> Append(RespireKey key, RespireValue value)
    {
        RespireValue.ThrowIfNull(value, nameof(value));
        return sink.Add<Cmd2, long>(
            "APPEND", new Cmd2(Verbs.Append, sink.Client.Key(in key), value),
            static (c, v) => ResponseReader.Integer(in v));
    }

    public RespirePending<long> Length(RespireKey key)
        => sink.Add<Cmd1, long>(
            "STRLEN", new Cmd1(Verbs.StrLen, sink.Client.Key(in key)),
            static (c, v) => ResponseReader.Integer(in v));

    public RespirePending<string> GetRange(RespireKey key, long start, long end)
        => sink.Add<Cmd3, string>(
            "GETRANGE", new Cmd3(Verbs.GetRange, sink.Client.Key(in key), start, end),
            static (c, v) => ResponseReader.String(in v));

    public RespirePending<long> SetRange(RespireKey key, long offset, RespireValue value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        RespireValue.ThrowIfNull(value, nameof(value));
        return sink.Add<Cmd3, long>(
            "SETRANGE", new Cmd3(Verbs.SetRange, sink.Client.Key(in key), offset, value),
            static (c, v) => ResponseReader.Integer(in v));
    }

    public RespirePending<long> Increment(RespireKey key, long by = 1)
        => sink.Add<IncrementCommand, long>(
            by == 1 ? "INCR" : "INCRBY",
            new IncrementCommand(Verbs.Incr, Verbs.IncrBy, sink.Client.Key(in key), by),
            static (c, v) => ResponseReader.Integer(in v));

    public RespirePending<double> Increment(RespireKey key, double by)
        => sink.Add<Cmd2, double>(
            "INCRBYFLOAT", new Cmd2(Verbs.IncrByFloat, sink.Client.Key(in key), by),
            static (c, v) => ResponseReader.Double(in v));

    public RespirePending<long> Decrement(RespireKey key, long by = 1)
        => sink.Add<IncrementCommand, long>(
            by == 1 ? "DECR" : "DECRBY",
            new IncrementCommand(Verbs.Decr, Verbs.DecrBy, sink.Client.Key(in key), by),
            static (c, v) => ResponseReader.Integer(in v));

    public RespirePending<string?[]> GetMany(params ReadOnlySpan<RespireKey> keys)
    {
        return sink.Add<CmdN, string?[]>(
            "MGET", new CmdN(Verbs.MGet, sink.Client.MapKeys(keys)),
            keys,
            static (c, v) => ResponseReader.NullableStringArray(in v));
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public RespirePending<T?[]> GetMany<T>(params ReadOnlySpan<RespireKey> keys)
    {
        return sink.Add<CmdN, T?[]>(
            "MGET", new CmdN(Verbs.MGet, sink.Client.MapKeys(keys)),
            keys,
            static (c, v) => c.DeserializeNullableArray<T>(in v));
    }

    public RespirePending<bool> SetMany(params ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs)
    {
        return sink.Add<CmdN, bool>(
            "MSET", new CmdN(Verbs.MSet, StringCommands.SetManyArgs(sink.Client, pairs)),
            pairs,
            static (c, v) => ResponseReader.Ok(in v));
    }

    public RespirePending<bool> SetManyIfNotExists(params ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs)
        => sink.Add<CmdN, bool>(
            "MSETNX", new CmdN(RespireCommands.String.MSETNX.Verb, StringCommands.SetManyIfNotExistsArgs(sink.Client, pairs)),
            pairs,
            static (c, v) => ResponseReader.Flag(in v));

    public RespirePending<bool> SetManyExpire(
        RespireExpiry expiry,
        params ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs)
        => SetManyExpire(expiry, RespireSetWhen.Always, pairs);

    public RespirePending<bool> SetManyExpire(
        RespireExpiry expiry,
        RespireSetWhen when,
        params ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs)
    {
        return sink.Add<MSetExCommand, bool>(
            "MSETEX",
            new MSetExCommand(
                RespireCommands.String.MSETEX.Verb,
                StringCommands.SetManyExpireArgs(sink.Client, expiry, when, pairs)),
            pairs,
            static (c, v) => ResponseReader.Flag(in v));
    }

    public RespirePending<string> Lcs(RespireKey firstKey, RespireKey secondKey)
    {
        return sink.Add<Cmd2, string>(
            "LCS",
            new Cmd2(RespireCommands.String.LCS.Verb, sink.Client.Key(in firstKey), sink.Client.Key(in secondKey)),
            firstKey, secondKey,
            static (c, v) => ResponseReader.String(in v));
    }

    public RespirePending<long> LcsLength(RespireKey firstKey, RespireKey secondKey)
    {
        return sink.Add<Cmd3, long>(
            "LCS",
            new Cmd3(RespireCommands.String.LCS.Verb, sink.Client.Key(in firstKey), sink.Client.Key(in secondKey), "LEN"),
            firstKey, secondKey,
            static (c, v) => ResponseReader.Integer(in v));
    }

}
