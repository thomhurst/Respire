using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Respire.Internal;
using Respire.Protocol;
using Respire.Serialization;

namespace Respire.Json;

/// <summary>Typed RedisJSON operations using caller-supplied System.Text.Json metadata.</summary>
/// <remarks>
/// <para>
/// The metadata overloads do not use reflection and are suitable for Native AOT; the packaged Native AOT
/// smoke test publishes and runs them. The caller owns the underlying Respire client. RedisJSON key
/// arguments receive the client's configured key prefix. JSON.MGET and JSON.MSET keys must share a Redis
/// Cluster slot; Respire rejects mixed slots before sending the command.
/// </para>
/// <para>
/// The default <see cref="RespireJsonPath"/> is the legacy root path <c>.</c>, which returns one value.
/// String paths starting with <c>$</c> select array-of-matches decoding; other strings select one value.
/// Projection syntax is not detected: use <see cref="RespireJsonPath.Projection"/> for wrapped scalar
/// projections such as <c>sum($.items)</c>. Collection-valued projections such as <c>$.obj.keys()</c>
/// return a direct array; use <see cref="RespireJsonPath.DirectArray"/> to decode that array as one value.
/// </para>
/// </remarks>
public sealed class RespireJsonClient
{
    private const int MaxStackAllocatedOffsets = 128;

    private readonly RespireJsonCommandsImplementation _commands;
    private readonly IRespireClient _client;
    private SerializationBuffer? _availableBuffer;

    /// <summary>Creates RedisJSON operations over an existing Respire client.</summary>
    public RespireJsonClient(IRespireClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _commands = new RespireJsonCommandsImplementation(client);
        _client = client;
    }

    /// <summary>Low-level source-generated commands for the documented RedisJSON command set.</summary>
    public IRespireJsonCommands Commands => _commands;

    /// <summary>Applies an RFC 7396 merge patch using caller-supplied serialization metadata.</summary>
    /// <remarks>
    /// Object members set to JSON null are removed; arrays and other non-object values replace the
    /// matching value. The metadata controls property names, converters, and null serialization.
    /// A null patch itself replaces the target with JSON null; it does not delete the document key.
    /// Argument and serialization failures are reported through the returned task.
    /// </remarks>
    /// <exception cref="RespireException">
    /// Redis does not acknowledge the patch with <c>OK</c>. Redis can return null when an intermediate path is missing.
    /// </exception>
    public ValueTask MergeAsync<T>(
        RespireKey key,
        T patch,
        JsonTypeInfo<T> jsonTypeInfo,
        RespireJsonPath path = default,
        CancellationToken cancellationToken = default)
        => _client is RespireClient client && client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "JSON.MERGE", cancellationToken,
                (Owner: this, key, patch, jsonTypeInfo, path, cancellationToken),
                static s => s.Owner.MergeUnhookedAsync(s.key, s.patch, s.jsonTypeInfo, s.path, s.cancellationToken))
            : MergeUnhookedAsync(key, patch, jsonTypeInfo, path, cancellationToken);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask MergeUnhookedAsync<T>(
        RespireKey key,
        T patch,
        JsonTypeInfo<T> jsonTypeInfo,
        RespireJsonPath path = default,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        using var buffer = RentBuffer(jsonTypeInfo.Options);
        var payload = buffer.Serialize(patch, jsonTypeInfo);
        using var result = await DispatchAsync(MergeCommand, [key, path.Value, payload], cancellationToken).ConfigureAwait(false);
        ExpectWriteAcknowledgment(result, MergeCommand);
    }

    /// <summary>Gets one typed JSON value.</summary>
    /// <remarks>
    /// <para>
    /// <see cref="RespireJsonGetResult{T}.Found"/> is false when the key does not exist or when a JSONPath
    /// matches nothing. A stored JSON <c>null</c> returns <c>Found = true</c> with the deserialized
    /// value if the supplied metadata accepts null. By default, reference types and nullable value
    /// types deserialize JSON <c>null</c> to null.
    /// </para>
    /// <para>
    /// With the default legacy path, a missing path inside an existing document is reported by Redis as a
    /// server error rather than <c>Found = false</c>. Use a <c>$</c> path for a not-found result instead.
    /// To read several paths at once, use <see cref="GetJsonAsync"/> with <see cref="RespireJsonGetOptions.Paths"/>.
    /// </para>
    /// </remarks>
    /// <exception cref="JsonException">
    /// The supplied metadata cannot deserialize the value, for example a JSON <c>null</c> read as
    /// a non-nullable value type with the default converter.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// A JSONPath (<c>$</c>) path matched more than one value. Use <see cref="GetManyAsync{T}"/> for paths
    /// that can match several values, such as wildcards.
    /// </exception>
    public ValueTask<RespireJsonGetResult<T>> GetAsync<T>(
        RespireKey key,
        JsonTypeInfo<T> jsonTypeInfo,
        RespireJsonPath path = default,
        CancellationToken cancellationToken = default)
        => _client is RespireClient client && client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "JSON.GET", cancellationToken,
                (Owner: this, key, jsonTypeInfo, path, cancellationToken),
                static s => s.Owner.GetUnhookedAsync(s.key, s.jsonTypeInfo, s.path, s.cancellationToken))
            : GetUnhookedAsync(key, jsonTypeInfo, path, cancellationToken);

    private async ValueTask<RespireJsonGetResult<T>> GetUnhookedAsync<T>(
        RespireKey key,
        JsonTypeInfo<T> jsonTypeInfo,
        RespireJsonPath path = default,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        using var result = await DispatchAsync(GetCommand, [key, path.Value], cancellationToken).ConfigureAwait(false);
        return result.IsNull ? default : DeserializeSingleValue(result.AsSpan(), path, jsonTypeInfo);
    }

    /// <summary>Gets every value matched by one path.</summary>
    /// <remarks>
    /// Returns an empty array when the key does not exist or a JSONPath matches nothing. A legacy path
    /// returns at most one value.
    /// </remarks>
    public ValueTask<RespireJsonGetResult<T>[]> GetManyAsync<T>(
        RespireKey key,
        JsonTypeInfo<T> jsonTypeInfo,
        RespireJsonPath path,
        CancellationToken cancellationToken = default)
        => _client is RespireClient client && client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "JSON.GET", cancellationToken,
                (Owner: this, key, jsonTypeInfo, path, cancellationToken),
                static s => s.Owner.GetManyUnhookedAsync(s.key, s.jsonTypeInfo, s.path, s.cancellationToken))
            : GetManyUnhookedAsync(key, jsonTypeInfo, path, cancellationToken);

    private async ValueTask<RespireJsonGetResult<T>[]> GetManyUnhookedAsync<T>(
        RespireKey key,
        JsonTypeInfo<T> jsonTypeInfo,
        RespireJsonPath path,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        using var result = await DispatchAsync(GetCommand, [key, path.Value], cancellationToken).ConfigureAwait(false);
        return DeserializeValues(result, path, jsonTypeInfo);
    }

    /// <summary>Gets formatted JSON text for one or more paths, or null when the key does not exist.</summary>
    /// <remarks>
    /// With multiple paths, Redis returns a JSON object keyed by path. If every path uses legacy
    /// syntax, each property holds the selected JSON value. If any path uses JSONPath, every
    /// property holds an array of matches, including properties for legacy paths.
    /// </remarks>
    public ValueTask<string?> GetJsonAsync(
        RespireKey key,
        RespireJsonGetOptions? options = null,
        CancellationToken cancellationToken = default)
        => _client is RespireClient client && client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "JSON.GET", cancellationToken,
                (Owner: this, key, options, cancellationToken),
                static s => s.Owner.GetJsonUnhookedAsync(s.key, s.options, s.cancellationToken))
            : GetJsonUnhookedAsync(key, options, cancellationToken);

    private async ValueTask<string?> GetJsonUnhookedAsync(
        RespireKey key,
        RespireJsonGetOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        using var result = await DispatchAsync(GetCommand,
            GetArguments(key, options), cancellationToken).ConfigureAwait(false);
        return result.IsNull ? null : result.AsString();
    }

    /// <summary>Serializes and sets a typed document using caller-supplied metadata.</summary>
    /// <remarks>
    /// The value is serialized directly to UTF-8. A null reference is stored as the JSON literal <c>null</c>.
    /// </remarks>
    /// <returns>False when the path cannot be set or the condition rejects the write.</returns>
    /// <remarks>Argument and serialization failures are reported through the returned task, not thrown synchronously.</remarks>
    public ValueTask<bool> SetAsync<T>(
        RespireKey key,
        T value,
        JsonTypeInfo<T> jsonTypeInfo,
        RespireJsonPath path = default,
        RespireJsonSetCondition condition = RespireJsonSetCondition.None,
        CancellationToken cancellationToken = default)
        => _client is RespireClient client && client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "JSON.SET", cancellationToken,
                (Owner: this, key, value, jsonTypeInfo, path, condition, cancellationToken),
                static s => s.Owner.SetUnhookedAsync(s.key, s.value, s.jsonTypeInfo, s.path, s.condition, s.cancellationToken))
            : SetUnhookedAsync(key, value, jsonTypeInfo, path, condition, cancellationToken);

    /// <summary>Serializes a document and selects its floating point homogeneous array storage type.</summary>
    /// <remarks>Requires Redis 8.8 or later. Redis rejects values outside the selected type's range.
    /// Argument and serialization failures are reported through the returned task.</remarks>
    /// <returns>False when the path cannot be set or the condition rejects the write.</returns>
    public ValueTask<bool> SetAsync<T>(
        RespireJsonFloatingPointType floatingPointType,
        RespireKey key,
        T value,
        JsonTypeInfo<T> jsonTypeInfo,
        RespireJsonPath path = default,
        RespireJsonSetCondition condition = RespireJsonSetCondition.None,
        CancellationToken cancellationToken = default)
        => _client is RespireClient client && client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "JSON.SET", cancellationToken,
                (Owner: this, floatingPointType, key, value, jsonTypeInfo, path, condition, cancellationToken),
                static s => s.Owner.SetUnhookedAsync(s.key, s.value, s.jsonTypeInfo, s.path, s.condition, s.cancellationToken, s.floatingPointType))
            : SetUnhookedAsync(key, value, jsonTypeInfo, path, condition, cancellationToken, floatingPointType);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask<bool> SetUnhookedAsync<T>(
        RespireKey key,
        T value,
        JsonTypeInfo<T> jsonTypeInfo,
        RespireJsonPath path = default,
        RespireJsonSetCondition condition = RespireJsonSetCondition.None,
        CancellationToken cancellationToken = default,
        RespireJsonFloatingPointType? floatingPointType = null)
    {
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        var token = ConditionToken(condition);
        var floatingPointToken = FloatingPointToken(floatingPointType);
        using var buffer = RentBuffer(jsonTypeInfo.Options);
        var payload = buffer.Serialize(value, jsonTypeInfo);
        return await SetCoreAsync(key, payload, path, token, cancellationToken, floatingPointToken).ConfigureAwait(false);
    }

    /// <summary>Sets pre-serialized JSON text.</summary>
    /// <remarks>
    /// The text <c>"null"</c> is valid JSON and stores a JSON null. Apart from rejecting empty or whitespace-only
    /// text, the JSON is not validated on the client: Redis rejects invalid JSON with a
    /// <see cref="RespireServerException"/>. Argument failures are reported through the returned task.
    /// </remarks>
    /// <returns>False when the path cannot be set or the condition rejects the write.</returns>
    public ValueTask<bool> SetJsonAsync(
        RespireKey key,
        string json,
        RespireJsonPath path = default,
        RespireJsonSetCondition condition = RespireJsonSetCondition.None,
        CancellationToken cancellationToken = default)
        => _client is RespireClient client && client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "JSON.SET", cancellationToken,
                (Owner: this, key, json, path, condition, cancellationToken),
                static s => s.Owner.SetJsonUnhookedAsync(s.key, s.json, s.path, s.condition, s.cancellationToken))
            : SetJsonUnhookedAsync(key, json, path, condition, cancellationToken);

    /// <summary>Sets JSON text with a floating point homogeneous array storage type (Redis 8.8 or later).</summary>
    /// <remarks>Redis validates JSON and the selected type's numeric range. Argument failures are reported through the returned task.</remarks>
    /// <returns>False when the path cannot be set or the condition rejects the write.</returns>
    public ValueTask<bool> SetJsonAsync(
        RespireJsonFloatingPointType floatingPointType,
        RespireKey key,
        string json,
        RespireJsonPath path = default,
        RespireJsonSetCondition condition = RespireJsonSetCondition.None,
        CancellationToken cancellationToken = default)
        => _client is RespireClient client && client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "JSON.SET", cancellationToken,
                (Owner: this, floatingPointType, key, json, path, condition, cancellationToken),
                static s => s.Owner.SetJsonUnhookedAsync(s.key, s.json, s.path, s.condition, s.cancellationToken, s.floatingPointType))
            : SetJsonUnhookedAsync(key, json, path, condition, cancellationToken, floatingPointType);

    private async ValueTask<bool> SetJsonUnhookedAsync(
        RespireKey key,
        string json,
        RespireJsonPath path = default,
        RespireJsonSetCondition condition = RespireJsonSetCondition.None,
        CancellationToken cancellationToken = default,
        RespireJsonFloatingPointType? floatingPointType = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        var token = ConditionToken(condition);
        var floatingPointToken = FloatingPointToken(floatingPointType);
        return await SetCoreAsync(key, json, path, token, cancellationToken, floatingPointToken).ConfigureAwait(false);
    }

    /// <summary>Sets pre-serialized UTF-8 JSON without a UTF-16 round trip.</summary>
    /// <remarks>
    /// The JSON is not validated on the client: Redis rejects invalid JSON with a
    /// <see cref="RespireServerException"/>. Argument failures are reported through the returned task.
    /// </remarks>
    /// <returns>False when the path cannot be set or the condition rejects the write.</returns>
    public ValueTask<bool> SetJsonAsync(
        RespireKey key,
        ReadOnlyMemory<byte> utf8Json,
        RespireJsonPath path = default,
        RespireJsonSetCondition condition = RespireJsonSetCondition.None,
        CancellationToken cancellationToken = default)
        => _client is RespireClient client && client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "JSON.SET", cancellationToken,
                (Owner: this, key, utf8Json, path, condition, cancellationToken),
                static s => s.Owner.SetJsonUnhookedAsync(s.key, s.utf8Json, s.path, s.condition, s.cancellationToken))
            : SetJsonUnhookedAsync(key, utf8Json, path, condition, cancellationToken);

    /// <summary>Sets UTF-8 JSON with a floating point homogeneous array storage type (Redis 8.8 or later).</summary>
    /// <remarks>Redis validates JSON and the selected type's numeric range. Argument failures are reported through the returned task.</remarks>
    /// <returns>False when the path cannot be set or the condition rejects the write.</returns>
    public ValueTask<bool> SetJsonAsync(
        RespireJsonFloatingPointType floatingPointType,
        RespireKey key,
        ReadOnlyMemory<byte> utf8Json,
        RespireJsonPath path = default,
        RespireJsonSetCondition condition = RespireJsonSetCondition.None,
        CancellationToken cancellationToken = default)
        => _client is RespireClient client && client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "JSON.SET", cancellationToken,
                (Owner: this, floatingPointType, key, utf8Json, path, condition, cancellationToken),
                static s => s.Owner.SetJsonUnhookedAsync(s.key, s.utf8Json, s.path, s.condition, s.cancellationToken, s.floatingPointType))
            : SetJsonUnhookedAsync(key, utf8Json, path, condition, cancellationToken, floatingPointType);

    private async ValueTask<bool> SetJsonUnhookedAsync(
        RespireKey key,
        ReadOnlyMemory<byte> utf8Json,
        RespireJsonPath path = default,
        RespireJsonSetCondition condition = RespireJsonSetCondition.None,
        CancellationToken cancellationToken = default,
        RespireJsonFloatingPointType? floatingPointType = null)
    {
        if (utf8Json.IsEmpty)
        {
            throw new ArgumentException("JSON must not be empty.", nameof(utf8Json));
        }

        var token = ConditionToken(condition);
        var floatingPointToken = FloatingPointToken(floatingPointType);
        return await SetCoreAsync(key, utf8Json, path, token, cancellationToken, floatingPointToken).ConfigureAwait(false);
    }

    /// <summary>Gets one path from one key, preserving the multi-key result shape.</summary>
    public ValueTask<RespireJsonGetResult<T>[]?[]> MultiGetAsync<T>(
        RespireKey key, JsonTypeInfo<T> jsonTypeInfo, RespireJsonPath path = default,
        CancellationToken cancellationToken = default)
        => MultiGetAsync([key], jsonTypeInfo, path, cancellationToken);

    /// <summary>Gets one path from several keys. All keys must share a Cluster slot.</summary>
    /// <returns>
    /// One entry per key, in order. A missing key or missing legacy path yields a <c>null</c> entry.
    /// A matching legacy path yields an array with one value. A JSONPath on an existing JSON document
    /// yields an array of matches, which can be empty.
    /// </returns>
    public ValueTask<RespireJsonGetResult<T>[]?[]> MultiGetAsync<T>(
        IReadOnlyList<RespireKey> keys,
        JsonTypeInfo<T> jsonTypeInfo,
        RespireJsonPath path = default,
        CancellationToken cancellationToken = default)
        => _client is RespireClient client && client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "JSON.MGET", cancellationToken,
                (Owner: this, keys, jsonTypeInfo, path, cancellationToken),
                static s => s.Owner.MultiGetUnhookedAsync(s.keys, s.jsonTypeInfo, s.path, s.cancellationToken))
            : MultiGetUnhookedAsync(keys, jsonTypeInfo, path, cancellationToken);

    private async ValueTask<RespireJsonGetResult<T>[]?[]> MultiGetUnhookedAsync<T>(
        IReadOnlyList<RespireKey> keys,
        JsonTypeInfo<T> jsonTypeInfo,
        RespireJsonPath path = default,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);

        if (keys.Count == 0)
        {
            throw new ArgumentException("At least one key is required.", nameof(keys));
        }

        var count = keys.Count;
        var arguments = new RespireValue[checked(count + 1)];

        for (var index = 0; index < count; index++)
        {
            arguments[index] = keys[index];
        }

        arguments[^1] = path.Value;
        using var result = await DispatchAsync(MultiGetCommand, arguments, cancellationToken).ConfigureAwait(false);
        var values = new RespireJsonGetResult<T>[]?[result.Count];

        for (var index = 0; index < values.Length; index++)
        {
            var item = result[index];
            values[index] = item.IsNull ? null : DeserializeJsonText(item.AsSpan(), path, jsonTypeInfo);
        }

        return values;
    }

    /// <summary>Serializes and sends multiple key/path/value triples in one JSON.MSET command.</summary>
    /// <remarks>
    /// Every entry is serialized before anything is sent, so a serialization failure writes nothing.
    /// Redis can apply earlier entries before returning null for an entry with a missing intermediate path.
    /// Earlier writes can remain after an exception.
    /// </remarks>
    /// <exception cref="RespireException">Redis does not acknowledge the complete write with <c>OK</c>.</exception>
    public ValueTask MultiSetAsync<T>(
        IReadOnlyList<RespireJsonSetEntry<T>> entries,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken = default)
        => _client is RespireClient client && client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "JSON.MSET", cancellationToken,
                (Owner: this, entries, jsonTypeInfo, cancellationToken),
                static s => s.Owner.MultiSetUnhookedAsync(s.entries, s.jsonTypeInfo, s.cancellationToken))
            : MultiSetUnhookedAsync(entries, jsonTypeInfo, cancellationToken);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask MultiSetUnhookedAsync<T>(
        IReadOnlyList<RespireJsonSetEntry<T>> entries,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);

        if (entries.Count == 0)
        {
            throw new ArgumentException("At least one entry is required.", nameof(entries));
        }

        using var buffer = RentBuffer(jsonTypeInfo.Options);
        var arguments = SerializeEntries(entries, jsonTypeInfo, buffer);
        using var result = await DispatchAsync(MultiSetCommand, arguments, cancellationToken).ConfigureAwait(false);
        ExpectWriteAcknowledgment(result, MultiSetCommand);
    }

    private static void ExpectWriteAcknowledgment(RespireResult result, RespireCommand command)
    {
        if (result.Type != RespireDataType.SimpleString || !result.AsSpan().SequenceEqual("OK"u8))
        {
            throw new RespireException($"{command.Name} did not acknowledge the write with OK.");
        }
    }

    private static RespireValue[] SerializeEntries<T>(
        IReadOnlyList<RespireJsonSetEntry<T>> entries, JsonTypeInfo<T> jsonTypeInfo, SerializationBuffer buffer)
    {
        var count = entries.Count;
        var arguments = new RespireValue[checked(count * 3)];
        int[]? rentedEndOffsets = null;
        // stackalloc-audit[a71c3323c8e6659b]: init: the first loop writes endOffsets[index] for every index below count;
        // read: the second loop reads the same indexes, after the first loop completes; failure: a serializer throw
        // exits through finally before the second loop reads anything.
        Span<int> endOffsets = count <= MaxStackAllocatedOffsets ? stackalloc int[count] : (rentedEndOffsets = ArrayPool<int>.Shared.Rent(count));

        try
        {
            for (var index = 0; index < count; index++)
            {
                var entry = entries[index];
                arguments[index * 3] = entry.Key;
                arguments[index * 3 + 1] = entry.Path.Value;
                endOffsets[index] = buffer.Serialize(entry.Value, jsonTypeInfo).Length;
            }
            // Growth returns previous rentals, so capture slices only after every value is serialized.
            var serialized = buffer.Bytes.WrittenMemory;
            var start = 0;

            for (var index = 0; index < count; index++)
            {
                arguments[index * 3 + 2] = serialized.Slice(start, endOffsets[index] - start);
                start = endOffsets[index];
            }

            return arguments;
        }
        finally
        {
            if (rentedEndOffsets is not null)
            {
                ArrayPool<int>.Shared.Return(rentedEndOffsets);
            }
        }
    }

    private SerializationBuffer RentBuffer(JsonSerializerOptions options)
    {
        var buffer = Interlocked.Exchange(ref _availableBuffer, null);

        if (buffer is null)
        {
            return new SerializationBuffer(this, options);
        }

        if (ReferenceEquals(buffer.Options, options))
        {
            return buffer;
        }

        buffer.Release();
        return new SerializationBuffer(this, options);
    }

    // Retain at most one writer per client, with no byte rental retained between operations.
    // Concurrent calls own different buffers; returns from async continuations use atomic publication.
    // Ordinary commands copy arguments into connection-owned write storage before publishing their
    // cancellable response wait. An abandoned response can outlive this rental, but never reads it.
    // Each private lease has exactly one using scope; Release only destroys an idle or rejected return.
    private sealed class SerializationBuffer(RespireJsonClient owner, JsonSerializerOptions options) : IDisposable
    {
        internal JsonSerializerOptions Options
        {
            get;
        } = options;

        internal PooledByteBufferWriter Bytes
        {
            get;
        } = new();
        private Utf8JsonWriter? _writer;

        internal ReadOnlyMemory<byte> Serialize<T>(T value, JsonTypeInfo<T> jsonTypeInfo)
        {
            var writer = _writer ??= CreateWriter(Bytes, Options);
            JsonSerializer.Serialize(writer, value, jsonTypeInfo);
            writer.Flush();
            writer.Reset(Bytes);
            return Bytes.WrittenMemory;
        }

        public void Dispose()
        {
            _writer?.Reset(Bytes); // Drop uncommitted memory before returning and clearing the rental.
            Bytes.Reset();

            if (Interlocked.CompareExchange(ref owner._availableBuffer, this, null) is not null)
            {
                Release();
            }
        }

        internal void Release()
        {
            _writer?.Dispose();
            Bytes.Dispose();
        }
    }

    private static Utf8JsonWriter CreateWriter(PooledByteBufferWriter buffer, JsonSerializerOptions options)
        => new(buffer, new JsonWriterOptions
        {
            Encoder = options.Encoder,
            Indented = options.WriteIndented,
            MaxDepth = options.MaxDepth == 0 ? DefaultMaxDepth : options.MaxDepth,
            // JsonSerializer controls the complete token sequence, so writer validation is redundant.
            SkipValidation = true,
            IndentCharacter = options.IndentCharacter,
            IndentSize = options.IndentSize,
            NewLine = options.NewLine,
        });

    /// <summary>Deletes a document or path and returns the number of deleted values.</summary>
    public ValueTask<long> DeleteAsync(
        RespireKey key, RespireJsonPath path = default, CancellationToken cancellationToken = default)
        => _client is RespireClient client && client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "JSON.DEL", cancellationToken,
                (Owner: this, key, path, cancellationToken),
                static s => s.Owner.DeleteUnhookedAsync(s.key, s.path, s.cancellationToken))
            : DeleteUnhookedAsync(key, path, cancellationToken);

    private async ValueTask<long> DeleteUnhookedAsync(
        RespireKey key, RespireJsonPath path = default, CancellationToken cancellationToken = default)
    {
        using var result = await DispatchAsync(DeleteCommand, [key, path.Value], cancellationToken).ConfigureAwait(false);
        return result.AsInteger();
    }

    /// <summary>Deletes a document or path using JSON.FORGET.</summary>
    public ValueTask<long> ForgetAsync(
        RespireKey key, RespireJsonPath path = default, CancellationToken cancellationToken = default)
        => _client is RespireClient client && client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "JSON.FORGET", cancellationToken,
                (Owner: this, key, path, cancellationToken),
                static s => s.Owner.ForgetUnhookedAsync(s.key, s.path, s.cancellationToken))
            : ForgetUnhookedAsync(key, path, cancellationToken);

    private async ValueTask<long> ForgetUnhookedAsync(
        RespireKey key, RespireJsonPath path = default, CancellationToken cancellationToken = default)
    {
        using var result = await DispatchAsync(ForgetCommand, [key, path.Value], cancellationToken).ConfigureAwait(false);
        return result.AsInteger();
    }

    /// <summary>Appends pre-serialized JSON values to the arrays at a path with JSON.ARRAPPEND.</summary>
    /// <remarks>
    /// Each value is sent unchanged; Redis rejects invalid JSON with a <see cref="RespireServerException"/>.
    /// With a legacy path, Redis also raises an error when the value at the path is not an array.
    /// Argument failures, including an empty value list, are reported through the returned task.
    /// </remarks>
    /// <returns>
    /// One new array length for a legacy path, or one entry per JSONPath match. A <see langword="null"/> entry
    /// means the match is not an array and nothing was appended there. A JSONPath with no matches yields an empty array.
    /// </returns>
    public ValueTask<long?[]> ArrayAppendJsonAsync(
        RespireKey key, RespireJsonPath path, string[] jsonValues, CancellationToken cancellationToken = default)
        => _client is RespireClient client && client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "JSON.ARRAPPEND", cancellationToken,
                (Owner: this, key, path, jsonValues, cancellationToken),
                static s => s.Owner.ArrayAppendJsonUnhookedAsync(s.key, s.path, s.jsonValues, s.cancellationToken))
            : ArrayAppendJsonUnhookedAsync(key, path, jsonValues, cancellationToken);

    private async ValueTask<long?[]> ArrayAppendJsonUnhookedAsync(
        RespireKey key, RespireJsonPath path, string[] jsonValues, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jsonValues);

        if (jsonValues.Length == 0)
        {
            throw new ArgumentException("At least one JSON value is required.", nameof(jsonValues));
        }

        var arguments = new RespireValue[checked(jsonValues.Length + 2)];
        arguments[0] = key;
        arguments[1] = path.Value;

        for (var index = 0; index < jsonValues.Length; index++)
        {
            var value = jsonValues[index];
            ArgumentException.ThrowIfNullOrWhiteSpace(value, nameof(jsonValues));
            arguments[index + 2] = value;
        }

        using var result = await DispatchAsync(ArrayAppendCommand, arguments, cancellationToken).ConfigureAwait(false);
        return ReadNullableIntegers(result);
    }

    /// <summary>Reports the memory used by the values at a path, in bytes, with JSON.DEBUG MEMORY.</summary>
    /// <returns>One size for a legacy path, or one size per JSONPath match.</returns>
    public ValueTask<long[]> GetMemoryUsageAsync(
        RespireKey key, RespireJsonPath path = default, CancellationToken cancellationToken = default)
        => _client is RespireClient client && client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "JSON.DEBUG MEMORY", cancellationToken,
                (Owner: this, key, path, cancellationToken),
                static s => s.Owner.GetMemoryUsageUnhookedAsync(s.key, s.path, s.cancellationToken))
            : GetMemoryUsageUnhookedAsync(key, path, cancellationToken);

    private async ValueTask<long[]> GetMemoryUsageUnhookedAsync(
        RespireKey key, RespireJsonPath path = default, CancellationToken cancellationToken = default)
    {
        using var result = await DispatchAsync(DebugCommand, ["MEMORY", key, path.Value], cancellationToken).ConfigureAwait(false);

        if (result.IsNull)
        {
            return [];
        }

        if (result.Type is not (RespireDataType.Array or RespireDataType.Set))
        {
            return [result.AsInteger()];
        }

        var sizes = new long[result.Count];

        for (var index = 0; index < sizes.Length; index++)
        {
            sizes[index] = result[index].AsInteger();
        }

        return sizes;
    }

    private static long?[] ReadNullableIntegers(RespireResult result)
    {
        if (result.IsNull)
        {
            return [];
        }

        if (result.Type is not (RespireDataType.Array or RespireDataType.Set))
        {
            return [result.AsInteger()];
        }

        var values = new long?[result.Count];

        for (var index = 0; index < values.Length; index++)
        {
            var item = result[index];
            values[index] = item.IsNull ? null : item.AsInteger();
        }

        return values;
    }

    private async ValueTask<bool> SetCoreAsync(
        RespireKey key, RespireValue json, RespireJsonPath path, string? condition, CancellationToken cancellationToken,
        string? floatingPointType)
    {
        RespireValue[] arguments = (condition, floatingPointType) switch
        {
            (null, null) => [key, path.Value, json],
            (not null, null) => [key, path.Value, json, condition],
            (null, not null) => [key, path.Value, json, "FPHA", floatingPointType],
            _ => [key, path.Value, json, condition!, "FPHA", floatingPointType!],
        };
        using var result = await DispatchAsync(SetCommand, arguments, cancellationToken).ConfigureAwait(false);
        // Redis also returns null when a path cannot be created inside an existing document.
        return !result.IsNull;
    }

    // These descriptors match the generated commands, including their mutation metadata.
    private static readonly RespireCommand GetCommand = RespireCommands.Json.JSON_GET;
    private static readonly RespireCommand MultiGetCommand = RespireCommand.Create("JSON.MGET", RespireCacheMutation.ReadOnly);
    private static readonly RespireCommand SetCommand = RespireCommand.Create("JSON.SET", RespireCacheMutation.SingleKey);
    private static readonly RespireCommand MultiSetCommand = RespireCommand.Create("JSON.MSET", RespireCacheMutation.MultiKey);
    private static readonly RespireCommand MergeCommand = RespireCommand.Create("JSON.MERGE", RespireCacheMutation.SingleKey);
    private static readonly RespireCommand DeleteCommand = RespireCommand.Create("JSON.DEL", RespireCacheMutation.SingleKey);
    private static readonly RespireCommand ForgetCommand = RespireCommand.Create("JSON.FORGET", RespireCacheMutation.SingleKey);
    private static readonly RespireCommand ArrayAppendCommand = RespireCommand.Create("JSON.ARRAPPEND", RespireCacheMutation.SingleKey);
    private static readonly RespireCommand DebugCommand = RespireCommand.Create("JSON.DEBUG", RespireCacheMutation.ReadOnly);

    // Only called by the private result owners above. External decorators retain public dispatch;
    // the Commands property uses its original generated implementation and raw-result boundary.
    private ValueTask<RespireResult> DispatchAsync(RespireCommand command, RespireValue[] arguments, CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<RespireResult>(token);
        }

        return _client is RespireClient client && client.Core.Options.CommandHook is not null
            ? client.ExecuteOwnedCommandUnhookedAsync(command, arguments, RespireCommandFlags.None, token)
            : _client.ExecuteAsync(command, arguments, cancellationToken: token);
    }

    private static RespireValue[] GetArguments(RespireKey key, RespireJsonGetOptions? options)
    {
        var values = (options ?? new RespireJsonGetOptions()).ToArguments();
        var arguments = new RespireValue[checked(values.Length + 1)];
        arguments[0] = key;

        for (var index = 0; index < values.Length; index++)
        {
            arguments[index + 1] = values[index];
        }

        return arguments;
    }

    private static string? ConditionToken(RespireJsonSetCondition condition) => condition switch
    {
        RespireJsonSetCondition.None => null,
        RespireJsonSetCondition.Nx => "NX",
        RespireJsonSetCondition.Xx => "XX",
        _ => throw new ArgumentOutOfRangeException(nameof(condition)),
    };

    private static string? FloatingPointToken(RespireJsonFloatingPointType? floatingPointType) => floatingPointType switch
    {
        null => null,
        RespireJsonFloatingPointType.Fp16 => "FP16",
        RespireJsonFloatingPointType.Bf16 => "BF16",
        RespireJsonFloatingPointType.Fp32 => "FP32",
        RespireJsonFloatingPointType.Fp64 => "FP64",
        _ => throw new ArgumentOutOfRangeException(nameof(floatingPointType)),
    };

    private static RespireJsonGetResult<T>[] DeserializeValues<T>(
        RespireResult result, RespireJsonPath path, JsonTypeInfo<T> jsonTypeInfo)
        => result.IsNull ? [] : DeserializeJsonText(result.AsSpan(), path, jsonTypeInfo);

    // System.Text.Json uses this depth when JsonSerializerOptions.MaxDepth is left at 0.
    private const int DefaultMaxDepth = 64;

    private static RespireJsonGetResult<T> DeserializeSingleValue<T>(
        ReadOnlySpan<byte> json, RespireJsonPath path, JsonTypeInfo<T> jsonTypeInfo)
    {
        if (!path.UsesJsonPath)
        {
            return new(true, JsonSerializer.Deserialize(json, jsonTypeInfo));
        }

        Utf8JsonReader reader = ReadMatchArray(json, jsonTypeInfo.Options.MaxDepth);

        if (!reader.Read())
        {
            throw new JsonException("RedisJSON returned an incomplete JSONPath array.");
        }

        if (reader.TokenType == JsonTokenType.EndArray)
        {
            return default;
        }

        // Look past the first value before invoking its converter.
        Utf8JsonReader lookahead = reader;
        lookahead.Skip();

        if (!lookahead.Read())
        {
            throw new JsonException("RedisJSON returned an incomplete JSONPath array.");
        }

        if (lookahead.TokenType != JsonTokenType.EndArray)
        {
            throw new InvalidOperationException("The JSONPath matched multiple values; use GetManyAsync.");
        }

        return new(true, JsonSerializer.Deserialize(ref reader, jsonTypeInfo));
    }

    // Reads the borrowed reply bytes in one pass: no byte[] copy and no intermediate JsonDocument.
    private static RespireJsonGetResult<T>[] DeserializeJsonText<T>(
        ReadOnlySpan<byte> json, RespireJsonPath path, JsonTypeInfo<T> jsonTypeInfo)
    {
        if (!path.UsesJsonPath)
        {
            return [new RespireJsonGetResult<T>(true, JsonSerializer.Deserialize(json, jsonTypeInfo))];
        }

        Utf8JsonReader reader = ReadMatchArray(json, jsonTypeInfo.Options.MaxDepth);

        // The match count is unknown until the end of the array, so matches are collected in a pooled buffer
        // and copied once into an exactly sized result.
        var pool = ArrayPool<RespireJsonGetResult<T>>.Shared;
        var buffer = pool.Rent(4);
        var count = 0;

        try
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (count == buffer.Length)
                {
                    var larger = pool.Rent(checked(count * 2));
                    buffer.AsSpan(0, count).CopyTo(larger);
                    ReturnBuffer(pool, buffer);
                    buffer = larger;
                }

                buffer[count++] = new RespireJsonGetResult<T>(true, JsonSerializer.Deserialize(ref reader, jsonTypeInfo));
            }

            if (reader.TokenType != JsonTokenType.EndArray)
            {
                throw new JsonException("RedisJSON returned an incomplete JSONPath array.");
            }

            return buffer.AsSpan(0, count).ToArray();
        }
        finally
        {
            ReturnBuffer(pool, buffer);
        }
    }

    private static Utf8JsonReader ReadMatchArray(ReadOnlySpan<byte> json, int maxDepth)
    {
        // The outer match array adds one level to the caller's depth limit.
        var reader = new Utf8JsonReader(json, new JsonReaderOptions
        {
            MaxDepth = (int)Math.Min((long)(maxDepth == 0 ? DefaultMaxDepth : maxDepth) + 1, int.MaxValue),
        });

        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("RedisJSON returned a non-array response for a JSONPath request.");
        }

        return reader;
    }

    private static void ReturnBuffer<T>(ArrayPool<RespireJsonGetResult<T>> pool, RespireJsonGetResult<T>[] buffer)
        => pool.Return(buffer, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<T>());
}
