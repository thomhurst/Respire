using System.Buffers.Binary;
using System.Text;

namespace Respire.SignalR.Internal;

// Reads the MessagePack subset used by backplane envelopes. Every count and length is checked against the bytes
// that remain before it is returned or used, so a malformed envelope throws InvalidDataException instead of
// causing a large allocation.
internal ref struct EnvelopeReader(ReadOnlyMemory<byte> data)
{
    private readonly ReadOnlyMemory<byte> _data = data;
    private readonly ReadOnlySpan<byte> _span = data.Span;
    private int _position;

    internal readonly bool NextIsArray
        => _position < _span.Length && _span[_position] is >= 0x90 and <= 0x9f or 0xdc or 0xdd;

    internal int ReadArrayHeader()
    {
        var code = ReadByte();
        var count = code switch
        {
            >= 0x90 and <= 0x9f => (uint)(code & 0x0f),
            0xdc => ReadUInt16(),
            0xdd => ReadUInt32(),
            _ => throw Unexpected(code),
        };
        return CheckRemaining(count, minimumItemSize: 1);
    }

    internal int ReadMapHeader()
    {
        var code = ReadByte();
        var count = code switch
        {
            >= 0x80 and <= 0x8f => (uint)(code & 0x0f),
            0xde => ReadUInt16(),
            0xdf => ReadUInt32(),
            _ => throw Unexpected(code),
        };
        return CheckRemaining(count, minimumItemSize: 2);
    }

    internal string ReadString()
    {
        var code = ReadByte();
        var length = code switch
        {
            >= 0xa0 and <= 0xbf => (uint)(code & 0x1f),
            0xd9 => ReadByte(),
            0xda => ReadUInt16(),
            0xdb => ReadUInt32(),
            _ => throw Unexpected(code),
        };
        return Encoding.UTF8.GetString(Take(CheckRemaining(length, minimumItemSize: 1)));
    }

    /// <summary>Returns a slice of the envelope, not a copy.</summary>
    internal ReadOnlyMemory<byte> ReadBinary()
    {
        var code = ReadByte();
        var length = CheckRemaining(code switch
        {
            0xc4 => ReadByte(),
            0xc5 => ReadUInt16(),
            0xc6 => ReadUInt32(),
            _ => throw Unexpected(code),
        }, minimumItemSize: 1);
        var value = _data.Slice(_position, length);
        _position += length;
        return value;
    }

    internal bool ReadBoolean()
    {
        var code = ReadByte();
        return code switch
        {
            0xc2 => false,
            0xc3 => true,
            _ => throw Unexpected(code),
        };
    }

    // Accepts every integer encoding, because MessagePack does not require writers to use the shortest one.
    internal int ReadInt32()
    {
        var code = ReadByte();
        var value = code switch
        {
            <= 0x7f => code,
            >= 0xe0 => unchecked((sbyte)code),
            0xcc => ReadByte(),
            0xcd => ReadUInt16(),
            0xce => ReadUInt32(),
            0xcf => (long)Math.Min(ReadUInt64(), long.MaxValue),
            0xd0 => unchecked((sbyte)ReadByte()),
            0xd1 => unchecked((short)ReadUInt16()),
            0xd2 => unchecked((int)ReadUInt32()),
            0xd3 => unchecked((long)ReadUInt64()),
            _ => throw Unexpected(code),
        };
        return value is >= int.MinValue and <= int.MaxValue
            ? (int)value
            : throw new InvalidDataException("Backplane integer is out of range.");
    }

    private byte ReadByte() => Take(1)[0];

    private ushort ReadUInt16() => BinaryPrimitives.ReadUInt16BigEndian(Take(sizeof(ushort)));

    private uint ReadUInt32() => BinaryPrimitives.ReadUInt32BigEndian(Take(sizeof(uint)));

    private ulong ReadUInt64() => BinaryPrimitives.ReadUInt64BigEndian(Take(sizeof(ulong)));

    private ReadOnlySpan<byte> Take(int length)
    {
        if (length > _span.Length - _position)
        {
            throw new InvalidDataException("Truncated backplane envelope.");
        }

        var value = _span.Slice(_position, length);
        _position += length;
        return value;
    }

    private readonly int CheckRemaining(uint count, int minimumItemSize)
        => count <= (uint)((_span.Length - _position) / minimumItemSize)
            ? (int)count
            : throw new InvalidDataException("Backplane envelope declares more data than it contains.");

    private static InvalidDataException Unexpected(byte code)
        => new($"Unexpected MessagePack code 0x{code:x2} in backplane envelope.");
}
