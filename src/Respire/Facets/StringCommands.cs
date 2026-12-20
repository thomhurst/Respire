using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Respire.Commands;
using Respire.Internal;
using Respire.Serialization;

namespace Respire;

/// <summary>Condition for SET-style writes.</summary>
public enum RespireSetWhen
{
    /// <summary>Unconditional write.</summary>
    Always,

    /// <summary>
    /// Only write when the target does not exist. Maps to NX for string and geo commands,
    /// HSETNX for a single hash field, and FNX for multi-field hash expiry writes.
    /// </summary>
    NotExists,

    /// <summary>
    /// Only write when the target exists. Maps to XX for string and geo commands, and FXX for
    /// hash-field writes.
    /// </summary>
    Exists,
}

/// <summary>
/// String (plain value) commands. Unlike collection facets' <c>CountAsync</c>,
/// <see cref="LengthAsync"/> returns a byte length.
/// </summary>
public partial interface IRespireStringCommands
{
    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    [OverloadResolutionPriority(1)]
    ValueTask<string?[]> GetManyAsync(RespireKey key, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    [OverloadResolutionPriority(1)]
    ValueTask<T?[]> GetManyAsync<T>(RespireKey key, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<bool> SetManyAsync((RespireKey Key, RespireValue Value) pairs, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<bool> SetManyIfNotExistsAsync((RespireKey Key, RespireValue Value) pairs, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<bool> SetManyExpireAsync(RespireExpiry expiry, (RespireKey Key, RespireValue Value) pairs, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<bool> SetManyExpireAsync(RespireExpiry expiry, RespireSetWhen when, (RespireKey Key, RespireValue Value) pairs, CancellationToken cancellationToken);

    /// <summary>Gets a key's value as a string, or null when missing. Redis: GET.</summary>
    ValueTask<string?> GetStringAsync(RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>Gets a key's value deserialized as <typeparamref name="T"/>, or default when missing. Redis: GET.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<T?> GetAsync<T>(RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a key's value deserialized as <typeparamref name="T"/>, reporting presence separately
    /// so a missing key is distinguishable from a stored <c>default(T)</c>. Callers can instead
    /// make a value type nullable, such as <c>GetAsync&lt;int?&gt;</c>; this form keeps
    /// <typeparamref name="T"/> non-nullable and exposes an explicit presence flag. Redis: GET.
    /// </summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<RespireGetResult<T>> TryGetAsync<T>(RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>Gets a key's raw bytes, or null when missing. Redis: GET.</summary>
    ValueTask<byte[]?> GetBytesAsync(RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a key's value as a readable stream, or null when missing. The stream holds this
    /// connection's receive path until consumed or disposed, so later replies may wait behind it;
    /// always dispose it. Waiting for the caller to read does not count toward the connection's
    /// idle-read timeout. Cancelling <paramref name="cancellationToken"/> after the stream is
    /// returned unblocks its reader and abandons the remaining payload. The receive loop drains
    /// the rest of the frame to preserve reply order; a retired connection closes promptly instead.
    /// This path bypasses the client-side value cache. Redis: GET.
    /// </summary>
    ValueTask<Stream?> GetStreamAsync(RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a key's value as a zero-copy lease over pooled memory — dispose it. Redis: GET.
    /// </summary>
    ValueTask<RespireLease> GetLeaseAsync(RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets a key. Returns false when a <paramref name="when"/> condition was not met. Redis: SET.
    /// </summary>
    /// <remarks>
    /// Keep binary input unchanged until the returned operation completes, including exceptional
    /// completion. Large array-backed values can be sent directly from caller memory. Cancellation
    /// and command deadlines may therefore wait for an accepted socket write to finish.
    /// Configure <see cref="RespireOptions.GatheredWriteStallTimeout"/> to abort a borrowed socket
    /// write that makes no completed send progress. With that watchdog disabled, caller completion
    /// can wait until the peer resumes reading, the socket fails, or the client is disposed.
    /// </remarks>
    ValueTask<bool> SetAsync(
        RespireKey key,
        RespireValue value,
        RespireExpiry expiry = default,
        RespireSetWhen when = RespireSetWhen.Always,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets a key from exactly <paramref name="length"/> bytes read from <paramref name="value"/>,
    /// streaming the payload in bounded chunks. Redis: SET.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The stream remains open. Normal streaming does not seek it; when a seekable stream is replayed
    /// after a cluster redirect, Respire seeks to the position captured when this method is called.
    /// Respire reads no more than
    /// <paramref name="length"/> bytes; any surplus bytes are left unread in the stream. A seekable
    /// stream with fewer remaining bytes is rejected before anything is sent. Respire reads the first
    /// chunk (up to 32 KiB) before it sends anything, so a source that fails, ends early
    /// (<see cref="EndOfStreamException"/>), is cancelled or times out within that chunk throws
    /// without sending a command header. The client discards the rented upload connection;
    /// multiplexed connections are unaffected. The source has still been read, so retry with a
    /// fresh or rewound source. On a cluster client, if the node loses its slots during that
    /// first read, the held chunk is sent to the new owner only when each completed read reported
    /// its byte count. A canceled or faulted read with an unknown byte count fails instead of retrying
    /// a potentially shifted payload. A failure after the
    /// first chunk closes the connection.
    /// </para>
    /// <para>
    /// The next source read starts while the current chunk is written. Respire runs source reads
    /// away from the connection write path, so a custom stream that blocks synchronously before
    /// returning from <see cref="Stream.ReadAsync(Memory{byte}, CancellationToken)"/> does not
    /// prevent cancellation or a failed socket write from being observed. Cancellation cannot stop
    /// a synchronous read already in progress; that read can continue in the background until the
    /// stream returns.
    /// </para>
    /// <para>
    /// <b>The upload uses a dedicated pooled connection.</b> A slow source does not delay commands
    /// sent through the client's multiplexed connections.
    /// </para>
    /// <para>
    /// <b><paramref name="cancellationToken"/> closes the upload connection mid-upload.</b> Once the header
    /// is queued, cancellation, a source read failure or a timeout before the complete
    /// RESP frame has been written to the socket closes the connection to preserve framing, even if
    /// the frame terminator is already queued. Commands sent through the client's multiplexed
    /// connections are unaffected. After the frame is
    /// written, cancellation abandons the reply wait and the command may still execute. The
    /// client still discards the cancelled upload's lease rather than returning it to the idle pool.
    /// </para>
    /// <para>
    /// The command timeout covers the whole upload, including every source read and socket write.
    /// Respire does not replay a streamed write after a transport failure once its header is sent.
    /// Explicit Cluster <c>MOVED</c>/<c>ASK</c>
    /// redirects are followed when the source is a seekable stream or an in-memory sequence; a
    /// non-seekable stream returns the redirect to the caller because its source cannot be replayed.
    /// For a seekable stream, the position when this method is called is the replay point.
    /// Each call always takes the streaming path, which costs a few
    /// small allocations per call; use the <see cref="RespireValue"/> overload for small values.
    /// </para>
    /// </remarks>
    ValueTask<bool> SetAsync(
        RespireKey key,
        Stream value,
        long length,
        RespireExpiry expiry = default,
        RespireSetWhen when = RespireSetWhen.Always,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets a key from a sequence, copying its segments straight into the connection's write
    /// buffer in bounded chunks instead of combining them into one payload buffer. Redis: SET.
    /// </summary>
    /// <remarks>
    /// The sequence's memory must stay unchanged until the returned task completes. Connection
    /// ownership, cancellation and timeout behavior match the <see cref="Stream"/> overload,
    /// except that an in-memory sequence cannot fail mid-read. Cluster <c>MOVED</c>/<c>ASK</c>
    /// redirects are followed by replaying the unchanged sequence. Every call takes the streaming
    /// path; use the <see cref="RespireValue"/> overload for small values.
    /// </remarks>
    ValueTask<bool> SetAsync(
        RespireKey key,
        ReadOnlySequence<byte> value,
        RespireExpiry expiry = default,
        RespireSetWhen when = RespireSetWhen.Always,
        CancellationToken cancellationToken = default);

    /// <summary>Sets a key to a serialized <typeparamref name="T"/>. Redis: SET.</summary>
    /// <remarks>
    /// Keep binary input unchanged until the returned operation completes, including exceptional
    /// completion. Large array-backed values can be sent directly from caller memory. Cancellation
    /// and command deadlines may therefore wait for an accepted socket write to finish.
    /// </remarks>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<bool> SetAsync<T>(
        RespireKey key,
        T value,
        RespireExpiry expiry = default,
        RespireSetWhen when = RespireSetWhen.Always,
        CancellationToken cancellationToken = default);

    /// <summary>Sets a key and returns its previous value. Redis: SET … GET.</summary>
    ValueTask<string?> GetAndSetAsync(
        RespireKey key,
        RespireValue value,
        RespireExpiry expiry = default,
        RespireSetWhen when = RespireSetWhen.Always,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets a serialized <typeparamref name="T"/> and deserializes the previous value.
    /// Redis: SET … GET.
    /// </summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<T?> GetAndSetAsync<T>(
        RespireKey key,
        T value,
        RespireExpiry expiry = default,
        RespireSetWhen when = RespireSetWhen.Always,
        CancellationToken cancellationToken = default);

    /// <summary>Gets a key's value and deletes the key. Redis: GETDEL.</summary>
    ValueTask<string?> GetAndDeleteAsync(RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>Gets and deserializes a key's value, then deletes the key. Redis: GETDEL.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<T?> GetAndDeleteAsync<T>(RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>Gets a key's value and updates or removes its expiry. Redis: GETEX.</summary>
    ValueTask<string?> GetAndExpireAsync(
        RespireKey key, RespireExpiry expiry, CancellationToken cancellationToken = default);

    /// <summary>Gets and deserializes a key's value, then updates or removes its expiry. Redis: GETEX.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<T?> GetAndExpireAsync<T>(
        RespireKey key, RespireExpiry expiry, CancellationToken cancellationToken = default);

    /// <summary>Appends to a string and returns the new length. Redis: APPEND.</summary>
    ValueTask<long> AppendAsync(RespireKey key, RespireValue value, CancellationToken cancellationToken = default);

    /// <summary>The string's length in bytes (0 when missing). Redis: STRLEN.</summary>
    ValueTask<long> LengthAsync(RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>A substring by byte offsets (negative offsets count from the end). Redis: GETRANGE.</summary>
    ValueTask<string> GetRangeAsync(RespireKey key, long start, long end, CancellationToken cancellationToken = default);

    /// <summary>Overwrites bytes from a zero-based offset and returns the new length. Redis: SETRANGE.</summary>
    ValueTask<long> SetRangeAsync(
        RespireKey key, long offset, RespireValue value, CancellationToken cancellationToken = default);

    /// <summary>Atomically adds <paramref name="by"/> and returns the new value. Redis: INCR when <paramref name="by"/> is 1, INCRBY otherwise.</summary>
    ValueTask<long> IncrementAsync(RespireKey key, long by = 1, CancellationToken cancellationToken = default);

    /// <summary>Atomically adds a floating-point delta and returns the new value. Pass a negative delta to subtract. Redis: INCRBYFLOAT.</summary>
    ValueTask<double> IncrementAsync(RespireKey key, double by, CancellationToken cancellationToken = default);

    /// <summary>Atomically subtracts <paramref name="by"/> and returns the new value. Redis: DECR when <paramref name="by"/> is 1, DECRBY otherwise.</summary>
    ValueTask<long> DecrementAsync(RespireKey key, long by = 1, CancellationToken cancellationToken = default);

    /// <summary>Gets many keys in one round trip; missing keys yield null. Redis: MGET.</summary>
    ValueTask<string?[]> GetManyAsync(params ReadOnlySpan<RespireKey> keys);

    /// <summary>Gets many keys in one round trip; missing keys yield null. Redis: MGET.</summary>
    ValueTask<string?[]> GetManyAsync(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken);

    /// <summary>Gets and deserializes many keys; missing keys yield default. Redis: MGET.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<T?[]> GetManyAsync<T>(params ReadOnlySpan<RespireKey> keys);

    /// <summary>Gets and deserializes many keys; missing keys yield default. Redis: MGET.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<T?[]> GetManyAsync<T>(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken);

    /// <summary>Sets many keys atomically; returns true on OK. Redis: MSET.</summary>
    ValueTask<bool> SetManyAsync(params ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs);

    /// <summary>Sets many keys atomically; returns true on OK. Redis: MSET.</summary>
    ValueTask<bool> SetManyAsync(
        ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs, CancellationToken cancellationToken);

    /// <summary>Atomically sets every pair only when all keys are absent; returns false without writing if any key exists. Redis: MSETNX.</summary>
    /// <remarks>Requires at least one pair. Cluster keys must share a slot after prefixing. Values are raw; binary buffers must remain unchanged until completion. Duplicate keys follow server semantics.</remarks>
    ValueTask<bool> SetManyIfNotExistsAsync(params ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs);

    /// <summary>Atomically sets every pair only when all keys are absent; returns false without writing if any key exists. Redis: MSETNX.</summary>
    /// <remarks>Requires at least one pair. Cluster keys must share a slot after prefixing. Values are raw; binary buffers must remain unchanged until completion. Duplicate keys follow server semantics.</remarks>
    ValueTask<bool> SetManyIfNotExistsAsync(
        ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically sets many keys with a shared expiry. Use
    /// <see cref="RespireCommands.String.MSETEX"/> directly for second-precision EX/EXAT forms.
    /// Redis: MSETEX.
    /// </summary>
    ValueTask<bool> SetManyExpireAsync(
        RespireExpiry expiry,
        params ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs);

    /// <summary>Atomically sets many keys with a shared expiry. Redis: MSETEX.</summary>
    ValueTask<bool> SetManyExpireAsync(
        RespireExpiry expiry,
        ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs,
        CancellationToken cancellationToken);

    /// <summary>Atomically sets many keys with a shared expiry and an NX/XX condition. Redis: MSETEX.</summary>
    ValueTask<bool> SetManyExpireAsync(
        RespireExpiry expiry,
        RespireSetWhen when,
        params ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs);

    /// <summary>Atomically sets many keys with a shared expiry and an NX/XX condition. Redis: MSETEX.</summary>
    ValueTask<bool> SetManyExpireAsync(
        RespireExpiry expiry,
        RespireSetWhen when,
        ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns the longest common subsequence. Use <see cref="LcsIndexAsync"/> for match ranges. Redis: LCS.
    /// </summary>
    /// <remarks>Both keys must share a Cluster slot after prefixing.</remarks>
    ValueTask<string> LcsAsync(
        RespireKey firstKey, RespireKey secondKey, CancellationToken cancellationToken = default);

    /// <summary>Returns the length of the longest common subsequence. Redis: LCS LEN.</summary>
    /// <remarks>Both keys must share a Cluster slot after prefixing.</remarks>
    ValueTask<long> LcsLengthAsync(
        RespireKey firstKey, RespireKey secondKey, CancellationToken cancellationToken = default);
}

internal sealed partial class StringCommands(RespireClient client) : IRespireStringCommands
{
    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    [OverloadResolutionPriority(1)]
    public ValueTask<string?[]> GetManyAsync(RespireKey key, CancellationToken cancellationToken)
        => GetManyAsync([key], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    [OverloadResolutionPriority(1)]
    public ValueTask<T?[]> GetManyAsync<T>(RespireKey key, CancellationToken cancellationToken)
        => GetManyAsync<T>([key], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<bool> SetManyAsync((RespireKey Key, RespireValue Value) pairs, CancellationToken cancellationToken)
        => SetManyAsync([pairs], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<bool> SetManyIfNotExistsAsync((RespireKey Key, RespireValue Value) pairs, CancellationToken cancellationToken)
        => SetManyIfNotExistsAsync([pairs], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<bool> SetManyExpireAsync(RespireExpiry expiry, (RespireKey Key, RespireValue Value) pairs, CancellationToken cancellationToken)
        => SetManyExpireAsync(expiry, [pairs], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<bool> SetManyExpireAsync(RespireExpiry expiry, RespireSetWhen when, (RespireKey Key, RespireValue Value) pairs, CancellationToken cancellationToken)
        => SetManyExpireAsync(expiry, when, [pairs], cancellationToken);

    // Hot single-key commands own only their preflight and pass an empty observation, so
    // the default standalone route dispatches natively. See RespireClient.RecordPreflightFailure.
    public ValueTask<string?> GetStringAsync(RespireKey key, CancellationToken cancellationToken = default)
        => client.CachedGetStringAsync(client.PreflightResolveKey(key), cancellationToken);

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<T?> GetAsync<T>(RespireKey key, CancellationToken cancellationToken = default)
        => client.CachedDeserializeAsync<T>(client.PreflightResolveKey(key), cancellationToken);

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<RespireGetResult<T>> TryGetAsync<T>(RespireKey key, CancellationToken cancellationToken = default)
        => client.CachedGetAsync(
            client.PreflightResolveKey(key),
            cancellationToken,
            static (RespireClient state, in Protocol.RespValue value) => state.TryDeserializeBorrowed<T>(in value));

    public ValueTask<byte[]?> GetBytesAsync(RespireKey key, CancellationToken cancellationToken = default)
        => client.CachedGetBytesAsync(client.PreflightResolveKey(key), cancellationToken);

    public ValueTask<Stream?> GetStreamAsync(RespireKey key, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<Stream?>.Start();

        try
        {
            return owner.Attach(GetStreamBorrowedAsync(key, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<Stream?> GetStreamBorrowedAsync(RespireKey key, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.SendBulkStreamAsync(
            "GET", new Cmd1(Verbs.Get, client.Key(in key)), cancellationToken, observation: observation);

    public ValueTask<RespireLease> GetLeaseAsync(RespireKey key, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireLease>.Start();

        try
        {
            return owner.Attach(GetLeaseBorrowedAsync(key, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<RespireLease> GetLeaseBorrowedAsync(RespireKey key, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.LeaseAsync("GET", new Cmd1(Verbs.Get, client.Key(in key)), cancellationToken, observation: observation);

    public ValueTask<bool> SetAsync(
        RespireKey key, RespireValue value, RespireExpiry expiry = default, RespireSetWhen when = RespireSetWhen.Always,
        CancellationToken cancellationToken = default)
    {
        var borrowed = DispatchResponseSource.DecoratedObservation;

        if (borrowed.IsOpen)
        {
            return SetBorrowedAsync(key, value, expiry, when, cancellationToken, borrowed);
        }

        SetCommand command;

        try
        {
            RespireValue.ThrowIfNull(value, nameof(value));
            SetCommand.ValidateExpiry(expiry);
            SetCommand.ValidateWhen(when);
            command = new SetCommand(client.Key(in key), value, expiry, when, returnOld: false);
        }
        catch (Exception error) { RespireClient.RecordPreflightFailure(error); throw; }

        return GatheredSetCommand.SendAsync(client, command, value, cancellationToken);
    }

    private ValueTask<bool> SetBorrowedAsync(
        RespireKey key, RespireValue value, RespireExpiry expiry, RespireSetWhen when,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        RespireValue.ThrowIfNull(value, nameof(value));
        SetCommand.ValidateExpiry(expiry);
        SetCommand.ValidateWhen(when);
        return GatheredSetCommand.SendAsync(client,
            new SetCommand(client.Key(in key), value, expiry, when, returnOld: false), value, cancellationToken, observation);
    }

    public ValueTask<bool> SetAsync(
        RespireKey key, Stream value, long length, RespireExpiry expiry = default,
        RespireSetWhen when = RespireSetWhen.Always, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            return owner.Attach(SetBorrowedAsync(key, value, length, expiry, when, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<bool> SetBorrowedAsync(
        RespireKey key, Stream value, long length, RespireExpiry expiry,
        RespireSetWhen when, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        ArgumentNullException.ThrowIfNull(value);

        if (!value.CanRead)
        {
            throw new ArgumentException("The source stream must be readable.", nameof(value));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(length);
        // A short seekable source is rejected before any bytes are written, so it cannot close
        // the shared connection mid-frame.
        if (TryGetRemainingLength(value, out var remaining) && remaining < length)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length,
                "The declared length exceeds the bytes remaining in the seekable source stream.");
        }

        SetCommand.ValidateExpiry(expiry);
        SetCommand.ValidateWhen(when);
        return client.OkOrNullAsync("SET",
            new StreamedSetCommand(client.Key(in key), value, length, expiry, when), cancellationToken, observation: observation);
    }

    public ValueTask<bool> SetAsync(
        RespireKey key, ReadOnlySequence<byte> value, RespireExpiry expiry = default,
        RespireSetWhen when = RespireSetWhen.Always, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            return owner.Attach(SetBorrowedAsync(key, value, expiry, when, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<bool> SetBorrowedAsync(
        RespireKey key, ReadOnlySequence<byte> value, RespireExpiry expiry,
        RespireSetWhen when, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        SetCommand.ValidateExpiry(expiry);
        SetCommand.ValidateWhen(when);
        return client.OkOrNullAsync("SET",
            new StreamedSetCommand(client.Key(in key), value, expiry, when), cancellationToken, observation: observation);
    }

    // Some wrapper streams report CanSeek but throw from Length or Position. Such a stream
    // skips the early check and is treated like any other non-seekable source.
    private static bool TryGetRemainingLength(Stream stream, out long remaining)
    {
        remaining = 0;

        if (!stream.CanSeek)
        {
            return false;
        }

        try
        {
            remaining = Math.Max(0, stream.Length - stream.Position);
            return true;
        }
        catch (Exception error) when (error is NotSupportedException or IOException)
        {
            return false;
        }
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<bool> SetAsync<T>(
        RespireKey key, T value, RespireExpiry expiry = default, RespireSetWhen when = RespireSetWhen.Always,
        CancellationToken cancellationToken = default)
    {
        RespireValue serialized;
        SetCommand command;
        byte[]? rental = null;
        var rentalClearLength = 0;

        try
        {
            SetCommand.ValidateExpiry(expiry);
            SetCommand.ValidateWhen(when);
            // A large serializer payload stays in its pooled rental: the borrowed write path keeps it
            // alive until every write finishes, so it needs no owned copy. Hooked clients copy because
            // the hook wrapper can complete before the write lease takes ownership.
            serialized = client.Core.Options.CommandHook is null
                ? client.Serialize(value, GatheredSetCommand.BorrowThreshold, out rental, out rentalClearLength)
                : client.Serialize(value);
            command = new SetCommand(client.Key(in key), serialized, expiry, when, returnOld: false);
        }
        catch (Exception error)
        {
            if (rental is not null)
            {
                PooledByteBufferWriter.ReturnDetached(rental, rentalClearLength);
            }

            RespireClient.RecordPreflightFailure(error);
            throw;
        }

        if (rental is null)
        {
            return GatheredSetCommand.SendAsync(client, command, serialized, cancellationToken);
        }

        serialized.TryGetByteMemory(out var memory);
        return GatheredSetCommand.SendRentedAsync(client, command, new ArraySegment<byte>(rental, 0, memory.Length),
            rental, rentalClearLength, cancellationToken);
    }

    public ValueTask<string?> GetAndSetAsync(
        RespireKey key,
        RespireValue value,
        RespireExpiry expiry = default,
        RespireSetWhen when = RespireSetWhen.Always,
        CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<string?>.Start();

        try
        {
            return owner.Attach(GetAndSetBorrowedAsync(key, value, expiry, when, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<string?> GetAndSetBorrowedAsync(
        RespireKey key,
        RespireValue value,
        RespireExpiry expiry,
        RespireSetWhen when,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        RespireValue.ThrowIfNull(value, nameof(value));
        SetCommand.ValidateExpiry(expiry);
        SetCommand.ValidateWhen(when);
        return client.StringOrNullAsync(
            "SET", new SetCommand(client.Key(in key), value, expiry, when, returnOld: true),
            cancellationToken, observation: observation);
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<T?> GetAndSetAsync<T>(
        RespireKey key,
        T value,
        RespireExpiry expiry = default,
        RespireSetWhen when = RespireSetWhen.Always,
        CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<T?>.Start();

        try
        {
            return owner.Attach(GetAndSetBorrowedAsync<T>(key, value, expiry, when, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private ValueTask<T?> GetAndSetBorrowedAsync<T>(
        RespireKey key,
        T value,
        RespireExpiry expiry,
        RespireSetWhen when,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        SetCommand.ValidateExpiry(expiry);
        SetCommand.ValidateWhen(when);
        return client.DeserializeAsync<T, SetCommand>(
            "SET", new SetCommand(client.Key(in key), client.Serialize(value), expiry, when, returnOld: true),
            cancellationToken, observation: observation);
    }

    public ValueTask<string?> GetAndDeleteAsync(RespireKey key, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<string?>.Start();

        try
        {
            return owner.Attach(GetAndDeleteBorrowedAsync(key, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<string?> GetAndDeleteBorrowedAsync(RespireKey key, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.StringOrNullAsync("GETDEL", new Cmd1(Verbs.GetDel, client.Key(in key)), cancellationToken, observation: observation);

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<T?> GetAndDeleteAsync<T>(RespireKey key, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<T?>.Start();

        try
        {
            return owner.Attach(GetAndDeleteBorrowedAsync<T>(key, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private ValueTask<T?> GetAndDeleteBorrowedAsync<T>(RespireKey key, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.DeserializeAsync<T, Cmd1>(
            "GETDEL", new Cmd1(Verbs.GetDel, client.Key(in key)), cancellationToken, observation: observation);

    public ValueTask<string?> GetAndExpireAsync(
        RespireKey key, RespireExpiry expiry, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<string?>.Start();

        try
        {
            return owner.Attach(GetAndExpireBorrowedAsync(key, expiry, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<string?> GetAndExpireBorrowedAsync(
        RespireKey key, RespireExpiry expiry, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        GetExCommand.ValidateExpiry(expiry);
        return client.StringOrNullAsync(
            "GETEX", new GetExCommand(client.Key(in key), expiry), cancellationToken, observation: observation);
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<T?> GetAndExpireAsync<T>(
        RespireKey key, RespireExpiry expiry, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<T?>.Start();

        try
        {
            return owner.Attach(GetAndExpireBorrowedAsync<T>(key, expiry, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private ValueTask<T?> GetAndExpireBorrowedAsync<T>(
        RespireKey key, RespireExpiry expiry, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        GetExCommand.ValidateExpiry(expiry);
        return client.DeserializeAsync<T, GetExCommand>(
            "GETEX", new GetExCommand(client.Key(in key), expiry), cancellationToken, observation: observation);
    }

    public ValueTask<long> AppendAsync(RespireKey key, RespireValue value, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<long>.Start();

        try
        {
            return owner.Attach(AppendBorrowedAsync(key, value, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<long> AppendBorrowedAsync(RespireKey key, RespireValue value, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        RespireValue.ThrowIfNull(value, nameof(value));
        return client.IntegerAsync("APPEND", new Cmd2(Verbs.Append, client.Key(in key), value), cancellationToken, observation: observation);
    }

    public ValueTask<long> LengthAsync(RespireKey key, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<long>.Start();

        try
        {
            return owner.Attach(LengthBorrowedAsync(key, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<long> LengthBorrowedAsync(RespireKey key, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.IntegerAsync("STRLEN", new Cmd1(Verbs.StrLen, client.Key(in key)), cancellationToken, observation: observation);

    public ValueTask<string> GetRangeAsync(RespireKey key, long start, long end, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<string>.Start();

        try
        {
            return owner.Attach(GetRangeBorrowedAsync(key, start, end, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<string> GetRangeBorrowedAsync(RespireKey key, long start, long end, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.StringAsync("GETRANGE", new Cmd3(Verbs.GetRange, client.Key(in key), start, end), cancellationToken, observation: observation);

    public ValueTask<long> SetRangeAsync(
        RespireKey key, long offset, RespireValue value, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<long>.Start();

        try
        {
            return owner.Attach(SetRangeBorrowedAsync(key, offset, value, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<long> SetRangeBorrowedAsync(
        RespireKey key, long offset, RespireValue value, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        RespireValue.ThrowIfNull(value, nameof(value));
        return client.IntegerAsync(
            "SETRANGE", new Cmd3(Verbs.SetRange, client.Key(in key), offset, value), cancellationToken, observation: observation);
    }

    public ValueTask<long> IncrementAsync(RespireKey key, long by = 1, CancellationToken cancellationToken = default)
        => client.IntegerAsync(
            by == 1 ? "INCR" : "INCRBY",
            new IncrementCommand(Verbs.Incr, Verbs.IncrBy, client.PreflightKey(in key), by), cancellationToken);

    public ValueTask<double> IncrementAsync(RespireKey key, double by, CancellationToken cancellationToken = default)
        => client.DoubleAsync("INCRBYFLOAT", new Cmd2(Verbs.IncrByFloat, client.PreflightKey(in key), by), cancellationToken);

    public ValueTask<long> DecrementAsync(RespireKey key, long by = 1, CancellationToken cancellationToken = default)
        => client.IntegerAsync(
            by == 1 ? "DECR" : "DECRBY",
            new IncrementCommand(Verbs.Decr, Verbs.DecrBy, client.PreflightKey(in key), by), cancellationToken);

    public ValueTask<string?[]> GetManyAsync(params ReadOnlySpan<RespireKey> keys)
    {
        if (SkipsGetManyOwner)
        {
            return GetManyStandaloneAsync(keys, CancellationToken.None, default);
        }

        var owner = DispatchResponseSource<string?[]>.Start();

        try
        {
            return owner.Attach(GetManyBorrowedAsync(keys, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<string?[]> GetManyBorrowedAsync(ReadOnlySpan<RespireKey> keys, RespireTelemetry.ErrorObservation observation)
        => GetManyBorrowedAsync(keys, CancellationToken.None, observation);

    public ValueTask<string?[]> GetManyAsync(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken)
    {
        if (SkipsGetManyOwner)
        {
            return GetManyStandaloneAsync(keys, cancellationToken, default);
        }

        var owner = DispatchResponseSource<string?[]>.Start();

        try
        {
            return owner.Attach(GetManyBorrowedAsync(keys, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<string?[]> GetManyBorrowedAsync(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => UsesStandaloneGetMany
            ? GetManyStandaloneAsync(keys, cancellationToken, observation)
            : client.CachedGetManyAsync(
                keys,
                cancellationToken,
                static (RespireClient _, in Protocol.RespValue value) => value.IsNull ? null : value.AsString(), observation: observation);

    // Standalone uncached MGET without a command hook owns only its preflight and passes an
    // empty observation, so the default route dispatches natively (see
    // RespireClient.RecordPreflightFailure and RespireClient.HasCommandHook). Up to five keys
    // are sent without a RespireValue[]. Cached, Cluster and hooked reads keep their dispatch owner.
    private bool UsesStandaloneGetMany => client.ReadCache is null && client.Core.Cluster is null;

    private bool SkipsGetManyOwner => UsesStandaloneGetMany && !client.HasCommandHook;

    private ValueTask<string?[]> GetManyStandaloneAsync(
        ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        return keys.Length switch
        {
            1 => client.NullableStringArrayAsync("MGET", new Cmd1(Verbs.MGet, Key(0, keys)), cancellationToken, observation: observation),
            2 => client.NullableStringArrayAsync(
                "MGET", new Cmd2(Verbs.MGet, Key(0, keys), Key(1, keys)), cancellationToken, observation: observation),
            3 => client.NullableStringArrayAsync(
                "MGET", new Cmd3(Verbs.MGet, Key(0, keys), Key(1, keys), Key(2, keys)), cancellationToken, observation: observation),
            4 => client.NullableStringArrayAsync(
                "MGET", new Cmd4(Verbs.MGet, Key(0, keys), Key(1, keys), Key(2, keys), Key(3, keys)), cancellationToken,
                observation: observation),
            5 => client.NullableStringArrayAsync(
                "MGET", new Cmd5(Verbs.MGet, Key(0, keys), Key(1, keys), Key(2, keys), Key(3, keys), Key(4, keys)), cancellationToken,
                observation: observation),
            _ => client.NullableStringArrayAsync(
                "MGET", new CmdN(Verbs.MGet, client.ObservedMapKeys(keys, observation)), cancellationToken, observation: observation),
        };

        RespireValue Key(int index, ReadOnlySpan<RespireKey> keys) => client.ObservedKey(in keys[index], observation);
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<T?[]> GetManyAsync<T>(params ReadOnlySpan<RespireKey> keys)
    {
        if (SkipsGetManyOwner)
        {
            return GetManyStandaloneAsync<T>(keys, CancellationToken.None, default);
        }

        var owner = DispatchResponseSource<T?[]>.Start();

        try
        {
            return owner.Attach(GetManyBorrowedAsync<T>(keys, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private ValueTask<T?[]> GetManyBorrowedAsync<T>(ReadOnlySpan<RespireKey> keys, RespireTelemetry.ErrorObservation observation)
        => GetManyBorrowedAsync<T>(keys, CancellationToken.None, observation);

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<T?[]> GetManyAsync<T>(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken)
    {
        if (SkipsGetManyOwner)
        {
            return GetManyStandaloneAsync<T>(keys, cancellationToken, default);
        }

        var owner = DispatchResponseSource<T?[]>.Start();

        try
        {
            return owner.Attach(GetManyBorrowedAsync<T>(keys, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private ValueTask<T?[]> GetManyBorrowedAsync<T>(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => UsesStandaloneGetMany
            ? GetManyStandaloneAsync<T>(keys, cancellationToken, observation)
            : client.CachedGetManyAsync(
                keys,
                cancellationToken,
                static (RespireClient client, in Protocol.RespValue value) => client.DeserializeBorrowed<T>(in value), observation: observation);

    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    private ValueTask<T?[]> GetManyStandaloneAsync<T>(
        ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        return keys.Length switch
        {
            1 => client.DeserializeNullableArrayAsync<T, Cmd1>(
                "MGET", new Cmd1(Verbs.MGet, Key(0, keys)), cancellationToken, observation: observation),
            2 => client.DeserializeNullableArrayAsync<T, Cmd2>(
                "MGET", new Cmd2(Verbs.MGet, Key(0, keys), Key(1, keys)), cancellationToken, observation: observation),
            3 => client.DeserializeNullableArrayAsync<T, Cmd3>(
                "MGET", new Cmd3(Verbs.MGet, Key(0, keys), Key(1, keys), Key(2, keys)), cancellationToken, observation: observation),
            4 => client.DeserializeNullableArrayAsync<T, Cmd4>(
                "MGET", new Cmd4(Verbs.MGet, Key(0, keys), Key(1, keys), Key(2, keys), Key(3, keys)), cancellationToken,
                observation: observation),
            5 => client.DeserializeNullableArrayAsync<T, Cmd5>(
                "MGET", new Cmd5(Verbs.MGet, Key(0, keys), Key(1, keys), Key(2, keys), Key(3, keys), Key(4, keys)), cancellationToken,
                observation: observation),
            _ => client.DeserializeNullableArrayAsync<T, CmdN>(
                "MGET", new CmdN(Verbs.MGet, client.ObservedMapKeys(keys, observation)), cancellationToken, observation: observation),
        };

        RespireValue Key(int index, ReadOnlySpan<RespireKey> keys) => client.ObservedKey(in keys[index], observation);
    }

    // Without a command hook, MSET owns only its preflight (key resolution) and passes an empty
    // observation, so the default standalone route dispatches natively; routes that need an
    // owner (Cluster splits, client caching, retries) get one from the dispatch helper. With a
    // hook it keeps a result owner, so hook rejection and early cancellation are reported. One
    // or two pairs are sent without a RespireValue[]. See RespireClient.RecordPreflightFailure
    // and RespireClient.HasCommandHook.
    public ValueTask<bool> SetManyAsync(params ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs)
        => SetManyCoreAsync(pairs, CancellationToken.None);

    public ValueTask<bool> SetManyAsync(
        ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs, CancellationToken cancellationToken)
        => SetManyCoreAsync(pairs, cancellationToken);

    private ValueTask<bool> SetManyCoreAsync(
        ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs, CancellationToken cancellationToken)
    {
        if (!client.HasCommandHook)
        {
            return SetManyCoreAsync(pairs, cancellationToken, default);
        }

        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            return owner.Attach(SetManyCoreAsync(pairs, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<bool> SetManyCoreAsync(
        ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation) => pairs.Length switch
        {
            1 => client.OkResultAsync(
                "MSET", new Cmd2(Verbs.MSet, client.ObservedKey(in pairs[0].Key, observation), pairs[0].Value), cancellationToken,
                observation: observation),
            2 => client.OkResultAsync(
                "MSET",
                new Cmd4(
                    Verbs.MSet, client.ObservedKey(in pairs[0].Key, observation), pairs[0].Value,
                    client.ObservedKey(in pairs[1].Key, observation), pairs[1].Value),
                cancellationToken, observation: observation),
            _ => client.OkResultAsync(
                "MSET", new CmdN(Verbs.MSet, ObservedSetManyArgs(pairs, observation)), cancellationToken, observation: observation),
        };

    private RespireValue[] ObservedSetManyArgs(
        ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs, RespireTelemetry.ErrorObservation observation)
    {
        if (!observation.IsEmpty)
        {
            return SetManyArgs(client, pairs);
        }

        try
        {
            return SetManyArgs(client, pairs);
        }
        catch (Exception error) { RespireClient.RecordPreflightFailure(error); throw; }
    }

    public ValueTask<bool> SetManyIfNotExistsAsync(params ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs)
    {
        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            return owner.Attach(SetManyIfNotExistsBorrowedAsync(pairs, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<bool> SetManyIfNotExistsBorrowedAsync(ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs, RespireTelemetry.ErrorObservation observation)
        => SetManyIfNotExistsBorrowedAsync(pairs, CancellationToken.None, observation);

    public ValueTask<bool> SetManyIfNotExistsAsync(
        ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs, CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            return owner.Attach(SetManyIfNotExistsBorrowedAsync(pairs, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<bool> SetManyIfNotExistsBorrowedAsync(
        ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        if (client.Core.Options.CommandHook is null && cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<bool>(cancellationToken);
        }

        return client.FlagAsync(
            "MSETNX", new CmdN(RespireCommands.String.MSETNX.Verb, SetManyIfNotExistsArgs(client, pairs)), cancellationToken, observation: observation);
    }

    public ValueTask<bool> SetManyExpireAsync(
        RespireExpiry expiry, params ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs)
    {
        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            return owner.Attach(SetManyExpireBorrowedAsync(expiry, pairs, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<bool> SetManyExpireBorrowedAsync(
        RespireExpiry expiry, ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs, RespireTelemetry.ErrorObservation observation)
        => SetManyExpireBorrowedAsync(expiry, RespireSetWhen.Always, pairs, CancellationToken.None, observation);

    public ValueTask<bool> SetManyExpireAsync(
        RespireExpiry expiry,
        ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs,
        CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            return owner.Attach(SetManyExpireBorrowedAsync(expiry, pairs, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<bool> SetManyExpireBorrowedAsync(
        RespireExpiry expiry,
        ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => SetManyExpireBorrowedAsync(expiry, RespireSetWhen.Always, pairs, cancellationToken, observation);

    public ValueTask<bool> SetManyExpireAsync(
        RespireExpiry expiry,
        RespireSetWhen when,
        params ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs)
    {
        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            return owner.Attach(SetManyExpireBorrowedAsync(expiry, when, pairs, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<bool> SetManyExpireBorrowedAsync(
        RespireExpiry expiry,
        RespireSetWhen when,
        ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs, RespireTelemetry.ErrorObservation observation)
        => SetManyExpireBorrowedAsync(expiry, when, pairs, CancellationToken.None, observation);

    public ValueTask<bool> SetManyExpireAsync(
        RespireExpiry expiry,
        RespireSetWhen when,
        ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs,
        CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            return owner.Attach(SetManyExpireBorrowedAsync(expiry, when, pairs, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<bool> SetManyExpireBorrowedAsync(
        RespireExpiry expiry,
        RespireSetWhen when,
        ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.FlagAsync(
            "MSETEX",
            new MSetExCommand(
                RespireCommands.String.MSETEX.Verb,
                SetManyExpireArgs(client, expiry, when, pairs)),
            cancellationToken, observation: observation);

    public ValueTask<string> LcsAsync(
        RespireKey firstKey, RespireKey secondKey, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<string>.Start();

        try
        {
            return owner.Attach(LcsBorrowedAsync(firstKey, secondKey, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<string> LcsBorrowedAsync(
        RespireKey firstKey, RespireKey secondKey, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        var (first, second) = ResolveLcsKeys(client, in firstKey, in secondKey);
        return client.StringAsync(
            "LCS",
            new Cmd2(RespireCommands.String.LCS.Verb, first, second),
            cancellationToken, observation: observation);
    }

    public ValueTask<long> LcsLengthAsync(
        RespireKey firstKey, RespireKey secondKey, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<long>.Start();

        try
        {
            return owner.Attach(LcsLengthBorrowedAsync(firstKey, secondKey, cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<long> LcsLengthBorrowedAsync(
        RespireKey firstKey, RespireKey secondKey, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
    {
        var (first, second) = ResolveLcsKeys(client, in firstKey, in secondKey);
        return client.IntegerAsync(
            "LCS",
            new Cmd3(RespireCommands.String.LCS.Verb, first, second, "LEN"),
            cancellationToken, observation: observation);
    }

    /// <summary>MSET key value… — shared with the deferred (batch/transaction) facet.</summary>
    internal static RespireValue[] SetManyArgs(
        RespireClient client, ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs)
    {
        var args = new RespireValue[pairs.Length * 2];

        for (var i = 0; i < pairs.Length; i++)
        {
            args[i * 2] = client.Key(in pairs[i].Key);
            args[i * 2 + 1] = pairs[i].Value;
        }

        return args;
    }

    internal static RespireValue[] SetManyIfNotExistsArgs(
        RespireClient client, ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs)
    {
        ValidatePairs(pairs);
        var args = SetManyArgs(client, pairs);

        if (client.Core.Cluster is not null)
        {
            EnsureSameSlot(client, args, stride: 2, operation: "MSETNX");
        }

        return args;
    }

    private static void EnsureSameSlot(RespireClient client, ReadOnlySpan<RespireValue> args, int stride, string operation)
    {
        int? slot = null;

        for (var index = 0; index < args.Length; index += stride)
        {
            if (args[index].TryGetClusterSlot(out var keySlot))
            {
                if (slot is { } expected && keySlot != expected)
                {
                    // Reject before I/O or enqueueing, without retaining keys by default.
                    throw RespireCrossSlotException.Create(client.Core.Options.IncludeCrossSlotKeyContext, operation, expected, keySlot, args[index]);
                }

                slot = keySlot;
            }
        }
    }

    /// <summary>MSETEX numkeys key value… [NX|XX] expiry — shared with the deferred facet.</summary>
    internal static RespireValue[] SetManyExpireArgs(
        RespireClient client,
        RespireExpiry expiry,
        RespireSetWhen when,
        ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs)
    {
        if (expiry.IsPersist)
        {
            throw new ArgumentException(
                "MSETEX does not support RespireExpiry.Persist; use SetManyAsync without an expiry instead.",
                nameof(expiry));
        }

        ValidatePairs(pairs);
        var condition = StringSetWhenToken(when);
        var args = new RespireValue[1 + pairs.Length * 2 + (condition is null ? 0 : 1) + expiry.TokenCount];
        var index = 0;
        args[index++] = pairs.Length;

        for (var i = 0; i < pairs.Length; i++)
        {
            args[index++] = client.Key(in pairs[i].Key);
            args[index++] = pairs[i].Value;
        }

        if (condition is not null)
        {
            args[index++] = condition;
        }

        if (expiry.TryGetRelativeMilliseconds(out var milliseconds))
        {
            args[index++] = CommandOptionFrames.PXValue;
            args[index++] = milliseconds;
        }
        else if (expiry.TryGetAbsoluteUnixMilliseconds(out var unixMilliseconds))
        {
            args[index++] = CommandOptionFrames.PXATValue;
            args[index++] = unixMilliseconds;
        }
        else if (expiry.IsKeep)
        {
            args[index++] = "KEEPTTL";
        }

        return args;
    }

    private static string? StringSetWhenToken(RespireSetWhen when) => when switch
    {
        RespireSetWhen.Always => null,
        RespireSetWhen.NotExists => "NX",
        RespireSetWhen.Exists => "XX",
        _ => throw new ArgumentOutOfRangeException(nameof(when), when, null),
    };

    private static void ValidatePairs(ReadOnlySpan<(RespireKey Key, RespireValue Value)> pairs)
    {
        if (pairs.Length == 0)
        {
            throw new ArgumentException("At least one key/value pair is required.", nameof(pairs));
        }
    }
}
