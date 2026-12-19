using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Respire.Internal;
using Respire.Networking;

namespace Respire.Protocol;

/// <summary>
/// A RESP2/RESP3 value as a discriminated-union struct. String-like payloads reference either
/// caller-supplied memory or a pooled buffer copied off the wire; aggregate values (array, map,
/// set, push) reference an element array that may also be pooled.
/// </summary>
/// <remarks>
/// Values produced by the connection own pooled storage: call <see cref="Dispose"/> when done
/// to return buffers to the pools. Forgetting to dispose is safe — the buffers are simply
/// collected by the GC instead of being reused.
/// Complete aggregate string children can borrow slices of the root's payload. Keep the root alive
/// while reading children; use <see cref="ToOwned"/> to retain a child beyond the root's disposal.
/// Fragmented replies may own separate child buffers. The same root lifetime contract applies
/// to both parse paths; callers must not depend on an individual child's storage ownership.
/// </remarks>
internal readonly struct RespValue : IEquatable<RespValue>, IDisposable
{
    private const int SparsePayloadMinimumFrameLength = 4 * 1024;
    private const int SparsePayloadFrameRatio = 8;

    [Flags]
    internal enum ValueFlags : byte
    {
        None = 0,
        PooledPayload = 1,
        PooledElements = 2,
        TransactionStateCleared = 4,
        DeferredPayload = 8,

        // Set only after binding a complete frame, when no child owns pooled storage.
        NoChildDispose = 16,

        // Set only with NoChildDispose, by the parser, when every child is a scalar, an interned or
        // empty string, or an unpooled empty aggregate. Such children reference nothing collectable,
        // so their slots can return to the pool without clearing.
        NoChildReferences = 32,
    }

    private const ValueFlags PooledStorage = ValueFlags.PooledPayload | ValueFlags.PooledElements;

    // A parsed child with any of these flags owns storage or still needs its payload materialized.
    private const ValueFlags ChildStorage = PooledStorage | ValueFlags.DeferredPayload;

    // Parsers OR their children's flags together to choose the aggregate's disposal flags.
    internal ValueFlags Flags => _flags;

    // ToOwned packs child payloads into one array up to this size; larger trees copy per child
    // so one retained child cannot pin a large shared array.
    private const int OwnedPayloadCoalesceLimit = 1024 * 1024;

    private readonly RespireDataType _type;
    private readonly ValueFlags _flags;
    private readonly long _integerValue;
    private readonly ReadOnlyMemory<byte> _payload;
    private readonly RespValue[]? _elements;
    private readonly int _elementCount;

    public RespireDataType Type => _type;

    public bool IsNull => _type == RespireDataType.Null;

    // Null needs no numeric storage. Retain framing here without growing every parsed value.
    internal RespireDataType NullWireType => _integerValue == 0 ? RespireDataType.Null : (RespireDataType)_integerValue;

    public bool IsError => _type is RespireDataType.Error or RespireDataType.BulkError;

    // Retained queue errors carry EXEC's confirmed outcome without changing payload ownership.
    internal bool TransactionStateCleared => (_flags & ValueFlags.TransactionStateCleared) != 0;

    internal RespValue WithTransactionStateCleared()
        => new(_type, _flags | ValueFlags.TransactionStateCleared, _integerValue, _payload, _elements, _elementCount);

    private RespValue(RespireDataType type, ValueFlags flags = ValueFlags.None, long integerValue = 0,
        ReadOnlyMemory<byte> payload = default, RespValue[]? elements = null, int elementCount = 0)
    {
        _type = type;
        _flags = flags;
        _integerValue = integerValue;
        _payload = payload;
        _elements = elements;
        _elementCount = elementCount;
    }

    public static readonly RespValue Null = new(RespireDataType.Null);

    internal static RespValue NullFromWire(RespireDataType wireType)
        => new(RespireDataType.Null, integerValue: (long)wireType);
    public static readonly RespValue True = new(RespireDataType.Boolean, integerValue: 1);
    public static readonly RespValue False = new(RespireDataType.Boolean, integerValue: 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static RespValue Integer(long value) => new(RespireDataType.Integer, integerValue: value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static RespValue Boolean(bool value) => value ? True : False;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static RespValue Double(double value)
        => new(RespireDataType.Double, integerValue: BitConverter.DoubleToInt64Bits(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static RespValue SimpleString(ReadOnlyMemory<byte> buffer, int startIndex, int length)
        => new(RespireDataType.SimpleString, payload: buffer.Slice(startIndex, length));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static RespValue SimpleString(ReadOnlyMemory<byte> buffer)
        => new(RespireDataType.SimpleString, payload: buffer);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static RespValue BulkString(ReadOnlyMemory<byte> buffer, int startIndex, int length)
        => new(RespireDataType.BulkString, payload: buffer.Slice(startIndex, length));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static RespValue BulkString(ReadOnlyMemory<byte> buffer)
        => new(RespireDataType.BulkString, payload: buffer);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static RespValue Error(ReadOnlyMemory<byte> buffer, int startIndex, int length)
        => new(RespireDataType.Error, payload: buffer.Slice(startIndex, length));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static RespValue Error(ReadOnlyMemory<byte> buffer)
        => new(RespireDataType.Error, payload: buffer);

    public static RespValue SimpleString(string value) => CreateStringValue(value, RespireDataType.SimpleString);

    public static RespValue BulkString(string value) => CreateStringValue(value, RespireDataType.BulkString);

    public static RespValue Error(string value) => CreateStringValue(value, RespireDataType.Error);

    private static RespValue CreateStringValue(string value, RespireDataType type)
    {
        if (string.IsNullOrEmpty(value))
        {
            return new RespValue(type);
        }

        return new RespValue(type, payload: Encoding.UTF8.GetBytes(value));
    }

    public static RespValue Array(params RespValue[] values)
        => new(RespireDataType.Array, elements: values, elementCount: values.Length);

    public static RespValue Array(ReadOnlySpan<RespValue> values)
        => new(RespireDataType.Array, elements: values.ToArray(), elementCount: values.Length);

    /// <summary>Wire-path factory: payload lives in an array rented from <see cref="RespirePools.ResponsePayloads"/>.</summary>
    internal static RespValue PooledString(RespireDataType type, byte[] pooledArray, int length)
        => new(type, ValueFlags.PooledPayload, payload: new ReadOnlyMemory<byte>(pooledArray, 0, length));

    /// <summary>Wire-path empty string: owns no pooled storage, so disposal has nothing to return.</summary>
    internal static RespValue EmptyString(RespireDataType type)
        => new(type, payload: System.Array.Empty<byte>());

    /// <summary>Wire-path empty aggregate: owns no pooled storage, so disposal has nothing to return.</summary>
    internal static RespValue EmptyAggregate(RespireDataType type)
        => new(type, elements: [], elementCount: 0);

    /// <summary>
    /// Wire-path factory: elements live in an array rented from <see cref="RespirePools.ValueArrays"/>.
    /// Without the children's flags, disposal conservatively disposes and clears every child.
    /// </summary>
    internal static RespValue PooledAggregate(RespireDataType type, RespValue[] pooledElements, int count)
        => new(type, ValueFlags.PooledElements, elements: pooledElements, elementCount: count);

    /// <summary>
    /// Wire-path factory: elements live in an array rented from <see cref="RespirePools.ValueArrays"/>.
    /// <paramref name="childFlags"/> is the union of every child's <see cref="Flags"/>. Children that own
    /// no storage and have no deferred payload are neither disposed nor cleared when this value is.
    /// </summary>
    internal static RespValue PooledAggregate(RespireDataType type, RespValue[] pooledElements, int count,
        ValueFlags childFlags)
    {
        var flags = (childFlags & ChildStorage) == 0
            ? ValueFlags.PooledElements | ValueFlags.NoChildDispose | ValueFlags.NoChildReferences
            : ValueFlags.PooledElements;

        return new(type, flags, elements: pooledElements, elementCount: count);
    }

    /// <summary>Parser-local wire offsets; never exposed until the complete root owns their payload.</summary>
    internal static RespValue DeferredString(RespireDataType type, int offset, int length)
        => new(type, ValueFlags.DeferredPayload, integerValue: offset, elementCount: length);

    [Conditional("DEBUG")]
    internal void AssertMaterialized()
    {
        Debug.Assert((_flags & ValueFlags.DeferredPayload) == 0,
            "Parser-local payload offsets must be materialized before returning a complete value.");

        if (_elements is null)
        {
            return;
        }

        for (var i = 0; i < _elementCount; i++)
        {
            _elements[i].AssertMaterialized();
        }
    }

    /// <summary>Copies deferred aggregate payloads into shared or per-child storage.</summary>
    internal RespValue CopyDeferredPayloads(ReadOnlySpan<byte> buffer, int start, int length, int payloadBytes)
    {
        // Top-level attributes can precede a scalar. Keep that scalar's ordinary payload ownership.
        if ((_flags & ValueFlags.DeferredPayload) != 0)
        {
            return RespParser.CopyToPooled(_type, buffer.Slice((int)_integerValue, _elementCount));
        }

        if (length > RespirePools.MaxPooledResponsePayloadLength
            || (length >= SparsePayloadMinimumFrameLength && (long)payloadBytes * SparsePayloadFrameRatio < length))
        {
            // Avoid unpooled frames and large copies dominated by discarded attributes,
            // integer tokens or framing. Small replies retain the single-copy path.
            return CopyDeferredPayloadsIndividually(buffer);
        }

        var array = RespirePools.ResponsePayloads.Rent(length);
        buffer.Slice(start, length).CopyTo(array);
        var frame = new ReadOnlyMemory<byte>(array, 0, length);
        var flags = _flags | ValueFlags.PooledPayload;

        if (!BindDeferredPayloads(frame, start))
        {
            flags |= ValueFlags.NoChildDispose;
        }

        return new(_type, flags, _integerValue, frame, _elements, _elementCount);
    }

    /// <summary>Materializes retained partial children before receive-buffer reuse.</summary>
    internal RespValue CopyDeferredPayloadsIndividually(ReadOnlySpan<byte> buffer)
    {
        if ((_flags & ValueFlags.DeferredPayload) != 0)
        {
            return RespParser.CopyToPooled(_type, buffer.Slice((int)_integerValue, _elementCount));
        }

        CopyDeferredChildren(buffer);
        return this;
    }

    private void CopyDeferredChildren(ReadOnlySpan<byte> buffer)
    {
        // Struct copies share _elements, so replacing children updates the original tree.
        if (_elements is null)
        {
            return;
        }

        var children = _elements.AsSpan(0, _elementCount);

        for (var i = 0; i < children.Length; i++)
        {
            ref var child = ref children[i];

            if ((child._flags & ValueFlags.DeferredPayload) != 0)
            {
                child = RespParser.CopyToPooled(child._type, buffer.Slice((int)child._integerValue, child._elementCount));
            }
            else if (child._elements is not null)
            {
                child.CopyDeferredChildren(buffer);
            }
        }
    }

    /// <summary>
    /// Points deferred children at the shared frame. Returns whether any child still owns
    /// storage that disposal must release.
    /// </summary>
    private bool BindDeferredPayloads(ReadOnlyMemory<byte> frame, int start)
    {
        if (_elements is null)
        {
            return false;
        }

        var children = _elements.AsSpan(0, _elementCount);
        var childrenNeedDispose = false;

        for (var i = 0; i < children.Length; i++)
        {
            ref var child = ref children[i];

            if ((child._flags & ValueFlags.DeferredPayload) != 0)
            {
                child = new(child._type, payload: frame.Slice((int)child._integerValue - start, child._elementCount));
            }
            else if (child._elements is not null)
            {
                // An unpooled empty aggregate owns nothing; any other nested aggregate does.
                if (child._elementCount == 0)
                {
                    childrenNeedDispose |= (child._flags & PooledStorage) != 0;
                    continue;
                }

                if (!child.BindDeferredPayloads(frame, start))
                {
                    child = new(child._type, child._flags | ValueFlags.NoChildDispose, child._integerValue,
                        child._payload, child._elements, child._elementCount);
                }

                childrenNeedDispose = true;
            }
            else if ((child._flags & PooledStorage) != 0)
            {
                childrenNeedDispose = true;
            }
        }

        return childrenNeedDispose;
    }

    /// <summary>Deep-copies this value into GC-owned storage with no pooled-buffer ownership.</summary>
    internal RespValue ToOwned()
    {
        if (_elements is not null)
        {
            if (_elementCount == 0)
            {
                return new RespValue(_type, elements: [], elementCount: 0);
            }

            // Children may borrow the root's frame; owned children share one exact-size array instead.
            var payloadBytes = SumChildPayloadBytes();

            if (payloadBytes is > 0 and <= OwnedPayloadCoalesceLimit)
            {
                var shared = GC.AllocateUninitializedArray<byte>((int)payloadBytes);
                var offset = 0;
                return CopyToShared(shared, ref offset);
            }

            var elements = new RespValue[_elementCount];

            for (var i = 0; i < _elementCount; i++)
            {
                elements[i] = _elements[i].ToOwned();
            }

            return new RespValue(_type, elements: elements, elementCount: elements.Length);
        }

        if (!_payload.IsEmpty)
        {
            return new RespValue(_type, payload: _payload.ToArray());
        }

        return new RespValue(_type, integerValue: _integerValue);
    }

    private long SumChildPayloadBytes()
    {
        long total = 0;

        foreach (ref readonly var child in _elements.AsSpan(0, _elementCount))
        {
            total += child._elements is null ? child._payload.Length : child.SumChildPayloadBytes();
        }

        return total;
    }

    private RespValue CopyToShared(byte[] shared, ref int offset)
    {
        if (_elements is null)
        {
            if (_payload.IsEmpty)
            {
                return new RespValue(_type, integerValue: _integerValue);
            }

            var length = _payload.Length;
            _payload.Span.CopyTo(shared.AsSpan(offset, length));
            var payload = new ReadOnlyMemory<byte>(shared, offset, length);
            offset += length;
            return new RespValue(_type, payload: payload);
        }

        if (_elementCount == 0)
        {
            return new RespValue(_type, elements: [], elementCount: 0);
        }

        var elements = new RespValue[_elementCount];

        for (var i = 0; i < elements.Length; i++)
        {
            elements[i] = _elements[i].CopyToShared(shared, ref offset);
        }

        return new RespValue(_type, elements: elements, elementCount: elements.Length);
    }

    /// <summary>Approximate bytes retained by an owned copy of this value.</summary>
    internal long GetOwnedSize()
    {
        if (_elements is null)
        {
            return 32L + _payload.Length;
        }

        // ToOwned copies children, not the aggregate's shared wire frame.
        long size = 32;

        for (var index = 0; index < _elementCount; index++)
        {
            size += _elements[index].GetOwnedSize();
        }

        return size;
    }

    public long AsInteger() => _type == RespireDataType.Integer ? _integerValue : 0;

    public bool AsBoolean() => _type == RespireDataType.Boolean && _integerValue != 0;

    public double AsDouble() => _type == RespireDataType.Double ? BitConverter.Int64BitsToDouble(_integerValue) : 0.0;

    /// <summary>The value's element list for aggregate types (map pairs are flattened key,value,key,value).</summary>
    public ReadOnlySpan<RespValue> AsArray()
        => _elements is null ? default : _elements.AsSpan(0, _elementCount);

    public ReadOnlySpan<byte> AsSpan()
    {
        switch (_type)
        {
            case RespireDataType.SimpleString:
            case RespireDataType.BulkString:
            case RespireDataType.Error:
            case RespireDataType.BulkError:
            case RespireDataType.BigNumber:
                return _payload.Span;
            case RespireDataType.VerbatimString:
                // RESP3 verbatim strings carry a 3-char format prefix and a colon ("txt:...").
                var span = _payload.Span;
                return span.Length >= 4 ? span[4..] : span;
            default:
                return default;
        }
    }

    internal ReadOnlyMemory<byte> AsMemory()
        => _type is RespireDataType.SimpleString or RespireDataType.BulkString
            or RespireDataType.Error or RespireDataType.BulkError or RespireDataType.BigNumber
            ? _payload
            : default;

    public string AsString()
    {
        return _type switch
        {
            RespireDataType.SimpleString or RespireDataType.BulkString or RespireDataType.BigNumber =>
                Utf8String.GetString(_payload),
            RespireDataType.VerbatimString => DecodeVerbatimString(),
            RespireDataType.Integer => FormatInteger(),
            RespireDataType.Boolean => AsBoolean().ToString(),
            RespireDataType.Double => FormatDouble(),
            _ => string.Empty,
        };
    }

    // Protocol text must not follow the caller's culture: de-DE writes "1,5" and sv-SE uses U+2212
    // for the minus sign, so numeric replies use invariant round-trip formatting.
    private string FormatInteger() => _integerValue.ToString(CultureInfo.InvariantCulture);

    private string FormatDouble() => AsDouble().ToString("R", CultureInfo.InvariantCulture);

    private string DecodeVerbatimString()
    {
        var payload = _payload;

        if (payload.Length >= 4)
        {
            payload = payload[4..];
        }

        return Utf8String.GetString(payload);
    }

    public string GetErrorMessage()
        => IsError ? Utf8String.GetString(_payload) : string.Empty;

    /// <summary>
    /// If this value is a RESP error reply, disposes it and throws
    /// <see cref="RespireServerException"/> with the server's message.
    /// </summary>
    public void ThrowIfError()
    {
        if (IsError)
        {
            var message = GetErrorMessage();
            Dispose();
            throw new RespireServerException(message);
        }
    }

    /// <summary>
    /// Returns any pooled storage backing this value (recursively for aggregates). Safe to
    /// call multiple times only on distinct copies' first use — treat the value as invalid
    /// afterwards.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dispose()
    {
        // Scalars, borrowed children and unpooled empty aggregates own nothing: skip the call.
        if ((_flags & PooledStorage) == 0 && (_elements is null || _elementCount == 0))
        {
            return;
        }

        DisposeCore();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DisposeCore()
    {
        if ((_flags & ValueFlags.PooledPayload) != 0
            && _payload.Length > 0
            && MemoryMarshal.TryGetArray(_payload, out var segment)
            && segment.Array is { Length: > 0 } array)
        {
#if DEBUG
            // Expose invalid borrowed-child reads during development without release-path work.
            if (_elements is not null)
            {
                array.AsSpan(segment.Offset, _payload.Length).Fill(0xDD);
            }

#endif
            RespirePools.ResponsePayloads.Return(array);
        }

        if (_elements is not null)
        {
            var children = _elements.AsSpan(0, _elementCount);

            if ((_flags & ValueFlags.NoChildDispose) == 0)
            {
                foreach (ref readonly var child in children)
                {
                    child.Dispose();
                }
            }

            if ((_flags & ValueFlags.PooledElements) != 0 && _elements.Length > 0)
            {
                if ((_flags & ValueFlags.NoChildReferences) == 0)
                {
                    children.Clear();
                }

                RespirePools.ValueArrays.Return(_elements);
            }
        }
    }

    public override string ToString()
    {
        return _type switch
        {
            RespireDataType.Null => "null",
            RespireDataType.Boolean => AsBoolean().ToString(),
            RespireDataType.Integer => FormatInteger(),
            RespireDataType.Double => FormatDouble(),
            RespireDataType.Array or RespireDataType.Map or RespireDataType.Set or RespireDataType.Push
                => $"[{_type}({_elementCount})]",
            RespireDataType.SimpleString or RespireDataType.BulkString or RespireDataType.Error
                or RespireDataType.BulkError or RespireDataType.VerbatimString or RespireDataType.BigNumber
                => Utf8String.GetString(AsSpan()),
            _ => $"Unknown({_type})",
        };
    }

    public bool Equals(RespValue other)
    {
        if (_type != other._type)
        {
            return false;
        }

        switch (_type)
        {
            case RespireDataType.Null:
                return true;
            case RespireDataType.Boolean:
            case RespireDataType.Integer:
            case RespireDataType.Double:
                return _integerValue == other._integerValue;
            case RespireDataType.Array:
            case RespireDataType.Map:
            case RespireDataType.Set:
            case RespireDataType.Push:
                if (_elementCount != other._elementCount)
                {
                    return false;
                }

                for (var i = 0; i < _elementCount; i++)
                {
                    if (!_elements![i].Equals(other._elements![i]))
                    {
                        return false;
                    }
                }

                return true;
            default:
                return AsSpan().SequenceEqual(other.AsSpan());
        }
    }

    public override bool Equals(object? obj) => obj is RespValue other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(_type, IsNull ? 0 : _integerValue,
        _elements is null ? _payload.Length : 0, _elementCount);
}
