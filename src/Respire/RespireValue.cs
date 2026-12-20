using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;
using Respire.Internal;
using Respire.Protocol;

namespace Respire;

/// <summary>
/// A command argument. Implicitly convertible from strings, byte payloads, integers, doubles,
/// and booleans, so command methods take one parameter type instead of an overload matrix.
/// Input-only: command results come back as plain .NET types (<c>string?</c>, <c>long</c>, …),
/// never as this struct.
/// </summary>
public readonly partial struct RespireValue : IEquatable<RespireValue>, ISpanFormattable, IUtf8SpanFormattable, ISpanParsable<RespireValue>
{
    private const int StackallocThreshold = 256;
    private const int ScalarTextHashLimit = 16;
    private const int TextHashChunkLength = 64;

    private enum Kind : byte
    {
        Null = 0,
        String,
        PreEncoded,
        Bytes,
        Integer,
        UnsignedInteger,
        Single,
        Double,
        Boolean,
        Prefixed,
    }

    private readonly Kind _kind;
    private readonly string? _string;
    private readonly ReadOnlyMemory<byte> _bytes;
    private readonly long _number;
    private readonly KeyPrefix? _prefix;

    internal static RespireValue Prefixed(KeyPrefix prefix, string? text, ReadOnlyMemory<byte> bytes)
        => new(prefix, text, bytes);

    /// <summary>Creates a fixed option whose immutable generated frame serializes directly and whose identity remains text.</summary>
    internal static RespireValue PreEncodedOption(string text, ReadOnlyMemory<byte> frame)
        => new(Kind.PreEncoded, s: text, bytes: frame);

    private RespireValue(KeyPrefix prefix, string? text, ReadOnlyMemory<byte> bytes)
    {
        _kind = Kind.Prefixed;
        _prefix = prefix;
        _string = text;
        _bytes = bytes;
    }

    private RespireValue(Kind kind, string? s = null, ReadOnlyMemory<byte> bytes = default, long number = 0)
    {
        _kind = kind;
        _string = s;
        _bytes = bytes;
        _number = number;
    }

    /// <summary>Creates a UTF-8 command argument from text.</summary>
    public RespireValue(string value) : this(Kind.String, s: value ?? throw new ArgumentNullException(nameof(value)))
    {
    }

    /// <summary>Creates a binary-safe command argument.</summary>
    public RespireValue(ReadOnlyMemory<byte> value) : this(Kind.Bytes, bytes: value)
    {
    }

    /// <summary>
    /// Represents an absent optional argument. A null value cannot be serialized onto the Redis wire.
    /// </summary>
    public static readonly RespireValue Null;

    /// <summary>Whether this is the absent <see cref="Null"/> sentinel.</summary>
    public bool IsNull => _kind == Kind.Null;

    internal bool TryGetByteMemory(out ReadOnlyMemory<byte> bytes)
    {
        bytes = _bytes;
        return _kind == Kind.Bytes;
    }

    internal static void ThrowIfNull(RespireValue value, string paramName)
    {
        if (value.IsNull)
        {
            throw new ArgumentNullException(
                paramName,
                "A null value cannot be sent as a Redis argument; use an empty string or delete the key.");
        }
    }

    /// <summary>Converts text or null to a command argument.</summary>
    public static implicit operator RespireValue(string? value)
        => value is null ? Null : new RespireValue(value);

    /// <summary>Converts a byte array or null to a binary-safe command argument.</summary>
    public static implicit operator RespireValue(byte[]? value)
        => value is null ? Null : new RespireValue(value.AsMemory());

    /// <summary>Converts read-only bytes to a binary-safe command argument.</summary>
    public static implicit operator RespireValue(ReadOnlyMemory<byte> value) => new(value);

    /// <summary>Converts bytes to a binary-safe command argument.</summary>
    public static implicit operator RespireValue(Memory<byte> value) => new(value);

    /// <summary>Converts an array segment to a binary-safe command argument.</summary>
    public static implicit operator RespireValue(ArraySegment<byte> value) => new(value.AsMemory());

    /// <summary>Converts a key without changing its UTF-8 or binary representation.</summary>
    public static implicit operator RespireValue(RespireKey value) => value.AsValue();

    /// <summary>Converts a GUID using the invariant 36-character <c>D</c> format.</summary>
    public static implicit operator RespireValue(Guid value)
        => new(value.ToString("D", CultureInfo.InvariantCulture));

    /// <summary>Converts an instant using the invariant round-trip <c>O</c> format.</summary>
    public static implicit operator RespireValue(DateTimeOffset value)
        => new(value.ToString("O", CultureInfo.InvariantCulture));

    /// <summary>Converts a duration using the invariant constant <c>c</c> format.</summary>
    public static implicit operator RespireValue(TimeSpan value)
        => new(value.ToString("c", CultureInfo.InvariantCulture));

    /// <summary>Converts one UTF-16 code unit to a one-character string.</summary>
    public static implicit operator RespireValue(char value)
    {
        if (char.IsSurrogate(value))
        {
            throw new ArgumentOutOfRangeException(
                nameof(value), value, "An isolated UTF-16 surrogate cannot be encoded as UTF-8.");
        }

        return new RespireValue(value.ToString());
    }

    /// <summary>Converts a signed 64-bit integer to a command argument.</summary>
    public static implicit operator RespireValue(long value) => new(Kind.Integer, number: value);

    /// <summary>Converts an unsigned byte to a command argument.</summary>
    public static implicit operator RespireValue(byte value) => new(Kind.Integer, number: value);

    /// <summary>Converts a signed byte to a command argument.</summary>
    public static implicit operator RespireValue(sbyte value) => new(Kind.Integer, number: value);

    /// <summary>Converts a signed 16-bit integer to a command argument.</summary>
    public static implicit operator RespireValue(short value) => new(Kind.Integer, number: value);

    /// <summary>Converts an unsigned 16-bit integer to a command argument.</summary>
    public static implicit operator RespireValue(ushort value) => new(Kind.Integer, number: value);

    /// <summary>Converts a signed 32-bit integer to a command argument.</summary>
    public static implicit operator RespireValue(int value) => new(Kind.Integer, number: value);

    /// <summary>Converts an unsigned 32-bit integer to a command argument.</summary>
    public static implicit operator RespireValue(uint value) => new(Kind.Integer, number: value);

    /// <summary>Converts an unsigned 64-bit integer to a command argument.</summary>
    public static implicit operator RespireValue(ulong value)
        => new(Kind.UnsignedInteger, number: unchecked((long)value));

    /// <summary>Converts a single-precision number using invariant formatting.</summary>
    public static implicit operator RespireValue(float value)
        => new(Kind.Single, number: BitConverter.SingleToInt32Bits(value));

    /// <summary>Converts a double-precision number using invariant formatting.</summary>
    public static implicit operator RespireValue(double value)
        => new(Kind.Double, number: BitConverter.DoubleToInt64Bits(value));

    /// <summary>Converts a decimal number using invariant formatting.</summary>
    public static implicit operator RespireValue(decimal value)
        => new(value.ToString(CultureInfo.InvariantCulture));

    /// <summary>Converts a boolean to Redis <c>1</c> or <c>0</c>.</summary>
    public static implicit operator RespireValue(bool value)
        => new(Kind.Boolean, number: value ? 1 : 0);

    /// <summary>Tests two command arguments for value equality.</summary>
    public static bool operator ==(RespireValue left, RespireValue right) => left.Equals(right);

    /// <summary>Tests two command arguments for value inequality.</summary>
    public static bool operator !=(RespireValue left, RespireValue right) => !left.Equals(right);

    /// <summary>Serializes this argument as one RESP bulk string.</summary>
    internal void WriteTo(ref RespWriter writer)
    {
        switch (_kind)
        {
            case Kind.Null:
                throw new ArgumentException(
                    "A null value cannot be sent as a Redis argument; use an empty string or delete the key.");
            case Kind.String:
                writer.WriteBulkString(_string!);
                break;
            case Kind.PreEncoded:
                writer.WriteRaw(_bytes.Span);
                break;
            case Kind.Bytes:
                writer.WriteBulkString(_bytes.Span);
                break;
            case Kind.Prefixed:
                writer.WritePrefixedKey(_prefix!, _string, _bytes);
                break;
            case Kind.Integer:
                writer.WriteBulkInteger(_number);
                break;
            case Kind.UnsignedInteger:
                writer.WriteBulkUInt64(unchecked((ulong)_number));
                break;
            case Kind.Single:
                writer.WriteBulkSingle(BitConverter.Int32BitsToSingle((int)_number));
                break;
            case Kind.Double:
                writer.WriteBulkDouble(BitConverter.Int64BitsToDouble(_number));
                break;
            case Kind.Boolean:
                writer.WriteRaw(_number != 0 ? "$1\r\n1\r\n"u8 : "$1\r\n0\r\n"u8);
                break;
            default:
                throw new InvalidOperationException($"Unsupported RespireValue kind '{_kind}'.");
        }
    }

    internal bool TryGetClusterSlot(out int slot)
    {
        if (_kind == Kind.Prefixed)
        {
            slot = GetPrefixedClusterSlot();
            return true;
        }

        if (_kind is Kind.String or Kind.PreEncoded)
        {
            slot = ClusterHash.GetSlot(_string!);
            return true;
        }

        if (_kind == Kind.Bytes)
        {
            slot = ClusterHash.GetSlot(_bytes.Span);
            return true;
        }

        slot = GetScalarClusterSlot();
        return true;
    }

    internal int GetPrefixedClusterSlot()
    {
        if (_prefix!.TryGetTaggedSlot(_string, _bytes, out var slot))
        {
            return slot;
        }

        var length = GetWireLength();
        byte[]? rented = null;
        // stackalloc-audit[838d53e54da07a09]: init: WriteWirePayload writes GetWireLength() bytes, the length used to size the buffer;
        // read: only payload[..length] is read; failure: a writer throw exits through finally before any read,
        // and the rented array is cleared on return.
        Span<byte> payload = length <= StackallocThreshold ? stackalloc byte[length]
            : (rented = ArrayPool<byte>.Shared.Rent(length));

        try
        {
            WriteWirePayload(payload);
            return ClusterHash.GetSlot(payload[..length]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int GetScalarClusterSlot()
    {
        switch (_kind)
        {
            case Kind.Integer:
                // stackalloc-audit[20a525cc283d1c24]: init: Utf8Formatter.TryFormat writes the long digits it reports;
                // read: only the reported prefix is read; failure: 20 bytes hold any such value, and a false result would report zero bytes.
                Span<byte> integerDigits = stackalloc byte[20];
                Utf8Formatter.TryFormat(_number, integerDigits, out var integerWritten);
                return ClusterHash.GetSlot(integerDigits[..integerWritten]);
            case Kind.UnsignedInteger:
                // stackalloc-audit[20a525cc283d1c24]: init: Utf8Formatter.TryFormat writes the ulong digits it reports;
                // read: only the reported prefix is read; failure: 20 bytes hold any such value, and a false result would report zero bytes.
                Span<byte> unsignedDigits = stackalloc byte[20];
                Utf8Formatter.TryFormat(unchecked((ulong)_number), unsignedDigits, out var unsignedWritten);
                return ClusterHash.GetSlot(unsignedDigits[..unsignedWritten]);
            case Kind.Single:
                // stackalloc-audit[20a525cc283d1c24]: init: Utf8Formatter.TryFormat writes the float digits it reports;
                // read: only the reported prefix is read; failure: 16 bytes hold any such value, and a false result would report zero bytes.
                Span<byte> singleDigits = stackalloc byte[16];
                Utf8Formatter.TryFormat(
                    BitConverter.Int32BitsToSingle((int)_number), singleDigits, out var singleWritten);
                return ClusterHash.GetSlot(singleDigits[..singleWritten]);
            case Kind.Double:
                // stackalloc-audit[20a525cc283d1c24]: init: Utf8Formatter.TryFormat writes the double digits it reports;
                // read: only the reported prefix is read; failure: 32 bytes hold any such value, and a false result would report zero bytes.
                Span<byte> doubleDigits = stackalloc byte[32];
                Utf8Formatter.TryFormat(BitConverter.Int64BitsToDouble(_number), doubleDigits, out var doubleWritten);
                return ClusterHash.GetSlot(doubleDigits[..doubleWritten]);
            case Kind.Boolean:
                return ClusterHash.GetSlot(_number != 0 ? "1"u8 : "0"u8);
            default:
                return ClusterHash.GetSlot(ReadOnlySpan<byte>.Empty);
        }
    }

    internal bool TryGetInt64(out long value)
    {
        switch (_kind)
        {
            case Kind.Integer:
                value = _number;
                return true;
            case Kind.UnsignedInteger when _number >= 0:
                value = _number;
                return true;
            case Kind.String:
            case Kind.PreEncoded:
                return TryParseRedisInt64(_string.AsSpan(), out value);
            case Kind.Bytes:
                return TryParseRedisInt64(_bytes.Span, out value);
            case Kind.Boolean:
                value = _number;
                return true;
            case Kind.Prefixed:
                return TryGetPrefixedInt64(out value);
            default:
                value = 0;
                return false;
        }
    }

    /// <summary>
    /// True when this value is a numeric scan cursor of zero as Redis reads it (<c>strtoul</c>): an
    /// optional sign followed by one or more <c>0</c> digits, so <c>00</c> and <c>+0</c> start a scan.
    /// Whitespace and any other text are not zero, matching the server's rejection of them.
    /// </summary>
    internal bool IsZeroScanCursor()
    {
        switch (_kind)
        {
            case Kind.Integer:
            case Kind.UnsignedInteger:
            case Kind.Boolean:
                return _number == 0;
            case Kind.String:
            case Kind.PreEncoded:
                return IsZeroScanCursorText(_string.AsSpan());
            case Kind.Bytes:
                return IsZeroScanCursorText(_bytes.Span);
            case Kind.Prefixed:
                return IsPrefixedZeroScanCursor();
            default:
                return false;
        }
    }

    private bool IsPrefixedZeroScanCursor()
    {
        ReadOnlySpan<byte> prefix = _prefix!.Bytes;

        if (prefix.IsEmpty)
        {
            return _string is not null ? IsZeroScanCursorText(_string.AsSpan()) : IsZeroScanCursorText(_bytes.Span);
        }

        prefix = SkipSign(prefix);
        var valueLength = _string?.Length ?? _bytes.Length;

        return prefix.Length + valueLength > 0
            && HasOnlyZeroDigits(prefix)
            && (_string is not null ? HasOnlyZeroDigits(_string.AsSpan()) : HasOnlyZeroDigits(_bytes.Span));
    }

    private static bool IsZeroScanCursorText<TChar>(ReadOnlySpan<TChar> text)
        where TChar : unmanaged, IBinaryInteger<TChar>
    {
        text = SkipSign(text);
        return !text.IsEmpty && HasOnlyZeroDigits(text);
    }

    private static ReadOnlySpan<TChar> SkipSign<TChar>(ReadOnlySpan<TChar> text)
        where TChar : unmanaged, IBinaryInteger<TChar>
        => !text.IsEmpty && int.CreateTruncating(text[0]) is '+' or '-' ? text[1..] : text;

    private static bool HasOnlyZeroDigits<TChar>(ReadOnlySpan<TChar> text)
        where TChar : unmanaged, IBinaryInteger<TChar>
    {
        foreach (var character in text)
        {
            if (int.CreateTruncating(character) != '0')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Parses <paramref name="text"/> with the integer grammar Redis applies to command arguments
    /// (<c>string2ll</c>): an optional leading <c>-</c>, then <c>0</c> or digits without a leading zero,
    /// and nothing else. Whitespace, <c>+</c>, <c>-0</c>, separators and overflow are rejected, so text
    /// and its UTF-8 bytes always give the same answer.
    /// </summary>
    private static bool TryParseRedisInt64<TChar>(ReadOnlySpan<TChar> text, out long value)
        where TChar : unmanaged, IBinaryInteger<TChar>
    {
        value = 0;

        if (text.Length == 1 && int.CreateTruncating(text[0]) == '0')
        {
            return true;
        }

        var negative = !text.IsEmpty && int.CreateTruncating(text[0]) == '-';
        var digits = negative ? text[1..] : text;

        // 19 digits hold long.MaxValue; anything longer overflows.
        if (digits.IsEmpty || digits.Length > 19 || int.CreateTruncating(digits[0]) is < '1' or > '9')
        {
            return false;
        }

        ulong magnitude = 0;

        foreach (var character in digits)
        {
            var digit = (uint)(int.CreateTruncating(character) - '0');

            if (digit > 9)
            {
                return false;
            }

            magnitude = (magnitude * 10) + digit;
        }

        var limit = negative ? (ulong)long.MaxValue + 1 : (ulong)long.MaxValue;

        if (magnitude > limit)
        {
            return false;
        }

        value = unchecked(negative ? (long)(0 - magnitude) : (long)magnitude);
        return true;
    }

    internal bool EqualsAsciiIgnoreCase(string value)
    {
        if (_kind == Kind.Prefixed)
        {
            return _string is not null ? _prefix!.GetString(_string, _bytes).Equals(value, StringComparison.OrdinalIgnoreCase)
                : PrefixedBytesEqualAsciiIgnoreCase(value);
        }

        if (_kind is Kind.String or Kind.PreEncoded)
        {
            return string.Equals(_string, value, StringComparison.OrdinalIgnoreCase);
        }

        if (_kind != Kind.Bytes || _bytes.Length != value.Length)
        {
            return false;
        }

        return BytesEqualAsciiIgnoreCase(_bytes.Span, value);
    }

    private static bool BytesEqualAsciiIgnoreCase(ReadOnlySpan<byte> bytes, string value)
    {
        for (var i = 0; i < bytes.Length; i++)
        {
            var actual = bytes[i];
            var expected = value[i];

            if (actual is >= (byte)'a' and <= (byte)'z')
            {
                actual -= (byte)('a' - 'A');
            }

            if (expected is >= 'a' and <= 'z')
            {
                expected -= (char)('a' - 'A');
            }

            if (actual != expected)
            {
                return false;
            }
        }

        return true;
    }

    private bool PrefixedBytesEqualAsciiIgnoreCase(string value)
    {
        var length = GetWireLength();

        if (length != value.Length)
        {
            return false;
        }

        byte[]? rented = null;
        // stackalloc-audit[6bda640fea5bd9a2]: init: WriteWirePayload writes GetWireLength() bytes, the length used to size the buffer;
        // read: only payload[..length] is read; failure: a writer throw exits through finally before any read,
        // and the rented array is cleared on return.
        Span<byte> payload = length <= StackallocThreshold ? stackalloc byte[length]
            : (rented = ArrayPool<byte>.Shared.Rent(length));

        try
        {
            WriteWirePayload(payload);
            return BytesEqualAsciiIgnoreCase(payload[..length], value);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }
    }

    internal bool IsEmpty => _kind switch
    {
        Kind.Null => true,
        Kind.String or Kind.PreEncoded => _string!.Length == 0,
        Kind.Bytes => _bytes.IsEmpty,
        _ => false,
    };

    /// <summary>Returns a value whose binary storage cannot be changed by the original caller.</summary>
    internal RespireValue Snapshot()
    {
        if (_kind == Kind.Bytes)
        {
            return new RespireValue(_bytes.ToArray());
        }

        if (_kind == Kind.Prefixed && _string is null)
        {
            return Prefixed(_prefix!, null, _bytes.ToArray());
        }

        return this;
    }

    /// <summary>
    /// Compares the exact bulk-string payload written to Redis, so equivalent text, binary, and
    /// scalar representations compare equal.
    /// </summary>
    public bool Equals(RespireValue other)
    {
        if (_kind == Kind.Prefixed || other._kind == Kind.Prefixed)
        {
            return EqualsPayload(other);
        }

        if (_kind == Kind.Null || other._kind == Kind.Null)
        {
            return _kind == other._kind;
        }

        if (_kind == Kind.Bytes)
        {
            return other.EqualsBytes(_bytes.Span);
        }

        if (other._kind == Kind.Bytes)
        {
            return EqualsBytes(other._bytes.Span);
        }

        if (_kind is Kind.String or Kind.PreEncoded)
        {
            return other._kind is Kind.String or Kind.PreEncoded
                ? StringsHaveSamePayload(_string!, other._string!)
                : other.EqualsUtf8(_string!);
        }

        if (other._kind is Kind.String or Kind.PreEncoded)
        {
            return EqualsUtf8(other._string!);
        }

        // stackalloc-audit[7574b591e5128db8]: init: WriteWirePayload writes leftLength bytes; only scalar kinds reach here, and their
        // payloads fit in 32 bytes; read: only left[..leftLength]; failure: no throw path precedes the bounded read.
        Span<byte> left = stackalloc byte[32];
        // stackalloc-audit[7574b591e5128db8]: init: other.WriteWirePayload writes rightLength scalar payload bytes;
        // read: only right[..rightLength]; failure: no throw path precedes the bounded read.
        Span<byte> right = stackalloc byte[32];
        var leftLength = WriteWirePayload(left);
        var rightLength = other.WriteWirePayload(right);
        return left[..leftLength].SequenceEqual(right[..rightLength]);
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is RespireValue other && Equals(other);

    private bool EqualsPayload(RespireValue other)
    {
        if (_kind == Kind.Null || other._kind == Kind.Null)
        {
            return false;
        }

        var length = GetWireLength();

        if (length != other.GetWireLength())
        {
            return false;
        }

        byte[]? rented = null;
        var total = checked(length * 2);
        // stackalloc-audit[79019bee8e0bffbc]: init: the two WriteWirePayload calls fill payload[..length] and payload[length..total],
        // each value having the same GetWireLength(); read: SequenceEqual compares those two written halves;
        // failure: a writer throw exits through finally before any read.
        Span<byte> payload = total <= StackallocThreshold ? stackalloc byte[total]
            : (rented = ArrayPool<byte>.Shared.Rent(total));

        try
        {
            WriteWirePayload(payload[..length]);
            other.WriteWirePayload(payload[length..]);
            return payload[..length].SequenceEqual(payload.Slice(length, length));
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }
    }

    private bool TryGetPrefixedInt64(out long value)
    {
        var length = GetWireLength();
        byte[]? rented = null;
        // stackalloc-audit[7d70de9a062253ba]: init: WriteWirePayload writes GetWireLength() bytes, the length used to size the buffer;
        // read: only payload[..length] is read; failure: a writer throw exits through finally before any read,
        // and the rented array is cleared on return.
        Span<byte> payload = length <= StackallocThreshold ? stackalloc byte[length]
            : (rented = ArrayPool<byte>.Shared.Rent(length));

        try
        {
            WriteWirePayload(payload);
            return TryParseRedisInt64((ReadOnlySpan<byte>)payload[..length], out value);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        if (_kind == Kind.Null)
        {
            return 0;
        }

        if (_kind == Kind.Bytes)
        {
            return HashPayload(_bytes.Span);
        }

        if (_kind == Kind.String)
        {
            return HashText(_string!);
        }

        var length = GetWireLength();
        byte[]? rented = null;
        // stackalloc-audit[69da6655a98c2c23]: init: WriteWirePayload writes GetWireLength() bytes, the length used to size the buffer;
        // read: only payload[..length] is read; failure: a writer throw exits through finally before any read,
        // and the rented array is cleared on return.
        var payload = length <= StackallocThreshold
            ? stackalloc byte[length]
            : (rented = ArrayPool<byte>.Shared.Rent(length));

        try
        {
            WriteWirePayload(payload);
            return HashPayload(payload[..length]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }
    }

    private bool EqualsBytes(ReadOnlySpan<byte> bytes)
    {
        if (_kind == Kind.Bytes)
        {
            return _bytes.Span.SequenceEqual(bytes);
        }

        if (_kind is Kind.String or Kind.PreEncoded)
        {
            return Utf8Equals(_string!, bytes);
        }

        // stackalloc-audit[b5eca6ae9e0b3f49]: init: WriteWirePayload writes the scalar payload and returns its length;
        // read: only payload[..length]; failure: only scalar kinds reach here, and their payloads fit in 32 bytes.
        Span<byte> payload = stackalloc byte[32];
        var length = WriteWirePayload(payload);
        return payload[..length].SequenceEqual(bytes);
    }

    private bool EqualsUtf8(string value)
    {
        // stackalloc-audit[0b59ab3082ab7907]: init: WriteWirePayload writes the scalar payload and returns its length;
        // read: Utf8Equals reads only payload[..length]; failure: callers pass only scalar kinds, whose payloads fit in 32 bytes.
        Span<byte> payload = stackalloc byte[32];
        var length = WriteWirePayload(payload);
        return Utf8Equals(value, payload[..length]);
    }

    private static bool Utf8Equals(string value, ReadOnlySpan<byte> bytes)
    {
        var byteCount = Encoding.UTF8.GetByteCount(value);

        if (byteCount != bytes.Length)
        {
            return false;
        }

        byte[]? rented = null;
        // stackalloc-audit[2c376d7fc6d956a9]: init: Encoding.UTF8.GetBytes encodes all byteCount bytes;
        // read: only encoded[..byteCount]; failure: an encoder throw exits through finally before any read.
        var encoded = byteCount <= StackallocThreshold
            ? stackalloc byte[byteCount]
            : (rented = ArrayPool<byte>.Shared.Rent(byteCount));

        try
        {
            Encoding.UTF8.GetBytes(value, encoded);
            return encoded[..byteCount].SequenceEqual(bytes);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }
    }

    private static bool StringsHaveSamePayload(string left, string right)
    {
        if (string.Equals(left, right, StringComparison.Ordinal))
        {
            return true;
        }

        if (!ContainsUnpairedSurrogate(left) && !ContainsUnpairedSurrogate(right))
        {
            return false;
        }

        var byteCount = Encoding.UTF8.GetByteCount(left);
        byte[]? rented = null;
        // stackalloc-audit[2d3a2aae615bca6b]: init: Encoding.UTF8.GetBytes encodes all byteCount bytes;
        // read: only encoded[..byteCount]; failure: an encoder throw exits through finally before any read.
        var encoded = byteCount <= StackallocThreshold
            ? stackalloc byte[byteCount]
            : (rented = ArrayPool<byte>.Shared.Rent(byteCount));

        try
        {
            Encoding.UTF8.GetBytes(left, encoded);
            return Utf8Equals(right, encoded[..byteCount]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }
    }

    private static bool ContainsUnpairedSurrogate(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    i++;
                    continue;
                }

                return true;
            }

            if (char.IsLowSurrogate(value[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static int HashPayload(ReadOnlySpan<byte> payload)
    {
        var hash = new HashCode();
        hash.AddBytes(payload);
        return hash.ToHashCode();
    }

    // HashCode.AddBytes adds each whole 4-byte group as one little-endian-read int and then adds the 0-3 trailing bytes
    // one at a time, so feeding the UTF-8 payload in pieces whose lengths are multiples of 4 (all but the last) produces
    // the same hash as HashPayload over the whole payload. Server invalidation pushes arrive as bytes and must find
    // entries stored from string keys, so HashText must keep that exact parity.
    private static int HashText(string text)
    {
        // The scalar narrowing wins on short keys, where buffer setup dominated. From ScalarTextHashLimit chars,
        // Ascii.FromUtf16's vectorized narrowing is faster.
        if (BitConverter.IsLittleEndian && text.Length < ScalarTextHashLimit)
        {
            return HashShortText(text);
        }

        // A key that fits one chunk is narrowed into it and hashed with a fresh HashCode, as the old buffered hash
        // did. On x64 this is faster than streaming the same key through HashUtf8Remainder's carried HashCode.
        if (text.Length <= TextHashChunkLength)
        {
            // stackalloc-audit[7e755a569b8cbe48]: init: Ascii.FromUtf16 writes `written` bytes, and Utf8.FromUtf16 writes
            // `suffixWritten` bytes after them; read: HashPayload reads only payload[..written] when the whole key was
            // narrowed, or payload[..(written + suffixWritten)] when the whole suffix was encoded; failure: no read
            // follows a throw.
            Span<byte> payload = stackalloc byte[TextHashChunkLength];

            if (Ascii.FromUtf16(text, payload, out var written) == OperationStatus.Done)
            {
                return HashPayload(payload[..written]);
            }

            // A non-ASCII key whose UTF-8 form fits the chunk is encoded after its ASCII prefix and hashed in one
            // pass. replaceInvalidSequences matches Encoding.UTF8, which writes U+FFFD for an unpaired surrogate.
            if (Utf8.FromUtf16(text.AsSpan(written), payload[written..], out _, out var suffixWritten,
                    replaceInvalidSequences: true, isFinalBlock: true) == OperationStatus.Done)
            {
                return HashPayload(payload[..(written + suffixWritten)]);
            }
        }

        // Longer keys, and keys of up to one chunk whose UTF-8 form does not fit it. Such a key narrows its ASCII
        // prefix again here; this is rare, and restarting keeps the parity argument to one path.
        var hash = new HashCode();
        HashUtf8Remainder(ref hash, text);
        return hash.ToHashCode();
    }

    // Little-endian only: narrows each group of four chars in registers.
    private static int HashShortText(string text)
    {
        var hash = new HashCode();
        var index = 0;

        ref var first = ref Unsafe.As<char, byte>(ref MemoryMarshal.GetReference(text.AsSpan()));
        var wholeGroups = text.Length & ~3;

        // Four ASCII chars are eight bytes whose odd bytes are zero. Narrowing them gives the same int that
        // AddBytes reads from their four UTF-8 bytes, without encoding into a buffer.
        for (; index < wholeGroups; index += 4)
        {
            var chars = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref first, index * sizeof(char)));

            if ((chars & 0xFF80_FF80_FF80_FF80UL) != 0)
            {
                // index now starts the first group with a non-ASCII char; the UTF-8 path hashes from there.
                break;
            }

            hash.Add((int)((uint)chars & 0x0000_00FFU
                | (uint)(chars >> 8) & 0x0000_FF00U
                | (uint)(chars >> 16) & 0x00FF_0000U
                | (uint)(chars >> 24) & 0xFF00_0000U));
        }

        if (index == text.Length)
        {
            return hash.ToHashCode();
        }

        var tail = text.AsSpan(index);

        if (tail.Length < 4 && Ascii.IsValid(tail))
        {
            foreach (var character in tail)
            {
                hash.Add((int)character);
            }

            return hash.ToHashCode();
        }

        HashUtf8Remainder(ref hash, text.AsSpan(index));
        return hash.ToHashCode();
    }

    private static void HashUtf8Remainder(ref HashCode hash, ReadOnlySpan<char> remaining)
    {
        // stackalloc-audit[e460ab5feaa889c9]: init: Ascii.FromUtf16 and then Utf8.FromUtf16 write `written` bytes after
        // the `carry` bytes copied to the front; read: AddBytes reads only chunk[..filled] (the written prefix); failure:
        // no read follows a throw. The TextHashChunkLength (64) bytes leave room for at least one 4-byte scalar after a
        // 3-byte carry, so every pass makes progress.
        Span<byte> chunk = stackalloc byte[TextHashChunkLength];
        var carry = 0;

        // Ascii.FromUtf16 narrows an ASCII run with less per-call overhead than Utf8.FromUtf16, so it handles the run up
        // to the first non-ASCII char, which is the whole key in the common case.
        while (true)
        {
            var status = Ascii.FromUtf16(remaining, chunk[carry..], out var written);
            remaining = remaining[written..];
            var filled = carry + written;

            if (status == OperationStatus.Done)
            {
                hash.AddBytes(chunk[..filled]);
                return;
            }

            carry = AddWholeGroups(ref hash, chunk, filled);

            if (status == OperationStatus.InvalidData)
            {
                break;
            }
        }

        while (true)
        {
            // replaceInvalidSequences matches Encoding.UTF8, which writes U+FFFD for an unpaired surrogate.
            // A surrogate pair is one scalar, so a full destination never splits it.
            var status = Utf8.FromUtf16(remaining, chunk[carry..], out var read, out var written,
                replaceInvalidSequences: true, isFinalBlock: true);
            remaining = remaining[read..];
            var filled = carry + written;

            if (status == OperationStatus.Done)
            {
                hash.AddBytes(chunk[..filled]);
                return;
            }

            carry = AddWholeGroups(ref hash, chunk, filled);
        }
    }

    // Only whole 4-byte groups may be added before the end of the payload: adds them, moves the 0-3 trailing bytes to the
    // front of the chunk, and returns how many were moved.
    private static int AddWholeGroups(ref HashCode hash, Span<byte> chunk, int filled)
    {
        var whole = filled & ~3;
        hash.AddBytes(chunk[..whole]);
        var carry = filled - whole;
        chunk.Slice(whole, carry).CopyTo(chunk);
        return carry;
    }

    internal int GetWireLength()
    {
        if (_kind == Kind.Prefixed)
        {
            return _prefix!.GetWireLength(_string, _bytes);
        }

        if (_kind is Kind.String or Kind.PreEncoded)
        {
            return Encoding.UTF8.GetByteCount(_string!);
        }

        if (_kind == Kind.Bytes)
        {
            return _bytes.Length;
        }

        // stackalloc-audit[22cd0c69bf737b42]: init: WriteWirePayload writes the scalar payload; the bytes are never read here;
        // read: none, only the returned length is used; failure: only scalar kinds reach here, and their payloads fit in 32 bytes.
        Span<byte> buffer = stackalloc byte[32];
        return WriteWirePayload(buffer);
    }

    private const int MaxUnscannedTextLength = Commands.CommandWriteSizeHint.DirectSerializationThreshold / 3;

    /// <summary>A full bulk-frame upper bound, or -1 for a value kind without one.</summary>
    internal int GetWriteSizeHint()
    {
        if (_kind == Kind.PreEncoded)
        {
            return _bytes.Length;
        }

        // Three UTF-8 bytes per UTF-16 char bound text without scanning it. Past a third of the scratch
        // retention limit that bound would send text that may fit scratch to gate-held direct serialization,
        // so count the bytes exactly instead. The count is cheap next to that copy or a growth fallback.
        if (_string is { Length: > MaxUnscannedTextLength })
        {
            return Commands.CommandWriteSizeHint.Bulk(GetWireLength());
        }

        var payloadLength = _kind switch
        {
            Kind.String => checked(_string!.Length * 3),
            Kind.Prefixed => checked(_prefix!.Bytes.Length + (_string is null ? _bytes.Length : _string.Length * 3)),
            Kind.Bytes => _bytes.Length,
            Kind.Integer or Kind.UnsignedInteger => 20,
            Kind.Single => 16,
            Kind.Double => 32,
            Kind.Boolean => 1,
            _ => -1,
        };
        return payloadLength < 0 ? -1 : Commands.CommandWriteSizeHint.Bulk(payloadLength);
    }

    /// <summary>
    /// Like <see cref="GetWriteSizeHint"/>, but counts text exactly instead of bounding it at three bytes
    /// per char. Callers use it only when the cheap bound of a whole frame is too loose.
    /// </summary>
    internal int GetCountedWriteSizeHint()
        => _kind is Kind.String or Kind.Prefixed && _string is not null
            ? Commands.CommandWriteSizeHint.Bulk(GetWireLength())
            : GetWriteSizeHint();

    internal RespireKey AsKey()
    {
        if (_kind == Kind.Prefixed)
        {
            return new RespireKey(_prefix!, _string, _bytes);
        }

        if (_kind is Kind.String or Kind.PreEncoded)
        {
            return new RespireKey(_string!);
        }

        if (_kind == Kind.Bytes)
        {
            return new RespireKey(_bytes);
        }

        var bytes = new byte[GetWireLength()];
        WriteWirePayload(bytes);
        return new RespireKey(bytes);
    }

    internal int WriteWirePayload(Span<byte> destination)
    {
        switch (_kind)
        {
            case Kind.Prefixed:
                return _prefix!.WritePayload(_string, _bytes, destination);
            case Kind.String:
            case Kind.PreEncoded:
                return Encoding.UTF8.GetBytes(_string!, destination);
            case Kind.Bytes:
                _bytes.Span.CopyTo(destination);
                return _bytes.Length;
            case Kind.Integer:
                Utf8Formatter.TryFormat(_number, destination, out var integerWritten);
                return integerWritten;
            case Kind.UnsignedInteger:
                Utf8Formatter.TryFormat(unchecked((ulong)_number), destination, out var unsignedWritten);
                return unsignedWritten;
            case Kind.Single:
                Utf8Formatter.TryFormat(BitConverter.Int32BitsToSingle((int)_number), destination, out var singleWritten);
                return singleWritten;
            case Kind.Double:
                Utf8Formatter.TryFormat(BitConverter.Int64BitsToDouble(_number), destination, out var doubleWritten);
                return doubleWritten;
            case Kind.Boolean:
                destination[0] = _number != 0 ? (byte)'1' : (byte)'0';
                return 1;
            default:
                return 0;
        }
    }

    /// <inheritdoc/>
    public override string ToString() => _kind switch
    {
        Kind.Prefixed => _prefix!.GetString(_string, _bytes),
        Kind.String or Kind.PreEncoded => _string!,
        Kind.Bytes => Internal.Utf8String.GetString(_bytes),
        Kind.Integer => _number.ToString(CultureInfo.InvariantCulture),
        Kind.UnsignedInteger => unchecked((ulong)_number).ToString(CultureInfo.InvariantCulture),
        Kind.Single => BitConverter.Int32BitsToSingle((int)_number).ToString(CultureInfo.InvariantCulture),
        Kind.Double => BitConverter.Int64BitsToDouble(_number).ToString(CultureInfo.InvariantCulture),
        Kind.Boolean => _number != 0 ? "1" : "0",
        _ => string.Empty,
    };
}
