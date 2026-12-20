using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using Respire.Compression;

namespace Respire.Serialization;

/// <summary>Opt-in codec framing beneath an existing typed-value serializer.</summary>
/// <remarks>Configure this as RespireOptions.Serializer. Existing primitive and raw-value fast paths
/// still bypass serialization. Both components must support concurrent calls. Codec output is owned.</remarks>
public sealed class RespireValueCodecSerializer : IRespireSerializer
{
    // One scratch writer per thread. A call detaches it while in use, so a nested call on the same
    // thread (an inner serializer that serializes through another decorator) gets its own writer.
    [ThreadStatic]
    private static PooledByteBufferWriter? s_scratch;

    private readonly IRespireSerializer _serializer;
    private readonly IRespireValueCodec _codec;
    private readonly RespireValueCodec? _framedCodec;

    /// <summary>Decorates the supplied serializer with the supplied codec without changing raw command arguments.</summary>
    public RespireValueCodecSerializer(IRespireSerializer serializer, IRespireValueCodec codec)
    {
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentNullException.ThrowIfNull(codec);
        _serializer = serializer;
        _codec = codec;
        _framedCodec = codec as RespireValueCodec;
    }

    /// <inheritdoc/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public void Serialize<T>(IBufferWriter<byte> destination, T value)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var buffer = RentScratch();

        try
        {
            _serializer.Serialize(buffer, value);
            _codec.Encode(buffer.WrittenSpan, destination);
        }
        finally
        {
            ReturnScratch(buffer);
        }
    }

    /// <inheritdoc/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public T? Deserialize<T>(ReadOnlySpan<byte> payload)
    {
        if (_framedCodec is not null && _framedCodec.TryGetUncompressedValue(payload, out var stored))
        {
            return _serializer.Deserialize<T>(stored);
        }

        var buffer = RentScratch();

        try
        {
            _codec.Decode(payload, buffer);
            return _serializer.Deserialize<T>(buffer.WrittenSpan);
        }
        finally
        {
            ReturnScratch(buffer);
        }
    }

    /// <inheritdoc/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public void Serialize(IBufferWriter<byte> destination, Type type, object? value)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(type);
        var buffer = RentScratch();

        try
        {
            _serializer.Serialize(buffer, type, value);
            _codec.Encode(buffer.WrittenSpan, destination);
        }
        finally
        {
            ReturnScratch(buffer);
        }
    }

    /// <inheritdoc/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public object? Deserialize(Type type, ReadOnlySpan<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(type);

        if (_framedCodec is not null && _framedCodec.TryGetUncompressedValue(payload, out var stored))
        {
            return _serializer.Deserialize(type, stored);
        }

        var buffer = RentScratch();

        try
        {
            _codec.Decode(payload, buffer);
            return _serializer.Deserialize(type, buffer.WrittenSpan);
        }
        finally
        {
            ReturnScratch(buffer);
        }
    }

    private static PooledByteBufferWriter RentScratch()
    {
        var buffer = s_scratch ?? new PooledByteBufferWriter();
        s_scratch = null;
        return buffer;
    }

    private static void ReturnScratch(PooledByteBufferWriter buffer)
    {
        // Reset clears and returns the entire rental, including uncommitted writes left by a failed call.
        buffer.Reset();
        s_scratch ??= buffer;
    }
}
