using System.Buffers.Text;
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using Respire.Internal;
using Respire.Protocol;
using Respire.Serialization;

namespace Respire;

/// <summary>
/// The reply of a command (<see cref="RespireClient.ExecuteAsync(RespireCommand, RespireValue[])"/>)
/// as a thin view over the RESP value. This is the one protocol-shaped public result type; the
/// typed command surface returns plain .NET types instead. Ordinary command results use GC-owned
/// storage and need no disposal. Explicit ExecuteLeaseAsync/ExecuteLeaseSpanAsync calls return
/// pooled storage that must be disposed. Disposal is idempotent across struct copies and
/// invalidates the root and its nested views for both owned and leased results.
/// </summary>
public readonly struct RespireResult : IDisposable, IReadOnlyList<RespireResult>
{
    private readonly PooledValueOwner? _owner;
    private readonly PooledValueOwner? _lifetime;
    private readonly RespValue _borrowed;
    private readonly IRespireSerializer? _serializer;

    /// <summary>Root result: owns the pooled reply.</summary>
    internal RespireResult(in RespValue value, IRespireSerializer? serializer = null)
    {
        _owner = new PooledValueOwner(in value);
        _serializer = serializer ?? RespireSerializer.Default;
    }

    /// <summary>Materializes a retained result before its borrowed reply owner is disposed.</summary>
    internal static RespireResult CreateOwned(in RespValue value, IRespireSerializer? serializer = null)
    {
        var owned = value.ToOwned();
        return new(in owned, serializer);
    }

    /// <summary>Copies a completed lease and releases it before publishing the owned result.</summary>
#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    internal static async ValueTask<RespireResult> MaterializeAsync(ValueTask<RespireResult> response)
    {
        using var lease = await response.ConfigureAwait(false);
        var value = lease.Value;
        return CreateOwned(in value, lease._serializer);
    }

    /// <summary>Nested element view: storage belongs to the root.</summary>
    private RespireResult(
        in RespValue borrowed, PooledValueOwner lifetime, IRespireSerializer? serializer)
    {
        _borrowed = borrowed;
        _lifetime = lifetime;
        _serializer = serializer;
    }

    private PooledValueOwner? Lifetime => _owner ?? _lifetime;

    private RespValue Value
    {
        get
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            return _owner?.Value ?? _borrowed;
        }
    }

    /// <summary>Gets whether the root result owning this view has been disposed.</summary>
    public bool IsDisposed => Lifetime is null || Lifetime.IsDisposed;

    /// <summary>The RESP wire type of this result.</summary>
    public RespireDataType Type => Value.Type;

    /// <summary>Whether the server returned RESP null.</summary>
    public bool IsNull => Value.IsNull;

    /// <summary>The original null framing type, or null for a non-null reply.</summary>
    /// <remarks>Distinguishes RESP2 null bulk strings and arrays from RESP3 null.
    /// <see cref="Type"/> continues to return <see cref="RespireDataType.Null"/> for all null replies.</remarks>
    public RespireDataType? NullWireType
    {
        get
        {
            var value = Value;
            return value.IsNull ? value.NullWireType : null;
        }
    }

    /// <summary>True for a RESP error element (top-level errors throw instead).</summary>
    public bool IsError => Value.IsError;

    /// <summary>The server error text.</summary>
    public string ErrorMessage => Value.GetErrorMessage();

    /// <summary>
    /// The reply as text. String replies are decoded as UTF-8, and integer, double, boolean and big
    /// number replies are formatted with the invariant culture. A null reply returns an empty string.
    /// </summary>
    /// <exception cref="InvalidCastException">The reply is an aggregate (array, map, set, push or
    /// attribute) or an error element.</exception>
    public string AsString()
    {
        var value = Value;

        if (value.IsError || IsAggregate(value.Type))
        {
            throw CannotConvert(value.Type, "a string");
        }

        return value.AsString();
    }

    /// <summary>
    /// The reply as text, or an empty string for aggregates and error elements. Only the RediSearch
    /// reply parsers use this: they keep aggregate and error field values in structured form and
    /// need lenient text for scalar fields. Every other caller uses <see cref="AsString"/>, which throws.
    /// </summary>
    internal string AsStringOrEmpty() => Value.AsString();

    /// <summary>
    /// The reply as a 64-bit integer. RESP integers are returned as-is, RESP booleans as 1 or 0, and
    /// string replies are parsed as invariant integer text (for example a bulk string <c>"42"</c>).
    /// </summary>
    /// <exception cref="InvalidCastException">The reply is null, a double, an aggregate, an error
    /// element, or text that is not a 64-bit integer.</exception>
    public long AsInteger()
    {
        var value = Value;

        if (TryReadInteger(in value, out long parsed))
        {
            return parsed;
        }

        throw CannotConvert(value, "an integer");
    }

    internal long ReadRequiredInteger()
    {
        var value = Value;

        if (value.Type != RespireDataType.Integer)
        {
            throw new RespireProtocolException($"Expected a RESP integer reply but received {value.Type}.");
        }

        return value.AsInteger();
    }

    /// <summary>
    /// The reply as a double. RESP doubles are returned as-is. Other replies are parsed from their
    /// text using the invariant culture, with support for Redis's inf, +inf, and -inf spellings.
    /// </summary>
    /// <exception cref="FormatException">The reply is not a RESP double and its text does not parse as one.</exception>
    public double AsDouble()
    {
        var value = Value;

        if (value.Type == RespireDataType.Double)
        {
            return value.AsDouble();
        }

        if (value.Type == RespireDataType.Integer)
        {
            return value.AsInteger();
        }

        if (!IsTextual(value.Type))
        {
            throw new FormatException($"A {value.Type} reply cannot be read as a double.");
        }

        var text = value.AsSpan();

        if (ReplyDouble.TryParse(text, out double parsed))
        {
            return parsed;
        }

        if (text.SequenceEqual("inf"u8) || text.SequenceEqual("+inf"u8))
        {
            return double.PositiveInfinity;
        }

        if (text.SequenceEqual("-inf"u8))
        {
            return double.NegativeInfinity;
        }

        throw new FormatException($"The {value.Type} reply {DescribeText(in value)} is not a valid double.");
    }

    /// <summary>
    /// The reply as a flag. RESP booleans are returned as-is. Integer replies, and string replies
    /// holding integer text such as <c>"1"</c>, are true when non-zero.
    /// </summary>
    /// <exception cref="InvalidCastException">The reply is null, a double, an aggregate, an error
    /// element, or text that is not an integer.</exception>
    public bool AsBoolean()
    {
        var value = Value;

        if (TryReadInteger(in value, out long parsed))
        {
            return parsed != 0;
        }

        throw CannotConvert(value, "a boolean");
    }

    private static bool TryReadInteger(in RespValue value, out long parsed)
    {
        switch (value.Type)
        {
            case RespireDataType.Integer:
                parsed = value.AsInteger();
                return true;
            case RespireDataType.Boolean:
                parsed = value.AsBoolean() ? 1 : 0;
                return true;
            case var type when IsTextual(type):
                var text = value.AsSpan();
                return Utf8Parser.TryParse(text, out parsed, out int consumed) && consumed == text.Length;
            default:
                parsed = 0;
                return false;
        }
    }

    private static bool IsTextual(RespireDataType type)
        => type is RespireDataType.SimpleString or RespireDataType.BulkString
            or RespireDataType.VerbatimString or RespireDataType.BigNumber;

    private static bool IsAggregate(RespireDataType type)
        => type is RespireDataType.Array or RespireDataType.Map or RespireDataType.Set
            or RespireDataType.Push or RespireDataType.Attribute;

    private static InvalidCastException CannotConvert(in RespValue value, string target)
        => IsTextual(value.Type)
            ? new InvalidCastException($"The {value.Type} reply {DescribeText(in value)} is not {target}.")
            : CannotConvert(value.Type, target);

    /// <summary>
    /// Quotes a text reply for an exception message, keeping at most <see cref="MaxDescribedTextBytes"/>
    /// bytes so a large value does not end up whole in the message, logs or error telemetry.
    /// </summary>
    private static string DescribeText(in RespValue value)
    {
        var text = value.AsSpan();

        if (text.Length <= MaxDescribedTextBytes)
        {
            return $"'{Encoding.UTF8.GetString(text)}'";
        }

        int length = MaxDescribedTextBytes;

        // Cut on a UTF-8 character boundary: step back over continuation bytes (10xxxxxx).
        while (length > 0 && (text[length] & 0xC0) == 0x80)
        {
            length--;
        }

        return $"'{Encoding.UTF8.GetString(text[..length])}...' ({text.Length} bytes)";
    }

    private const int MaxDescribedTextBytes = 64;

    private static InvalidCastException CannotConvert(RespireDataType type, string target)
        => new($"A {type} reply cannot be read as {target}.");

    /// <summary>Returns the borrowed raw bytes for a string-like result.</summary>
    public ReadOnlySpan<byte> AsSpan() => Value.AsSpan();

    /// <summary>Copies a string-like result into a byte array.</summary>
    public byte[] AsBytes() => Value.AsSpan().ToArray();

    /// <summary>
    /// Converts the reply using primitive fast paths or the serializer configured on the client
    /// that produced this result.
    /// </summary>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public T? As<T>()
    {
        var value = Value;

        if (value.IsNull)
        {
            return default;
        }

        if (typeof(T) == typeof(string))
        {
            return (T)(object)value.AsString();
        }

        if (PrimitiveCodec.TryDeserializeBytes<T>(in value, out var bytes))
        {
            return bytes;
        }

        if (PrimitiveCodec.TryDeserialize<T>(in value, out var primitive))
        {
            return primitive;
        }

        return (_serializer ?? RespireSerializer.Default).Deserialize<T>(value.AsSpan());
    }

    /// <summary>Element count for aggregate replies (map pairs count as two elements).</summary>
    public int Count => Value.AsArray().Length;

    /// <summary>A non-owning view of an aggregate element; valid while the root is undisposed.</summary>
    public RespireResult this[int index]
        => new(in Value.AsArray()[index], Lifetime!, _serializer);

    /// <summary>Enumerates non-owning aggregate element views without allocating.</summary>
    public Enumerator GetEnumerator() => new(this);

    IEnumerator<RespireResult> IEnumerable<RespireResult>.GetEnumerator() => GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <inheritdoc/>
    public override string ToString() => Value.ToString();

    /// <summary>Invalidates a root result and releases any pooled buffers. Required only for explicit leases; safe to call more than once.</summary>
    public void Dispose() => _owner?.Dispose();

    /// <summary>Enumerates non-owning views over an aggregate result's elements.</summary>
    public struct Enumerator : IEnumerator<RespireResult>
    {
        private readonly RespireResult _result;
        private int _index;

        internal Enumerator(RespireResult result)
        {
            _result = result;
            _index = -1;
        }

        /// <summary>Gets the element at the current enumerator position.</summary>
        public readonly RespireResult Current => _result[_index];

        readonly object IEnumerator.Current => Current;

        /// <summary>Advances to the next aggregate element.</summary>
        public bool MoveNext()
        {
            var next = _index + 1;

            if (next >= _result.Count)
            {
                return false;
            }

            _index = next;
            return true;
        }

        /// <summary>Resets the enumerator to its initial position.</summary>
        public void Reset() => _index = -1;

        /// <summary>Releases the enumerator. No resources are owned.</summary>
        public readonly void Dispose()
        {
        }
    }
}
