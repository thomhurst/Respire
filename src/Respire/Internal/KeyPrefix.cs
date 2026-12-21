using System.Buffers;
using System.Text;

namespace Respire.Internal;

/// <summary>Immutable prefix encoding shared by every key resolved through a client view.</summary>
internal sealed class KeyPrefix
{
    private const int HashTagsDisabled = -2;
    private const int CrcUnknown = -1;

    internal string? Text
    {
        get;
    }

    internal byte[] Bytes
    {
        get;
    }
    private readonly int _tagStart;
    private readonly int _binaryTagStart;
    // The slot of the prefix's own tag when that fixes every key's slot (0 or more). Otherwise
    // CrcUnknown until the first untagged key, then CrcUnknown - 1 minus the CRC of Bytes. One
    // field publishes the lazy value atomically, and views outside a cluster never compute it.
    private int _fixedSlotOrCrc;
    private readonly bool _endsWithHighSurrogate;

    internal string? ScanOwnerPrefix
    {
        get;
    }

    internal bool HasSurrogateBoundary => _endsWithHighSurrogate;

    internal KeyPrefix(string text)
    {
        Text = text;
        Bytes = Encoding.UTF8.GetBytes(text);
        _endsWithHighSurrogate = text.Length != 0 && char.IsHighSurrogate(text[^1]);
        _tagStart = text.IndexOf('{');
        _binaryTagStart = Bytes.AsSpan().IndexOf((byte)'{');
        var close = _tagStart < 0 ? -1 : text.AsSpan(_tagStart + 1).IndexOf('}');
        _fixedSlotOrCrc = close > 0 ? ClusterHash.GetSlot(text) : CrcUnknown;
        // An empty first tag disables tag selection, including later tags in the suffix.
        if (close == 0)
        {
            _tagStart = _binaryTagStart = HashTagsDisabled;
        }
    }

    private KeyPrefix(string text, string scanOwnerPrefix) : this(text)
        => ScanOwnerPrefix = scanOwnerPrefix;

    /// <summary>Owns a logical key, including a scalar split across the string prefix boundary.</summary>
    internal bool TryStripFromKey(ReadOnlySpan<byte> physical, out RespireKey key)
    {
        if (!TryGetSuffix(physical, out var suffix, out var lowSurrogate))
        {
            key = default;
            return false;
        }

        // Keep the low code unit separate from arbitrary binary tails. The marker owns
        // only text and bytes, never a client, reply buffer, or connection.
        key = lowSurrogate is { } low
            ? new RespireKey(new KeyPrefix(low.ToString(), Text!), null, suffix.ToArray())
            : new RespireKey(suffix.ToArray());
        return true;
    }

    /// <summary>Finds the wire suffix and recovers the low surrogate when it joined the prefix.</summary>
    internal bool TryGetSuffix(ReadOnlySpan<byte> physical, out ReadOnlySpan<byte> suffix, out char? lowSurrogate)
    {
        lowSurrogate = null;

        if (physical.StartsWith(Bytes))
        {
            suffix = physical[Bytes.Length..];
            return true;
        }

        if (_endsWithHighSurrogate)
        {
            var boundary = Bytes.Length - 3;

            if (physical.StartsWith(Bytes.AsSpan(0, boundary))
                && Rune.DecodeFromUtf8(physical[boundary..], out var scalar, out var consumed) == OperationStatus.Done
                && scalar.Value >= 0x10000
                && (char)(0xD800 + ((scalar.Value - 0x10000) >> 10)) == Text![^1])
            {
                lowSurrogate = (char)(0xDC00 + ((scalar.Value - 0x10000) & 0x3FF));
                suffix = physical[(boundary + consumed)..];
                return true;
            }
        }

        suffix = default;
        return false;
    }

    /// <summary>Rejoins an owned suffix only when used with its original namespace.</summary>
    internal bool TryComposeScanKey(KeyPrefix prefix, ReadOnlyMemory<byte> bytes, bool snapshot, out RespireKey key)
    {
        if (ScanOwnerPrefix is not null && StringComparer.Ordinal.Equals(ScanOwnerPrefix, prefix.Text))
        {
            key = new RespireKey(new KeyPrefix(prefix.Text + Text), null, snapshot ? bytes.ToArray() : bytes);
            return true;
        }

        key = default;
        return false;
    }

    /// <summary>Takes ownership of an already copied binary prefix.</summary>
    internal KeyPrefix(byte[] ownedBytes)
    {
        Bytes = ownedBytes;
        _tagStart = _binaryTagStart = Bytes.AsSpan().IndexOf((byte)'{');
        var close = _binaryTagStart < 0 ? -1 : Bytes.AsSpan(_binaryTagStart + 1).IndexOf((byte)'}');
        _fixedSlotOrCrc = close > 0 ? ClusterHash.GetSlot(Bytes) : CrcUnknown;

        if (close == 0)
        {
            _tagStart = _binaryTagStart = HashTagsDisabled;
        }
    }

    internal KeyPrefix Append(string suffix)
        => Text is not null ? new(Text + suffix) : new([.. Bytes, .. Encoding.UTF8.GetBytes(suffix)]);

    internal KeyPrefix Append(RespireKey suffix)
        => suffix.Text is { } text ? Append(text) : new([.. Bytes, .. suffix.ToBytes()]);

    /// <summary>Materializes the exact wire bytes for an explicitly owned representation.</summary>
    internal byte[] Materialize(string? key, ReadOnlyMemory<byte> bytes)
    {
        var payload = new byte[GetWireLength(key, bytes)];
        WritePayload(key, bytes, payload);
        return payload;
    }

    /// <summary>Preserves text identity and uses the shared decoder for binary keys.</summary>
    internal string GetString(string? key, ReadOnlyMemory<byte> bytes)
    {
        if (Text is not null && key is not null)
        {
            return Text + key;
        }

        // Decode the joined wire bytes from a pooled buffer: a UTF-8 sequence can span the prefix boundary.
        var length = GetWireLength(key, bytes);
        var rented = ArrayPool<byte>.Shared.Rent(length);

        try
        {
            var written = WritePayload(key, bytes, rented);
            return Utf8String.GetString(rented.AsSpan(0, written));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Hashes the first nonempty tag, including a tag split across the prefix boundary, or the
    /// whole wire key when there is none.
    /// </summary>
    internal int GetSlot(string? key, ReadOnlyMemory<byte> bytes)
    {
        var fixedSlot = _fixedSlotOrCrc;

        if (fixedSlot >= 0)
        {
            return fixedSlot;
        }

        if (key is null)
        {
            return TrySelectTag(bytes.Span, _binaryTagStart, (byte)'{', (byte)'}', out var binaryTag, out var binaryJoined)
                ? ClusterHash.GetTagSlot(binaryJoined ? Bytes.AsSpan(_binaryTagStart + 1) : default, binaryTag)
                : ClusterHash.ToSlot(ClusterHash.Append(GetPrefixCrc(), bytes.Span));
        }

        // Braces are ASCII, so a text key's tag ends at the same place in its UTF-8 encoding.
        if (TrySelectTag(key.AsSpan(), _binaryTagStart, '{', '}', out var tag, out var joined))
        {
            if (!joined)
            {
                return ClusterHash.GetTagSlot(default, tag);
            }

            return Text is null
                ? ClusterHash.GetMixedTagSlot(Bytes.AsSpan(_binaryTagStart + 1), tag)
                : ClusterHash.GetTagSlot(Text.AsSpan(_tagStart + 1), tag);
        }

        // The cached bytes end with a replacement character when the text ends with half a pair.
        return JoinsSurrogatePair(key)
            ? ClusterHash.GetTagSlot(Text.AsSpan(), key.AsSpan())
            : ClusterHash.ToSlot(ClusterHash.Append(GetPrefixCrc(), key.AsSpan()));
    }

    /// <summary>The CRC of the prefix, from which an untagged key hashes only its own part.</summary>
    private ushort GetPrefixCrc()
    {
        var value = _fixedSlotOrCrc;

        if (value == CrcUnknown)
        {
            value = CrcUnknown - 1 - ClusterHash.Append(0, Bytes);
            _fixedSlotOrCrc = value;
        }

        return (ushort)(CrcUnknown - 1 - value);
    }

    /// <summary>Finds the part of the first tag that lies in the key. The rest is in the prefix when joined.</summary>
    private bool TrySelectTag<T>(ReadOnlySpan<T> key, int tagStart, T openBrace, T closeBrace,
        out ReadOnlySpan<T> tag, out bool joined)
        where T : IEquatable<T>
    {
        tag = default;
        joined = tagStart >= 0;

        if (tagStart == HashTagsDisabled)
        {
            return false;
        }

        if (joined)
        {
            var close = key.IndexOf(closeBrace);

            if (close < 0 || close == 0 && tagStart == Bytes.Length - 1)
            {
                return false;
            }

            tag = key[..close];
            return true;
        }

        var open = key.IndexOf(openBrace);

        if (open < 0)
        {
            return false;
        }

        var tagged = key[(open + 1)..];
        var end = tagged.IndexOf(closeBrace);

        if (end <= 0)
        {
            return false;
        }

        tag = tagged[..end];
        return true;
    }

    private bool JoinsSurrogatePair(string? key)
        => _endsWithHighSurrogate
            && key is { Length: > 0 } && char.IsLowSurrogate(key[0]);

    internal int GetWireLength(string? key, ReadOnlyMemory<byte> bytes)
    {
        if (key is null)
        {
            return checked(Bytes.Length + bytes.Length);
        }

        if (JoinsSurrogatePair(key))
        {
            return checked(Bytes.Length + 1 + Encoding.UTF8.GetByteCount(key.AsSpan(1)));
        }

        return checked(Bytes.Length + Encoding.UTF8.GetByteCount(key));
    }

    internal int WritePayload(string? key, ReadOnlyMemory<byte> bytes, Span<byte> destination)
    {
        if (JoinsSurrogatePair(key))
        {
            // String concatenation pairs these UTF-16 code units before UTF-8 encoding.
            // Replace the cached trailing replacement character with the complete pair.
            var prefixLength = Bytes.Length - 3;
            Bytes.AsSpan(0, prefixLength).CopyTo(destination);
            // stackalloc-audit[d1dbd13b5900adde]: init: the collection initializer writes both chars;
            // read: Encoding.UTF8.GetBytes reads the 2 chars; failure: an indexing throw happens before the allocation is read.
            Span<char> pair = stackalloc char[2] { Text![^1], key![0] };
            var written = Encoding.UTF8.GetBytes(pair, destination[prefixLength..]);
            return prefixLength + written + Encoding.UTF8.GetBytes(key.AsSpan(1), destination[(prefixLength + written)..]);
        }

        Bytes.CopyTo(destination);

        if (key is not null)
        {
            return Bytes.Length + Encoding.UTF8.GetBytes(key, destination[Bytes.Length..]);
        }

        bytes.Span.CopyTo(destination[Bytes.Length..]);
        return Bytes.Length + bytes.Length;
    }
}
