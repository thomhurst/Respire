using System.Buffers;

namespace Respire.Serialization;

// Per-operation scratch storage. Serializers and failed decoders can leave sensitive bytes beyond
// WrittenCount, so every byte this writer has exposed through GetSpan or GetMemory is cleared before
// the rental is reused or returned. Spans are capped so the exposed range tracks the payload size
// instead of the rental size, which keeps clearing cheap when a small payload reuses a large rental.
internal sealed class PooledByteBufferWriter(ArrayPool<byte>? pool = null, int retainLimit = 0)
    : IBufferWriter<byte>, IDisposable
{
    private const int MinimumGrowth = 256;

    private readonly ArrayPool<byte> _pool = pool ?? ArrayPool<byte>.Shared;
    private byte[] _buffer = [];
    private int _written;
    private int _exposed;
    private bool _disposed;

    internal ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

    internal ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _written);

    internal int WrittenCount => _written;

    internal int Capacity => _buffer.Length;

    public void Advance(int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        if (count > _exposed - _written)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        _written += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        // Expose can replace _buffer, so read the field only after it returns.
        var length = Expose(sizeHint);
        return _buffer.AsMemory(_written, length);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        var length = Expose(sizeHint);
        return _buffer.AsSpan(_written, length);
    }

    // Returns the length to hand out from _written and records it as exposed. The length is at least
    // the hint and grows with the payload, so large writes still need few calls.
    private int Expose(int sizeHint)
    {
        EnsureCapacity(sizeHint);
        var length = Math.Min(_buffer.Length - _written, Math.Max(Math.Max(sizeHint, MinimumGrowth), _written));
        _exposed = Math.Max(_exposed, _written + length);
        return length;
    }

    private void EnsureCapacity(int sizeHint)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        sizeHint = Math.Max(1, sizeHint);

        if (sizeHint <= _buffer.Length - _written)
        {
            return;
        }

        var required = checked(_written + sizeHint);
        var capacity = (int)Math.Min(Array.MaxLength, Math.Max((long)required, Math.Max(MinimumGrowth, (long)_buffer.Length * 2)));

        if (capacity < required)
        {
            throw new OutOfMemoryException();
        }

        var replacement = _pool.Rent(capacity);
        WrittenSpan.CopyTo(replacement);
        ReturnBuffer();
        _buffer = replacement;
        _exposed = _written;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        ClearExposed();
        ReturnBuffer();
        _buffer = [];
        _written = 0;
        _disposed = true;
    }

    /// <summary>Clears every exposed byte and keeps the rental when it fits the retain limit.</summary>
    internal void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ClearExposed();

        if (_buffer.Length > retainLimit)
        {
            ReturnBuffer();
            _buffer = [];
        }

        _written = 0;
    }

    /// <summary>
    /// Transfers the rental to the caller, which must clear <paramref name="clearLength"/> bytes and
    /// return the array to this writer's pool. The writer starts again with no rental.
    /// </summary>
    internal byte[] Detach(out int written, out int clearLength)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var buffer = _buffer;
        written = _written;
        clearLength = _exposed;
        _buffer = [];
        _written = 0;
        _exposed = 0;
        return buffer;
    }

    /// <summary>Clears and returns a rental that <see cref="Detach"/> transferred from a shared-pool writer.</summary>
    internal static void ReturnDetached(byte[] buffer, int clearLength)
    {
        buffer.AsSpan(0, clearLength).Clear();
        ArrayPool<byte>.Shared.Return(buffer);
    }

    private void ClearExposed()
    {
        _buffer.AsSpan(0, _exposed).Clear();
        _exposed = 0;
    }

    // Bytes beyond the exposed range were never handed to a serializer, so they need no clearing.
    private void ReturnBuffer()
    {
        if (_buffer.Length != 0)
        {
            _buffer.AsSpan(0, _exposed).Clear();
            _pool.Return(_buffer);
        }
    }
}
