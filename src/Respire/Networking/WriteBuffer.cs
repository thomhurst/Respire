using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Net.Sockets;
using System.Diagnostics;
using Respire.Commands;

namespace Respire.Networking;

/// <summary>
/// A growable byte buffer over a rented array, used as one half of the connection's
/// double-buffered write coalescing scheme. Not thread-safe; the connection's write gate
/// serializes producers, and the flush loop owns a buffer exclusively while sending it.
/// </summary>
internal sealed class WriteBuffer
{
    private readonly int _initialCapacity;
    private byte[] _array;
    private int _count;
    // GC-owned storage on the Pinned Object Heap, retained for the buffer's lifetime. Growth
    // moves to pooled unpinned arrays, so a spike never pins a large array permanently.
    private byte[]? _pinnedArray;
    private OversizedBufferTrim _trim;
    private TaskCompletionSource? _writeCompletion;
    private List<BorrowedPayload>? _borrowedPayloads;
    private List<ArraySegment<byte>>? _sendSegments;
    private GatheredSocketSend? _gatheredSend;

    private readonly record struct BorrowedPayload(int Offset, ArraySegment<byte> Payload, GatheredSetWriteLease Lease);

    internal bool HasBorrowedPayloads => _borrowedPayloads is { Count: > 0 };

    internal ValueTask<int> SendSegmentsAsync(Socket socket, List<ArraySegment<byte>> segments)
        => (_gatheredSend ??= new()).SendAsync(socket, segments);

    // Bound descriptor retention and syscall vector size independently of the command limit.
    internal bool PrepareBorrowedPayload()
    {
        var payloads = _borrowedPayloads ??= new(4);

        if (payloads.Count == 256)
        {
            return false;
        }

        payloads.EnsureCapacity(payloads.Count + 1);
        return true;
    }

    internal void AddBorrowedPayload(int offset, ArraySegment<byte> payload, GatheredSetWriteLease lease)
    {
        lease.RetainWrite();
        _borrowedPayloads!.Add(new(offset, payload, lease));
    }

    /// <summary>Builds at most sixteen ordered buffers; the sender alone advances this cursor.</summary>
    internal List<ArraySegment<byte>> GetSendSegments(ref int part)
    {
        Debug.Assert(HasBorrowedPayloads, "Gathered segments require accepted borrowed payloads.");

#if DEBUG
        if (_writerGuard.HasUnpublishedBytes)
        {
            throw new InvalidOperationException("Complete or roll back the RESP writer before consuming its buffer.");
        }

#endif
        var segments = _sendSegments ??= new(16);
        segments.Clear();
        var payloads = _borrowedPayloads!;

        while (part <= payloads.Count * 2 && segments.Count < 16)
        {
            var index = part / 2;
            ArraySegment<byte> segment;

            if ((part & 1) != 0)
            {
                segment = payloads[index].Payload;
            }
            else
            {
                var start = index == 0 ? 0 : payloads[index - 1].Offset;
                var end = index == payloads.Count ? _count : payloads[index].Offset;
                segment = new(_array, start, end - start);
            }

            part++;

            if (segment.Count != 0)
            {
                segments.Add(segment);
            }
        }

        return segments;
    }

    /// <summary>Consumes actual socket progress without losing an unsent suffix of any segment.</summary>
    internal static void ConsumeSentSegments(List<ArraySegment<byte>> segments, int sent)
    {
        var consumed = 0;

        while (consumed < segments.Count && sent >= segments[consumed].Count)
        {
            sent -= segments[consumed].Count;
            consumed++;
        }

        segments.RemoveRange(0, consumed);

        if (sent != 0)
        {
            Debug.Assert(segments.Count != 0, "Socket progress cannot exceed the offered segment bytes.");
            var first = segments[0];
            segments[0] = new(first.Array!, first.Offset + sent, first.Count - sent);
        }
    }

    private void ReleaseBorrowedPayloads()
    {
        _sendSegments?.Clear();

        if (_borrowedPayloads is not { } payloads)
        {
            return;
        }

        for (var index = 0; index < payloads.Count; index++)
        {
            var lease = payloads[index].Lease;
            payloads[index] = default;
            lease.ReleaseWrite();
        }

        payloads.Clear();
    }
#if DEBUG
    private WriterGuard _writerGuard;

    internal long BeginWriter() => _writerGuard.Begin();

    internal long WriterMutationVersion => _writerGuard.Version;

    internal void ValidateWriter(long sequence, long version, bool publishing)
        => _writerGuard.Validate(sequence, version, publishing);

    internal void MarkWriterUnpublished(long sequence) => _writerGuard.MarkUnpublished(sequence);

    internal void MarkWriterPublished() => _writerGuard.MarkPublished();

    // Keep the helper itself out of Release metadata as well as removing its callers.
    private void InvalidateWriters() => _writerGuard.Invalidate();
#endif

    /// <param name="initialCapacity">Capacity that the buffer returns to after a transient spike.</param>
    /// <param name="pinned">
    /// Pre-pin the retained storage so a Windows socket send skips allocating a native pin handle
    /// on every batch. Use it only for buffers sent directly on a socket.
    /// </param>
    public WriteBuffer(int initialCapacity, bool pinned = false)
    {
        _initialCapacity = initialCapacity;
        _array = pinned
            ? _pinnedArray = GC.AllocateUninitializedArray<byte>(initialCapacity, pinned: true)
            : RespirePools.WriteBuffers.Rent(initialCapacity);
    }

    /// <summary>Bytes in this buffer's owned array; gathered payloads have separate storage.</summary>
    public int Count => _count;

    /// <summary><see cref="Count"/> read without the write gate, for a lock-free emptiness check.</summary>
    public int VolatileCount => Volatile.Read(ref _count);

    public int Capacity => _array.Length;

    public ReadOnlyMemory<byte> WrittenMemory
    {
        get
        {
#if DEBUG
            AssertWrittenBytesReadable();
#endif
            // A pinned array alone is insufficient: ordinary AsMemory still allocates a native
            // GCHandle in Memory.Pin. The pre-pinned flag survives every Memory.Slice operation.
            return ReferenceEquals(_array, _pinnedArray)
                ? MemoryMarshal.CreateFromPinnedArray(_array, 0, _count)
                : _array.AsMemory(0, _count);
        }
    }

    /// <summary>The written bytes as a span, for copies that do not need a <see cref="ReadOnlyMemory{T}"/>.</summary>
    public ReadOnlySpan<byte> WrittenSpan
    {
        get
        {
#if DEBUG
            AssertWrittenBytesReadable();
#endif
            return new ReadOnlySpan<byte>(_array, 0, _count);
        }
    }

#if DEBUG
    private void AssertWrittenBytesReadable()
    {
        if (HasBorrowedPayloads)
        {
            throw new InvalidOperationException("Gathered payloads require the ordered send segments.");
        }

        if (_writerGuard.HasUnpublishedBytes)
        {
            throw new InvalidOperationException("Complete or roll back the RESP writer before consuming its buffer.");
        }
    }
#endif

    public Task WriteCompletion
        => (_writeCompletion ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Append(ReadOnlySpan<byte> bytes)
    {
        bytes.CopyTo(GetSpan(bytes.Length));
        _count += bytes.Length;
#if DEBUG
        InvalidateWriters();
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> GetSpan(int sizeHint)
    {
        if (_array.Length - _count < sizeHint)
        {
            Grow(sizeHint);
        }

        return _array.AsSpan(_count);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Advance(int count)
    {
        _count += count;
#if DEBUG
        InvalidateWriters();
#endif
    }

    /// <summary>Reserves a frame for rewriting while retaining bytes written beyond the committed count.</summary>
    /// <remarks>
    /// The returned span aliases the current buffer array. Consume it before another reservation
    /// that can grow the buffer, or before disposing the buffer; growth can return that array to the pool.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> GetSpanForRewrite(int position, int uncommittedLength, int frameLength)
    {
#if DEBUG
        var unpublished = _writerGuard.HasUnpublishedBytes;
#endif
        // Growth copies only committed bytes. Include the unpublished suffix before
        // reserving, then reacquire the span after the old array can return to the pool.
        Advance(uncommittedLength);

        try
        {
            GetSpan(checked(position + frameLength - _count));
        }
        finally
        {
            TruncateTo(position);
#if DEBUG
            // Internal growth preserves unpublished bytes rather than abandoning the writer.
            _writerGuard.RestoreUnpublished(unpublished);
#endif
        }

        return GetSpan(frameLength);
    }

    public void Reset()
    {
        // Serialization scratch resets per command and never borrows payloads.
        if (_borrowedPayloads is not null)
        {
            ReleaseBorrowedPayloads();
        }

        _count = 0;
#if DEBUG
        _writerGuard.MarkPublished();
        InvalidateWriters();
#endif
    }

    public void CompleteWrite()
    {
        ReleaseBorrowedPayloads();

        // Keep the unconditional exchange: its full fence orders the flush loop's earlier
        // _sending = false store before this read. DrainBufferedWritesAsync creates the
        // completion, fences, then re-reads _sending; a plain read here could miss that
        // waiter while the producer still sees _sending set, leaving the waiter parked.
        Interlocked.Exchange(ref _writeCompletion, null)?.TrySetResult();
    }

    /// <summary>
    /// Completes a sent buffer's waiters and readies it for reuse. Only the flush loop calls this,
    /// while it still owns the buffer, so storage left by a transient spike can be released.
    /// </summary>
    public void CompleteFlush()
    {
        CompleteWrite();
        var flushed = _count;
        _count = 0;

#if DEBUG
        _writerGuard.MarkPublished();
        InvalidateWriters();
#endif

        if (_pinnedArray is null
            ? OversizedBufferTrim.IsOversized(_array.Length, _initialCapacity)
            : !ReferenceEquals(_array, _pinnedArray))
        {
            TrimAfterFlush(flushed);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TrimAfterFlush(int flushed)
    {
        if (!_trim.ShouldTrim(flushed, _initialCapacity))
        {
            return;
        }

        var oversized = _array;
        _array = _pinnedArray ?? RespirePools.WriteBuffers.Rent(_initialCapacity);
        RespirePools.WriteBuffers.Return(oversized);
#if DEBUG
        InvalidateWriters();
#endif
    }

    public void FailWrite(Exception exception)
    {
        ReleaseBorrowedPayloads();
        var completion = Interlocked.Exchange(ref _writeCompletion, null);

        if (completion is not null && completion.TrySetException(exception))
        {
            // Waiters can cancel while the flush loop still owns the write. Observe the
            // late fault here so it remains available to waiters even if none await it.
            _ = completion.Task.Exception;
        }
    }

    /// <summary>Truncates back to a marked position (used to undo a partially written command).</summary>
    public void TruncateTo(int position)
    {
        _count = position;
#if DEBUG
        _writerGuard.MarkPublished();
        InvalidateWriters();
#endif
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow(int sizeHint)
    {
        var required = (long)_count + sizeHint;
        var newSize = (int)Math.Min(Math.Max((long)_array.Length * 2, required), Array.MaxLength);

        if (newSize < required)
        {
            throw new InvalidOperationException("Cannot grow write buffer: maximum size reached.");
        }

        var newArray = RespirePools.WriteBuffers.Rent(newSize);
        _array.AsSpan(0, _count).CopyTo(newArray);

        // The retained pinned array is GC-owned and must never enter the unpinned pool.
        if (!ReferenceEquals(_array, _pinnedArray))
        {
            RespirePools.WriteBuffers.Return(_array);
        }

        _array = newArray;
#if DEBUG
        InvalidateWriters();
#endif
    }

    public void Release()
    {
        ReleaseBorrowedPayloads();
        _gatheredSend?.Dispose();
        _gatheredSend = null;
        var array = _array;
        var pooled = !ReferenceEquals(array, _pinnedArray);
        _array = [];
        _pinnedArray = null;
        _count = 0;

#if DEBUG
        _writerGuard.MarkPublished();
        InvalidateWriters();

#endif
        if (pooled && array.Length > 0)
        {
            RespirePools.WriteBuffers.Return(array);
        }
    }

#if DEBUG
    // The connection's write gate serializes this state. A writer may publish only its
    // unfinished bytes; publishing, discarding, or replacing storage invalidates aliases.
    private struct WriterGuard
    {
        private bool _hasUnpublishedBytes;
        private long _nextSequence;
        private long _unpublishedSequence;
        private long _version;

        internal readonly bool HasUnpublishedBytes => _hasUnpublishedBytes;

        internal readonly long Version => _version;

        internal long Begin()
        {
            if (_hasUnpublishedBytes)
            {
                throw new InvalidOperationException("A previous RESP writer left unfinished bytes. Complete it, or roll back with TruncateTo or Reset, before creating another writer.");
            }

            return _nextSequence = unchecked(_nextSequence + 1);
        }

        internal readonly void Validate(long sequence, long version, bool publishing)
        {
            if (version != _version)
            {
                throw new InvalidOperationException("The RESP writer's cached span was invalidated by buffer mutation.");
            }

            if (_hasUnpublishedBytes && _unpublishedSequence != sequence)
            {
                throw new InvalidOperationException(publishing
                    ? "Only the owning RESP writer can publish its unfinished bytes."
                    : "Only the owning RESP writer can change its unfinished bytes.");
            }
        }

        internal void MarkUnpublished(long sequence)
        {
            _unpublishedSequence = sequence;
            _hasUnpublishedBytes = true;
        }

        internal void MarkPublished() => _hasUnpublishedBytes = false;

        internal void RestoreUnpublished(bool unpublished) => _hasUnpublishedBytes = unpublished;

        internal void Invalidate() => _version++;
    }
#endif
}
