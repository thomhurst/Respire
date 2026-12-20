using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Respire.Protocol;

namespace Respire.Serialization;

internal static class PrimitiveCodec
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static bool TryDeserializeBytes<T>(in RespValue value, out T? result)
    {
        // Avoid accessing the payload for scalar RESP replies.
        if (typeof(T) == typeof(byte[]) || typeof(T) == typeof(ReadOnlyMemory<byte>)
            || typeof(T) == typeof(Memory<byte>) || typeof(T) == typeof(ArraySegment<byte>))
        {
            return TryDeserializeBytes(value.AsSpan(), out result);
        }

        result = default;
        return false;
    }

    internal static bool TryDeserializeBytes<T>(ReadOnlySpan<byte> payload, out T? result)
    {
        // Results may borrow receive/cache storage; every binary read owns its copy.
        if (typeof(T) == typeof(byte[]))
        {
            result = (T)(object)payload.ToArray();
            return true;
        }

        if (typeof(T) == typeof(ReadOnlyMemory<byte>))
        {
            result = (T)(object)new ReadOnlyMemory<byte>(payload.ToArray());
            return true;
        }

        if (typeof(T) == typeof(Memory<byte>))
        {
            result = (T)(object)new Memory<byte>(payload.ToArray());
            return true;
        }

        if (typeof(T) == typeof(ArraySegment<byte>))
        {
            result = (T)(object)new ArraySegment<byte>(payload.ToArray());
            return true;
        }

        result = default;
        return false;
    }

    private enum PrimitiveKind : byte
    {
        None,
        Boolean,
        Character,
        Byte,
        SByte,
        Int16,
        UInt16,
        Int32,
        UInt32,
        Int64,
        UInt64,
        Single,
        Double,
        Decimal,
    }

    internal static bool TrySerialize<T>(T value, out RespireValue result)
    {
        switch (TypeCache<T>.Kind)
        {
            case PrimitiveKind.Boolean:
                result = Read<T, bool>(ref value);
                return true;
            case PrimitiveKind.Character:
                result = Read<T, char>(ref value);
                return true;
            case PrimitiveKind.Byte:
                result = (int)Read<T, byte>(ref value);
                return true;
            case PrimitiveKind.SByte:
                result = (int)Read<T, sbyte>(ref value);
                return true;
            case PrimitiveKind.Int16:
                result = (int)Read<T, short>(ref value);
                return true;
            case PrimitiveKind.UInt16:
                result = (int)Read<T, ushort>(ref value);
                return true;
            case PrimitiveKind.Int32:
                result = Read<T, int>(ref value);
                return true;
            case PrimitiveKind.UInt32:
                result = Read<T, uint>(ref value);
                return true;
            case PrimitiveKind.Int64:
                result = Read<T, long>(ref value);
                return true;
            case PrimitiveKind.UInt64:
                result = Read<T, ulong>(ref value);
                return true;
            case PrimitiveKind.Single:
                var single = Read<T, float>(ref value);
                ThrowIfNonFinite(single);
                result = single;
                return true;
            case PrimitiveKind.Double:
                var @double = Read<T, double>(ref value);
                ThrowIfNonFinite(@double);
                result = @double;
                return true;
            case PrimitiveKind.Decimal:
                result = Read<T, decimal>(ref value).ToString(CultureInfo.InvariantCulture);
                return true;
            default:
                result = default;
                return false;
        }
    }

    internal static bool TryDeserialize<T>(ReadOnlySpan<byte> payload, out T? result)
    {
        var kind = TypeCache<T>.Kind;

        if (kind != PrimitiveKind.None
            && TypeCache<T>.IsNullable
            && CanBeJsonNull(payload)
            && TrimJsonWhitespace(payload).SequenceEqual("null"u8))
        {
            result = default;
            return true;
        }

        switch (kind)
        {
            case PrimitiveKind.Boolean:
                result = Return<T, bool>(ParseBoolean(payload));
                return true;
            case PrimitiveKind.Character:
                result = Return<T, char>(ParseCharacter(payload));
                return true;
            case PrimitiveKind.Byte:
                result = Return<T, byte>(Parse<byte>(payload));
                return true;
            case PrimitiveKind.SByte:
                result = Return<T, sbyte>(Parse<sbyte>(payload));
                return true;
            case PrimitiveKind.Int16:
                result = Return<T, short>(Parse<short>(payload));
                return true;
            case PrimitiveKind.UInt16:
                result = Return<T, ushort>(Parse<ushort>(payload));
                return true;
            case PrimitiveKind.Int32:
                result = Return<T, int>(Parse<int>(payload));
                return true;
            case PrimitiveKind.UInt32:
                result = Return<T, uint>(Parse<uint>(payload));
                return true;
            case PrimitiveKind.Int64:
                result = Return<T, long>(Parse<long>(payload));
                return true;
            case PrimitiveKind.UInt64:
                result = Return<T, ulong>(Parse<ulong>(payload));
                return true;
            case PrimitiveKind.Single:
                result = Return<T, float>(ParseFiniteSingle(payload));
                return true;
            case PrimitiveKind.Double:
                result = Return<T, double>(ParseFiniteDouble(payload));
                return true;
            case PrimitiveKind.Decimal:
                result = Return<T, decimal>(ParseDecimal(payload));
                return true;
            default:
                result = default;
                return false;
        }
    }

    /// <summary>
    /// True when <typeparamref name="T"/> is a <see cref="bool"/>, <see cref="int"/>,
    /// <see cref="long"/> or <see cref="double"/> (or a nullable of one), the types
    /// <see cref="TryDecodeCanonical{T}"/> reads.
    /// </summary>
    internal static bool SupportsCanonicalDecode<T>() => TypeCache<T>.SupportsCanonicalDecode;

    /// <summary>
    /// Reads the plain wire form of a supported primitive without throwing: <c>true</c>,
    /// <c>false</c>, <c>1</c> or <c>0</c> for a <see cref="bool"/>, a canonical in-range integer
    /// for an <see cref="int"/> or <see cref="long"/>, and a canonical finite number for a
    /// <see cref="double"/>. Each accepted input gives the result
    /// <see cref="TryDeserialize{T}(ReadOnlySpan{byte}, out T)"/> gives. Returns false for
    /// anything else, including JSON whitespace, <c>null</c> and malformed text; the caller then
    /// takes the full path, which owns those results and the <see cref="FormatException"/>.
    /// </summary>
    internal static bool TryDecodeCanonical<T>(ReadOnlySpan<byte> payload, out T? result)
    {
        switch (TypeCache<T>.Kind)
        {
            case PrimitiveKind.Boolean:
                if (TryParseBooleanToken(payload, out var flag))
                {
                    result = Return<T, bool>(flag);
                    return true;
                }

                break;
            case PrimitiveKind.Int32:
                if (TryParseCanonicalInteger(payload, out var negative32, out var magnitude32)
                    && TryNarrowInteger<int>(negative32, magnitude32, out var int32))
                {
                    result = Return<T, int>(int32);
                    return true;
                }

                break;
            case PrimitiveKind.Int64:
                if (TryParseCanonicalInteger(payload, out var negative64, out var magnitude64)
                    && TryNarrowInteger<long>(negative64, magnitude64, out var int64))
                {
                    result = Return<T, long>(int64);
                    return true;
                }

                break;
            case PrimitiveKind.Double:
                if (IsCanonicalNumber(payload)
                    && double.TryParse(payload, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                    && double.IsFinite(number))
                {
                    result = Return<T, double>(number);
                    return true;
                }

                break;
        }

        result = default;
        return false;
    }

    internal static bool TryDeserialize<T>(in RespValue value, out T? result)
    {
        switch (value.Type)
        {
            case RespireDataType.Integer:
                return TryDeserializeInteger(value.AsInteger(), out result);
            case RespireDataType.Boolean when TypeCache<T>.Kind == PrimitiveKind.Boolean:
                result = Return<T, bool>(value.AsBoolean());
                return true;
            case RespireDataType.Double:
                return TryDeserializeDouble(value.AsDouble(), out result);
            default:
                return TryDeserialize(value.AsSpan(), out result);
        }
    }

    private static bool TryDeserializeInteger<T>(long value, out T? result)
    {
        var kind = TypeCache<T>.Kind;
        result = kind switch
        {
            PrimitiveKind.Boolean => Return<T, bool>(value != 0),
            PrimitiveKind.Byte => Return<T, byte>(checked((byte)value)),
            PrimitiveKind.SByte => Return<T, sbyte>(checked((sbyte)value)),
            PrimitiveKind.Int16 => Return<T, short>(checked((short)value)),
            PrimitiveKind.UInt16 => Return<T, ushort>(checked((ushort)value)),
            PrimitiveKind.Int32 => Return<T, int>(checked((int)value)),
            PrimitiveKind.UInt32 => Return<T, uint>(checked((uint)value)),
            PrimitiveKind.Int64 => Return<T, long>(value),
            PrimitiveKind.UInt64 => Return<T, ulong>(checked((ulong)value)),
            PrimitiveKind.Single => Return<T, float>(value),
            PrimitiveKind.Double => Return<T, double>(value),
            PrimitiveKind.Decimal => Return<T, decimal>(value),
            _ => default,
        };
        return kind is not (PrimitiveKind.None or PrimitiveKind.Character);
    }

    private static bool TryDeserializeDouble<T>(double value, out T? result)
    {
        switch (TypeCache<T>.Kind)
        {
            case PrimitiveKind.Single:
                var single = (float)value;
                if (!float.IsFinite(single))
                {
                    throw InvalidValue<float>();
                }

                result = Return<T, float>(single);
                return true;
            case PrimitiveKind.Double:
                if (!double.IsFinite(value))
                {
                    throw InvalidValue<double>();
                }

                result = Return<T, double>(value);
                return true;
            case PrimitiveKind.Decimal:
                if (!double.IsFinite(value))
                {
                    throw InvalidValue<decimal>();
                }

                result = Return<T, decimal>(DoubleToDecimal(value));
                return true;
            default:
                result = default;
                return false;
        }
    }

    private static TValue Read<T, TValue>(ref T value)
        where TValue : struct
    {
        if (TypeCache<T>.IsNullable)
        {
            return Unsafe.As<T, TValue?>(ref value).GetValueOrDefault();
        }

        return Unsafe.As<T, TValue>(ref value);
    }

    private static T? Return<T, TValue>(TValue value)
        where TValue : struct
    {
        if (TypeCache<T>.IsNullable)
        {
            TValue? nullable = value;
            return Unsafe.As<TValue?, T>(ref nullable);
        }

        return Unsafe.As<TValue, T>(ref value);
    }

    private static bool ParseBoolean(ReadOnlySpan<byte> payload)
    {
        if (TryParseBooleanToken(payload, out var value)
            || TryParseBooleanToken(TrimJsonWhitespace(payload), out value))
        {
            return value;
        }

        throw InvalidValue<bool>();
    }

    // Only "null", optionally surrounded by JSON whitespace, reads as null; any other first byte rules it out.
    private static bool CanBeJsonNull(ReadOnlySpan<byte> payload)
        => !payload.IsEmpty && (payload[0] == (byte)'n' || IsJsonWhitespace(payload[0]));

    private static char ParseCharacter(ReadOnlySpan<byte> payload)
    {
        // A single ASCII byte is its own UTF-16 character, so it needs no decoder.
        if (payload.Length == 1 && payload[0] < 0x80)
        {
            return (char)payload[0];
        }

        if (payload.Length >= 2 && payload[0] == (byte)'"' && payload[^1] == (byte)'"')
        {
            try
            {
                var reader = new Utf8JsonReader(payload);

                if (!reader.Read() || reader.TokenType != JsonTokenType.String)
                {
                    throw InvalidValue<char>();
                }

                var value = reader.GetString();

                if (value?.Length != 1 || reader.Read())
                {
                    throw InvalidValue<char>();
                }

                return value[0];
            }
            catch (JsonException)
            {
                throw InvalidValue<char>();
            }
        }

        try
        {
            if (StrictUtf8.GetCharCount(payload) != 1)
            {
                throw InvalidValue<char>();
            }

            // stackalloc-audit[504947b81b7f8ab0]: init: GetChars decodes exactly one char, as GetCharCount just verified;
            // read: character[0], that char; failure: a DecoderFallbackException is rethrown as invalid data without reading.
            Span<char> character = stackalloc char[1];
            _ = StrictUtf8.GetChars(payload, character);
            return character[0];
        }
        catch (DecoderFallbackException)
        {
            throw InvalidValue<char>();
        }
    }

    private static bool TryParseBooleanToken(ReadOnlySpan<byte> payload, out bool value)
    {
        if (payload.SequenceEqual("true"u8) || payload.SequenceEqual("1"u8))
        {
            value = true;
            return true;
        }

        if (payload.SequenceEqual("false"u8) || payload.SequenceEqual("0"u8))
        {
            value = false;
            return true;
        }

        value = default;
        return false;
    }

    private static ReadOnlySpan<byte> TrimJsonWhitespace(ReadOnlySpan<byte> payload)
    {
        while (!payload.IsEmpty && IsJsonWhitespace(payload[0]))
        {
            payload = payload[1..];
        }

        while (!payload.IsEmpty && IsJsonWhitespace(payload[^1]))
        {
            payload = payload[..^1];
        }

        return payload;
    }

    private static bool IsJsonWhitespace(byte value)
        => value is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r';

    private static TValue Parse<TValue>(ReadOnlySpan<byte> payload)
        where TValue : IUtf8SpanParsable<TValue>
    {
        // The normal wire form is a plain canonical integer: validate and accumulate it in one
        // pass. Anything else, including an out-of-range value, takes the validating path below,
        // which owns every rejection and edge case.
        if (TryParseCanonicalInteger(payload, out var negative, out var magnitude)
            && TryNarrowInteger<TValue>(negative, magnitude, out var integer))
        {
            return integer;
        }

        payload = ValidateNumber<TValue>(payload);

        if (TValue.TryParse(payload, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        throw InvalidValue<TValue>();
    }

    /// <summary>
    /// Reads an optional <c>-</c> followed by 1 to 19 digits with no leading zero. Nineteen
    /// digits always fit in a <see cref="ulong"/>, so the accumulation cannot overflow.
    /// </summary>
    private static bool TryParseCanonicalInteger(ReadOnlySpan<byte> payload, out bool negative, out ulong magnitude)
    {
        magnitude = 0;
        negative = !payload.IsEmpty && payload[0] == (byte)'-';
        var digits = negative ? payload[1..] : payload;

        if (digits.IsEmpty || digits.Length > 19 || (digits[0] == (byte)'0' && digits.Length > 1))
        {
            return false;
        }

        foreach (var digit in digits)
        {
            var value = (uint)(digit - (byte)'0');

            if (value > 9)
            {
                return false;
            }

            magnitude = (magnitude * 10) + value;
        }

        return true;
    }

    private static bool TryNarrowInteger<TValue>(bool negative, ulong magnitude, out TValue value)
    {
        if (typeof(TValue) == typeof(int))
        {
            return TryNarrowSigned(negative, magnitude, int.MaxValue, out value);
        }

        if (typeof(TValue) == typeof(long))
        {
            return TryNarrowSigned(negative, magnitude, long.MaxValue, out value);
        }

        if (typeof(TValue) == typeof(short))
        {
            return TryNarrowSigned(negative, magnitude, short.MaxValue, out value);
        }

        if (typeof(TValue) == typeof(sbyte))
        {
            return TryNarrowSigned(negative, magnitude, sbyte.MaxValue, out value);
        }

        // Unsigned "-0" is rare; the validating path keeps its existing result.
        if (!negative)
        {
            if (typeof(TValue) == typeof(uint))
            {
                return TryNarrowUnsigned(magnitude, uint.MaxValue, out value);
            }

            if (typeof(TValue) == typeof(ulong))
            {
                return TryNarrowUnsigned(magnitude, ulong.MaxValue, out value);
            }

            if (typeof(TValue) == typeof(ushort))
            {
                return TryNarrowUnsigned(magnitude, ushort.MaxValue, out value);
            }

            if (typeof(TValue) == typeof(byte))
            {
                return TryNarrowUnsigned(magnitude, byte.MaxValue, out value);
            }
        }

        value = default!;
        return false;
    }

    private static bool TryNarrowSigned<TValue>(bool negative, ulong magnitude, long maxValue, out TValue value)
    {
        // Two's complement allows one more negative value than positive.
        var limit = negative ? (ulong)maxValue + 1 : (ulong)maxValue;

        if (magnitude > limit)
        {
            value = default!;
            return false;
        }

        var signed = negative ? unchecked((long)(0 - magnitude)) : (long)magnitude;
        value = ConvertInteger<TValue>(signed);
        return true;
    }

    private static bool TryNarrowUnsigned<TValue>(ulong magnitude, ulong maxValue, out TValue value)
    {
        if (magnitude > maxValue)
        {
            value = default!;
            return false;
        }

        value = ConvertInteger<TValue>(unchecked((long)magnitude));
        return true;
    }

    // The caller has range-checked the value; each branch folds away for its value type, so no boxing occurs.
    private static TValue ConvertInteger<TValue>(long value)
    {
        if (typeof(TValue) == typeof(int))
        {
            return (TValue)(object)(int)value;
        }

        if (typeof(TValue) == typeof(long))
        {
            return (TValue)(object)value;
        }

        if (typeof(TValue) == typeof(short))
        {
            return (TValue)(object)(short)value;
        }

        if (typeof(TValue) == typeof(sbyte))
        {
            return (TValue)(object)(sbyte)value;
        }

        if (typeof(TValue) == typeof(uint))
        {
            return (TValue)(object)(uint)value;
        }

        if (typeof(TValue) == typeof(ulong))
        {
            return (TValue)(object)unchecked((ulong)value);
        }

        if (typeof(TValue) == typeof(ushort))
        {
            return (TValue)(object)(ushort)value;
        }

        return (TValue)(object)(byte)value;
    }

    private static float ParseFiniteSingle(ReadOnlySpan<byte> payload)
    {
        payload = ValidateNumber<float>(payload);

        if (float.TryParse(payload, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && float.IsFinite(value))
        {
            return value;
        }

        throw InvalidValue<float>();
    }

    private static double ParseFiniteDouble(ReadOnlySpan<byte> payload)
    {
        payload = ValidateNumber<double>(payload);

        if (double.TryParse(payload, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && double.IsFinite(value))
        {
            return value;
        }

        throw InvalidValue<double>();
    }

    // .NET 11 converts double to decimal exactly, so 0.1 would become 0.1000000000000000055511151231.
    // Earlier runtimes rounded to 15 significant digits; go through that text to keep one result.
    private static decimal DoubleToDecimal(double value)
    {
        // Rounding to 15 digits could pull a value at or beyond 2^96 back inside the decimal range.
        if (Math.Abs(value) >= 79228162514264337593543950336d)
        {
            throw InvalidValue<decimal>();
        }

        // stackalloc-audit[fac1cdf44afd8c1a]: init: TryFormat writes the first written bytes; read: only
        // text[..written]; failure: a failed format or parse throws invalid data without reading the buffer.
        Span<byte> text = stackalloc byte[32];

        if (value.TryFormat(text, out var written, "G15", CultureInfo.InvariantCulture)
            && decimal.TryParse(text[..written], NumberStyles.Float, CultureInfo.InvariantCulture, out var result))
        {
            return result;
        }

        throw InvalidValue<decimal>();
    }

    private static decimal ParseDecimal(ReadOnlySpan<byte> payload)
    {
        payload = ValidateNumber<decimal>(payload);

        if (decimal.TryParse(payload, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        throw InvalidValue<decimal>();
    }

    private static ReadOnlySpan<byte> ValidateNumber<T>(ReadOnlySpan<byte> payload)
    {
        // The normal wire form needs only JSON's number grammar, not a JSON reader.
        // Keep the existing reader for whitespace and unusual/malformed inputs.
        if (IsCanonicalNumber(payload))
        {
            return payload;
        }

        payload = TrimJsonWhitespace(payload);

        try
        {
            var reader = new Utf8JsonReader(payload);

            if (reader.Read() && reader.TokenType == JsonTokenType.Number && reader.BytesConsumed == payload.Length)
            {
                return payload;
            }
        }
        catch (JsonException)
        {
            // Keep the primitive codec's FormatException contract for malformed payloads.
        }

        throw InvalidValue<T>();
    }

    private static bool IsCanonicalNumber(ReadOnlySpan<byte> payload)
    {
        var index = 0;

        if (payload.IsEmpty)
        {
            return false;
        }

        if (payload[0] == (byte)'-' && ++index == payload.Length)
        {
            return false;
        }

        if (payload[index] == (byte)'0')
        {
            index++;
        }
        else
        {
            if (payload[index] < (byte)'1' || payload[index] > (byte)'9')
            {
                return false;
            }

            do
            {
                index++;
            }
            while (index < payload.Length && IsDigit(payload[index]));
        }

        if (index == payload.Length)
        {
            return true;
        }

        if (payload[index] == (byte)'.')
        {
            var start = ++index;

            while (index < payload.Length && IsDigit(payload[index]))
            {
                index++;
            }

            if (index == start)
            {
                return false;
            }
        }

        if (index < payload.Length && payload[index] is (byte)'e' or (byte)'E')
        {
            index++;

            if (index < payload.Length && payload[index] is (byte)'+' or (byte)'-')
            {
                index++;
            }

            var start = index;

            while (index < payload.Length && IsDigit(payload[index]))
            {
                index++;
            }

            if (index == start)
            {
                return false;
            }
        }

        return index == payload.Length;
    }

    private static bool IsDigit(byte value) => (uint)(value - (byte)'0') <= 9;

    private static FormatException InvalidValue<T>()
        => new($"Redis value is not a valid {typeof(T).Name}.");

    private static void ThrowIfNonFinite(float value)
    {
        if (!float.IsFinite(value))
        {
            throw new ArgumentException("Non-finite floating-point values cannot be stored by generic typed APIs.");
        }
    }

    private static void ThrowIfNonFinite(double value)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentException("Non-finite floating-point values cannot be stored by generic typed APIs.");
        }
    }

    private static class TypeCache<T>
    {
        private static readonly Type Type = typeof(T);
        private static readonly Type? UnderlyingType = Nullable.GetUnderlyingType(Type);

        internal static readonly bool IsNullable = UnderlyingType is not null;
        internal static readonly PrimitiveKind Kind = GetKind(UnderlyingType ?? Type);
        internal static readonly bool SupportsCanonicalDecode = Kind is PrimitiveKind.Boolean
            or PrimitiveKind.Int32 or PrimitiveKind.Int64 or PrimitiveKind.Double;
    }

    private static PrimitiveKind GetKind(Type type)
    {
        if (type == typeof(bool))
        {
            return PrimitiveKind.Boolean;
        }

        if (type == typeof(char))
        {
            return PrimitiveKind.Character;
        }

        if (type == typeof(byte))
        {
            return PrimitiveKind.Byte;
        }

        if (type == typeof(sbyte))
        {
            return PrimitiveKind.SByte;
        }

        if (type == typeof(short))
        {
            return PrimitiveKind.Int16;
        }

        if (type == typeof(ushort))
        {
            return PrimitiveKind.UInt16;
        }

        if (type == typeof(int))
        {
            return PrimitiveKind.Int32;
        }

        if (type == typeof(uint))
        {
            return PrimitiveKind.UInt32;
        }

        if (type == typeof(long))
        {
            return PrimitiveKind.Int64;
        }

        if (type == typeof(ulong))
        {
            return PrimitiveKind.UInt64;
        }

        if (type == typeof(float))
        {
            return PrimitiveKind.Single;
        }

        if (type == typeof(double))
        {
            return PrimitiveKind.Double;
        }

        if (type == typeof(decimal))
        {
            return PrimitiveKind.Decimal;
        }

        return PrimitiveKind.None;
    }
}
