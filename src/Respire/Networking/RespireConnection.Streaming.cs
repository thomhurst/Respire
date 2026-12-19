using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;

namespace Respire.Networking;

// Streamed command write path (#645). A streamed SET owns the connection's write path for its
// whole RESP frame: the header, the payload in bounded chunks, then the terminator and options.
// Ordinary producers back off while _streamingActive is set (TryEnqueue, TryEnqueueDirect and the
// retirement drain all check it), and any failure after the header is queued but before the
// frame reaches the socket aborts the connection, so no other bytes can follow a partial frame.
internal sealed partial class RespireConnection
{
    internal bool IsStreamingWriteActive
    {
        get
        {
            lock (_writeGate)
            {
                return _streamingActive;
            }
        }
    }

    /// <summary>
    /// Payload bytes copied into the write buffer per flush. Bounds write-buffer growth for any
    /// payload size; the docs describe uploads as being sent in chunks of this size.
    /// </summary>
    internal const int StreamChunkSize = 32 * 1024;

    private enum StreamedSetPhase
    {
        /// <summary>Nothing written: the request and the caller's source are untouched and retryable.</summary>
        NotStarted,

        /// <summary>ASKING may be on the wire without the SET that consumes its one-shot state.</summary>
        AskingQueued,

        /// <summary>ASKING succeeded; abort if SET cannot follow on this same connection.</summary>
        AskingAccepted,

        /// <summary>
        /// Reading the first chunk of a stream source before the header is queued. Nothing is on the
        /// wire, so a failure (including early EOF) reclaims the request without closing the
        /// connection. A retirement rejection is retryable only when every completed source read
        /// reported its byte count; the known consumed chunk is then restored for the replacement.
        /// </summary>
        ReadingFirstChunk,

        /// <summary>The frame is open on the wire; a failure must abort the connection.</summary>
        HeaderQueued,

        /// <summary>The terminator is queued and the reply published, but the frame is not yet written.</summary>
        ResponseQueued,

        /// <summary>The complete frame is on the socket; cancellation only abandons the reply wait.</summary>
        FrameWritten,
    }

    // Cancellation callbacks registered by a caller's stream are user code; they may throw or
    // block. CancelAsync runs them off this thread, and any fault is observed here.
    private static void ObserveCancellationCallbacks(Task? callbacks)
    {
        if (callbacks is { IsFaulted: true })
        {
            _ = callbacks.Exception;
        }
        else if (callbacks is not null)
        {
            _ = callbacks.ContinueWith(static completed => _ = completed.Exception,
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private ValueTask<RespValue> SendStreamingAsync<TCommand>(
        in TCommand command, CancellationToken cancellationToken, CommandDeadline commandDeadline,
        DedicatedStreamRoute streamingRoute, bool throwOnError, int errorAttempts,
        CommandWriteObservation? writeObservation = null)
        where TCommand : struct, IRespCommand
        => command is StreamedSetCommand streamedSet
            ? SendStreamedSetAsync(streamedSet, cancellationToken, commandDeadline,
                streamingRoute: streamingRoute, errorAttempts: errorAttempts,
                writeObservation: writeObservation, throwOnError: throwOnError)
            : throw new NotSupportedException(
                $"Streaming command {typeof(TCommand).Name} has no connection write path.");

    internal ValueTask<RespValue> SendAskingStreamedSetAsync(
        in ProtocolCommand<RawCommand> asking, StreamedSetCommand command, CancellationToken cancellationToken,
        CommandDeadline commandDeadline, DedicatedStreamRoute streamingRoute, int errorAttempts)
        => SendStreamedSetAsync(command, cancellationToken, commandDeadline, streamingRoute, asking, errorAttempts);

#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<RespValue> SendStreamedSetAsync(
        StreamedSetCommand command, CancellationToken cancellationToken, CommandDeadline deadline,
        DedicatedStreamRoute streamingRoute, ProtocolCommand<RawCommand>? prelude = null, int errorAttempts = 0,
        CommandWriteObservation? writeObservation = null, bool throwOnError = true)
    {
        _cacheMutationAdmission?.ValidateDispatchAdmission(in command);

        if (prelude is { } dispatchPrelude)
        {
            _cacheMutationAdmission?.ValidateDispatchAdmission(in dispatchPrelude);
        }

        using var timeoutCancellation = deadline.IsSet
            ? new StreamDeadlineCancellation(this, deadline)
            : null;
        timeoutCancellation?.Start();
        // Streamed SETs are rare and large, so one linked source per call is cheap. It observes the
        // caller, the command deadline and a connection abort; the reply is not yet published to
        // _inflight while the frame is written, so nothing else could complete this call.
        using var linkedCancellation = timeoutCancellation is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closedCancellation.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, timeoutCancellation.Token, _closedCancellation.Token);
        var effectiveCancellation = linkedCancellation.Token;

        try
        {
            await WaitForStreamingGateAsync(effectiveCancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (TranslateStreamedSetCancellation(
            error, cancellationToken, timeoutCancellation, StreamedSetPhase.NotStarted) is { } translated)
        {
            // A deadline here means another streamed SET held the frame for the whole timeout.
            // Caller cancellation here never reached the socket, like an in-flight capacity wait.
            throw translated is OperationCanceledException cancelled and not RespireCommandNotSubmittedException
                ? new RespireCommandNotSubmittedException(cancelled) : translated;
        }

        PendingResponseSource source;

        try
        {
            source = _sourcePool.Rent(throwOnError, commandName: "SET");
            source.ErrorAttempts = errorAttempts;
            source.ErrorEndpoint = new(Host, Port);
        }
        catch
        {
            _streamingGate.Release();
            throw;
        }

        var phase = StreamedSetPhase.NotStarted;
        var ownsWritePath = false;
        StreamPayloadReader? payloadReader = null;
        ReadOnlyMemory<byte> firstChunk = default;
        Task<ReadOnlyMemory<byte>>? firstChunkRead = null;

        try
        {
            source.BindMutationFence(command.GetMutationFence());
            // Respect the credential-renewal fence like ordinary commands: AUTH must be admitted
            // and acknowledged before a (potentially long) upload takes the wire.
            await WaitForStreamingAdmissionAsync(static connection =>
            {
                if (connection._credentialRenewalPending)
                {
                    return false;
                }

                connection._streamingActive = true;
                return true;
            }, effectiveCancellation).ConfigureAwait(false);
            ownsWritePath = true;

            await DrainBufferedWritesAsync(effectiveCancellation).ConfigureAwait(false);
            await WaitForStreamingAdmissionAsync(
                static connection => connection._inflight.Capacity - connection._inflight.Count > 0,
                effectiveCancellation).ConfigureAwait(false);
            source.Deadline = deadline;

            if (command.SourceStream is { } stream && command.Length > 0)
            {
                // Read the first chunk before the header goes out. A source that fails, is
                // cancelled or ends within it (the common short-stream mistake) then surfaces as a
                // plain exception without closing the shared connection. Only later failures,
                // after the frame is open on the wire, have to abort it.
                payloadReader = new StreamPayloadReader(stream, command.Length, _streamPayloadPool);
                phase = StreamedSetPhase.ReadingFirstChunk;
                firstChunkRead = payloadReader.StartRead(effectiveCancellation);

                try
                {
                    firstChunk = await firstChunkRead.WaitAsync(effectiveCancellation).ConfigureAwait(false);
                }
                catch
                {
                    ObserveStreamReadFailure(firstChunkRead);
                    throw;
                }
            }
            // A source that ignored the token can complete its read after the caller, the deadline
            // or an abort cancelled it (WaitAsync returns an already-completed read). Nothing is on
            // the wire yet, so fail here instead of queueing an expired header that a later wait
            // would have to abort the connection for.
            timeoutCancellation?.ThrowIfDue();
            effectiveCancellation.ThrowIfCancellationRequested();

            if (!streamingRoute.IsCurrent())
            {
                throw new RespireConnectionRetiredException(Host, Port);
            }

            if (prelude is { } prefix)
            {
                phase = StreamedSetPhase.AskingQueued;

                try
                {
                    using var askingResponse = await AppendStreamingPreludeAsync(
                        prefix, effectiveCancellation, deadline, errorAttempts, writeObservation).ConfigureAwait(false);
                }
                catch (RespireServerException)
                {
                    // The rejected prelude did not arm ASKING on this connection.
                    phase = StreamedSetPhase.NotStarted;
                    throw;
                }

                phase = StreamedSetPhase.AskingAccepted;
                // The ASKING round trip can complete as the caller or deadline is cancelled.
                // Check again before the SET header is queued so that write cannot start late.
                timeoutCancellation?.ThrowIfDue();
                effectiveCancellation.ThrowIfCancellationRequested();

                if (!streamingRoute.IsCurrent())
                {
                    throw new RespireConnectionRetiredException(Host, Port);
                }
            }

            // Retirement (local or cluster generation) rejects the upload until its header is
            // queued, exactly like an ordinary command that was not yet enqueued. The catch below
            // restores a consumed first chunk so the router's retry sends the whole value to the
            // replacement connection instead of the retiring (possibly demoted) node.
            // The header leaves with the first payload chunk, and with the trailer as well when that
            // chunk is the whole payload, so a small upload is one flush instead of three.
            var firstPayload = GetFirstStreamedPayload(command, payloadReader, firstChunk, out var completesFrame);
            var requestWriteStart = 0L;
            var write = AppendStreamingFrame(command, includeStart: true, in firstPayload,
                completesFrame ? source : null, ref requestWriteStart, out var startedBatch, writeObservation,
                completionCancellation: effectiveCancellation, completionDeadline: timeoutCancellation);

            if (!completesFrame)
            {
                phase = StreamedSetPhase.HeaderQueued;
                ScheduleFlush(startedBatch);
                // A peer that stops reading stalls the socket write; every wait is bounded by the
                // caller, the deadline and connection abort so the failure path can close the
                // partial frame. The final chunk is left unwritten so it can carry the trailer.
                await WriteStreamedPayloadAsync(command, payloadReader, write, effectiveCancellation)
                    .ConfigureAwait(false);
                // The final fill and socket write can finish before a delayed timer callback runs.
                // Recheck the absolute deadline before completing the frame and accepting a reply.
                timeoutCancellation?.ThrowIfDue();
                effectiveCancellation.ThrowIfCancellationRequested();
                var finalPayload = GetFinalStreamedPayload(command, payloadReader);
                write = AppendStreamingFrame(command, includeStart: false, in finalPayload, source,
                    ref requestWriteStart, out startedBatch, completionCancellation: effectiveCancellation,
                    completionDeadline: timeoutCancellation);
            }

            phase = StreamedSetPhase.ResponseQueued;
            source.RegisterCancellation(cancellationToken, this);
            ScheduleFlush(startedBatch);
            await WaitForFinalFrameWriteAsync(write, effectiveCancellation).ConfigureAwait(false);
            phase = StreamedSetPhase.FrameWritten;
        }
        catch (Exception error)
        {
            var failure = error;
            var translated = error is OperationCanceledException canceled
                ? TranslateStreamedSetCancellation(canceled, cancellationToken, timeoutCancellation, phase)
                : null;

            if (phase == StreamedSetPhase.ReadingFirstChunk
                && translated is RespireConnectionRetiredException
                && firstChunkRead is not null
                && !cancellationToken.IsCancellationRequested
                && timeoutCancellation?.IsCancellationRequested != true)
            {
                // Retirement may cancel the outer wait while any part of the fill still consumes
                // the source. Settle the whole fill before reading its state or replaying its prefix.
                using var retryReadCancellation = timeoutCancellation is null
                    ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                    : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCancellation.Token);

                try
                {
                    Exception? fillError = null;

                    try
                    {
                        firstChunk = await firstChunkRead.WaitAsync(retryReadCancellation.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (retryReadCancellation.IsCancellationRequested) { throw; }
                    catch (Exception readError) { fillError = readError; }

                    // Awaiting the task publishes the prefix and error. A canceled source operation
                    // has an unknown byte count; cancellation between successful reads is retryable.
                    if (payloadReader!.UnknownPositionReadError is { } unknownPositionError)
                    {
                        failure = unknownPositionError;
                        translated = unknownPositionError is OperationCanceledException unknownCancellation
                            ? ClosedDuringStreamedSet(unknownCancellation) : unknownPositionError;
                    }
                    else if (fillError is not null and not OperationCanceledException)
                    {
                        failure = fillError;
                        translated = fillError;
                    }
                    else
                    {
                        translated = TranslateStreamedSetCancellation(
                            error as OperationCanceledException ?? new OperationCanceledException(error.Message, error),
                            cancellationToken, timeoutCancellation, phase);
                    }
                }
                catch (OperationCanceledException retryCancellation) when (retryReadCancellation.IsCancellationRequested)
                {
                    failure = retryCancellation;
                    translated = TranslateStreamedSetCancellation(retryCancellation, cancellationToken, timeoutCancellation, phase);
                }
            }

            if ((phase is StreamedSetPhase.ReadingFirstChunk
                    or StreamedSetPhase.AskingQueued
                    or StreamedSetPhase.AskingAccepted)
                && (translated is RespireConnectionRetiredException
                    || error is RespireConnectionRetiredException && translated is null))
            {
                // ASKING may be accepted before AppendStreamingFrame observes retirement; the
                // payload prefix is still consumed and must lead the replacement upload.
                var consumed = !firstChunk.IsEmpty ? firstChunk : payloadReader?.ConsumedPrefix ?? default;

                if (!consumed.IsEmpty)
                {
                    command.RestoreSourcePrefixForRetry(consumed.Span);
                }
            }
            // The caller sees a translated exception, not the source's, so snapshot onto it here,
            // before the abort below changes the connection. An open frame is still being written.
            if (phase is StreamedSetPhase.HeaderQueued or StreamedSetPhase.ResponseQueued
                && translated is OperationCanceledException callerCancellation
                && cancellationToken.IsCancellationRequested
                && RespireTelemetry.Source.HasListeners())
            {
                RespireTelemetry.AttachCancellationDiagnostics(
                    callerCancellation, this, 0, 0, RespireCommandStage.Writing);
            }
            // One failure path for every phase: each exception type only decides what the caller
            // sees, while the abort-versus-reclaim decision depends on the phase alone.
            await FailStreamedSetAsync(source, phase, failure, translated is RespireTimeoutException)
                .ConfigureAwait(false);

            if (translated is null)
            {
                throw;
            }

            throw translated;
        }
        finally
        {
            // Returns the pooled chunk unless a cancelled read still owns it.
            payloadReader?.Dispose();

            if (ownsWritePath)
            {
                lock (_writeGate)
                {
                    _streamingActive = false;
                }

                _capacitySignal.Signal();
            }

            _streamingGate.Release();
        }

        return await source.Task.ConfigureAwait(false);
    }

    private async ValueTask<RespValue> AppendStreamingPreludeAsync<TCommand>(
        TCommand command, CancellationToken cancellationToken, CommandDeadline deadline, int errorAttempts,
        CommandWriteObservation? writeObservation = null)
        where TCommand : struct, IRespCommand
    {
        var source = _sourcePool.Rent(throwOnError: true, commandName: "ASKING");
        source.ErrorAttempts = errorAttempts;
        source.ErrorEndpoint = new(Host, Port);
        bool startedBatch;

        try
        {
            lock (_writeGate)
            {
                ThrowIfStreamingUnavailable(rejectRetired: true);

                var start = _gated.ActiveBuffer.Count;
                startedBatch = start == 0 && _inflight.Count == 0;

                try
                {
                    var writer = new RespWriter(_gated.ActiveBuffer, command.GetWriteSizeHint());
                    command.Write(ref writer);
                    writer.Complete();
                }
                catch
                {
                    _gated.ActiveBuffer.TruncateTo(start);
                    throw;
                }

                var writeStart = StampWritePosition(source, _gated.ActiveBuffer.Count - start);
                writeObservation?.RecordQueued(this, writeStart, _producerProgress.EnqueuedBytes);
                StampDeadline(source, deadline);
                // Streaming admission reserved a slot and blocks competing writers; keep the
                // checked enqueue as the single runtime guard for invariant violations.
                if (!_inflight.TryEnqueue(source, _producerProgress.EnqueuedBytes))
                {
                    _gated.ActiveBuffer.TruncateTo(start);
                    Volatile.Write(ref _producerProgress.EnqueuedBytes, writeStart);
                    throw new InvalidOperationException("No in-flight slot remained for the ASKING prelude.");
                }

                if (_responseTimeout is not null)
                {
                    _gated.ActiveReplyCount++;
                }
            }
        }
        catch
        {
            ReclaimUnpublished(source);
            throw;
        }

        source.RegisterCancellation(cancellationToken, this);
        ScheduleFlush(startedBatch);
        return await source.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Maps a cancellation of the linked token to what the caller should see: a closed connection,
    /// the command timeout, or the caller's own token. Returns <see langword="null"/> when the
    /// cancellation came from elsewhere and should propagate unchanged.
    /// </summary>
    /// <remarks>
    /// The classification reads the linked sources' own state, not the exception's token. A
    /// caller's <see cref="Stream"/> that observes the linked token may still throw an
    /// <see cref="OperationCanceledException"/> carrying <see cref="CancellationToken.None"/> or a
    /// token of its own, and that must not turn a close or timeout into a raw cancellation.
    /// Caller cancellation is checked first so the caller always sees its own token.
    /// </remarks>
    private Exception? TranslateStreamedSetCancellation(
        OperationCanceledException error,
        CancellationToken callerToken,
        StreamDeadlineCancellation? timeoutCancellation,
        StreamedSetPhase phase)
    {
        if (callerToken.IsCancellationRequested)
        {
            return new OperationCanceledException(error.Message, error, callerToken);
        }

        if (timeoutCancellation is { IsCancellationRequested: true })
        {
            return new RespireTimeoutException("SET", timeoutCancellation.EffectiveTimeout, error,
                CaptureTimeoutDiagnostics(stage: phase == StreamedSetPhase.NotStarted
                    ? RespireCommandStage.WaitingForCapacity
                    : RespireCommandStage.Writing));
        }

        if (phase < StreamedSetPhase.HeaderQueued && IsRetired)
        {
            return new RespireConnectionRetiredException(Host, Port);
        }

        if (_closedCancellation.IsCancellationRequested)
        {
            return ClosedDuringStreamedSet(error);
        }

        return null;
    }

    /// <summary>
    /// Waits for the write that completes the streamed frame. <see cref="Task.WaitAsync(CancellationToken)"/>
    /// completes from an asynchronous continuation, so cancellation can be observed after the
    /// write has already finished. The frame is then complete on the socket, so the failure path
    /// must not abort the connection: the reply is already published and its caller token,
    /// deadline and the connection abort settle it like any other in-flight command.
    /// </summary>
#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    internal static async ValueTask WaitForFinalFrameWriteAsync(Task finalWrite, CancellationToken cancellationToken)
    {
        try
        {
            await finalWrite.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (finalWrite.IsCompletedSuccessfully)
        {
        }
    }

    private async ValueTask FailStreamedSetAsync(
        PendingResponseSource source, StreamedSetPhase phase, Exception error, bool timedOut)
    {
        if (phase is StreamedSetPhase.AskingQueued or StreamedSetPhase.AskingAccepted
            or StreamedSetPhase.HeaderQueued or StreamedSetPhase.ResponseQueued)
        {
            // Abort is a no-op when the connection is already dead.
            Abort(new RespireConnectionException(timedOut
                ? $"Streamed SET on {Host}:{Port} timed out before its RESP frame completed."
                : $"Streamed SET on {Host}:{Port} did not complete; connection was closed to preserve RESP framing.",
                error));
        }

        if (phase < StreamedSetPhase.ResponseQueued)
        {
            ReclaimUnpublished(source);
        }
        else
        {
            await ObserveStreamedSetResponseAsync(source).ConfigureAwait(false);
        }
    }

    private ValueTask WaitForStreamingGateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // An idle gate needs no linked source or retirement race. A retired connection still
        // rejects the upload at its first admission check, and the caller releases the gate.
        return _streamingGate.Wait(0) ? ValueTask.CompletedTask : WaitForContendedStreamingGateAsync(cancellationToken);
    }

    private async ValueTask WaitForContendedStreamingGateAsync(CancellationToken cancellationToken)
    {
        using var gateCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var gateWait = _streamingGate.WaitAsync(gateCancellation.Token);

        if (await Task.WhenAny(gateWait, _retiredSignal.Task).ConfigureAwait(false) == _retiredSignal.Task)
        {
            await gateCancellation.CancelAsync().ConfigureAwait(false);

            try
            {
                await gateWait.ConfigureAwait(false);
                _streamingGate.Release();
            }
            catch (OperationCanceledException error)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(error.Message, error, cancellationToken);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfRetired();
        }

        try
        {
            await gateWait.ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(error.Message, error, cancellationToken);
        }
    }

    /// <summary>
    /// Waits until <paramref name="admit"/> succeeds under <c>_writeGate</c>. The condition is
    /// checked before any waiter exists, so the common uncontended case registers nothing. On a
    /// failed check the waiter is created and the condition re-checked before parking: the
    /// capacity signal is a broadcast generation pulse, so a pulse between the two checks
    /// completes that waiter instead of being lost.
    /// </summary>
    private async ValueTask WaitForStreamingAdmissionAsync(
        Func<RespireConnection, bool> admit, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (TryAdmitStreaming(admit))
            {
                return;
            }
            // Capture the pulse generation before re-checking so a pulse in between is not lost.
            // Capturing registers no cancellation callback, so abandoning it when the re-check
            // passes costs nothing; the shared task completes at the next pulse regardless.
            var signaled = _capacitySignal.CaptureGeneration();

            if (TryAdmitStreaming(admit))
            {
                return;
            }

            await signaled.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Every pre-header step rejects a retired connection so the router can retry the upload on
    // the replacement; nothing has been written for it yet.
    private bool TryAdmitStreaming(Func<RespireConnection, bool> admit)
    {
        lock (_writeGate)
        {
            ThrowIfStreamingUnavailable(rejectRetired: true);
            return admit(this);
        }
    }

    // Before the header is queued a retired connection rejects the command so it can be retried
    // on the replacement. After that the command was accepted, and retirement drains it instead.
    private void ThrowIfStreamingUnavailable(bool rejectRetired)
    {
        if (rejectRetired)
        {
            ThrowIfRetired();
        }

        if (IsDead)
        {
            throw new RespireConnectionException($"Connection to {Host}:{Port} is closed.") { Endpoint = new(Host, Port) };
        }
    }

    internal static async ValueTask ObserveStreamedSetResponseAsync(PendingResponseSource source)
    {
        // GetResult releases the caller reference and can return this source to its pool.
        var commandName = source.CommandName;
        var attempts = source.ErrorAttempts;
        var endpoint = source.ErrorEndpoint;

        try
        {
            using var response = await source.Task.ConfigureAwait(false);
            RespireTelemetry.RecordDiscardedError(in response, commandName, attempts, endpoint);
        }
        catch (RespireServerException error)
        {
            // The reply can win before a failed final write aborts the connection. It is
            // discarded because the write failure owns the caller's final boundary.
            RespireTelemetry.RecordError(error, internallyHandled: true, attempts, endpoint);
        }
        catch
        {
            // Aborted or cancelled commands still need GetResult to release the caller reference.
        }
    }

    // The part of the payload that leaves with the header: the chunk a stream source read before
    // the header was queued, or the first bounded slice of an in-memory sequence.
    private static ReadOnlySequence<byte> GetFirstStreamedPayload(StreamedSetCommand command,
        StreamPayloadReader? payloadReader, ReadOnlyMemory<byte> firstChunk, out bool completesFrame)
    {
        if (payloadReader is not null)
        {
            completesFrame = payloadReader.IsComplete;
            return new ReadOnlySequence<byte>(firstChunk);
        }

        // A zero-length stream source has no payload; a sequence source never has a reader.
        if (command.SourceStream is not null)
        {
            completesFrame = true;
            return ReadOnlySequence<byte>.Empty;
        }

        var sequence = command.Sequence;
        completesFrame = sequence.Length <= StreamChunkSize;
        return completesFrame ? sequence : sequence.Slice(0, StreamChunkSize);
    }

    // The last chunk, which leaves with the trailer once WriteStreamedPayloadAsync has written
    // everything before it. A stream reader still holds it, since no fill has started since.
    private static ReadOnlySequence<byte> GetFinalStreamedPayload(StreamedSetCommand command, StreamPayloadReader? payloadReader)
    {
        if (payloadReader is not null)
        {
            return new ReadOnlySequence<byte>(payloadReader.CompletedChunk);
        }

        var sequence = command.Sequence;
        return sequence.Slice((sequence.Length - 1) / StreamChunkSize * StreamChunkSize);
    }

    /// <summary>
    /// Writes the payload between the first chunk (already queued as <paramref name="write"/>)
    /// and the final chunk, then waits for the last queued write. The final chunk is left for
    /// <see cref="GetFinalStreamedPayload"/> so it can leave with the trailer. Returning it here
    /// would add a generic awaiter to the caller's pooled state machine.
    /// </summary>
    private ValueTask WriteStreamedPayloadAsync(StreamedSetCommand command,
        StreamPayloadReader? payloadReader, Task write, CancellationToken cancellationToken)
        => payloadReader is not null
            ? CopyStreamPayloadAsync(command, payloadReader, write, cancellationToken)
            : CopySequencePayloadAsync(command, command.Sequence.Slice(StreamChunkSize), write, cancellationToken);

    private async ValueTask CopySequencePayloadAsync(
        StreamedSetCommand command, ReadOnlySequence<byte> payload, Task write, CancellationToken cancellationToken)
    {
        // The payload is already in memory: copy its segments straight into the write buffer,
        // coalescing small segments and splitting large ones so every flush stays bounded. No
        // stream adapter, pooled chunk or per-read task is needed, and a read cannot fail.
        while (true)
        {
            await write.WaitAsync(cancellationToken).ConfigureAwait(false);

            if (payload.Length <= StreamChunkSize)
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var chunk = payload.Slice(0, StreamChunkSize);
            var requestWriteStart = 0L;
            write = AppendStreamingFrame(command, includeStart: false, in chunk, null, ref requestWriteStart,
                out var startedBatch);
            payload = payload.Slice(chunk.End);
            // Nothing else is read before this write is awaited, so the send can start inline.
            ScheduleFlush(startedBatch);
        }
    }

    private async ValueTask CopyStreamPayloadAsync(
        StreamedSetCommand command, StreamPayloadReader reader, Task write, CancellationToken cancellationToken)
    {
        // The first chunk was read before the header was queued and left with it; keep reading.
        while (true)
        {
            // The queued write copied the previous chunk into the connection buffer, so the
            // reader can reuse its single pooled chunk while the socket drains that copy.
            var nextChunk = reader.StartRead(cancellationToken);
            ReadOnlyMemory<byte> chunk;

            try
            {
                await write.WaitAsync(cancellationToken).ConfigureAwait(false);
                chunk = await nextChunk.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                ObserveStreamReadFailure(nextChunk);
                throw;
            }

            if (reader.IsComplete)
            {
                return;
            }

            var payload = new ReadOnlySequence<byte>(chunk);
            var requestWriteStart = 0L;
            write = AppendStreamingFrame(command, includeStart: false, in payload, null, ref requestWriteStart, out _);
            // Flush from the pool so the socket send overlaps the next source read started above.
            ScheduleFlush(startedBatch: false);
        }
    }

    private static void ObserveStreamReadFailure(Task read)
        => _ = read.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private RespireConnectionException ClosedDuringStreamedSet(OperationCanceledException error)
        => new($"Connection to {Host}:{Port} closed before the streamed SET completed.",
            Volatile.Read(ref _abortReason) ?? error)
        { Endpoint = new(Host, Port) };

    private async Task DrainBufferedWritesAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task? write = null;
            var schedule = false;

            lock (_writeGate)
            {
                // Reject retirement before touching the stream source, so a retry starts clean.
                ThrowIfStreamingUnavailable(rejectRetired: true);

                if (_gated.ActiveBuffer.Count > 0)
                {
                    write = _gated.ActiveBuffer.WriteCompletion;
                    schedule = true;
                }
                else if (Volatile.Read(ref _gated.Sending))
                {
                    write = _gated.SpareBuffer.WriteCompletion;
                    // The race this closes: the flush loop swaps the buffers under _writeGate,
                    // writes the old active buffer (now _gated.SpareBuffer) to the socket outside the
                    // lock, then clears _gated.Sending and completes and resets that buffer's
                    // WriteCompletion, also outside the lock. If that happens between the
                    // _gated.Sending read above and the WriteCompletion read here, this waiter belongs
                    // to the buffer's *next* send and would park until an unrelated later flush.
                    // _gated.Sending is cleared before the completion is reset, and the full fence keeps
                    // the WriteCompletion read ahead of the second _gated.Sending read, so a stale
                    // waiter is always paired with a cleared flag here and the loop re-evaluates.
                    Interlocked.MemoryBarrier();

                    if (!Volatile.Read(ref _gated.Sending))
                    {
                        continue;
                    }
                }
                else
                {
                    return;
                }
            }

            if (schedule)
            {
                ScheduleFlush(startedBatch: false);
            }

            if (write is null)
            {
                continue;
            }

            var drained = write.WaitAsync(cancellationToken);
            // Retirement must not wait behind a stalled earlier write: reject the upload (its
            // source is untouched) so the router retries it on the replacement connection.
            if (await Task.WhenAny(drained, _retiredSignal.Task).ConfigureAwait(false) != drained)
            {
                _ = drained.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfRetired();
            }

            await drained.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Queues the next part of a streamed SET frame under one <c>_writeGate</c> hold: optionally
    /// the header, then payload bytes, then optionally the trailer with the reply published to
    /// <c>_inflight</c>. Parts that are ready together therefore leave in one flush. A failure
    /// rolls back everything this call appended, so the caller's phase still describes the wire.
    /// </summary>
    /// <remarks>
    /// Callers pass at most <see cref="StreamChunkSize"/> payload bytes. That bound keeps the lock
    /// hold (and the write-buffer growth) short; raising the chunk size lengthens every producer's
    /// wait for this lock.
    /// </remarks>
    private Task AppendStreamingFrame(
        in StreamedSetCommand command, bool includeStart, in ReadOnlySequence<byte> payload,
        PendingResponse? endSource, ref long requestWriteStart, out bool startedBatch,
        CommandWriteObservation? writeObservation = null, CancellationToken completionCancellation = default,
        StreamDeadlineCancellation? completionDeadline = null)
    {
        while (true)
        {
            if (TryAppendStreamingFrame(command, includeStart, in payload, endSource, ref requestWriteStart,
                out startedBatch, writeObservation, completionCancellation, completionDeadline) is { } write)
            {
                return write;
            }

            // The deadline passed while the final payload was copied, and the frame was rolled back.
            // ThrowIfDue takes the maintenance publication gate, so it runs outside _writeGate. It
            // commits the timeout, unless a maintenance window relaxed the deadline after the
            // lock-free read; then the frame is appended again.
            completionDeadline!.ThrowIfDue();
        }
    }

    // Returns null only when completionDeadline passed during the final payload copy; nothing this
    // call appended remains queued.
    private Task? TryAppendStreamingFrame(
        in StreamedSetCommand command, bool includeStart, in ReadOnlySequence<byte> payload,
        PendingResponse? endSource, ref long requestWriteStart, out bool startedBatch,
        CommandWriteObservation? writeObservation, CancellationToken completionCancellation,
        StreamDeadlineCancellation? completionDeadline)
    {
        lock (_writeGate)
        {
            // Before the header is queued a retired connection rejects the upload so the router
            // can retry it; after that the command was accepted, and retirement drains it.
            ThrowIfStreamingUnavailable(rejectRetired: includeStart);
            var start = _gated.ActiveBuffer.Count;
            var enqueuedStart = _producerProgress.EnqueuedBytes;
            // An earlier reply may still be pending after its frame has been sent and the flush
            // loop has parked; a header wakes inline whenever it starts an empty buffer.
            startedBatch = start == 0 && (includeStart || _inflight.Count == 0);

            if (includeStart)
            {
                requestWriteStart = enqueuedStart;
            }

            try
            {
                if (includeStart)
                {
                    // Header serialization can touch caller-owned memory; the rollback below keeps
                    // a later command from flushing a partial RESP frame.
                    var writer = new RespWriter(_gated.ActiveBuffer, command.GetStartWriteSizeHint());
                    command.WriteStart(ref writer);
                    writer.Complete();
                }

                foreach (var segment in payload)
                {
                    _gated.ActiveBuffer.Append(segment.Span);
                }

                if (endSource is not null)
                {
                    // Copying a sequence can run caller code (a custom MemoryManager) that outlasts
                    // the deadline or observes cancellation. Recheck before the trailer and reply are
                    // published. The deadline is compared with the clock, not only the timer's flag,
                    // because a delayed timer callback has not set it yet; that read takes no lock.
                    if (completionDeadline?.HasElapsed() == true)
                    {
                        _gated.ActiveBuffer.TruncateTo(start);
                        startedBatch = false;
                        return null;
                    }

                    // The rollback below removes this call's appends.
                    completionCancellation.ThrowIfCancellationRequested();
                    var writer = new RespWriter(_gated.ActiveBuffer, StreamedSetCommand.GetEndWriteSizeHint());
                    command.WriteEnd(ref writer);
                    writer.Complete();
                }
            }
            catch
            {
                _gated.ActiveBuffer.TruncateTo(start);
                throw;
            }

            var enqueuedEnd = enqueuedStart + _gated.ActiveBuffer.Count - start;

            if (endSource is not null)
            {
                // Capacity was checked before the header, and _streamingActive has kept every other
                // producer out of _inflight since, so the slot is still free.
                Debug.Assert(_inflight.Capacity - _inflight.Count > 0, "Streamed SET lost its reserved in-flight slot.");
                // The request's write range spans every append of the frame, so it is stamped here
                // rather than by the single-append StampWritePosition helper.
                endSource.WriteStart = requestWriteStart;
                endSource.WriteEnd = enqueuedEnd;

                if (!_inflight.TryEnqueue(endSource, enqueuedEnd))
                {
                    _gated.ActiveBuffer.TruncateTo(start);
                    throw new InvalidOperationException("No in-flight slot remained for streamed SET response.");
                }
                // Count the reply only once it is published, so a failed enqueue cannot leak a count.
                if (_responseTimeout is not null)
                {
                    _gated.ActiveReplyCount++;
                }
            }

            Volatile.Write(ref _producerProgress.EnqueuedBytes, enqueuedEnd);

            if (includeStart)
            {
                // Record the beginning with the first append. Later payload chunks cannot turn an
                // already ambiguous header into an unwritten attempt.
                writeObservation?.RecordQueued(this, requestWriteStart, enqueuedEnd);
            }

            return _gated.ActiveBuffer.WriteCompletion;
        }
    }
}
