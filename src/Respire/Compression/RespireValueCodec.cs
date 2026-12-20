using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Security.Cryptography;

namespace Respire.Compression;

/// <summary>Shared versioned framing, size bounds, and corruption checks for value compression codecs.</summary>
/// <remarks>Frames use RVC-NUL, a version byte, an algorithm byte, a little-endian original length,
/// and an eight-byte checksum of the encoded payload. Version 2 uses XxHash3 in little-endian order;
/// version 1 uses the first eight SHA-256 bytes and remains readable. Algorithm 0 is uncompressed;
/// 1/2 are Brotli/Deflate, 3/4 are reserved for LZ4/Zstandard, and 16-255 are available to custom codecs.
/// The checksum detects accidental corruption, not authentication. Unframed input is rejected.</remarks>
public abstract class RespireValueCodec : IRespireValueCodec
{
    /// <summary>Number of bytes preceding the encoded payload in either supported frame version.</summary>
    public const int HeaderLength = 18;

    private static ReadOnlySpan<byte> Magic => "RVC\0"u8;

    /// <summary>Constructs a custom codec with a stable algorithm ID from 16 through 255 and a snapshot of its settings.</summary>
    protected RespireValueCodec(byte algorithmId, RespireValueCodecOptions? options = null)
        : this(algorithmId, options, allowReservedAlgorithm: false)
    {
    }

    // Reserved IDs are available only to built-in implementations and explicitly trusted
    // optional codec assemblies. External subclasses use the protected custom-ID constructor.
    internal RespireValueCodec(byte algorithmId, RespireValueCodecOptions? options, bool allowReservedAlgorithm)
    {
        if (algorithmId == 0 || (!allowReservedAlgorithm && algorithmId < 16))
        {
            throw new ArgumentOutOfRangeException(nameof(algorithmId), "Custom codec algorithm IDs must be between 16 and 255.");
        }

        options ??= new();
        ArgumentOutOfRangeException.ThrowIfNegative(options.MinimumLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaximumDecodedLength);

        if (options.FrameVersion is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Frame version must be 1 or 2.");
        }

        if (options.MaximumDecodedLength > Array.MaxLength - HeaderLength)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Maximum decoded length leaves no room for framing.");
        }

        AlgorithmId = algorithmId;
        MinimumLength = options.MinimumLength;
        MaximumDecodedLength = options.MaximumDecodedLength;
        FrameVersion = options.FrameVersion;
    }

    /// <summary>The stable identifier of this codec's compressed payload format.</summary>
    public byte AlgorithmId
    {
        get;
    }

    /// <summary>The minimum original length before attempting compression.</summary>
    public int MinimumLength
    {
        get;
    }

    /// <summary>The maximum allowed original or decoded length.</summary>
    public int MaximumDecodedLength
    {
        get;
    }

    /// <summary>The version written by this codec. Decoding accepts both versions regardless of this setting.</summary>
    public byte FrameVersion
    {
        get;
    }

    /// <inheritdoc/>
    public byte[] Encode(ReadOnlySpan<byte> payload)
    {
        byte[]? scratch = null;

        try
        {
            var encoded = CompressIfSmaller(payload, out var algorithm, ref scratch);
            var frame = new byte[HeaderLength + encoded.Length];
            WriteFrame(encoded, payload.Length, algorithm, frame);
            return frame;
        }
        finally
        {
            if (scratch is not null)
            {
                ArrayPool<byte>.Shared.Return(scratch, clearArray: true);
            }
        }
    }

    /// <summary>Appends a frame directly to the destination without allocating an intermediate frame array.</summary>
    /// <remarks>Reserves room for an uncompressed frame and compresses in place, so the destination may be asked
    /// for more memory than the final frame uses. Advances only after the frame is complete. The payload must not
    /// be memory that the destination owns, such as its own written bytes: a writer that releases or clears its
    /// buffer when it grows invalidates the payload before it is read.</remarks>
    public void Encode(ReadOnlySpan<byte> payload, IBufferWriter<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ThrowIfTooLong(payload);
        var capacity = HeaderLength + payload.Length;
        var frame = destination.GetSpan(capacity)[..capacity];

        if (payload.Overlaps(frame))
        {
            // Compressing in place would overwrite input that has not been read yet.
            EncodeThroughScratch(payload, destination);
            return;
        }

        var algorithm = (byte)0;
        var encodedLength = payload.Length;

        if (ShouldTryCompress(payload))
        {
            var target = frame.Slice(HeaderLength, payload.Length - 1);

            if (TryCompress(payload, target, out var written))
            {
                ThrowIfInvalidCompressedLength(written, target.Length);
                algorithm = AlgorithmId;
                encodedLength = written;
            }
        }

        if (algorithm == 0)
        {
            payload.CopyTo(frame[HeaderLength..]);
        }

        var length = HeaderLength + encodedLength;
        WriteHeader(frame[HeaderLength..length], payload.Length, algorithm, frame);
        destination.Advance(length);
    }

    private void EncodeThroughScratch(ReadOnlySpan<byte> payload, IBufferWriter<byte> destination)
    {
        byte[]? scratch = null;

        try
        {
            var encoded = CompressIfSmaller(payload, out var algorithm, ref scratch);
            var length = HeaderLength + encoded.Length;
            WriteFrame(encoded, payload.Length, algorithm, destination.GetSpan(length)[..length]);
            destination.Advance(length);
        }
        finally
        {
            if (scratch is not null)
            {
                ArrayPool<byte>.Shared.Return(scratch, clearArray: true);
            }
        }
    }

    private void ThrowIfTooLong(ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaximumDecodedLength)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), "Value exceeds the codec's maximum decoded length.");
        }
    }

    private bool ShouldTryCompress(ReadOnlySpan<byte> payload)
        => payload.Length >= MinimumLength && !payload.IsEmpty;

    private static void ThrowIfInvalidCompressedLength(int written, int capacity)
    {
        if ((uint)written > (uint)capacity)
        {
            throw new InvalidDataException("Codec returned an invalid compressed length.");
        }
    }

    private ReadOnlySpan<byte> CompressIfSmaller(ReadOnlySpan<byte> payload, out byte algorithm, ref byte[]? scratch)
    {
        ThrowIfTooLong(payload);
        algorithm = 0;

        if (ShouldTryCompress(payload))
        {
            // A result as large as the input is discarded, so never reserve expansion space.
            scratch = ArrayPool<byte>.Shared.Rent(payload.Length - 1);
            var destination = scratch.AsSpan(0, payload.Length - 1);

            if (TryCompress(payload, destination, out var written))
            {
                ThrowIfInvalidCompressedLength(written, destination.Length);

                payload = destination[..written];
                algorithm = AlgorithmId;
            }
        }

        return payload;
    }

    private void WriteFrame(ReadOnlySpan<byte> payload, int originalLength, byte algorithm, Span<byte> frame)
    {
        WriteHeader(payload, originalLength, algorithm, frame);
        payload.CopyTo(frame[HeaderLength..]);
    }

    // The encoded payload may already sit after the header in the same frame span.
    private void WriteHeader(ReadOnlySpan<byte> encoded, int originalLength, byte algorithm, Span<byte> frame)
    {
        Magic.CopyTo(frame);
        frame[4] = FrameVersion;
        frame[5] = algorithm;
        BinaryPrimitives.WriteInt32LittleEndian(frame[6..], originalLength);
        WriteChecksum(encoded, frame.Slice(10, 8), FrameVersion);
    }

    /// <inheritdoc/>
    public byte[] Decode(ReadOnlySpan<byte> payload)
    {
        var encoded = ValidateFrame(payload, out var algorithm, out var length);

        if (algorithm == 0)
        {
            return encoded.ToArray();
        }

        var decoded = new byte[length];
        Decompress(encoded, decoded);
        return decoded;
    }

    /// <summary>Validates and appends a decoded value directly to the destination.</summary>
    /// <remarks>Advances only after successful decoding. On failure, uncommitted destination memory may have been written.
    /// The payload must not be memory that the destination owns, because a growing writer may release it before it is read.</remarks>
    public void Decode(ReadOnlySpan<byte> payload, IBufferWriter<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var encoded = ValidateFrame(payload, out var algorithm, out var length);

        if (length == 0)
        {
            return;
        }

        var decoded = destination.GetSpan(length)[..length];

        if (algorithm == 0)
        {
            encoded.CopyTo(decoded);
        }
        else
        {
            Decompress(encoded, decoded);
        }

        destination.Advance(length);
    }

    // Returns the stored bytes of an uncompressed frame without copying them. A frame whose algorithm
    // byte is 0 is fully validated here and throws when malformed; other input returns false.
    internal bool TryGetUncompressedValue(ReadOnlySpan<byte> payload, out ReadOnlySpan<byte> value)
    {
        if (payload.Length < HeaderLength || payload[5] != 0)
        {
            value = default;
            return false;
        }

        value = ValidateFrame(payload, out _, out _);
        return true;
    }

    private ReadOnlySpan<byte> ValidateFrame(ReadOnlySpan<byte> payload, out byte algorithm, out int length)
    {
        if (payload.Length < HeaderLength || !payload[..4].SequenceEqual(Magic))
        {
            throw new InvalidDataException("Value is not a complete Respire codec frame.");
        }

        if (payload[4] is not (1 or 2))
        {
            throw new InvalidDataException("Unsupported Respire codec frame version.");
        }

        algorithm = payload[5];

        if (algorithm != 0 && algorithm != AlgorithmId)
        {
            throw new InvalidDataException($"Codec algorithm {algorithm} is not supported by this decoder.");
        }

        var declaredLength = BinaryPrimitives.ReadUInt32LittleEndian(payload[6..]);

        if (declaredLength > MaximumDecodedLength)
        {
            throw new InvalidDataException("Decoded value exceeds the codec's maximum decoded length.");
        }

        length = (int)declaredLength;
        var encoded = payload[HeaderLength..];

        if (algorithm == 0 ? encoded.Length != length : encoded.Length >= length)
        {
            throw new InvalidDataException("Codec payload length does not match its frame.");
        }
        // stackalloc-audit[b8304b2503ee31a4]: init: WriteChecksum stores all 8 bytes (a UInt64 or the first 8 hash bytes);
        // read: SequenceEqual compares exactly those 8 bytes; failure: a hashing exception propagates before any read.
        Span<byte> checksum = stackalloc byte[8];
        WriteChecksum(encoded, checksum, payload[4]);

        if (!checksum.SequenceEqual(payload.Slice(10, 8)))
        {
            throw new InvalidDataException("Codec payload checksum does not match its frame.");
        }

        return encoded;
    }

    /// <summary>Returns the owned compressed payload, without a frame. Called only above the configured threshold.</summary>
    protected abstract byte[] Compress(ReadOnlySpan<byte> payload);

    /// <summary>Tries to compress into bounded scratch storage. Returns false when the result does not fit.</summary>
    /// <remarks>The destination is shorter than the input because only smaller results are stored.
    /// The default implementation allocates through Compress and copies its result; override to avoid that allocation.
    /// Implementations must not retain either span. On success, bytesWritten must describe initialized output bytes.</remarks>
    protected virtual bool TryCompress(ReadOnlySpan<byte> payload, Span<byte> destination, out int bytesWritten)
    {
        var compressed = Compress(payload);
        bytesWritten = 0;

        if (compressed.Length > destination.Length)
        {
            return false;
        }

        compressed.CopyTo(destination);
        bytesWritten = compressed.Length;
        return true;
    }

    /// <summary>Fills the entire bounded destination or throws InvalidDataException for malformed data or a length mismatch.</summary>
    protected abstract void Decompress(ReadOnlySpan<byte> payload, Span<byte> destination);

    private static void WriteChecksum(ReadOnlySpan<byte> payload, Span<byte> destination, byte version)
    {
        if (version == 2)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(destination, XxHash3.HashToUInt64(payload));
            return;
        }
        // stackalloc-audit[61a1d8bd3d0c869a]: init: SHA256.HashData writes the full 32-byte digest;
        // read: only hash[..8] is copied out; failure: a hashing exception propagates before the copy.
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(payload, hash);
        hash[..8].CopyTo(destination);
    }
}
