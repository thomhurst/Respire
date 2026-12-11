using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Respire.Commands;
using Respire.Networking;
using Respire.Internal;

namespace Respire.Protocol;

/// <summary>
/// Zero-allocation RESP command serializer writing directly into the connection's coalescing
/// write buffer. Obtained by the connection while it holds the write gate; commands implement
/// <see cref="IRespCommand"/> and append one complete RESP frame through this writer.
/// </summary>
/// <remarks>
/// The cached span must not survive external buffer mutation or an await. Complete
/// synchronous serialization before exposing WrittenMemory or leaving the write gate.
/// Debug builds reject stale writers, unfinished-buffer consumption, and positive bounds smaller than the bytes published.
/// </remarks>
internal ref struct RespWriter
{
    // Max digits for a long (19) + sign + type prefix + CRLF
    internal const int MaxIntegerLineLength = 24;

    // RespireValue's write size hint bounds formatted ulong, float and double payloads at 32 bytes
    // (the longest double is 24). A frame adds a two-digit header and the trailing CRLF.
    private const int MaxFormattedScalarLength = 32;
    private const int MaxFormattedScalarFrameLength = 5 + MaxFormattedScalarLength + 2;

    private readonly WriteBuffer _buffer;
    private readonly bool _allowGrowth;
    private Span<byte> _destination;
    private int _start;
    private int _position;
#if DEBUG
    private int _remainingReservation;
    private readonly long _writerSequence;
    private long _bufferVersion;
#endif

    internal RespWriter(WriteBuffer buffer, int sizeHint = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
#if DEBUG
        _writerSequence = buffer.BeginWriter();
#endif
        _buffer = buffer;
        _allowGrowth = sizeHint == 0;
        _start = buffer.Count;
        _destination = buffer.GetSpan(sizeHint);
        _position = 0;
#if DEBUG
        _remainingReservation = sizeHint;
        _bufferVersion = buffer.WriterMutationVersion;
#endif
    }

    /// <summary>Publishes bytes after synchronous serialization and any final admission check.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Complete()
    {
#if DEBUG
        _buffer.ValidateWriter(_writerSequence, _bufferVersion, publishing: true);

        if (!_allowGrowth)
        {
            if (_position > _remainingReservation)
            {
                throw new InvalidOperationException("The RESP command exceeded its positive write size hint.");
            }

            _remainingReservation -= _position;
        }

#endif
        _buffer.Advance(_position);
        _start += _position;
        _destination = _destination[_position..];
        _position = 0;
#if DEBUG
        _buffer.MarkWriterPublished();
        _bufferVersion = _buffer.WriterMutationVersion;
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Span<byte> GetSpan(int sizeHint)
    {
#if DEBUG
        _buffer.ValidateWriter(_writerSequence, _bufferVersion, publishing: false);

#endif
        // Known commands reserve their complete upper bound once. Unknown commands
        // preserve all unpublished bytes before replacing the backing array.
        if (_allowGrowth)
        {
            EnsureCapacity(checked(_position + sizeHint));
        }

#if DEBUG
        if (sizeHint > 0)
        {
            _buffer.MarkWriterUnpublished(_writerSequence);
        }

#endif
        return _destination[_position..];
    }

    private void EnsureCapacity(int required)
    {
        if (required > _destination.Length)
        {
            _destination = _buffer.GetSpanForRewrite(_start, _position, required);
#if DEBUG
            _bufferVersion = _buffer.WriterMutationVersion;
#endif
        }
    }

    /// <summary>Writes "*&lt;count&gt;\r\n".</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteArrayHeader(int count)
    {
        if ((uint)(count - 1) < 9)
        {
            WriteRaw("*1\r\n*2\r\n*3\r\n*4\r\n*5\r\n*6\r\n*7\r\n*8\r\n*9\r\n"u8.Slice((count - 1) * 4, 4));
        }
        else
        {
            WritePrefixedLine(RespConstants.ArrayPrefix, count);
        }
    }

    /// <summary>Writes "$&lt;length&gt;\r\n&lt;value&gt;\r\n".</summary>
    public void WriteBulkString(scoped ReadOnlySpan<byte> value)
    {
        var span = WriteBulkHeaderAndReservePayload(value.Length);
        value.CopyTo(span);
        span[value.Length] = RespConstants.CarriageReturn;
        span[value.Length + 1] = RespConstants.LineFeed;
        _position += value.Length + 2;
    }

    /// <summary>Writes a bulk string header without allocating or writing its payload.</summary>
    public void WriteBulkStringHeader(long length)
        => WritePrefixedLine(RespConstants.BulkStringPrefix, length);

    /// <summary>Writes the CRLF that terminates a bulk string payload.</summary>
    public void WriteBulkStringTerminator()
    {
        var span = GetSpan(2);
        span[0] = RespConstants.CarriageReturn;
        span[1] = RespConstants.LineFeed;
        _position += 2;
    }

    /// <summary>Writes a resolved key directly into the coalescing buffer without concatenating its storage.</summary>
    internal void WritePrefixedKey(KeyPrefix prefix, string? text, ReadOnlyMemory<byte> bytes)
    {
        if (text is null)
        {
            // Binary suffixes need neither UTF-8 length calculation nor surrogate handling.
            var binaryLength = checked(prefix.Bytes.Length + bytes.Length);
            var binaryPayload = WriteBulkHeaderAndReservePayload(binaryLength);
            prefix.Bytes.CopyTo(binaryPayload);
            bytes.Span.CopyTo(binaryPayload[prefix.Bytes.Length..]);
            binaryPayload[binaryLength] = RespConstants.CarriageReturn;
            binaryPayload[binaryLength + 1] = RespConstants.LineFeed;
            _position += binaryLength + 2;
            return;
        }

        if (text.Length == 0 || text[0] <= 0x7f)
        {
            // An ASCII first code unit cannot pair with a surrogate at the prefix boundary.
            var mark = _position;
            var asciiLength = checked(prefix.Bytes.Length + text.Length);
            var asciiPayload = WriteBulkHeaderAndReservePayload(asciiLength);
            prefix.Bytes.CopyTo(asciiPayload);

            if (Ascii.FromUtf16(text, asciiPayload[prefix.Bytes.Length..], out var asciiBytes) == OperationStatus.Done)
            {
                asciiPayload[asciiLength] = RespConstants.CarriageReturn;
                asciiPayload[asciiLength + 1] = RespConstants.LineFeed;
                _position += asciiLength + 2;
                return;
            }

            CompleteUtf8Suffix(mark, checked(prefix.Bytes.Length + asciiBytes), text.AsSpan(asciiBytes));
            return;
        }

        var length = prefix.GetWireLength(text, bytes);
        var payload = WriteBulkHeaderAndReservePayload(length);
        prefix.WritePayload(text, bytes, payload);
        payload[length] = RespConstants.CarriageReturn;
        payload[length + 1] = RespConstants.LineFeed;
        _position += length + 2;
    }

    /// <summary>Writes FP32 components in little-endian order without a temporary vector buffer.</summary>
    public void WriteBulkFloat32(scoped ReadOnlySpan<float> values)
    {
        if (BitConverter.IsLittleEndian)
        {
            WriteBulkString(MemoryMarshal.AsBytes(values));
            return;
        }

        var length = checked(values.Length * sizeof(float));
        var output = WriteBulkHeaderAndReservePayload(length);

        for (var index = 0; index < values.Length; index++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(output.Slice(index * sizeof(float), sizeof(float)), values[index]);
        }

        output[length] = RespConstants.CarriageReturn;
        output[length + 1] = RespConstants.LineFeed;
        _position += length + 2;
    }

    /// <summary>Writes a string as a bulk string, encoding UTF-8 directly into the buffer.</summary>
    public void WriteBulkString(string value)
    {
        if (value.Length == 0 || value[0] <= 0x7f)
        {
            var mark = _position;
            var asciiSpan = WriteBulkHeaderAndReservePayload(value.Length);

            if (Ascii.FromUtf16(value, asciiSpan, out var asciiBytes) == OperationStatus.Done)
            {
                asciiSpan[asciiBytes] = RespConstants.CarriageReturn;
                asciiSpan[asciiBytes + 1] = RespConstants.LineFeed;
                _position += asciiBytes + 2;
                return;
            }

            CompleteUtf8Suffix(mark, asciiBytes, value.AsSpan(asciiBytes));
            return;
        }

        var byteCount = Encoding.UTF8.GetByteCount(value);
        var span = WriteBulkHeaderAndReservePayload(byteCount);
        Encoding.UTF8.GetBytes(value, span);

        span[byteCount] = RespConstants.CarriageReturn;
        span[byteCount + 1] = RespConstants.LineFeed;
        _position += byteCount + 2;
    }

    private void CompleteUtf8Suffix(int mark, int encodedPrefixLength, scoped ReadOnlySpan<char> suffix)
    {
        var oldHeaderLength = _position - mark;
        var byteCount = checked(encodedPrefixLength + Encoding.UTF8.GetByteCount(suffix));
        // stackalloc-audit[96ebf2a8c2139cd1]: init: byte 0, the TryFormat digits, and the CRLF at digits + 1 and + 2 are written;
        // read: header[..headerLength], where headerLength = digits + 3, covers only those bytes; failure: a 24-byte
        // buffer always holds an int, and a growth or copy throw leaves the header unread.
        Span<byte> header = stackalloc byte[MaxIntegerLineLength];
        header[0] = RespConstants.BulkStringPrefix;
        Utf8Formatter.TryFormat(byteCount, header[1..], out var digits);
        var headerLength = digits + 3;
        header[digits + 1] = RespConstants.CarriageReturn;
        header[digits + 2] = RespConstants.LineFeed;
        var frameLength = checked(headerLength + byteCount + 2);

        _position += encodedPrefixLength;

        if (_allowGrowth)
        {
            EnsureCapacity(checked(mark + frameLength));
        }

        var frame = _destination.Slice(mark, frameLength);

        if (headerLength != oldHeaderLength)
        {
            frame.Slice(oldHeaderLength, encodedPrefixLength).CopyTo(frame[headerLength..]);
        }

        header[..headerLength].CopyTo(frame);
        Encoding.UTF8.GetBytes(suffix, frame[(headerLength + encodedPrefixLength)..]);
        frame[headerLength + byteCount] = RespConstants.CarriageReturn;
        frame[headerLength + byteCount + 1] = RespConstants.LineFeed;
        _position = mark + frameLength;
    }

    /// <summary>Writes an integer as a bulk string ("$3\r\n123\r\n") — how Redis expects numeric arguments.</summary>
    public void WriteBulkInteger(long value)
    {
        if ((ulong)value <= 9)
        {
            var singleDigit = GetSpan(7);
            "$1\r\n0\r\n"u8.CopyTo(singleDigit);
            singleDigit[4] = (byte)('0' + value);
            _position += 7;
            return;
        }

        if (_allowGrowth)
        {
            // Preserve the bulk-string fallback's 24-byte header reservation.
            // Reserving the maximum complete integer frame can grow a buffer early.
            // stackalloc-audit[04357342759d97f7]: init: TryFormat writes payloadLength digits of the long;
            // read: WriteBulkString reads payload[..payloadLength]; failure: 20 bytes always hold a long, and a false result would report zero digits.
            Span<byte> payload = stackalloc byte[20];
            Utf8Formatter.TryFormat(value, payload, out var payloadLength);
            WriteBulkString(payload[..payloadLength]);
            return;
        }

        // The sign counts toward the payload length. Select its header width
        // without counting decimal digits, then format the value only once.
        var headerLength = value is > -100_000_000 and < 1_000_000_000 ? 4 : 5;
        var span = GetSpan(headerLength + 20 + 2);

        if (!Utf8Formatter.TryFormat(value, span[headerLength..], out var length))
        {
            throw new InvalidOperationException("The write buffer cannot hold the integer payload.");
        }

        span[0] = RespConstants.BulkStringPrefix;

        if (headerLength == 4)
        {
            span[1] = (byte)('0' + length);
        }
        else if (length == 20)
        {
            span[1] = (byte)'2';
            span[2] = (byte)'0';
        }
        else
        {
            span[1] = (byte)'1';
            span[2] = (byte)('0' + length - 10);
        }

        span[headerLength - 2] = RespConstants.CarriageReturn;
        span[headerLength - 1] = RespConstants.LineFeed;
        var frameLength = headerLength + length + 2;
        span[frameLength - 2] = RespConstants.CarriageReturn;
        span[frameLength - 1] = RespConstants.LineFeed;
        _position += frameLength;
    }

    /// <summary>Writes an unsigned integer as a bulk string, formatting its digits in place.</summary>
    public void WriteBulkUInt64(ulong value)
    {
        var span = GetSpan(MaxFormattedScalarFrameLength);

        if (!Utf8Formatter.TryFormat(value, span[4..], out var length))
        {
            ThrowFormattedScalarTooLarge();
        }

        CompleteFormattedScalar(span, length);
    }

    /// <summary>Writes a float in its shortest round-trip invariant form, formatting it in place.</summary>
    public void WriteBulkSingle(float value)
    {
        var span = GetSpan(MaxFormattedScalarFrameLength);

        if (!Utf8Formatter.TryFormat(value, span[4..], out var length))
        {
            ThrowFormattedScalarTooLarge();
        }

        CompleteFormattedScalar(span, length);
    }

    /// <summary>Writes a double in its shortest round-trip invariant form, formatting it in place.</summary>
    public void WriteBulkDouble(double value)
    {
        var span = GetSpan(MaxFormattedScalarFrameLength);

        if (!Utf8Formatter.TryFormat(value, span[4..], out var length))
        {
            ThrowFormattedScalarTooLarge();
        }

        CompleteFormattedScalar(span, length);
    }

    // Scalars are formatted after a one-digit header. Payloads of 10 or more bytes
    // (at most 32, which every ulong, float and double fits) move one byte right.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CompleteFormattedScalar(Span<byte> span, int length)
    {
        Debug.Assert((uint)length <= MaxFormattedScalarLength);
        int headerLength;
        span[0] = RespConstants.BulkStringPrefix;

        if (length < 10)
        {
            span[1] = (byte)('0' + length);
            headerLength = 4;
        }
        else
        {
            span.Slice(4, length).CopyTo(span[5..]);
            var tens = (uint)length / 10;
            span[1] = (byte)('0' + tens);
            span[2] = (byte)('0' + (uint)length - tens * 10);
            headerLength = 5;
        }

        span[headerLength - 2] = RespConstants.CarriageReturn;
        span[headerLength - 1] = RespConstants.LineFeed;
        var frameLength = headerLength + length + 2;
        span[frameLength - 2] = RespConstants.CarriageReturn;
        span[frameLength - 1] = RespConstants.LineFeed;
        _position += frameLength;
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowFormattedScalarTooLarge()
        => throw new InvalidOperationException("The write buffer cannot hold the formatted scalar payload.");

    /// <summary>Appends pre-encoded RESP bytes (e.g. a pre-compiled command prefix) verbatim.</summary>
    public void WriteRaw(scoped ReadOnlySpan<byte> preEncoded)
    {
        var span = GetSpan(preEncoded.Length);
        preEncoded.CopyTo(span);
        _position += preEncoded.Length;
    }

    /// <summary>
    /// Writes "$&lt;length&gt;" and its CRLF, then returns the payload span. One reservation covers
    /// the header, payload and trailing CRLF; the caller writes the payload and CRLF and advances past both.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Span<byte> WriteBulkHeaderAndReservePayload(int length)
    {
        Debug.Assert(length >= 0);

        if ((uint)length < 10)
        {
            var span = GetSpan(length + 6);
            span[0] = RespConstants.BulkStringPrefix;
            span[1] = (byte)('0' + length);
            span[2] = RespConstants.CarriageReturn;
            span[3] = RespConstants.LineFeed;
            _position += 4;
            return span[4..];
        }

        if ((uint)length < 100)
        {
            var span = GetSpan(length + 7);
            var tens = (uint)length / 10;
            span[0] = RespConstants.BulkStringPrefix;
            span[1] = (byte)('0' + tens);
            span[2] = (byte)('0' + (uint)length - tens * 10);
            span[3] = RespConstants.CarriageReturn;
            span[4] = RespConstants.LineFeed;
            _position += 5;
            return span[5..];
        }

        return WriteLongBulkHeaderAndReservePayload(length);
    }

    private Span<byte> WriteLongBulkHeaderAndReservePayload(int length)
    {
        var digits = CountDigits((uint)length);
        var span = GetSpan(checked(digits + 3 + length + 2));
        span[0] = RespConstants.BulkStringPrefix;
        Utf8Formatter.TryFormat(length, span[1..], out _);
        span[digits + 1] = RespConstants.CarriageReturn;
        span[digits + 2] = RespConstants.LineFeed;
        _position += digits + 3;
        return span[(digits + 3)..];
    }

    private static int CountDigits(uint value)
    {
        var digits = 1;

        while (value >= 10)
        {
            value /= 10;
            digits++;
        }

        return digits;
    }

    private void WritePrefixedLine(byte prefix, long value)
    {
        var span = GetSpan(MaxIntegerLineLength);
        span[0] = prefix;
        Utf8Formatter.TryFormat(value, span[1..], out var written);
        span[written + 1] = RespConstants.CarriageReturn;
        span[written + 2] = RespConstants.LineFeed;
        _position += written + 3;
    }
}

/// <summary>
/// A command that can serialize itself as a RESP frame. Implement on a readonly struct so the
/// connection's generic send path is fully monomorphized with no delegate or boxing overhead.
/// </summary>
internal interface IRespCommand
{
    void Write(ref RespWriter writer);

    /// <summary>A checked complete-frame upper bound, or zero for the growing fallback.</summary>
    /// <remarks>A positive bound must cover the complete frame; it disables growth during serialization.
    /// Keep bounds tight without extra payload scans: bounds above the scratch retention limit select gate-held serialization.</remarks>
    int GetWriteSizeHint() => 0;

    void OnAccepted()
    {
    }

    /// <summary>Explicitly identifies connection-owned protocol setup, rather than application data dispatch.</summary>
    bool IsConnectionProtocol => false;

    /// <summary>Retains cache mutation ownership through native FIFO response retirement.</summary>
    ClientSideCacheCoordinator.MutationFence GetMutationFence() => default;

    /// <summary>Checks admission before redirect recovery and immediately before frame and response-slot publication.</summary>
    void ValidateAdmission()
    {
    }

    /// <summary>Separates a pre-submission budget from cancellation of an accepted response.</summary>
    CancellationToken GetResponseCancellationToken(CancellationToken admissionToken) => admissionToken;

    /// <summary>Gets the caller cancellation token for recovery after a server redirect.</summary>
    CancellationToken GetRedirectCancellationToken(CancellationToken callerToken) => callerToken;

    ReadCommandKind ReadKind
    {
        get;
    }

    /// <summary>Audited execution risk; diagnostic names never grant replay permission.</summary>
    RespireCommandRetryCategory RetryCategory => RespireCommandRetryCategory.Never;

    int CursorArgumentIndex => -1;

    /// <summary>True for PHPATHSCAN, whose cursor is an opaque byte token rather than a number.</summary>
    bool HasOpaqueCursor => false;

    /// <summary>Returns cache mutation metadata for the command.</summary>
    /// <remarks>An empty operation requests classification from the wire command or an explicit declaration,
    /// without trusting a diagnostic name. Unclassified commands must remain unknown.</remarks>
    RespireCacheMutation GetCacheMutation(string operation) => RespireCommands.GetCacheMutation(operation);

    /// <summary>Returns precomputed cache classification, or conservatively classifies a custom command.</summary>
    ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => ClientCacheCommandMetadata.Get(operation);

    /// <summary>Returns the command's primary routing key when it is represented explicitly.</summary>
    bool TryGetPrimaryKey(out RespireValue key)
    {
        key = default;
        return false;
    }

    /// <summary>Returns the first key passed to span enrichment.</summary>
    /// <remarks>Only tracing reads this. A snapshot that keeps its key for tracing alone overrides it, so the
    /// key does not change routing or cache invalidation.</remarks>
    bool TryGetTraceKey(out RespireValue key) => TryGetPrimaryKey(out key);

    /// <summary>
    /// Supplies a Redis Cluster hash slot when the command has a routing key. Custom commands
    /// may override this using <see cref="RespireKey.ClusterSlot"/>; the default lets a cluster
    /// node redirect commands whose key is unknown.
    /// </summary>
    bool TryGetClusterSlot(out int slot)
    {
        slot = 0;
        return false;
    }

    /// <summary>Builds an invocation identity for server-assisted client-side caching.</summary>
    bool TryGetClientCacheKey(string operation, out ClientCacheCommandKey key)
    {
        key = default;
        return false;
    }

    /// <summary>
    /// Returns the argument at <paramref name="index"/> (counting after the command name) when the
    /// command keeps its arguments as a list. Read routing uses it to find a scan cursor.
    /// </summary>
    bool TryGetArgument(int index, out RespireValue value)
    {
        value = default;
        return false;
    }
}

/// <summary>
/// Marks a command whose payload the connection streams in bounded chunks instead of serializing
/// through <see cref="IRespCommand.Write"/>. The connection owns the write path for the whole
/// frame, so these commands cannot be batched. Replayable streamed commands can follow Cluster
/// redirects when they can reset their source without materializing the payload.
/// </summary>
internal interface IStreamingRespCommand : IRespCommand
{
}

/// <summary>
/// Requires wrappers to choose admission, response cancellation, and acceptance behavior explicitly.
/// Ordinary commands retain the defaults on <see cref="IRespCommand"/>.
/// </summary>
internal interface IRespCommandWrapper : IMutationAdmissionCommand, ICustomAdmissionCommand
{
    new bool IsConnectionProtocol
    {
        get;
    }

    new RespireCacheMutation GetCacheMutation(string operation);

    new ClientCacheCommandMetadata GetClientCacheMetadata(string operation);

    new void ValidateAdmission();

    new CancellationToken GetResponseCancellationToken(CancellationToken admissionToken);

    new void OnAccepted();

    /// <summary>Returns the wrapped command's span enrichment key.</summary>
    /// <remarks>Required so a wrapper cannot silently fall back to its own primary key, which a snapshot leaves empty.
    /// A wrapper that can be dispatched after the caller's storage is reused must return an owned key.</remarks>
    new bool TryGetTraceKey(out RespireValue key);
}

/// <summary>
/// Marks a command that overrides <see cref="IRespCommand.ValidateAdmission"/>, <see cref="IRespCommand.OnAccepted"/>,
/// <see cref="IRespCommand.GetResponseCancellationToken"/> or <see cref="IRespCommand.GetRedirectCancellationToken"/>.
/// Dispatch skips these hooks for unmarked commands, so their default implementations are never boxed.
/// </summary>
internal interface ICustomAdmissionCommand : IRespCommand
{
}

/// <summary>Explicitly carries a mutation fence; ordinary commands need no boxed default call.</summary>
internal interface IMutationAdmissionCommand : IRespCommand
{
    new ClientSideCacheCoordinator.MutationFence GetMutationFence();
}

/// <summary>A streamed command that can reset its source and resend after a Cluster redirect.</summary>
internal interface IReplayableStreamingRespCommand : IStreamingRespCommand
{
    bool CanReplay
    {
        get;
    }

    void ResetSourceForReplay();
}
