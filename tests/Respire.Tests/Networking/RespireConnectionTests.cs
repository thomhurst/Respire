using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Reflection;
using System.Text;
using Respire;
using Respire.Commands;
using Respire.Infrastructure;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;
using TUnit.Core;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;

namespace Respire.Tests.Networking;

/// <summary>
/// End-to-end wire tests against an in-process RESP server: write coalescing, FIFO
/// response pairing, large-payload direct fill, and connection-death fault propagation.
/// </summary>
public class RespireConnectionTests
{
    [Test]
    public async Task SingleCommand_RoundTrips()
    {
        await using var server = new FakeRespServer("+PONG\r\n"u8.ToArray());
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port);

        var response = await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame));

        await Assert.That(response.AsString()).IsEqualTo("PONG");
        response.Dispose();
    }

    [Test]
    public async Task PipelinedCommands_CompleteInFifoOrder()
    {
        var replies = Enumerable.Range(0, 50)
            .Select(i => Encoding.UTF8.GetBytes($":{i}\r\n"))
            .ToArray();
        await using var server = new FakeRespServer(replies);
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port);

        var tasks = new List<Task<RespValue>>();

        for (var i = 0; i < 50; i++)
        {
            tasks.Add(connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask());
        }

        var results = await Task.WhenAll(tasks);

        for (var i = 0; i < 50; i++)
        {
            await Assert.That(results[i].AsInteger()).IsEqualTo(i);
        }
    }

    [Test]
    public async Task RingFull_Backpressure_WaitsForCapacity()
    {
        await using var server = new FakeRespServer(FakeRespServer.PongReply);
        server.DelayReply(0, 500);
        await using var connection = await RespireConnection.ConnectAsync(
            "127.0.0.1", server.Port, new RespireConnectionOptions { MaxInflightCommands = 2 });

        var first = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();
        var second = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (server.CommandsSeen == 0)
        {
            await Task.Delay(10, timeout.Token);
        }

        var third = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();
        await Task.Delay(100, timeout.Token);

        await Assert.That(third.IsCompleted).IsFalse();

        var responses = await Task.WhenAll(first, second, third).WaitAsync(timeout.Token);

        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Test]
    public async Task RingFull_ConnectionFailureFaultsCapacityWaiters()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var commandsReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeConnection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptSocketAsync();
            var buffer = new byte[1024];
            await socket.ReceiveAsync(buffer, SocketFlags.None);
            commandsReceived.SetResult();
            await closeConnection.Task;
        });

        await using var connection = await RespireConnection.ConnectAsync(
            "127.0.0.1", port, new RespireConnectionOptions { MaxInflightCommands = 2 });
        var first = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();
        var second = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();
        await commandsReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var capacityWaiter = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();

        await Task.Delay(100);
        await Assert.That(capacityWaiter.IsCompleted).IsFalse();
        closeConnection.SetResult();

        var all = Task.WhenAll(first, second, capacityWaiter);
        await Assert.That(async () => await all.WaitAsync(TimeSpan.FromSeconds(5)))
            .Throws<RespireConnectionException>();
        await Assert.That(capacityWaiter.IsFaulted).IsTrue();

        await server;
        listener.Stop();
    }

    [Test]
    public async Task ConvertedPipelinedCommands_CompleteInFifoOrder()
    {
        const int batchSize = 50;
        var replies = Enumerable.Range(0, batchSize * 2)
            .Select(i => Encoding.UTF8.GetBytes($":{i % batchSize}\r\n"))
            .ToArray();
        await using var server = new FakeRespServer(replies);
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port);

        var pending = new ValueTask<long>[batchSize];

        for (var batch = 0; batch < 2; batch++)
        {
            for (var i = 0; i < pending.Length; i++)
            {
                pending[i] = connection.SendConvertedAsync(
                    new RawCommand(FakeRespServer.PingFrame),
                    state: 0,
                    static (int _, in RespValue response) => ResponseReader.Integer(in response),
                    transferOwnership: false);
            }

            for (var i = 0; i < pending.Length; i++)
            {
                await Assert.That(await pending[i]).IsEqualTo(i);
            }
        }
    }

    [Test]
    public async Task ConvertedCommand_ErrorReplyThrowsServerException()
    {
        await using var server = new FakeRespServer("-WRONGTYPE bad value\r\n"u8.ToArray());
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port);

        var pending = connection.SendConvertedAsync(
            new RawCommand(FakeRespServer.PingFrame),
            state: 0,
            static (int _, in RespValue response) => ResponseReader.String(in response),
            transferOwnership: false);

        await Assert.That(async () => await pending).ThrowsExactly<RespireServerException>();
    }

    [Test]
    public async Task ConvertedCommand_CancellationPreservesFifo()
    {
        await using var server = new FakeRespServer(
            "$5\r\nfirst\r\n"u8.ToArray(),
            "$6\r\nsecond\r\n"u8.ToArray());
        // Hold the first reply until cancellation is observed and the second command arrives.
        server.MinimumCommandsBeforeReply = 2;
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        using var cancellation = new CancellationTokenSource();
        var first = client.GetStringAsync("first", cancellation.Token);

        using var commandTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (server.CommandsSeen == 0)
        {
            await Task.Delay(10, commandTimeout.Token);
        }

        cancellation.Cancel();
        await Assert.That(async () => await first)
            .ThrowsExactly<OperationCanceledException>();

        await Assert.That(await client.GetStringAsync("second")).IsEqualTo("second");
    }

    [Test]
    public async Task LargeBulkString_DirectFillRoundTrips()
    {
        // Well above the 4 KB direct-fill threshold, and larger than the receive buffer.
        var payload = new string('x', 256 * 1024);
        var reply = Encoding.UTF8.GetBytes($"${payload.Length}\r\n{payload}\r\n");
        await using var server = new FakeRespServer(reply);
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port);

        var response = await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame));

        await Assert.That(response.Type).IsEqualTo(RespireDataType.BulkString);
        await Assert.That(response.AsString()).IsEqualTo(payload);
        response.Dispose();
    }

#if DEBUG
    [Test]
    public async Task LargeBulkString_TailReadIncludesTrailingCrlfAndPipelinedReply()
    {
        // The header and a payload prefix arrive first, so the reply needs direct fill.
        // The remaining payload, its CRLF and the next reply then arrive in one segment.
        var payload = new string('t', 5000);
        var frame = Encoding.UTF8.GetBytes($"${payload.Length}\r\n{payload}\r\n:7\r\n");
        var prefixLength = 100;
        await using var server = new FakeRespServer(FakeRespServer.OkReply) { SuppressReply = _ => true };
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port);

        var bulk = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();
        var integer = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();
        await server.SendRawAsync(frame[..prefixLength]);
        await Task.Delay(200);
        await server.SendRawAsync(frame[prefixLength..]);

        using var bulkResponse = await bulk.WaitAsync(TimeSpan.FromSeconds(10));
        using var integerResponse = await integer.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(bulkResponse.AsString()).IsEqualTo(payload);
        await Assert.That(integerResponse.AsInteger()).IsEqualTo(7);
        // The read that completes the payload also takes its CRLF, so no read is spent on it alone.
        await Assert.That(connection.TrailingCrlfReceiveCountForTests).IsEqualTo(0);
    }
#endif

    [Test]
    public async Task LargeBulkString_TailReadSplitAcrossCrlf_RoundTrips()
    {
        var payload = new string('s', 5000);
        var frame = Encoding.UTF8.GetBytes($"${payload.Length}\r\n{payload}\r\n:9\r\n");
        var crIndex = frame.Length - ":9\r\n".Length - 2;
        await using var server = new FakeRespServer(FakeRespServer.OkReply) { SuppressReply = _ => true };
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port);

        var bulk = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();
        var integer = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();
        await server.SendRawAsync(frame[..100]);
        await Task.Delay(100);
        await server.SendRawAsync(frame[100..(crIndex + 1)]);
        await Task.Delay(100);
        await server.SendRawAsync(frame[(crIndex + 1)..]);

        using var bulkResponse = await bulk.WaitAsync(TimeSpan.FromSeconds(10));
        using var integerResponse = await integer.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(bulkResponse.AsString()).IsEqualTo(payload);
        await Assert.That(integerResponse.AsInteger()).IsEqualTo(9);
    }

    [Test]
    public async Task LargeBulkString_TailReadWithMalformedTerminator_FaultsConnection()
    {
        var payload = new string('m', 5000);
        var frame = Encoding.UTF8.GetBytes($"${payload.Length}\r\n{payload}XY");
        await using var server = new FakeRespServer(FakeRespServer.OkReply) { SuppressReply = _ => true };
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port);

        var bulk = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();
        await server.SendRawAsync(frame[..100]);
        await Task.Delay(100);
        await server.SendRawAsync(frame[100..]);

        await Assert.That(async () => await bulk.WaitAsync(TimeSpan.FromSeconds(10)))
            .Throws<RespireException>();
    }

    [Test]
    public async Task LargeBulkStringNestedInArray_DirectFillRoundTrips()
    {
        var payload = new string('n', 256 * 1024);
        var reply = Encoding.UTF8.GetBytes($"*2\r\n${payload.Length}\r\n{payload}\r\n:7\r\n");
        await using var server = new FakeRespServer(reply);
        await using var connection = await RespireConnection.ConnectAsync(
            "127.0.0.1", server.Port, new RespireConnectionOptions { ReceiveBufferSize = 128 });

        var response = await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame));
        var receivedPayload = response.AsArray()[0].AsString();
        var receivedInteger = response.AsArray()[1].AsInteger();

        await Assert.That(receivedPayload).IsEqualTo(payload);
        await Assert.That(receivedInteger).IsEqualTo(7);
        response.Dispose();
    }

    [Test]
    public async Task ManyCommands_AreCoalescedAndAllAnswered()
    {
        await using var server = new FakeRespServer("+OK\r\n"u8.ToArray());
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port);

        var tasks = new List<Task<RespValue>>();

        for (var i = 0; i < 1000; i++)
        {
            tasks.Add(connection.SendAsync(new SetCommand($"key{i}", $"value{i}")).AsTask());
        }

        var results = await Task.WhenAll(tasks);

        await Assert.That(server.CommandsSeen).IsEqualTo(1000);

        foreach (var result in results)
        {
            await Assert.That(result.AsString()).IsEqualTo("OK");
            result.Dispose();
        }
    }

    [Test]
    public async Task FireAndForget_ResponseIsConsumedNotDelivered()
    {
        await using var server = new FakeRespServer("+OK\r\n"u8.ToArray(), "+PONG\r\n"u8.ToArray());
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port);

        await connection.SendFireAndForgetAsync(new RawCommand(FakeRespServer.PingFrame));
        var response = await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame));

        // The discarded first reply ("+OK") must not be delivered to the second command.
        await Assert.That(response.AsString()).IsEqualTo("PONG");
        response.Dispose();
    }

    [Test]
    public async Task FireAndForget_AwaitsWriteBeforeImmediateDisposal()
    {
        await using var server = new FakeRespServer(FakeRespServer.PongReply);
        server.SuppressReply = _ => true;
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port);

        var pending = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (server.CommandsSeen == 0)
        {
            await Task.Delay(10, timeout.Token);
        }

        await connection.SendFireAndForgetAsync(new RawCommand(FakeRespServer.PingFrame));
        await connection.DisposeAsync();

        while (server.CommandsSeen < 2)
        {
            await Task.Delay(10, timeout.Token);
        }

        await Assert.That(server.CommandsSeen).IsEqualTo(2);
        await Assert.That(async () => await pending).Throws<RespireConnectionException>();
    }

    [Test]
    public async Task FireAndForget_PreCanceledCommandIsNotSent()
    {
        await using var server = new FakeRespServer(FakeRespServer.PongReply);
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.That(async () => await connection.SendFireAndForgetAsync(
                new RawCommand(FakeRespServer.PingFrame), cancellation.Token))
            .ThrowsExactly<OperationCanceledException>();

        await Task.Delay(100);
        await Assert.That(server.CommandsSeen).IsEqualTo(0);
    }

    [Test]
    public async Task FireAndForget_CancellationStopsWaitingButPreservesWrite()
    {
        var firstReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeRespServer(FakeRespServer.PongReply)
        {
            SuppressReply = command =>
            {
                (command == "PING" ? firstReceived : secondReceived).TrySetResult();
                return true;
            },
        };
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync("127.0.0.1", server.Port);
        using var transport = new GatedWriteStream(new NetworkStream(socket, ownsSocket: false));
        // Inject a controllable stream into the existing TLS transport slot without changing
        // the production flush loop or relying on platform-specific socket buffering.
        await using var connection = (RespireConnection)Activator.CreateInstance(
            typeof(RespireConnection), BindingFlags.Instance | BindingFlags.NonPublic, binder: null,
            args: [socket, transport, "127.0.0.1", server.Port, RespireConnectionOptions.Default, null, null],
            culture: null)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pending = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();
        await firstReceived.Task.WaitAsync(timeout.Token);

        transport.PauseWrites = true;
        using var cancellation = new CancellationTokenSource();
        var write = connection.SendFireAndForgetAsync(new SetCommand("key", "value"), cancellation.Token).AsTask();

        try
        {
            await transport.WriteStarted.Task.WaitAsync(timeout.Token);
            cancellation.Cancel();
            await Assert.That(async () => await write).Throws<OperationCanceledException>();
        }
        finally
        {
            // Release even when an assertion fails so connection disposal can drain its writer.
            transport.ResumeWrites.TrySetResult();
        }

        await secondReceived.Task.WaitAsync(timeout.Token);
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(["PING", "SET key value"]);
        await connection.DisposeAsync();
        await Assert.That(async () => await pending).Throws<RespireConnectionException>();
    }

    [Test]
    public async Task ServerCloses_InFlightCommandsFail()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var acceptTask = Task.Run(async () =>
        {
            using var socket = await listener.AcceptSocketAsync();
            var buffer = new byte[1024];
            await socket.ReceiveAsync(buffer, SocketFlags.None);
            socket.Close();
        });

        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", port);

        var task = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();

        await Assert.That(async () => await task).Throws<RespireConnectionException>();
        await acceptTask;
        listener.Stop();
    }

    [Test]
    public async Task FailureObserver_RunsBeforeInFlightCommandsFail()
    {
        await using var server = new FakeRespServer(FakeRespServer.PongReply)
        {
            CloseConnectionAfterCommand = 1,
        };
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port);
        var observed = false;
        connection.PendingCommandsFailing += () => observed = true;

        var pending = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();

        await Assert.That(async () => await pending).Throws<RespireConnectionException>();
        await Assert.That(observed).IsTrue();
    }

    [Test]
    public async Task ResponseWatchdog_NoBytesWhilePending_AbortsConnection()
    {
        await using var server = new FakeRespServer(FakeRespServer.PongReply);
        server.DelayReply(0, 1000);
        await using var connection = await RespireConnection.ConnectAsync(
            "127.0.0.1",
            server.Port,
            new RespireConnectionOptions { ResponseTimeout = TimeSpan.FromMilliseconds(100) });

        var response = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask();

        var exception = await Assert.That(async () => await response)
            .ThrowsExactly<RespireConnectionException>();
        await Assert.That(exception!.Message).Contains("received no data");
        await Assert.That(connection.IsConnected).IsFalse();
    }

    [Test]
    public async Task ResponseWatchdog_UsesRemainingDeadlineInsteadOfPollingPeriod()
    {
        var timeout = TimeSpan.FromMilliseconds(500);
        var elapsed = TimeSpan.FromMilliseconds(350);

        var delay = RespireConnection.GetWatchdogDelay(timeout, elapsed);

        await Assert.That(delay).IsEqualTo(TimeSpan.FromMilliseconds(150));
    }

    [Test]
    public async Task ResponseWatchdog_DoesNotAbortIntentionallyBlockingConnection()
    {
        await using var server = new FakeRespServer(FakeRespServer.PongReply);
        server.DelayReply(0, 250);
#pragma warning disable RESP010 // This watchdog scenario owns its server, timeout configuration and client lifetime.
        await using var client = RespireClient.Create(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
            ConnectionIdleReadTimeout = TimeSpan.FromMilliseconds(50),
        });
#pragma warning restore RESP010
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var response = await client.SendBlockingAsync(
            "PING", new RawCommand(FakeRespServer.PingFrame), timeout.Token);

        await Assert.That(response.AsString()).IsEqualTo("PONG");
        response.Dispose();
    }

    [Test]
    public async Task ResponseWatchdog_StillAppliesToNonBlockingDedicatedConnection()
    {
        await using var server = new FakeRespServer(FakeRespServer.PongReply)
        {
            // Keep the response absent until the watchdog aborts. A delayed PONG can beat
            // the watchdog continuation when the CI worker is heavily loaded.
            SuppressReply = command => command == "PING",
        };
#pragma warning disable RESP010 // This watchdog scenario owns its server, timeout configuration and client lifetime.
        await using var client = RespireClient.Create(new RespireOptions
        {
            Protocol = RespireProtocol.Resp2,
            Endpoints = { new RespireEndpoint("127.0.0.1", server.Port) },
            ConnectionIdleReadTimeout = TimeSpan.FromMilliseconds(50),
        });
#pragma warning restore RESP010
        var connection = await client.Core.DedicatedPool.RentAsync(CancellationToken.None);

        await Assert.That(async () =>
                await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
            .ThrowsExactly<RespireConnectionException>();
        await Assert.That(connection.IsConnected).IsFalse();

        await client.Core.DedicatedPool.DiscardAsync(connection);
    }

    [Test]
    public async Task ResponseWatchdog_ChunksTimeoutsBeyondTaskDelayLimit()
    {
        await using var server = new FakeRespServer(FakeRespServer.PongReply);
        await using var connection = await RespireConnection.ConnectAsync(
            "127.0.0.1",
            server.Port,
            new RespireConnectionOptions { ResponseTimeout = TimeSpan.FromDays(60) });

        var response = await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame));

        await Assert.That(response.AsString()).IsEqualTo("PONG");
        response.Dispose();
    }

    [Test]
    public async Task ResponseWatchdog_RejectsSubMillisecondTimeout()
    {
        await using var server = new FakeRespServer(FakeRespServer.PongReply);

        await Assert.That(async () => await RespireConnection.ConnectAsync(
                "127.0.0.1",
                server.Port,
                new RespireConnectionOptions { ResponseTimeout = TimeSpan.FromTicks(1) }))
            .ThrowsExactly<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ResponseWatchdog_ImmediatePeerCloseDisposesPromptly()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var acceptTask = Task.Run(async () =>
        {
            using var socket = await listener.AcceptSocketAsync();
            socket.Close();
        });
        var connection = await RespireConnection.ConnectAsync(
            "127.0.0.1",
            port,
            new RespireConnectionOptions { ResponseTimeout = TimeSpan.FromDays(60) });
        await acceptTask;

        await connection.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        listener.Stop();
    }

    [Test]
    public async Task SendAfterDeath_ThrowsConnectionException()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var acceptTask = Task.Run(async () =>
        {
            using var socket = await listener.AcceptSocketAsync();
            socket.Close();
        });

        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", port);
        await acceptTask;

        // Wait for the receive loop to observe the close.
        while (connection.IsConnected)
        {
            await Task.Delay(10);
        }

        await Assert.That(async () => await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame)))
            .Throws<RespireConnectionException>();
        listener.Stop();
    }

    [Test]
    public async Task FailedReconnect_HandlerCanImmediatelyScheduleAnotherReconnect()
    {
        var reconnectHandshakes = new[]
        {
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var authenticationCount = 0;
        // Keep the port reserved throughout the test. Every reconnect must fail its
        // handshake, regardless of which ports parallel tests use.
        await using var server = new FakeRespServer(3, FakeRespServer.OkReply)
        {
            CloseConnectionAfterCommand = 2,
            SuppressReply = command =>
            {
                if (command != "AUTH secret")
                {
                    return false;
                }

                var attempt = Interlocked.Increment(ref authenticationCount);

                if (attempt == 1)
                {
                    return false;
                }

                reconnectHandshakes[attempt - 2].TrySetResult();
                return true;
            },
        };
        await using var multiplexer = await RespireConnectionMultiplexer.CreateAsync(
            "127.0.0.1", server.Port, options: new RespireConnectionOptions { Password = "secret" });
        var secondReconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var laterSubscriberFourStates = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var laterSubscriberStates = new ConcurrentQueue<RespireConnectionState>();
        var reconnectCount = 0;
        var retryRequested = 0;

        multiplexer.StateChanged += change =>
        {
            if (change.State == RespireConnectionState.Reconnecting
                && Interlocked.Increment(ref reconnectCount) == 2)
            {
                secondReconnect.TrySetResult();
            }

            if (change.State == RespireConnectionState.Disconnected
                && Interlocked.Exchange(ref retryRequested, 1) == 0)
            {
                try
                {
                    _ = multiplexer.GetConnection();
                }
                catch (RespireConnectionException)
                {
                    // The retry is scheduled before GetConnection reports no healthy connection.
                }
            }
        };
        multiplexer.StateChanged += change =>
        {
            laterSubscriberStates.Enqueue(change.State);

            if (laterSubscriberStates.Count >= 4)
            {
                laterSubscriberFourStates.TrySetResult();
            }
        };

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.That(async () => await multiplexer.GetConnection()
            .SendAsync(new RawCommand(FakeRespServer.PingFrame)).AsTask().WaitAsync(timeout.Token))
            .Throws<RespireConnectionException>();

        while (multiplexer.IsConnected)
        {
            await Task.Delay(10, timeout.Token);
        }

        await Assert.That(() => multiplexer.GetConnection()).Throws<RespireConnectionException>();

        for (var i = 0; i < reconnectHandshakes.Length; i++)
        {
            await reconnectHandshakes[i].Task.WaitAsync(timeout.Token);
            await server.SendRawAsync("-WRONGPASS reconnect rejected\r\n"u8.ToArray(), connectionId: i + 1);
        }

        await secondReconnect.Task.WaitAsync(timeout.Token);
        await laterSubscriberFourStates.Task.WaitAsync(timeout.Token);

        var states = laterSubscriberStates.ToArray();
        await Assert.That(states.Length).IsEqualTo(4);
        await Assert.That(states[0]).IsEqualTo(RespireConnectionState.Reconnecting);
        await Assert.That(states[1]).IsEqualTo(RespireConnectionState.Disconnected);
        await Assert.That(states[2]).IsEqualTo(RespireConnectionState.Reconnecting);
        await Assert.That(states[3]).IsEqualTo(RespireConnectionState.Disconnected);
        await Assert.That(server.ReceivedCommands).IsEquivalentTo(["AUTH secret", "PING", "AUTH secret", "AUTH secret"]);
        await Assert.That(server.ReceivedConnectionIds).IsEquivalentTo([0, 0, 1, 2]);
        await Assert.That(multiplexer.IsConnected).IsFalse();
    }

    [Test]
    public async Task ErrorReply_IsDeliveredAsErrorValue()
    {
        await using var server = new FakeRespServer("-ERR bad things\r\n"u8.ToArray());
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port);

        var response = await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame));

        await Assert.That(response.IsError).IsTrue();
        await Assert.That(response.GetErrorMessage()).IsEqualTo("ERR bad things");
        response.Dispose();
    }

    [Test]
    public async Task ArrayReply_RoundTrips()
    {
        await using var server = new FakeRespServer("*3\r\n$3\r\nfoo\r\n:42\r\n$-1\r\n"u8.ToArray());
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port);

        var response = await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame));

        await Assert.That(response.Type).IsEqualTo(RespireDataType.Array);
        var count = response.AsArray().Length;
        var first = response.AsArray()[0].AsString();
        var second = response.AsArray()[1].AsInteger();
        var thirdIsNull = response.AsArray()[2].IsNull;
        await Assert.That(count).IsEqualTo(3);
        await Assert.That(first).IsEqualTo("foo");
        await Assert.That(second).IsEqualTo(42);
        await Assert.That(thirdIsNull).IsTrue();
        response.Dispose();
    }

    private sealed class GatedWriteStream(Stream transport) : SslStream(transport)
    {
        public bool PauseWrites
        {
            get; set;
        }

        public TaskCompletionSource WriteStarted
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ResumeWrites
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => InnerStream.ReadAsync(buffer, cancellationToken);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (PauseWrites)
            {
                WriteStarted.TrySetResult();
                await ResumeWrites.Task.WaitAsync(cancellationToken);
            }

            await InnerStream.WriteAsync(buffer, cancellationToken);
        }
    }

    /// <summary>SET key value, serialized through the public writer API.</summary>
    private readonly struct SetCommand(string key, string value) : IRespCommand
    {
        public ReadCommandKind ReadKind => ReadCommandKind.None;

        public void Write(ref RespWriter writer)
        {
            writer.WriteArrayHeader(3);
            writer.WriteBulkString("SET"u8);
            writer.WriteBulkString(key);
            writer.WriteBulkString(value);
        }
    }
}
