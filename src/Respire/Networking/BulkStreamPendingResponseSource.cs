using System.Diagnostics;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using Respire.Internal;
using Respire.Protocol;

namespace Respire.Networking;

/// <summary>Completion source for a GET reply whose bulk payload is consumed as a stream.</summary>
internal sealed class BulkStreamPendingResponseSource : PendingResponse, IValueTaskSource<Stream?>
{
    private DeferredValueTaskSourceCore<Stream?> _core = new() { RunContinuationsAsynchronously = true };
    private readonly string? _commandName;
    private readonly int _prefixReplyCount;
    private readonly Action<Exception?>? _onFrameCompleted;
    private readonly Action? _onLifetimeCancelled;
    private readonly CancellationToken _streamCancellationToken;
    private CancellationTokenRegistration _streamCancellationRegistration;
    // Threading: the receive loop owns _replyIndex and _isMissing and publishes _prefixError,
    // _prefixReceived and _payload; deferred completion and Abort can observe them from other
    // threads, so those three (and the abort/completion errors) always use Volatile/Interlocked.
    private RespBulkPayloadPipe? _payload;
    private Exception? _prefixError;
    private Exception? _completionError;
    private Exception? _payloadAbortError;
    private int _prefixReceived;
    private int _replyIndex;
    private int _receivedReplyIndex;
    private bool _isMissing;

    internal BulkStreamPendingResponseSource(
        string? commandName, bool hasPrefixReply, Action<Exception?>? onFrameCompleted,
        CancellationToken streamCancellationToken = default, Action? onLifetimeCancelled = null)
        : this(commandName, hasPrefixReply ? 1 : 0, onFrameCompleted, streamCancellationToken, onLifetimeCancelled)
    {
    }

    internal BulkStreamPendingResponseSource(
        string? commandName, int prefixReplyCount, Action<Exception?>? onFrameCompleted,
        CancellationToken streamCancellationToken = default, Action? onLifetimeCancelled = null)
    {
        _commandName = commandName;
        _prefixReplyCount = prefixReplyCount;
        _onFrameCompleted = onFrameCompleted;
        _onLifetimeCancelled = onLifetimeCancelled;
        _streamCancellationToken = streamCancellationToken;
        PrepareForUse(prefixReplyCount + 1);

        if (streamCancellationToken.CanBeCanceled)
        {
            _streamCancellationRegistration = streamCancellationToken.UnsafeRegister(
                static (state, token) =>
                {
                    var source = (BulkStreamPendingResponseSource)state!;
                    var error = new OperationCanceledException(token);
                    source.AbortPayload(error);
                    source._onLifetimeCancelled?.Invoke();
                }, this);
        }
    }

    internal override string? CommandName => _commandName;

    internal int PrefixReplyCount => _prefixReplyCount;

    internal Action<Exception?>? OnFrameCompleted => _onFrameCompleted;

    internal CancellationToken StreamCancellationToken => _streamCancellationToken;

    internal ValueTask<Stream?> Task => new(this, _core.Version);

    internal bool IsFinalReply => Volatile.Read(ref _prefixReceived) >= _prefixReplyCount;

    internal bool HasStalledReader(TimeSpan idle)
        => Volatile.Read(ref _payload)?.HasStalledReader(idle) == true;

    internal bool CanStartStream => Volatile.Read(ref _prefixError) is null && !IsCompleted(State);

    internal void ObservePrefix(in RespValue result)
    {
        if (Volatile.Read(ref _prefixReceived) >= _prefixReplyCount)
        {
            return;
        }

        if (result.IsError)
        {
            Interlocked.CompareExchange(ref _prefixError, ResponseReader.ServerError(in result, _commandName, ErrorEndpoint), null);
        }

        Interlocked.Increment(ref _prefixReceived);
    }

    internal RespBulkPayloadPipe? BeginPayload()
    {
        if (Volatile.Read(ref _payloadAbortError) is { } abortError)
        {
            TrySetException(abortError);
            return null;
        }

        if (!CanStartStream)
        {
            return null;
        }

        // The stream keeps the token after the receive loop unregisters its abort callback.
        var payload = new RespBulkPayloadPipe(ErrorEndpoint, _streamCancellationToken);
        Volatile.Write(ref _payload, payload);

        if (Volatile.Read(ref _payloadAbortError) is { } lateAbort)
        {
            payload.Complete(lateAbort);
        }

        if (base.TrySetResult(default))
        {
            return payload;
        }

        Volatile.Write(ref _payload, null);
        payload.Dispose();
        return null;
    }

    internal void AbortPayload(Exception exception)
    {
        Interlocked.CompareExchange(ref _payloadAbortError, exception, null);
        Volatile.Read(ref _payload)?.CancelPendingOperations();
    }

    internal bool IsPayloadAborted => Volatile.Read(ref _payloadAbortError) is not null;

    internal void CompleteMissing()
    {
        DisposeStreamCancellationRegistration();

        if (Volatile.Read(ref _prefixError) is { } prefixError)
        {
            TrySetException(prefixError);
            _onFrameCompleted?.Invoke(Volatile.Read(ref _completionError) ?? prefixError);
            return;
        }

        _isMissing = true;
        base.TrySetResult(default);
        _onFrameCompleted?.Invoke(Volatile.Read(ref _completionError));
    }

    internal void CompleteDiscardedPayload()
    {
        DisposeStreamCancellationRegistration();

        if (Volatile.Read(ref _prefixError) is { } prefixError)
        {
            TrySetException(prefixError);
        }
    }

    internal override bool TryReserveResult()
        => _receivedReplyIndex++ < _prefixReplyCount || base.TryReserveResult();

    internal override bool PublishReservedResult(in RespValue result) => CompleteResult(in result, reserved: true);

    internal override void InvokeContinuation(bool runAsynchronously) => _core.InvokeContinuation(runAsynchronously);

    public override bool TrySetResult(in RespValue result) => CompleteResult(in result, reserved: false);

    private bool CompleteResult(in RespValue result, bool reserved)
    {
        if (_replyIndex++ < _prefixReplyCount)
        {
            if (IsCompleted(State))
            {
                result.Dispose();
                return !reserved;
            }

            if (result.IsError && Volatile.Read(ref _prefixError) is null)
            {
                Interlocked.CompareExchange(ref _prefixError, ResponseReader.ServerError(in result, _commandName, ErrorEndpoint), null);
            }

            result.Dispose();
            // A reserved prefix reply has no continuation to run; TrySetResult reports acceptance.
            return !reserved;
        }

        if (Volatile.Read(ref _prefixError) is { } prefixError)
        {
            RespireTelemetry.RecordDiscardedError(in result, _commandName, ErrorAttempts, ErrorEndpoint);
            result.Dispose();

            if (reserved)
            {
                DisposeStreamCancellationRegistration();
                return _core.PublishException(PrepareException(prefixError));
            }

            TrySetException(prefixError);
            return true;
        }

        return reserved ? base.PublishReservedResult(in result) : base.TrySetResult(in result);
    }

    protected override bool PublishResultCore(in RespValue result)
    {
        if (Volatile.Read(ref _payload) is { } payload)
        {
            return _core.PublishResult(payload.ReadStream);
        }

        if (_isMissing)
        {
            return _core.PublishResult(null);
        }

        if (result.Type == RespireDataType.Null)
        {
            result.Dispose();
            return _core.PublishResult(null);
        }

        if (result.IsError)
        {
            var exception = ResponseReader.ServerError(in result, _commandName, ErrorEndpoint);
            result.Dispose();
            return _core.PublishException(exception);
        }

        result.Dispose();
        return _core.PublishException(new RespireProtocolException(
            $"{_commandName ?? "GET"} expected a bulk string or null reply.")
        { Endpoint = ErrorEndpoint });
    }

    protected override void SetExceptionCore(Exception exception)
    {
        DisposeStreamCancellationRegistration();
        _core.SetException(exception);
    }

    internal void CompletePayload(Exception? exception)
    {
        // The abort reason explains why the socket stopped. A subsequent read may surface
        // SocketException or cancellation from that same abort; do not let it mask the cause.
        var completionError = Volatile.Read(ref _payloadAbortError) ?? exception;

        if (completionError is not null)
        {
            RespireException.PopulateEndpoint(completionError, ErrorEndpoint);
        }

        Volatile.Read(ref _payload)?.Complete(completionError);
        DisposeStreamCancellationRegistration();
        _onFrameCompleted?.Invoke(
            completionError ?? Volatile.Read(ref _completionError) ?? Volatile.Read(ref _prefixError));
    }

    protected override Exception PrepareException(Exception exception)
    {
        Interlocked.CompareExchange(ref _completionError, exception, null);
        return exception;
    }

    private void DisposeStreamCancellationRegistration()
    {
        _streamCancellationRegistration.Dispose();
        _streamCancellationRegistration = default;
    }

    Stream? IValueTaskSource<Stream?>.GetResult(short token)
    {
        try
        {
            return _core.GetResult(token);
        }
        finally
        {
            ReleaseCallerRef();
        }
    }

    ValueTaskSourceStatus IValueTaskSource<Stream?>.GetStatus(short token) => _core.GetStatus(token);

    void IValueTaskSource<Stream?>.OnCompleted(
        Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => _core.OnCompleted(continuation, state, token, flags);

    protected override void ResetAndReturn()
    {
        DisposeStreamCancellationRegistration();
        // Prefix errors retained before cancellation need an owner after both replies drain.
        if (_prefixError is { } prefixError && _completionError is { } completionError
            && !ReferenceEquals(prefixError, completionError))
        {
            RespireTelemetry.RecordError(prefixError, internallyHandled: true, ErrorAttempts, ErrorEndpoint);
        }
        // One-shot source. The caller and receive loop own its only references.
    }
}

/// <summary>Bounded bridge from the connection receive loop to one caller-owned stream.</summary>
internal sealed class RespBulkPayloadPipe : IDisposable
{
    /// <summary>Pipe segment size; each socket read fills up to one segment.</summary>
    internal const int SegmentSize = 16 * 1024;

    /// <summary>
    /// Smallest write window worth a socket read. A segment tail shorter than this is skipped
    /// for a fresh segment instead of issuing a tiny read.
    /// </summary>
    internal const int MinimumWriteSize = 4 * 1024;

    /// <summary>Unread bytes at which a flush waits for the reader.</summary>
    internal const int PauseWriterThreshold = 64 * 1024;

    /// <summary>Unread bytes at which a waiting flush resumes; also the batch size for buffered copies.</summary>
    internal const int ResumeWriterThreshold = 32 * 1024;

    // PipeOptions is immutable; one instance serves every streamed reply.
    private static readonly PipeOptions PayloadPipeOptions = new(
        pauseWriterThreshold: PauseWriterThreshold,
        resumeWriterThreshold: ResumeWriterThreshold,
        minimumSegmentSize: SegmentSize,
        useSynchronizationContext: false);

    private readonly Lock _flushGate = new();
    private readonly Pipe _pipe = new(PayloadPipeOptions);
    private readonly Stream _readStream;
    private readonly RespireEndpoint? _endpoint;
    private int _errorAttempts;
    private int _reportedReadError;
    private int _completed;
    private bool _flushCancelled;
    private long _lastReaderProgress = Stopwatch.GetTimestamp();

    internal RespBulkPayloadPipe(RespireEndpoint? endpoint = null, CancellationToken lifetimeCancellation = default)
    {
        _endpoint = endpoint;
        _readStream = new ProgressTrackingStream(_pipe.Reader.AsStream(leaveOpen: false), this, lifetimeCancellation);
    }

    internal Stream ReadStream => _readStream;

    internal static void SetErrorAttempts(Stream? stream, int attempts)
    {
        if (stream is ProgressTrackingStream tracked)
        {
            tracked.SetErrorAttempts(attempts);
        }
        else if (stream is CircuitCompletionStream guarded)
        {
            guarded.SetErrorAttempts(attempts);
        }
    }

    private void RecordReadError(Exception error, CancellationToken readCancellation = default)
    {
        // Invalid Stream API usage does not establish a failed Redis payload. A failed
        // payload can throw on every later read; report its caller boundary only once.
        if (error is ArgumentException or ObjectDisposedException or NotSupportedException)
        {
            return;
        }
        // Canceling one read does not terminate the payload; a later read may succeed or fail.
        if (error is OperationCanceledException cancelled && readCancellation.IsCancellationRequested
            && cancelled.CancellationToken == readCancellation)
        {
            ErrorObservation.FinishFinal(default, error, retryAttempts: _errorAttempts, endpoint: _endpoint);
            return;
        }

        if (Interlocked.Exchange(ref _reportedReadError, 1) == 0)
        {
            ErrorObservation.FinishFinal(default, error, retryAttempts: _errorAttempts, endpoint: _endpoint);
        }
    }

    internal Memory<byte> GetMemory(int sizeHint) => _pipe.Writer.GetMemory(sizeHint);

    internal void Advance(int count) => _pipe.Writer.Advance(count);

    internal ValueTask<FlushResult> FlushAsync()
    {
        lock (_flushGate)
        {
            return _flushCancelled
                ? ValueTask.FromResult(new FlushResult(isCanceled: true, isCompleted: false))
                : _pipe.Writer.FlushAsync();
        }
    }

    internal void Complete(Exception? exception = null)
    {
        lock (_flushGate)
        {
            if (_completed != 0)
            {
                return;
            }

            _completed = 1;
            _pipe.Writer.Complete(exception);
        }
    }

    internal void CancelPendingOperations()
    {
        lock (_flushGate)
        {
            if (_completed != 0)
            {
                return;
            }

            _flushCancelled = true;
            _pipe.Writer.CancelPendingFlush();
            _pipe.Reader.CancelPendingRead();
        }
    }

    internal bool HasStalledReader(TimeSpan idle)
        => Stopwatch.GetElapsedTime(Volatile.Read(ref _lastReaderProgress)) >= idle;

    private void MarkReaderProgress() => Volatile.Write(ref _lastReaderProgress, Stopwatch.GetTimestamp());

    public void Dispose()
    {
        Complete();
        _readStream.Dispose();
    }

    private sealed class ProgressTrackingStream(
        Stream inner, RespBulkPayloadPipe owner, CancellationToken lifetimeCancellation) : Stream
    {
        internal void SetErrorAttempts(int attempts) => owner._errorAttempts = attempts;

        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => inner.CanWrite;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position; set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => inner.WriteAsync(buffer, offset, count, cancellationToken);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.WriteAsync(buffer, cancellationToken);

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            try
            {
                lifetimeCancellation.ThrowIfCancellationRequested();
                return RecordProgress(inner.Read(buffer));
            }
            catch (Exception error)
            {
                ObserveReadFailure(error);
                throw;
            }
        }

        public override int ReadByte()
        {
            // stackalloc-audit[c7938ed77f481979]: init: a successful one-byte read writes buffer[0];
            // read: buffer[0] is read only when Read returns a byte;
            // failure: EOF returns -1 and exceptions propagate before buffer[0] is read.
            Span<byte> buffer = stackalloc byte[1];
            return Read(buffer) == 0 ? -1 : buffer[0];
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ValueTask<int> read;

            try
            {
                lifetimeCancellation.ThrowIfCancellationRequested();
                read = inner.ReadAsync(buffer, cancellationToken);

                if (read.IsCompletedSuccessfully)
                {
                    return new(RecordProgress(read.Result));
                }
            }
            catch (Exception error)
            {
                ObserveReadFailure(error, cancellationToken);
                throw;
            }

            return ReadSlowAsync(read, cancellationToken);
        }

#if NET
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        [RuntimeAsyncMethodGeneration(false)]
#endif
        private async ValueTask<int> ReadSlowAsync(ValueTask<int> read, CancellationToken cancellationToken)
        {
            try
            {
                return RecordProgress(await read.ConfigureAwait(false));
            }
            catch (Exception error)
            {
                ObserveReadFailure(error, cancellationToken);
                throw;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private int RecordProgress(int read)
        {
            // A read can resume as the producer finishes the frame or cancels its pipe wait.
            lifetimeCancellation.ThrowIfCancellationRequested();

            if (read > 0)
            {
                owner.MarkReaderProgress();
            }

            return read;
        }

        private void ObserveReadFailure(Exception error, CancellationToken readCancellation = default)
        {
            if (error is OperationCanceledException cancellation && lifetimeCancellation.IsCancellationRequested)
            {
                // CancelPendingRead wakes the reader with a tokenless exception.
                if (cancellation.CancellationToken != lifetimeCancellation)
                {
                    var lifetimeError = new OperationCanceledException(lifetimeCancellation);
                    owner.RecordReadError(lifetimeError);
                    throw lifetimeError;
                }

                readCancellation = default;
            }

            owner.RecordReadError(error, readCancellation);
        }
    }
}
