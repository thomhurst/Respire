using System.Threading.Channels;

namespace Respire.Tests.Networking;

/// <summary>
/// Scripted connection stream: records each requested read size and returns only the segments a test publishes.
/// A segment larger than the requested read fails the read, so a test can pin how much a receive asks for.
/// </summary>
internal sealed class ControlledReceiveStream : Stream
{
    private readonly Channel<byte[]> _segments = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<int> _reads = Channel.CreateUnbounded<int>();
    private readonly Channel<bool> _writes = Channel.CreateUnbounded<bool>();
    private long _writtenBytes;

    public void Publish(byte[] bytes) => _segments.Writer.TryWrite(bytes);

    public async Task<int> NextReadSizeAsync(CancellationToken token) => await _reads.Reader.ReadAsync(token);

    public async Task WaitForWrittenAsync(int count, CancellationToken token)
    {
        while (Interlocked.Read(ref _writtenBytes) < count)
        {
            await _writes.Reader.ReadAsync(token);
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _reads.Writer.TryWrite(buffer.Length);
        byte[] segment;

        try
        {
            segment = await _segments.Reader.ReadAsync(cancellationToken);
        }
        catch (ChannelClosedException) { return 0; }

        if (segment.Length > buffer.Length)
        {
            throw new InvalidOperationException("Controlled segment exceeds receive window.");
        }

        segment.CopyTo(buffer);
        return segment.Length;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Interlocked.Add(ref _writtenBytes, buffer.Length);
        _writes.Writer.TryWrite(true);
        return ValueTask.CompletedTask;
    }

    protected override void Dispose(bool disposing)
    {
        _segments.Writer.TryComplete();
        _reads.Writer.TryComplete();
        _writes.Writer.TryComplete();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;

    public override bool CanWrite => true;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException(); set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}
