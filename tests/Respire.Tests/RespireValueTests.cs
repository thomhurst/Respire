using System.Globalization;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public class RespireValueTests
{
    [Test]
    public async Task AsciiCaseInsensitiveComparisonFoldsOnlyLetters()
    {
        foreach (var value in new[] { new RespireValue("load"), new RespireValue("load"u8.ToArray()) })
        {
            await Assert.That(value.EqualsAsciiIgnoreCase("LOAD")).IsTrue();
            await Assert.That(value.EqualsAsciiIgnoreCase("LoaD")).IsTrue();
            await Assert.That(value.EqualsAsciiIgnoreCase("LOAE")).IsFalse();
            await Assert.That(value.EqualsAsciiIgnoreCase("LOA")).IsFalse();
        }

        // '@' and '`' differ only in the case bit, but they are not letters.
        await Assert.That(new RespireValue("`"u8.ToArray()).EqualsAsciiIgnoreCase("@")).IsFalse();
        await Assert.That(new RespireValue("@"u8.ToArray()).EqualsAsciiIgnoreCase("`")).IsFalse();
        await Assert.That(new RespireValue("LOAD"u8.ToArray()).EqualsAsciiIgnoreCase("load")).IsTrue();
        RespireValue number = 42;
        await Assert.That(number.EqualsAsciiIgnoreCase("42")).IsFalse();
    }

    [Test]
    public async Task GuidAndTimeSpanConvertWithInvariantFormats()
    {
        var id = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
        RespireValue fromGuid = id;
        RespireValue fromDuration = TimeSpan.FromSeconds(-90.5);

        await Assert.That(fromGuid.ToString()).IsEqualTo("0f8fad5b-d9cb-469f-a165-70867728950e");
        await Assert.That(fromDuration.ToString()).IsEqualTo("-00:01:30.5000000");
    }

    [Test]
    [Arguments(0)]
    [Arguments(255)]
    [Arguments(256)]
    [Arguments(257)]
    [Arguments(1024)]
    public async Task HashesAgreeAcrossBinaryTextAndPrefixedStorageAtEncodingBoundaries(int leadingLength)
    {
        string[] suffixes = ["", "é", "😀", "\uD800", "\uDC00", "é\uD800😀"];

        foreach (var suffix in suffixes)
        {
            var text = new string('a', leadingLength) + suffix;
            RespireValue value = text;
            RespireValue bytes = System.Text.Encoding.UTF8.GetBytes(text);
            RespireValue prefixed = RespireValue.Prefixed(new Respire.Internal.KeyPrefix("tenant:"), text, default);
            RespireValue complete = "tenant:" + text;
            await Assert.That(value.GetHashCode()).IsEqualTo(bytes.GetHashCode());
            await Assert.That(prefixed.GetHashCode()).IsEqualTo(complete.GetHashCode());
            await Assert.That(value).IsEqualTo(bytes);
        }
    }

    [Test]
    public async Task StringAndUtf8ByteKeysHashAndCompareEqualAcrossAlignmentsAndChunks()
    {
        // Covers the ASCII fast path, a non-ASCII character at every offset within a 4-byte group, and UTF-8
        // remainders longer than the 64-byte encoding chunk with multi-byte scalars and surrogates on its edges.
        string[] fragments = ["é", "あ", "😀", "\uD800", "\uDC00", "\uD800a", "é\uD800😀"];
        // Distinct neighbouring characters catch packing mistakes that repeated characters would hide.
        List<string> texts = ["", "a", "ab", "abc", "abcd", "abcde", "user:1234:profile", "~!Zz09 \u007f\u0001", new string('k', 300)];

        for (var length = 1; length < 70; length++)
        {
            texts.Add(string.Concat(Enumerable.Range(0, length).Select(i => (char)(' ' + (i * 37 % 95)))));
        }

        for (var leading = 0; leading < 9; leading++)
        {
            foreach (var fragment in fragments)
            {
                texts.Add("qwertyuio"[..leading] + fragment);
                texts.Add("qwertyuio"[..leading] + fragment + "xyz");
            }
        }

        for (var leading = 0; leading < 4; leading++)
        {
            texts.Add(new string('a', leading) + string.Concat(Enumerable.Repeat("é", 70)));
            texts.Add(new string('a', leading) + string.Concat(Enumerable.Repeat("あ", 50)) + "tail");
            texts.Add(new string('a', leading) + string.Concat(Enumerable.Repeat("😀", 40)));
            texts.Add(new string('a', leading) + string.Concat(Enumerable.Repeat("x\uD800yz😀", 30)));
        }

        // Keys of 16-64 chars with a non-ASCII char: their UTF-8 form fits the 64-byte chunk, fills it exactly, or
        // overflows it, with the first non-ASCII char at offsets around the chunk end.
        texts.Add("cache:read:tenant-é😀:product:0123456789");
        texts.Add(string.Concat(Enumerable.Repeat("あ", 21)) + "a");
        texts.Add(string.Concat(Enumerable.Repeat("あ", 22)));
        texts.Add(string.Concat(Enumerable.Repeat("😀", 16)));
        texts.Add(string.Concat(Enumerable.Repeat("😀", 17)));

        for (var leading = 14; leading < 64; leading++)
        {
            foreach (var fragment in fragments)
            {
                texts.Add(new string('k', leading) + fragment);
            }
        }

        foreach (var text in texts)
        {
            RespireValue value = text;
            RespireValue bytes = System.Text.Encoding.UTF8.GetBytes(text);

            await Assert.That(value.GetHashCode()).IsEqualTo(bytes.GetHashCode());
            await Assert.That(value).IsEqualTo(bytes);
        }
    }

    [Test]
    public async Task NullStringAndByteArray_ConvertToNullValue()
    {
        string? nullString = null;
        byte[]? nullBytes = null;

        RespireValue stringValue = nullString;
        RespireValue bytesValue = nullBytes;

        await Assert.That(stringValue.IsNull).IsTrue();
        await Assert.That(bytesValue.IsNull).IsTrue();
    }

    [Test]
    public async Task EqualityUsesRedisWireRepresentationAcrossKinds()
    {
        RespireValue integer = 5;
        RespireValue text = "5";
        RespireValue bytes = "5"u8.ToArray();
        RespireValue floatingPoint = 5d;

        await Assert.That(integer == text).IsTrue();
        await Assert.That(text == bytes).IsTrue();
        await Assert.That(bytes == floatingPoint).IsTrue();
        await Assert.That(integer.GetHashCode()).IsEqualTo(bytes.GetHashCode());
        await Assert.That(integer != (RespireValue)6).IsTrue();
        await Assert.That(integer.Equals((object)text)).IsTrue();
        await Assert.That(integer.Equals((object)"5")).IsFalse();
    }

    [Test]
    public async Task NullOnlyEqualsNull()
    {
        await Assert.That(default(RespireValue) == RespireValue.Null).IsTrue();
        await Assert.That(RespireValue.Null != (RespireValue)"").IsTrue();
    }

    [Test]
    public async Task InvalidUtf8DoesNotEqualReplacementCharacter()
    {
        RespireValue invalidBytes = new byte[] { 0xFF };
        RespireValue replacementText = "�";

        await Assert.That(invalidBytes == replacementText).IsFalse();
    }

    [Test]
    public async Task UnpairedSurrogateStringsUseTheirEncodedWirePayload()
    {
        RespireValue first = "\uD800";
        RespireValue second = "\uD801";
        RespireValue replacementBytes = "�"u8.ToArray();

        await Assert.That(first == second).IsTrue();
        await Assert.That(first == replacementBytes).IsTrue();
        await Assert.That(second == replacementBytes).IsTrue();
        await Assert.That(first.GetHashCode()).IsEqualTo(second.GetHashCode());
    }

    [Test]
    public async Task LongTextAndBytesAreEqualAndShareHashCode()
    {
        var text = new string('x', 1024) + "£";
        RespireValue stringValue = text;
        RespireValue bytesValue = System.Text.Encoding.UTF8.GetBytes(text);

        await Assert.That(stringValue == bytesValue).IsTrue();
        await Assert.That(stringValue.GetHashCode()).IsEqualTo(bytesValue.GetHashCode());
    }

    [Test]
    public async Task CommonFrameworkTypesHaveDocumentedInvariantEncodings()
    {
        var guid = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");
        var instant = new DateTimeOffset(2026, 8, 10, 12, 34, 56, 789, TimeSpan.FromHours(2));
        var duration = TimeSpan.FromDays(1) + TimeSpan.FromMilliseconds(234);

        RespireValue guidValue = guid;
        RespireValue instantValue = instant;
        RespireValue durationValue = duration;
        RespireValue characterValue = '£';

        await Assert.That(guidValue.ToString()).IsEqualTo(guid.ToString("D"));
        await Assert.That(instantValue.ToString()).IsEqualTo(instant.ToString("O", CultureInfo.InvariantCulture));
        await Assert.That(durationValue.ToString()).IsEqualTo(duration.ToString("c", CultureInfo.InvariantCulture));
        await Assert.That(characterValue.ToString()).IsEqualTo("£");
    }

    [Test]
    public async Task MemorySegmentsAndKeysConvertWithoutLosingTheirSlice()
    {
        var source = "xvaluey"u8.ToArray();
        RespireValue memory = source.AsMemory(1, 5);
        RespireValue segment = new ArraySegment<byte>(source, 1, 5);
        RespireKey key = "value";
        RespireValue keyValue = key;

        await Assert.That(memory == (RespireValue)"value").IsTrue();
        await Assert.That(segment == memory).IsTrue();
        await Assert.That(keyValue == memory).IsTrue();
    }

    [Test]
    public async Task LargeBinaryValuesCompareWithoutChangingTheirContents()
    {
        var left = Enumerable.Repeat((byte)0xA5, 1024 * 1024).ToArray();
        var right = left.ToArray();
        RespireValue leftValue = left;
        RespireValue rightValue = right;

        await Assert.That(leftValue == rightValue).IsTrue();
        await Assert.That(leftValue.GetHashCode()).IsEqualTo(rightValue.GetHashCode());
        await Assert.That(left.All(value => value == 0xA5)).IsTrue();
        await Assert.That(right.All(value => value == 0xA5)).IsTrue();
    }

    [Test]
    [Arguments("0", true, 0L)]
    [Arguments("5", true, 5L)]
    [Arguments("-5", true, -5L)]
    [Arguments("9223372036854775807", true, long.MaxValue)]
    [Arguments("-9223372036854775808", true, long.MinValue)]
    [Arguments("9223372036854775808", false, 0L)]
    [Arguments("-9223372036854775809", false, 0L)]
    [Arguments("99999999999999999999", false, 0L)]
    [Arguments(" 5 ", false, 0L)]
    [Arguments(" 5", false, 0L)]
    [Arguments("5 ", false, 0L)]
    [Arguments("\t5", false, 0L)]
    [Arguments("+5", false, 0L)]
    [Arguments("-0", false, 0L)]
    [Arguments("05", false, 0L)]
    [Arguments("00", false, 0L)]
    [Arguments("1,000", false, 0L)]
    [Arguments("(5)", false, 0L)]
    [Arguments("5.0", false, 0L)]
    [Arguments("-", false, 0L)]
    [Arguments("", false, 0L)]
    [Arguments("٥", false, 0L)]
    public async Task TryGetInt64_AppliesTheSameStrictGrammarToEveryRepresentation(string text, bool expected, long expectedValue)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        RespireValue[] values = [text, bytes, RespireValue.PreEncodedOption(text, bytes)];

        foreach (var candidate in values)
        {
            var parsed = candidate.TryGetInt64(out var value);

            await Assert.That(parsed).IsEqualTo(expected);
            await Assert.That(value).IsEqualTo(expected ? expectedValue : 0L);
        }
    }

    [Test]
    [Arguments("0", true)]
    [Arguments("00", true)]
    [Arguments("+0", true)]
    [Arguments("-0", true)]
    [Arguments("17", false)]
    [Arguments(" 0", false)]
    [Arguments("0 ", false)]
    [Arguments("+", false)]
    [Arguments("", false)]
    [Arguments("٠", false)]
    public async Task IsZeroScanCursor_AppliesTheSameGrammarToEveryRepresentation(string text, bool expected)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        RespireValue[] values = [text, bytes, RespireValue.PreEncodedOption(text, bytes)];

        foreach (var candidate in values)
        {
            await Assert.That(candidate.IsZeroScanCursor()).IsEqualTo(expected);
        }
    }

    [Test]
    [Arguments("0", "0", true)]
    [Arguments("+", "00", true)]
    [Arguments("+", "", false)]
    [Arguments("0", "1", false)]
    [Arguments("tenant:", "0", false)]
    public async Task IsZeroScanCursor_ReadsPrefixedTextAndBytesTheSameWay(string prefix, string text, bool expected)
    {
        var keyPrefix = new Respire.Internal.KeyPrefix(prefix);
        RespireValue fromText = RespireValue.Prefixed(keyPrefix, text, default);
        RespireValue fromBytes = RespireValue.Prefixed(keyPrefix, null, System.Text.Encoding.UTF8.GetBytes(text));

        await Assert.That(fromText.IsZeroScanCursor()).IsEqualTo(expected);
        await Assert.That(fromBytes.IsZeroScanCursor()).IsEqualTo(expected);
    }

    [Test]
    [Arguments("-", "5", true, -5L)]
    [Arguments("1", "23", true, 123L)]
    [Arguments("1", " 5", false, 0L)]
    [Arguments("0", "5", false, 0L)]
    [Arguments("tenant:", "5", false, 0L)]
    public async Task TryGetInt64_ParsesPrefixedTextAndBytesTheSameWay(string prefix, string text, bool expected, long expectedValue)
    {
        var keyPrefix = new Respire.Internal.KeyPrefix(prefix);
        RespireValue fromText = RespireValue.Prefixed(keyPrefix, text, default);
        RespireValue fromBytes = RespireValue.Prefixed(keyPrefix, null, System.Text.Encoding.UTF8.GetBytes(text));

        foreach (var candidate in new[] { fromText, fromBytes })
        {
            var parsed = candidate.TryGetInt64(out var value);

            await Assert.That(parsed).IsEqualTo(expected);
            await Assert.That(value).IsEqualTo(expected ? expectedValue : 0L);
        }
    }
}
