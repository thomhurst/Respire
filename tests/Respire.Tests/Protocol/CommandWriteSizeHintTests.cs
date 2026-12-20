using System.Globalization;
using Respire.Commands;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Protocol;

public class CommandWriteSizeHintTests
{
    private const int Threshold = CommandWriteSizeHint.DirectSerializationThreshold;

    [Test]
    [Arguments(0)]
    [Arguments(9)]
    [Arguments(10)]
    [Arguments(99)]
    [Arguments(100)]
    [Arguments(999)]
    [Arguments(1_000)]
    [Arguments(9_999)]
    [Arguments(10_000)]
    [Arguments(99_999)]
    [Arguments(100_000)]
    public async Task BulkFrameBoundsMatchTheWrittenFrameExactly(int payloadLength)
    {
        var command = new Cmd1(Verbs.Get, new byte[payloadLength]);
        var written = await WriteWithinHint(command);

        await Assert.That(command.GetWriteSizeHint() - written).IsEqualTo(ArrayHeaderSlack);
        await Assert.That(CommandWriteSizeHint.Bulk(payloadLength))
            .IsEqualTo(BulkHeader(payloadLength).Length + payloadLength + 2);
    }

    [Test]
    [Arguments(999_999)]
    [Arguments(1_000_000)]
    [Arguments(9_999_999)]
    [Arguments(10_000_000)]
    [Arguments(99_999_999)]
    [Arguments(100_000_000)]
    [Arguments(999_999_999)]
    [Arguments(1_000_000_000)]
    [Arguments(int.MaxValue)]
    public async Task BulkHeaderWidthTracksEveryDigitBoundary(int payloadLength)
    {
        await Assert.That(CommandWriteSizeHint.BulkHeaderLength(payloadLength)).IsEqualTo(BulkHeader(payloadLength).Length);
    }

    [Test]
    public async Task PlainSetReservesNoOptionBytes()
    {
        RespireValue key = "key";
        RespireValue value = "value";
        var plain = new SetCommand(key, value, RespireExpiry.None, RespireSetWhen.Always, returnOld: false);

        await Assert.That(plain.GetWriteSizeHint()).IsEqualTo(new Cmd2(Verbs.Set, key, value).GetWriteSizeHint());
        await WriteWithinHint(plain);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(4)]
    [Arguments(5)]
    [Arguments(6)]
    public async Task OptionedSetFitsItsBound(int shape)
    {
        RespireValue key = "key";
        RespireValue value = "välue";
        var command = shape switch
        {
            0 => new SetCommand(key, value, RespireExpiry.In(TimeSpan.FromDays(10_000)), RespireSetWhen.Always, false),
            1 => new SetCommand(key, value, RespireExpiry.At(DateTimeOffset.MaxValue), RespireSetWhen.NotExists, true),
            2 => new SetCommand(key, value, RespireExpiry.Keep, RespireSetWhen.Exists, true),
            3 => new SetCommand(key, value, RespireExpiry.None, RespireSetWhen.NotExists, false),
            4 => new SetCommand(key, value, RespireExpiry.None, RespireSetWhen.Exists, false),
            5 => new SetCommand(key, value, RespireExpiry.None, RespireSetWhen.Always, true),
            _ => new SetCommand(key, value, RespireExpiry.Keep, RespireSetWhen.Always, false),
        };
        var plain = new SetCommand(key, value, RespireExpiry.None, RespireSetWhen.Always, returnOld: false);

        await Assert.That(command.GetWriteSizeHint()).IsGreaterThan(plain.GetWriteSizeHint());
        await WriteWithinHint(command);
    }

    [Test]
    [Arguments(1_025, "a")]
    [Arguments(10 * 1024, "a")]
    [Arguments(21_845, "a")]
    [Arguments(21_846, "a")]
    [Arguments(65_536, "a")]
    [Arguments(1_025, "é")]
    [Arguments(10 * 1024, "é")]
    [Arguments(21_846, "é")]
    [Arguments(40_000, "é")]
    [Arguments(1_025, "😀")]
    [Arguments(10 * 1024, "😀")]
    [Arguments(21_846, "😀")]
    [Arguments(1_025, "\uD800")]
    [Arguments(21_846, "\uD800")]
    public async Task MidSizeTextHasABoundThatFits(int repeat, string unit)
    {
        var text = string.Concat(Enumerable.Repeat(unit, repeat));
        RespireValue[] values =
        [
            text,
            RespireValue.Prefixed(new KeyPrefix("tenant:"), text, default),
        ];

        foreach (var value in values)
        {
            await Assert.That(value.GetWriteSizeHint()).IsGreaterThan(0);
            await WriteWithinHint(new SetCommand("key", value, RespireExpiry.None, RespireSetWhen.Always, false));
        }
    }

    [Test]
    public async Task TenKibTextSetReservesWithinScratchRetention()
    {
        var command = new SetCommand("key", new string('a', 10 * 1024), RespireExpiry.None, RespireSetWhen.Always, false);
        var hint = command.GetWriteSizeHint();

        await Assert.That(hint).IsGreaterThan(0);
        await Assert.That(hint).IsLessThanOrEqualTo(Threshold);
        await WriteWithinHint(command);
    }

    [Test]
    [Arguments("a")]
    [Arguments("é")]
    public async Task ThousandKeyMGetStaysWithinScratchRetention(string unit)
    {
        var keys = Enumerable.Range(0, 1_000)
            .Select(index => (RespireValue)(string.Concat(Enumerable.Repeat(unit, 15))
                + index.ToString("D5", CultureInfo.InvariantCulture)))
            .ToArray();
        var command = new CmdN(Verbs.MGet, keys);

        await Assert.That(command.GetWriteSizeHint()).IsLessThanOrEqualTo(Threshold);
        await WriteWithinHint(command);
    }

    [Test]
    public async Task LargeArgumentListsStayUpperBounds()
    {
        // 3,000 four-byte chars exceed scratch retention after exact counting too.
        var keys = Enumerable.Range(0, 3_000)
            .Select(index => (RespireValue)("😀😀😀😀😀😀" + index.ToString(CultureInfo.InvariantCulture)))
            .ToArray();
        var command = new CmdN(Verbs.MGet, keys);

        await Assert.That(command.GetWriteSizeHint()).IsGreaterThan(Threshold);
        await WriteWithinHint(command);
    }

    private static string BulkHeader(int payloadLength)
        => "$" + payloadLength.ToString(CultureInfo.InvariantCulture) + "\r\n";

    // The fixed-arity bound reserves a full integer line for the array header.
    private static readonly int ArrayHeaderSlack = CommandWriteSizeHint.HeaderLength - "*2\r\n".Length;

    private static async Task<int> WriteWithinHint<TCommand>(TCommand command)
        where TCommand : struct, IRespCommand
    {
        var hint = command.GetWriteSizeHint();
        await Assert.That(hint).IsGreaterThan(0);
        var buffer = new WriteBuffer(hint);

        try
        {
            var capacity = buffer.Capacity;
            var count = Write(buffer, command, hint);
            await Assert.That(buffer.Capacity).IsEqualTo(capacity);
            await Assert.That(count).IsLessThanOrEqualTo(hint);
            var position = 0;
            await Assert.That(RespParser.TryParseValue(buffer.WrittenMemory.Span, ref position, out var reply))
                .IsEqualTo(RespParseStatus.Done);
            reply.Dispose();
            await Assert.That(position).IsEqualTo(count);
            return count;
        }
        finally { buffer.Release(); }
    }

    private static int Write<TCommand>(WriteBuffer buffer, TCommand command, int hint)
        where TCommand : struct, IRespCommand
    {
        var writer = new RespWriter(buffer, hint);
        command.Write(ref writer);
        writer.Complete();
        return buffer.Count;
    }
}
