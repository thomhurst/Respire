using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Respire;

/// <summary>A comparison applied by a numeric transaction condition.</summary>
public enum RespireComparison
{
    /// <summary>The stored number equals the operand.</summary>
    Equal,

    /// <summary>The stored number is less than the operand.</summary>
    LessThan,

    /// <summary>The stored number is less than or equal to the operand.</summary>
    LessThanOrEqual,

    /// <summary>The stored number is greater than the operand.</summary>
    GreaterThan,

    /// <summary>The stored number is greater than or equal to the operand.</summary>
    GreaterThanOrEqual,
}

/// <summary>A precondition checked immediately before executing a transaction.</summary>
/// <remarks>
/// Key and value conditions (<see cref="ValueEquals"/>, <see cref="ValueNotEquals"/>, <see cref="KeyExists"/>,
/// <see cref="KeyNotExists"/>) are evaluated by Valkey 9.2+ as EXEC options. Numeric and JSON path conditions
/// (<see cref="NumberIs(RespireKey, RespireComparison, long)"/>, <see cref="JsonPathEquals"/>,
/// <see cref="JsonPathIs(RespireKey, string, RespireComparison, long)"/>) are evaluated by the client after WATCH,
/// so they require a <see cref="RespireWatchedTransaction"/>. Keys and raw wire operands are copied at creation.
/// Operands do not use the configured serializer.
/// </remarks>
public sealed class RespireCondition
{
    private RespireCondition(string token, RespireKey key, RespireValue operand = default)
    {
        Token = token;
        Key = key.Snapshot();
        Operand = operand.Snapshot();
    }

    private RespireCondition(GuardKind guard, RespireKey key, RespireComparison comparison, long integer, double number,
        bool isInteger, string? path = null, JsonElement json = default)
    {
        if (!Enum.IsDefined(comparison))
        {
            throw new ArgumentOutOfRangeException(nameof(comparison), comparison, "Unknown comparison.");
        }

        if (!isInteger && double.IsNaN(number))
        {
            throw new ArgumentOutOfRangeException("value", "A numeric condition operand cannot be NaN.");
        }

        Guard = guard;
        Key = key.Snapshot();
        Comparison = comparison;
        Integer = integer;
        Number = number;
        IsInteger = isInteger;
        Path = path;
        Json = json;
    }

    internal enum GuardKind : byte
    {
        None,
        Number,
        JsonEquals,
        JsonNumber,
    }

    internal string? Token
    {
        get;
    }

    internal GuardKind Guard
    {
        get;
    }

    internal bool IsGuard => Guard != GuardKind.None;

    internal RespireKey Key
    {
        get;
    }

    internal RespireValue Operand
    {
        get;
    }

    internal RespireComparison Comparison
    {
        get;
    }

    internal long Integer
    {
        get;
    }

    internal double Number
    {
        get;
    }

    internal bool IsInteger
    {
        get;
    }

    internal string? Path
    {
        get;
    }

    internal JsonElement Json
    {
        get;
    }

    internal bool HasOperand => Token is "IFEQ" or "IFNE";

    /// <summary>Require an existing string key whose bytes equal the supplied value (IFEQ).</summary>
    public static RespireCondition ValueEquals(RespireKey key, RespireValue value)
    {
        RespireValue.ThrowIfNull(value, nameof(value));
        return new("IFEQ", key, value);
    }

    /// <summary>Require a missing key or a string key whose bytes differ from the supplied value (IFNE).</summary>
    public static RespireCondition ValueNotEquals(RespireKey key, RespireValue value)
    {
        RespireValue.ThrowIfNull(value, nameof(value));
        return new("IFNE", key, value);
    }

    /// <summary>Require an existing key of any type (XX).</summary>
    public static RespireCondition KeyExists(RespireKey key) => new("XX", key);

    /// <summary>Require a missing key (NX).</summary>
    public static RespireCondition KeyNotExists(RespireKey key) => new("NX", key);

    /// <summary>Require an existing string key holding a number that compares to <paramref name="value"/> as specified.</summary>
    /// <remarks>Evaluated with GET after WATCH; requires a watched transaction. A missing key or a value that is not a
    /// number fails the condition. Like Redis, <c>inf</c> and <c>infinity</c>, signed and in any case, count as infinite
    /// numbers. A key holding another type throws the server's WRONGTYPE error.</remarks>
    public static RespireCondition NumberIs(RespireKey key, RespireComparison comparison, long value)
        => new(GuardKind.Number, key, comparison, value, value, isInteger: true);

    /// <inheritdoc cref="NumberIs(RespireKey, RespireComparison, long)"/>
    public static RespireCondition NumberIs(RespireKey key, RespireComparison comparison, double value)
        => new(GuardKind.Number, key, comparison, 0, value, isInteger: false);

    /// <summary>Require a JSON document whose <paramref name="path"/> selects exactly one value equal to <paramref name="json"/>.</summary>
    /// <param name="key">The RedisJSON key.</param>
    /// <param name="path">A JSONPath starting with <c>$</c>.</param>
    /// <param name="json">The expected value as JSON text, for example <c>"\"active\""</c> or <c>{"a":1}</c>.</param>
    /// <remarks>Evaluated with JSON.GET after WATCH; requires a watched transaction and the JSON module.
    /// Values compare structurally: object property order and whitespace are ignored. A missing key, or a path that
    /// selects no value or several values, fails the condition.</remarks>
    public static RespireCondition JsonPathEquals(RespireKey key, string path, string json)
    {
        ValidatePath(path);
        ArgumentNullException.ThrowIfNull(json);
        using var document = JsonDocument.Parse(json, ExpectedDocumentOptions);
        return new(GuardKind.JsonEquals, key, RespireComparison.Equal, 0, 0, isInteger: false, path,
            document.RootElement.Clone());
    }

    /// <summary>Require a JSON document whose <paramref name="path"/> selects exactly one number that compares to
    /// <paramref name="value"/> as specified.</summary>
    /// <param name="key">The RedisJSON key.</param>
    /// <param name="path">A JSONPath starting with <c>$</c>.</param>
    /// <param name="comparison">How the stored number relates to <paramref name="value"/>.</param>
    /// <param name="value">The operand.</param>
    /// <remarks>Evaluated with JSON.GET after WATCH; requires a watched transaction and the JSON module.
    /// A missing key, a path that selects no value or several values, or a value that is not a number fails the condition.</remarks>
    public static RespireCondition JsonPathIs(RespireKey key, string path, RespireComparison comparison, long value)
    {
        ValidatePath(path);
        return new(GuardKind.JsonNumber, key, comparison, value, value, isInteger: true, path);
    }

    /// <inheritdoc cref="JsonPathIs(RespireKey, string, RespireComparison, long)"/>
    public static RespireCondition JsonPathIs(RespireKey key, string path, RespireComparison comparison, double value)
    {
        ValidatePath(path);
        return new(GuardKind.JsonNumber, key, comparison, 0, value, isInteger: false, path);
    }

    private static void ValidatePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (path[0] != '$')
        {
            throw new ArgumentException("JSON path conditions require a JSONPath that starts with '$'.", nameof(path));
        }
    }

    // Bounds the digits and exponent of exactly compared text so a hostile value cannot force a huge power of ten.
    private const int MaxExactNumberLength = 4096;

    // Depth limit for the expected value of JsonPathEquals (the System.Text.Json default).
    private const int MaxExpectedJsonDepth = 64;

    private static readonly JsonDocumentOptions ExpectedDocumentOptions = new() { MaxDepth = MaxExpectedJsonDepth };

    // JSON.GET wraps the selected value in a match array, so the reply needs one more level than the expected value.
    private static readonly JsonDocumentOptions ReplyDocumentOptions = new() { MaxDepth = MaxExpectedJsonDepth + 1 };

    // Evaluates a client-side condition against the reply of GET (Number) or JSON.GET (JSON kinds).
    internal bool Matches(ReadOnlySpan<byte> reply)
    {
        if (Guard == GuardKind.Number)
        {
            // .NET numeric parsers tolerate trailing NULs, including after an exponent.
            if (!reply.IsEmpty && reply[^1] == 0)
            {
                return false;
            }

            if (TryParseInfinity(reply, out var infinity))
            {
                return Satisfies(IsInteger ? Math.Sign(infinity) : infinity.CompareTo(Number));
            }

            if (IsInteger)
            {
                return TryCompareToInteger(reply, Integer, out var order) && Satisfies(order);
            }

            return double.TryParse(reply, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                && !double.IsNaN(number) && Satisfies(number.CompareTo(Number));
        }

        JsonDocument document;

        try
        {
            document = JsonDocument.Parse(reply.ToArray(), ReplyDocumentOptions);
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            // A $-path always replies with an array of every match.
            var matches = document.RootElement;

            if (matches.ValueKind != JsonValueKind.Array || matches.GetArrayLength() != 1)
            {
                return false;
            }

            var value = matches[0];

            if (Guard == GuardKind.JsonEquals)
            {
                return JsonElement.DeepEquals(value, Json);
            }

            if (value.ValueKind != JsonValueKind.Number)
            {
                return false;
            }

            if (IsInteger)
            {
                return TryCompareToInteger(JsonMarshal.GetRawUtf8Value(value), Integer, out var order) && Satisfies(order);
            }

            return value.TryGetDouble(out var stored) && Satisfies(stored.CompareTo(Number));
        }
    }

    // Redis parses a float with strtold, which accepts inf and infinity in any case with an optional sign.
    // Invariant double parsing rejects inf, so the condition recognizes these spellings itself.
    private static bool TryParseInfinity(ReadOnlySpan<byte> text, out double value)
    {
        value = double.PositiveInfinity;

        if (!text.IsEmpty && text[0] is (byte)'-' or (byte)'+')
        {
            if (text[0] == (byte)'-')
            {
                value = double.NegativeInfinity;
            }

            text = text[1..];
        }

        return Ascii.EqualsIgnoreCase(text, "inf"u8) || Ascii.EqualsIgnoreCase(text, "infinity"u8);
    }

    // Compares decimal number text with an integer without rounding either side to double, so text
    // outside the long range or with a fraction or exponent keeps its exact order.
    internal static bool TryCompareToInteger(ReadOnlySpan<byte> text, long value, out int order)
    {
        if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
        {
            order = integer.CompareTo(value);
            return true;
        }

        order = 0;

        if (text.Length > MaxExactNumberLength)
        {
            return false;
        }

        var index = 0;
        var negative = false;

        if (index < text.Length && text[index] is (byte)'-' or (byte)'+')
        {
            negative = text[index] == (byte)'-';
            index++;
        }

        var mantissa = BigInteger.Zero;
        var digits = 0;
        var fractionDigits = 0;

        for (; index < text.Length && char.IsAsciiDigit((char)text[index]); index++, digits++)
        {
            mantissa = mantissa * 10 + (text[index] - '0');
        }

        if (index < text.Length && text[index] == (byte)'.')
        {
            for (index++; index < text.Length && char.IsAsciiDigit((char)text[index]); index++, digits++, fractionDigits++)
            {
                mantissa = mantissa * 10 + (text[index] - '0');
            }
        }

        if (digits == 0)
        {
            return false;
        }

        var exponent = 0;

        if (index < text.Length && text[index] is (byte)'e' or (byte)'E')
        {
            if (!int.TryParse(text[(index + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent)
                || exponent is > MaxExactNumberLength or < -MaxExactNumberLength)
            {
                return false;
            }

            index = text.Length;
        }

        if (index != text.Length)
        {
            return false;
        }

        // The text is exactly mantissa * 10^scale; scale both sides to integers before comparing.
        var scale = exponent - fractionDigits;
        var stored = negative ? -mantissa : mantissa;
        var operand = new BigInteger(value);

        if (scale >= 0)
        {
            stored *= BigInteger.Pow(10, scale);
        }
        else
        {
            operand *= BigInteger.Pow(10, -scale);
        }

        order = stored.CompareTo(operand);
        return true;
    }

    private bool Satisfies(int order) => Comparison switch
    {
        RespireComparison.Equal => order == 0,
        RespireComparison.LessThan => order < 0,
        RespireComparison.LessThanOrEqual => order <= 0,
        RespireComparison.GreaterThan => order > 0,
        _ => order >= 0,
    };
}
