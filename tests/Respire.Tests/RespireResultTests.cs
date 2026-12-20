using System.Buffers;
using System.Text;
using Respire.Protocol;
using Respire.Serialization;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public class RespireResultTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Materialization_ReleasesSourceAndPreservesSerializer(bool asynchronous)
    {
        var serializer = new RecordingSerializer();
        var value = RespParser.CopyToPooled(RespireDataType.BulkString, "payload"u8);
        var lease = new RespireResult(in value, serializer);
        var source = new TaskCompletionSource<RespireResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var materialized = RespireResult.MaterializeAsync(asynchronous
            ? new ValueTask<RespireResult>(source.Task)
            : ValueTask.FromResult(lease));

        if (asynchronous)
        {
            source.SetResult(lease);
        }

        var result = await materialized;

        await Assert.That(lease.IsDisposed).IsTrue();
        await Assert.That(result.As<Payload>()).IsEqualTo(new Payload("payload"));
        await Assert.That(serializer.DeserializeCalls).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Materialization_ReleasesSourceWhenCopyThrows(bool asynchronous)
    {
        using var memory = new FaultingCopyMemory();
        var value = RespValue.Array(
            RespParser.CopyToPooled(RespireDataType.BulkString, "first"u8),
            RespValue.BulkString(memory.Memory));
        var lease = new RespireResult(in value);
        var child = lease[0];
        var source = new TaskCompletionSource<RespireResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        memory.Fail = true;
        var materialized = RespireResult.MaterializeAsync(asynchronous
            ? new ValueTask<RespireResult>(source.Task)
            : ValueTask.FromResult(lease));

        if (asynchronous)
        {
            source.SetResult(lease);
        }

        try
        {
            await materialized;
            throw new InvalidOperationException("Expected copy failure.");
        }
        catch (IOException error)
        {
            await Assert.That(ReferenceEquals(error, memory.Error)).IsTrue();
        }

        await Assert.That(lease.IsDisposed).IsTrue();
        await Assert.That(child.IsDisposed).IsTrue();
        await Assert.That(() => child.AsString()).ThrowsExactly<ObjectDisposedException>();
    }

    [Test]
    public async Task Materialization_PreservesCancellationTokenAndServerError()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        try
        {
            await RespireResult.MaterializeAsync(ValueTask.FromCanceled<RespireResult>(cancellation.Token));
            throw new InvalidOperationException("Expected cancellation.");
        }
        catch (OperationCanceledException error)
        {
            await Assert.That(error.CancellationToken).IsEqualTo(cancellation.Token);
        }

        var serverError = new RespireServerException("ERR test");

        try
        {
            await RespireResult.MaterializeAsync(ValueTask.FromException<RespireResult>(serverError));
            throw new InvalidOperationException("Expected server error.");
        }
        catch (RespireServerException error)
        {
            await Assert.That(ReferenceEquals(error, serverError)).IsTrue();
        }
    }

    [Test]
    public async Task AggregateResult_SupportsForeachAndLinq()
    {
        using var result = new RespireResult(RespValue.Array(
            RespValue.Integer(1), RespValue.Integer(2), RespValue.Integer(3)));

        var values = result.Select(static item => item.AsInteger()).ToArray();

        await Assert.That(values).IsEquivalentTo(new long[] { 1, 2, 3 });
    }

    [Test]
    public async Task As_UsesConfiguredSerializer()
    {
        var serializer = new RecordingSerializer();
        using var result = new RespireResult(RespValue.BulkString("payload"), serializer);

        var value = result.As<Payload>();

        await Assert.That(value).IsEqualTo(new Payload("payload"));
        await Assert.That(serializer.DeserializeCalls).IsEqualTo(1);
    }

    [Test]
    public async Task As_ConvertsNativeRespPrimitives()
    {
        using var integer = new RespireResult(RespValue.Integer(42));
        using var boolean = new RespireResult(RespValue.Boolean(true));
        using var @double = new RespireResult(RespValue.Double(3.5));

        await Assert.That(integer.As<long>()).IsEqualTo(42);
        await Assert.That(integer.As<int?>()).IsEqualTo(42);
        await Assert.That(boolean.As<bool>()).IsTrue();
        await Assert.That(@double.As<double>()).IsEqualTo(3.5);
    }

    [Test]
    public async Task As_RejectsNonFiniteNativeRespDoubles()
    {
        using var nan = new RespireResult(RespValue.Double(double.NaN));
        using var infinity = new RespireResult(RespValue.Double(double.PositiveInfinity));
        using var floatOverflow = new RespireResult(RespValue.Double(1e100));

        await Assert.That(() => nan.As<double>()).ThrowsExactly<FormatException>();
        await Assert.That(() => infinity.As<double>()).ThrowsExactly<FormatException>();
        await Assert.That(() => floatOverflow.As<float>()).ThrowsExactly<FormatException>();
    }

    [Test]
    public async Task RootAndNestedViews_ExposeDisposedLifetime()
    {
        var result = new RespireResult(RespValue.Array(RespValue.BulkString("value")));
        var nested = result[0];

        result.Dispose();

        await Assert.That(result.IsDisposed).IsTrue();
        await Assert.That(nested.IsDisposed).IsTrue();
        await Assert.That(() => result.Count).ThrowsExactly<ObjectDisposedException>();
        await Assert.That(() => nested.AsString()).ThrowsExactly<ObjectDisposedException>();
    }

    [Test]
    public async Task AsDouble_ReturnsRespDoublesUnchanged()
    {
        using var result = new RespireResult(RespValue.Double(3.5));

        await Assert.That(result.AsDouble()).IsEqualTo(3.5);
    }

    [Test]
    [Arguments("1.25e2", 125d)]
    [Arguments("3.14", 3.14)]
    [Arguments("-0.5", -0.5)]
    [Arguments("42", 42d)]
    public async Task AsDouble_ParsesNumericTextWithInvariantCulture(string reply, double expected)
    {
        using var result = new RespireResult(RespValue.BulkString(reply));

        await Assert.That(result.AsDouble()).IsEqualTo(expected);
    }

    [Test]
    [Arguments("inf", double.PositiveInfinity)]
    [Arguments("+inf", double.PositiveInfinity)]
    [Arguments("-inf", double.NegativeInfinity)]
    public async Task AsDouble_ParsesRedisInfinityText(string reply, double expected)
    {
        using var result = new RespireResult(RespValue.BulkString(reply));

        await Assert.That(result.AsDouble()).IsEqualTo(expected);
    }

    [Test]
    [Arguments("2.5", 2.5)]
    [Arguments("inf", double.PositiveInfinity)]
    [Arguments("+inf", double.PositiveInfinity)]
    [Arguments("-inf", double.NegativeInfinity)]
    public async Task AsDouble_ParsesSimpleAndVerbatimText(string reply, double expected)
    {
        using var simple = new RespireResult(RespValue.SimpleString(reply));
        var verbatimValue = RespParser.CopyToPooled(RespireDataType.VerbatimString, Encoding.UTF8.GetBytes("txt:" + reply));
        using var verbatim = new RespireResult(in verbatimValue);

        await Assert.That(simple.AsDouble()).IsEqualTo(expected);
        await Assert.That(verbatim.AsDouble()).IsEqualTo(expected);
    }

    [Test]
    [Arguments("Infinity", double.PositiveInfinity)]
    [Arguments(" 1.5 ", 1.5)]
    [Arguments("NaN", double.NaN)]
    public async Task AsDouble_KeepsInvariantFloatParsingRules(string reply, double expected)
    {
        using var result = new RespireResult(RespValue.BulkString(reply));

        await Assert.That(result.AsDouble()).IsEqualTo(expected);
    }

    [Test]
    [Arguments("INF")]
    [Arguments("inf ")]
    [Arguments("txt")]
    public async Task AsDouble_ThrowsWithTheReplyTextForInvalidText(string reply)
    {
        using var simple = new RespireResult(RespValue.SimpleString(reply));
        var verbatimValue = RespParser.CopyToPooled(RespireDataType.VerbatimString, Encoding.UTF8.GetBytes("txt:" + reply));
        using var verbatim = new RespireResult(in verbatimValue);

        var simpleFailure = await Assert.That(() => simple.AsDouble()).ThrowsExactly<FormatException>();
        var verbatimFailure = await Assert.That(() => verbatim.AsDouble()).ThrowsExactly<FormatException>();

        await Assert.That(simpleFailure!.Message).IsEqualTo($"The SimpleString reply '{reply}' is not a valid double.");
        await Assert.That(verbatimFailure!.Message).IsEqualTo($"The VerbatimString reply '{reply}' is not a valid double.");
    }

    [Test]
    public async Task AsDouble_DescribesNullAndBooleanRepliesByTypeOnly()
    {
        using var nullReply = new RespireResult(RespValue.Null);
        using var flag = new RespireResult(RespValue.Boolean(true));

        var nullFailure = await Assert.That(() => nullReply.AsDouble()).ThrowsExactly<FormatException>();
        var flagFailure = await Assert.That(() => flag.AsDouble()).ThrowsExactly<FormatException>();

        await Assert.That(nullFailure!.Message).IsEqualTo($"A {RespValue.Null.Type} reply cannot be read as a double.");
        await Assert.That(flagFailure!.Message).IsEqualTo("A Boolean reply cannot be read as a double.");
    }

    [Test]
    public async Task AsDouble_ParsesIntegerReplies()
    {
        using var result = new RespireResult(RespValue.Integer(7));

        await Assert.That(result.AsDouble()).IsEqualTo(7d);
    }

    [Test]
    [Arguments("not-a-number")]
    [Arguments("1,5")]
    [Arguments("1.25\0")]
    [Arguments("1.25\0\0")]
    [Arguments("inf-extra")]
    [Arguments("")]
    public async Task AsDouble_ThrowsWhenTheReplyIsNotANumber(string reply)
    {
        using var result = new RespireResult(RespValue.BulkString(reply));

        await Assert.That(() => result.AsDouble()).Throws<FormatException>();
    }

    [Test]
    public async Task AsDouble_ThrowsForNullReplies()
    {
        using var result = new RespireResult(RespValue.Null);

        await Assert.That(() => result.AsDouble()).Throws<FormatException>();
    }

    [Test]
    public async Task AsInteger_ReadsIntegerAndBooleanReplies()
    {
        using var integer = new RespireResult(RespValue.Integer(-7));
        using var trueFlag = new RespireResult(RespValue.Boolean(true));
        using var falseFlag = new RespireResult(RespValue.Boolean(false));

        await Assert.That(integer.AsInteger()).IsEqualTo(-7L);
        await Assert.That(trueFlag.AsInteger()).IsEqualTo(1L);
        await Assert.That(falseFlag.AsInteger()).IsEqualTo(0L);
    }

    [Test]
    [Arguments("42", 42L)]
    [Arguments("-42", -42L)]
    [Arguments("0", 0L)]
    [Arguments("9223372036854775807", long.MaxValue)]
    public async Task AsInteger_ParsesIntegerText(string reply, long expected)
    {
        using var bulk = new RespireResult(RespValue.BulkString(reply));
        using var simple = new RespireResult(RespValue.SimpleString(reply));

        await Assert.That(bulk.AsInteger()).IsEqualTo(expected);
        await Assert.That(simple.AsInteger()).IsEqualTo(expected);
    }

    [Test]
    [Arguments("=10\r\ntxt:-12345\r\n", -12345L)]
    [Arguments("=23\r\ntxt:9223372036854775807\r\n", long.MaxValue)]
    [Arguments("(42\r\n", 42L)]
    [Arguments("(-9223372036854775808\r\n", long.MinValue)]
    public async Task AsInteger_ParsesVerbatimAndBigNumberText(string wire, long expected)
    {
        using var result = new RespireResult(ParseReply(wire));

        await Assert.That(result.AsInteger()).IsEqualTo(expected);
    }

    [Test]
    [Arguments("=23\r\ntxt:9223372036854775808\r\n")]
    [Arguments("=9\r\ntxt:forty\r\n")]
    [Arguments("(9223372036854775808\r\n")]
    [Arguments("(-9223372036854775809\r\n")]
    public async Task AsInteger_ThrowsForOverflowingOrNonIntegerVerbatimAndBigNumberText(string wire)
    {
        using var result = new RespireResult(ParseReply(wire));

        await Assert.That(() => result.AsInteger()).ThrowsExactly<InvalidCastException>();
        await Assert.That(() => result.AsBoolean()).ThrowsExactly<InvalidCastException>();
    }

    [Test]
    [Arguments("=5\r\ntxt:1\r\n", true)]
    [Arguments("=5\r\ntxt:0\r\n", false)]
    [Arguments("(1\r\n", true)]
    [Arguments("(0\r\n", false)]
    public async Task AsBoolean_ReadsVerbatimAndBigNumberIntegerText(string wire, bool expected)
    {
        using var result = new RespireResult(ParseReply(wire));

        await Assert.That(result.AsBoolean()).IsEqualTo(expected);
    }

    [Test]
    public async Task AsInteger_AcceptsALeadingPlusSign()
    {
        using var result = new RespireResult(RespValue.BulkString("+5"));

        await Assert.That(result.AsInteger()).IsEqualTo(5L);
    }

    [Test]
    [Arguments("")]
    [Arguments("4.5")]
    [Arguments("42 ")]
    [Arguments("forty-two")]
    [Arguments("9223372036854775808")]
    public async Task AsInteger_ThrowsForNonIntegerText(string reply)
    {
        using var result = new RespireResult(RespValue.BulkString(reply));

        await Assert.That(() => result.AsInteger()).ThrowsExactly<InvalidCastException>();
    }

    [Test]
    public async Task ConversionFailures_QuoteShortTextInFull()
    {
        using var result = new RespireResult(RespValue.BulkString("forty-two"));

        var integerFailure = await Assert.That(() => result.AsInteger()).ThrowsExactly<InvalidCastException>();

        await Assert.That(integerFailure!.Message).IsEqualTo("The BulkString reply 'forty-two' is not an integer.");
    }

    [Test]
    public async Task ConversionFailures_TruncateLongTextInTheMessage()
    {
        var payload = new string('x', 1024 * 1024);
        using var result = new RespireResult(RespValue.BulkString(payload));

        var integerFailure = await Assert.That(() => result.AsInteger()).ThrowsExactly<InvalidCastException>();
        var booleanFailure = await Assert.That(() => result.AsBoolean()).ThrowsExactly<InvalidCastException>();
        var doubleFailure = await Assert.That(() => result.AsDouble()).ThrowsExactly<FormatException>();

        string expectedText = $"'{new string('x', 64)}...' (1048576 bytes)";

        await Assert.That(integerFailure!.Message).IsEqualTo($"The BulkString reply {expectedText} is not an integer.");
        await Assert.That(booleanFailure!.Message).IsEqualTo($"The BulkString reply {expectedText} is not a boolean.");
        await Assert.That(doubleFailure!.Message).IsEqualTo($"The BulkString reply {expectedText} is not a valid double.");
    }

    [Test]
    public async Task ConversionFailures_TruncateTextOnACharacterBoundary()
    {
        // 63 ASCII bytes then a 3-byte euro sign: the 64-byte limit falls inside the euro sign.
        var payload = new string('a', 63) + new string('€', 10);
        using var result = new RespireResult(RespValue.BulkString(payload));

        var failure = await Assert.That(() => result.AsInteger()).ThrowsExactly<InvalidCastException>();

        await Assert.That(failure!.Message).IsEqualTo($"The BulkString reply '{new string('a', 63)}...' (93 bytes) is not an integer.");
    }

    [Test]
    public async Task AsDouble_DescribesNonTextRepliesByTypeOnly()
    {
        using var array = new RespireResult(RespValue.Array(RespValue.Integer(1)));

        var failure = await Assert.That(() => array.AsDouble()).ThrowsExactly<FormatException>();

        await Assert.That(failure!.Message).IsEqualTo("A Array reply cannot be read as a double.");
    }

    [Test]
    public async Task AsInteger_ThrowsForNullDoubleAggregateAndErrorReplies()
    {
        using var nullReply = new RespireResult(RespValue.Null);
        using var doubleReply = new RespireResult(RespValue.Double(2.0));
        using var array = new RespireResult(RespValue.Array(RespValue.Integer(1)));
        using var error = new RespireResult(RespValue.Array(RespValue.Error("ERR 1")));

        await Assert.That(() => nullReply.AsInteger()).ThrowsExactly<InvalidCastException>();
        await Assert.That(() => doubleReply.AsInteger()).ThrowsExactly<InvalidCastException>();
        await Assert.That(() => array.AsInteger()).ThrowsExactly<InvalidCastException>();
        await Assert.That(() => error[0].AsInteger()).ThrowsExactly<InvalidCastException>();
    }

    [Test]
    public async Task AsBoolean_ReadsBooleanIntegerAndIntegerTextReplies()
    {
        using var flag = new RespireResult(RespValue.Boolean(true));
        using var integer = new RespireResult(RespValue.Integer(0));
        using var bulkOne = new RespireResult(RespValue.BulkString("1"));
        using var simpleZero = new RespireResult(RespValue.SimpleString("0"));

        await Assert.That(flag.AsBoolean()).IsTrue();
        await Assert.That(integer.AsBoolean()).IsFalse();
        await Assert.That(bulkOne.AsBoolean()).IsTrue();
        await Assert.That(simpleZero.AsBoolean()).IsFalse();
    }

    [Test]
    public async Task AsBoolean_ThrowsForNullTextAndAggregateReplies()
    {
        using var nullReply = new RespireResult(RespValue.Null);
        using var text = new RespireResult(RespValue.BulkString("yes"));
        using var array = new RespireResult(RespValue.Array(RespValue.Integer(1)));

        await Assert.That(() => nullReply.AsBoolean()).ThrowsExactly<InvalidCastException>();
        await Assert.That(() => text.AsBoolean()).ThrowsExactly<InvalidCastException>();
        await Assert.That(() => array.AsBoolean()).ThrowsExactly<InvalidCastException>();
    }

    [Test]
    public async Task AsString_FormatsScalarRepliesAndReturnsEmptyForNull()
    {
        using var bulk = new RespireResult(RespValue.BulkString("value"));
        using var integer = new RespireResult(RespValue.Integer(-3));
        using var flag = new RespireResult(RespValue.Boolean(true));
        using var nullReply = new RespireResult(RespValue.Null);

        await Assert.That(bulk.AsString()).IsEqualTo("value");
        await Assert.That(integer.AsString()).IsEqualTo("-3");
        await Assert.That(flag.AsString()).IsEqualTo("True");
        await Assert.That(nullReply.AsString()).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task AsString_ThrowsForAggregateAndErrorReplies()
    {
        using var array = new RespireResult(RespValue.Array(RespValue.BulkString("a")));
        using var nested = new RespireResult(RespValue.Array(RespValue.Error("ERR nested")));

        await Assert.That(() => array.AsString()).ThrowsExactly<InvalidCastException>();
        await Assert.That(() => nested[0].AsString()).ThrowsExactly<InvalidCastException>();
        await Assert.That(nested[0].ErrorMessage).IsEqualTo("ERR nested");
    }

    private static RespValue ParseReply(string wire)
    {
        var position = 0;
        var status = RespParser.TryParseValue(System.Text.Encoding.UTF8.GetBytes(wire), ref position, out var reply);

        if (status != RespParseStatus.Done)
        {
            throw new InvalidOperationException($"Could not parse the test reply: {status}.");
        }

        return reply;
    }

    private sealed record Payload(string Value);

    private sealed class FaultingCopyMemory : MemoryManager<byte>
    {
        private readonly byte[] _bytes = [1];

        internal bool Fail
        {
            get; set;
        }

        internal IOException Error
        {
            get;
        } = new("Injected payload copy failure.");

        public override Span<byte> GetSpan() => Fail ? throw Error : _bytes;

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }

    private sealed class RecordingSerializer : IRespireSerializer
    {
        public int DeserializeCalls
        {
            get; private set;
        }

        public void Serialize(IBufferWriter<byte> destination, Type type, object? value)
            => Serialize(destination, value);

        public object? Deserialize(Type type, ReadOnlySpan<byte> payload)
            => Deserialize<object>(payload);

        public void Serialize<T>(IBufferWriter<byte> destination, T value)
            => throw new NotSupportedException();

        public T? Deserialize<T>(ReadOnlySpan<byte> payload)
        {
            DeserializeCalls++;
            return (T)(object)new Payload(System.Text.Encoding.UTF8.GetString(payload));
        }
    }
}
