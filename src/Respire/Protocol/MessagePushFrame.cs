namespace Respire.Protocol;

/// <summary>The pub/sub message frames that <see cref="MessagePushFrame"/> recognises.</summary>
internal enum MessagePushKind : byte
{
    /// <summary>A <c>message</c> frame: channel and payload.</summary>
    Message,

    /// <summary>A <c>smessage</c> frame: shard channel and payload.</summary>
    ShardedMessage,

    /// <summary>A <c>pmessage</c> frame: pattern, channel and payload.</summary>
    PatternMessage,
}

/// <summary>
/// A complete pub/sub message frame read in place from the receive buffer. The spans borrow
/// the buffer and are valid only until the receive loop moves on.
/// </summary>
internal readonly ref struct MessagePushFrame
{
    private MessagePushFrame(
        MessagePushKind kind, ReadOnlySpan<byte> route, ReadOnlySpan<byte> channel, ReadOnlySpan<byte> payload)
    {
        Kind = kind;
        Route = route;
        Channel = channel;
        Payload = payload;
    }

    public MessagePushKind Kind
    {
        get;
    }

    /// <summary>The subscribed name: the channel, or the pattern of a <c>pmessage</c>.</summary>
    public ReadOnlySpan<byte> Route
    {
        get;
    }

    /// <summary>The channel the message was published to.</summary>
    public ReadOnlySpan<byte> Channel
    {
        get;
    }

    public ReadOnlySpan<byte> Payload
    {
        get;
    }

    /// <summary>
    /// Reads a fully buffered RESP2 array or RESP3 push at <paramref name="pos"/> holding three
    /// (<c>message</c>, <c>smessage</c>) or four (<c>pmessage</c>) non-null bulk strings.
    /// Returns false for any other shape, an incomplete frame, or a frame longer than
    /// <paramref name="maxFrameLength"/>, leaving the general parser to handle it.
    /// </summary>
    internal static bool TryRead(
        ReadOnlySpan<byte> buffer, int pos, long maxFrameLength, out MessagePushFrame frame, out int frameEnd)
    {
        frame = default;
        frameEnd = 0;

        if (pos >= buffer.Length || buffer[pos] is not ((byte)'>' or (byte)'*'))
        {
            return false;
        }

        var cursor = pos + 1;

        if (RespParser.TryReadInt64Line(buffer, ref cursor, out var count) != RespParseStatus.Done
            || count is not (3 or 4)
            || !TryReadBulk(buffer, ref cursor, out var kindName))
        {
            return false;
        }

        MessagePushKind kind;

        if (kindName.SequenceEqual("message"u8))
        {
            kind = MessagePushKind.Message;
        }
        else if (kindName.SequenceEqual("pmessage"u8))
        {
            kind = MessagePushKind.PatternMessage;
        }
        else if (kindName.SequenceEqual("smessage"u8))
        {
            kind = MessagePushKind.ShardedMessage;
        }
        else
        {
            return false;
        }

        if (count != (kind == MessagePushKind.PatternMessage ? 4 : 3)
            || !TryReadBulk(buffer, ref cursor, out var route))
        {
            return false;
        }

        var channel = route;

        if (kind == MessagePushKind.PatternMessage && !TryReadBulk(buffer, ref cursor, out channel))
        {
            return false;
        }

        if (!TryReadBulk(buffer, ref cursor, out var payload) || cursor - pos > maxFrameLength)
        {
            return false;
        }

        frame = new MessagePushFrame(kind, route, channel, payload);
        frameEnd = cursor;
        return true;
    }

    private static bool TryReadBulk(ReadOnlySpan<byte> buffer, scoped ref int cursor, out ReadOnlySpan<byte> value)
    {
        value = default;

        if (cursor >= buffer.Length || buffer[cursor] != (byte)'$')
        {
            return false;
        }

        var headerEnd = cursor + 1;

        if (RespParser.TryReadInt64Line(buffer, ref headerEnd, out var length) != RespParseStatus.Done
            || length < 0
            || length > buffer.Length - headerEnd - 2)
        {
            return false;
        }

        var payloadLength = (int)length;
        var terminator = headerEnd + payloadLength;

        if (buffer[terminator] != RespConstants.CarriageReturn || buffer[terminator + 1] != RespConstants.LineFeed)
        {
            return false;
        }

        value = buffer.Slice(headerEnd, payloadLength);
        cursor = terminator + 2;
        return true;
    }
}
