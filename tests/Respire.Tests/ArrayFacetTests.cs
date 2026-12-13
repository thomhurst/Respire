using Respire.Testing;
using Respire.TestSupport;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public class ArrayFacetTests
{
    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task GlobComparesRangeBytesAsSignedValues(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with
        {
            Protocol = (RespireProtocol)protocol
        });
#pragma warning restore RESP010
        var arrays = client.Arrays;
        await arrays.SetAsync("letters", 0, new RespireValue[] { "a", "b", "A", "1", "0", new byte[] { 0x80 }, new byte[] { 0xff } });

        ValueTask<ulong[]> Glob(byte start, byte end, bool ignoreCase = false) =>
            arrays.GrepAsync("letters", RespireArrayBound.First, RespireArrayBound.Last,
            [new RespireArrayPredicate(RespireArrayPredicateKind.Glob, new byte[] { (byte)'[', start, (byte)'-', end, (byte)']' })],
            new RespireArrayGrepOptions { IgnoreCase = ignoreCase });

        await Assert.That(await Glob((byte)'a', 0xff)).IsEquivalentTo(new ulong[] { 0, 2, 3, 4, 6 });
        await Assert.That(await Glob(0xff, (byte)'a')).IsEquivalentTo(new ulong[] { 0, 2, 3, 4, 6 });
        await Assert.That(await Glob(0x80, 0xff)).IsEquivalentTo(new ulong[] { 5, 6 });
        await Assert.That(await Glob((byte)'a', (byte)'z')).IsEquivalentTo(new ulong[] { 0, 1 });

        await Assert.That(await Glob(0x80, (byte)'a', ignoreCase: true)).IsEmpty();
        await Assert.That(await Glob((byte)'a', 0x80, ignoreCase: true)).IsEmpty();
        await Assert.That(await Glob(0x80, 0xfe, ignoreCase: true)).IsEquivalentTo(new ulong[] { 5 });
        await Assert.That(await Glob(0x80, 0xff, ignoreCase: true)).IsEmpty();
        await Assert.That(await Glob(0xff, (byte)'a', ignoreCase: true)).IsEquivalentTo(new ulong[] { 0, 2, 3, 4, 6 });
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task BitwiseAggregatesCheckBoundsBeforeTruncation(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with
        {
            Protocol = (RespireProtocol)protocol
        });
#pragma warning restore RESP010
        var arrays = client.Arrays;
        await arrays.SetAsync("a", 0, new RespireValue[] { "9223372036854775807.9", "1", "-9223372036854775808.9",
            "9223372036854775807", "-9223372036854775808", "3.9", "-3.9" });

        foreach (var operation in new[] { RespireArrayOperation.And, RespireArrayOperation.Or, RespireArrayOperation.Xor })
        {
            await Assert.That((await arrays.AggregateAsync("a", 0, 1, operation)).Integer).IsEqualTo(1L);
            await Assert.That((await arrays.AggregateAsync("a", 1, 2, operation)).Integer).IsEqualTo(1L);
            await Assert.That((await arrays.AggregateAsync("a", 3, 3, operation)).Integer).IsEqualTo(long.MaxValue);
            await Assert.That((await arrays.AggregateAsync("a", 4, 4, operation)).Integer).IsEqualTo(long.MinValue);
            await Assert.That((await arrays.AggregateAsync("a", 5, 5, operation)).Integer).IsEqualTo(3L);
            await Assert.That((await arrays.AggregateAsync("a", 6, 6, operation)).Integer).IsEqualTo(-3L);
        }
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task AggregatesSkipNaNAndRejectUnsupportedFiniteNumbers(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with
        {
            Protocol = (RespireProtocol)protocol
        });
#pragma warning restore RESP010
        var arrays = client.Arrays;
        await arrays.SetAsync("a", 0, new RespireValue[] { "NaN", "7", "1e40" });

        foreach (var operation in new[] { RespireArrayOperation.Sum, RespireArrayOperation.Min, RespireArrayOperation.Max,
            RespireArrayOperation.And, RespireArrayOperation.Or, RespireArrayOperation.Xor })
        {
            var expected = operation is RespireArrayOperation.Sum or RespireArrayOperation.Min or RespireArrayOperation.Max
                ? new RespireArrayAggregateResult("7", null)
                : new RespireArrayAggregateResult(null, 7);
            await Assert.That(await arrays.AggregateAsync("a", 0, 1, operation)).IsEqualTo(expected);
            await Assert.That(await arrays.AggregateAsync("a", 0, 0, operation)).IsEqualTo(default(RespireArrayAggregateResult));
            await Assert.That(async () => await arrays.AggregateAsync("a", 2, 2, operation))
                .Throws<RespireServerException>().WithMessage("ERR Respire.Testing does not support this AROP numeric range");
        }
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task RegexAllowsGroupPrefixOnlyInsideCharacterClasses(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with
        {
            Protocol = (RespireProtocol)protocol
        });
#pragma warning restore RESP010
        await client.Arrays.SetAsync("k", 0, "(", "?", "x", "a");

        (string Pattern, ulong[] Expected)[] cases =
        [
            ("[(?]", [0, 1]),
            ("[?(]", [0, 1]),
            ("[^(?]", [2, 3]),
            ("[](?]", [0, 1]),
            ("[^](?]", [2, 3])
        ];

        foreach (var (pattern, expected) in cases)
        {
            await Assert.That(await client.Arrays.GrepAsync("k", RespireArrayBound.First, RespireArrayBound.Last,
                new RespireArrayPredicate(RespireArrayPredicateKind.Regex, pattern)))
                .IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        }

        foreach (var key in new[] { "k", "missing" })
        {
            foreach (var pattern in new[] { "(?=x)", "[(?](?=x)" })
            {
                await Assert.That(async () => await client.Arrays.GrepAsync(key, RespireArrayBound.First, RespireArrayBound.Last,
                    new RespireArrayPredicate(RespireArrayPredicateKind.Regex, pattern)))
                    .Throws<RespireServerException>();
            }
        }
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task GlobMatchesEmptyValuesOnlyWithEmptyPatterns(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with
        {
            Protocol = (RespireProtocol)protocol
        });
#pragma warning restore RESP010
        await client.Arrays.SetAsync("letters", 0, new RespireValue[] { "", "a", "b", "Z" });

        ValueTask<ulong[]> Glob(string pattern) => client.Arrays.GrepAsync("letters", RespireArrayBound.First, RespireArrayBound.Last,
            new RespireArrayPredicate(RespireArrayPredicateKind.Glob, pattern));

        await Assert.That(await Glob("*")).IsEquivalentTo(new ulong[] { 1, 2, 3 });
        await Assert.That(await Glob("**")).IsEquivalentTo(new ulong[] { 1, 2, 3 });
        await Assert.That(await Glob("")).IsEquivalentTo(new ulong[] { 0 });
        await Assert.That(await Glob("a*")).IsEquivalentTo(new ulong[] { 1 });
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task GlobOrdersRangesBeforeCaseFolding(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with
        {
            Protocol = (RespireProtocol)protocol
        });
#pragma warning restore RESP010
        await client.Arrays.SetAsync("letters", 0, new RespireValue[] { "a", "b", "Z" });

        ValueTask<ulong[]> Glob(string pattern) => client.Arrays.GrepAsync("letters", RespireArrayBound.First, RespireArrayBound.Last,
            [new RespireArrayPredicate(RespireArrayPredicateKind.Glob, pattern)], new RespireArrayGrepOptions { IgnoreCase = true });

        await Assert.That(await Glob("[Z-a]")).IsEmpty();
        await Assert.That(await Glob("[a-Z]")).IsEmpty();
        await Assert.That(await Glob("[A-Z]")).IsEquivalentTo(new ulong[] { 0, 1, 2 });
        await Assert.That(await Glob("[Z-A]")).IsEquivalentTo(new ulong[] { 0, 1, 2 });
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task RegexRejectsClassSubtractionBeforeKeyLookup(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with
        {
            Protocol = (RespireProtocol)protocol
        });
#pragma warning restore RESP010
        await client.Arrays.SetAsync("letters", 0, new RespireValue[] { "a", "b", "Z", "-a" });

        ValueTask<ulong[]> Search(string key, string pattern) => client.Arrays.GrepAsync(key, RespireArrayBound.First, RespireArrayBound.Last,
            new RespireArrayPredicate(RespireArrayPredicateKind.Regex, pattern));

        foreach (string key in new[] { "missing", "letters" })
        {
            await Assert.That(async () => await Search(key, "[a-z-[b]]"))
                .Throws<RespireServerException>().WithMessage("ERR invalid regular expression: Invalid character range");
        }

        await Assert.That(await Search("letters", "[a-z]")).IsEquivalentTo(new ulong[] { 0, 1, 3 });
        await Assert.That(await Search("letters", "-[a-z]")).IsEquivalentTo(new ulong[] { 3 });

        await client.Arrays.SetAsync("symbols", 0, new RespireValue[] { "!", "+", "-", "[", "/" });
        await Assert.That(await Search("symbols", "[!--[]")).IsEquivalentTo(new ulong[] { 0, 1, 2, 3 });
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task AggregateIncludesHexadecimalValues(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with
        {
            Protocol = (RespireProtocol)protocol
        });
#pragma warning restore RESP010
        var arrays = client.Arrays;
        await arrays.SetAsync("a", 0, new RespireValue[] { "0x1p2", "3", "-0X1.8P+1", "0x1p", "0x.8z", "0x7\0" });

        await Assert.That((await arrays.AggregateAsync("a", 0, 0, RespireArrayOperation.Sum)).NumericText).IsEqualTo("4");
        await Assert.That((await arrays.AggregateAsync("a", 0, 1, RespireArrayOperation.Sum)).NumericText).IsEqualTo("7");
        await Assert.That((await arrays.AggregateAsync("a", 0, 1, RespireArrayOperation.Max)).NumericText).IsEqualTo("4");
        await Assert.That((await arrays.AggregateAsync("a", 0, 1, RespireArrayOperation.And)).Integer).IsEqualTo(0L);
        await Assert.That((await arrays.AggregateAsync("a", 0, 5, RespireArrayOperation.Min)).NumericText).IsEqualTo("-3");
        await Assert.That((await arrays.AggregateAsync("a", 0, 5, RespireArrayOperation.Sum)).NumericText).IsEqualTo("4");

        await arrays.SetAsync("b", 0, new RespireValue[] { "+0x20000000000001", "-0x.8", "0xffffffffffffffffffffffff" });
        await Assert.That((await arrays.AggregateAsync("b", 0, 1, RespireArrayOperation.Sum)).NumericText)
            .IsEqualTo("9007199254740992.5");
        await Assert.That((await arrays.AggregateAsync("b", 0, 1, RespireArrayOperation.Xor)).Integer)
            .IsEqualTo(9007199254740993L);
        await Assert.That((await arrays.AggregateAsync("b", 2, 2, RespireArrayOperation.Max)).NumericText)
            .IsEqualTo("79228162514264337593543950335");

        await arrays.SetAsync("c", 0, new RespireValue[] { "0x1p-93", "-0x0p999999999", "0x1p+" });
        await Assert.That((await arrays.AggregateAsync("c", 0, 2, RespireArrayOperation.Sum)).NumericText).IsEqualTo("1e-28");
        await Assert.That((await arrays.AggregateAsync("c", 1, 2, RespireArrayOperation.Or)).Integer).IsEqualTo(0L);

        foreach (var value in new[] { "0x1p96", "-0x1p-94", "0xffffffffffffffffffffffff.1", "0x1p999999999" })
        {
            await arrays.SetAsync("c", 0, new RespireValue[] { value });
            await Assert.That(async () => await arrays.AggregateAsync("c", 0, 0, RespireArrayOperation.Or))
                .Throws<RespireServerException>().WithMessage("ERR Respire.Testing does not support this AROP numeric range");
        }
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task RegexDistinguishesLiteralPunctuationFromPosixClasses(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with
        {
            Protocol = (RespireProtocol)protocol
        });
#pragma warning restore RESP010
        await client.Arrays.SetAsync("k", 0, ".", ":", "=", "x", "a");

        (string Pattern, ulong[] Expected)[] cases =
        [
            ("[.]", [0]),
            ("[:]", [1]),
            ("[=]", [2]),
            ("[.a]", [0, 4]),
            ("[a.]", [0, 4]),
            ("[x][.]", [])
        ];

        foreach (var (pattern, expected) in cases)
        {
            await Assert.That(await client.Arrays.GrepAsync("k", RespireArrayBound.First, RespireArrayBound.Last,
                new RespireArrayPredicate(RespireArrayPredicateKind.Regex, pattern)))
                .IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        }

        foreach (var pattern in new[] { "[[:digit:]]", "[a[.x.]]", "[^[=x=]]", "[][:digit:]]" })
        {
            await Assert.That(async () => await client.Arrays.GrepAsync("missing", RespireArrayBound.First, RespireArrayBound.Last,
                new RespireArrayPredicate(RespireArrayPredicateKind.Regex, pattern)))
                .Throws<RespireServerException>().WithMessage("ERR Respire.Testing supports only ASCII ARGREP RE without escapes or POSIX classes");
        }
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task AggregateSkipsBinaryNumbersButMatchesExactBytes(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with
        {
            Protocol = (RespireProtocol)protocol
        });
#pragma warning restore RESP010
        var arrays = client.Arrays;
        await arrays.SetAsync("a", 0, new RespireValue[] { "7\0", "2", "7\0\0" });

        await Assert.That((await arrays.AggregateAsync("a", 0, 2, RespireArrayOperation.Sum)).NumericText).IsEqualTo("2");
        await Assert.That((await arrays.AggregateAsync("a", 0, 2, RespireArrayOperation.Match, "7\0")).Integer).IsEqualTo(1L);
    }

    [Test]
    [Arguments(2, "1e-40")]
    [Arguments(3, "-1e-999")]
    [Arguments(2, "1e-9999999999")]
    [Arguments(2, "9e-29")]
    [Arguments(2, "-9e-29")]
    [Arguments(3, "9e-29")]
    [Arguments(3, "-9e-29")]
    [Arguments(2, "0.00000000000000000000000000009")]
    [Arguments(3, "-.99999999999999999999999999999E-28")]
    public async Task AggregateRejectsNonzeroUnderflow(int protocol, string underflow)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with
        {
            Protocol = (RespireProtocol)protocol
        });
#pragma warning restore RESP010
        var arrays = client.Arrays;
        await arrays.SetAsync("a", 0, new RespireValue[] { underflow, "-0.00E-40", "1e-28", "-10e-29", "10e-29" });

        await Assert.That((await arrays.AggregateAsync("a", 1, 1, RespireArrayOperation.Sum)).NumericText).IsEqualTo("0");
        await Assert.That((await arrays.AggregateAsync("a", 2, 2, RespireArrayOperation.Sum)).NumericText).IsEqualTo("1e-28");
        await Assert.That((await arrays.AggregateAsync("a", 3, 3, RespireArrayOperation.Sum)).NumericText).IsEqualTo("-1e-28");
        await Assert.That((await arrays.AggregateAsync("a", 4, 4, RespireArrayOperation.Sum)).NumericText).IsEqualTo("1e-28");
        await Assert.That(async () => await arrays.AggregateAsync("a", 0, 0, RespireArrayOperation.Sum))
            .Throws<RespireServerException>().WithMessage("ERR Respire.Testing does not support this AROP numeric range");
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task BitwiseAggregatesSkipInfiniteValues(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // The isolated fake server owns this scenario's connection.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with
        {
            Protocol = (RespireProtocol)protocol
        });
#pragma warning restore RESP010
        var arrays = client.Arrays;
        await arrays.SetAsync("k", 0, "inf", "7", "Infinity", "-inf", "-Infinity", "+inf", "+Infinity", "1e40");

        foreach (var operation in new[] { RespireArrayOperation.And, RespireArrayOperation.Or, RespireArrayOperation.Xor })
        {
            await Assert.That((await arrays.AggregateAsync("k", 0, 6, operation)).Integer).IsEqualTo(7L);
            await Assert.That((await arrays.AggregateAsync("k", 2, 6, operation)).IsNull).IsTrue();
            await Assert.That(async () => await arrays.AggregateAsync("k", 7, 7, operation))
                .Throws<RespireServerException>().WithMessage("ERR Respire.Testing does not support this AROP numeric range");
        }
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task NumericAggregatesFormatPowersOfTen(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // The isolated fake server owns this scenario's connection.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with
        {
            Protocol = (RespireProtocol)protocol
        });
#pragma warning restore RESP010
        var arrays = client.Arrays;
        await arrays.SetAsync("k", 0, "0.00001", "100000000000000000", "0.0001", "1e-28", "-1e-05", "-1e17", "100000000000000001");

        foreach (var operation in new[] { RespireArrayOperation.Sum, RespireArrayOperation.Min, RespireArrayOperation.Max })
        {
            string[] expected = ["1e-05", "1e+17", "0.0001", "1e-28", "-1e-05", "-1e+17", "100000000000000001"];

            for (int i = 0; i < expected.Length; i++)
            {
                await Assert.That((await arrays.AggregateAsync("k", (ulong)i, (ulong)i, operation)).NumericText).IsEqualTo(expected[i]);
            }
        }
    }

    [Test]
    [Arguments(2, false)]
    [Arguments(3, false)]
    [Arguments(2, true)]
    [Arguments(3, true)]
    public async Task NumericCollectionExpressionsPreserveConsecutiveSlots(int protocol, bool transactional)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with { Protocol = (RespireProtocol)protocol });
#pragma warning restore RESP010
        await Assert.That(await client.Arrays.SetAsync("numbers", 0UL, [9, 9, 9])).IsEqualTo(3UL);
        await Assert.That(await client.Arrays.SetAsync("numbers", 0UL, [1, 2])).IsEqualTo(0UL);
        await Assert.That(await client.Arrays.GetStringAsync("numbers", 1)).IsEqualTo("2");
        await Assert.That(await client.Arrays.SetAsync("numbers", 0UL, [3, 4], CancellationToken.None)).IsEqualTo(0UL);
        await Assert.That(await client.Arrays.GetStringAsync("numbers", 1)).IsEqualTo("4");

        using var batch = transactional ? null : client.CreateBatch();
        await using var transaction = transactional ? client.CreateTransaction() : null;
        var queue = (IRespireCommandQueue?)transaction ?? batch!;
        var set = queue.Arrays.Set("numbers", 0UL, [5, 6]);
        var second = queue.Arrays.GetString("numbers", 1UL);
        var third = queue.Arrays.GetString("numbers", 2UL);
        byte[] bytes = [65, 66];
        var binary = queue.Arrays.Set("binary", 0UL, (ReadOnlyMemory<byte>)bytes);
        var binaryRead = queue.Arrays.GetString("binary", 0UL);
        var binaryCount = queue.Arrays.Count("binary");

        if (transaction is not null)
        {
            await transaction.CommitAsync();
        }
        else
        {
            await batch!.ExecuteAsync();
        }

        await Assert.That(set.Result).IsEqualTo(0UL);
        await Assert.That(second.Result).IsEqualTo("6");
        await Assert.That(third.Result).IsEqualTo("9");
        await Assert.That(binary.Result).IsEqualTo(1UL);
        await Assert.That(binaryRead.Result).IsEqualTo("AB");
        await Assert.That(binaryCount.Result).IsEqualTo(1UL);
    }

    [Test]
    [Arguments(2, false)]
    [Arguments(3, false)]
    [Arguments(2, true)]
    [Arguments(3, true)]
    public async Task EscapedGlobClassCharactersStayLiteral(int protocol, bool ignoreCase)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with { Protocol = (RespireProtocol)protocol });
#pragma warning restore RESP010
        await client.Arrays.SetAsync("letters", 0, new RespireValue[] { "a", "-", "z", "b", "A", "Z", "B" });
        var matches = await client.Arrays.GrepAsync("letters", RespireArrayBound.First, RespireArrayBound.Last,
            [new RespireArrayPredicate(RespireArrayPredicateKind.Glob, @"[\a-z]")],
            new RespireArrayGrepOptions { IgnoreCase = ignoreCase });
        await Assert.That(matches).IsEquivalentTo(ignoreCase ? new ulong[] { 0, 1, 2, 4, 5 } : new ulong[] { 0, 1, 2 });
    }

    [Test]
    [Arguments(2, false)]
    [Arguments(3, false)]
    [Arguments(2, true)]
    [Arguments(3, true)]
    public async Task BoundedAggregateArithmeticPreservesRequestedDirection(int protocol, bool descending)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with { Protocol = (RespireProtocol)protocol });
#pragma warning restore RESP010
        var maximum = decimal.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
        RespireValue[] values = descending ? [maximum, maximum, "-" + maximum] : ["-" + maximum, maximum, maximum];
        await client.Arrays.SetAsync("ordered", 0, values);
        var start = descending ? 2UL : 0UL;
        var end = descending ? 0UL : 2UL;
        await Assert.That((await client.Arrays.AggregateAsync("ordered", start, end, RespireArrayOperation.Sum)).NumericText)
            .IsEqualTo(maximum);
        await Assert.That(async () => await client.Arrays.AggregateAsync("ordered", end, start, RespireArrayOperation.Sum))
            .Throws<RespireServerException>().WithMessage("ERR Respire.Testing does not support this AROP numeric range");
        await Assert.That(await client.Arrays.CountAsync("ordered")).IsEqualTo(3UL);
    }

    [Test]
    [Arguments(2, "")]
    [Arguments(3, "")]
    [Arguments(2, "-")]
    [Arguments(3, "-")]
    public async Task AggregateChecksMagnitudeBeforeRoundingToDecimalEndpoint(int protocol, string sign)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with { Protocol = (RespireProtocol)protocol });
#pragma warning restore RESP010
        string endpoint = sign + "79228162514264337593543950335";
        RespireValue[] valid =
        [
            endpoint,
            endpoint + ".00",
            sign + "007.922816251426433759354395033500E+28",
            sign + "79228162514264337593543950334.9"
        ];
        RespireValue[] overflow =
        [
            endpoint + ".1",
            sign + "007.92281625142643375935439503351e28",
            endpoint + "00000000001e-11"
        ];
        await client.Arrays.SetAsync("valid", 0, valid);
        await client.Arrays.SetAsync("overflow", 0, overflow);

        for (ulong i = 0; i < (ulong)valid.Length; i++)
        {
            await Assert.That((await client.Arrays.AggregateAsync("valid", i, i, RespireArrayOperation.Sum)).NumericText)
                .IsEqualTo(endpoint);
        }

        for (ulong i = 0; i < (ulong)overflow.Length; i++)
        {
            await Assert.That(async () => await client.Arrays.AggregateAsync("overflow", i, i, RespireArrayOperation.Sum))
                .Throws<RespireServerException>().WithMessage("ERR Respire.Testing does not support this AROP numeric range");
        }
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task RegexTreatsUnmatchedClosingParenthesesAsLiterals(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with
        {
            Protocol = (RespireProtocol)protocol
        });
#pragma warning restore RESP010
        await client.Arrays.SetAsync("k", 0, new RespireValue[] { "a", "a)", ")", "(a" });

        await Assert.That(await SearchAsync("a)")).IsEquivalentTo(new ulong[] { 1 });
        await Assert.That(await SearchAsync(")")).IsEquivalentTo(new ulong[] { 1, 2 });
        await Assert.That(await SearchAsync("(a))")).IsEquivalentTo(new ulong[] { 1 });
        await Assert.That(await SearchAsync("a)", "missing")).IsEmpty();
        await Assert.That(await SearchAsync("^(a)$")).IsEquivalentTo(new ulong[] { 0 });
        await Assert.That(await SearchAsync("([)])")).IsEquivalentTo(new ulong[] { 1, 2 });
        await Assert.That(await SearchAsync("[]a(])")).IsEquivalentTo(new ulong[] { 1 });
        await Assert.That(async () => await SearchAsync("(a", "missing"))
            .Throws<RespireServerException>().WithMessage("ERR invalid regular expression");

        ValueTask<ulong[]> SearchAsync(string pattern, string key = "k")
        {
            return client.Arrays.GrepAsync(key, RespireArrayBound.First, RespireArrayBound.Last,
                new RespireArrayPredicate(RespireArrayPredicateKind.Regex, pattern));
        }
    }

    [Test]
    [Arguments(2, false)]
    [Arguments(3, false)]
    [Arguments(2, true)]
    [Arguments(3, true)]
    public async Task EmptyRegularExpressionIsRejectedBeforeKeyLookup(int protocol, bool present)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with { Protocol = (RespireProtocol)protocol });
#pragma warning restore RESP010
        await ArrayFacetScenarios.EmptyRegularExpressionIsRejectedBeforeKeyLookup(client, present);
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task RegexRepetitionsRespectRedisBounds(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // The isolated fake server owns this scenario's connection.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with
        {
            Protocol = (RespireProtocol)protocol
        });
#pragma warning restore RESP010
        await client.Arrays.SetAsync("k", 0, "a", "b", new string('a', 255), "{", "ab");

        async Task Check(string pattern, params ulong[] expected)
        {
            await Assert.That(await client.Arrays.GrepAsync("k", RespireArrayBound.First, RespireArrayBound.Last,
                new RespireArrayPredicate(RespireArrayPredicateKind.Regex, pattern)))
                .IsEquivalentTo(expected, CollectionOrdering.Matching);
        }

        await Check("a{,1}", 0, 1, 2, 3, 4);
        await Check("^a{,1}b{,1}$", 0, 1, 4);
        await Check("a{255}", 2);
        await Check("a{2,}", 2);
        await Check("^a{,}$", 0, 2);
        await Check("^a{1,255}$", 0, 2);
        await Check("^a{1,,}$", 0, 2);
        await Check("^a{,1, }$", 0);
        await Check("^a{ }$", 0);
        await Check("[{]", 3);
        await Check("[]{}]", 3);

        await client.Arrays.SetAsync("k", 0, "a", "b", "aa", "", "");
        await Check("*a", 0, 2);
        await Check("+a", 0, 2);
        await Check("?a", 0, 2);
        await Check("{2}a", 0, 2);
        await Check("a|*b", 0, 1, 2);
        await Check("(*a)", 0, 2);
        await Check("[|*]a");
        await Check("a|*{2}b", 0, 1, 2);
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task RegexRangesAndRepeatedBoundsMatchRedis(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // The isolated fake server owns this scenario's connection.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with
        {
            Protocol = (RespireProtocol)protocol
        });
#pragma warning restore RESP010
        await client.Arrays.SetAsync("k", 0, "aa", "x", "b", "a");

        async Task Check(string pattern, params ulong[] expected)
        {
            await Assert.That(await client.Arrays.GrepAsync("k", RespireArrayBound.First, RespireArrayBound.Last,
                new RespireArrayPredicate(RespireArrayPredicateKind.Regex, pattern)))
                .IsEquivalentTo(expected, CollectionOrdering.Matching);
        }

        await Check("[a-b-]", 0, 2, 3);
        await Check("[-a-b]", 0, 2, 3);
        await Check("[a-bx-z]", 0, 1, 2, 3);
        await Check("a+{2}", 0);
        await Check("a?{2}", 0, 1, 2, 3);
        await Check("a{2}{2}");
        await Check("^[a-b]+{2}$", 0);
        await Check("^(a|b){1}{2}$", 0);
        await Check("^a{,1}{2}$", 0, 3);
        await Check("a{2}?", 0);
        await Check("[a]*?", 0, 1, 2, 3);
        await Check("[a]??", 0, 1, 2, 3);
        await Check("a+?*", 0, 1, 2, 3);
        await Check("a+?{2}", 0);

        await client.Arrays.SetAsync("k", 4, "+", ",", "-", "]", "ab");
        await Check("a+?b", 8);
        await Check("[a-z]+?b", 8);
        await Check("[]a-b]", 0, 2, 3, 7, 8);
        await Check("[+--]", 4, 5, 6);
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task InvalidRegexRangesAndRepetitionsFailBeforeKeyLookup(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // The isolated fake server owns this scenario's connection.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with
        {
            Protocol = (RespireProtocol)protocol
        });
#pragma warning restore RESP010
        await client.Arrays.SetAsync("k", 0, "a", "b");

        async Task Reject(string pattern, string reason)
        {
            foreach (string key in new[] { "k", "missing" })
            {
                await Assert.That(async () => await client.Arrays.GrepAsync(key, RespireArrayBound.First, RespireArrayBound.Last,
                    new RespireArrayPredicate(RespireArrayPredicateKind.Regex, pattern)))
                    .Throws<RespireServerException>().WithMessage("ERR invalid regular expression: " + reason);
            }
        }

        foreach (string pattern in new[] { "{256}a", "a{256}", "a{1,256}", "a{,256}", "a{256,}", "a{999999999999}" })
        {
            await Reject(pattern, "Maximum repetition in {} larger than 255");
        }

        await Reject("[a-b-c]", "Invalid character range");
        await Reject("[^a-b-c]", "Invalid character range");
        await Reject("a{2}*", "Invalid use of repetition operators");
        await Reject("[a]**", "Invalid use of repetition operators");
        await Reject("a**", "Invalid use of repetition operators");
        await Reject("a+{256}", "Maximum repetition in {} larger than 255");
        await Reject("a{b}", "Invalid contents of {}");
        await Reject("a{}", "Invalid contents of {}");
        await Reject("a{2,1}", "Invalid contents of {}");
        await Reject("a{1,2,3}", "Invalid contents of {}");
        await Reject("a{", "Missing '}'");
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task GlobSearchHasBoundedWorkAndLeavesConnectionsUsable(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with { Protocol = (RespireProtocol)protocol });
#pragma warning restore RESP010
        await client.Arrays.SetAsync("adversarial", 0, new string('a', 1024));
        await Assert.That(await client.Arrays.GrepAsync("adversarial", RespireArrayBound.First, RespireArrayBound.Last,
            new RespireArrayPredicate(RespireArrayPredicateKind.Glob, "*a*a*a*a*a*a*a*a*b"))).IsEmpty();
        var oversized = new string('?', 1_000_001);
        await client.Arrays.SetAsync("budget", 0, new string('a', oversized.Length));
        await Assert.That(async () => await client.Arrays.GrepAsync("budget", RespireArrayBound.First, RespireArrayBound.Last,
            new RespireArrayPredicate(RespireArrayPredicateKind.Glob, oversized)))
            .Throws<RespireServerException>().WithMessage("ERR Respire.Testing ARGREP glob exceeded its work limit");
        await Assert.That(await client.Arrays.CountAsync("budget")).IsEqualTo(1UL);
        await Assert.That(await client.Arrays.GetStringAsync("adversarial", 0)).IsEqualTo(new string('a', 1024));
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task SerializationPredicatesAndValidation(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with { Protocol = (RespireProtocol)protocol });
#pragma warning restore RESP010
        await ArrayFacetScenarios.SerializationPredicatesAndValidation(client.WithKeyPrefix("validation:"));
    }

    [Test]
    [Arguments(2, false)]
    [Arguments(3, false)]
    [Arguments(2, true)]
    [Arguments(3, true)]
    public async Task EveryCommandHasDeferredExecution(int protocol, bool transactional)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with { Protocol = (RespireProtocol)protocol });
#pragma warning restore RESP010
        await ArrayFacetScenarios.DeferredCommands(client.WithKeyPrefix("deferred:"), transactional);
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task SparseSlotsAndUnsignedIndexesPreservePresence(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with { Protocol = (RespireProtocol)protocol });
#pragma warning restore RESP010
        await ArrayFacetScenarios.SparseSlotsAndUnsignedIndexesPreservePresence(client);
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task ScansPageByIndexInBothDirections(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with { Protocol = (RespireProtocol)protocol });
#pragma warning restore RESP010
        await ArrayFacetScenarios.ScansPageByIndexInBothDirections(client);
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task CursorRingAndLastItemsRespectHolesAndResize(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with { Protocol = (RespireProtocol)protocol });
#pragma warning restore RESP010
        await ArrayFacetScenarios.CursorRingAndLastItemsRespectHolesAndResize(client);
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task SearchAggregateAndInfoKeepReplyShapes(int protocol)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions() with { Protocol = (RespireProtocol)protocol });
#pragma warning restore RESP010
        await ArrayFacetScenarios.SearchAggregateAndInfoKeepReplyShapes(client);
    }

}
