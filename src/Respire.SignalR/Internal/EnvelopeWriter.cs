using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Respire.Serialization;

namespace Respire.SignalR.Internal;

// Writes the MessagePack subset used by backplane envelopes, always in the shortest encoding, as Microsoft's
// backplane does. An internal codec keeps the app free to choose its MessagePack package version.
internal readonly ref struct EnvelopeWriter
{
    private readonly PooledByteBufferWriter _buffer = new();

    public EnvelopeWriter()
    {
    }

    internal void WriteArrayHeader(int count) => WriteCollectionHeader(count, 0x90, 0xdc);

    internal void WriteMapHeader(int count) => WriteCollectionHeader(count, 0x80, 0xde);

    internal void WriteNil() => WriteByte(0xc0);

    internal void WriteBoolean(bool value) => WriteByte(value ? (byte)0xc3 : (byte)0xc2);

    internal void WriteInt32(int value)
    {
        if (value is >= -32 and <= 127)
        {
            WriteByte(unchecked((byte)value));
        }
        else if (value >= 0)
        {
            WriteSized((uint)value, 0xcc);
        }
        else if (value >= sbyte.MinValue)
        {
            var span = _buffer.GetSpan(2);
            span[0] = 0xd0;
            span[1] = unchecked((byte)value);
            _buffer.Advance(2);
        }
        else if (value >= short.MinValue)
        {
            WriteUInt16(0xd1, unchecked((ushort)value));
        }
        else
        {
            WriteUInt32(0xd2, unchecked((uint)value));
        }
    }

    internal void WriteString(string? value)
    {
        if (value is null)
        {
            WriteNil();
            return;
        }

        var length = Encoding.UTF8.GetByteCount(value);

        // Most envelope strings are short, so reserve their header and text together.
        if (length <= 31)
        {
            var span = _buffer.GetSpan(length + 1);
            span[0] = (byte)(0xa0 | length);
            Encoding.UTF8.GetBytes(value, span[1..]);
            _buffer.Advance(length + 1);
            return;
        }

        WriteSized((uint)length, 0xd9);
        _buffer.Advance(Encoding.UTF8.GetBytes(value, _buffer.GetSpan(length)));
    }

    internal void WriteBinary(ReadOnlySpan<byte> value)
    {
        WriteSized((uint)value.Length, 0xc4);
        value.CopyTo(_buffer.GetSpan(value.Length));
        _buffer.Advance(value.Length);
    }

    internal byte[] ToArray() => _buffer.WrittenSpan.ToArray();

    public void Dispose() => _buffer.Dispose();

    private void WriteCollectionHeader(int count, byte fixedCode, byte code16)
    {
        if (count <= 15)
        {
            WriteByte((byte)(fixedCode | count));
        }
        else if (count <= ushort.MaxValue)
        {
            WriteUInt16(code16, (ushort)count);
        }
        else
        {
            WriteUInt32((byte)(code16 + 1), (uint)count);
        }
    }

    // The 8, 16 and 32-bit forms of strings, binary and unsigned integers have consecutive codes.
    private void WriteSized(uint value, byte code8)
    {
        if (value <= byte.MaxValue)
        {
            var span = _buffer.GetSpan(2);
            span[0] = code8;
            span[1] = (byte)value;
            _buffer.Advance(2);
        }
        else if (value <= ushort.MaxValue)
        {
            WriteUInt16((byte)(code8 + 1), (ushort)value);
        }
        else
        {
            WriteUInt32((byte)(code8 + 2), value);
        }
    }

    private void WriteByte(byte value)
    {
        _buffer.GetSpan(1)[0] = value;
        _buffer.Advance(1);
    }

    private void WriteUInt16(byte code, ushort value)
    {
        var span = _buffer.GetSpan(3);
        span[0] = code;
        BinaryPrimitives.WriteUInt16BigEndian(span[1..], value);
        _buffer.Advance(3);
    }

    private void WriteUInt32(byte code, uint value)
    {
        var span = _buffer.GetSpan(5);
        span[0] = code;
        BinaryPrimitives.WriteUInt32BigEndian(span[1..], value);
        _buffer.Advance(5);
    }
}
