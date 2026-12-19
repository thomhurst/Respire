using Respire.Commands;
using Respire.Networking;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

/// <summary>
/// Commands written from threads outside the pool dispatch the flush wake to the pool instead
/// of sending inline; they must still be sent and answered.
/// </summary>
[Category(TestCategories.ConstrainedRetirement)]
public class FlushWakeTests
{
    [Test]
    public async Task LaterProducerFlushesWhenFirstProducerPausesAfterPublication()
    {
        await using var server = new FakeRespServer(FakeRespServer.PongReply);
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        // Wait for the setup precondition; publication/release below controls the race itself.
        while (!connection.IsFlushLoopWaiting)
        {
            await Task.Delay(1, deadline.Token);
        }

        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var first = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var producer = new Thread(() =>
        {
            try
            {
#pragma warning disable RESP009 // This dedicated non-pool producer must remain on its thread while testing the dispatched flush wake.
                using var reply = connection.SendAsync(new PausedProducer(published, release))
                    .AsTask().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
#pragma warning restore RESP009
                first.TrySetResult(reply.AsString());
            }
            catch (Exception error) { first.TrySetException(error); }
        })
        { IsBackground = true };
        producer.Start();

        try
        {
            await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // The second command did not make the buffer non-empty, but must still wake it.
            using var reply = await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame))
                .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(reply.AsString()).IsEqualTo("PONG");
            await Assert.That(first.Task.IsCompleted).IsFalse();
        }
        finally
        {
            release.Set();
            await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
            producer.Join(TimeSpan.FromSeconds(10));
        }

        await Assert.That(await first.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo("PONG");
    }

    private readonly struct PausedProducer(TaskCompletionSource published, ManualResetEventSlim release) : ICustomAdmissionCommand
    {
        public ReadCommandKind ReadKind => ReadCommandKind.None;

        public void Write(ref RespWriter writer) => writer.WriteRaw(FakeRespServer.PingFrame);

        public CancellationToken GetResponseCancellationToken(CancellationToken admissionToken)
        {
            // This callback runs after the write gate is released and before ScheduleFlush.
            published.TrySetResult();

            if (!release.Wait(TimeSpan.FromSeconds(15)))
            {
                throw new TimeoutException("Producer was not released.");
            }

            return admissionToken;
        }
    }

    [Test]
    public async Task ConcurrentProducersAcrossRepeatedFlushLoopParksAreAllAnswered()
    {
        await using var server = new FakeRespServer(FakeRespServer.PongReply);
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var answered = 0;

        // Only the first producer after each park signals; the rest rely on the flush loop
        // re-checking the buffer before it parks again. Short pipelined rounds with pauses make
        // the loop park and the wake be claimed again many times while producers race it.
        var producers = Enumerable.Range(0, 8).Select(producer => Task.Run(async () =>
        {
            var sends = new ValueTask<RespValue>[4];

            for (var round = 0; round < 50; round++)
            {
                for (var i = 0; i < sends.Length; i++)
                {
                    sends[i] = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame));
                }

                for (var i = 0; i < sends.Length; i++)
                {
                    using var reply = await sends[i].AsTask().WaitAsync(deadline.Token);

                    if (reply.AsString() == "PONG")
                    {
                        Interlocked.Increment(ref answered);
                    }
                }

                if ((round + producer) % 5 == 0)
                {
                    await Task.Delay(1, deadline.Token);
                }
            }
        }, deadline.Token)).ToArray();

        await Task.WhenAll(producers).WaitAsync(deadline.Token);
        await Assert.That(answered).IsEqualTo(8 * 50 * 4);
    }

    [Test]
    public async Task SequentialCommandsThatParkTheFlushLoopNeverForceAYield()
    {
        await using var server = new FakeRespServer(FakeRespServer.PongReply);
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await Task.Run(async () =>
        {
            // Three times the forced-yield cap: each command is sent from a parked loop, so no
            // run of consecutive batches ever reaches the cap.
            for (var i = 0; i < 24; i++)
            {
                while (!connection.IsFlushLoopWaiting)
                {
                    await Task.Delay(1, deadline.Token);
                }

                using var reply = await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame))
                    .AsTask().WaitAsync(deadline.Token);
                await Assert.That(reply.AsString()).IsEqualTo("PONG");
            }
        }, deadline.Token);

        await Assert.That(connection.InspectForTests().FlushForcedYieldCount).IsEqualTo(0);
    }

    [Test]
    public async Task DedicatedThreadWriterOnAnIdleConnectionGetsItsReply()
    {
        await using var server = new FakeRespServer(FakeRespServer.PongReply);
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port);
        var replies = new List<string>();
        Exception? failure = null;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new Thread(() =>
        {
            try
            {
                for (var i = 0; i < 20; i++)
                {
                    if (Thread.CurrentThread.IsThreadPoolThread)
                    {
                        throw new InvalidOperationException("The writer must not be a pool thread.");
                    }
                    // Each command starts a new batch on an idle connection, the dispatched path.
#pragma warning disable RESP009 // A bounded wait on a dedicated non-pool thread exercises the idle connection's dispatched flush path.
                    using var reply = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame))
                        .AsTask().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
#pragma warning restore RESP009
                    replies.Add(reply.AsString()!);
                }
            }
            catch (Exception error) { failure = error; }
            finally { finished.TrySetResult(); }
        })
        { IsBackground = true };
        writer.Start();

        // Waiting for the dedicated writer must not occupy a pool worker needed by its replies.
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(failure).IsNull();
        await Assert.That(replies.Count).IsEqualTo(20);
        await Assert.That(replies.All(reply => reply == "PONG")).IsTrue();
    }
}
