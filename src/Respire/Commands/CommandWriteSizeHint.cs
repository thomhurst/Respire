using Respire.Internal;
using Respire.Protocol;

namespace Respire.Commands;

/// <summary>Cheap checked bounds for the shared manual and generated command shapes.</summary>
internal static class CommandWriteSizeHint
{
    internal const int HeaderLength = RespWriter.MaxIntegerLineLength;

    /// <summary>
    /// The largest serialization scratch buffer a connection retains. A known frame larger than this
    /// is serialized directly into the send buffer instead of through the scratch copy.
    /// </summary>
    internal const int DirectSerializationThreshold = 64 * 1024;
    internal static readonly int ExpiryOptions = CommandOptionFrames.PXAT.Length + Bulk(20)
        + CommandOptionFrames.KEEPTTL.Length;
    internal static readonly int SetOptions = ExpiryOptions + CommandOptionFrames.NX.Length + CommandOptionFrames.GET.Length;

    /// <summary>Bounds SET's trailing options: none for a plain SET, otherwise <see cref="SetOptions"/>.</summary>
    internal static int ForSetOptions(RespireExpiry expiry, RespireSetWhen when, bool returnOld)
        => expiry.IsNone && when == RespireSetWhen.Always && !returnOld ? 0 : SetOptions;

    internal static int For(Verb verb, int first = 0, int second = 0,
        int third = 0, int fourth = 0, int fifth = 0)
        => For(checked(HeaderLength + verb.Bulk.Length), first, second, third, fourth, fifth);

    internal static int For(int prefixLength, int first = 0, int second = 0,
        int third = 0, int fourth = 0, int fifth = 0)
    {
        if (first < 0 || second < 0 || third < 0 || fourth < 0 || fifth < 0)
        {
            return 0;
        }

        return checked(prefixLength + first + second + third + fourth + fifth);
    }

    internal static int For(Verb verb, ReadOnlySpan<RespireValue> arguments)
        => Add(For(verb), arguments);

    internal static int Add(int prefixLength, ReadOnlySpan<RespireValue> arguments)
    {
        if (prefixLength == 0)
        {
            return 0;
        }

        var total = prefixLength;

        foreach (ref readonly var argument in arguments)
        {
            var length = argument.GetWriteSizeHint();

            if (length < 0)
            {
                return 0;
            }

            total = checked(total + length);
        }

        // Text bounds assume three bytes per char. When their sum passes scratch retention, for example a
        // 1,000-key MGET, count the text exactly so a frame that fits scratch is not serialized under the gate.
        return total > DirectSerializationThreshold ? AddCounted(prefixLength, arguments) : total;
    }

    /// <summary>The same bound as the <see cref="RespireValue"/> overload, for arguments kept as text.</summary>
    internal static int Add(int prefixLength, ReadOnlySpan<string> arguments)
    {
        if (prefixLength == 0)
        {
            return 0;
        }

        var total = prefixLength;

        foreach (var text in arguments)
        {
            RespireValue argument = text;
            var length = argument.GetWriteSizeHint();

            if (length < 0)
            {
                return 0;
            }

            total = checked(total + length);
        }

        return total > DirectSerializationThreshold ? AddCounted(prefixLength, arguments) : total;
    }

    private static int AddCounted(int prefixLength, ReadOnlySpan<string> arguments)
    {
        foreach (var text in arguments)
        {
            RespireValue argument = text;
            prefixLength = checked(prefixLength + argument.GetCountedWriteSizeHint());
        }

        return prefixLength;
    }

    private static int AddCounted(int prefixLength, ReadOnlySpan<RespireValue> arguments)
    {
        foreach (ref readonly var argument in arguments)
        {
            prefixLength = checked(prefixLength + argument.GetCountedWriteSizeHint());
        }

        return prefixLength;
    }

    /// <summary>The exact bulk-string frame length: the "$&lt;length&gt;\r\n" header, the payload and its CRLF.</summary>
    internal static int Bulk(int payloadLength) => checked(BulkHeaderLength(payloadLength) + payloadLength + 2);

    /// <summary>The width of the "$&lt;length&gt;\r\n" header for a payload length: 4 to 13 bytes.</summary>
    internal static int BulkHeaderLength(int payloadLength) => 3 + DecimalDigits((uint)payloadLength);

    private static int DecimalDigits(uint value)
        => value < 100_000
            ? value < 100 ? value < 10 ? 1 : 2 : value < 1_000 ? 3 : value < 10_000 ? 4 : 5
            : value < 10_000_000 ? value < 1_000_000 ? 6 : 7
            : value < 100_000_000 ? 8 : value < 1_000_000_000 ? 9 : 10;

    internal static int Combine(int first, int second)
        => first == 0 || second == 0 ? 0 : checked(first + second);
}
