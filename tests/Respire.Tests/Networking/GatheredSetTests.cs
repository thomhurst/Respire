using System.Net.Sockets;
using System.Reflection;
using System.Buffers;
using System.Threading.Tasks.Sources;
using Respire.Commands;
using Respire.Networking;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public sealed class GatheredSetTests
{
    [Test]
    [NotInParallel]
    public Task ConcurrentResponseBarriersAllocateNothingAfterInitialization()
    {
        return GatheredSetAllocationProbe.RunAsync();
    }

    [Test]
    public async Task FinalWriteReleaseNeverRunsTheCallerOnTheSenderThread()
    {
        var lease = GatheredSetWriteLease.Rent();
        lease.RetainWrite();
        var completion = lease.CompleteResponseAsync(ValueTask.FromResult(true)).ConfigureAwait(false).GetAwaiter();
        var resumed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        completion.UnsafeOnCompleted(() =>
        {
            try
            {
                completion.GetResult();
                resumed.TrySetResult(Environment.CurrentManagedThreadId);
            }
            catch (Exception error) { resumed.TrySetException(error); }
        });
        var senderId = 0;
        var sender = new Thread(() =>
        {
            senderId = Environment.CurrentManagedThreadId;
            lease.ReleaseWrite();
        });
        sender.Start();
        var resumedId = await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(sender.Join(TimeSpan.FromSeconds(5))).IsTrue();
        await Assert.That(resumedId).IsNotEqualTo(senderId);
    }

    [Test]
    [Arguments("true", true)]
    [Arguments("false", true)]
    [Arguments("error", true)]
    [Arguments("cancel", true)]
    [Arguments("true", false)]
    [Arguments("false", false)]
    [Arguments("error", false)]
    [Arguments("cancel", false)]
    public async Task ResponseAndWriteMustBothFinishBeforePublicCompletion(string outcome, bool responseFirst)
    {
        var ambient = new AsyncLocal<string?> { Value = "caller" };
        var response = new ControlledResponse(ambient);
        var lease = GatheredSetWriteLease.Rent();
        lease.RetainWrite();
        var completion = lease.CompleteResponseAsync(response.Task);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Exception? expected = outcome switch
        {
            "error" => new InvalidOperationException("response error"),
            "cancel" => new OperationCanceledException(cancellation.Token),
            _ => null,
        };

        if (responseFirst)
        {
            response.Complete(outcome == "true", expected);
            await response.Consumed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(completion.IsCompleted).IsFalse();
            lease.ReleaseWrite();
        }
        else
        {
            lease.ReleaseWrite();
            await Assert.That(completion.IsCompleted).IsFalse();
            response.Complete(outcome == "true", expected);
        }

        if (expected is null)
        {
            await Assert.That(await completion).IsEqualTo(outcome == "true");
        }
        else
        {
            Exception? actual = null;

            try
            {
                await completion;
            }
            catch (Exception error) { actual = error; }

            await Assert.That(ReferenceEquals(actual, expected)).IsTrue();
        }

        await Assert.That(response.ConsumptionCount).IsEqualTo(1);
        await Assert.That(response.ObservedAmbient).IsEqualTo("caller");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SynchronousResponseRetainsItsValueUntilWriteRelease(bool result)
    {
        var lease = GatheredSetWriteLease.Rent();
        lease.RetainWrite();
        var completion = lease.CompleteResponseAsync(ValueTask.FromResult(result));
        await Assert.That(completion.IsCompleted).IsFalse();
        lease.ReleaseWrite();
        await Assert.That(await completion).IsEqualTo(result);
    }

    [Test]
    public async Task PrematureConsumptionCannotRecycleAWriteOwner()
    {
        var lease = GatheredSetWriteLease.Rent();
        lease.RetainWrite();
        var completion = lease.CompleteResponseAsync(ValueTask.FromResult(false));
#pragma warning disable RESP009 // Deliberately consume before write release to verify the lease rejects premature synchronous access.
        await Assert.That(() => completion.GetAwaiter().GetResult()).ThrowsExactly<InvalidOperationException>();
#pragma warning restore RESP009
        await Assert.That(completion.IsCompleted).IsFalse();
        lease.ReleaseWrite();
        await Assert.That(await completion).IsFalse();
    }

    [Test]
    public async Task FaultedResponseDoesNotLeakItsOutcomeIntoReusedLeases()
    {
        var expected = new InvalidOperationException("response error");

        for (var iteration = 0; iteration < 128; iteration++)
        {
            var failure = GatheredSetWriteLease.Rent().CompleteResponseAsync(ValueTask.FromException<bool>(expected));
            Exception? actual = null;

            try
            {
                await failure;
            }
            catch (Exception error) { actual = error; }

            await Assert.That(ReferenceEquals(actual, expected)).IsTrue();
            await Assert.That(await GatheredSetWriteLease.Rent().CompleteResponseAsync(ValueTask.FromResult(true))).IsTrue();
        }
    }

    [Test]
    public async Task FailedRegistrationRetainsWriteOwnershipAndCannotCorruptTheNextLease()
    {
        var expected = new InvalidOperationException("registration error");
        var response = new FailedRegistrationResponse(expected);
        var lease = GatheredSetWriteLease.Rent();
        lease.RetainWrite();
        var completion = lease.CompleteResponseAsync(new ValueTask<bool>(response, 0));
        await Assert.That(completion.IsCompleted).IsFalse();
        lease.ReleaseWrite();
        Exception? actual = null;

        try
        {
            await completion;
        }
        catch (Exception error) { actual = error; }

        await Assert.That(ReferenceEquals(actual, expected)).IsTrue();
        var next = GatheredSetWriteLease.Rent();
        next.RetainWrite();
        var nextCompletion = next.CompleteResponseAsync(ValueTask.FromResult(false));
        response.InvokeLateCallback();
        await Assert.That(nextCompletion.IsCompleted).IsFalse();
        next.ReleaseWrite();
        await Assert.That(await nextCompletion).IsFalse();
    }

    private sealed class FailedRegistrationResponse(Exception error) : IValueTaskSource<bool>
    {
        private Action<object?>? _continuation;
        private object? _state;

        internal void InvokeLateCallback() => _continuation!(_state);

        bool IValueTaskSource<bool>.GetResult(short token) => throw new InvalidOperationException("No response was published.");

        ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => ValueTaskSourceStatus.Pending;

        void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            _continuation = continuation;
            _state = state;
            throw error;
        }
    }

    private sealed class ControlledResponse(AsyncLocal<string?> ambient) : IValueTaskSource<bool>
    {
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };

        internal TaskCompletionSource Consumed
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal int ConsumptionCount
        {
            get; private set;
        }

        internal string? ObservedAmbient
        {
            get; private set;
        }

        internal ValueTask<bool> Task => new(this, _core.Version);

        internal void Complete(bool result, Exception? error)
        {
            if (error is null)
            {
                _core.SetResult(result);
            }
            else
            {
                _core.SetException(error);
            }
        }

        bool IValueTaskSource<bool>.GetResult(short token)
        {
            ConsumptionCount++;
            ObservedAmbient = ambient.Value;

            try
            {
                return _core.GetResult(token);
            }
            finally { Consumed.TrySetResult(); }
        }

        ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, flags);
    }

    [Test]
    public async Task PublicOperationCannotFinishBeforeItsLastWriteAndLeaseCanBeReused()
    {
        for (var iteration = 0; iteration < 100; iteration++)
        {
            var lease = GatheredSetWriteLease.Rent();
            lease.RetainWrite();
            lease.RetainWrite();
            var completion = lease.CompleteResponseAsync(ValueTask.FromResult(true));
            await Assert.That(completion.IsCompleted).IsFalse();
            lease.ReleaseWrite();
            await Assert.That(completion.IsCompleted).IsFalse();
            lease.ReleaseWrite();
            await Assert.That(await completion).IsTrue();
#pragma warning disable RESP009 // The completed lease was already consumed; this second synchronous access must reject the stale token.
            await Assert.That(() => completion.GetAwaiter().GetResult()).ThrowsExactly<InvalidOperationException>();
#pragma warning restore RESP009
        }
    }

    [Test]
    public async Task OwnedRentalIsClearedOnlyAfterTheLastWriteRelease()
    {
        // 2 MiB keeps the array out of the pool buckets other tests rent from while this test inspects it.
        var rental = new byte[2 * 1024 * 1024];
        rental.AsSpan(0, 200).Fill(0x5A);
        var lease = GatheredSetWriteLease.Rent();
        lease.OwnRental(rental, clearLength: 100);
        lease.RetainWrite();
        var completion = lease.CompleteResponseAsync(ValueTask.FromResult(true));
        await Assert.That(rental[0]).IsEqualTo((byte)0x5A);
        lease.ReleaseWrite();
        await Assert.That(await completion).IsTrue();
        await Assert.That(rental.AsSpan(0, 100).IndexOfAnyExcept((byte)0)).IsEqualTo(-1);
        await Assert.That(rental[100]).IsEqualTo((byte)0x5A);
    }

    [Test]
    public async Task TypedSetSendsLargeSerializedValuesFromTheirRentalWithoutCorruption()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply);
#pragma warning disable RESP010 // This gathered-write scenario owns its client and borrowed-memory lifetime.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            ThreadPoolMonitoring = false,
            Endpoints = [new("127.0.0.1", server.Port)],
            Serializer = new FillingSerializer(),
        });
#pragma warning restore RESP010
        var sizes = new[] { 16 * 1024, 100, 9000, 64 * 1024, 16 * 1024 };
        var pending = sizes.Select((size, index) => client.SetAsync($"typed:{index}", new FillRequest(size, (byte)(index + 1)))).ToArray();

        foreach (var set in pending)
        {
            await Assert.That(await set).IsTrue();
        }

        for (var index = 0; index < sizes.Length; index++)
        {
            var value = server.ReceivedArguments[index][2];
            await Assert.That(value.Length).IsEqualTo(sizes[index]);
            await Assert.That(value.AsSpan().IndexOfAnyExcept((byte)(index + 1))).IsEqualTo(-1);
        }
    }

    private sealed record FillRequest(int Length, byte Value);

    // Writes the requested bytes and leaves different bytes in the uncommitted tail, like a serializer
    // that over-reserves, so a returned rental or a stale tail would show up in the sent value.
    private sealed class FillingSerializer : Respire.Serialization.IRespireSerializer
    {
        public void Serialize<T>(IBufferWriter<byte> destination, T value)
        {
            var request = (FillRequest)(object)value!;
            var span = destination.GetSpan(request.Length + 64);
            span[..(request.Length + 64)].Fill(0xEE);
            span[..request.Length].Fill(request.Value);
            destination.Advance(request.Length);
        }

        public T? Deserialize<T>(ReadOnlySpan<byte> payload) => throw new NotSupportedException();

        public void Serialize(IBufferWriter<byte> destination, Type type, object? value) => throw new NotSupportedException();

        public object? Deserialize(Type type, ReadOnlySpan<byte> payload) => throw new NotSupportedException();
    }

    [Test]
    public async Task BinarySetDoesNotGrowTheCoalescingBufferAndPreservesFollowingFrames()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply);
#pragma warning disable RESP010 // This gathered-write scenario owns its client, transport gates, and borrowed-memory lifetime.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            ThreadPoolMonitoring = false,
            Endpoints = [new("127.0.0.1", server.Port)],
        });
#pragma warning restore RESP010
        var connection = client.Core.Multiplexer.GetConnection();
        var initialCapacity = connection.WriteBufferCapacity;
        var flushField = typeof(RespireConnection).GetField("_flushTask", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var persistentSender = flushField.GetValue(connection);
        var payload = Enumerable.Range(0, 512 * 1024).Select(index => (byte)index).ToArray();
        var first = client.SetAsync("large", payload);
        var next = client.SetAsync("small", "after");
        await Assert.That(await first).IsTrue();
        await Assert.That(await next).IsTrue();
        await Assert.That(server.ReceivedArguments[0][2].AsSpan().SequenceEqual(payload)).IsTrue();
        await Assert.That(server.ReceivedCommands[1]).IsEqualTo("SET small after");
        await Assert.That(connection.WriteBufferCapacity).IsEqualTo(initialCapacity);
        await Assert.That(connection.InspectForTests().Inflight.Count).IsEqualTo(0);
        await Assert.That(ReferenceEquals(persistentSender, flushField.GetValue(connection))).IsTrue();
    }

    [Test]
    [Arguments("cancel")]
    [Arguments("deadline")]
    [Arguments("peer-close")]
    [Arguments("dispose")]
    [Arguments("cancel", true)]
    [Arguments("deadline", true)]
    public async Task BackpressuredPeerPreservesCallerPayloadThroughEveryFailureBoundary(string boundary, bool receiveOnly = false)
    {
        var reads = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRespServer(FakeRespServer.OkReply) { ReadGate = reads.Task };
#pragma warning disable RESP010 // This gathered-write scenario owns its client, transport gates, and borrowed-memory lifetime.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            LibraryName = null, // Reads stay parked until the application write is in flight.
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            ThreadPoolMonitoring = false,
            Endpoints = [new("127.0.0.1", server.Port)],
            CommandTimeout = boundary == "deadline" ? TimeSpan.FromMilliseconds(500) : null,
            // Once the parked write finishes, the watchdog bounds how long the peer takes to parse the
            // 5 MiB frame and reply. 200 ms disconnected the client on saturated CI runners.
            ConnectionIdleReadTimeout = receiveOnly ? TimeSpan.FromSeconds(1) : null,
            GatheredWriteStallTimeout = receiveOnly ? Timeout.InfiniteTimeSpan : null,
        });
#pragma warning restore RESP010
        await server.ConnectionAccepted;
        var connection = client.Core.Multiplexer.GetConnection();
        var initialCapacity = connection.WriteBufferCapacity;
        // Keep the peer's normal receive window: shrinking it after connect clamps Linux TCP
        // and can make draining a resumed 5 MiB frame exceed the guard without any ownership bug.
        var socket = TestSocketBackpressure.LimitSendBuffer(connection);
        var payload = new byte[5 * 1024 * 1024];
        payload.AsSpan().Fill((byte)'a');
        using var cancellation = new CancellationTokenSource();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pending = client.SetAsync("parked", (RespireValue)payload, cancellationToken: cancellation.Token).AsTask();

        while (connection.CaptureTimeoutDiagnostics().InflightBytes == 0 || socket.Poll(0, SelectMode.SelectWrite))
        {
            if (pending.IsCompleted)
            {
                await pending;
            }

            await Task.Delay(1, guard.Token);
        }

        await Assert.That(connection.WriteBufferCapacity).IsEqualTo(initialCapacity);
        await Assert.That(connection.CaptureTimeoutDiagnostics().PendingWriteBytes > 0).IsTrue();

        if (boundary is "cancel" or "deadline")
        {
            if (boundary == "cancel")
            {
                await cancellation.CancelAsync();
            }
            // Cancellation's native completion reservation is observable while the write stays parked.
            await WaitForNativeCompletionAsync(connection, guard.Token);

            if (receiveOnly)
            {
                // Explicitly disabling write bounds must survive multiple receive intervals.
                await Task.Delay(3000, guard.Token);
                await Assert.That(connection.IsConnected).IsTrue();
                await Assert.That(ReadBorrowedWatch(connection).Timestamp).IsEqualTo(0);
            }

            var remaining = connection.CaptureTimeoutDiagnostics().PendingWriteBytes;
            Console.WriteLine($"GATHER_WRITE_BOUNDARY {boundary}: pending write bytes {remaining}");
            await Assert.That(remaining > 0).IsTrue();
            await Assert.That(pending.IsCompleted).IsFalse();
            reads.TrySetResult();

            if (boundary == "cancel")
            {
                await Assert.That(async () => await pending.WaitAsync(guard.Token)).Throws<OperationCanceledException>();
            }
            else
            {
                await Assert.That(async () => await pending.WaitAsync(guard.Token)).Throws<RespireTimeoutException>();
            }

            payload.AsSpan().Fill((byte)'b');
            // Public cancellation waits for the write lease, not the cancelled reply's FIFO slot.
            // CommandsSeen is published before the fake peer sends that reply. Yield until the
            // client drains it so inspecting 5 MiB cannot compete with the peer/receiver while
            // the receive-only scenario's 1 s idle-read watchdog is still running.
            while (connection.InspectForTests().Inflight.Count != 0 && connection.IsConnected)
            {
                await Task.Delay(1, guard.Token);
            }

            await Assert.That(connection.IsConnected).IsTrue();
            await Assert.That(server.ReceivedArguments[0][2].AsSpan().IndexOfAnyExcept((byte)'a')).IsEqualTo(-1);
            var next = await client.SetAsync("after", "unchanged", cancellationToken: guard.Token);
            await Assert.That(next).IsTrue();
            await Assert.That(server.ReceivedCommands[1]).IsEqualTo("SET after unchanged");
        }
        else
        {
            if (boundary == "peer-close")
            {
                server.CloseConnections();
            }
            else
            {
                await client.DisposeAsync();
            }

            await Assert.That(async () => await pending.WaitAsync(guard.Token)).Throws<Exception>();
            // The public completion has released every send reference; caller reuse is permitted.
            payload.AsSpan().Fill((byte)'b');
        }

        reads.TrySetResult();
    }

    [Test]
    [Arguments("cancel", false)]
    [Arguments("deadline", false)]
    [Arguments("watchdog", false)]
    [Arguments("cancel", true)]
    [Arguments("deadline", true)]
    [Arguments("watchdog", true)]
    [Arguments("cancel", false, true)]
    [Arguments("deadline", false, true)]
    [Arguments("watchdog", false, true)]
    [Arguments("cancel", true, true)]
    [Arguments("deadline", true, true)]
    [Arguments("watchdog", true, true)]
    public async Task ConfiguredWatchdogReleasesBorrowedMemoryWhenPeerNeverResumes(string boundary, bool pausedConsumer, bool independent = false)
    {
        var reads = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRespServer(FakeRespServer.OkReply) { ReadGate = pausedConsumer ? null : reads.Task };
#pragma warning disable RESP010 // This gathered-write scenario owns its client, transport gates, and borrowed-memory lifetime.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            LibraryName = null, // Reads may be parked before connection setup.
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            ThreadPoolMonitoring = false,
            Endpoints = [new("127.0.0.1", server.Port)],
            CommandTimeout = boundary == "deadline" ? TimeSpan.FromMilliseconds(250) : null,
            ConnectionIdleReadTimeout = independent ? null : TimeSpan.FromSeconds(1),
            GatheredWriteStallTimeout = independent ? TimeSpan.FromSeconds(1) : null,
        });
#pragma warning restore RESP010
        var connection = client.Core.Multiplexer.GetConnection();
        var socket = TestSocketBackpressure.LimitSendBuffer(connection);
        var payload = Enumerable.Repeat((byte)'a', 5 * 1024 * 1024).ToArray();
        using var cancellation = new CancellationTokenSource();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        if (pausedConsumer)
        {
            var reply = new byte[1024 * 1024 + 12];
            "$1048576\r\n"u8.CopyTo(reply);
            reply.AsSpan(10, 1024 * 1024).Fill((byte)'g');
            "\r\n"u8.CopyTo(reply.AsSpan(reply.Length - 2));
            server.ReplyOverride = (_, command) =>
            {
                if (command != "GET paused")
                {
                    return null;
                }

                server.ReadGate = reads.Task;
                return reply;
            };
        }

        // The setup GET shares the connection with the SET under test but must not race its deadline.
        // A longer client timeout would let the one-second watchdog end the SET before its deadline.
        var commandTimeout = typeof(RespireConnection).GetField("_commandTimeoutMilliseconds",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var configuredTimeout = commandTimeout.GetValue(connection);

        if (pausedConsumer && boundary == "deadline")
        {
            commandTimeout.SetValue(connection, 10_000L);
        }

        await using var paused = pausedConsumer ? await client.Strings.GetStreamAsync("paused", guard.Token) : null;
        commandTimeout.SetValue(connection, configuredTimeout);

        if (pausedConsumer)
        {
            await Assert.That(paused is not null).IsTrue();
            var suppressions = typeof(RespireConnection).GetField("_responseTimeoutSuppressions",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            while (!RespireConnection.ResponseTimeoutSuppression.IsActive((long)suppressions.GetValue(connection)!))
            {
                await Task.Delay(1, guard.Token);
            }
            // A consumer pause alone must survive a real watchdog interval. Do not fake the suppression count.
            await Task.Delay(TimeSpan.FromMilliseconds(1200), guard.Token);
            await Assert.That(connection.IsConnected).IsTrue();
        }

        var pending = client.SetAsync("never-resumed", (RespireValue)payload,
            cancellationToken: cancellation.Token).AsTask();

        while (connection.CaptureTimeoutDiagnostics().InflightBytes == 0 || socket.Poll(0, SelectMode.SelectWrite))
        {
            if (pending.IsCompleted)
            {
                await pending;
            }

            await Task.Delay(1, guard.Token);
        }

        await Assert.That(connection.CaptureTimeoutDiagnostics().PendingWriteBytes > 0).IsTrue();

        if (boundary == "cancel")
        {
            await cancellation.CancelAsync();
        }

        if (boundary is "cancel" or "deadline")
        {
            await WaitForNativeCompletionAsync(connection, guard.Token);
            await Assert.That(pending.IsCompleted).IsFalse();
        }
        // Releasing a stalled write can take longer than three seconds on a loaded runner. Bound it
        // with a timeout alone: the guard token would surface as an OperationCanceledException
        // and let the "cancel" case pass without the caller's cancellation completing it.
        if (boundary == "cancel")
        {
            await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(8))).Throws<OperationCanceledException>();
        }
        else if (boundary == "deadline")
        {
            await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(8))).Throws<RespireTimeoutException>();
        }
        else
        {
            // Socket backpressure can be temporary: further successful sends reset the
            // idle watchdog. Bound the whole test, not three seconds from the first stall.
            await Assert.That(async () => await pending.WaitAsync(guard.Token)).Throws<RespireConnectionException>();
        }

        await Assert.That(connection.IsConnected).IsFalse();
        await Assert.That(server.CommandsSeen).IsEqualTo(pausedConsumer ? 1 : 0);
        // Completion is observable while the peer remains parked: every kernel send reference
        // has ended before this caller reuses its array. A partial frame cannot be reused.
        payload.AsSpan().Fill((byte)'b');
        reads.TrySetResult();
    }

    [Test]
    [Arguments("cancel")]
    [Arguments("deadline")]
    [Arguments("watchdog")]
    [Arguments("resume")]
    [Arguments("cancel", true)]
    [Arguments("deadline", true)]
    [Arguments("watchdog", true)]
    [Arguments("resume", true)]
    public async Task ConfiguredWatchdogReleasesBorrowedMemoryQueuedBehindCopiedWrite(string boundary, bool independent = false)
    {
        var reads = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRespServer(FakeRespServer.OkReply) { ReadGate = reads.Task };
#pragma warning disable RESP010 // This gathered-write scenario owns its client, transport gates, and borrowed-memory lifetime.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            LibraryName = null, // Reads stay parked until the application write is in flight.
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            ThreadPoolMonitoring = false,
            Endpoints = [new("127.0.0.1", server.Port)],
            CommandTimeout = boundary == "deadline" ? TimeSpan.FromMilliseconds(250) : null,
            // A resumed 5 MiB copied send can remain pending while Linux drains it, especially
            // under coverage. Give that positive control a finite drain budget; stalled-peer
            // controls retain the short timeout that proves prompt ownership release.
            ConnectionIdleReadTimeout = independent ? TimeSpan.FromMinutes(1) : TimeSpan.FromSeconds(boundary == "resume" ? 5 : 1),
            GatheredWriteStallTimeout = independent ? TimeSpan.FromSeconds(boundary == "resume" ? 5 : 1) : null,
        });
#pragma warning restore RESP010
        var connection = client.Core.Multiplexer.GetConnection();
        var socket = TestSocketBackpressure.LimitSendBuffer(connection);
        using var cancellation = new CancellationTokenSource();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        // SET GET uses the copied serializer. Park the real kernel send before borrowing another array.
        var copied = client.Strings.GetAndSetAsync("copied-first", new byte[5 * 1024 * 1024]).AsTask();

        while (connection.CaptureTimeoutDiagnostics().InflightBytes == 0 || socket.Poll(0, SelectMode.SelectWrite))
        {
            if (copied.IsCompleted)
            {
                await copied;
            }

            await Task.Delay(1, guard.Token);
        }

        var payload = Enumerable.Repeat((byte)'a', 512 * 1024).ToArray();
        var pending = client.SetAsync("queued-borrowed", (RespireValue)payload,
            cancellationToken: cancellation.Token).AsTask();
        await Assert.That(connection.CaptureTimeoutDiagnostics().PendingWriteBytes > payload.Length).IsTrue();
        await Assert.That(ReadBorrowedWatch(connection).Buffers).IsEqualTo(1);
        await Assert.That(ReadBorrowedWatch(connection).Timestamp != 0).IsTrue();
        var gate = typeof(RespireConnection).GetField("_writeGate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(connection)!;
        var enter = gate.GetType().GetMethod("Enter")!;
        var exit = gate.GetType().GetMethod("Exit")!;
        Task<bool> additional;
        Task<bool> small;
        long timestampBefore;
        (int Buffers, long Timestamp) watchAfter;
        enter.Invoke(gate, null);

        try
        {
            // Inspect under the admission gate so a completed send cannot race the comparison.
            // The preceding copied frame remains parked on the real socket.
            timestampBefore = ReadBorrowedWatch(connection).Timestamp;
            small = client.SetAsync("queued-small", "unchanged").AsTask();
            additional = client.SetAsync("queued-additional", new byte[512 * 1024]).AsTask();
            watchAfter = ReadBorrowedWatch(connection);
        }
        finally { exit.Invoke(gate, null); }

        if (boundary == "cancel")
        {
            await cancellation.CancelAsync();
        }

        try
        {
            await Assert.That(watchAfter.Timestamp).IsEqualTo(timestampBefore);
            await Assert.That(watchAfter.Buffers).IsEqualTo(1);

            if (boundary == "resume")
            {
                reads.TrySetResult();
                await Assert.That(await pending.WaitAsync(guard.Token)).IsTrue();
                await copied.WaitAsync(guard.Token);
                await Assert.That(await small.WaitAsync(guard.Token)).IsTrue();
                await Assert.That(await additional.WaitAsync(guard.Token)).IsTrue();
                await Assert.That(server.ReceivedArguments[0][2].All(value => value == 0)).IsTrue();
                await Assert.That(server.ReceivedArguments[1][2].All(value => value == (byte)'a')).IsTrue();
                await Assert.That(server.ReceivedCommands[2]).IsEqualTo("SET queued-small unchanged");
                await Assert.That(server.ReceivedArguments[3][2].All(value => value == 0)).IsTrue();
                // Both write owners have finished. Inspect the quiescent watch directly rather
                // than making successful drainage depend on a one-second scheduling budget.
                await Assert.That(ReadBorrowedWatch(connection).Buffers).IsEqualTo(0);
                await Assert.That(ReadBorrowedWatch(connection).Timestamp).IsEqualTo(0);
                await Assert.That(connection.IsConnected).IsTrue();
                await Assert.That(await client.SetAsync("following", "small", cancellationToken: guard.Token)).IsTrue();
                return;
            }

            if (boundary == "cancel")
            {
                await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(3), guard.Token)).Throws<OperationCanceledException>();
            }
            else if (boundary == "deadline")
            {
                await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(3), guard.Token)).Throws<RespireTimeoutException>();
            }
            else
            {
                await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(3), guard.Token)).Throws<RespireConnectionException>();
            }

            await Assert.That(connection.IsConnected).IsFalse();
            await Assert.That(server.CommandsSeen).IsEqualTo(0);
            payload.AsSpan().Fill((byte)'b');
        }
        finally
        {
            // Always consume the preceding command, including when the regression times out.
            await client.DisposeAsync();

            try
            {
                await copied;
            }
            catch (RespireException) { }

            try
            {
                await small;
            }
            catch (RespireException) { }

            try
            {
                await additional;
            }
            catch (RespireException) { }

            reads.TrySetResult();
        }
    }

    private static (int Buffers, long Timestamp) ReadBorrowedWatch(RespireConnection connection)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var progress = typeof(RespireConnection).GetField("_flushProgress", flags)!.GetValue(connection)!;
        var type = progress.GetType();
        return ((int)type.GetField("GatheredWriteBufferCount", flags)!.GetValue(progress)!,
            (long)type.GetField("GatheredWriteDeadlineTimestamp", flags)!.GetValue(progress)!);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(60000)]
    public async Task ReceiveTimeoutStillAppliesWithIndependentWriteBound(int writeMilliseconds)
    {
        await using var server = new FakeRespServer(FakeRespServer.PongReply) { SuppressReply = _ => true };
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
            new RespireConnectionOptions
            {
                ResponseTimeout = TimeSpan.FromMilliseconds(100),
                GatheredWriteStallTimeout = TimeSpan.FromMilliseconds(writeMilliseconds),
            });
        var pending = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();
        var error = await Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(5)))
            .ThrowsExactly<RespireConnectionException>();
        await Assert.That(error!.Message).Contains("received no data");
        await Assert.That(connection.IsConnected).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CompletedBorrowedWriteDoesNotLeaveAnIdleWatchdogArmed(bool independent)
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply);
#pragma warning disable RESP010 // This gathered-write scenario owns its client, transport gates, and borrowed-memory lifetime.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            ThreadPoolMonitoring = false,
            Endpoints = [new("127.0.0.1", server.Port)],
            ConnectionIdleReadTimeout = independent ? null : TimeSpan.FromMilliseconds(200),
            CommandTimeout = null,
            GatheredWriteStallTimeout = independent ? TimeSpan.FromMilliseconds(200) : null,
        });
#pragma warning restore RESP010
        var connection = client.Core.Multiplexer.GetConnection();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.That(await client.SetAsync("complete", new byte[512 * 1024],
            cancellationToken: guard.Token)).IsTrue();
        // Survive multiple timeout periods after both the write and its reply have completed.
        await Task.Delay(600, guard.Token);
        await Assert.That(connection.IsConnected).IsTrue();
        await Assert.That(await client.SetAsync("following", "small", cancellationToken: guard.Token)).IsTrue();
        await Assert.That(server.ReceivedCommands[1]).IsEqualTo("SET following small");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task QueuedWriteKeepsPublicCompletionPendingAfterNativeCallerConsumption(bool deadline)
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply);
#pragma warning disable RESP010 // This gathered-write scenario owns its client, transport gates, and borrowed-memory lifetime.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            ThreadPoolMonitoring = false,
            Endpoints = [new("127.0.0.1", server.Port)],
            CommandTimeout = deadline ? TimeSpan.FromMilliseconds(500) : null,
        });
#pragma warning restore RESP010
        var connection = client.Core.Multiplexer.GetConnection();
        var gate = typeof(RespireConnection).GetField("_writeGate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(connection)!;
        var enter = gate.GetType().GetMethod("Enter")!;
        var exit = gate.GetType().GetMethod("Exit")!;
        var published = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var payload = Enumerable.Repeat((byte)'a', 512 * 1024).ToArray();
        using var cancellation = new CancellationTokenSource();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        // A dedicated producer owns the gate reentrantly. Its flush wake cannot run inline,
        // and the persistent sender cannot take this gate until the fixture releases it.
        var producer = Task.Factory.StartNew(() =>
        {
            enter.Invoke(gate, null);

            try
            {
                published.TrySetResult(client.SetAsync("queued", (RespireValue)payload,
                    cancellationToken: cancellation.Token).AsTask());
                release.Task.GetAwaiter().GetResult();
            }
            catch (Exception error) { published.TrySetException(error); throw; }
            finally { exit.Invoke(gate, null); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        try
        {
            var pending = await published.Task.WaitAsync(guard.Token);

            if (!deadline)
            {
                await cancellation.CancelAsync();
            }

            await WaitForNativeCompletionAsync(connection, guard.Token);
            await Assert.That(server.CommandsSeen).IsEqualTo(0);
            await Assert.That(pending.IsCompleted).IsFalse();
            release.TrySetResult();
            await producer.WaitAsync(guard.Token);

            if (deadline)
            {
                await Assert.That(async () => await pending.WaitAsync(guard.Token)).Throws<RespireTimeoutException>();
            }
            else
            {
                await Assert.That(async () => await pending.WaitAsync(guard.Token)).Throws<OperationCanceledException>();
            }

            payload.AsSpan().Fill((byte)'b');

            while (server.CommandsSeen == 0)
            {
                await Task.Delay(1, guard.Token);
            }

            await Assert.That(server.ReceivedArguments[0][2].All(value => value == (byte)'a')).IsTrue();
        }
        finally
        {
            release.TrySetResult();
            await producer.WaitAsync(guard.Token);
        }
    }

    private static async Task WaitForNativeCompletionAsync(RespireConnection connection, CancellationToken guard)
    {
        while (true)
        {
            if (connection.InspectForTests().Inflight.TryPeek(out var source)
                && PendingResponse.IsCompleted(source.State) && source.InspectForTests().ReferenceCount == 1)
            {
                return;
            }

            await Task.Delay(1, guard);
        }
    }

    [Test]
    public async Task BoundedVectorsPreserveSlicedPayloadsOptionsAndInterleavedSmallCommands()
    {
        var gathered = new WriteBuffer(1024);
        var copied = new WriteBuffer(1024);
        var completions = new List<ValueTask<bool>>();

        try
        {
            var bytes = Enumerable.Range(0, 8192 + 24).Select(index => (byte)index).ToArray();
            var slice = new ArraySegment<byte>(bytes, 11, 8192);

            for (var index = 0; index < 256; index++)
            {
                var command = new SetCommand($"key-{index}", new RespireValue(slice.AsMemory()),
                    RespireExpiry.Keep, RespireSetWhen.NotExists, returnOld: false);
                var lease = GatheredSetWriteLease.Rent();
                await Assert.That(gathered.PrepareBorrowedPayload()).IsTrue();
                var wrapper = new GatheredSetCommand(command, slice, lease);
                gathered.AddBorrowedPayload(wrapper.WriteEnvelope(gathered), slice, lease);
                completions.Add(lease.CompleteResponseAsync(ValueTask.FromResult(true)));
                var writer = new RespWriter(copied, command.GetWriteSizeHint());
                command.Write(ref writer);
                writer.Complete();
                var small = new Cmd1(Verbs.Get, "after");
                writer = new RespWriter(gathered, small.GetWriteSizeHint());
                small.Write(ref writer);
                writer.Complete();
                writer = new RespWriter(copied, small.GetWriteSizeHint());
                small.Write(ref writer);
                writer.Complete();
            }

            await Assert.That(gathered.PrepareBorrowedPayload()).IsFalse();
            using var wire = new MemoryStream();
            var cursor = 0;

            while (true)
            {
                var segments = gathered.GetSendSegments(ref cursor);
                await Assert.That(segments.Count).IsLessThanOrEqualTo(16);

                if (segments.Count == 0)
                {
                    break;
                }

                while (segments.Count != 0)
                {
                    // Short progress crosses headers, sliced payloads, trailers and vector batches.
                    var sent = Math.Min(29, segments.Sum(segment => segment.Count));
                    var remaining = sent;

                    foreach (var segment in segments)
                    {
                        var count = Math.Min(remaining, segment.Count);
                        wire.Write(segment.AsSpan()[..count]);
                        remaining -= count;

                        if (remaining == 0)
                        {
                            break;
                        }
                    }

                    WriteBuffer.ConsumeSentSegments(segments, sent);
                }
            }

            await Assert.That(wire.ToArray().AsSpan().SequenceEqual(copied.WrittenMemory.Span)).IsTrue();
            await Assert.That(completions.All(completion => !completion.IsCompleted)).IsTrue();
            gathered.CompleteWrite();

            foreach (var completion in completions)
            {
                await Assert.That(await completion).IsTrue();
            }

            gathered.Reset();
            await Assert.That(gathered.HasBorrowedPayloads).IsFalse();
        }
        finally { gathered.Release(); copied.Release(); }
    }

    [Test]
    public async Task NonArrayMemoryRetainsSafeCopyingFallback()
    {
        using var memory = new NonArrayMemory(128 * 1024);
        memory.GetSpan().Fill((byte)'a');
        await using var server = new FakeRespServer(FakeRespServer.OkReply);
#pragma warning disable RESP010 // This gathered-write scenario owns its client, transport gates, and borrowed-memory lifetime.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            ThreadPoolMonitoring = false,
            Endpoints = [new("127.0.0.1", server.Port)],
        });
#pragma warning restore RESP010
        await Assert.That(await client.SetAsync("non-array", new RespireValue(memory.Memory))).IsTrue();
        await Assert.That(client.Core.Multiplexer.GetConnection().WriteBufferCapacity).IsGreaterThanOrEqualTo(128 * 1024);
        await Assert.That(server.ReceivedArguments[0][2].All(value => value == (byte)'a')).IsTrue();
    }

    [Test]
    public async Task CustomStreamCancellationCanReturnWhileOwnedCopyRemainsInWrite()
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply);
        PausedWriteStream? stream = null;
#pragma warning disable RESP010 // This gathered-write scenario owns its client, transport gates, and borrowed-memory lifetime.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            LibraryName = null, // The stream parks its first write until the application cancels.
            Protocol = RespireProtocol.Resp2,
            Connections = 1,
            ThreadPoolMonitoring = false,
            Endpoints = [new("127.0.0.1", server.Port)],
            TestingStreamFactory = async (host, port, token) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(host, port, token);
                return stream = new PausedWriteStream(new NetworkStream(socket, ownsSocket: true));
            },
        });
#pragma warning restore RESP010
        var payload = new byte[128 * 1024];
        payload.AsSpan().Fill((byte)'a');
        using var cancellation = new CancellationTokenSource();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        try
        {
            var pending = client.SetAsync("copied", (RespireValue)payload, cancellationToken: cancellation.Token).AsTask();
            await stream!.Started.Task.WaitAsync(guard.Token);
            await cancellation.CancelAsync();
            await Assert.That(async () => await pending.WaitAsync(guard.Token)).Throws<OperationCanceledException>();
            payload.AsSpan().Fill((byte)'b');
            // The stream still owns the accepted write. Its payload is the client's copy.
            await Assert.That(stream.Pending.Span.IndexOf(payload)).IsEqualTo(-1);
            stream.Resume.TrySetResult();

            while (server.CommandsSeen == 0)
            {
                await Task.Delay(1, guard.Token);
            }

            await Assert.That(server.ReceivedArguments[0][2].All(value => value == (byte)'a')).IsTrue();
            await Assert.That(await client.SetAsync("following", "small", cancellationToken: guard.Token)).IsTrue();
            await Assert.That(server.ReceivedCommands[1]).IsEqualTo("SET following small");
        }
        finally { stream!.Resume.TrySetResult(); }
    }

    private sealed class NonArrayMemory(int length) : MemoryManager<byte>
    {
        private readonly byte[] _bytes = new byte[length];

        public override Span<byte> GetSpan() => _bytes;

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }

    private sealed class PausedWriteStream(Stream inner) : Stream
    {
        internal TaskCompletionSource Started
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Resume
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal ReadOnlyMemory<byte> Pending
        {
            get; private set;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Pending = buffer;
            Started.TrySetResult();
            await Resume.Task;
            await inner.WriteAsync(buffer, cancellationToken);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.ReadAsync(buffer, cancellationToken);

        public override bool CanRead => true;

        public override bool CanWrite => true;

        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException(); set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
