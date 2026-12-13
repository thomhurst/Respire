using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace Respire.Testing;

public sealed partial class RespireFakeServer
{
    private static bool ExceedsDecimalEndpoint(ReadOnlySpan<char> text)
    {
        // Parsing to either endpoint fixes the order of magnitude. Compare significant
        // digits only, ignoring the sign, decimal point and exponent.
        const string Maximum = "79228162514264337593543950335";
        int index = 0;

        foreach (char digit in text)
        {
            if (digit is 'e' or 'E')
            {
                break;
            }

            if (!char.IsAsciiDigit(digit) || (index == 0 && digit == '0'))
            {
                continue;
            }

            char limit = index < Maximum.Length ? Maximum[index] : '0';

            if (digit != limit)
            {
                return digit > limit;
            }

            index++;
        }

        return false;
    }

    private FakeReply ArrayOperation(byte[][] args)
    {
        var start = ArrayIndex(args[2]);
        var end = ArrayIndex(args[3]);
        var operation = Token(args[4]);

        if (operation is not ("SUM" or "MIN" or "MAX" or "AND" or "OR" or "XOR" or "MATCH" or "USED"))
        {
            return FakeReply.Error("ERR unknown operation");
        }

        if (args.Length != (operation == "MATCH" ? 6 : 5))
        {
            return WrongArity("AROP");
        }

        var values = ArrayItems(FindArray(args[1]), start, end);

        if (operation == "USED")
        {
            return FakeReply.Integer(values.LongCount());
        }

        if (operation == "MATCH")
        {
            return FakeReply.Integer(values.LongCount(item => item.Value.AsSpan().SequenceEqual(args[5])));
        }

        bool bitwise = operation is "AND" or "OR" or "XOR";
        decimal? number = null;
        long? bits = null;

        foreach (var item in values)
        {
            var text = Encoding.ASCII.GetString(item.Value);
            // Decimal arithmetic is deliberately bounded. Do not round unsupported
            // numeric inputs and pretend to reproduce Redis long-double arithmetic.
            if (text.Length == 0 || text[^1] == '\0' || char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1]))
            {
                continue;
            }

            var unsigned = text[0] is '+' or '-' ? text.AsSpan(1) : text.AsSpan();

            if (bitwise && (unsigned.Equals("inf", StringComparison.OrdinalIgnoreCase)
                || unsigned.Equals("infinity", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (unsigned.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (!RedisScore.TryParseHexParts(unsigned[2..], out var mantissa, out var exponent))
                {
                    continue;
                }

                if (ArrayHexDecimalText(mantissa, exponent, text[0] == '-') is not { } decimalText)
                {
                    return FakeReply.Error("ERR Respire.Testing does not support this AROP numeric range");
                }

                text = decimalText;
            }

            if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && !double.IsNaN(value))
                {
                    return FakeReply.Error("ERR Respire.Testing does not support this AROP numeric range");
                }

                continue;
            }

            if (Math.Abs(parsed) <= 1e-28m && IsArrayNumberBelowDecimalRange(text))
            {
                return FakeReply.Error("ERR Respire.Testing does not support this AROP numeric range");
            }

            if ((parsed is decimal.MaxValue or decimal.MinValue) && ExceedsDecimalEndpoint(text))
            {
                return FakeReply.Error("ERR Respire.Testing does not support this AROP numeric range");
            }

            if (bitwise)
            {
                if (parsed < long.MinValue || parsed > long.MaxValue)
                {
                    continue;
                }

                var integer = (long)parsed;
                bits = bits is not { } previous ? integer : operation switch
                {
                    "AND" => previous & integer,
                    "OR" => previous | integer,
                    _ => previous ^ integer,
                };
            }
            else
            {
                try
                {
                    number = number is not { } previous ? parsed : operation switch
                    {
                        "SUM" => previous + parsed,
                        "MIN" => Math.Min(previous, parsed),
                        _ => Math.Max(previous, parsed),
                    };
                }
                catch (OverflowException) { return FakeReply.Error("ERR Respire.Testing does not support this AROP numeric range"); }
            }
        }

        if (bitwise)
        {
            return bits is { } result ? FakeReply.Integer(result) : FakeReply.Null;
        }

        return number is { } numeric ? FakeReply.Text(FormatArrayNumber(numeric)) : FakeReply.Null;
    }

    private static string FormatArrayNumber(decimal value)
    {
        // Use Redis's exponent threshold only when 17 significant digits preserve the exact result.
        if (Math.Abs(value) >= 1e17m)
        {
            string compact = value.ToString("g17", CultureInfo.InvariantCulture);

            if (decimal.TryParse(compact, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed == value)
            {
                return compact;
            }
        }

        return value.ToString("g29", CultureInfo.InvariantCulture);
    }

    // TryParse rounds tiny values to zero or ±1e-28. Check the original leading digit's place.
    private static bool IsArrayNumberBelowDecimalRange(ReadOnlySpan<char> text)
    {
        int marker = text.IndexOfAny('e', 'E');
        ReadOnlySpan<char> significand = marker < 0 ? text : text[..marker];
        int first = significand.IndexOfAnyInRange('1', '9');

        if (first < 0)
        {
            return false;
        }

        int exponent = 0;

        if (marker >= 0 && !int.TryParse(text[(marker + 1)..], NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out exponent))
        {
            // A valid exponent beyond Int32 cannot be offset by the digits in a string.
            return text[marker + 1] == '-';
        }

        int point = significand.IndexOf('.');

        if (point < 0)
        {
            point = significand.Length;
        }

        int place = point - first - (first < point ? 1 : 0);
        return (long)exponent + place < -28;
    }

    private static string? ArrayHexDecimalText(BigInteger mantissa, int exponent, bool negative)
    {
        if (mantissa.IsZero)
        {
            return "0";
        }

        // Reject extreme exponents before shifting. Only the boundary bins need exact comparisons.
        if (mantissa.GetBitLength() + exponent is < -93 or > 96)
        {
            return null;
        }

        // Decimal has at most 28 fractional digits. Keep the next digit and a sticky digit
        // for any remaining fraction so decimal.TryParse rounds once, including ties.
        var scale = BigInteger.Pow(10, 29);
        var numerator = (mantissa * scale) << Math.Max(exponent, 0);
        var denominator = BigInteger.One << Math.Max(-exponent, 0);
        var digits = BigInteger.DivRem(numerator, denominator, out var remainder);
        var maximum = (BigInteger)decimal.MaxValue * scale;

        if (digits < 10 || digits > maximum || (digits == maximum && !remainder.IsZero))
        {
            return null;
        }

        digits = digits * 10 + (remainder.IsZero ? 0 : 1);
        return (negative ? -digits : digits).ToString(CultureInfo.InvariantCulture) + "e-30";
    }

    private static string EscapeUnmatchedClosingParentheses(string pattern)
    {
        // Redis treats a ')' outside a group as a literal. Input escapes are already excluded.
        StringBuilder? escaped = null;
        int copied = 0;
        int depth = 0;

        for (int i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '[')
            {
                // The first member after '[' or '[^' can itself be ']'.
                int first = i + 1;

                if (first < pattern.Length && pattern[first] == '^')
                {
                    first++;
                }

                i = pattern.IndexOf(']', Math.Min(first + 1, pattern.Length));

                if (i < 0)
                {
                    break; // Leave malformed classes for Regex to reject.
                }
            }
            else if (pattern[i] == '(')
            {
                depth++;
            }
            else if (pattern[i] == ')')
            {
                if (depth > 0)
                {
                    depth--;
                    continue;
                }

                escaped ??= new StringBuilder(pattern.Length);
                escaped.Append(pattern, copied, i - copied).Append(@"\)");
                copied = i + 1;
            }
        }

        return escaped?.Append(pattern, copied, pattern.Length - copied).ToString() ?? pattern;
    }

    private sealed record ArrayPredicate(string Kind, byte[] Pattern, Regex? Expression);

    private sealed class ArrayGlobLimitException : Exception;
    private const int ArrayGlobWorkLimit = 1_000_000;

    private static string? NormalizeArrayRegex(ref string pattern)
    {
        if (pattern.AsSpan().IndexOfAny("[{*+?") < 0)
        {
            return null;
        }

        var normalized = new StringBuilder(pattern.Length);
        Stack<int> groups = new();
        int atomStart = -1;
        bool repeated = false;
        bool lazy = false;

        for (int i = 0; i < pattern.Length; i++)
        {
            char token = pattern[i];

            if (repeated && !lazy && token == '?')
            {
                normalized.Append(token);
                lazy = true;
                continue;
            }

            bool simple = token is '*' or '+' or '?';

            // Redis repeats an empty operand at the start of a branch.
            if (atomStart < 0 && (simple || token == '{'))
            {
                atomStart = normalized.Length;
                normalized.Append("(?:)");
            }

            // Redis allows another bound after any repetition and any quantifier after a lazy one.
            // .NET needs a group. Open enclosing groups start before atomStart, so their offsets stay valid.
            if (repeated && (token == '{' || (lazy && simple)))
            {
                normalized.Insert(atomStart, "(?:").Append(')');
                repeated = false;
            }

            lazy = false;

            if (simple)
            {
                if (repeated)
                {
                    return "Invalid use of repetition operators";
                }

                normalized.Append(token);
                repeated = true;
                continue;
            }

            if (token != '{')
            {
                repeated = false;
                atomStart = normalized.Length;

                if (token == '[')
                {
                    if (ReadClass(pattern, i, out int close) is string error)
                    {
                        return error;
                    }

                    normalized.Append(pattern, i, close - i + 1);
                    i = close;
                    continue;
                }

                if (token == '(')
                {
                    groups.Push(atomStart);
                    atomStart = -1;
                }
                else if (token == ')' && groups.TryPop(out int opening))
                {
                    atomStart = opening;
                }
                else if (token == '|')
                {
                    atomStart = -1;
                }

                normalized.Append(token);
                continue;
            }

            int start = ++i;
            int lower = ReadBound(pattern, ref i);
            int? upper = null;

            if (i < pattern.Length && pattern[i] == ',')
            {
                i++;

                if (i < pattern.Length && char.IsAsciiDigit(pattern[i]))
                {
                    upper = ReadBound(pattern, ref i);
                }
            }

            // Redis on Alpine accepts trailing commas and spaces after the bounds.
            int end = i;

            while (i < pattern.Length && pattern[i] is ',' or ' ')
            {
                i++;
            }

            if (i == pattern.Length)
            {
                return "Missing '}'";
            }

            if (pattern[i] != '}' || i == start || lower > upper)
            {
                return "Invalid contents of {}";
            }

            if (lower > 255 || upper > 255)
            {
                return "Maximum repetition in {} larger than 255";
            }

            normalized.Append('{');

            if (pattern[start] == ',')
            {
                normalized.Append('0');
            }
            else if (start == end)
            {
                normalized.Append('1');
            }

            normalized.Append(pattern, start, end - start).Append('}');
            repeated = true;
        }

        pattern = normalized.ToString();
        return null;

        static string? ReadClass(string text, int opening, out int close)
        {
            int member = opening + 1;

            if (member < text.Length && text[member] == '^')
            {
                member++;
            }

            // Escapes are excluded. A leading ']' is a literal class member.
            close = text.IndexOf(']', Math.Min(member + 1, text.Length));

            if (close < 0)
            {
                return "Missing ']'";
            }

            while (member + 2 < close)
            {
                if (text[member + 1] != '-')
                {
                    member++;
                    continue;
                }

                // A range consumes both endpoints. Only a final '-' can follow it directly.
                member += 3;

                if (member + 1 < close && text[member] == '-')
                {
                    return "Invalid character range";
                }
            }

            return null;
        }

        static int ReadBound(string text, ref int index)
        {
            int value = 0;

            while (index < text.Length && char.IsAsciiDigit(text[index]))
            {
                // Saturate above the Redis limit so even very long counts cannot overflow.
                value = Math.Min(256, value * 10 + text[index++] - '0');
            }

            return value;
        }
    }

    private FakeReply ArrayGrep(byte[][] args)
    {
        // Validate numeric bounds even when the key does not exist.
        static ulong Bound(byte[] value, ulong last) => Token(value) switch
        {
            "-" => 0,
            "+" => last,
            _ => ArrayIndex(value),
        };

        _ = Bound(args[2], 0);
        _ = Bound(args[3], 0);
        List<(string Kind, byte[] Pattern)> requested = [];
        var all = false;
        var ignoreCase = false;
        var withValues = false;
        var limit = long.MaxValue;

        for (var i = 4; i < args.Length; i++)
        {
            var token = Token(args[i]);

            if (token is "EXACT" or "MATCH" or "GLOB" or "RE")
            {
                if (++i >= args.Length || requested.Count == 250)
                {
                    return Syntax("ARGREP");
                }

                requested.Add((token, args[i]));
            }
            else if (token == "AND")
            {
                all = true;
            }
            else if (token == "OR")
            {
                all = false;
            }
            else if (token == "NOCASE")
            {
                ignoreCase = true;
            }
            else if (token == "WITHVALUES")
            {
                withValues = true;
            }
            else if (token == "LIMIT")
            {
                if (++i >= args.Length)
                {
                    return Syntax("ARGREP");
                }

                limit = Integer(args[i]);

                if (limit <= 0)
                {
                    return FakeReply.Error("ERR LIMIT must be positive");
                }
            }
            else
            {
                return Syntax("ARGREP");
            }
        }

        if (requested.Count == 0)
        {
            return Syntax("ARGREP");
        }

        List<ArrayPredicate> predicates = [];

        foreach (var (kind, pattern) in requested)
        {
            Regex? expression = null;

            if (kind == "RE")
            {
                if (pattern.Length == 0)
                {
                    return FakeReply.Error("ERR regular expression is empty");
                }
                // Redis uses POSIX ERE; the fake supports only the common ASCII subset.
                // Reject dialect-specific syntax instead of silently using .NET semantics.
                var text = Encoding.Latin1.GetString(pattern);

                if (pattern.Length > 2048 || pattern.Any(value => value is 0 or > 127)
                    || text.Contains('\\') || HasUnsupportedArrayRegexSyntax(text))
                {
                    return FakeReply.Error("ERR Respire.Testing supports only ASCII ARGREP RE without escapes or POSIX classes");
                }

                if (HasArrayRegexClassSubtraction(text))
                {
                    return FakeReply.Error("ERR invalid regular expression: Invalid character range");
                }

                try
                {
                    if (NormalizeArrayRegex(ref text) is string error)
                    {
                        return FakeReply.Error("ERR invalid regular expression: " + error);
                    }

                    expression = new Regex(EscapeUnmatchedClosingParentheses(text),
                        RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None),
                        TimeSpan.FromMilliseconds(100));
                }
                catch (ArgumentException) { return FakeReply.Error("ERR invalid regular expression"); }
            }

            predicates.Add(new(kind, pattern, expression));
        }

        var array = FindArray(args[1]);

        if (array is null)
        {
            return FakeReply.Array([]);
        }

        var start = Bound(args[2], array.Length - 1);
        var end = Bound(args[3], array.Length - 1);
        List<FakeReply> result = [];
        var remainingGlobWork = ArrayGlobWorkLimit;

        foreach (var item in ArrayItems(array, start, end))
        {
            if (predicates.Any(predicate => predicate.Kind == "RE") && item.Value.Any(value => value is < 32 or > 126))
            {
                return FakeReply.Error("ERR Respire.Testing ARGREP RE supports only printable ASCII values");
            }

            bool Match(ArrayPredicate predicate) => predicate.Kind switch
            {
                "EXACT" => ArrayEqual(item.Value, predicate.Pattern, ignoreCase),
                "MATCH" => ArrayContains(item.Value, predicate.Pattern, ignoreCase),
                "GLOB" => ArrayGlob(item.Value, predicate.Pattern, ignoreCase, ref remainingGlobWork),
                _ => predicate.Expression!.IsMatch(Encoding.Latin1.GetString(item.Value)),
            };

            bool matched;

            try
            {
                matched = all ? predicates.All(Match) : predicates.Any(Match);
            }
            catch (RegexMatchTimeoutException) { return FakeReply.Error("ERR Respire.Testing ARGREP regex exceeded its time limit"); }
            catch (ArrayGlobLimitException) { return FakeReply.Error("ERR Respire.Testing ARGREP glob exceeded its work limit"); }

            if (!matched)
            {
                continue;
            }

            result.Add(withValues ? FakeReply.Array([ArrayUnsigned(item.Key), FakeReply.Bulk(item.Value)]) : ArrayUnsigned(item.Key));

            if (--limit == 0)
            {
                break;
            }
        }

        return FakeReply.Array(result.ToArray());
    }

    private static bool HasUnsupportedArrayRegexSyntax(string pattern)
    {
        // Escapes are rejected separately. A leading ']' after '[' or '[^' is a class member.
        var firstMember = -1;

        for (var i = 0; i < pattern.Length - 1; i++)
        {
            if (firstMember >= 0)
            {
                // Only a nested '[' introduces a POSIX bracket expression.
                if (pattern[i] == '[' && pattern[i + 1] is ':' or '.' or '=')
                {
                    return true;
                }

                if (pattern[i] == ']' && i > firstMember)
                {
                    firstMember = -1;
                }
            }
            else if (pattern[i] == '[')
            {
                firstMember = pattern[i + 1] == '^' ? i + 2 : i + 1;
            }
            else if (pattern[i] == '(' && pattern[i + 1] == '?')
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasArrayRegexClassSubtraction(string pattern)
    {
        // Escapes have already been rejected. A leading ']' or '-' is a class member.
        bool inClass = false;
        bool canStartRange = false;

        for (int i = 0; i < pattern.Length; i++)
        {
            if (!inClass && pattern[i] == '[')
            {
                inClass = true;
                canStartRange = true;
                i++;

                if (i < pattern.Length && pattern[i] == '^')
                {
                    i++;
                }
            }
            else if (pattern[i] == ']')
            {
                inClass = false;
            }
            else if (inClass)
            {
                if (pattern[i] == '-' && i + 1 < pattern.Length)
                {
                    if (pattern[i + 1] == '[')
                    {
                        return true;
                    }

                    // Consume the endpoint even when it is itself a hyphen, as in [!--[].
                    if (canStartRange && pattern[i + 1] != ']')
                    {
                        i++;
                        canStartRange = false;
                        continue;
                    }
                }

                canStartRange = true;
            }
        }

        return false;
    }

    private static byte ArrayFold(byte value) => value is >= (byte)'A' and <= (byte)'Z' ? (byte)(value + 32) : value;

    // glibc tolower maps signed bytes back to 0..255 except 0xFF, which stays EOF (-1).
    private static int FoldRangeByte(byte value) => value == byte.MaxValue ? -1 : ArrayFold(value);

    private static bool ArrayEqual(ReadOnlySpan<byte> value, ReadOnlySpan<byte> pattern, bool ignoreCase)
    {
        if (value.Length != pattern.Length)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            if ((ignoreCase ? ArrayFold(value[i]) : value[i]) != (ignoreCase ? ArrayFold(pattern[i]) : pattern[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ArrayContains(ReadOnlySpan<byte> value, ReadOnlySpan<byte> pattern, bool ignoreCase)
    {
        for (var i = 0; i <= value.Length - pattern.Length; i++)
        {
            if (ArrayEqual(value.Slice(i, pattern.Length), pattern, ignoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ArrayGlob(ReadOnlySpan<byte> value, ReadOnlySpan<byte> pattern, bool ignoreCase, ref int remainingWork)
    {
        // Retry only the most recent star, without recursive suffix searches. The budget
        // is shared by all values and predicates in this command while the fake holds its lock.
        var valueIndex = 0;
        var patternIndex = 0;
        var starPatternIndex = -1;
        var starValueIndex = 0;

        while (true)
        {
            if (--remainingWork < 0)
            {
                throw new ArrayGlobLimitException();
            }

            if (patternIndex == pattern.Length && valueIndex == value.Length)
            {
                return true;
            }

            if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
                {
                    if (--remainingWork < 0)
                    {
                        throw new ArrayGlobLimitException();
                    }

                    patternIndex++;
                }

                if (patternIndex == pattern.Length)
                {
                    // Redis consumes trailing stars only for an initially nonempty value.
                    return !value.IsEmpty;
                }

                starPatternIndex = patternIndex;
                starValueIndex = valueIndex;
                continue;
            }

            var nextPatternIndex = patternIndex;

            if (valueIndex < value.Length && nextPatternIndex < pattern.Length
                && ArrayGlobToken(value[valueIndex], pattern, ref nextPatternIndex, ignoreCase, ref remainingWork))
            {
                valueIndex++;
                patternIndex = nextPatternIndex;
                continue;
            }

            if (starPatternIndex < 0 || starValueIndex == value.Length)
            {
                return false;
            }

            valueIndex = ++starValueIndex;
            patternIndex = starPatternIndex;
        }
    }

    private static bool ArrayGlobToken(byte value, ReadOnlySpan<byte> pattern, ref int index, bool ignoreCase, ref int remainingWork)
    {
        var token = pattern[index++];
        var remaining = pattern[index..];
        var actual = ignoreCase ? ArrayFold(value) : value;

        if (token == '[')
        {
            var negate = !remaining.IsEmpty && remaining[0] == '^';

            if (negate)
            {
                remaining = remaining[1..];
            }

            var matched = false;

            while (!remaining.IsEmpty && remaining[0] != ']')
            {
                if (--remainingWork < 0)
                {
                    throw new ArrayGlobLimitException();
                }

                var first = remaining[0];
                remaining = remaining[1..];

                if (first == '\\' && !remaining.IsEmpty)
                {
                    // An escaped class character is literal, never the start of a range.
                    matched |= actual == (ignoreCase ? ArrayFold(remaining[0]) : remaining[0]);
                    remaining = remaining[1..];
                    continue;
                }

                if (remaining.Length >= 2 && remaining[0] == '-')
                {
                    // Redis orders signed bytes before case folding, which can leave an empty range.
                    static sbyte Signed(byte b) => unchecked((sbyte)b);

                    var last = remaining[1];
                    var (lower, upper) = Signed(first) <= Signed(last) ? (first, last) : (last, first);
                    int candidate = ignoreCase ? FoldRangeByte(value) : Signed(value);
                    matched |= ignoreCase
                        ? candidate >= FoldRangeByte(lower) && candidate <= FoldRangeByte(upper)
                        : candidate >= Signed(lower) && candidate <= Signed(upper);
                    remaining = remaining[2..];
                }
                else
                {
                    matched |= actual == (ignoreCase ? ArrayFold(first) : first);
                }
            }

            if (!remaining.IsEmpty)
            {
                remaining = remaining[1..];
            }

            index = pattern.Length - remaining.Length;
            return matched != negate;
        }

        if (token == '?')
        {
            return true;
        }

        if (token == '\\' && !remaining.IsEmpty)
        {
            token = remaining[0];
            index++;
        }

        return (ignoreCase ? ArrayFold(token) : token) == actual;
    }
}
